using SuperSFTP.Core;
using SuperSFTP.Core.Config;
using SuperSFTP.Core.Files;
using SuperSFTP.Core.FileSystems;
using SuperSFTP.Core.Scripting;
using SuperSFTP.Core.Sync;
using SuperSFTP.Dialogs;
using SuperSFTP.Ui;

namespace SuperSFTP.Main;

public sealed partial class MainWindow
{
    /// <summary>From /log. Applies to this run only.</summary>
    private string? _logPath;

    /// <param name="owner">Null for the regular check, which says nothing when there is no news or no network.</param>
    public async Task CheckForUpdatesAsync(Microsoft.UI.Xaml.Window? owner = null, bool quiet = false)
    {
        Release? release;
        try { release = await Task.Run(() => UpdateChecker.CheckAsync(UpdateChecker.Feed, UpdateChecker.Current)); }
        catch (Exception e) when (quiet && e is (IOException or FormatException)) { SetStatus("The check for updates failed."); return; }
        Settings.LastUpdateCheck = DateTime.UtcNow;
        App.Config.SaveSettings();
        if (release == null) { if (!quiet) await Messages.InfoAsync(owner ?? this, L.F($"SuperSFTP {UpdateChecker.Current} is the newest version.")); return; }
        if (quiet && Settings.SkippedUpdate == release.Version.ToString()) return;
        var (button, _) = await Messages.AskAsync(owner ?? this, "Update available", L.F($"SuperSFTP {release.Version} is available. You have {UpdateChecker.Current}."), ["Open download page", "Skip this version", "Later"], details: release.Notes.Length > 0 ? release.Notes : null);
        if (button == 0) Launch.Open(release.Page);
        if (button == 1) { Settings.SkippedUpdate = release.Version.ToString(); App.Config.SaveSettings(); }
    }

    /// <summary>For /refresh of another process: reloads the remote panel when it shows the session and directory that are asked for.</summary>
    public Task RefreshAsync(Arguments args, List<string> directory) => GuardAsync(async () =>
    {
        if (Current?.Session is not { IsConnected: true } session) return;
        if (args.Positional.FirstOrDefault() is { } wanted)
        {
            var data = ScriptEngine.ParseSession(wanted, args, App.Config);
            if (!data.HostName.Equals(session.Data.HostName, StringComparison.OrdinalIgnoreCase) || data.PortNumber != session.Data.PortNumber || (data.UserName.Length > 0 && data.UserName != session.Data.UserName)) return;
        }
        if (directory.Count > 0 && RemotePath.TrimEnd(directory[0]) != RemotePath.TrimEnd(Right.Path)) return;
        await Right.RefreshAsync(quiet: true);
    });

