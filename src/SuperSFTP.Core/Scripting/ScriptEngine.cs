using System.Globalization;
using SuperSFTP.Core.Config;
using SuperSFTP.Core.Files;
using SuperSFTP.Core.FileSystems;

namespace SuperSFTP.Core.Scripting;

/// <summary>Who answers questions: the user, or the script itself in one of three ways.</summary>
/// <remarks>"On" lets a command fail and goes on with the next one, "Abort" ends the script, "Continue" skips what fails inside of a command.</remarks>
public enum BatchMode { Off, On, Abort, Continue }

/// <summary>Runs script commands, one line after the other.</summary>
/// <remarks>Written after the public descriptions at https://winscp.net/eng/docs/scripting and of the single commands.</remarks>
public sealed partial class ScriptEngine : IAsyncDisposable
{
    private const int BatchReconnectSeconds = 120;

    /// <summary>An open connection of the script, with its number and working directory.</summary>
    private sealed class Connection(int number, Session session, string directory)
    {
        public int Number => number;
        public Session Session => session;
        public IFileSystem Fs => session.FileSystem;
        public string Directory { get; set; } = directory;
        public string Name => $"[{number}] {session.Data.DisplayName}";
    }

    private readonly ConfigStore _config;
    private readonly IScriptHost _host;
    private readonly List<Connection> _connections = [];
    private readonly HashSet<string> _logsBegun = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Func<Arguments, CancellationToken, Task>> _commands;
    private Connection? _active;
    private int _lastNumber;

    // The options of scripts
    private bool _echo, _failOnNoMatch;
    private int? _reconnectSeconds;

    public BatchMode Batch { get; private set; }
    /// <summary>Whether to ask before files are overwritten.</summary>
    public bool Confirm { get; private set; } = true;
    public string LocalDirectory { get; set; } = Environment.CurrentDirectory;
    /// <summary>File for the logs of the sessions; null leaves it to the settings.</summary>
    public string? LogPath { get; set; }
    /// <summary>Closed together with the engine.</summary>
    public XmlLog? Xml { get; set; }
    /// <summary>Whether anything has failed since the beginning.</summary>
    public bool AnyError { get; private set; }
    /// <summary>Whether the script has ended itself.</summary>
    public bool Exited { get; private set; }
    public string PromptText => _active == null ? "sftp> " : $"{_active.Session.Data.DisplayName}:{_active.Directory}> ";

    public ScriptEngine(ConfigStore config, IScriptHost host)
    {
        (_config, _host) = (config, host);
        _commands = Handlers();
    }

    /// <summary>For scripts that nobody watches: they ask nothing and end at the first error.</summary>
    public ScriptEngine Unattended()
    {
        SetBatch(BatchMode.Abort);
        Confirm = false;
        return this;
    }

    private void SetBatch(BatchMode mode)
    {
        Batch = mode;
        if (mode != BatchMode.Off) _reconnectSeconds ??= BatchReconnectSeconds;
    }

    /// <summary>Runs the lines until the end, "exit", or an error that ends the script.</summary>
    /// <returns>The exit code: 0 when everything worked.</returns>
    public async Task<int> RunAsync(IEnumerable<string> lines, IReadOnlyList<string>? parameters = null, CancellationToken ct = default)
    {
        foreach (var line in lines)
        {
            var worked = await RunLineAsync(line, parameters, ct).ConfigureAwait(false);
            if (Exited || ct.IsCancellationRequested || (!worked && Batch == BatchMode.Abort)) break;
        }
        return AnyError ? 1 : 0;
    }

