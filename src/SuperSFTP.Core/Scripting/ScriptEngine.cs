using System.Globalization;
using SuperSFTP.Core.Config;
using SuperSFTP.Core.Files;
using SuperSFTP.Core.FileSystems;
using SuperSFTP.Core.Sync;
using SuperSFTP.Core.Transfer;

namespace SuperSFTP.Core.Scripting;

public sealed class ScriptException(string message, Exception? inner = null) : Exception(message, inner);

public enum BatchMode { Off, On, Abort, Continue }

/// <summary>Runs commands of WinSCP's scripting language.</summary>
public sealed class ScriptEngine : IAsyncDisposable, ITransferInteraction
{
    private sealed class OpenSession(int number, Session session)
    {
        public int Number { get; } = number;
        public Session Session { get; } = session;
        public string Directory { get; set; } = "/";
    }

    private sealed record Command(string Name, int Min, int Max, Func<Arguments, CancellationToken, Task> Run);

    private readonly ConfigStore _config;
    private readonly IScriptHost _host;
    private readonly Dictionary<string, Command> _commands = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<OpenSession> _sessions = [];
    private OpenSession? _active;
    private int _lastNumber;
    private string _raw = "";
    private static readonly HashSet<string> Greedy = new(StringComparer.OrdinalIgnoreCase) { "rawsettings", "rawtransfersettings" };

    public string LocalDirectory { get; set; } = Directory.GetCurrentDirectory();
    public IActionLog? Xml { get; set; }
    /// <summary>Raised about twice a second during transfers.</summary>
    public event Action<TransferProgress, bool>? Progressed;
    /// <summary>The session that commands work with; null when none is open.</summary>
    public Session? ActiveSession => _active?.Session;
    public string RemoteDirectory => _active?.Directory ?? "/";
    /// <summary>Overrides the log file of the configuration.</summary>
    public string? LogPath { get; set; }
    public bool Echo { get; set; }
    public BatchMode Batch { get; set; }
    public bool Confirm { get; set; } = true;
    /// <summary>Null tries forever; zero never reconnects.</summary>
    public TimeSpan? ReconnectTime { get; set; } = TimeSpan.FromSeconds(120);
    public bool FailOnNoMatch { get; set; }
    public bool Exited { get; private set; }
    public bool AnyError { get; private set; }
    public string PromptText => "supersftp> ";

    public ScriptEngine(ConfigStore config, IScriptHost host)
    {
        (_config, _host) = (config, host);
        Confirm = config.Settings.ConfirmOverwriting;
        void Add(string names, int min, int max, Func<Arguments, CancellationToken, Task> run)
        {
            var all = names.Split(',');
            foreach (var n in all) _commands[n] = new(all[0], min, max, run);
        }
        Add("help,man", 0, 99, (a, _) => Do(() => Help(a)));
        Add("exit,bye", 0, 0, async (_, _) => { foreach (var s in _sessions.ToList()) await CloseAsync(s).ConfigureAwait(false); Exited = true; });
        Add("open", 0, 1, OpenAsync);
        Add("close", 0, 1, async (a, _) => await CloseAsync(Find(a.Positional.FirstOrDefault())).ConfigureAwait(false));
        Add("session", 0, 1, (a, _) => Do(() => SelectSession(a)));
        Add("pwd", 0, 0, (_, _) => Do(() => _host.Print(Active.Directory)));
        Add("cd", 0, 1, ChangeDirectoryAsync);
        Add("ls,dir", 0, 1, (a, ct) => ListAsync(Active.Session.FileSystem, Remote(a.Positional.FirstOrDefault() ?? ""), a.Positional.Count > 0, "ls", ct));
        Add("lpwd", 0, 0, (_, _) => Do(() => _host.Print(LocalDirectory)));
        Add("lcd", 1, 1, (a, _) => Do(() =>
        {
            var target = Local(a.Positional[0]);
            if (!Directory.Exists(target)) throw new ScriptException($"Cannot change to directory '{target}'.");
            _host.Print(LocalDirectory = target);
        }));
        Add("lls", 0, 1, (a, ct) => ListAsync(LocalFileSystem.Instance, Local(a.Positional.FirstOrDefault() ?? ""), a.Positional.Count > 0, null, ct));
        Add("rm", 1, 99, (a, ct) => RemoveAsync(a, false, ct));
        Add("rmdir", 1, 99, (a, ct) => RemoveAsync(a, true, ct));
        Add("mv,rename", 2, 99, (a, ct) => MoveOrCopyAsync(a, true, ct));
        Add("cp", 2, 99, (a, ct) => MoveOrCopyAsync(a, false, ct));
        Add("chmod", 2, 99, ChmodAsync);
        Add("ln,symlink", 2, 2, async (a, ct) =>
        {
            var link = Remote(a.Positional[1]);
            await Active.Session.FileSystem.CreateLinkAsync(link, a.Positional[0], true, ct).ConfigureAwait(false);
            Changed(link);
        });
        Add("mkdir", 1, 1, async (a, ct) =>
        {
            var path = Remote(a.Positional[0]);
            await LoggedAsync("mkdir", [("filename", path)], () => Active.Session.FileSystem.CreateDirectoryAsync(path, ct)).ConfigureAwait(false);
            Changed(path);
        });
        Add("get,recv,mget", 1, 99, (a, ct) => TransferAsync(a, false, ct));
        Add("put,send,mput", 1, 99, (a, ct) => TransferAsync(a, true, ct));
        Add("option", 0, 2, (a, _) => Do(() => Option(a)));
        Add("ascii", 0, 0, (_, _) => Do(() => _mode = TransferMode.Ascii));
        Add("binary", 0, 0, (_, _) => Do(() => _mode = TransferMode.Binary));
        Add("automatic", 0, 0, (_, _) => Do(() => _mode = TransferMode.Automatic));
        Add("synchronize", 1, 3, SynchronizeAsync);
        Add("keepuptodate", 0, 2, KeepUpToDateAsync);
        Add("call,!", 1, 999, CallAsync);
        Add("echo", 0, 999, (_, _) => Do(() => _host.Print(_raw)));
        Add("stat", 1, 1, async (a, ct) =>
        {
            var path = Remote(a.Positional[0]);
            FileItem? item = null;
            await LoggedAsync("stat", [("filename", path)], async () => item = await StatAsync(Active.Session.FileSystem, path, ct).ConfigureAwait(false), () => item).ConfigureAwait(false);
            _host.Print(FormatItem(item!));
        });
        Add("checksum", 2, 2, async (a, ct) =>
        {
            var path = Remote(a.Positional[1]);
            var parameters = new List<(string, string)> { ("filename", path), ("algorithm", a.Positional[0]) };
            await LoggedAsync("checksum", parameters, async () =>
            {
                var sum = await Active.Session.FileSystem.ChecksumAsync(path, a.Positional[0], ct).ConfigureAwait(false);
                parameters.Add(("checksum", sum));
                _host.Print($"{sum} {path}");
            }).ConfigureAwait(false);
        });
    }

