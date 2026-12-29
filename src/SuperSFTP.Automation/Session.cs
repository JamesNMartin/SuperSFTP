using System.Collections.Concurrent;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using SuperSFTP.Core.Config;
using SuperSFTP.Core.FileSystems;
using CoreSession = SuperSFTP.Core.Session;

namespace SuperSFTP.Automation;

/// <summary>
/// A connection to a server, and what can be done with it. All methods wait until the work is done, and handlers of events are
/// called meanwhile, on the thread that called the method. A handler cannot use the session, except for <see cref="Abort"/>.
/// </summary>
/// <remarks>
/// Written after the public description at https://winscp.net/eng/docs/library_session. WinSCP's library starts another program
/// for the work and this one does not, so the properties about that program are here for old code only and do nothing.
/// </remarks>
[ComVisible(true), ProgId("SuperSFTP.Session"), Guid("0B1D2E9E-6C35-4B0C-9C2D-5F0D8E4A7A01")]
public sealed partial class Session : IDisposable
{
    private static readonly TimeSpan Tick = TimeSpan.FromMilliseconds(100);

    /// <summary>What a method does in the background while its caller waits.</summary>
    private sealed class Work
    {
        public BlockingCollection<Action> Calls { get; } = [];
        public CancellationTokenSource Stop { get; } = new();
    }

    private readonly SemaphoreSlim _gate = new(1);
    private readonly Dictionary<string, string> _rawConfiguration = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<string> _output = [];
    private readonly Lock _outputGate = new();
    private CoreSession? _core;
    private OperationLog? _xml;
    private StreamWriter? _debug;
    private volatile Work? _work;
    private volatile bool _aborted, _inHandler, _disposed;
    private DownloadStream? _stream;
    private TimeSpan _patience;
    private long _lastSign;

    public event FileTransferredEventHandler? FileTransferred;
    /// <summary>Raised when a file begins, and then once a second.</summary>
    public event FileTransferProgressEventHandler? FileTransferProgress;
    /// <summary>Raised for every error, also for those that end up in a result.</summary>
    public event FailedEventHandler? Failed;
    /// <summary>Raised for each line of the session log.</summary>
    public event OutputDataReceivedEventHandler? OutputDataReceived;
    /// <summary>Asks what to do when a file fails. Without a handler the file is left out, and the rest goes on.</summary>
    public event QueryReceivedEventHandler? QueryReceived;

    // Before Open

