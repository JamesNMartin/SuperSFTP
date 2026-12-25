using Renci.SshNet;
using Renci.SshNet.Common;
using SuperSFTP.Core.Config;
using SuperSFTP.Core.Files;

namespace SuperSFTP.Core.FileSystems;

/// <summary>SCP: content goes through the scp protocol, everything else through shell commands.</summary>
public sealed class ScpFileSystem(ConnectionContext context) : SshFileSystem(context)
{
    private ScpClient? _scp;
    private readonly SemaphoreSlim _scpGate = new(1);
    private string? _home;
    private bool? _fullTime = context.Data.SCPLsFullTime switch { AutoSwitch.On => true, AutoSwitch.Off => false, _ => null };

    public override string Description => "SCP";
    public override bool IsConnected
    {
        get
        {
            try { return ShellClient?.IsConnected == true; }
            catch (ObjectDisposedException) { return false; }
        }
    }
    protected override ConnectionInfo? ConnectionInfo => ShellClient?.ConnectionInfo;
    public override Capability Capabilities => Capability.Permissions | Capability.Owner | Capability.SetModified | Capability.SymbolicLinks | Capability.HardLinks
        | Capability.Rename | Capability.ServerCopy | Capability.Commands | Capability.Checksum | Capability.SpaceInfo | Capability.AtomicUpload | Capability.Concurrent;

    public override async Task ConnectAsync(CancellationToken ct = default)
    {
        await GetShellAsync(ct).ConfigureAwait(false);
        _home = (await RunCheckedAsync("pwd", ct).ConfigureAwait(false)).Trim();
    }

    public override Task<string> GetHomeDirectoryAsync(CancellationToken ct = default) => Task.FromResult(_home ?? "/");

    public override async Task<IReadOnlyList<FileItem>> ListAsync(string directory, CancellationToken ct = default)
    {
        var path = Q(RemotePath.WithSlash(directory));
        CommandResult result;
        if (_fullTime != false)
        {
            result = await RunAsync($"{Data.ListingCommand} --time-style=full-iso {path}", ct).ConfigureAwait(false);
            var unsupported = result.ExitCode != 0 && (result.Error.Contains("time-style") || result.Error.Contains("option"));
            if (_fullTime == null) _fullTime = !unsupported;
            if (unsupported) result = await RunAsync($"{Data.ListingCommand} {path}", ct).ConfigureAwait(false);
        }
        else result = await RunAsync($"{Data.ListingCommand} {path}", ct).ConfigureAwait(false);

        var items = result.Output.Split('\n').Select(l => UnixListing.Parse(l.TrimEnd('\r'), directory, TimeSpan.FromHours(Data.TimeDifference)))
            .OfType<FileItem>().Where(i => i.Name is not ("." or "..")).ToList();
        if (result.ExitCode != 0 && (items.Count == 0 || !Data.IgnoreLsWarnings))
            throw result.Error.Contains("No such file") ? new RemoteFileNotFoundException(directory) : new FileSystemException(result.Error.Trim());
        if (Data.ResolveSymlinks && items.Exists(i => i.IsLink))
        {
            var output = await RunAsync($"cd {Q(directory)} && for f in * .*; do [ -L \"$f\" ] && [ -d \"$f\" ] && printf '%s\\n' \"$f\"; done; true", ct).ConfigureAwait(false);
            var folders = output.Output.Split('\n').ToHashSet();
            for (var i = 0; i < items.Count; i++) if (items[i].IsLink && folders.Contains(items[i].Name)) items[i] = items[i] with { LinkToDirectory = true };
        }
        return items;
    }

    public override async Task<FileItem?> StatAsync(string path, CancellationToken ct = default)
    {
        var style = _fullTime == false ? "" : "--time-style=full-iso ";
        var result = await RunAsync($"{Data.ListingCommand} -d {style}{Q(path)}", ct).ConfigureAwait(false);
        if (result.ExitCode != 0 && style.Length > 0 && result.Error.Contains("option")) result = await RunAsync($"{Data.ListingCommand} -d {Q(path)}", ct).ConfigureAwait(false);
        var item = result.ExitCode == 0 ? UnixListing.Parse(result.Output.TrimEnd('\n', '\r'), RemotePath.GetDirectory(path), TimeSpan.FromHours(Data.TimeDifference)) : null;
        return item == null ? null : item with { FullPath = RemotePath.TrimEnd(path) };
    }

