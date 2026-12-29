using SuperSFTP.Core.Config;
using SuperSFTP.Core.Files;
using SuperSFTP.Core.FileSystems;

namespace SuperSFTP.Core;

/// <summary>An open connection to a site: the browsing connection, its listing cache, and a way to open more.</summary>
public sealed class Session : IAsyncDisposable
{
    private readonly Dictionary<string, IReadOnlyList<FileItem>> _cache = [];
    private readonly CancellationTokenSource _closed = new();

    public SessionData Data { get; }
    public SessionLog Log { get; }
    public IFileSystem FileSystem { get; }
    public ConnectionContext Context { get; }
    public string HomeDirectory { get; private set; } = "/";
    public bool IsConnected => FileSystem.IsConnected;
    private readonly ConfigStore _config;

    public Session(SessionData data, ConfigStore config, IInteraction interaction)
    {
        _config = config;
        Data = data.Clone();
        var limit = config.LogLimit ?? (config.Settings.LogMaxSize * 1024L, config.Settings.LogMaxCount);
        Log = new SessionLog { MaxSize = limit.Size, MaxCount = limit.Count };
        if (config.Settings.LogToFile)
        {
            try { Log.OpenFile(ExpandLogPath(config.Settings.LogPath, data), config.Settings.LogAppend); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Log.Error($"Cannot write the log file. {e.Message}"); }
        }
        Context = new ConnectionContext(Data, interaction, config, Log);
        FileSystem = Create(Context);
    }

    public static string ExpandLogPath(string path, SessionData data)
    {
        string Safe(string s) => LocalFileSystem.ToValidName(s);
        var now = DateTime.Now;
        return path.Replace("!S", Safe(data.DisplayName)).Replace("!@", Safe(data.HostName)).Replace("!Y", now.ToString("yyyy")).Replace("!M", now.ToString("MM"))
            .Replace("!D", now.ToString("dd")).Replace("!T", now.ToString("HHmmss")).Replace("!P", Environment.ProcessId.ToString()).Replace("!!", "!");
    }

    private readonly EncryptedFileSystem.NameCache _encryptedNames = new();

    private IFileSystem Create(ConnectionContext context)
    {
        IFileSystem fs = context.Data.FSProtocol switch
        {
            FileProtocol.Scp => new ScpFileSystem(context),
            FileProtocol.Ftp => new FtpFileSystem(context),
            FileProtocol.WebDav => new WebDavFileSystem(context),
            FileProtocol.S3 => new S3FileSystem(context),
            _ => new SftpFileSystem(context),
        };
        return context.Data.EncryptKey.Length > 0 ? new EncryptedFileSystem(fs, new FileCipher(context.Data.EncryptKey), _encryptedNames, plainLevels: fs is S3FileSystem ? 1 : 0) : fs;
    }

    public async Task ConnectAsync(CancellationToken ct = default)
    {
        await FileSystem.ConnectAsync(ct).ConfigureAwait(false);
        HomeDirectory = await FileSystem.GetHomeDirectoryAsync(ct).ConfigureAwait(false);
        ClearCache();
        if (!_keepAliveStarted && Data.IsSsh && Data.PingType == PingKind.DummyCommand && Data.PingInterval > 0) { _keepAliveStarted = true; _ = KeepAliveAsync(); }
    }

    private bool _keepAliveStarted;

    private async Task KeepAliveAsync()
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(Data.PingInterval));
        try
        {
            while (await timer.WaitForNextTickAsync(_closed.Token).ConfigureAwait(false))
            {
                try { if (IsConnected) await FileSystem.KeepAliveAsync(_closed.Token).ConfigureAwait(false); }
                catch (FileSystemException e) { Log.Error(e.Message); }
            }
        }
        catch (OperationCanceledException) { }
    }

    /// <summary>Another connection with the same settings, for background work.</summary>
    public async Task<IFileSystem> OpenAnotherAsync(IInteraction? interaction = null, CancellationToken ct = default)
    {
        var context = new ConnectionContext(Data, interaction ?? Context.Interaction, _config, Log) { AcceptedPassword = Context.AcceptedPassword, AcceptedPassphrase = Context.AcceptedPassphrase };
        var fs = Create(context);
        try { await fs.ConnectAsync(ct).ConfigureAwait(false); return fs; }
        catch { await fs.DisposeAsync().ConfigureAwait(false); throw; }
    }

    public async Task<IReadOnlyList<FileItem>> ListAsync(string directory, bool refresh, CancellationToken ct = default)
    {
        directory = RemotePath.TrimEnd(directory);
        if (!refresh && Data.CacheDirectories) lock (_cache) if (_cache.TryGetValue(directory, out var cached)) return cached;
        var items = await FileSystem.ListAsync(directory, ct).ConfigureAwait(false);
        lock (_cache) _cache[directory] = items;
        return items;
    }

    public void ClearCache() { lock (_cache) _cache.Clear(); }

    /// <summary>Forgets a folder and everything below it.</summary>
    public void Invalidate(string directory)
    {
        lock (_cache) foreach (var key in _cache.Keys.Where(k => RemotePath.IsSameOrUnder(k, directory)).ToList()) _cache.Remove(key);
    }

    /// <summary>Resolves the text a user typed, including "~" and relative paths.</summary>
    public string ResolvePath(string path, string current)
    {
        if (path is "~" or "") return HomeDirectory;
        if (path.StartsWith("~/", StringComparison.Ordinal)) return RemotePath.Combine(HomeDirectory, path[2..]);
        return RemotePath.Combine(current, path);
    }

    public string? RecycleBinPath => Data.RecycleBinPath.Length == 0 ? null : ResolvePath(Data.RecycleBinPath, HomeDirectory);
    public string? DeleteRecycleBin => Data.DeleteToRecycleBin ? RecycleBinPath : null;
    public string? OverwriteRecycleBin => Data.OverwrittenToRecycleBin ? RecycleBinPath : null;

    public async ValueTask DisposeAsync()
    {
        await _closed.CancelAsync().ConfigureAwait(false);
        await FileSystem.DisposeAsync().ConfigureAwait(false);
        Log.Dispose();
    }
}
