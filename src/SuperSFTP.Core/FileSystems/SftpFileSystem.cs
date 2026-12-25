using Renci.SshNet;
using Renci.SshNet.Common;
using Renci.SshNet.Sftp;
using SuperSFTP.Core.Config;
using SuperSFTP.Core.Files;

namespace SuperSFTP.Core.FileSystems;

public sealed class SftpFileSystem(ConnectionContext context) : SshFileSystem(context), IRangeSource
{
    private SftpClient? _client;
    private RawSftp? _raw;
    private Dictionary<int, string>? _users, _groups;
    private bool _shellAvailable = true;

    private SftpClient Client => _client ?? throw new ConnectionLostException("The session is not connected.");
    private RawSftp Raw => _raw ?? throw new ConnectionLostException("The session is not connected.");
    public override string Description => "SFTP";
    public override bool IsConnected
    {
        get
        {
            try { return _client?.IsConnected == true; }
            catch (ObjectDisposedException) { return false; } // the window still asks while it closes
        }
    }
    protected override ConnectionInfo? ConnectionInfo => _client?.ConnectionInfo;

    public override Capability Capabilities => Capability.Permissions | Capability.Owner | Capability.SetModified | Capability.SymbolicLinks | Capability.HardLinks
        | Capability.Rename | Capability.SpaceInfo | Capability.ResumeDownload | Capability.ResumeUpload | Capability.AtomicUpload | Capability.Concurrent
        | (_shellAvailable ? Capability.Commands | Capability.ServerCopy | Capability.Checksum : 0);

    public override async Task ConnectAsync(CancellationToken ct = default)
    {
        _client?.Dispose();
        _client = await Connector.ConnectAsync(info =>
        {
            info.Encoding = TextEncoding;
            return new SftpClient(info) { OperationTimeout = TimeSpan.FromSeconds(Math.Max(15, Data.Timeout)) };
        }, ct).ConfigureAwait(false);
        _raw = new RawSftp(_client);
        Context.Log.Info($"SFTP version {_client.ProtocolVersion} session is open.");
    }

    private async Task<T> Guard<T>(string path, Func<Task<T>> action)
    {
        try { return await action().ConfigureAwait(false); }
        catch (Exception e) when (e is SshException or ObjectDisposedException or System.Net.Sockets.SocketException) { throw Translate(e, path); }
    }

    private Task Guard(string path, Func<Task> action) => Guard(path, async () => { await action().ConfigureAwait(false); return true; });
    private Task GuardSync(string path, Action action, CancellationToken ct) => Guard(path, () => Task.Run(action, ct));

    public override Task<string> GetHomeDirectoryAsync(CancellationToken ct = default) => Task.FromResult(Client.WorkingDirectory);

    public override Task<IReadOnlyList<FileItem>> ListAsync(string directory, CancellationToken ct = default) => Guard<IReadOnlyList<FileItem>>(directory, async () =>
    {
        Context.Log.Command($"List {directory}");
        await LoadNamesAsync(ct).ConfigureAwait(false);
        var result = new List<FileItem>();
        var links = false;
        await foreach (var file in Client.ListDirectoryAsync(directory, ct).ConfigureAwait(false))
        {
            if (file.Name is "." or "..") continue;
            links |= file.IsSymbolicLink;
            result.Add(ToItem(file.Name, RemotePath.Combine(directory, file.Name), file.Attributes));
        }
        if (links && Data.ResolveSymlinks) await ResolveLinksAsync(directory, result, ct).ConfigureAwait(false);
        return result;
    });

    private FileItem ToItem(string name, string path, SftpFileAttributes a)
    {
        var mode = (a.OwnerCanRead ? 0x100 : 0) | (a.OwnerCanWrite ? 0x80 : 0) | (a.OwnerCanExecute ? 0x40 : 0) | (a.GroupCanRead ? 0x20 : 0) | (a.GroupCanWrite ? 0x10 : 0)
            | (a.GroupCanExecute ? 8 : 0) | (a.OthersCanRead ? 4 : 0) | (a.OthersCanWrite ? 2 : 0) | (a.OthersCanExecute ? 1 : 0)
            | (a.IsUIDBitSet ? 0x800 : 0) | (a.IsGroupIDBitSet ? 0x400 : 0) | (a.IsStickyBitSet ? 0x200 : 0);
        return new FileItem
        {
            Name = name, FullPath = path,
            Kind = a.IsDirectory ? FileKind.Directory : a.IsSymbolicLink ? FileKind.Link : a.IsRegularFile ? FileKind.File : FileKind.Special,
            Size = a.IsDirectory ? 0 : a.Size, Modified = a.LastWriteTimeUtc.AddHours(Data.TimeDifference), Permissions = new Permissions(mode),
            Owner = _users?.GetValueOrDefault(a.UserId) ?? a.UserId.ToString(), Group = _groups?.GetValueOrDefault(a.GroupId) ?? a.GroupId.ToString(),
            Hidden = IsHidden(name),
        };
    }

