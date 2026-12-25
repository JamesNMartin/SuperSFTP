using System.Collections.Concurrent;
using System.Globalization;
using System.IO.Pipelines;
using System.Reflection;
using System.Runtime.InteropServices;
using SuperSFTP.Core.Config;
using SuperSFTP.Core.Files;
using SuperSFTP.Core.FileSystems;
using SuperSFTP.Core.Scripting;
using SuperSFTP.Core.Sync;
using SuperSFTP.Core.Transfer;

namespace SuperSFTP.Automation;

public delegate void FileTransferredEventHandler(object sender, TransferEventArgs e);
public delegate void FileTransferProgressEventHandler(object sender, FileTransferProgressEventArgs e);
public delegate void FailedEventHandler(object sender, FailedEventArgs e);
public delegate void OutputDataReceivedEventHandler(object sender, OutputDataReceivedEventArgs e);
public delegate void QueryReceivedEventHandler(object sender, QueryReceivedEventArgs e);

/// <summary>
/// A connection to a server, with the methods of WinSCP's .NET assembly. Unlike there no other program runs in the
/// background. All events are raised on the thread that called the method.
/// </summary>
[Guid("0B1D2E9E-6C35-4B0C-9C2D-5F0D8E4A7A01"), ProgId("SuperSFTP.Session")]
public sealed class Session : IDisposable
{
    private readonly Lock _lock = new();
    private readonly Host _host;
    private readonly ActionLog _log;
    private readonly List<string> _rawConfiguration = [];
    private readonly Dictionary<string, object> _handlers = new(StringComparer.OrdinalIgnoreCase);
    private ScriptEngine? _engine;
    private BlockingCollection<Action>? _work;
    private CancellationTokenSource? _running;
    private DownloadStream? _download;
    private OperationResultBase? _result;
    private long _activity;
    private bool _busy, _disposed;
    private volatile bool _aborted;
    private TimeSpan _reconnect = TimeSpan.FromMinutes(2), _timeout = TimeSpan.FromMinutes(1);

    public Session() => (_host, _log) = (new Host(this), new ActionLog(this));

    // ---- Settings, to be made before Open ----

    /// <summary>There is no other program to run; kept so that existing code compiles.</summary>
    public string? ExecutablePath { get; set => field = Before(value); }
    public bool DisableVersionCheck { get; set; }
    /// <summary>Switches of the console program that concern the configuration, such as /rawconfig or /logsize.</summary>
    public string? AdditionalExecutableArguments { get; set => field = Before(value); }
    /// <summary>True ignores the sites, settings and trusted host keys that the user has saved.</summary>
    public bool DefaultConfiguration { get; set => field = Before(value); } = true;
    /// <summary>The folder of the configuration, when <see cref="DefaultConfiguration"/> is off. Empty for the user's own.</summary>
    public string? IniFilePath { get; set => field = Before(value); }
    public string? SessionLogPath { get; set => field = Before(value); }
    public string? XmlLogPath { get; set => field = Before(value); }
    public bool XmlLogPreserve { get; set => field = Before(value); }
    /// <summary>A log of the calls of this object.</summary>
    public string? DebugLogPath { get; set => field = Before(value); }
    public int DebugLogLevel { get; set; }

    /// <summary>How long to try to reconnect. <see cref="TimeSpan.MaxValue"/> for no limit, zero for never.</summary>
    [ComVisible(false)] public TimeSpan ReconnectTime { get => _reconnect; set { ArgumentOutOfRangeException.ThrowIfLessThan(value, TimeSpan.Zero); _reconnect = Before(value); } }
    /// <summary>The same in milliseconds; -1 for no limit.</summary>
    public int ReconnectTimeInMilliseconds
    {
        get => _reconnect == TimeSpan.MaxValue ? -1 : (int)Math.Min(int.MaxValue, _reconnect.TotalMilliseconds);
        set => ReconnectTime = value == -1 ? TimeSpan.MaxValue : TimeSpan.FromMilliseconds(value);
    }
    /// <summary>How long nothing at all may happen before a method gives up with a <see cref="TimeoutException"/>.</summary>
    [ComVisible(false)] public TimeSpan Timeout { get => _timeout; set => _timeout = value > TimeSpan.Zero ? value : throw new ArgumentOutOfRangeException(nameof(value)); }
    public int TimeoutInMilliseconds { get => (int)Math.Min(int.MaxValue, _timeout.TotalMilliseconds); set => Timeout = TimeSpan.FromMilliseconds(value); }

    // ---- State ----

    /// <summary>What the console program would have shown.</summary>
    public StringCollection Output { get; private set; } = new();
    public bool Opened => _engine?.ActiveSession != null;
    /// <summary>The remote directory that relative paths start from.</summary>
    public string HomePath => Engine.RemoteDirectory;

    public event FileTransferredEventHandler? FileTransferred;
    public event FileTransferProgressEventHandler? FileTransferProgress;
    public event FailedEventHandler? Failed;
    public event OutputDataReceivedEventHandler? OutputDataReceived;
    /// <summary>Without a handler all questions are answered with no, and files that fail are skipped.</summary>
    public event QueryReceivedEventHandler? QueryReceived;