    private TransferMode? _mode;
    private static Task Do(Action action) { action(); return Task.CompletedTask; }
    private OpenSession Active => _active ?? throw new ScriptException("No session.");
    private string Remote(string path) => Active.Session.ResolvePath(path.Length == 0 ? "." : path, Active.Directory);
    private string Local(string path) => Path.GetFullPath(path.Length == 0 ? "." : path, LocalDirectory);
    private void Changed(string path) => Active.Session.Invalidate(RemotePath.GetDirectory(path));

    /// <summary>Runs all lines and returns the process exit code.</summary>
    public async Task<int> RunAsync(IEnumerable<string> lines, IReadOnlyList<string>? parameters = null, CancellationToken ct = default)
    {
        foreach (var line in lines)
        {
            if (Exited) break;
            if (!await RunLineAsync(line, parameters, ct).ConfigureAwait(false) && Batch is BatchMode.Abort) break;
        }
        return AnyError ? 1 : 0;
    }

    /// <summary>Unattended defaults: no questions, stop at the first error, overwrite without asking.</summary>
    public ScriptEngine Unattended() { (Batch, Confirm) = (BatchMode.Abort, false); return this; }

    /// <summary>Runs one line. Returns false, after reporting it, when it failed.</summary>
    public async Task<bool> RunLineAsync(string line, IReadOnlyList<string>? parameters = null, CancellationToken ct = default)
    {
        line = line.Trim();
        if (line.Length == 0 || line[0] is '#' or ';') return true;
        if (Echo) _host.Print(PromptText + line);
        line = ScriptText.Expand(line, parameters ?? []);
        if (line[0] == '!') line = "call " + line[1..];
        var end = line.IndexOfAny([' ', '\t']);
        return await RunCommandAsync(ScriptText.Split(line), end < 0 ? "" : line[end..].Trim(), line, ct).ConfigureAwait(false);
    }

    /// <summary>Runs a command that is split into its parts already, so nothing in them is expanded.</summary>
    /// <param name="raw">The text of the parameters, for commands that take it as it is.</param>
    /// <param name="shown">What logs say of the command.</param>
    public async Task<bool> RunCommandAsync(IReadOnlyList<string> tokens, string raw, string shown, CancellationToken ct = default)
    {
        try
        {
            var command = FindCommand(tokens[0]);
            _raw = raw;
            // These take their text literally.
            var literal = command.Name is "call" or "echo";
            var args = new Arguments(literal ? [_raw] : tokens.Skip(1), literal ? "" : "-", Greedy);
            if (args.Positional.Count < command.Min || (literal && command.Min > 0 && _raw.Length == 0)) throw new ScriptException($"Missing parameter for command '{command.Name}'.");
            if (args.Positional.Count > command.Max) throw new ScriptException($"Too many parameters for command '{command.Name}'.");
            Xml?.BeginGroup(shown);
            await command.Run(args, ct).ConfigureAwait(false);
            if (args.FirstUnused() is { } unknown) throw new ScriptException($"Unknown switch '{unknown}'.");
            return true;
        }
        catch (Exception e) when (e is ScriptException or IOException or UnauthorizedAccessException or FormatException or OperationCanceledException or InvalidOperationException)
        {
            _host.Progress(null);
            var message = e is OperationCanceledException { InnerException: { } inner } ? inner.Message : e is OperationCanceledException && ct.IsCancellationRequested ? "Interrupted." : e.Message;
            _host.Print(message);
            Xml?.Failure(message);
            _active?.Session.Log.Error(message);
            AnyError = true;
            return false;
        }
        finally { Xml?.EndGroup(); }
    }

    private Command FindCommand(string name)
    {
        if (_commands.TryGetValue(name, out var exact)) return exact;
        var matches = _commands.Where(c => c.Key.StartsWith(name, StringComparison.OrdinalIgnoreCase)).Select(c => c.Value).Distinct().ToList();
        return matches.Count switch
        {
            1 => matches[0],
            0 => throw new ScriptException($"Unknown command '{name}'."),
            _ => throw new ScriptException($"Ambiguous command '{name}'. Possible matches are: {string.Join(", ", matches.Select(m => m.Name))}"),
        };
    }