    /// <summary>SFTP version 3 reports numeric IDs only, so names come from the server's account files.</summary>
    private async Task LoadNamesAsync(CancellationToken ct)
    {
        if (_users != null || Data.LookupUserGroups2 == AutoSwitch.Off) return;
        async Task<Dictionary<int, string>> Read(string file)
        {
            var map = new Dictionary<int, string>();
            try
            {
                using var stream = new MemoryStream();
                await Client.DownloadFileAsync(file, stream, ct).ConfigureAwait(false);
                foreach (var line in System.Text.Encoding.UTF8.GetString(stream.ToArray()).Split('\n'))
                    if (line.Split(':') is { Length: >= 3 } f && int.TryParse(f[2], out var id)) map.TryAdd(id, f[0]);
            }
            catch (Exception e) when (e is SshException or IOException) { }
            return map;
        }
        _users = await Read("/etc/passwd").ConfigureAwait(false);
        _groups = await Read("/etc/group").ConfigureAwait(false);
    }

    /// <summary>Finds out what links point to. SSH.NET does not expose READLINK, so targets come from the shell when there is one.</summary>
    private async Task ResolveLinksAsync(string directory, List<FileItem> items, CancellationToken ct)
    {
        var targets = new Dictionary<string, string>();
        if (_shellAvailable)
        {
            try
            {
                var result = await RunAsync($"cd {Q(directory)} && find . -maxdepth 1 -type l -printf '%f\\0%l\\0'", ct).ConfigureAwait(false);
                var parts = result.Output.Split('\0');
                for (var i = 0; i + 1 < parts.Length; i += 2) targets[parts[i]] = parts[i + 1];
            }
            catch (Exception e) when (e is FileSystemException or SshException) { _shellAvailable = false; }
        }
        await Parallel.ForAsync(0, items.Count, new ParallelOptions { MaxDegreeOfParallelism = 8, CancellationToken = ct }, async (i, token) =>
        {
            var item = items[i];
            if (!item.IsLink) return;
            var target = targets.GetValueOrDefault(item.Name);
            try
            {
                var a = await Task.Run(() => Raw.Stat(item.FullPath), token).ConfigureAwait(false);
                items[i] = item with { LinkTarget = target, LinkToDirectory = a.IsDirectory };
            }
            catch (SshException) { items[i] = item with { LinkTarget = target }; }
        }).ConfigureAwait(false);
    }

    public override async Task<FileItem?> StatAsync(string path, CancellationToken ct = default)
    {
        try
        {
            var attributes = await Guard(path, () => Client.GetAttributesAsync(path, ct)).ConfigureAwait(false);
            return ToItem(path == "/" ? "/" : RemotePath.GetFileName(path), RemotePath.TrimEnd(path), attributes);
        }
        catch (RemoteFileNotFoundException) { return null; }
    }

    public override Task CreateDirectoryAsync(string path, CancellationToken ct = default) => Guard(path, () => Client.CreateDirectoryAsync(path, ct));

    public override Task DeleteAsync(FileItem item, CancellationToken ct = default) => Guard(item.FullPath, () =>
        item.Kind == FileKind.Directory ? Client.DeleteDirectoryAsync(item.FullPath, ct) : Task.Run(() => Raw.Remove(item.FullPath), ct));

    public override Task RenameAsync(string from, string to, CancellationToken ct = default) => GuardSync(from, () =>
    {
        // posix-rename@openssh.com replaces the target atomically; plain SFTP rename refuses to.
        try { Raw.PosixRename(from, to); return; }
        catch (NotSupportedException) { }
        if (from != to && Client.Exists(to) && !Client.GetAttributes(to).IsDirectory) Raw.Remove(to);
        Raw.Rename(from, to);
    }, ct);