    /// <summary>Opens what the command line asks for, the last workspace, or a local tab with the site manager.</summary>
    public Task StartAsync(Arguments args, bool again) => GuardAsync(async () =>
    {
        // The panels handle focus, which exists only after the first layout.
        if (!_root.IsLoaded) { var loaded = new TaskCompletionSource(); _root.Loaded += (_, _) => loaded.TrySetResult(); await loaded.Task; }
        var first = args.Positional.FirstOrDefault();
        if (first == null && args.List("upload") is { Count: > 0 } given)
        {
            // From Explorer's "Send to" menu: the session is chosen here.
            if (Tabs.Count == 0) await OpenLocalTabAsync("", "");
            var before = Current;
            await ShowSiteManagerAsync();
            if (Current != before && Current?.Session != null) await DropPathsAsync([.. given.Select(Path.GetFullPath)], Right, Right.Path, false);
            return;
        }
        if (first == null)
        {
            if (again) return;
            if (Settings.AutoSaveWorkspace && Settings.Workspaces.Find(w => w.Name == "Last session") is { Sessions.Count: > 0 } last) await OpenWorkspaceAsync(last);
            if (Tabs.Count > 0) return;
            await OpenLocalTabAsync(Settings.LeftPanel.LastDirectory, Settings.RightLocalPanel.LastDirectory);
            if (Settings.NewTabIsRemote) await ShowSiteManagerAsync();
            return;
        }

        if (!again && Tabs.Count == 0 && args.Has("synchronize") == false) SetStatus("");
        if (!args.Has("unsafe"))
        {
            if (Settings.Workspaces.Find(w => w.Name.Equals(first, StringComparison.OrdinalIgnoreCase)) is { } workspace) { await OpenWorkspaceAsync(workspace); return; }
            if (args.Has("workspace"))
            {
                if (Tabs.Count == 0) await OpenLocalTabAsync("", "");
                await Messages.ErrorAsync(this, L.F($"There is no workspace '{first}'."));
                return;
            }
            // A folder of the site manager opens all of its sites.
            if (App.Config.FindSite(first) == null && App.Config.Sites.Where(s => s.Name.StartsWith(first.TrimEnd('/') + "/", StringComparison.OrdinalIgnoreCase)).ToList() is { Count: > 0 } folder && !first.Contains("://"))
            {
                foreach (var site in folder) await OpenSessionAsync(site.Clone());
                if (Tabs.Count == 0) await OpenLocalTabAsync("", "");
                return;
            }
        }
        SessionData data;
        string? file = null;
        try
        {
            data = ScriptEngine.ParseSession(first, args, App.Config);
            file = SessionUrl.Parse(first, App.Config.Sites, args.Has("unsafe")).FileName;
        }
        catch (Exception e) when (e is ScriptException or FormatException)
        {
            if (Tabs.Count == 0) await OpenLocalTabAsync("", "");
            await Messages.ErrorAsync(this, e.Message);
            return;
        }
        if (args.Value("sessionname") is { } name) data.Name = name;
        _logPath = args.Value("log") ?? _logPath;
        if (!await OpenSessionAsync(data)) { if (Tabs.Count == 0) await OpenLocalTabAsync("", ""); return; }

        var silent = args.Has("defaults");
        if (args.List("upload") is { Count: > 0 } files) await DropPathsAsync([.. files.Select(Path.GetFullPath)], Right, Right.Path, false);
        else if (args.List("synchronize") is { } sync)
        {
            if (!await GoAsync(sync)) return;
            var d = Settings.Synchronize;
            if (silent) await SynchronizeAsync(Left.Path, Right.Path, new SyncOptions { Direction = d.Direction, Mode = d.Mode, Delete = d.Delete && d.Direction != SyncDirection.Both, ByTime = d.ByTime, BySize = d.BySize && d.Direction != SyncDirection.Both, ByChecksum = d.ByChecksum, ExistingOnly = d.ExistingOnly }, CurrentOptions(), d.Preview);
            else await SynchronizeAsync();
        }
        else if (args.List("keepuptodate") is { } keep) { if (await GoAsync(keep)) await KeepUpToDateAsync(start: silent); }
        else if (args.List("edit") is { Count: > 0 } edit) await EditByNameAsync(edit[0]);
        else if ((args.Has("explore") || args.Has("browse")) && (args.Value("explore") ?? args.Value("browse") ?? file) is { Length: > 0 } shown)
        {
            var full = Current!.Session!.ResolvePath(shown, Right.Path);
            if (await Right.NavigateAsync(RemotePath.GetDirectory(full))) Right.SelectNames([RemotePath.GetFileName(full)]);
        }
        else if (file is { Length: > 0 })
        {
            // A URL of a file offers to download it.
            var item = await Right.Fs.StatAsync(RemotePath.Combine(Right.Path, file)) ?? throw new RemoteFileNotFoundException(file);
            if (item.IsDirectory) { await Right.NavigateAsync(item.FullPath); return; }
            Right.SelectNames([item.Name]);
            await CopyAsync(Right, [item], Left, Left.Path, false, false, ask: true);
        }

        async Task<bool> GoAsync(List<string> paths) => (paths.Count == 0 || await Left.NavigateAsync(Path.GetFullPath(paths[0]))) && (paths.Count < 2 || await Right.NavigateAsync(Current!.Session!.ResolvePath(paths[1], Right.Path)));
        async Task EditByNameAsync(string path)
        {
            var full = Current!.Session!.ResolvePath(path, Right.Path);
            await EditAsync(Right, [await Right.Fs.StatAsync(full) ?? throw new RemoteFileNotFoundException(full)]);
        }
    });
}
