using System.Globalization;
using SuperSFTP.Core.Config;
using SuperSFTP.Core.Files;
using SuperSFTP.Core.FileSystems;
using SuperSFTP.Core.Transfer;

namespace SuperSFTP.Core.Scripting;

/// <summary>The commands that need no transfer.</summary>
public sealed partial class ScriptEngine
{
    private Dictionary<string, Func<Arguments, CancellationToken, Task>> Handlers() => new()
    {
        ["call"] = CallAsync,
        ["cd"] = ChangeDirectoryAsync,
        ["checksum"] = ChecksumAsync,
        ["chmod"] = ChangeModeAsync,
        ["close"] = CloseAsync,
        ["cp"] = (a, ct) => MoveOrCopyAsync(a, copy: true, ct),
        ["echo"] = (a, _) => Print(a.Positional[0]),
        ["exit"] = (_, _) => { Exited = true; return Task.CompletedTask; },
        ["get"] = DownloadAsync,
        ["help"] = (a, _) => Print(a.Positional.Count == 0 ? ScriptHelp.Overview() : string.Join("\n\n", a.Positional.Select(w => ScriptHelp.Find(w).Text))),
        ["keepuptodate"] = KeepUpToDateAsync,
        ["lcd"] = ChangeLocalDirectoryAsync,
        ["lls"] = ListLocalAsync,
        ["ln"] = LinkAsync,
        ["lpwd"] = (_, _) => Print(LocalDirectory),
        ["ls"] = ListAsync,
        ["mkdir"] = MakeDirectoryAsync,
        ["mv"] = (a, ct) => MoveOrCopyAsync(a, copy: false, ct),
        ["open"] = OpenCommandAsync,
        ["option"] = OptionAsync,
        ["put"] = UploadAsync,
        ["pwd"] = (_, _) => Print(Active.Directory),
        ["rm"] = (a, ct) => DeleteAsync(a, onlyDirectories: false, ct),
        ["rmdir"] = (a, ct) => DeleteAsync(a, onlyDirectories: true, ct),
        ["session"] = SwitchSessionAsync,
        ["stat"] = StatAsync,
        ["synchronize"] = SynchronizeAsync,
    };

    private Task Print(string text) { _host.Print(text); return Task.CompletedTask; }

    /// <summary>Does something and writes to the XML log whether it worked.</summary>
    private async Task LogAsync(string operation, Func<Task> action, params System.Xml.Linq.XElement?[] details)
    {
        try { await action().ConfigureAwait(false); }
        catch (Exception e) when (IsExpected(e) || e is OperationCanceledException) { Xml?.Write(operation, e.InnerException is { } inner && e is OperationCanceledException ? inner.Message : e.Message, details); throw; }
        Xml?.Write(operation, null, details);
    }

    // Paths and masks

    private string Remote(string path) => Active.Session.ResolvePath(path, Active.Directory);

    private string Local(string path)
    {
        // Scripts are written for Windows. Elsewhere, only the tests run.
        if (Path.DirectorySeparatorChar != '\\') path = path.Replace('\\', Path.DirectorySeparatorChar);
        return Path.GetFullPath(path, LocalDirectory);
    }

    /// <summary>Whether the last part of a path stands for several names.</summary>
    private static bool HasMask(string path, bool local)
    {
        var name = path[(path.LastIndexOfAny(local ? ['/', '\\'] : ['/']) + 1)..];
        return local ? name.AsSpan().ContainsAny('*', '?') : FileMask.IsMask(name);
    }

    /// <summary>What a mask matches among some files. On this computer, a bracket is a character like others.</summary>
    private static List<FileItem> Filter(IEnumerable<FileItem> items, string mask, bool local)
    {
        // "*.*" means everything, as it always has.
        var wildcard = new Wildcard(mask == "*.*" ? "*" : local ? mask.Replace("[", "[[]") : mask);
        return [.. items.Where(i => i.Name is not ("." or "..") && wildcard.Matches(i.Name)).OrderBy(i => i.Name, StringComparer.OrdinalIgnoreCase)];
    }