    private void Help(Arguments a)
    {
        if (a.Positional.Count == 0) foreach (var (name, summary, _) in ScriptHelp.All) _host.Print($"{name,-14}{summary}");
        foreach (var name in a.Positional)
        {
            var command = FindCommand(name);
            foreach (var l in (ScriptHelp.All.FirstOrDefault(h => h.Name == command.Name).Text ?? command.Name).ReplaceLineEndings("\n").Split('\n')) _host.Print(l);
        }
    }

    private void Option(Arguments a)
    {
        static string On(bool b) => b ? "on" : "off";
        static bool Parse(string v) => v.ToLowerInvariant() switch { "on" => true, "off" => false, _ => throw new ScriptException($"Unknown value '{v}'.") };
        (string Name, Func<string> Get, Action<string> Set)[] options =
        [
            ("echo", () => On(Echo), v => Echo = Parse(v)),
            ("batch", () => Batch.ToString().ToLowerInvariant(), v =>
            {
                Batch = Enum.TryParse<BatchMode>(v, true, out var b) && !char.IsAsciiDigit(v[0]) ? b : throw new ScriptException($"Unknown value '{v}'.");
                if (Batch != BatchMode.Off && (ReconnectTime == null || ReconnectTime > TimeSpan.FromSeconds(120))) ReconnectTime = TimeSpan.FromSeconds(120);
            }),
            ("confirm", () => On(Confirm), v => Confirm = Parse(v)),
            ("reconnecttime", () => ReconnectTime == null ? "unlimited" : ReconnectTime == TimeSpan.Zero ? "off" : $"{ReconnectTime.Value.TotalSeconds:0}", v => ReconnectTime = v.ToLowerInvariant() switch
            {
                "off" => TimeSpan.Zero, "unlimited" => null,
                _ => int.TryParse(v, out var seconds) && seconds >= 0 ? TimeSpan.FromSeconds(seconds) : throw new ScriptException($"Unknown value '{v}'."),
            }),
            ("failonnomatch", () => On(FailOnNoMatch), v => FailOnNoMatch = Parse(v)),
        ];
        var shown = options.Where(o => a.Positional.Count == 0 || o.Name.StartsWith(a.Positional[0], StringComparison.OrdinalIgnoreCase)).ToList();
        if (shown.Count == 0) throw new ScriptException($"Unknown option '{a.Positional[0]}'.");
        if (a.Positional.Count == 2) shown[0].Set(a.Positional[1]);
        foreach (var o in a.Positional.Count == 2 ? shown.Take(1) : shown) _host.Print($"{o.Name,-15} {o.Get()}");
    }

    // ---- Sessions ----

    /// <summary>Applies the connection switches, which the open command and the program's command line share.</summary>
    public static SessionData ParseSession(string? text, Arguments a, ConfigStore config)
    {
        SessionData data;
        if (a.Has("filezilla"))
            data = Importers.FromFileZilla(Importers.FileZillaDefaultFile).Find(s => s.Name.Equals(text, StringComparison.OrdinalIgnoreCase) || s.SiteName.Equals(text, StringComparison.OrdinalIgnoreCase))
                ?? throw new ScriptException($"Site '{text}' was not found in FileZilla.");
        else data = string.IsNullOrEmpty(text) ? config.Settings.DefaultSession?.Clone() ?? new() : SessionUrl.Parse(text, config.Sites, a.Has("unsafe")).Session;
        var fromFiles = a.Has("passwordsfromfiles");
        string? Secret(string name) => a.Value(name) is not { } v ? null : fromFiles ? File.ReadLines(v).FirstOrDefault() ?? "" : v;
        if (a.Value("username") is { } user) data.UserName = user;
        if (Secret("password") is { } password) data.Password = password;
        if (Secret("passphrase") is { } phrase) data.Passphrase = phrase;
        if (Secret("newpassword") is { } changed) data.NewPassword = changed;
        if (a.Value("privatekey") is { } key) data.PublicKeyFile = Environment.ExpandEnvironmentVariables(key);
        if (a.Value("clientcert") is { } cert) data.TlsCertificateFile = Environment.ExpandEnvironmentVariables(cert);
        if ((a.Value("hostkey") ?? a.Value("certificate")) is { } trusted) data.SshHostKey = trusted.Replace(';', '\n');
        _ = a.Value("certificate");
        if (a.Value("timeout") is { } timeout) data.Timeout = int.TryParse(timeout, out var t) && t > 0 ? t : throw new ScriptException($"Unknown value '{timeout}'.");
        if (a.Has("passive")) data.FtpPasvMode = a.Value("passive")?.ToLowerInvariant() switch { null or "on" or "1" => true, "off" or "0" => false, var v => throw new ScriptException($"Unknown value '{v}'.") };
        if (a.Has("implicit") || a.Has("explicit"))
        {
            var standard = data.PortNumber == data.DefaultPort;
            data.Ftps = a.Has("implicit") ? TlsMode.Implicit : TlsMode.ExplicitTls;
            _ = a.Has("explicit");
            if (standard) data.PortNumber = data.DefaultPort;
        }
        foreach (var raw in a.List("rawsettings") ?? [])
        {
            var eq = raw.IndexOf('=');
            if (eq <= 0 || !data.TrySetRaw(raw[..eq], raw[(eq + 1)..])) throw new ScriptException($"Unknown or invalid raw setting '{raw}'.");
        }
        return data;
    }