    /// <summary>Runs one line. What goes wrong is printed.</summary>
    /// <returns>Whether it worked.</returns>
    public async Task<bool> RunLineAsync(string line, IReadOnlyList<string>? parameters = null, CancellationToken ct = default)
    {
        line = line.Trim();
        if (line.Length == 0 || line.StartsWith('#')) return true;
        try
        {
            line = ScriptText.Expand(line, parameters ?? [], DateTime.Now);
            var (word, rest) = ScriptText.SplitFirst(line);
            var command = ScriptHelp.Find(word);
            // The address of "open" can have a password in it.
            var shown = command.Name == "open" ? "open" : line;
            if (_echo) _host.Print("> " + shown);
            Xml?.BeginGroup(shown);
            var arguments = Read(command, rest);
            await _commands[command.Name](arguments, ct).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { Fail("Canceled."); }
        catch (OperationCanceledException e) { Fail(e.InnerException?.Message ?? e.Message); }
        catch (Exception e) when (IsExpected(e)) { Fail(e.Message); }
        finally
        {
            _host.Progress(null);
            Xml?.EndGroup();
        }
        return false;
    }

    private static bool IsExpected(Exception e) => e is ScriptException or IOException or FormatException or UnauthorizedAccessException or ArgumentException or NotSupportedException
        or InvalidOperationException or System.Net.Sockets.SocketException or TimeoutException or System.Security.SecurityException;

    private void Fail(string message)
    {
        AnyError = true;
        _host.Progress(null);
        _host.Print(message);
        Xml?.Failure(message);
    }

    private static readonly HashSet<string> Lists = new(StringComparer.OrdinalIgnoreCase) { "rawsettings", "rawtransfersettings" };

    /// <summary>Checks the words after a command against what it accepts.</summary>
    private static Arguments Read(ScriptCommand command, string rest)
    {
        if (command.TakesText)
        {
            if (rest.Length == 0 && command.Minimum > 0) throw new ScriptException($"Missing parameter for command '{command.Name}'.");
            return new([rest], "", Lists);
        }
        var a = new Arguments(ScriptText.Split(rest), "-", Lists);
        if (a.Names.FirstOrDefault(n => !command.Switches.Any(s => s.Name.Equals(n, StringComparison.OrdinalIgnoreCase))) is { } unknown) throw new ScriptException($"Unknown switch '{unknown}' for command '{command.Name}'.");
        if (a.Positional.Count < command.Minimum) throw new ScriptException($"Missing parameter for command '{command.Name}'. Usage: {command.Name} {command.Usage}");
        if (a.Positional.Count > command.Maximum) throw new ScriptException($"Too many parameters for command '{command.Name}'. Usage: {command.Name} {command.Usage}");
        // A variable without a value must not turn "rm" loose on the home directory.
        if (a.Positional.Contains("")) throw new ScriptException($"A parameter of command '{command.Name}' is empty.");
        return a;
    }

    // Sessions

    /// <summary>Connects and makes the session the active one.</summary>
    public async Task OpenAsync(SessionData data, CancellationToken ct = default)
    {
        if (!data.CanConnect) throw new ScriptException("No session was specified.");
        if (data.SshHostKey.Split('\n').Any(k => k.Trim() == "*")) _host.Print("WARNING: Any key of the server is accepted. Somebody could intercept the connection.");
        if (Xml is { SessionName.Length: 0 } xml) xml.SessionName = data.DisplayName;
        var session = new Session(data, _config, new Questions(this));
        try
        {
            if (LogPath != null)
            {
                var path = Path.GetFullPath(Session.ExpandLogPath(Environment.ExpandEnvironmentVariables(LogPath), data), LocalDirectory);
                // Another session of the same script must not erase the log of the first.
                session.Log.OpenFile(path, append: !_logsBegun.Add(path) || _config.Settings.LogAppend);
            }
            _host.Print($"Connecting to {data.HostName} ...");
            await session.ConnectAsync(ct).ConfigureAwait(false);
            var directory = session.HomeDirectory;
            if (data.RemoteDirectory.Length > 0) directory = await CheckDirectoryAsync(session.FileSystem, session.ResolvePath(data.RemoteDirectory, directory), ct).ConfigureAwait(false);
            if (data.LocalDirectory.Length > 0)
            {
                if (Directory.Exists(data.LocalDirectory)) LocalDirectory = Path.GetFullPath(data.LocalDirectory);
                else _host.Print($"The local directory '{data.LocalDirectory}' of the site does not exist.");
            }
            _connections.Add(_active = new(++_lastNumber, session, directory));
        }
        catch { await session.DisposeAsync().ConfigureAwait(false); throw; }
        _host.Print($"Active session: {_active.Name}");
    }

    private static async Task<string> CheckDirectoryAsync(IFileSystem fs, string path, CancellationToken ct)
    {
        // Not every server says something about its root.
        if (path == "/") return path;
        var item = await fs.StatAsync(path, ct).ConfigureAwait(false) ?? throw new RemoteFileNotFoundException(path);
        return item.IsDirectory ? path : throw new ScriptException($"'{path}' is not a directory.");
    }

    /// <summary>Makes a session of an address or the name of a site, and of switches such as "hostkey" and "rawsettings".</summary>
    /// <param name="text">Null when only switches say where to connect.</param>
    /// <exception cref="ScriptException">A switch is not valid.</exception>
    /// <exception cref="FormatException">The address is not valid.</exception>
    public static SessionData ParseSession(string? text, Arguments a, ConfigStore config)
    {
        SessionData data;
        if (text == null) data = new();
        else if (a.Has("filezilla")) data = FindInFileZilla(text);
        else data = SessionUrl.Parse(text, config.Sites, a.Has("unsafe")).Session;

        string Needed(string name) => a.Value(name) is { Length: > 0 } value ? value : throw new ScriptException($"Switch '{name}' needs a value.");
        string Secret(string name) => a.Has("passwordsfromfiles") ? KeyTool.ReadSecret(Needed(name)) : a.Value(name) ?? throw new ScriptException($"Switch '{name}' needs a value.");
        static string Lines(string fingerprints) => string.Join('\n', fingerprints.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));

        if (a.Has("username")) data.UserName = Needed("username");
        if (a.Has("password")) data.Password = Secret("password");
        if (a.Has("newpassword")) data.NewPassword = Secret("newpassword");
        if (a.Has("privatekey")) data.PublicKeyFile = Needed("privatekey");
        if (a.Has("passphrase")) data.Passphrase = Secret("passphrase");
        if (a.Has("clientcert")) data.TlsCertificateFile = Needed("clientcert");
        if (a.Has("hostkey")) data.SshHostKey = Lines(Needed("hostkey"));
        if (a.Has("certificate")) data.SshHostKey = Lines(Needed("certificate"));
        if (a.Has("passive")) data.FtpPasvMode = a.Value("passive") is not { } passive || ReadSwitch("passive", passive);
        if (a.Has("implicit")) SetTls(TlsMode.Implicit);
        if (a.Has("explicit")) SetTls(TlsMode.ExplicitTls);
        if (a.Has("timeout")) data.Timeout = int.TryParse(a.Value("timeout"), NumberStyles.None, CultureInfo.InvariantCulture, out var seconds) && seconds > 0 ? seconds : throw new ScriptException("Switch 'timeout' needs a number of seconds.");
        foreach (var setting in a.List("rawsettings") ?? [])
        {
            var (name, value) = ProgramArguments.SplitSetting(setting);
            if (!data.TrySetRaw(name, value)) throw new ScriptException($"Unknown or invalid raw setting '{setting}'.");
        }
        return data;

        void SetTls(TlsMode mode)
        {
            var usual = data.PortNumber == data.DefaultPort;
            data.Ftps = mode;
            if (usual) data.PortNumber = data.DefaultPort;
        }
    }

    private static SessionData FindInFileZilla(string name)
    {
        var file = Importers.FileZillaDefaultFile;
        if (!File.Exists(file)) throw new ScriptException("There are no sites of FileZilla on this computer.");
        var sites = Importers.FromFileZilla(file);
        return sites.Find(s => s.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) ?? sites.Find(s => s.SiteName.Equals(name, StringComparison.OrdinalIgnoreCase)) ?? throw new ScriptException($"FileZilla has no site '{name}'.");
    }

    private static bool ReadSwitch(string name, string value) => RawValue.ReadSwitch(value) ?? throw new ScriptException($"Unknown value '{value}' for '{name}'. Use on or off.");

    private Connection Active => _active ?? throw new ScriptException("There is no session. Use the \"open\" command first.");

    public async ValueTask DisposeAsync()
    {
        foreach (var connection in _connections) await connection.Session.DisposeAsync().ConfigureAwait(false);
        _connections.Clear();
        _active = null;
        Xml?.Dispose();
    }
}
