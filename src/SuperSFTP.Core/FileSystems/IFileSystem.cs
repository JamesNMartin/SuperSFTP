using SuperSFTP.Core.Config;
using SuperSFTP.Core.Files;

namespace SuperSFTP.Core.FileSystems;

[Flags]
public enum Capability
{
    None = 0,
    Permissions = 1 << 0, Owner = 1 << 1, SetModified = 1 << 2, SymbolicLinks = 1 << 3, HardLinks = 1 << 4,
    Rename = 1 << 5, ServerCopy = 1 << 6, Commands = 1 << 7, Checksum = 1 << 8, SpaceInfo = 1 << 9,
    ResumeDownload = 1 << 10, ResumeUpload = 1 << 11, Locking = 1 << 12, FileUrl = 1 << 13,
    /// <summary>Uploads can go to a temporary name and be renamed into place.</summary>
    AtomicUpload = 1 << 14,
    /// <summary>One connection can serve several operations at once.</summary>
    Concurrent = 1 << 15,
}

public sealed record AttributeChange
{
    public Permissions? Permissions { get; init; }
    public string? Owner { get; init; }
    public string? Group { get; init; }
    public DateTime? Modified { get; init; }
    public FileAttributes? LocalAttributes { get; init; }
}

public sealed record CommandResult(int ExitCode, string Output, string Error);
public sealed record SpaceInfo(long Total, long Free, long? Available = null);
public sealed record InfoLine(string Name, string Value);

/// <summary>Thrown for expected failures, with a message that can be shown to the user as it is.</summary>
public class FileSystemException(string message, Exception? inner = null) : IOException(message, inner);
public sealed class RemoteFileNotFoundException(string path, Exception? inner = null) : FileSystemException(L.F($"File or folder '{path}' does not exist."), inner);
public sealed class ConnectionLostException(string message, Exception? inner = null) : FileSystemException(message, inner);
public sealed class AuthenticationFailedException(string message, Exception? inner = null) : FileSystemException(message, inner);

/// <summary>Can read a part of a file, so that several connections can share it.</summary>
public interface IRangeSource
{
    Task DownloadRangeAsync(string path, Stream destination, long offset, long length, CancellationToken ct = default);
}

/// <summary>A connected (or local) file system. Paths are absolute, in the file system's own syntax.</summary>
public interface IFileSystem : IAsyncDisposable
{
    bool IsLocal { get; }
    Capability Capabilities { get; }
    bool IsConnected { get; }
    string Description { get; }

    Task ConnectAsync(CancellationToken ct = default);
    Task<string> GetHomeDirectoryAsync(CancellationToken ct = default);
    string Combine(string directory, string name);
    string? GetParent(string path);
    string GetName(string path);

    Task<IReadOnlyList<FileItem>> ListAsync(string directory, CancellationToken ct = default);
    /// <summary>Null when the path does not exist.</summary>
    Task<FileItem?> StatAsync(string path, CancellationToken ct = default);
    Task CreateDirectoryAsync(string path, CancellationToken ct = default);
    /// <summary>Deletes one file, link or empty folder.</summary>
    Task DeleteAsync(FileItem item, CancellationToken ct = default);
    /// <summary>Renames, replacing an existing target file.</summary>
    Task RenameAsync(string from, string to, CancellationToken ct = default);
    /// <summary>Copies a file on the server, without transferring it.</summary>
    Task CopyAsync(FileItem source, string to, CancellationToken ct = default);
    Task CreateLinkAsync(string linkPath, string target, bool symbolic, CancellationToken ct = default);
    Task SetAttributesAsync(string path, AttributeChange change, CancellationToken ct = default);

    /// <summary>Writes the file's content from <paramref name="offset"/> on.</summary>
    Task DownloadAsync(string path, Stream destination, long offset, CancellationToken ct = default);
    /// <summary>Writes the stream to the file, from <paramref name="offset"/> on; offset 0 replaces the file.</summary>
    Task UploadAsync(Stream source, string path, long offset, long length, CancellationToken ct = default);

    Task<CommandResult> ExecuteAsync(string command, string? workingDirectory, CancellationToken ct = default);
    /// <summary>Starts a shell that stays, in a folder or else where the server puts it.</summary>
    Task<IShell> OpenShellAsync(string? directory, int columns, int rows, CancellationToken ct = default) => throw new FileSystemException("There is no terminal here.");
    Task<string> ChecksumAsync(string path, string algorithm, CancellationToken ct = default);
    Task<SpaceInfo?> GetSpaceAsync(string path, CancellationToken ct = default);
    Task KeepAliveAsync(CancellationToken ct = default);
    IReadOnlyList<InfoLine> GetInfo();
    string? GetPublicUrl(string path, TimeSpan validity);
    Task LockAsync(string path, bool locked, CancellationToken ct = default);
}