    private async Task OpenAsync(Arguments a, CancellationToken ct)
    {
        var text = a.Positional.FirstOrDefault();
        if (text == null && Batch == BatchMode.Off)
            text = (await _host.PromptAsync("Session", "", [new("Session: ", true)], ct).ConfigureAwait(false))?[0];
        var data = ParseSession(text, a, _config);
        if (a.FirstUnused() is { } unknown) throw new ScriptException($"Unknown switch '{unknown}'.");
        if (!data.CanConnect) throw new ScriptException("No session was specified.");
        await OpenAsync(data, ct).ConfigureAwait(false);
    }

    public async Task OpenAsync(SessionData data, CancellationToken ct = default)
    {
        var session = new Session(data, _config, _host);
        if (LogPath != null) session.Log.OpenFile(Session.ExpandLogPath(LogPath, data), append: _lastNumber > 0);
        var opened = false;
        try
        {
            _host.Print($"Connecting to {data.HostName}...");
            await session.ConnectAsync(ct).ConfigureAwait(false);
            var entry = new OpenSession(_lastNumber + 1, session) { Directory = session.HomeDirectory };
            if (data.RemoteDirectory.Length > 0)
            {
                var start = session.ResolvePath(data.RemoteDirectory, session.HomeDirectory);
                await session.ListAsync(start, false, ct).ConfigureAwait(false);
                entry.Directory = RemotePath.TrimEnd(start);
            }
            if (data.LocalDirectory.Length > 0 && Directory.Exists(data.LocalDirectory)) LocalDirectory = Path.GetFullPath(data.LocalDirectory);
            _lastNumber++;
            _sessions.Add(entry);
            _active = entry;
            opened = true;
            Xml?.BeginSession(data.DisplayName);
            PrintActive();
        }
        finally { if (!opened) await session.DisposeAsync().ConfigureAwait(false); }
    }

    private void PrintActive() => _host.Print($"Active session: [{_active!.Number}] {_active.Session.Data.DisplayName}");

    private OpenSession Find(string? number) => number == null ? Active
        : _sessions.Find(s => s.Number.ToString(CultureInfo.InvariantCulture) == number) ?? throw new ScriptException($"Invalid session number '{number}'.");

    private void SelectSession(Arguments a)
    {
        if (a.Positional.Count > 0) { _active = Find(a.Positional[0]); PrintActive(); return; }
        if (_sessions.Count == 0) throw new ScriptException("No session.");
        foreach (var s in _sessions) _host.Print($"{s.Number,3}  {s.Session.Data.DisplayName}");
        PrintActive();
    }

    private async Task CloseAsync(OpenSession session)
    {
        _sessions.Remove(session);
        await session.Session.DisposeAsync().ConfigureAwait(false);
        _host.Print($"Session '{session.Session.Data.DisplayName}' closed.");
        if (_active != session) return;
        _active = _sessions.LastOrDefault();
        _host.Print(_active == null ? "No session." : $"Active session: [{_active.Number}] {_active.Session.Data.DisplayName}");
    }

    private async Task ChangeDirectoryAsync(Arguments a, CancellationToken ct)
    {
        var target = a.Positional.Count == 0 ? Active.Session.HomeDirectory : Remote(a.Positional[0]);
        await Active.Session.ListAsync(target, false, ct).ConfigureAwait(false);
        Active.Directory = RemotePath.TrimEnd(target);
        Xml?.Action("cwd", [("cwd", Active.Directory)]);
        _host.Print(Active.Directory);
    }

    // ---- Files ----

    private async Task LoggedAsync(string action, IEnumerable<(string, string)> parameters, Func<Task> run, Func<FileItem?>? file = null)
    {
        try { await run().ConfigureAwait(false); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Xml?.Action(action, parameters, e.Message); throw; }
        Xml?.Action(action, parameters, file: file?.Invoke());
    }

    private static async Task<FileItem> StatAsync(IFileSystem fs, string path, CancellationToken ct) => await fs.StatAsync(path, ct).ConfigureAwait(false) ?? throw new RemoteFileNotFoundException(path);

    /// <summary>Finds what the arguments name. A name with wildcards stands for the matching entries of its folder.</summary>
    private async Task<List<FileItem>> ResolveAsync(IFileSystem fs, IEnumerable<string> names, bool filesOnly, CancellationToken ct, bool masks = true)
    {
        var result = new List<FileItem>();
        foreach (var name in names)
        {
            // "[" is legal in names, so an existing file wins over a mask made only of it.
            var path = fs.IsLocal ? null : Remote(name);
            if (masks && name.IndexOfAny(['*', '?', '[']) >= 0 && !(name.IndexOfAny(['*', '?']) < 0 && await fs.StatAsync(path ?? Local(name), ct).ConfigureAwait(false) != null))
            {
                var cut = fs.IsLocal ? name.LastIndexOfAny(['\\', '/']) : name.LastIndexOf('/');
                var directory = cut < 0 ? "" : name[..(cut + 1)];
                var mask = new FileMask(name[(cut + 1)..]);
                var found = (await fs.ListAsync(fs.IsLocal ? Local(directory) : Remote(directory), ct).ConfigureAwait(false))
                    .Where(i => !i.IsParent && !(filesOnly && i.IsDirectory) && mask.Matches(i.Name, false)).ToList();
                if (found.Count == 0)
                {
                    if (FailOnNoMatch) throw new ScriptException($"No file matching '{name}' found.");
                    _host.Print($"No file matching '{name}' found.");
                }
                result.AddRange(found);
            }
            else result.Add(await StatAsync(fs, path ?? Local(name), ct).ConfigureAwait(false));
        }
        return result;
    }