    /// <summary>Finds the files that a word of a command means: one that has to exist, or those that fit a mask.</summary>
    /// <param name="links">Whether a link is meant itself, and not the file that it leads to.</param>
    private async Task<List<FileItem>> FindAsync(string word, bool local, bool links, CancellationToken ct)
    {
        IFileSystem fs = local ? LocalFileSystem.Instance : Active.Fs;
        var path = local ? Local(word) : Remote(word);
        if (HasMask(word, local))
        {
            // A name with brackets can also be meant as it is.
            if (!local && !word.AsSpan().ContainsAny('*', '?') && await fs.StatAsync(path, ct).ConfigureAwait(false) is { } exact) return [exact];
            var directory = fs.GetParent(path) ?? path;
            var found = Filter(await fs.ListAsync(directory, ct).ConfigureAwait(false), fs.GetName(path), local);
            if (found.Count == 0) NoMatch(path);
            return found;
        }
        // Only a listing tells a link from its target.
        if (links && !local && fs.GetParent(path) is { } parent && fs.Capabilities.HasFlag(Capability.SymbolicLinks))
        {
            try { if ((await fs.ListAsync(parent, ct).ConfigureAwait(false)).FirstOrDefault(i => i.Name == fs.GetName(path)) is { } listed) return [listed]; }
            catch (FileSystemException e) when (e is not ConnectionLostException) { } // the directory may be closed to listing
        }
        return [await fs.StatAsync(path, ct).ConfigureAwait(false) ?? throw new RemoteFileNotFoundException(path)];
    }

    private async Task<List<FileItem>> FindAllAsync(IEnumerable<string> words, bool local, bool links, CancellationToken ct)
    {
        var result = new List<FileItem>();
        foreach (var word in words) result.AddRange(await FindAsync(word, local, links, ct).ConfigureAwait(false));
        return [.. result.DistinctBy(i => i.FullPath)];
    }

    private void NoMatch(string mask)
    {
        var message = $"No file matches '{mask}'.";
        if (_failOnNoMatch) throw new ScriptException(message);
        _host.Print(message);
    }

    /// <summary>Splits a target such as "backup/*.bak" into the directory and the mask for the names.</summary>
    private static (string Directory, string Mask) SplitTarget(string target, bool local)
    {
        var cut = target.LastIndexOfAny(local ? ['/', '\\'] : ['/']) + 1;
        // A backslash before a wildcard does not end a directory.
        var (directory, mask) = (target[..cut], target[cut..]);
        if (mask is "." or "..") return (target, "");
        if (local && cut == 0 && mask.Length == 2 && mask[1] == ':') return (target, "");
        return (directory.Length == 0 ? "." : directory, mask);
    }

    /// <summary>Checks that a target that was given as a name can be one.</summary>
    private static async Task CheckTargetAsync(IFileSystem fs, string directory, string mask, int files, bool mayJoin, CancellationToken ct)
    {
        if (mask.Length == 0 || mask.AsSpan().ContainsAny('*', '?')) return;
        var path = fs.Combine(directory, mask);
        if (await fs.StatAsync(path, ct).ConfigureAwait(false) is { IsDirectory: true }) throw new ScriptException($"'{path}' is a directory. Put a {(fs.IsLocal ? "backslash" : "slash")} at its end to use it as the target.");
        if (files > 1 && !mayJoin) throw new ScriptException($"Several files cannot all get the name '{mask}'.");
    }

    // Listings