/// <summary>Defaults for what most protocols cannot do.</summary>
public abstract class RemoteFileSystem : IFileSystem
{
    public bool IsLocal => false;
    public abstract Capability Capabilities { get; }
    public abstract bool IsConnected { get; }
    public abstract string Description { get; }
    public string Combine(string directory, string name) => RemotePath.Combine(directory, name);
    public string? GetParent(string path) => path is "/" or "" ? null : RemotePath.GetDirectory(path);
    public string GetName(string path) => RemotePath.GetFileName(path);

    public abstract Task ConnectAsync(CancellationToken ct = default);
    public abstract Task<string> GetHomeDirectoryAsync(CancellationToken ct = default);
    public abstract Task<IReadOnlyList<FileItem>> ListAsync(string directory, CancellationToken ct = default);
    public abstract Task<FileItem?> StatAsync(string path, CancellationToken ct = default);
    public abstract Task CreateDirectoryAsync(string path, CancellationToken ct = default);
    public abstract Task DeleteAsync(FileItem item, CancellationToken ct = default);
    public abstract Task RenameAsync(string from, string to, CancellationToken ct = default);
    public abstract Task DownloadAsync(string path, Stream destination, long offset, CancellationToken ct = default);
    public abstract Task UploadAsync(Stream source, string path, long offset, long length, CancellationToken ct = default);
    public abstract ValueTask DisposeAsync();

    protected FileSystemException Unsupported(string what) => new(L.F($"{L.T(what)} is not supported over {Description}."));
    public virtual Task CopyAsync(FileItem source, string to, CancellationToken ct = default) => throw Unsupported("Copying files on the server");
    public virtual Task CreateLinkAsync(string linkPath, string target, bool symbolic, CancellationToken ct = default) => throw Unsupported("Creating links");
    public virtual Task SetAttributesAsync(string path, AttributeChange change, CancellationToken ct = default) => throw Unsupported("Changing file attributes");
    public virtual Task<CommandResult> ExecuteAsync(string command, string? workingDirectory, CancellationToken ct = default) => throw Unsupported("Executing commands");
    public virtual Task<IShell> OpenShellAsync(string? directory, int columns, int rows, CancellationToken ct = default) => throw Unsupported("Opening a terminal");
    public virtual Task<string> ChecksumAsync(string path, string algorithm, CancellationToken ct = default) => throw Unsupported("Calculating checksums");
    public virtual Task<SpaceInfo?> GetSpaceAsync(string path, CancellationToken ct = default) => Task.FromResult<SpaceInfo?>(null);
    public virtual Task KeepAliveAsync(CancellationToken ct = default) => Task.CompletedTask;
    public virtual IReadOnlyList<InfoLine> GetInfo() => [];
    public virtual string? GetPublicUrl(string path, TimeSpan validity) => null;
    public virtual Task LockAsync(string path, bool locked, CancellationToken ct = default) => throw Unsupported("Locking files");

    protected static bool IsHidden(string name) => name.StartsWith('.') && name != "..";
}

public enum TrustAnswer { Reject, Once, Always }
public sealed record Prompt(string Label, bool Echo, string Default = "");
public sealed record TrustQuestion(string Host, string KeyKind, string Fingerprint, string Details, bool Changed);

/// <summary>Questions a connection may need to ask. The UI, the console and the queue each answer in their own way.</summary>
public interface IInteraction
{
    /// <summary>One answer per prompt, or null when cancelled.</summary>
    Task<string[]?> PromptAsync(string title, string instructions, IReadOnlyList<Prompt> prompts, CancellationToken ct);
    Task<TrustAnswer> ConfirmTrustAsync(TrustQuestion question, CancellationToken ct);
    void Banner(string text);
}

/// <summary>Never prompts and trusts only what is already trusted.</summary>
public sealed class NoInteraction : IInteraction
{
    public static NoInteraction Instance { get; } = new();
    public Task<string[]?> PromptAsync(string title, string instructions, IReadOnlyList<Prompt> prompts, CancellationToken ct) => Task.FromResult<string[]?>(null);
    public Task<TrustAnswer> ConfirmTrustAsync(TrustQuestion question, CancellationToken ct) => Task.FromResult(TrustAnswer.Reject);
    public void Banner(string text) { }
}