    internal static string FormatItem(FileItem i)
    {
        var kind = i.Kind switch { FileKind.Directory => 'D', FileKind.Link => 'L', _ => '-' };
        var time = i.Modified?.ToLocalTime().ToString("MMM dd HH:mm:ss yyyy", CultureInfo.InvariantCulture) ?? "";
        return $"{kind}{i.Permissions?.ToString() ?? "---------"} {"",3} {i.Owner,-8} {i.Group,-8} {i.Size,12} {time,-20} {i.Name}{(i.LinkTarget is { } t ? " -> " + t : "")}";
    }

    private async Task ListAsync(IFileSystem fs, string path, bool named, string? action, CancellationToken ct)
    {
        var name = fs.GetName(path);
        FileMask? mask = null;
        if (named && FileMask.IsMask(name)) { mask = new FileMask(name); path = fs.GetParent(path) ?? path; }
        IReadOnlyList<FileItem> items = [];
        await (action == null ? Load() : LoggedAsync(action, [("destination", path)], Load)).ConfigureAwait(false);
        async Task Load() => items = await fs.ListAsync(path, ct).ConfigureAwait(false);
        var shown = items.Where(i => !i.IsParent && (mask == null || mask.Matches(i.Name, false))).OrderBy(i => i.Name, StringComparer.Ordinal).ToList();
        if (mask != null && shown.Count == 0 && FailOnNoMatch) throw new ScriptException($"No file matching '{mask.Text}' found.");
        foreach (var i in shown) _host.Print(FormatItem(i));
        if (action != null) Xml?.Action("ls", [("destination", path)], files: shown);
    }

    private async Task RemoveAsync(Arguments a, bool directories, CancellationToken ct)
    {
        var fs = Active.Session.FileSystem;
        // Like WinSCP, rm takes directories, too, unless told that the name is one file.
        var onlyFile = a.Has("onlyfile");
        var items = await ResolveAsync(fs, a.Positional, false, ct, masks: !onlyFile).ConfigureAwait(false);
        foreach (var item in items)
        {
            if (directories && item.Kind != FileKind.Directory) throw new ScriptException($"'{item.FullPath}' is not a directory.");
            if (onlyFile && item.Kind == FileKind.Directory) throw new ScriptException($"'{item.FullPath}' is a directory. Use the rmdir command.");
        }
        foreach (var item in items)
        {
            await LoggedAsync("rm", [("filename", item.FullPath)], () => DeleteAsync(fs, item, ct)).ConfigureAwait(false);
            Changed(item.FullPath);
            _host.Print(item.FullPath);
        }
    }

    private async Task DeleteAsync(IFileSystem fs, FileItem item, CancellationToken ct)
    {
        try { await FileOperations.DeleteAsync(fs, [item], Active.Session.DeleteRecycleBin, false, this, new(), ct).ConfigureAwait(false); }
        catch (OperationCanceledException e) when (e.InnerException is IOException inner) { throw new FileSystemException(inner.Message, inner); }
    }

    private async Task MoveOrCopyAsync(Arguments a, bool move, CancellationToken ct)
    {
        var fs = Active.Session.FileSystem;
        var items = await ResolveAsync(fs, a.Positional.SkipLast(1), false, ct).ConfigureAwait(false);
        var (directory, mask) = SplitTarget(a.Positional[^1], '/');
        foreach (var item in items)
        {
            // A path with a wildcard in the name keeps the literal folder part.
            var target = RemotePath.Combine(directory.Length == 0 ? Active.Directory : Remote(directory), NameMask.Apply(item.Name, mask));
            await LoggedAsync(move ? "mv" : "cp", [("filename", item.FullPath), ("destination", target)],
                () => move ? fs.RenameAsync(item.FullPath, target, ct) : fs.CopyAsync(item, target, ct)).ConfigureAwait(false);
            Changed(item.FullPath);
            Changed(target);
            _host.Print($"{item.FullPath} => {target}");
        }
    }

    private static (string Directory, string Mask) SplitTarget(string target, char separator)
    {
        var cut = separator == '/' ? target.LastIndexOf('/') : target.LastIndexOfAny(['\\', '/']);
        if (cut < 0 && separator == '\\' && target.Length == 2 && target[1] == ':') return (target + "\\", "*.*");
        var mask = target[(cut + 1)..];
        return mask is "." or ".." ? (target, "*.*") : (target[..(cut + 1)], mask.Length == 0 ? "*.*" : mask);
    }

    private async Task ChmodAsync(Arguments a, CancellationToken ct)
    {
        if (!Permissions.TryParse(a.Positional[0], out var mode)) throw new ScriptException($"'{a.Positional[0]}' is not a valid permission in octal format.");
        var fs = Active.Session.FileSystem;
        foreach (var item in await ResolveAsync(fs, a.Positional.Skip(1), false, ct).ConfigureAwait(false))
        {
            await LoggedAsync("chmod", [("filename", item.FullPath), ("permissions", mode.ToString())], () => fs.SetAttributesAsync(item.FullPath, new() { Permissions = mode }, ct)).ConfigureAwait(false);
            Changed(item.FullPath);
            _host.Print($"{item.FullPath} {mode.Octal}");
        }
    }

    private async Task CallAsync(Arguments a, CancellationToken ct)
    {
        CommandResult result;
        try { result = await Active.Session.FileSystem.ExecuteAsync(_raw, Active.Directory, ct).ConfigureAwait(false); }
        catch (IOException e) { Xml?.Action("call", [("command", _raw), ("destination", Active.Directory)], e.Message); throw; }
        foreach (var text in new[] { result.Output, result.Error })
            if (text.Length > 0) foreach (var l in text.TrimEnd('\n', '\r').Split('\n')) _host.Print(l.TrimEnd('\r'));
        Active.Session.ClearCache();
        var parameters = new List<(string, string)> { ("command", _raw), ("destination", Active.Directory) };
        if (result.Output.Length > 0) parameters.Add(("output", result.Output));
        if (result.Error.Length > 0) parameters.Add(("erroroutput", result.Error));
        parameters.Add(("exitcode", result.ExitCode.ToString(CultureInfo.InvariantCulture)));
        var error = result.ExitCode == 0 ? null : $"Command '{_raw}' failed with return code {result.ExitCode}.";
        Xml?.Action("call", parameters, error);
        if (error != null) throw new ScriptException(error);
    }