    public override Task CreateLinkAsync(string linkPath, string target, bool symbolic, CancellationToken ct = default) => symbolic
        ? GuardSync(linkPath, () => Raw.SymLink(target, linkPath), ct)
        : RunCheckedAsync($"ln {Q(target)} {Q(linkPath)}", ct);

    public override async Task SetAttributesAsync(string path, AttributeChange change, CancellationToken ct = default)
    {
        if (change.Owner != null || change.Group != null)
        {
            var owner = change.Owner != null && change.Group != null ? $"{change.Owner}:{change.Group}" : change.Owner ?? ":" + change.Group;
            await RunCheckedAsync($"chown {Q(owner)} {Q(path)}", ct).ConfigureAwait(false);
        }
        if (change.Permissions == null && change.Modified == null) return;
        await GuardSync(path, () =>
        {
            var a = Client.GetAttributes(path);
            // SetPermissions takes the octal digits as a decimal number: 755, not 0755.
            if (change.Permissions is { } p) a.SetPermissions(short.Parse(p.Octal));
            if (change.Modified is { } m) a.LastAccessTimeUtc = a.LastWriteTimeUtc = m.AddHours(-Data.TimeDifference);
            Client.SetAttributes(path, a);
        }, ct).ConfigureAwait(false);
    }

    public override Task DownloadAsync(string path, Stream destination, long offset, CancellationToken ct = default) => Guard(path, async () =>
    {
        Context.Log.Command($"Download {path}{(offset > 0 ? $" from {offset}" : "")}");
        if (offset == 0) { await Client.DownloadFileAsync(path, destination, ct).ConfigureAwait(false); return; }
        await using var source = await Client.OpenAsync(path, FileMode.Open, FileAccess.Read, ct).ConfigureAwait(false);
        source.Seek(offset, SeekOrigin.Begin);
        await source.CopyToAsync(destination, 1 << 18, ct).ConfigureAwait(false);
    });

    public Task DownloadRangeAsync(string path, Stream destination, long offset, long length, CancellationToken ct = default) => Guard(path, async () =>
    {
        await using var source = await Client.OpenAsync(path, FileMode.Open, FileAccess.Read, ct).ConfigureAwait(false);
        source.Seek(offset, SeekOrigin.Begin);
        var buffer = new byte[1 << 18];
        while (length > 0)
        {
            var read = await source.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, length)), ct).ConfigureAwait(false);
            if (read == 0) throw new FileSystemException(L.F($"'{path}' became shorter during the transfer."));
            await destination.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
            length -= read;
        }
    });

    public override Task UploadAsync(Stream source, string path, long offset, long length, CancellationToken ct = default) => Guard(path, async () =>
    {
        Context.Log.Command($"Upload {path}{(offset > 0 ? $" from {offset}" : "")}");
        if (offset == 0) { await Client.UploadFileAsync(source, path, ct).ConfigureAwait(false); return; }
        await using var destination = await Client.OpenAsync(path, FileMode.Open, FileAccess.Write, ct).ConfigureAwait(false);
        destination.Seek(offset, SeekOrigin.Begin);
        await source.CopyToAsync(destination, 1 << 18, ct).ConfigureAwait(false);
    });

    public override async Task<CommandResult> ExecuteAsync(string command, string? workingDirectory, CancellationToken ct = default)
    {
        try { return await base.ExecuteAsync(command, workingDirectory, ct).ConfigureAwait(false); }
        catch (ConnectionLostException) when (IsConnected) { _shellAvailable = false; throw Unsupported("Opening a shell"); }
    }

    public override async Task<SpaceInfo?> GetSpaceAsync(string path, CancellationToken ct = default)
    {
        try
        {
            var s = await Client.GetStatusAsync(path, ct).ConfigureAwait(false);
            return new SpaceInfo((long)(s.TotalBlocks * s.BlockSize), (long)(s.FreeBlocks * s.BlockSize), (long)(s.AvailableBlocks * s.BlockSize));
        }
        catch (Exception e) when (e is NotSupportedException or SshException) { return null; }
    }

    public override Task KeepAliveAsync(CancellationToken ct = default) => Guard(".", () => Client.GetAttributesAsync(".", ct));

    public override async ValueTask DisposeAsync()
    {
        _client?.Dispose();
        await base.DisposeAsync().ConfigureAwait(false);
    }
}