    /// <summary>
    /// For scripts, which cannot subscribe to events of a program without a type library. The handler is called with the
    /// session and the object that describes the event. Null takes it off.
    /// </summary>
    /// <param name="eventName">FileTransferred, FileTransferProgress, Failed, OutputDataReceived or QueryReceived.</param>
    /// <param name="handler">In VBScript the result of GetRef, in JScript a function.</param>
    public void SetEventHandler(string eventName, object? handler)
    {
        if (typeof(Session).GetEvent(eventName, BindingFlags.IgnoreCase | BindingFlags.Public | BindingFlags.Instance) == null) throw new ArgumentException($"There is no event '{eventName}'.", nameof(eventName));
        if (handler is null or DBNull) _handlers.Remove(eventName); else _handlers[eventName] = handler;
    }

    /// <summary>Set in the COM server, where handlers belong to another program.</summary>
    internal static Func<object, object>? ForHandlers { get; set; }

    private bool Watched(string name, Delegate? handler) => handler != null || _handlers.ContainsKey(name);

    private void Call(string name, EventArgs e)
    {
        if (!_handlers.TryGetValue(name, out var handler)) return;
        try { handler.GetType().InvokeMember("[DISPID=0]", BindingFlags.InvokeMethod, null, handler, ForHandlers == null ? [this, e] : [ForHandlers(this), ForHandlers(e)], CultureInfo.InvariantCulture); }
        catch (TargetInvocationException x) when (x.InnerException != null) { throw new SessionLocalException($"The handler of {name} failed. {x.InnerException.Message}", x.InnerException); }
    }

    // ---- Opening and closing ----