    private static string Describe(FileItem i)
    {
        var kind = i.Kind switch { FileKind.Directory => 'd', FileKind.Link => 'l', FileKind.Special => 's', _ => '-' };
        var time = i.Modified?.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) ?? "";
        var link = i.IsLink && i.LinkTarget != null ? " -> " + i.LinkTarget : "";
        return FormattableString.Invariant($"{kind}{i.Permissions?.ToString() ?? "---------"} {i.Owner,-8} {i.Group,-8} {i.Size,14} {time,-19} {i.Name}{link}");
    }

    private static string DescribeLocal(FileItem i) =>
        FormattableString.Invariant($"{i.Modified?.ToLocalTime():yyyy-MM-dd HH:mm:ss} {(i.IsDirectory ? "<DIR>" : i.Size.ToString(CultureInfo.InvariantCulture)),16} {i.Name}");

    private static System.Xml.Linq.XElement XmlFile(FileItem i, bool withName) => XmlLog.Element("file",
        withName ? XmlLog.Value("filename", i.Name) : null,
        XmlLog.Value("type", i.Kind switch { FileKind.Directory => "D", FileKind.Link => "L", FileKind.Special => "S", _ => "-" }),
        i.IsDirectory ? null : XmlLog.Value("size", i.Size),
        i.Modified is { } time ? XmlLog.Value("modification", time) : null,
        i.Permissions is { } rights ? XmlLog.Value("permissions", rights) : null,
        i.Owner.Length > 0 ? XmlLog.Value("owner", i.Owner) : null,
        i.Group.Length > 0 ? XmlLog.Value("group", i.Group) : null);

    private async Task ListAsync(Arguments a, CancellationToken ct)
    {
        var fs = Active.Fs;
        var path = Remote(a.Positional.FirstOrDefault() ?? ".");
        List<FileItem> items = [];
        try
        {
            if (a.Positional is [var word] && HasMask(word, local: false)) items = await FindAsync(word, local: false, links: true, ct).ConfigureAwait(false);
            else if (path != "/" && await fs.StatAsync(path, ct).ConfigureAwait(false) is { IsDirectory: false } file) items = [file];
            else items = Filter(await fs.ListAsync(path, ct).ConfigureAwait(false), "*", local: false);
        }
        catch (Exception e) when (IsExpected(e)) { Xml?.Write("ls", e.Message, XmlLog.Value("destination", path), XmlLog.Element("files")); throw; }
        foreach (var item in items) _host.Print(Describe(item));
        Xml?.Write("ls", null, XmlLog.Value("destination", path), XmlLog.Element("files", items.Select(i => XmlFile(i, withName: true))));
    }

    private async Task ListLocalAsync(Arguments a, CancellationToken ct)
    {
        List<FileItem> items;
        if (a.Positional is [var word] && HasMask(word, local: true)) items = await FindAsync(word, local: true, links: false, ct).ConfigureAwait(false);
        else
        {
            var path = a.Positional is [var given] ? Local(given) : LocalDirectory;
            items = File.Exists(path) ? await FindAsync(a.Positional[0], local: true, links: false, ct).ConfigureAwait(false)
                : Filter(await LocalFileSystem.Instance.ListAsync(path, ct).ConfigureAwait(false), "*", local: true);
        }
        foreach (var item in items) _host.Print(DescribeLocal(item));
    }

    private async Task StatAsync(Arguments a, CancellationToken ct)
    {
        var path = Remote(a.Positional[0]);
        FileItem item;
        try { item = await Active.Fs.StatAsync(path, ct).ConfigureAwait(false) ?? throw new RemoteFileNotFoundException(path); }
        catch (Exception e) when (IsExpected(e)) { Xml?.Write("stat", e.Message, XmlLog.Value("filename", path)); throw; }
        _host.Print(Describe(item));
        Xml?.Write("stat", null, XmlLog.Value("filename", path), XmlFile(item, withName: false));
    }

    // Directories

    private async Task ChangeDirectoryAsync(Arguments a, CancellationToken ct)
    {
        var active = Active;
        active.Directory = a.Positional is [var path] ? await CheckDirectoryAsync(active.Fs, Remote(path), ct).ConfigureAwait(false) : active.Session.HomeDirectory;
        _host.Print(active.Directory);
    }

    private Task ChangeLocalDirectoryAsync(Arguments a, CancellationToken ct)
    {
        var path = Local(a.Positional[0]);
        if (!Directory.Exists(path)) throw new RemoteFileNotFoundException(path);
        LocalDirectory = path;
        return Print(path);
    }

    private Task MakeDirectoryAsync(Arguments a, CancellationToken ct)
    {
        var path = Remote(a.Positional[0]);
        return LogAsync("mkdir", () => Active.Fs.CreateDirectoryAsync(path, ct), XmlLog.Value("filename", path));
    }

    // Files on the server

    private async Task DeleteAsync(Arguments a, bool onlyDirectories, CancellationToken ct)
    {
        var active = Active;
        var items = await FindAllAsync(a.Positional, local: false, links: true, ct).ConfigureAwait(false);
        if (items.Exists(i => i.FullPath == "/")) throw new ScriptException("The root directory cannot be deleted.");
        if (onlyDirectories && items.Find(i => i.Kind != FileKind.Directory) is { } other) throw new ScriptException($"'{other.FullPath}' is not a directory.");
        foreach (var item in items)
        {
            var progress = new TransferProgress();
            await LogAsync("rm", () => FileOperations.DeleteAsync(active.Fs, [item], active.Session.DeleteRecycleBin, false, new Questions(this), progress, ct), XmlLog.Value("filename", item.FullPath)).ConfigureAwait(false);
            // What was skipped is still there and has been reported.
            if (progress.FilesSkipped == 0) _host.Print($"Deleted: {item.FullPath}");
        }
    }

    private async Task MoveOrCopyAsync(Arguments a, bool copy, CancellationToken ct)
    {
        var fs = Active.Fs;
        var (folder, mask) = SplitTarget(a.Positional[^1], local: false);
        var directory = Remote(folder);
        var items = await FindAllAsync(a.Positional.SkipLast(1), local: false, links: true, ct).ConfigureAwait(false);
        await CheckTargetAsync(fs, directory, mask, items.Count, mayJoin: false, ct).ConfigureAwait(false);
        foreach (var item in items)
        {
            var target = fs.Combine(directory, mask.Length == 0 ? item.Name : NameMask.Apply(item.Name, mask));
            if (target == item.FullPath) throw new ScriptException($"'{target}' cannot be {(copy ? "copied" : "moved")} to itself.");
            await LogAsync(copy ? "cp" : "mv", () => copy ? fs.CopyAsync(item, target, ct) : fs.RenameAsync(item.FullPath, target, ct),
                XmlLog.Value("filename", item.FullPath), XmlLog.Value("destination", target)).ConfigureAwait(false);
            _host.Print($"{item.FullPath} -> {target}");
        }
    }

    private async Task ChangeModeAsync(Arguments a, CancellationToken ct)
    {
        var rights = ReadPermissions(a.Positional[0]);
        foreach (var item in await FindAllAsync(a.Positional.Skip(1), local: false, links: false, ct).ConfigureAwait(false))
        {
            await LogAsync("chmod", () => Active.Fs.SetAttributesAsync(item.FullPath, new() { Permissions = rights }, ct), XmlLog.Value("filename", item.FullPath), XmlLog.Value("permissions", rights)).ConfigureAwait(false);
            _host.Print($"{rights.Octal} {item.FullPath}");
        }
    }

    private static Permissions ReadPermissions(string text) =>
        text.All(char.IsAsciiDigit) && Permissions.TryParse(text, out var rights) ? rights : throw new ScriptException($"'{text}' is not a valid mode. It has three or four octal digits, such as 644.");

    private Task LinkAsync(Arguments a, CancellationToken ct) => Active.Fs.CreateLinkAsync(Remote(a.Positional[1]), a.Positional[0], symbolic: true, ct);

    private async Task ChecksumAsync(Arguments a, CancellationToken ct)
    {
        var (algorithm, path) = (a.Positional[0], Remote(a.Positional[1]));
        string sum;
        try { sum = await Active.Fs.ChecksumAsync(path, algorithm, ct).ConfigureAwait(false); }
        catch (Exception e) when (IsExpected(e)) { Xml?.Write("checksum", e.Message, XmlLog.Value("filename", path), XmlLog.Value("algorithm", algorithm)); throw; }
        _host.Print($"{sum} {path}");
        Xml?.Write("checksum", null, XmlLog.Value("filename", path), XmlLog.Value("algorithm", algorithm), XmlLog.Value("checksum", sum));
    }

    private async Task CallAsync(Arguments a, CancellationToken ct)
    {
        var (command, directory) = (a.Positional[0], Active.Directory);
        List<System.Xml.Linq.XElement> details = [XmlLog.Value("command", command), XmlLog.Value("destination", directory)];
        await LogCallAsync().ConfigureAwait(false);

        async Task LogCallAsync()
        {
            string? problem;
            try
            {
                var result = await Active.Fs.ExecuteAsync(command, directory, ct).ConfigureAwait(false);
                if (result.Output.Length > 0) { _host.Print(result.Output.TrimEnd('\r', '\n')); details.Add(XmlLog.Value("output", result.Output)); }
                if (result.Error.Length > 0) { _host.Print(result.Error.TrimEnd('\r', '\n')); details.Add(XmlLog.Value("erroroutput", result.Error)); }
                problem = result.ExitCode != 0 ? $"The command failed with return code {result.ExitCode}." : result.Error.Length > 0 && result.Output.Length == 0 ? "The command printed only errors." : null;
            }
            catch (Exception e) when (IsExpected(e)) { Xml?.Write("call", e.Message, details); throw; }
            Xml?.Write("call", problem, details);
            if (problem != null) throw new ScriptException(problem);
        }
    }

    // Sessions and options

    private async Task OpenCommandAsync(Arguments a, CancellationToken ct)
    {
        if (a.Positional.Count == 0 && a.Names.Count == 0) throw new ScriptException("Missing parameter for command 'open'. Specify an address or the name of a site.");
        var data = ParseSession(a.Positional.FirstOrDefault(), a, _config);
        if (a.Has("filezilla")) _host.Print($"The same without FileZilla (passwords are left out):\n{CodeGenerator.OpenCommand(data, withPassword: false)}");
        await OpenAsync(data, ct).ConfigureAwait(false);
    }

    private Connection FindConnection(string number) =>
        _connections.Find(c => c.Number.ToString(CultureInfo.InvariantCulture) == number) ?? throw new ScriptException($"There is no session '{number}'.");

    private async Task CloseAsync(Arguments a, CancellationToken ct)
    {
        var connection = a.Positional is [var number] ? FindConnection(number) : Active;
        _connections.Remove(connection);
        await connection.Session.DisposeAsync().ConfigureAwait(false);
        _host.Print($"Session {connection.Name} is closed.");
        if (connection != _active) return;
        _active = _connections.LastOrDefault();
        if (_active != null) _host.Print($"Active session: {_active.Name}");
    }

    private Task SwitchSessionAsync(Arguments a, CancellationToken ct)
    {
        if (a.Positional is [var number]) _active = FindConnection(number);
        else foreach (var connection in _connections) _host.Print(connection.Name);
        return Print(_active == null ? "There is no session." : $"Active session: {_active.Name}");
    }

    private static readonly string[] Options = ["batch", "confirm", "echo", "failonnomatch", "reconnecttime"];

    private Task OptionAsync(Arguments a, CancellationToken ct)
    {
        static string OnOff(bool on) => on ? "on" : "off";
        string Show(string name) => $"{name,-15} " + name switch
        {
            "batch" => Batch.ToString().ToLowerInvariant(),
            "confirm" => OnOff(Confirm),
            "echo" => OnOff(_echo),
            "failonnomatch" => OnOff(_failOnNoMatch),
            _ => _reconnectSeconds?.ToString(CultureInfo.InvariantCulture) ?? "off",
        };
        if (a.Positional.Count == 0) return Print(string.Join('\n', Options.Select(Show)));
        var option = a.Positional[0].ToLowerInvariant();
        if (!Options.Contains(option)) throw new ScriptException($"Unknown option '{option}'. Known are {string.Join(", ", Options)}.");
        if (a.Positional is [_, var value])
        {
            switch (option)
            {
                case "batch":
                    SetBatch(!char.IsAsciiDigit(value[0]) && Enum.TryParse<BatchMode>(value, ignoreCase: true, out var mode) ? mode : throw new ScriptException($"Unknown value '{value}' for 'batch'. Use on, off, abort or continue."));
                    break;
                case "confirm": Confirm = ReadSwitch(option, value); break;
                case "echo": _echo = ReadSwitch(option, value); break;
                case "failonnomatch": _failOnNoMatch = ReadSwitch(option, value); break;
                default:
                    _reconnectSeconds = value.Equals("off", StringComparison.OrdinalIgnoreCase) ? null
                        : int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds) && seconds > 0 ? seconds
                        : throw new ScriptException($"Unknown value '{value}' for 'reconnecttime'. Use a number of seconds, or off.");
                    break;
            }
        }
        return Print(Show(option));
    }
}