    // ---- Transfers ----

    private CopyOptions ReadOptions(Arguments a, bool upload)
    {
        var o = _config.Settings.DefaultCopyOptions with { };
        if (_mode is { } mode) o.Mode = mode;
        o.SetRaw(a.List("rawtransfersettings") ?? []);
        if (a.Has("preservetime")) o.PreserveTime = true;
        if (a.Has("nopreservetime")) o.PreserveTime = false;
        if (a.Value("transfer") is { } transfer)
            o.Mode = transfer.ToLowerInvariant() switch { "binary" => TransferMode.Binary, "ascii" => TransferMode.Ascii, "automatic" => TransferMode.Automatic, _ => throw new ScriptException($"Unknown transfer mode '{transfer}'.") };
        if (a.Value("speed") is { } speed) o.SpeedLimit = int.TryParse(speed, out var kb) && kb >= 0 ? kb : throw new ScriptException($"Unknown value '{speed}'.");
        if (a.Value("filemask") is { } mask) o.FileMask = FileMask.TryParse(mask, out _, out var problem) ? mask : throw new ScriptException(problem!);
        if (a.Value("resumesupport") is { } resume)
        {
            o.Resume = resume.ToLowerInvariant() switch { "on" => ResumeSupport.On, "off" => ResumeSupport.Off, _ => ResumeSupport.Smart };
            if (o.Resume == ResumeSupport.Smart) o.ResumeThreshold = long.TryParse(resume, out var t) && t >= 0 ? t * 1024 : throw new ScriptException($"Unknown value '{resume}'.");
        }
        if (upload)
        {
            if (a.Value("permissions") is { } text)
            {
                if (!Permissions.TryParse(text, out var p)) throw new ScriptException($"'{text}' is not a valid permission in octal format.");
                (o.PreservePermissions, o.Permissions) = (true, p.Octal);
            }
            if (a.Has("nopermissions")) o.PreservePermissions = false;
        }
        else { _ = a.Value("permissions"); _ = a.Has("nopermissions"); }
        return o;
    }

    private static void RejectUnknown(Arguments a) { if (a.FirstUnused() is { } unknown) throw new ScriptException($"Unknown switch '{unknown}'."); }

    private TransferEngine CreateEngine(IFileSystem from, IFileSystem to, string root, CopyOptions options, bool confirm, bool move = false, bool append = false, bool resume = false)
    {
        var engine = new TransferEngine(from, to, root, options, this, confirm)
        {
            Move = move, Append = append, ForceResume = resume, RemoteCrLf = Active.Session.Data.EOLType == 1, FollowDirectoryLinks = Active.Session.Data.FollowDirectorySymlinks,
            OverwriteRecycleBin = to.IsLocal ? null : Active.Session.OverwriteRecycleBin, AutoReconnect = ReconnectTime != TimeSpan.Zero, ReconnectFor = ReconnectTime ?? TimeSpan.Zero,
            ReconnectDelay = TimeSpan.FromSeconds(_config.Settings.ReconnectDelaySeconds),
        };
        engine.Message += _host.Print;
        engine.FileTransferred += f =>
        {
            if (f.IsDirectory) { if (!to.IsLocal || f.Error != null) Xml?.Action("mkdir", [("filename", f.Target)], f.Error); return; }
            _host.Progress(null);
            _host.Print($"{f.Source,-30} | {f.Size,12} B | {(f.Error == null ? "100%" : "failed")}");
            Xml?.Action(to.IsLocal ? "download" : "upload", [("filename", f.Source), ("destination", f.Target), ("size", f.Size.ToString(CultureInfo.InvariantCulture))], f.Error);
            if (f.Permissions is { } mode) Xml?.Action("chmod", [("filename", f.Target), ("permissions", mode.ToString())]);
            if (f.Modified is { } time) Xml?.Action("touch", [("filename", f.Target), ("modification", XmlLog.Time(time))]);
            if (f.SourceRemoved && to.IsLocal) Xml?.Action("rm", [("filename", f.Source)]);
            Xml?.FileDone(f.Source);
        };
        return engine;
    }

    /// <summary>Runs an engine while showing its progress, and turns skipped failures into an error of the command.</summary>
    private async Task RunEngineAsync(TransferEngine engine, IReadOnlyList<FileItem> items, string target, bool upload, CancellationToken ct)
    {
        var work = engine.RunAsync(items, target, ct);
        while (await Task.WhenAny(work, Task.Delay(500, CancellationToken.None)).ConfigureAwait(false) != work)
        {
            var p = engine.Progress;
            Progressed?.Invoke(p, !upload);
            if (p.FileSize > 0) _host.Progress($"{p.CurrentFile,-30} | {p.FileDone / 1024,9} KB | {p.BytesPerSecond / 1024,8:0.0} KB/s | {p.FileFraction * 100,3:0}%");
        }
        _host.Progress(null);
        await work.ConfigureAwait(false);
        if (engine.Errors.Count > 0) { AnyError = true; if (Batch != BatchMode.Continue) throw new ScriptException(string.Join('\n', engine.Errors)); }
    }

