using System.Globalization;
using SuperSFTP.Core.Files;
using SuperSFTP.Core.FileSystems;
using SuperSFTP.Core.Sync;
using SuperSFTP.Core.Transfer;

namespace SuperSFTP.Core.Scripting;

/// <summary>The commands that transfer files.</summary>
public sealed partial class ScriptEngine
{
    /// <summary>The transfer settings of the program, changed by the switches of a command.</summary>
    private CopyOptions ReadOptions(Arguments a)
    {
        var o = _config.Settings.DefaultCopyOptions with { };
        string Needed(string name) => a.Value(name) is { Length: > 0 } value ? value : throw new ScriptException($"Switch '{name}' needs a value.");

        if (a.Has("preservetime")) o.PreserveTime = true;
        if (a.Has("nopreservetime")) o.PreserveTime = false;
        if (a.Has("permissions")) (o.PreservePermissions, o.Permissions) = (true, ReadPermissions(Needed("permissions")).Octal);
        if (a.Has("nopermissions")) o.PreservePermissions = false;
        if (a.Has("speed")) o.SpeedLimit = int.TryParse(Needed("speed"), NumberStyles.None, CultureInfo.InvariantCulture, out var speed) ? speed : throw new ScriptException("Switch 'speed' needs a number of KB per second.");
        if (a.Has("transfer"))
            o.Mode = Needed("transfer").ToLowerInvariant() switch
            {
                "binary" => TransferMode.Binary, "ascii" => TransferMode.Ascii, "automatic" => TransferMode.Automatic,
                var other => throw new ScriptException($"Unknown value '{other}' for 'transfer'. Use binary, ascii or automatic."),
            };
        if (a.Has("filemask"))
        {
            o.FileMask = a.Value("filemask") ?? "";
            if (!FileMask.TryParse(o.FileMask, out _, out var error)) throw new ScriptException(error);
        }
        if (a.Has("resumesupport"))
        {
            var state = Needed("resumesupport");
            if (int.TryParse(state, NumberStyles.None, CultureInfo.InvariantCulture, out var kilobytes)) (o.Resume, o.ResumeThreshold) = (ResumeSupport.Smart, kilobytes * 1024L);
            else o.Resume = ReadSwitch("resumesupport", state) ? ResumeSupport.On : ResumeSupport.Off;
        }
        if (a.Has("neweronly")) o.NewerOnly = true;
        if (a.List("rawtransfersettings") is { } raw) o.SetRaw(raw);
        return o;
    }

    private TimeSpan ReconnectFor => TimeSpan.FromSeconds(_reconnectSeconds ?? 0);
    private TimeSpan ReconnectDelay => TimeSpan.FromSeconds(Math.Max(1, _config.Settings.ReconnectDelaySeconds));

    private TransferEngine CreateEngine(IFileSystem from, IFileSystem to, string root, CopyOptions options, bool confirm, bool move = false, bool resume = false, bool append = false)
    {
        var session = Active.Session;
        var engine = new TransferEngine(from, to, root, options, new Questions(this), confirm)
        {
            Move = move, ForceResume = resume, Append = append,
            FollowDirectoryLinks = session.Data.FollowDirectorySymlinks, RemoteCrLf = session.Data.EOLType == 1,
            OverwriteRecycleBin = to.IsLocal ? null : session.OverwriteRecycleBin,
            AutoReconnect = _config.Settings.AutoReconnect, ReconnectDelay = ReconnectDelay, ReconnectFor = ReconnectFor,
        };
        engine.Message += _host.Print;
        engine.FileTransferred += file => Report(file, upload: from.IsLocal);
        return engine;
    }

    /// <summary>Tells the user and the XML log about a file.</summary>
    private void Report(TransferredFile file, bool upload)
    {
        if (file is { Error: null, IsDirectory: false }) _host.Print(FormattableString.Invariant($"{file.Source} -> {file.Target} ({file.Size} bytes)"));
        if (Xml == null) return;
        if (file.IsDirectory && file.Error == null)
        {
            if (upload) Xml.Write("mkdir", null, XmlLog.Value("filename", file.Target));
            return;
        }
        Xml.Write(upload ? "upload" : "download", file.Error, XmlLog.Value("filename", file.Source), XmlLog.Value("destination", file.Target), XmlLog.Value("size", file.Size));
        if (file.Error != null) return;
        if (upload && file.Permissions is { } rights) Xml.Write("chmod", null, XmlLog.Value("filename", file.Target), XmlLog.Value("permissions", rights));
        if (upload && file.Modified is { } time) Xml.Write("touch", null, XmlLog.Value("filename", file.Target), XmlLog.Value("modification", time));
        if (!upload && file.SourceRemoved) Xml.Write("rm", null, XmlLog.Value("filename", file.Source));
    }

