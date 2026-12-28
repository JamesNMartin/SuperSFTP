using System.Text;
using Renci.SshNet;
using Renci.SshNet.Common;
using SuperSFTP.Core.Config;
using SuperSFTP.Core.Files;

namespace SuperSFTP.Core.FileSystems;

/// <summary>What SFTP and SCP share: a shell for commands, checksums and server-side copies.</summary>
public abstract class SshFileSystem(ConnectionContext context) : RemoteFileSystem
{
    protected ConnectionContext Context { get; } = context;
    protected SessionData Data => Context.Data;
    private protected SshConnector Connector { get; } = new(context);
    protected SshClient? ShellClient { get; private set; }
    private readonly SemaphoreSlim _shellGate = new(1);

    protected Encoding TextEncoding => Data.Utf == AutoSwitch.On ? Encoding.Latin1 : new UTF8Encoding(false);

    protected async Task<SshClient> GetShellAsync(CancellationToken ct)
    {
        await _shellGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (ShellClient is { IsConnected: true }) return ShellClient;
            ShellClient?.Dispose();
            return ShellClient = await Connector.ConnectAsync(info => { info.Encoding = TextEncoding; return new SshClient(info); }, ct).ConfigureAwait(false);
        }
        finally { _shellGate.Release(); }
    }

    /// <summary>Runs a command under the C locale, so that output and errors can be parsed.</summary>
    protected async Task<CommandResult> RunAsync(string command, CancellationToken ct, bool prepareEnvironment = true)
    {
        var shell = await GetShellAsync(ct).ConfigureAwait(false);
        if (prepareEnvironment) command = $"LC_ALL=C; export LC_ALL; {command}";
        if (Data.Shell.Length > 0) command = $"{Data.Shell} -c {RemotePath.ShellQuote(command)}";
        Context.Log.Command(command);
        using var cmd = shell.CreateCommand(command, TextEncoding);
        cmd.CommandTimeout = Timeout.InfiniteTimeSpan;
        try { await cmd.ExecuteAsync(ct).ConfigureAwait(false); }
        catch (Exception e) when (e is SshException or IOException or ObjectDisposedException) { throw Translate(e, "command"); }
        var result = new CommandResult(cmd.ExitStatus ?? -1, cmd.Result, cmd.Error);
        if (result.Error.Length > 0) Context.Log.Error(result.Error.TrimEnd());
        return result;
    }

    protected async Task<string> RunCheckedAsync(string command, CancellationToken ct)
    {
        var result = await RunAsync(command, ct).ConfigureAwait(false);
        if (result.ExitCode == 0) return result.Output;
        var message = result.Error.Trim();
        throw new FileSystemException(message.Length > 0 ? message : $"The command failed with exit code {result.ExitCode}.");
    }

    protected static string Q(string path) => RemotePath.ShellQuote(path);

    public override Task<CommandResult> ExecuteAsync(string command, string? workingDirectory, CancellationToken ct = default) =>
        RunAsync(workingDirectory == null ? command : $"cd {Q(workingDirectory)} && {command}", ct, prepareEnvironment: false);

    public override async Task<IShell> OpenShellAsync(string? directory, int columns, int rows, CancellationToken ct = default)
    {
        var client = await GetShellAsync(ct).ConfigureAwait(false);
        SshShell shell;
        try { shell = new SshShell(client, ShellEnvironment.Open(client, columns, rows), TextEncoding is not UTF8Encoding); }
        catch (Exception e) when (e is SshConnectionException or InvalidOperationException or IOException) { throw Translate(e, "terminal"); }
        catch (SshException e) { throw new FileSystemException(L.F($"The server does not allow a terminal. {e.Message}"), e); }
        Context.Log.Info("A terminal is open.");
        // The space keeps the line out of the history of most shells.
        if (directory != null) shell.Write(Encoding.UTF8.GetBytes($" cd {Q(directory)}\r"));
        return shell;
    }

    public override async Task CopyAsync(FileItem source, string to, CancellationToken ct = default) =>
        await RunCheckedAsync($"cp -p -r -f {Q(source.FullPath)} {Q(to)}", ct).ConfigureAwait(false);

    public override async Task<string> ChecksumAsync(string path, string algorithm, CancellationToken ct = default)
    {
        var tool = algorithm.ToLowerInvariant().Replace("-", "") switch
        {
            "md5" => "md5sum", "sha1" => "sha1sum", "sha224" => "sha224sum", "sha256" => "sha256sum", "sha384" => "sha384sum", "sha512" => "sha512sum",
            _ => throw new FileSystemException(L.F($"Checksum algorithm '{algorithm}' is not supported.")),
        };
        var output = await RunCheckedAsync($"{tool} {Q(path)}", ct).ConfigureAwait(false);
        return output.TrimStart('\\').Split(' ', 2)[0].Trim();
    }

    public override async Task<SpaceInfo?> GetSpaceAsync(string path, CancellationToken ct = default)
    {
        var result = await RunAsync($"df -kP {Q(path)}", ct).ConfigureAwait(false);
        var fields = result.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries).LastOrDefault()?.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return fields is { Length: >= 4 } && long.TryParse(fields[1], out var total) && long.TryParse(fields[2], out var used) && long.TryParse(fields[3], out var available)
            ? new SpaceInfo(total << 10, (total - used) << 10, available << 10) : null;
    }

    public override IReadOnlyList<InfoLine> GetInfo()
    {
        var info = ConnectionInfo;
        if (info == null) return [];
        return
        [
            new("Session protocol", Description), new("SSH implementation", info.ServerVersion ?? ""), new("Encryption algorithm", info.CurrentServerEncryption ?? ""),
            new("Key exchange", info.CurrentKeyExchangeAlgorithm ?? ""), new("Host key algorithm", info.CurrentHostKeyAlgorithm ?? ""),
            new("Integrity", info.CurrentServerHmacAlgorithm ?? ""), new("Compression", info.CurrentServerCompressionAlgorithm ?? "none"),
        ];
    }

    protected abstract ConnectionInfo? ConnectionInfo { get; }

    protected static Exception Translate(Exception e, string path) => e switch
    {
        SftpPathNotFoundException => new RemoteFileNotFoundException(path, e),
        SftpPermissionDeniedException => new FileSystemException(L.F($"Permission denied: '{path}'."), e),
        SshConnectionException or ObjectDisposedException or System.Net.Sockets.SocketException => new ConnectionLostException("The connection to the server was lost.", e),
        SshOperationTimeoutException => new ConnectionLostException("The server did not respond in time.", e),
        SshException { Message: "Failure" } => new FileSystemException(L.F($"The server reported a general failure for '{path}'. The target may already exist, or the disk may be full."), e),
        SshException or ScpException => new FileSystemException($"{e.Message} ('{path}')", e),
        _ => e,
    };

    public override async ValueTask DisposeAsync()
    {
        ShellClient?.Dispose();
        await Connector.DisposeAsync().ConfigureAwait(false);
        GC.SuppressFinalize(this);
    }
}