    private async Task TransferAsync(Arguments a, bool upload, CancellationToken ct)
    {
        var options = ReadOptions(a, upload);
        options.NewerOnly |= a.Has("neweronly");
        var (delete, append, resume, latest, onlyFile) = (a.Has("delete"), a.Has("append"), a.Has("resume"), a.Has("latest"), a.Has("onlyfile"));
        RejectUnknown(a);
        var remote = Active.Session.FileSystem;
        var (from, to) = upload ? ((IFileSystem)LocalFileSystem.Instance, remote) : (remote, LocalFileSystem.Instance);
        var names = a.Positional.Count == 1 ? a.Positional : a.Positional.SkipLast(1).ToList();
        var target = a.Positional.Count == 1 ? "" : a.Positional[^1];

        string? spool = null;
        try
        {
            if (upload && names is ["-"])
            {
                // The length must be known in advance, so standard input goes through a file.
                spool = Path.GetTempFileName();
                await using (var file = File.Create(spool)) await using (var input = _host.OpenInput()) await input.CopyToAsync(file, ct).ConfigureAwait(false);
                if (target.Length == 0 || target.EndsWith('/')) throw new ScriptException("Specify the remote file name when uploading the standard input.");
                names = [spool];
                options.PreserveTime = false;
            }
            if (!upload && target == "-")
            {
                if (names.Count != 1) throw new ScriptException("Only one file can be written to the standard output.");
                await using var output = _host.OpenOutput();
                var source = Remote(names[0]);
                await LoggedAsync("download", [("filename", source), ("destination", "-")], async () =>
                {
                    await remote.DownloadAsync(source, output, 0, ct).ConfigureAwait(false);
                    await output.FlushAsync(ct).ConfigureAwait(false);
                }).ConfigureAwait(false);
                return;
            }

            var items = await ResolveAsync(from, names, false, ct, masks: !onlyFile).ConfigureAwait(false);
            if (latest && items.Count > 1) items = [items.Where(i => !i.IsDirectory).MaxBy(i => i.Modified) ?? throw new ScriptException("There is no file to transfer.")];
            if (items.Count == 0) return;
            if (onlyFile && items.Find(i => i.IsDirectory) is { } folder) throw new ScriptException($"'{folder.FullPath}' is a directory.");
            if ((append || resume) && (items.Count > 1 || items[0].IsDirectory)) throw new ScriptException("Resuming and appending work for a single file only.");
            var (directory, mask) = SplitTarget(target, upload ? '/' : '\\');
            options.NameMask = mask;
            // "get a b" without a mask in the last argument most likely forgot the target.
            if (items.Count > 1 && !FileMask.IsMask(mask)) throw new ScriptException($"When transferring several files, the last parameter must be a directory ending with a {(upload ? "slash" : "backslash")}, or an operation mask.");
            var destination = upload ? Remote(directory) : Local(directory);
            var root = upload ? LocalDirectory : Active.Directory;
            var engine = CreateEngine(from, to, root, options, Confirm, delete, append, resume);
            await RunEngineAsync(engine, items, destination, upload, ct).ConfigureAwait(false);
            if (upload) Active.Session.Invalidate(destination); else if (delete) Active.Session.ClearCache();
        }
        finally { if (spool != null) File.Delete(spool); }
    }

    private async Task SynchronizeAsync(Arguments a, CancellationToken ct)
    {
        var direction = a.Positional[0].ToLowerInvariant() switch
        {
            "local" => SyncDirection.Local, "remote" => SyncDirection.Remote, "both" => SyncDirection.Both,
            var x => throw new ScriptException($"Unknown direction '{x}'. Use local, remote or both."),
        };
        var criteria = a.Value("criteria")?.ToLowerInvariant();
        var by = criteria switch { null => ["time"], "none" => [], "either" or "both" => ["time", "size"], _ => criteria.Split(',', StringSplitOptions.TrimEntries) };
        if (by.FirstOrDefault(c => c is not ("time" or "size" or "checksum")) is not null) throw new ScriptException($"Unknown criteria '{criteria}'.");
        if (direction == SyncDirection.Both) by = ["time"];
        var preview = a.Has("preview");
        var copy = ReadOptions(a, true);
        var options = new SyncOptions
        {
            Direction = direction, Mode = a.Has("mirror") && direction != SyncDirection.Both ? SyncMode.Mirror : SyncMode.Files, Delete = a.Has("delete") && direction != SyncDirection.Both,
            ByTime = by.Contains("time"), BySize = by.Contains("size"), ByChecksum = by.Contains("checksum"),
        };
        RejectUnknown(a);
        var local = Local(a.Positional.ElementAtOrDefault(1) ?? "");
        var remote = Remote(a.Positional.ElementAtOrDefault(2) ?? "");
        if (!Directory.Exists(local)) throw new ScriptException($"Local directory '{local}' does not exist.");
        await SynchronizeAsync(local, remote, options, copy, preview, ct).ConfigureAwait(false);
    }