    /// <summary>Shows the progress while something runs.</summary>
    private async Task WatchAsync(TransferProgress progress, Func<Task> action)
    {
        using var stop = new CancellationTokenSource();
        var showing = ShowAsync(stop.Token);
        try { await action().ConfigureAwait(false); }
        finally
        {
            await stop.CancelAsync().ConfigureAwait(false);
            await showing.ConfigureAwait(false);
            _host.Progress(null);
        }

        async Task ShowAsync(CancellationToken ct)
        {
            using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(500));
            try
            {
                while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
                    if (progress.FileSize > 0) _host.Progress(FormattableString.Invariant($"{progress.CurrentFile}  {progress.FileFraction:P0}  {progress.BytesPerSecond / 1024:N0} KB/s"));
            }
            catch (OperationCanceledException) { }
        }
    }

    private Task DownloadAsync(Arguments a, CancellationToken ct) => TransferAsync(a, upload: false, ct);
    private Task UploadAsync(Arguments a, CancellationToken ct) => TransferAsync(a, upload: true, ct);

    private async Task TransferAsync(Arguments a, bool upload, CancellationToken ct)
    {
        var remote = Active.Fs;
        var (from, to) = upload ? ((IFileSystem)LocalFileSystem.Instance, remote) : (remote, LocalFileSystem.Instance);
        var options = ReadOptions(a);
        var (resume, append) = (a.Has("resume"), a.Has("append"));
        if (resume && append) throw new ScriptException("The switches 'resume' and 'append' cannot be used together.");

        var words = a.Positional;
        var (sources, target) = words.Count == 1 ? (words, "") : (words[..^1], words[^1]);
        if (upload && sources.Contains("-")) { await UploadInputAsync(sources, target, ct).ConfigureAwait(false); return; }
        if (!upload && target == "-") { await DownloadToOutputAsync(sources, ct).ConfigureAwait(false); return; }

        var (folder, mask) = target.Length == 0 ? (".", "") : SplitTarget(target, local: !upload);
        var directory = upload ? Remote(folder) : Local(folder);
        var items = await FindAllAsync(sources, local: upload, links: false, ct).ConfigureAwait(false);
        if (a.Has("latest") && items.Count > 0) items = items.Where(i => !i.IsDirectory).MaxBy(i => i.Modified ?? DateTime.MinValue) is { } newest ? [newest] : throw new ScriptException("There is no file among those that match.");
        if (items.Count == 0) return;
        await CheckTargetAsync(to, directory, mask, items.Count, mayJoin: append, ct).ConfigureAwait(false);
        if (mask.Length > 0) options.NameMask = mask;

        // File masks can name directories, which count from where the files are.
        foreach (var group in items.GroupBy(i => from.GetParent(i.FullPath) ?? i.FullPath).ToList())
        {
            var engine = CreateEngine(from, to, group.Key, options, Confirm && !resume && !append, move: a.Has("delete"), resume, append);
            await WatchAsync(engine.Progress, () => engine.RunAsync([.. group], directory, ct)).ConfigureAwait(false);
            if (engine.Errors.Count > 0) AnyError = true;
        }
    }

    /// <summary>For "put - name". The length has to be known before, so the input is kept in a file first.</summary>
    private async Task UploadInputAsync(List<string> sources, string target, CancellationToken ct)
    {
        if (sources.Count > 1) throw new ScriptException("The standard input cannot be uploaded together with files.");
        var (folder, name) = SplitTarget(target, local: false);
        if (name.Length == 0 || name.AsSpan().ContainsAny('*', '?')) throw new ScriptException("Specify the name that the file gets on the server, as in: put - backup.sql");
        var path = Active.Fs.Combine(Remote(folder), name);
        await CheckTargetAsync(Active.Fs, Remote(folder), name, 1, mayJoin: false, ct).ConfigureAwait(false);
        await using var kept = new FileStream(Path.Combine(Path.GetTempPath(), Path.GetRandomFileName()), FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 1 << 17, FileOptions.DeleteOnClose | FileOptions.Asynchronous);
        await using (var input = _host.OpenInput()) await input.CopyToAsync(kept, ct).ConfigureAwait(false);
        var size = kept.Length;
        kept.Position = 0;
        await LogAsync("upload", () => Active.Fs.UploadAsync(kept, path, 0, size, ct), XmlLog.Value("filename", "-"), XmlLog.Value("destination", path), XmlLog.Value("size", size)).ConfigureAwait(false);
        _host.Print(FormattableString.Invariant($"- -> {path} ({size} bytes)"));
    }

    private async Task DownloadToOutputAsync(List<string> sources, CancellationToken ct)
    {
        var items = await FindAllAsync(sources, local: false, links: false, ct).ConfigureAwait(false);
        if (items.Find(i => i.IsDirectory) is { } directory) throw new ScriptException($"'{directory.FullPath}' is a directory and cannot be written to the standard output.");
        await using var output = _host.OpenOutput();
        foreach (var item in items)
            await LogAsync("download", () => Active.Fs.DownloadAsync(item.FullPath, output, 0, ct), XmlLog.Value("filename", item.FullPath), XmlLog.Value("destination", "-"), XmlLog.Value("size", item.Size)).ConfigureAwait(false);
        await output.FlushAsync(ct).ConfigureAwait(false);
    }

    // Synchronizing

    /// <summary>Tries again after connecting anew when the connection is lost. Transfers do that by themselves.</summary>
    private async Task<T> RetryAsync<T>(Func<Task<T>> action, CancellationToken ct)
    {
        var deadline = DateTime.UtcNow + ReconnectFor;
        while (true)
        {
            try { return await action().ConfigureAwait(false); }
            catch (ConnectionLostException e) when (_config.Settings.AutoReconnect && (_reconnectSeconds == null || DateTime.UtcNow < deadline))
            {
                _host.Print($"{e.Message} Reconnecting ...");
                await Task.Delay(ReconnectDelay, ct).ConfigureAwait(false);
                try { await Active.Fs.ConnectAsync(ct).ConfigureAwait(false); }
                catch (ConnectionLostException) { } // the next attempt fails, too, and comes back here
            }
        }
    }

    private static SyncOptions ReadCriteria(Arguments a, SyncDirection direction)
    {
        if (direction == SyncDirection.Both) return new() { Direction = direction };
        var (time, size, checksum) = (true, false, false);
        if (a.Has("criteria"))
        {
            (time, size) = (false, false);
            foreach (var word in (a.Value("criteria") ?? "").Split(',', StringSplitOptions.TrimEntries))
            {
                switch (word.ToLowerInvariant())
                {
                    case "time": time = true; break;
                    case "size": size = true; break;
                    case "either": (time, size) = (true, true); break;
                    case "checksum": checksum = true; break;
                    case "none": break;
                    default: throw new ScriptException($"Unknown value '{word}' for 'criteria'. Use time, size, checksum, either or none.");
                }
            }
        }
        return new() { Direction = direction, Mode = a.Has("mirror") ? SyncMode.Mirror : SyncMode.Files, Delete = a.Has("delete"), ByTime = time, BySize = size, ByChecksum = checksum };
    }

    private async Task SynchronizeAsync(Arguments a, CancellationToken ct)
    {
        var direction = a.Positional[0].ToLowerInvariant() switch
        {
            "local" => SyncDirection.Local, "remote" => SyncDirection.Remote, "both" => SyncDirection.Both,
            _ => throw new ScriptException($"Unknown value '{a.Positional[0]}'. The first word after 'synchronize' has to be local, remote or both."),
        };
        var remote = Active.Fs;
        var local = a.Positional.Count > 1 ? Local(a.Positional[1]) : LocalDirectory;
        var target = a.Positional.Count > 2 ? Remote(a.Positional[2]) : Active.Directory;
        var (sync, copy) = (ReadCriteria(a, direction), ReadOptions(a));

        var synchronizer = new Synchronizer(LocalFileSystem.Instance, remote, sync, copy);
        synchronizer.Comparing += directory => _host.Progress($"Comparing {directory}");
        var items = (await RetryAsync(() => synchronizer.CompareAsync(local, target, ct), ct).ConfigureAwait(false)).Where(i => i.Checked).ToList();
        _host.Progress(null);
        if (items.Count == 0)
        {
            const string nothing = "Nothing to synchronize.";
            if (_failOnNoMatch) throw new ScriptException(nothing);
            _host.Print(nothing);
            return;
        }
        foreach (var item in items) _host.Print(Describe(item));
        if (a.Has("preview"))
        {
            foreach (var item in items) Xml?.Write(XmlDifference(item));
            return;
        }
        await ApplyAsync(synchronizer, items, ct).ConfigureAwait(false);
    }

    private async Task ApplyAsync(Synchronizer synchronizer, List<SyncItem> items, CancellationToken ct)
    {
        var total = new TransferProgress();
        await synchronizer.ApplyAsync(items, new Questions(this), (from, to, root, options) => CreateEngine(from, to, root, options, confirm: false), Active.Session.DeleteRecycleBin, localRecycle: false, total, ct,
            item => { if (item.Action == SyncAction.DeleteRemote) Xml?.Write("rm", null, XmlLog.Value("filename", item.Remote!.FullPath)); }).ConfigureAwait(false);
        if (total.FilesSkipped > 0) AnyError = true;
    }

    private static string Describe(SyncItem item)
    {
        var what = item.Action switch
        {
            SyncAction.UploadNew or SyncAction.DownloadNew => "New",
            SyncAction.DeleteLocal or SyncAction.DeleteRemote => "Obsolete",
            _ => "Changed",
        };
        var side = item.Action switch { SyncAction.DeleteLocal => "delete here", SyncAction.DeleteRemote => "delete on the server", _ => item.IsUpload ? "upload" : "download" };
        return $"{what} file: {(item.Action is SyncAction.DownloadNew or SyncAction.DownloadUpdate or SyncAction.DeleteRemote ? item.Remote : item.Local)!.FullPath} ({(item.IsDirectory ? "directory, " : "")}{side})";
    }

    /// <summary>The names of the actions are those of the schema.</summary>
    private static System.Xml.Linq.XElement XmlDifference(SyncItem item)
    {
        static IEnumerable<object?> File(FileItem? i) => i == null ? [] :
        [
            XmlLog.Value("filename", i.FullPath), XmlLog.Value("type", i.IsDirectory ? "D" : "-"),
            i.Modified is { } time ? XmlLog.Value("modification", time) : null, i.IsDirectory ? null : XmlLog.Value("size", i.Size),
        ];
        var (first, second) = item.IsDownload || item.Action == SyncAction.DeleteRemote ? (item.Remote, item.Local) : (item.Local, item.Remote);
        return XmlLog.Element("difference", [XmlLog.Value("action", item.Action.ToString().ToLowerInvariant()), .. File(first), .. File(second)]);
    }

    private async Task KeepUpToDateAsync(Arguments a, CancellationToken ct)
    {
        const int patience = 3;
        var remote = Active.Fs;
        var local = a.Positional.Count > 0 ? Local(a.Positional[0]) : LocalDirectory;
        if (!Directory.Exists(local)) throw new RemoteFileNotFoundException(local);
        var target = await CheckDirectoryAsync(remote, a.Positional.Count > 1 ? Remote(a.Positional[1]) : Active.Directory, ct).ConfigureAwait(false);
        var copy = ReadOptions(a);
        var failures = 0;

        using var watcher = new DirectoryWatcher(local, recurse: true);
        _host.Print($"Watching {local} for changes. Press Ctrl+C to stop.");
        try { await watcher.RunAsync(ChangedAsync, Failed, ct).ConfigureAwait(false); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { _host.Print("Stopped watching."); }

        async Task ChangedAsync(string folder, bool everything, CancellationToken stop)
        {
            try
            {
                string There() => RemotePath.Combine(target, folder.Replace(Path.DirectorySeparatorChar, '/'));
                // A new directory is uploaded with the one that it is in.
                while (folder.Length > 0 && await RetryAsync(() => remote.StatAsync(There(), stop), stop).ConfigureAwait(false) == null) folder = Path.GetDirectoryName(folder) ?? "";
                var options = new SyncOptions { Direction = SyncDirection.Remote, Delete = a.Has("delete"), BySize = true, Recurse = everything };
                var synchronizer = new Synchronizer(LocalFileSystem.Instance, remote, options, copy);
                var (here, there) = (Path.Combine(local, folder), folder.Length == 0 ? target : There());
                var items = (await RetryAsync(() => synchronizer.CompareAsync(here, there, stop), stop).ConfigureAwait(false)).Where(i => i.Checked).ToList();
                foreach (var item in items.Where(i => i.IsDelete)) _host.Print(Describe(item));
                await ApplyAsync(synchronizer, items, stop).ConfigureAwait(false);
                failures = 0;
            }
            // The watcher tries again after errors of this kind, since the file may still be written.
            catch (OperationCanceledException e) when (!stop.IsCancellationRequested) { throw new FileSystemException(e.InnerException?.Message ?? e.Message, e); }
        }

        void Failed(Exception e)
        {
            _host.Print(e.Message);
            if (e is ConnectionLostException || ++failures <= patience) return;
            failures = 0;
            AnyError = true;
            if (Batch != BatchMode.Continue) throw new ScriptException($"Gave up after {patience + 1} attempts. {e.Message}", e);
        }
    }
}