    public override Task CreateDirectoryAsync(string path, CancellationToken ct = default) => RunCheckedAsync($"mkdir {Q(path)}", ct);
    public override Task DeleteAsync(FileItem item, CancellationToken ct = default) => RunCheckedAsync(item.Kind == FileKind.Directory ? $"rmdir {Q(item.FullPath)}" : $"rm -f {Q(item.FullPath)}", ct);
    public override Task RenameAsync(string from, string to, CancellationToken ct = default) => RunCheckedAsync($"mv -f {Q(from)} {Q(to)}", ct);
    public override Task CreateLinkAsync(string linkPath, string target, bool symbolic, CancellationToken ct = default) => RunCheckedAsync($"ln {(symbolic ? "-s " : "")}{Q(target)} {Q(linkPath)}", ct);

    public override async Task SetAttributesAsync(string path, AttributeChange change, CancellationToken ct = default)
    {
        if (change.Owner != null) await RunCheckedAsync($"chown {Q(change.Owner)} {Q(path)}", ct).ConfigureAwait(false);
        if (change.Group != null) await RunCheckedAsync($"chgrp {Q(change.Group)} {Q(path)}", ct).ConfigureAwait(false);
        if (change.Permissions is { } p) await RunCheckedAsync($"chmod {p.Octal} {Q(path)}", ct).ConfigureAwait(false);
        if (change.Modified is { } m) await RunCheckedAsync($"TZ=UTC touch -t {m.AddHours(-Data.TimeDifference):yyyyMMddHHmm.ss} {Q(path)}", ct).ConfigureAwait(false);
    }

    private async Task<ScpClient> GetScpAsync(CancellationToken ct)
    {
        await _scpGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_scp is { IsConnected: true }) return _scp;
            _scp?.Dispose();
            return _scp = await Connector.ConnectAsync(info => { info.Encoding = TextEncoding; return new ScpClient(info, RemotePathTransformation.ShellQuote); }, ct).ConfigureAwait(false);
        }
        finally { _scpGate.Release(); }
    }

    public override async Task DownloadAsync(string path, Stream destination, long offset, CancellationToken ct = default)
    {
        var scp = await GetScpAsync(ct).ConfigureAwait(false);
        Context.Log.Command($"scp -f {path}");
        try { await Task.Run(() => scp.Download(path, destination), ct).ConfigureAwait(false); }
        catch (Exception e) when (e is SshException or ObjectDisposedException) { throw Translate(e, path); }
    }

    public override async Task UploadAsync(Stream source, string path, long offset, long length, CancellationToken ct = default)
    {
        var scp = await GetScpAsync(ct).ConfigureAwait(false);
        Context.Log.Command($"scp -t {path}");
        // The scp protocol announces the size first, so the stream must know its length.
        await using var sized = new SizedStream(source, length);
        try { await Task.Run(() => scp.Upload(sized, path), ct).ConfigureAwait(false); }
        catch (Exception e) when (e is SshException or ObjectDisposedException) { throw Translate(e, path); }
    }

    private sealed class SizedStream(Stream inner, long length) : Stream
    {
        private long _position;
        public override bool CanRead => true;
        public override bool CanSeek => true;
        public override bool CanWrite => false;
        public override long Length => length;
        public override long Position { get => _position; set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) { var n = inner.Read(buffer, offset, count); _position += n; return n; }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    public override Task KeepAliveAsync(CancellationToken ct = default) => RunCheckedAsync("true", ct);

    public override async ValueTask DisposeAsync()
    {
        _scp?.Dispose();
        await base.DisposeAsync().ConfigureAwait(false);
    }
}