    private async Task SynchronizeAsync(string local, string remote, SyncOptions options, CopyOptions copy, bool preview, CancellationToken ct)
    {
        var fs = Active.Session.FileSystem;
        var sync = new Synchronizer(LocalFileSystem.Instance, fs, options, copy);
        _host.Print("Comparing...");
        var items = await sync.CompareAsync(local, remote, ct).ConfigureAwait(false);
        if (items.Count == 0) { _host.Print("Nothing to synchronize."); return; }
        _host.Print($"Local '{local}' {options.Direction switch { SyncDirection.Local => "<=", SyncDirection.Remote => "=>", _ => "<=>" }} Remote '{remote}'");
        if (preview)
        {
            foreach (var i in items)
            {
                _host.Print(Describe(i));
                Xml?.Difference(i);
            }
            return;
        }
        _host.Print("Synchronizing...");
        var failures = new List<string>();
        (TransferEngine Engine, bool Download)? current = null;
        using var ended = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _ = ReportAsync();
        async Task ReportAsync()
        {
            while (!ended.IsCancellationRequested)
            {
                await Task.Delay(500, ended.Token).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                if (current is { } c && c.Engine.Progress.FileSize > 0 && !ended.IsCancellationRequested) Progressed?.Invoke(c.Engine.Progress, c.Download);
            }
        }
        try
        {
            await sync.ApplyAsync(items, this, (f, t, root, o) =>
            {
                var engine = CreateEngine(f, t, root, o, confirm: false);
                engine.FileTransferred += x => { if (x.Error != null) lock (failures) failures.Add(x.Error); };
                current = (engine, t.IsLocal);
                return engine;
            }, Active.Session.DeleteRecycleBin, false, new TransferProgress(), ct, i =>
            {
                if (!i.IsDelete) return;
                _host.Print(Describe(i));
                if (i.Action == SyncAction.DeleteRemote) Xml?.Action("rm", [("filename", i.Remote!.FullPath)]);
            }).ConfigureAwait(false);
        }
        finally { ended.Cancel(); Active.Session.Invalidate(remote); }
        if (failures.Count > 0) { AnyError = true; if (Batch != BatchMode.Continue) throw new ScriptException(string.Join('\n', failures)); }
    }

    private static string Describe(SyncItem i)
    {
        var (l, r) = (i.Local?.FullPath ?? Path.Combine(i.LocalDirectory, i.Name), i.Remote?.FullPath ?? RemotePath.Combine(i.RemoteDirectory, i.Name));
        return i.Action switch
        {
            SyncAction.UploadNew => $"New file:     {l} => {r}", SyncAction.UploadUpdate => $"Updated file: {l} => {r}",
            SyncAction.DownloadNew => $"New file:     {r} => {l}", SyncAction.DownloadUpdate => $"Updated file: {r} => {l}",
            SyncAction.DeleteRemote => $"Deleted:      {r}", _ => $"Deleted:      {l}",
        };
    }

    private async Task KeepUpToDateAsync(Arguments a, CancellationToken ct)
    {
        var copy = ReadOptions(a, true);
        var delete = a.Has("delete");
        RejectUnknown(a);
        var local = Local(a.Positional.ElementAtOrDefault(0) ?? "");
        var remote = Remote(a.Positional.ElementAtOrDefault(1) ?? "");
        if (!Directory.Exists(local)) throw new ScriptException($"Local directory '{local}' does not exist.");
        using var watcher = new DirectoryWatcher(local, true);
        _host.Print("Watching for changes, press Ctrl-C to abort...");
        try
        {
            await watcher.RunAsync((folder, recurse, token) =>
                SynchronizeAsync(folder.Length == 0 ? local : Path.Combine(local, folder), RemotePath.Combine(remote, folder.Replace('\\', '/')),
                    new() { Direction = SyncDirection.Remote, Delete = delete, Recurse = recurse }, copy, false, token), e => _host.Print(e.Message), ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { _host.Print("Stopped watching."); }
    }

    // ---- Questions ----

    public async Task<OverwriteReply> AskOverwriteAsync(OverwriteQuestion q, CancellationToken ct)
    {
        if (Batch != BatchMode.Off) { _host.Print($"Skipped '{q.Target.FullPath}', which already exists. Use 'option confirm off' to overwrite."); return new(OverwriteAnswer.No); }
        OverwriteAnswer[] answers = [OverwriteAnswer.Yes, OverwriteAnswer.No, OverwriteAnswer.YesToAll, OverwriteAnswer.NoToAll, OverwriteAnswer.NewerOnly, OverwriteAnswer.Cancel];
        var i = await _host.ChooseAsync($"File '{q.Target.FullPath}' already exists. Overwrite?\nNew:      {q.Source.Size,12} bytes, {q.Source.Modified?.ToLocalTime()}\nExisting: {q.Target.Size,12} bytes, {q.Target.Modified?.ToLocalTime()}",
            ["Yes", "No", "yes to All", "no to aLl", "newer Only", "Cancel"], ct).ConfigureAwait(false);
        return new(i == null ? OverwriteAnswer.No : answers[i.Value]);
    }

    public async Task<bool> AskResumeAsync(FileItem source, FileItem partial, CancellationToken ct) =>
        Batch != BatchMode.Off || await _host.ChooseAsync($"The file '{source.Name}' was transferred only partially. Resume?", ["Yes", "No"], ct).ConfigureAwait(false) != 1;

    public async Task<ErrorAnswer> AskErrorAsync(string message, CancellationToken ct)
    {
        if (Batch is BatchMode.Abort) return ErrorAnswer.Abort;
        if (Batch != BatchMode.Off) { _host.Print(message); AnyError = true; return ErrorAnswer.Skip; }
        ErrorAnswer[] answers = [ErrorAnswer.Retry, ErrorAnswer.Skip, ErrorAnswer.SkipAll, ErrorAnswer.Abort];
        var i = await _host.ChooseAsync(message, ["Retry", "Skip", "skip All", "aBort"], ct).ConfigureAwait(false);
        return i == null ? ErrorAnswer.Abort : answers[i.Value];
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var s in _sessions) await s.Session.DisposeAsync().ConfigureAwait(false);
        _sessions.Clear();
        _active = null;
        Xml?.Dispose();
    }
}