    public void Open(SessionOptions sessionOptions)
    {
        ArgumentNullException.ThrowIfNull(sessionOptions);
        using var call = Enter("Open");
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_aborted) throw new SessionLocalException("The session was aborted.");
        if (Opened) throw new InvalidOperationException("The session is already open.");
        var data = sessionOptions.ToSession(DefaultConfiguration);
        if (_engine != null) Run("close", async _ => { await _engine.DisposeAsync().ConfigureAwait(false); return true; });
        _engine = null;
        Output = new();
        var engine = new ScriptEngine(Configuration(), _host)
        {
            Xml = _log, LogPath = string.IsNullOrEmpty(SessionLogPath) ? null : SessionLogPath, Confirm = false,
            // With somebody to ask the questions come through the host; without, the answer is always no.
            Batch = Watched(nameof(QueryReceived), QueryReceived) ? BatchMode.Off : BatchMode.On,
            ReconnectTime = _reconnect == TimeSpan.MaxValue ? null : _reconnect,
        };
        engine.Progressed += OnProgress;
        _log.Open(string.IsNullOrEmpty(XmlLogPath) ? null : XmlLogPath, XmlLogPreserve);
        _engine = engine;
        try
        {
            Run("open", async ct =>
            {
                await engine.OpenAsync(data, ct).ConfigureAwait(false);
                engine.ActiveSession!.Log.LineAdded += _ => Alive();
                return true;
            });
        }
        catch
        {
            _engine = null;
            _log.Dispose();
            throw;
        }
    }

    private ConfigStore Configuration()
    {
        var arguments = ScriptText.Split(AdditionalExecutableArguments ?? "");
        if (DefaultConfiguration) arguments.Add("/ini=nul");
        else if (!string.IsNullOrEmpty(IniFilePath)) arguments.Add($"/ini={IniFilePath}");
        if (_rawConfiguration.Count > 0) arguments.AddRange(["/rawconfig", .. _rawConfiguration]);
        try { return ProgramArguments.OpenConfig(ProgramArguments.Parse(arguments)); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ScriptException) { throw new SessionLocalException(e.Message, e); }
    }

    /// <summary>Sets a preference for this session only, as the switch /rawconfig does.</summary>
    public void AddRawConfiguration(string setting, string value) => _rawConfiguration.Add(Before($"{setting}={value}"));

    /// <summary>The object can be opened again afterwards.</summary>
    public void Close()
    {
        using var call = Enter("Close");
        CloseEngine();
    }

    private void CloseEngine()
    {
        if (Interlocked.Exchange(ref _engine, null) is not { } engine) return;
        try { Run("close", async _ => { await engine.DisposeAsync().ConfigureAwait(false); return true; }); }
        finally { _log.Dispose(); }
    }

    /// <summary>Breaks off what is going on. Can be called on any thread, and in an event handler. The session cannot be used again.</summary>
    public void Abort()
    {
        _aborted = true;
        try { _running?.Cancel(); } catch (ObjectDisposedException) { }
    }

    public void Dispose()
    {
        if (_disposed) return;
        if (_busy && _lock.IsHeldByCurrentThread) throw new InvalidOperationException("A handler of an event cannot dispose of the session.");
        _download?.Dispose();
        using var call = Enter("Dispose");
        _disposed = true;
        _aborted = false;
        CloseEngine();
    }

    private ScriptEngine Engine
    {
        get
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_aborted) throw new SessionLocalException("The session was aborted.");
            return Opened ? _engine! : throw new InvalidOperationException("The session is not open.");
        }
    }

    private T Before<T>(T value) => Opened ? throw new InvalidOperationException("Set this before the session is opened.") : value;

    // ---- Running commands ----

    private sealed class Entered(Session session) : IDisposable { public void Dispose() { session._busy = false; session._lock.Exit(); } }

    private Entered Enter(string call)
    {
        // Other threads wait for their turn. A handler of an event would wait for itself.
        if (_lock.IsHeldByCurrentThread) throw new InvalidOperationException("A handler of an event cannot call methods of the session.");
        _lock.Enter();
        if (_download is { Ended: false }) { _lock.Exit(); throw new InvalidOperationException("Close the stream of the last GetFile first."); }
        _busy = true;
        Debug(call);
        return new(this);
    }

    private void Debug(string text)
    {
        if (string.IsNullOrEmpty(DebugLogPath)) return;
        File.AppendAllText(Environment.ExpandEnvironmentVariables(DebugLogPath), $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] [{Environment.CurrentManagedThreadId:x4}] {text}{Environment.NewLine}");
    }

    private void Alive() => Interlocked.Exchange(ref _activity, Environment.TickCount64);
    private void Post(Action action) { try { _work?.Add(action); } catch (InvalidOperationException) { } }

    /// <summary>Runs work in the background, while the calling thread raises the events.</summary>
    private T Run<T>(string what, Func<CancellationToken, Task<T>> run)
    {
        using var work = new BlockingCollection<Action>();
        using var cancel = new CancellationTokenSource();
        (_work, _running) = (work, cancel);
        Alive();
        if (_aborted && what != "close") cancel.Cancel();
        try
        {
            var task = Task.Run(() => run(cancel.Token));
            _ = task.ContinueWith(_ => work.CompleteAdding(), TaskScheduler.Default);
            var late = false;
            Exception? handlerFailed = null;
            while (!work.IsCompleted)
            {
                if (work.TryTake(out var action, 250))
                {
                    try { action(); }
                    catch (Exception e) { handlerFailed ??= e; cancel.Cancel(); }
                    Alive();
                }
                else if (!late && Environment.TickCount64 - Interlocked.Read(ref _activity) > _timeout.TotalMilliseconds) { late = true; cancel.Cancel(); }
            }
            if (handlerFailed != null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(handlerFailed);
            try
            {
                var result = task.GetAwaiter().GetResult();
                return late ? throw new OperationCanceledException() : result;
            }
            catch (Exception) when (late) { throw new TimeoutException($"Nothing happened for {_timeout.TotalSeconds:0} seconds."); }
            catch (Exception e) when (_aborted) { throw new SessionLocalException("The session was aborted.", e); }
            catch (Exception e) when (e is IOException or OperationCanceledException or ScriptException or UnauthorizedAccessException or System.Net.Sockets.SocketException)
            {
                var reason = e is OperationCanceledException { InnerException: { } inner } ? inner.Message : e.Message;
                throw Debugged(e is ScriptException or UnauthorizedAccessException or OperationCanceledException { InnerException: null } or FileNotFoundException or DirectoryNotFoundException
                    ? new SessionLocalException(reason, e) : new SessionRemoteException(reason, e));
            }
        }
        finally { (_work, _running) = (null, null); }
    }

    private SessionException Debugged(SessionException e) { Debug("Failed: " + e.Message); return e; }

    /// <summary>Runs a command of the scripting language. What it does arrives in the log, and from there in the result.</summary>
    private void Command(OperationResultBase? result, string name, params IEnumerable<string> parameters)
    {
        var engine = Engine;
        List<string> tokens = [name, .. parameters];
        var shown = string.Join(' ', tokens.Select(ScriptText.Quote));
        Debug(shown);
        _result = result;
        _log.Begin();
        try
        {
            var ok = Run(name, ct => engine.RunCommandAsync(tokens, name == "call" ? tokens[1] : "", shown, ct));
            if (_aborted) throw new SessionLocalException("The session was aborted.");
            if (!ok && _running is null && _log.Failures.Count == 0) throw new SessionRemoteException("The command failed.");
        }
        finally { _result = null; }
        // A result collects the failures; methods without one throw them.
        if (result == null && _log.Failures.FirstOrDefault() is { } failure) throw failure;
    }

    private void OnProgress(TransferProgress p, bool download)
    {
        if (p.DoneBytes != _lastBytes) { _lastBytes = p.DoneBytes; Alive(); }
        if (!Watched(nameof(FileTransferProgress), FileTransferProgress)) return;
        var e = new FileTransferProgressEventArgs
        {
            Side = download ? ProgressSide.Remote : ProgressSide.Local, FileName = p.Source.Length > 0 ? p.Source : p.CurrentFile, Directory = p.Target, FileProgress = Math.Clamp(p.FileFraction, 0, 1),
            OverallProgress = Math.Clamp(p.TotalBytes > 0 ? (double)p.DoneBytes / p.TotalBytes : p.FileFraction, 0, 1), CPS = (int)Math.Min(int.MaxValue, p.BytesPerSecond),
        };
        Post(() =>
        {
            FileTransferProgress?.Invoke(this, e);
            Call(nameof(FileTransferProgress), e);
            if (e.Cancel) _running?.Cancel();
        });
    }
    private long _lastBytes = -1;

    // ---- Files ----

    public RemoteDirectoryInfo ListDirectory(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        using var call = Enter("ListDirectory");
        return List(path);
    }

    private RemoteDirectoryInfo List(string path)
    {
        var engine = Engine;
        Debug($"ls {path}");
        var info = new RemoteDirectoryInfo();
        var session = engine.ActiveSession!;
        var directory = session.ResolvePath(path.Length == 0 ? "." : path, engine.RemoteDirectory);
        var items = Run("ls", async ct =>
        {
            var found = await session.FileSystem.ListAsync(directory, ct).ConfigureAwait(false);
            _log.Record("ls", [("destination", directory)], files: found);
            return found;
        });
        info.Files.Items.AddRange(items.OrderBy(i => !i.IsParent).ThenBy(i => i.Name, StringComparer.Ordinal).Select(i => new RemoteFileInfo(i)));
        return info;
    }

    /// <summary>Finds files. The folders are read as the results are asked for.</summary>
    /// <param name="mask">Such as *.html; null for all.</param>
    [ComVisible(false)]
    public IEnumerable<RemoteFileInfo> EnumerateRemoteFiles(string path, string? mask, EnumerationOptions options)
    {
        ArgumentNullException.ThrowIfNull(path);
        _ = Engine;
        var matcher = string.IsNullOrEmpty(mask) || mask == "*.*" ? null : new System.Text.RegularExpressions.Regex(
            "^" + System.Text.RegularExpressions.Regex.Escape(mask).Replace(@"\*", ".*").Replace(@"\?", ".") + "$", System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Singleline);
        return Walk(path);

        IEnumerable<RemoteFileInfo> Walk(string folder)
        {
            var all = options.HasFlag(EnumerationOptions.AllDirectories);
            foreach (var file in ListDirectory(folder).Files)
            {
                if (file.IsThisDirectory || file.IsParentDirectory) continue;
                var matches = matcher?.IsMatch(file.Name) ?? true;
                if (file.IsDirectory ? matches && options.HasFlag(EnumerationOptions.MatchDirectories) || !all && options.HasFlag(EnumerationOptions.EnumerateDirectories) && matches || all && options.HasFlag(EnumerationOptions.EnumerateDirectories) : matches) yield return file;
                // Links are not followed: they could lead in a circle.
                if (all && file.FileType == 'D') foreach (var inner in Walk(file.FullName)) yield return inner;
            }
        }
    }

    /// <summary>The same for scripts, as a finished list.</summary>
    public RemoteFileInfoCollection FindRemoteFiles(string path, string? mask = null, EnumerationOptions options = EnumerationOptions.AllDirectories)
    {
        var result = new RemoteFileInfoCollection();
        result.Items.AddRange(EnumerateRemoteFiles(path, mask, options));
        return result;
    }

    public RemoteFileInfo GetFileInfo(string path)
    {
        using var call = Enter("GetFileInfo");
        return Stat(path) ?? throw new SessionRemoteException($"File or folder '{path}' does not exist.");
    }

    private RemoteFileInfo? Stat(string path)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        var engine = Engine;
        Debug($"stat {path}");
        var session = engine.ActiveSession!;
        var item = Run("stat", ct => session.FileSystem.StatAsync(session.ResolvePath(path, engine.RemoteDirectory), ct));
        return item == null ? null : new(item);
    }

    [ComVisible(false)]
    public bool TryGetFileInfo(string path, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out RemoteFileInfo? fileInfo)
    {
        using var call = Enter("TryGetFileInfo");
        return (fileInfo = Stat(path)) != null;
    }

    public bool FileExists(string path) => TryGetFileInfo(path, out _);

    public byte[] CalculateFileChecksum(string algorithm, string path)
    {
        ArgumentException.ThrowIfNullOrEmpty(algorithm);
        ArgumentException.ThrowIfNullOrEmpty(path);
        using var call = Enter("CalculateFileChecksum");
        Command(null, "checksum", "--", algorithm, path);
        return Convert.FromHexString(_log.Value("checksum", "checksum") ?? "");
    }

    public void CreateDirectory(string path) { ArgumentException.ThrowIfNullOrEmpty(path); using var call = Enter("CreateDirectory"); Command(null, "mkdir", "--", path); }

    /// <summary>Moves or renames. The source can be a mask, and the target an operation mask.</summary>
    public void MoveFile(string sourcePath, string targetPath) { using var call = Enter("MoveFile"); Command(null, "mv", "--", sourcePath, targetPath); }
    public void DuplicateFile(string sourcePath, string targetPath) { using var call = Enter("DuplicateFile"); Command(null, "cp", "--", RemotePath.EscapeFileMask(sourcePath), targetPath); }

    /// <summary>Removes the files and directories that match.</summary>
    public RemovalOperationResult RemoveFiles(string path) { ArgumentException.ThrowIfNullOrEmpty(path); using var call = Enter("RemoveFiles"); return Remove(path); }

    /// <summary>Removes one file. Fails for a directory.</summary>
    public RemovalEventArgs RemoveFile(string path)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        using var call = Enter("RemoveFile");
        var result = Remove(path, "-onlyfile");
        result.Check();
        return Only(result.Removals);
    }

    internal void RemoveEntry(string path) { using var call = Enter("RemoveFile"); Remove(RemotePath.EscapeFileMask(path.TrimEnd('/'))).Check(); }
    private RemovalOperationResult Remove(string path, params IEnumerable<string> switches) { var result = new RemovalOperationResult(); Command(result, "rm", [.. switches, "--", path]); return result; }

    /// <summary>Runs a command on the server. A return code other than 0 is a failure.</summary>
    public CommandExecutionResult ExecuteCommand(string command)
    {
        ArgumentException.ThrowIfNullOrEmpty(command);
        using var call = Enter("ExecuteCommand");
        var result = new CommandExecutionResult();
        Command(result, "call", command);
        (result.Output, result.ErrorOutput) = (_log.Value("call", "output") ?? "", _log.Value("call", "erroroutput") ?? "");
        if (_log.Value("call", "exitcode") is { } code) result.ExitCode = int.Parse(code, CultureInfo.InvariantCulture);
        return result;
    }

    // ---- Transfers ----

    /// <summary>Uploads what matches.</summary>
    /// <param name="localPath">A file, a directory or a mask.</param>
    /// <param name="remotePath">A directory with a slash at the end, or an operation mask for the new names.</param>
    public TransferOperationResult PutFiles(string localPath, string remotePath, bool remove = false, TransferOptions? options = null)
    {
        using var call = Enter("PutFiles");
        return Put(localPath, remotePath, remove, options);
    }

    private TransferOperationResult Put(string from, string to, bool remove, TransferOptions? options)
    {
        ArgumentException.ThrowIfNullOrEmpty(from);
        ArgumentException.ThrowIfNullOrEmpty(to);
        var result = new TransferOperationResult();
        Command(result, "put", [.. remove ? ["-delete"] : (string[])[], .. (options ?? new()).ToSwitches(), "--", from, to]);
        return result;
    }

    public TransferOperationResult PutFilesToDirectory(string localDirectory, string remoteDirectory, string? filemask = null, bool remove = false, TransferOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(localDirectory);
        return PutFiles(Path.Combine(localDirectory, string.IsNullOrEmpty(filemask) ? "*" : filemask), RemotePath.AddDirectorySeparator(remoteDirectory), remove, options);
    }

    /// <summary>Uploads one file. Throws when it fails.</summary>
    public TransferEventArgs PutFileToDirectory(string localFilePath, string remoteDirectory, bool remove = false, TransferOptions? options = null)
    {
        if (!File.Exists(localFilePath)) throw new FileNotFoundException($"File '{localFilePath}' does not exist.", localFilePath);
        return Only(PutEntryToDirectory(localFilePath, remoteDirectory, remove, options).Transfers);
    }

    internal TransferOperationResult PutEntryToDirectory(string localPath, string remoteDirectory, bool remove, TransferOptions? options)
    {
        ArgumentException.ThrowIfNullOrEmpty(localPath);
        var result = PutFiles(localPath, RemotePath.AddDirectorySeparator(remoteDirectory), remove, options);
        result.Check();
        return result;
    }

    /// <summary>Uploads what a stream holds.</summary>
    [ComVisible(false)]
    public void PutFile(Stream stream, string remoteFilePath, TransferOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentException.ThrowIfNullOrEmpty(remoteFilePath);
        using var call = Enter("PutFile");
        _host.Input = stream;
        try { var result = Put("-", RemotePath.EscapeOperationMask(remoteFilePath), false, options); result.Check(); Only(result.Transfers); }
        finally { _host.Input = null; }
    }

    /// <summary>Downloads what matches.</summary>
    /// <param name="remotePath">A file, a directory or a mask.</param>
    /// <param name="localPath">A directory with a backslash at the end, or an operation mask for the new names.</param>
    public TransferOperationResult GetFiles(string remotePath, string localPath, bool remove = false, TransferOptions? options = null)
    {
        using var call = Enter("GetFiles");
        return Get(remotePath, localPath, remove, options, false);
    }

    private TransferOperationResult Get(string from, string to, bool remove, TransferOptions? options, bool onlyFile)
    {
        ArgumentException.ThrowIfNullOrEmpty(from);
        ArgumentException.ThrowIfNullOrEmpty(to);
        var result = new TransferOperationResult();
        Command(result, "get", [.. remove ? ["-delete"] : (string[])[], .. (options ?? new()).ToSwitches(), .. onlyFile ? ["-onlyfile"] : (string[])[], "--", from, to]);
        return result;
    }

    public TransferOperationResult GetFilesToDirectory(string remoteDirectory, string localDirectory, string? filemask = null, bool remove = false, TransferOptions? options = null)
    {
        CheckLocalDirectory(localDirectory);
        return GetFiles(RemotePath.Combine(remoteDirectory, string.IsNullOrEmpty(filemask) ? "*" : filemask), Path.TrimEndingDirectorySeparator(localDirectory) + "\\", remove, options);
    }

    /// <summary>Downloads one file. Throws when it fails, or is a directory.</summary>
    public TransferEventArgs GetFileToDirectory(string remoteFilePath, string localDirectory, bool remove = false, TransferOptions? options = null) =>
        Only(GetEntryToDirectory(remoteFilePath, localDirectory, remove, options, true).Transfers);

    internal TransferOperationResult GetEntryToDirectory(string remotePath, string localDirectory, bool remove, TransferOptions? options, bool onlyFile)
    {
        ArgumentException.ThrowIfNullOrEmpty(remotePath);
        CheckLocalDirectory(localDirectory);
        using var call = Enter("GetFileToDirectory");
        // With -onlyfile the name is no mask.
        var result = Get(onlyFile ? remotePath : RemotePath.EscapeFileMask(remotePath), Path.TrimEndingDirectorySeparator(localDirectory) + "\\", remove, options, onlyFile);
        result.Check();
        return result;
    }

    private static void CheckLocalDirectory(string path)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        if (!Directory.Exists(path)) throw new DirectoryNotFoundException($"Local directory '{path}' does not exist.");
    }

    /// <summary>Downloads a file while the stream is read. Close it before the session is used again; closing early breaks the download off.</summary>
    [ComVisible(false)]
    public Stream GetFile(string remoteFilePath, TransferOptions? options = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(remoteFilePath);
        using var call = Enter("GetFile");
        var engine = Engine;
        var session = engine.ActiveSession!;
        var path = session.ResolvePath(remoteFilePath, engine.RemoteDirectory);
        if (Stat(path) is not { } info) throw new SessionRemoteException($"File '{remoteFilePath}' does not exist.");
        if (info.IsDirectory) throw new SessionRemoteException($"'{remoteFilePath}' is a directory.");
        Debug($"get {path} -");
        return _download = new DownloadStream(async (target, ct) =>
        {
            await session.FileSystem.DownloadAsync(path, target, 0, ct).ConfigureAwait(false);
            _log.Record("download", [("filename", path), ("destination", "-"), ("size", info.Length.ToString(CultureInfo.InvariantCulture))]);
        });
    }

    /// <summary>The reading end of a pipe that a download fills.</summary>
    private sealed class DownloadStream : Stream
    {
        private readonly Pipe _pipe = new(new PipeOptions(pauseWriterThreshold: 4 << 20, resumeWriterThreshold: 2 << 20, useSynchronizationContext: false));
        private readonly CancellationTokenSource _stop = new();
        private readonly Stream _reader;
        private readonly Task _work;
        public bool Ended { get; private set; }

        public DownloadStream(Func<Stream, CancellationToken, Task> download)
        {
            _reader = _pipe.Reader.AsStream();
            _work = Task.Run(async () =>
            {
                Exception? failure = null;
                try { await using var target = _pipe.Writer.AsStream(leaveOpen: true); await download(target, _stop.Token).ConfigureAwait(false); }
                catch (Exception e) { failure = e is IOException ? new SessionRemoteException(e.Message, e) : e; }
                await _pipe.Writer.CompleteAsync(failure).ConfigureAwait(false);
            });
        }

        public override bool CanRead => !Ended;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => _reader.Read(buffer, offset, count);
        public override int Read(Span<byte> buffer) => _reader.Read(buffer);
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => _reader.ReadAsync(buffer, offset, count, cancellationToken);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => _reader.ReadAsync(buffer, cancellationToken);
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing && !Ended)
            {
                _stop.Cancel();
                _pipe.Reader.CancelPendingRead();
                _pipe.Reader.Complete();
                _work.ContinueWith(_ => { }, TaskScheduler.Default).Wait();
                Ended = true;
            }
            base.Dispose(disposing);
        }
    }

    private static T Only<T>(ReadOnlyCollection<T> operations) => operations.Count switch
    {
        1 => operations[0],
        0 => throw new InvalidOperationException("The file was not transferred, such as because a file mask leaves it out."),
        _ => throw new InvalidOperationException("More than one file was transferred."),
    };

    // ---- Synchronization ----

    /// <summary>Makes one side like the other.</summary>
    /// <param name="mode">The side that is changed.</param>
    public SynchronizationResult SynchronizeDirectories(SynchronizationMode mode, string localPath, string remotePath, bool removeFiles, bool mirror = false,
        SynchronizationCriteria criteria = SynchronizationCriteria.Time, TransferOptions? options = null)
    {
        using var call = Enter("SynchronizeDirectories");
        var result = new SynchronizationResult();
        Synchronize(result, mode, localPath, remotePath, removeFiles, mirror, criteria, options);
        return result;
    }

    /// <summary>Lists what <see cref="SynchronizeDirectories"/> would do.</summary>
    public ComparisonDifferenceCollection CompareDirectories(SynchronizationMode mode, string localPath, string remotePath, bool removeFiles, bool mirror = false,
        SynchronizationCriteria criteria = SynchronizationCriteria.Time, TransferOptions? options = null)
    {
        using var call = Enter("CompareDirectories");
        Synchronize(null, mode, localPath, remotePath, removeFiles, mirror, criteria, options, "-preview");
        var result = new ComparisonDifferenceCollection();
        static ComparisonFileInfo? Info(FileItem? f) => f == null ? null : new() { FileName = f.FullPath, Length = f.IsDirectory ? 0 : f.Size, LastWriteTime = f.Modified?.ToLocalTime() ?? default };
        foreach (var d in _log.Differences)
        {
            var (local, remote) = (d.Action is SyncAction.DownloadNew or SyncAction.DeleteRemote ? null : d.Local, d.Action is SyncAction.UploadNew or SyncAction.DeleteLocal ? null : d.Remote);
            result.Items.Add(new(localPath, remotePath) { Action = Enum.Parse<SynchronizationAction>(d.Action.ToString()), IsDirectory = (local ?? remote)!.IsDirectory, Local = Info(local), Remote = Info(remote) });
        }
        return result;
    }

    private void Synchronize(OperationResultBase? result, SynchronizationMode mode, string local, string remote, bool delete, bool mirror, SynchronizationCriteria criteria, TransferOptions? options, params IEnumerable<string> more)
    {
        if (!Enum.IsDefined(mode)) throw new ArgumentOutOfRangeException(nameof(mode));
        if (mode == SynchronizationMode.Both && delete) throw new ArgumentException("Files cannot be deleted when both sides are synchronized.");
        if (mode == SynchronizationMode.Both && mirror) throw new ArgumentException("Mirroring does not work when both sides are synchronized.");
        if (mode == SynchronizationMode.Both && criteria != SynchronizationCriteria.Time) throw new ArgumentException("Only the time can be compared when both sides are synchronized.");
        if (options != null && options.OverwriteMode != OverwriteMode.Overwrite) throw new ArgumentException("TransferOptions.OverwriteMode cannot be used for synchronization.");
        ArgumentException.ThrowIfNullOrEmpty(local);
        ArgumentException.ThrowIfNullOrEmpty(remote);
        if (!Directory.Exists(local)) throw new SessionLocalException($"Local directory '{local}' does not exist.");
        var by = criteria == SynchronizationCriteria.None ? "none" : string.Join(',', new[] { SynchronizationCriteria.Time, SynchronizationCriteria.Size, SynchronizationCriteria.Checksum }.Where(c => criteria.HasFlag(c)).Select(c => c.ToString().ToLowerInvariant()));
        Command(result, "synchronize", [mode.ToString().ToLowerInvariant(), .. delete ? ["-delete"] : (string[])[], .. mirror ? ["-mirror"] : (string[])[],
            .. mode == SynchronizationMode.Both ? (string[])[] : [$"-criteria={by}"], .. more, .. (options ?? new()).ToSwitches(), "--", local, remote]);
    }

    // ---- Without a session ----

    /// <summary>Asks a server for the fingerprint of its host key or certificate, without logging in.</summary>
    /// <param name="algorithm">SHA-256 or MD5.</param>
    public string ScanFingerprint(SessionOptions sessionOptions, string algorithm)
    {
        ArgumentNullException.ThrowIfNull(sessionOptions);
        ArgumentException.ThrowIfNullOrEmpty(algorithm);
        using var call = Enter("ScanFingerprint");
        if (Opened) throw new InvalidOperationException("The session is already open.");
        var data = sessionOptions.ToSession(true, scan: true);
        var wanted = algorithm.Replace("-", "");
        var lines = Run("scan", ct => SiteTools.FingerprintScanAsync(data, ct)).Split('\n');
        foreach (var line in lines)
        {
            var colon = line.IndexOf(':');
            if (colon > 0 && line[..colon].Trim().Replace("-", "").Equals(wanted, StringComparison.OrdinalIgnoreCase)) return line[(colon + 1)..].Trim();
        }
        throw new ArgumentException($"There is no fingerprint of the kind '{algorithm}'.", nameof(algorithm));
    }

    public string EscapeFileMask(string fileMask) => RemotePath.EscapeFileMask(fileMask);
    public string TranslateRemotePathToLocal(string remotePath, string remoteRoot, string localRoot) => RemotePath.TranslateRemotePathToLocal(remotePath, remoteRoot, localRoot);
    public string TranslateLocalPathToRemote(string localPath, string localRoot, string remoteRoot) => RemotePath.TranslateLocalPathToRemote(localPath, localRoot, remoteRoot);
    public string CombinePaths(string path1, string path2) => RemotePath.Combine(path1, path2);

    // ---- What the engine reports ----

    /// <summary>Receives the actions of a command and turns them into results and events.</summary>
    private sealed class ActionLog(Session owner) : IActionLog
    {
        private XmlLog? _file;
        private readonly Lock _gate = new();
        private readonly Dictionary<(string, string), string> _values = [];
        private readonly Dictionary<string, TransferEventArgs> _transfers = [];

        public List<SessionRemoteException> Failures { get; } = [];
        public List<SyncItem> Differences { get; } = [];
        public string? Value(string action, string name) => _values.GetValueOrDefault((action, name));

        public void Open(string? path, bool preserve)
        {
            _file?.Dispose();
            _file = null;
            if (path == null) return;
            if (preserve && File.Exists(path)) throw new SessionLocalException($"The file '{path}' already exists.");
            _file = new XmlLog(Environment.ExpandEnvironmentVariables(path)) { Groups = true };
        }

        public void Begin() { Failures.Clear(); Differences.Clear(); _values.Clear(); _transfers.Clear(); }
        public void BeginSession(string name) { lock (_gate) _file?.BeginSession(name); }
        public void BeginGroup(string command) { lock (_gate) _file?.BeginGroup(command); }
        public void EndGroup() { lock (_gate) _file?.EndGroup(); }
        public void Dispose() { lock (_gate) { _file?.Dispose(); _file = null; } }
        public void Record(string name, IEnumerable<(string Name, string Value)> parameters, IEnumerable<FileItem>? files = null) { lock (_gate) _file?.Action(name, parameters, files: files); }

        public void Difference(SyncItem item) { lock (_gate) { _file?.Difference(item); Differences.Add(item); } }

        public void Failure(string message)
        {
            lock (_gate)
            {
                _file?.Failure(message);
                // At the end a command repeats what failed.
                if (Failures.Count == 0) Fail(message);
            }
        }

        public void FileDone(string source)
        {
            TransferEventArgs? transfer;
            lock (_gate) if (!_transfers.TryGetValue(source, out transfer)) return;
            if (owner.Watched(nameof(FileTransferred), owner.FileTransferred)) owner.Post(() => { owner.FileTransferred?.Invoke(owner, transfer); owner.Call(nameof(FileTransferred), transfer); });
        }

        private SessionRemoteException Fail(string message)
        {
            var error = new SessionRemoteException(message);
            Failures.Add(error);
            owner._result?.Failures.Items.Add(error);
            owner.Debug("Failed: " + message);
            var e = new FailedEventArgs { Error = error };
            if (owner.Watched(nameof(Failed), owner.Failed)) owner.Post(() => { owner.Failed?.Invoke(owner, e); owner.Call(nameof(Failed), e); });
            return error;
        }

        public void Action(string name, IEnumerable<(string Name, string Value)> parameters, string? error, IEnumerable<FileItem>? files, FileItem? file)
        {
            owner.Alive();
            lock (_gate)
            {
                var list = parameters.ToList();
                _file?.Action(name, list, error, files, file);
                foreach (var (n, v) in list) _values[(name, n)] = v;
                string Get(string n) => list.Find(p => p.Name == n).Value ?? "";
                var failure = error == null ? null : Fail(error);
                var path = Get("filename");
                switch (name)
                {
                    case "upload" or "download":
                        var transfer = new TransferEventArgs { FileName = path, Destination = Get("destination"), Length = long.TryParse(Get("size"), out var size) ? size : 0, Side = name == "upload" ? ProgressSide.Local : ProgressSide.Remote, Error = failure };
                        _transfers[transfer.Destination] = _transfers[transfer.FileName] = transfer;
                        if (owner._result is TransferOperationResult all) all.Transfers.Items.Add(transfer);
                        else if (owner._result is SynchronizationResult sync) (name == "upload" ? sync.Uploads : sync.Downloads).Items.Add(transfer);
                        break;
                    case "chmod" when _transfers.TryGetValue(path, out var done):
                        done.Chmod = new() { FileName = path, FilePermissions = new() { Text = Get("permissions") }, Error = failure };
                        break;
                    case "touch" when _transfers.TryGetValue(path, out var done):
                        done.Touch = new() { FileName = path, LastWriteTime = DateTime.Parse(Get("modification"), CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal).ToLocalTime(), Error = failure };
                        break;
                    case "rm" when _transfers.TryGetValue(path, out var done):
                        done.Removal = new() { FileName = path, Error = failure };
                        break;
                    case "rm":
                        var removal = new RemovalEventArgs { FileName = path, Error = failure };
                        if (owner._result is RemovalOperationResult removals) removals.Removals.Items.Add(removal);
                        else if (owner._result is SynchronizationResult result) result.Removals.Items.Add(removal);
                        break;
                }
            }
        }
    }

    /// <summary>Stands in for the console: its output becomes events, and its questions go to QueryReceived.</summary>
    private sealed class Host(Session owner) : IScriptHost
    {
        public Stream? Input { get; set; }

        public void Print(string line)
        {
            owner.Alive();
            var output = owner.Output;
            lock (output) output.Items.Add(line);
            if (!owner.Watched(nameof(OutputDataReceived), owner.OutputDataReceived)) return;
            var e = new OutputDataReceivedEventArgs { Data = line };
            owner.Post(() => { owner.OutputDataReceived?.Invoke(owner, e); owner.Call(nameof(OutputDataReceived), e); });
        }

        public void Progress(string? line) { }
        public void Banner(string text) => Print(text.TrimEnd());
        public Stream OpenInput() => Input ?? throw new InvalidOperationException("There is no input.");
        public Stream OpenOutput() => throw new InvalidOperationException("Use GetFile to read a file as a stream.");

        /// <summary>Everything that a login needs is in the options.</summary>
        public Task<string[]?> PromptAsync(string title, string instructions, IReadOnlyList<Prompt> prompts, CancellationToken ct) => Task.FromResult<string[]?>(null);

        public Task<TrustAnswer> ConfirmTrustAsync(TrustQuestion question, CancellationToken ct)
        {
            Print($"The server's {question.KeyKind} is not {(question.Changed ? "the one that was trusted before" : "trusted")}: {question.Fingerprint}");
            return Task.FromResult(TrustAnswer.Reject);
        }

        public async Task<int?> ChooseAsync(string question, IReadOnlyList<string> options, CancellationToken ct)
        {
            if (!owner.Watched(nameof(QueryReceived), owner.QueryReceived)) return null;
            var e = new QueryReceivedEventArgs { Message = question };
            var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            owner.Post(() =>
            {
                try { owner.QueryReceived?.Invoke(owner, e); owner.Call(nameof(QueryReceived), e); done.TrySetResult(); }
                catch (Exception x) { done.TrySetException(x); throw; }
            });
            await done.Task.WaitAsync(ct).ConfigureAwait(false);
            // "Skip" for errors, and "Yes" for everything else that has it.
            string[] go = ["Skip", "Yes"];
            for (var i = 0; e.Answer == true && i < options.Count; i++) if (go.Contains(options[i])) return i;
            return null;
        }
    }
}