    /// <summary>Where to write the session log. Null writes none.</summary>
    public string? SessionLogPath { get; set => SetClosed(ref field, value); }
    /// <summary>Where to write what the session does, as XML. Null writes nothing.</summary>
    public string? XmlLogPath { get; set => SetClosed(ref field, value); }
    /// <summary>Where to write the calls of this library. Null writes nothing.</summary>
    public string? DebugLogPath { get; set => SetClosed(ref field, value); }
    public int DebugLogLevel
    {
        get;
        set
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(value, -1);
            ArgumentOutOfRangeException.ThrowIfGreaterThan(value, 2);
            field = value;
        }
    }
    /// <summary>Uses no stored settings, sites or trusted keys, and stores none.</summary>
    public bool DefaultConfiguration { get; set => SetClosed(ref field, value); } = true;
    /// <summary>The folder with the configuration when <see cref="DefaultConfiguration"/> is off. Null takes that of the program.</summary>
    public string? IniFilePath { get; set => SetClosed(ref field, value); }
    /// <summary>How long to try to connect again after the connection broke. <see cref="TimeSpan.MaxValue"/> does not give up.</summary>
    public TimeSpan ReconnectTime
    {
        get;
        set
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(value, TimeSpan.Zero);
            SetClosed(ref field, value);
        }
    } = TimeSpan.FromSeconds(120);
    public int ReconnectTimeInMilliseconds { get => SessionOptions.Milliseconds(ReconnectTime); set => ReconnectTime = TimeSpan.FromMilliseconds(value); }
    /// <summary>How long a method waits without any sign that the work goes on. <see cref="SessionOptions.Timeout"/> counts when it is longer.</summary>
    public TimeSpan Timeout
    {
        get;
        set
        {
            ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(value, TimeSpan.Zero);
            field = value;
        }
    } = TimeSpan.FromMinutes(1);

    // For old code
    /// <summary>Does nothing: there is no other program.</summary>
    public string? ExecutablePath { get; set; }
    /// <inheritdoc cref="ExecutablePath"/>
    public string? AdditionalExecutableArguments { get; set; }
    /// <inheritdoc cref="ExecutablePath"/>
    public string? ExecutableProcessUserName { get; set; }
    /// <inheritdoc cref="ExecutablePath"/>
    public System.Security.SecureString? ExecutableProcessPassword { get; set; }
    /// <inheritdoc cref="ExecutablePath"/>
    public bool DisableVersionCheck { get; set; }
    /// <summary>Does nothing: a log that was asked for always stays.</summary>
    public bool XmlLogPreserve { get; set; }

    // After Open

    public bool Opened => _core != null && !_aborted;
    /// <summary>The directory where the server puts the user.</summary>
    public string HomePath { get { CheckOpened(); return _core!.HomeDirectory; } }
    /// <summary>The last lines of the session log.</summary>
    public StringCollection Output { get { lock (_outputGate) return new([.. _output]); } }

    /// <summary>
    /// Changes a setting of the program for this session; see https://winscp.net/eng/docs/rawconfig. Those that say how the
    /// windows of WinSCP look or behave are not known here.
    /// </summary>
    /// <exception cref="ArgumentException">There is no such setting, or the value is not valid for it.</exception>
    public void AddRawConfiguration(string setting, string value)
    {
        ArgumentNullException.ThrowIfNull(setting);
        ArgumentNullException.ThrowIfNull(value);
        CheckClosed();
        var before = _rawConfiguration.GetValueOrDefault(setting);
        _rawConfiguration[setting] = value;
        try { Configure(new AppSettings()); }
        catch (ArgumentException)
        {
            if (before == null) _rawConfiguration.Remove(setting); else _rawConfiguration[setting] = before;
            throw;
        }
    }

    private void Configure(AppSettings settings)
    {
        var (first, last) = (0, 65535);
        foreach (var (name, value) in _rawConfiguration)
        {
            int Number(int most = int.MaxValue) => int.TryParse(value, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var number) && number <= most
                ? number : throw new ArgumentException($"'{value}' is not valid for the setting '{name}'.");
            switch (name.ToUpperInvariant())
            {
                case @"INTERFACE\EXTERNALIPADDRESS": settings.ExternalIpAddress = value; break;
                case @"INTERFACE\LOCALPORTNUMBERMIN": first = Number(65535); settings.ActivePortRange = $"{first}-{last}"; break;
                case @"INTERFACE\LOCALPORTNUMBERMAX": last = Number(65535); settings.ActivePortRange = $"{first}-{last}"; break;
                case @"INTERFACE\SESSIONREOPENAUTO": var delay = Number(); (settings.AutoReconnect, settings.ReconnectDelaySeconds) = (delay > 0, Math.Max(1, delay / 1000)); break;
                case @"LOGGING\LOGFILEAPPEND":
                    settings.LogAppend = value.ToUpperInvariant() switch { "1" or "ON" => true, "0" or "OFF" => false, _ => Number(1) == 1 };
                    break;
                // In bytes there and in KB here, where 0 is no limit.
                case @"LOGGING\LOGMAXSIZE": var size = Number(); settings.LogMaxSize = size == 0 ? 0 : Math.Max(1, size / 1024); break;
                case @"LOGGING\LOGMAXCOUNT": settings.LogMaxCount = Number(); break;
                default: throw new ArgumentException($"Unknown setting '{name}'.");
            }
        }
    }

    // Connecting

    /// <exception cref="InvalidOperationException">The session is open already.</exception>
    /// <exception cref="ArgumentException">The options do not fit together.</exception>
    /// <exception cref="SessionRemoteException">The server cannot be reached, or does not accept the login.</exception>
    public void Open(SessionOptions sessionOptions)
    {
        ArgumentNullException.ThrowIfNull(sessionOptions);
        CheckClosed();
        var data = sessionOptions.ToData(storedKeys: !DefaultConfiguration);
        Exclusively(() =>
        {
            CheckClosed();
            lock (_outputGate) _output.Clear();
            var config = CreateConfiguration();
            if (!string.IsNullOrEmpty(SessionLogPath)) (config.Settings.LogToFile, config.Settings.LogPath) = (true, SessionLogPath);
            _patience = sessionOptions.Timeout;
            try
            {
                if (!string.IsNullOrEmpty(DebugLogPath)) _debug = OpenDebugLog(DebugLogPath);
                if (!string.IsNullOrEmpty(XmlLogPath)) _xml = new(CoreSession.ExpandLogPath(XmlLogPath, data), sessionOptions.Name);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                CloseAll();
                throw new SessionLocalException($"The log cannot be written. {e.Message}", e);
            }
            _core = new CoreSession(data, config, NoInteraction.Instance);
            _core.Log.LineAdded += OnLogLine;
            Debug($"Open {sessionOptions.Name}");
            try { Wait(async ct => { await _core.ConnectAsync(ct).ConfigureAwait(false); return true; }); }
            catch { if (!_aborted) CloseAll(); throw; }
        });
    }

    private ConfigStore CreateConfiguration()
    {
        var config = DefaultConfiguration ? new ConfigStore { InMemory = true } : new ConfigStore(string.IsNullOrEmpty(IniFilePath) ? null : Path.GetFullPath(IniFilePath)).Load();
        config.Settings.LogToFile = false;
        Configure(config.Settings);
        return config;
    }

    /// <summary>Closes the connection. The session can be opened again.</summary>
    public void Close()
    {
        if (_inHandler) throw InHandler();
        _stream?.Cancel();
        _stream?.Dispose();
        Exclusively(CloseAll, evenIfAborted: true);
        _aborted = false;
    }

    /// <summary>Breaks off whatever the session does, from another thread or from a handler. The session can only be closed then.</summary>
    public void Abort()
    {
        if (_core == null) return;
        Debug("Abort");
        _aborted = true;
        _work?.Stop.Cancel();
        _stream?.Cancel();
        Discard();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        // Whoever disposes of a session in a handler or while another thread uses it does not want to wait for the work.
        if (_inHandler || _work != null) Abort();
        else Close();
    }

    private void CloseAll()
    {
        Debug("Close");
        if (_core is { } core)
        {
            _core = null;
            // A server that does not answer must not keep anybody from closing.
            var closing = Task.Run(async () => { try { await core.DisposeAsync().ConfigureAwait(false); } catch (Exception e) when (e is IOException or ObjectDisposedException or InvalidOperationException) { } });
            closing.Wait(TimeSpan.FromSeconds(5));
            core.Log.LineAdded -= OnLogLine;
        }
        _xml?.Dispose();
        _debug?.Dispose();
        (_xml, _debug) = (null, null);
    }

    /// <summary>Lets go of a connection that is in an unknown state.</summary>
    private void Discard()
    {
        if (_core is { } core) _ = Task.Run(async () => { try { await core.FileSystem.DisposeAsync().ConfigureAwait(false); } catch (Exception e) when (e is IOException or ObjectDisposedException or InvalidOperationException) { } });
    }

    // Running

    private static InvalidOperationException InHandler() => new("The session cannot be used while it waits for a handler.");
    private static SessionLocalException Aborted() => new("The session was aborted.");
    private void CheckOpened() { ObjectDisposedException.ThrowIf(_disposed, this); if (_core == null) throw new InvalidOperationException("The session is not open."); if (_aborted) throw Aborted(); }
    private void CheckClosed() { ObjectDisposedException.ThrowIf(_disposed, this); if (_core != null) throw new InvalidOperationException("The session is open already."); }
    private void SetClosed<T>(ref T field, T value) { CheckClosed(); field = value; }

    /// <summary>Other threads wait for their turn. Handlers, and whoever has not finished a download stream, would wait forever.</summary>
    private void Exclusively(Action action, bool evenIfAborted = false)
    {
        Enter(evenIfAborted);
        try { action(); }
        finally { _gate.Release(); }
    }

    private void Enter(bool evenIfAborted = false)
    {
        while (true)
        {
            if (_inHandler) throw InHandler();
            if (_stream != null) throw new InvalidOperationException("The stream of a download has to be closed first.");
            if (_gate.Wait(Tick)) break;
        }
        if (!_aborted || evenIfAborted) return;
        _gate.Release();
        throw Aborted();
    }

    /// <summary>Runs an operation on the open session.</summary>
    private T Run<T>(string what, Func<CoreSession, CancellationToken, Task<T>> action)
    {
        CheckOpened();
        T result = default!;
        Exclusively(() =>
        {
            CheckOpened();
            Debug(what);
            var core = _core!;
            result = Wait(async ct =>
            {
                await ConnectAgainAsync(core, ct).ConfigureAwait(false);
                return await action(core, ct).ConfigureAwait(false);
            });
        });
        return result;
    }

    private void Run(string what, Func<CoreSession, CancellationToken, Task> action) => Run(what, async (core, ct) => { await action(core, ct).ConfigureAwait(false); return true; });

    /// <summary>For operations that change nothing, and so can be done once more when the connection turns out to be broken.</summary>
    private T Read<T>(string what, Func<CoreSession, CancellationToken, Task<T>> action) => Run(what, async (core, ct) =>
    {
        try { return await action(core, ct).ConfigureAwait(false); }
        catch (ConnectionLostException) when (!core.IsConnected && ReconnectTime > TimeSpan.Zero)
        {
            await ConnectAgainAsync(core, ct).ConfigureAwait(false);
            return await action(core, ct).ConfigureAwait(false);
        }
    });

    private async Task ConnectAgainAsync(CoreSession core, CancellationToken ct)
    {
        var start = DateTime.UtcNow;
        while (!core.IsConnected)
        {
            core.Log.Info("The connection is broken. Connecting again ...");
            try { await core.FileSystem.ConnectAsync(ct).ConfigureAwait(false); }
            catch (ConnectionLostException) when (DateTime.UtcNow - start < ReconnectTime) { await Task.Delay(TimeSpan.FromSeconds(core.Context.Config.Settings.ReconnectDelaySeconds), ct).ConfigureAwait(false); }
        }
    }

    /// <summary>Waits for work in the background, and calls handlers of events meanwhile.</summary>
    private T Wait<T>(Func<CancellationToken, Task<T>> action)
    {
        var work = new Work();
        _work = work;
        Sign();
        var task = Task.Run(() => action(work.Stop.Token));
        _ = task.ContinueWith(t => { _ = t.Exception; work.Calls.Add(() => { }); }, TaskScheduler.Default);
        try
        {
            while (true)
            {
                var finished = task.IsCompleted;
                if (work.Calls.TryTake(out var call, finished ? TimeSpan.Zero : Tick)) { call(); Sign(); }
                else if (finished) break;
                if (_aborted) throw Aborted();
                if (!finished && IsSilent)
                {
                    // Nobody knows what the server will still do, so the connection is of no use any more.
                    _aborted = true;
                    Discard();
                    throw new TimeoutException("The server did not respond in time.");
                }
            }
            return task.GetAwaiter().GetResult();
        }
        catch (Exception e)
        {
            // Also when a handler failed.
            work.Stop.Cancel();
            if (!task.IsCompleted && !_aborted) Task.WaitAny([task], TimeSpan.FromSeconds(10));
            Debug($"{e.GetType().Name}: {e.Message}");
            if (_aborted && e is not TimeoutException) throw e as SessionLocalException ?? Aborted();
            if (Translate(e) is not { } translated) throw;
            if (e is not SessionRemoteException) CallFailed(translated);
            throw translated;
        }
        finally { _work = null; }
    }

    /// <summary>What the caller sees of an error on the server; null for others.</summary>
    private static SessionRemoteException? Translate(Exception e) => e switch
    {
        SessionRemoteException known => known,
        FileNotFoundException or DirectoryNotFoundException => null, // on this computer
        IOException or UnauthorizedAccessException or OperationCanceledException or System.Security.Cryptography.CryptographicException => new(e.Message, e),
        _ => null,
    };

    /// <summary>Notes that the work goes on.</summary>
    private void Sign() => Interlocked.Exchange(ref _lastSign, Environment.TickCount64);
    private bool IsSilent => Environment.TickCount64 - Interlocked.Read(ref _lastSign) > (Timeout > _patience ? Timeout : _patience).TotalMilliseconds;

    /// <summary>Has the thread that waits call a handler, and waits until it did.</summary>
    private void Call(Action handler)
    {
        if (_work is not { } work) { Invoke(handler); return; }
        using var done = new ManualResetEventSlim();
        work.Calls.Add(() => { try { Invoke(handler); } finally { done.Set(); } });
        done.Wait(work.Stop.Token);
    }

    private void Invoke(Action handler)
    {
        _inHandler = true;
        try { handler(); }
        finally { _inHandler = false; }
    }

    private void CallFailed(SessionRemoteException error) { if (Failed is { } failed) Invoke(() => failed(this, new() { Error = error })); }

    private void OnLogLine(string line)
    {
        Sign();
        lock (_outputGate)
        {
            _output.Add(line);
            if (_output.Count > 1000) _output.RemoveRange(0, 100);
        }
        // Nobody waits for these, since they come from everywhere.
        if (OutputDataReceived is { } received) _work?.Calls.Add(() => Invoke(() => received(this, new(line, line.StartsWith('*')))));
    }

    private static StreamWriter OpenDebugLog(string path)
    {
        path = Path.GetFullPath(Environment.ExpandEnvironmentVariables(path));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        return new StreamWriter(new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite)) { AutoFlush = true };
    }

    private void Debug(string text)
    {
        if (_debug is not { } debug) return;
        lock (debug)
        {
            try { debug.WriteLine($"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} [{Environment.CurrentManagedThreadId}] {text}"); }
            catch (ObjectDisposedException) { }
        }
    }
}