/// <summary>Shared by the connections of one session: its settings, how to ask, what to trust and where to log.</summary>
public sealed class ConnectionContext(SessionData data, IInteraction interaction, ConfigStore config, SessionLog log)
{
    public SessionData Data { get; } = data;
    public IInteraction Interaction { get; } = interaction;
    public ConfigStore Config { get; } = config;
    public SessionLog Log { get; } = log;

    /// <summary>Password that worked, so more connections of the same session need not ask again.</summary>
    public string? AcceptedPassword { get; set; }
    public string? AcceptedPassphrase { get; set; }
    /// <summary>Key or certificate the server showed last.</summary>
    public string ServerFingerprint { get; private set; } = "";
    private readonly HashSet<string> _trustedOnce = [];
    private int _questions;

    /// <summary>The limit for reaching the server and for each step of the login.</summary>
    public TimeSpan ConnectTimeout => TimeSpan.FromSeconds(Math.Max(5, Data.Timeout));

    /// <summary>Whether the connection waits for the user, whose time does not count against <see cref="ConnectTimeout"/>.</summary>
    public bool IsAsking => Volatile.Read(ref _questions) > 0;

    public async Task<T> AskAsync<T>(Func<IInteraction, Task<T>> question)
    {
        Interlocked.Increment(ref _questions);
        try { return await question(Interaction).ConfigureAwait(false); }
        finally { Interlocked.Decrement(ref _questions); }
    }

    /// <summary>Checks a fingerprint against the session, then the store, then asks.</summary>
    public async Task<bool> CheckTrustAsync(string host, int port, string kind, string fingerprint, string details, string expected, CancellationToken ct)
    {
        ServerFingerprint = fingerprint;
        // "acceptnew" trusts a server that is met for the first time, and none that has changed.
        var acceptNew = expected.Trim().Equals("acceptnew", StringComparison.OrdinalIgnoreCase);
        if (expected.Length > 0 && !acceptNew)
        {
            var match = expected.Split(['\n'], StringSplitOptions.RemoveEmptyEntries).Any(e => e.Trim() == "*" || Same(e, fingerprint));
            if (match) return true;
            Log.Error($"{kind} fingerprint {fingerprint} does not match the one configured for the session.");
            return false;
        }
        var key = $"{kind.Split(' ')[0]}:{host.ToLowerInvariant()}:{port}";
        lock (_trustedOnce) if (_trustedOnce.Contains(key + fingerprint)) return true;
        if (Config.IsTrusted(key, fingerprint)) return true;
        var changed = Config.TrustedKeys.ContainsKey(key);
        if (acceptNew)
        {
            if (changed) Log.Error($"{kind} fingerprint {fingerprint} is not the one that was accepted earlier.");
            else Config.Trust(key, fingerprint, false);
            return !changed;
        }
        var answer = await AskAsync(i => i.ConfirmTrustAsync(new(port == 0 ? host : $"{host}:{port}", kind, fingerprint, details, changed), ct)).ConfigureAwait(false);
        if (answer == TrustAnswer.Always) Config.Trust(key, fingerprint, changed);
        if (answer == TrustAnswer.Once) lock (_trustedOnce) _trustedOnce.Add(key + fingerprint);
        return answer != TrustAnswer.Reject;
    }

    /// <summary>Compares fingerprints ignoring an algorithm prefix, key type, padding and URL-safe spelling.</summary>
    internal static bool Same(string expected, string actual)
    {
        static string Core(string f)
        {
            f = f.Trim().TrimEnd('=');
            if (f.LastIndexOf(' ') is >= 0 and var space) f = f[(space + 1)..];
            if (f.StartsWith("SHA256:", StringComparison.OrdinalIgnoreCase)) f = f[7..];
            if (f.StartsWith("MD5:", StringComparison.OrdinalIgnoreCase)) f = f[4..];
            f = f.Replace('_', '/').Replace('-', '+');
            // "ssh-ed25519-255-<base64>": keep the fingerprint itself, which has a fixed length.
            return f.Contains(':') ? f.ToLowerInvariant() : f.Length > 43 && f[^44] == '+' ? f[^43..] : f;
        }
        var (a, b) = (Core(expected), Core(actual));
        if (a.Contains('+') && a.Length == 47) a = a.Replace('+', ':').ToLowerInvariant();
        return a == b;
    }
}
