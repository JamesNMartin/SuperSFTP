using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SuperSFTP.Core;
using SuperSFTP.Core.Config;
using SuperSFTP.Core.Files;
using SuperSFTP.Core.FileSystems;
using SuperSFTP.Core.Scripting;
using SuperSFTP.Core.Sync;
using SuperSFTP.Core.Transfer;
using SuperSFTP.Dialogs;
using SuperSFTP.Panels;
using SuperSFTP.Ui;
using Windows.ApplicationModel.DataTransfer;

namespace SuperSFTP.Main;

public sealed partial class MainWindow
{
    public EditorManager Editors => field ??= new EditorManager(this);

    // ---- Shared plumbing ----

    /// <summary>Runs a long operation in the background, with a progress window when it takes noticeable time.</summary>
    /// <param name="toQueue">Hands what is left of the operation to the queue; null when that is impossible.</param>
    public async Task OperateAsync(TransferProgress progress, TransferControl? control, Func<CancellationToken, Task> work, Window? owner = null, Action? toQueue = null)
    {
        using var cancel = new CancellationTokenSource();
        var started = DateTime.UtcNow;
        var task = Task.Run(() => work(cancel.Token));
        ProgressWindow? window = null;
        if (await Task.WhenAny(task, Task.Delay(350)) != task) { window = new ProgressWindow(owner ?? this, progress, control, cancel, toQueue != null); window.Open(); }
        // Keeps the computer awake while work is under way.
        Native.SetThreadExecutionState(0x80000001);
        try { await task; }
        catch (OperationCanceledException) when (window?.ToBackground == true) { toQueue!(); return; }
        finally { Native.SetThreadExecutionState(0x80000000); window?.Finish(true); }
        var took = DateTime.UtcNow - started;
        if (Settings.BeepOnFinish && took.TotalSeconds >= Settings.BeepOnFinishAfterSeconds) Native.MessageBeep(0x40);
        if (took.TotalSeconds >= 10) Notify(L.F($"{L.T(progress.Operation)} finished"), progress.FilesTotal > 0 ? L.F($"{progress.FilesDone} files, {ColumnLayout.ShortSize(progress.DoneBytes)}") : "");
        if (window is { WhenDone: not OnceDone.Idle }) await FinishAsync(window.WhenDone);
    }

    /// <summary>A notification, only while the user looks at another program.</summary>
    public void Notify(string title, string text)
    {
        if (!Settings.Notifications || Native.GetForegroundWindow() == Handle) return;
        try { App.Notify(title, text); }
        catch (System.Runtime.InteropServices.COMException) { } // notifications are switched off by policy
    }

    /// <summary>The chosen preset, a preset whose rule matches the session, or the defaults.</summary>
    public CopyOptions CurrentOptions()
    {
        if (Settings.Presets.Find(p => p.Name == Settings.SelectedPreset) is { } chosen) return chosen.Options with { };
        if (Current?.Session is { } s)
        {
            bool Fits(string mask, string value, bool directory) => mask.Length == 0 || (FileMask.TryParse(mask, out var m, out _) && m.Matches(value, directory));
            var auto = Settings.Presets.Find(p => p.HasRule && Fits(p.AutoHostMask, s.Data.HostName, false) && Fits(p.AutoUserMask, s.Data.UserName, false) && Fits(p.AutoRemoteDirectoryMask, Right.Path, false) && Fits(p.AutoLocalDirectoryMask, Left.Path, false));
            if (auto != null) return auto.Options with { };
        }
        return Settings.DefaultCopyOptions with { };
    }

    private UiInteraction Interaction(Window? owner = null) => new(owner ?? this);

    public TransferEngine CreateEngine(Session? session, IFileSystem from, IFileSystem to, string root, CopyOptions options, ITransferInteraction interaction, bool move = false, bool confirm = true) => new(from, to, root, options, interaction, confirm)
    {
        Move = move, OverwriteRecycleBin = to.IsLocal ? null : session?.OverwriteRecycleBin, RemoteCrLf = session?.Data.EOLType == 1, FollowDirectoryLinks = session?.Data.FollowDirectorySymlinks == true,
        AutoReconnect = Settings.AutoReconnect, ReconnectDelay = TimeSpan.FromSeconds(Settings.ReconnectDelaySeconds), ReconnectFor = TimeSpan.FromSeconds(Settings.ReconnectForSeconds),
    };

    public async Task TransferAsync(Session? session, IFileSystem from, IFileSystem to, IReadOnlyList<FileItem> items, string root, string target, CopyOptions options, bool move = false, bool confirm = true, Window? owner = null, bool canQueue = false)
    {
        var engine = CreateEngine(session, from, to, root, options, Interaction(owner), move, confirm);
        void ToQueue()
        {
            var checkpoint = engine.Checkpoint();
            Queue.Add(new QueueItem
            {
                Session = session!, Upload = from.IsLocal, Move = move, Items = items, SourceDirectory = root, TargetDirectory = target, Options = options with { SpeedLimit = (int)(engine.Control.SpeedLimit / 1024) },
                Continue = checkpoint with { Confirm = checkpoint.Confirm && !Settings.BackgroundWithoutConfirmation },
            });
            _queueView.ApplyVisibility();
        }
        try { await OperateAsync(engine.Progress, engine.Control, ct => engine.RunAsync(items, target, ct), owner, canQueue && session != null && from.IsLocal != to.IsLocal ? ToQueue : null); }
        finally
        {
            if (!to.IsLocal) session?.Invalidate(target);
            if (move && !from.IsLocal) session?.Invalidate(root);
        }
    }

    public async Task RefreshPanelsAsync()
    {
        if (!Settings.AutoRefreshAfterOperation) return;
        await Left.RefreshAsync(quiet: true);
        if (Right.IsLocal || Current?.Session?.IsConnected == true) await Right.RefreshAsync(quiet: true);
    }

    /// <summary>Runs a change on a panel's file system and refreshes it.</summary>
    private async Task ChangeAsync(FilePanel panel, Func<Task> change, string? focus = null)
    {
        try { await Task.Run(change); }
        finally { panel.State?.Session?.Invalidate(panel.Path); }
        await panel.RefreshAsync(quiet: true, focus);
    }

    // ---- Going places ----

    private MenuFlyout PathMenu(FilePanel panel)
    {
        var menu = new MenuFlyout();
        void Item(string text, string path, string glyph)
        {
            var item = new MenuFlyoutItem { Text = L.T(text) };
            var icon = panel.IsLocal ? ShellIcons.GetPath(path) : null;
            item.Icon = icon != null ? new ImageIcon { Source = icon } : CommandTools.Icon(glyph);
            item.Click += async (_, _) => await panel.NavigateAsync(path);
            menu.Items.Add(item);
        }
        if (panel.IsLocal)
        {
            foreach (var folder in new[] { Environment.SpecialFolder.DesktopDirectory, Environment.SpecialFolder.MyDocuments, Environment.SpecialFolder.UserProfile })
                if (Environment.GetFolderPath(folder) is { Length: > 0 } path) Item(folder switch { Environment.SpecialFolder.DesktopDirectory => "Desktop", Environment.SpecialFolder.MyDocuments => "Documents", _ => "Home" }, path, "\uE8B7");
            if (Environment.GetEnvironmentVariable("OneDrive") is { Length: > 0 } cloud && Directory.Exists(cloud)) Item("OneDrive", cloud, "\uE753");
            menu.Items.Add(new MenuFlyoutSeparator());
            foreach (var d in DriveInfo.GetDrives())
            {
                var label = "";
                try { if (d.DriveType != DriveType.Network && d.IsReady) label = d.VolumeLabel; } catch (IOException) { } catch (UnauthorizedAccessException) { }
                Item($"{d.Name.TrimEnd('\\')} {label}".Trim(), d.Name, "\uEDA2");
            }
        }
        else
        {
            for (var p = panel.Path; p != null; p = panel.Fs.GetParent(p)) Item(p, p, "\uE8B7");
            var home = Current!.Session!.HomeDirectory;
            menu.Items.Add(new MenuFlyoutSeparator());
            Item(L.F($"Home ({home})"), home, "\uE80F");
        }
        var bookmarks = Settings.Bookmarks.Where(b => b.Local == panel.IsLocal && (b.Site.Length == 0 || b.Site == Current?.Session?.Data.Name)).ToList();
        if (bookmarks.Count > 0) menu.Items.Add(new MenuFlyoutSeparator());
        foreach (var b in bookmarks) Item(b.Name.Length > 0 ? b.Name : b.Path, b.Path, "\uE8A4");
        menu.Items.Add(new MenuFlyoutSeparator());
        menu.Items.Add(Tools.Item("OpenDirectory", panel));
        return menu;
    }

    private async Task OpenDirectoryAsync(FilePanel panel)
    {
        var dialog = new OpenDirectoryDialog(this, panel);
        var ok = await dialog.ShowAsync();
        App.Config.SaveSettings();
        if (!ok) return;
        if (dialog.Profile is { } profile)
        {
            await Left.NavigateTextAsync(profile.Local);
            await Right.NavigateTextAsync(profile.Remote);
        }
        else await panel.NavigateTextAsync(dialog.ChosenPath);
    }

    private void AddBookmark(FilePanel panel)
    {
        var site = panel.IsLocal ? "" : Current?.Session?.Data.Name ?? "";
        if (Settings.Bookmarks.Exists(b => b.Path == panel.Path && b.Local == panel.IsLocal && b.Site == site)) { SetStatus("The path is already bookmarked."); return; }
        Settings.Bookmarks.Add(new() { Path = panel.Path, Local = panel.IsLocal, Site = site });
        App.Config.SaveSettings();
        SetStatus(L.F($"Bookmarked {panel.Path}"));
    }

    private static void ClipText(string text) { var p = new DataPackage(); p.SetText(text); Clipboard.SetContent(p); }

    private async Task FilterAsync(FilePanel panel)
    {
        if (await MaskDialog.ShowAsync(this, "Filter", "Show only files that match:", panel.State!.Filter, allowEmpty: true) is not { } mask) return;
        panel.State.Filter = mask.Mask;
        await panel.RefreshAsync(quiet: true);
    }

    private string _lastMask = "*.*";
    private async Task SelectMaskAsync(FilePanel panel, bool select)
    {
        if (await MaskDialog.ShowAsync(this, select ? "Select" : "Unselect", "File mask:", _lastMask, directories: true) is not { } choice) return;
        _lastMask = choice.Mask;
        panel.SelectMask(new FileMask(choice.Mask), select, choice.Directories);
        panel.FocusList();
    }

    private static void SelectExtension(FilePanel panel, bool select)
    {
        if (panel.Focused is not { Item.IsDirectory: false } e) return;
        panel.SelectMask(new FileMask(e.Item.Extension.Length > 0 ? "*." + FileMask.Escape(e.Item.Extension) : "*."), select, false);
    }

    // ---- Creating, renaming, deleting ----

    private async Task NewDirectoryAsync(FilePanel panel)
    {
        var dialog = new NewDirectoryDialog(this, panel);
        if (!await dialog.ShowAsync()) return;
        var path = panel.Fs.Combine(panel.Path, dialog.DirectoryName);
        await ChangeAsync(panel, async () =>
        {
            await panel.Fs.CreateDirectoryAsync(path);
            if (dialog.Permissions is { } p) await panel.Fs.SetAttributesAsync(path, new() { Permissions = p });
        }, dialog.DirectoryName.Split('/', '\\')[0]);
    }

    private async Task NewFileAsync(FilePanel panel)
    {
        if (await Messages.InputAsync(this, "Edit file", "Enter file name:", "New file.txt") is not { } name) return;
        var path = panel.Fs.Combine(panel.Path, name.Trim());
        var item = await panel.Fs.StatAsync(path);
        if (item == null)
        {
            await ChangeAsync(panel, async () => { using var empty = new MemoryStream(); await panel.Fs.UploadAsync(empty, path, 0, 0); }, name.Trim());
            item = await panel.Fs.StatAsync(path) ?? throw new RemoteFileNotFoundException(path);
        }
        await EditAsync(panel, [item]);
    }

    private async Task NewLinkAsync(FilePanel panel, FileItem? existing)
    {
        var dialog = new LinkDialog(this, panel, existing);
        if (!await dialog.ShowAsync()) return;
        var path = panel.Fs.Combine(panel.Path, dialog.LinkName);
        await ChangeAsync(panel, async () =>
        {
            if (existing != null) await panel.Fs.DeleteAsync(existing);
            await panel.Fs.CreateLinkAsync(path, dialog.Target, dialog.Symbolic);
        }, dialog.LinkName);
    }

    public Task RenameAsync(FilePanel panel, FileItem item, string name) => GuardAsync(async () =>
    {
        var target = panel.Fs.Combine(panel.Path, name);
        var sameButCase = panel.IsLocal && string.Equals(item.FullPath, target, StringComparison.OrdinalIgnoreCase);
        if (!sameButCase && await panel.Fs.StatAsync(target) != null && !await Messages.ConfirmAsync(this, L.F($"'{name}' already exists. Overwrite it?"))) return;
        try { await ChangeAsync(panel, () => panel.Fs.RenameAsync(item.FullPath, target), name); }
        catch { await panel.RefreshAsync(quiet: true); throw; }
        panel.FocusList();
    });

    private async Task DeleteAsync(FilePanel panel, bool alternative)
    {
        var items = panel.Selection;
        var session = panel.State!.Session;
        var bin = session?.RecycleBinPath;
        var recycle = panel.IsLocal ? Settings.LocalDeleteToRecycleBin != alternative : bin != null && (session!.DeleteRecycleBin != null) != alternative;
        var inBin = bin != null && RemotePath.IsSameOrUnder(panel.Path, bin);
        if (inBin) recycle = false;
        if (recycle ? Settings.ConfirmRecycling : Settings.ConfirmDeleting)
        {
            var what = items.Count == 1 ? $"'{items[0].Name}'" : L.F($"{items.Count} selected files and directories");
            var text = recycle ? L.F($"Move {what} to the recycle bin?") : L.F($"Permanently delete {what}?");
            var (button, never) = await Messages.AskAsync(this, "Confirm", text, ["Yes", "No"], checkbox: "Never ask again");
            if (button != 0) return;
            if (never) { if (recycle) Settings.ConfirmRecycling = false; else Settings.ConfirmDeleting = false; App.Config.SaveSettings(); }
        }
        // The cursor should land next to what disappears.
        var last = panel.Entries.ToList().FindLastIndex(e => items.Contains(e.Item));
        var focus = panel.Entries.Skip(last + 1).FirstOrDefault()?.Name ?? panel.Entries.LastOrDefault(e => !items.Contains(e.Item))?.Name;
        var progress = new TransferProgress();
        try { await OperateAsync(progress, null, ct => FileOperations.DeleteAsync(panel.Fs, items, recycle && !panel.IsLocal ? bin : null, recycle && panel.IsLocal, Interaction(), progress, ct)); }
        finally { session?.Invalidate(panel.Path); if (bin != null) session!.Invalidate(bin); await panel.RefreshAsync(quiet: true, focus); }
        panel.FocusList();
    }

    // ---- Copying ----

    private Task CopyAsync(FilePanel source, bool move, bool queue) => CopyAsync(source, source.Selection, source.Other, source.Other.Path, move, queue, ask: true);

    /// <summary>For the interface with one panel, where nothing local is on screen to copy from.</summary>
    private async Task UploadAsync(bool folder)
    {
        IReadOnlyList<string> paths = folder ? await Pick.FolderAsync(this) is { } f ? [f] : [] : await Pick.FilesAsync(this);
        await PathsInAsync(paths, Right, Right.Path, false);
    }

    private async Task CopyAsync(FilePanel source, IReadOnlyList<FileItem> items, FilePanel target, string directory, bool move, bool queue, bool ask)
    {
        if (items.Count == 0) return;
        var options = CurrentOptions();
        var session = Current?.Session;
        var canQueue = source.IsLocal != target.IsLocal;
        queue = canQueue && (queue || Settings.TransferInBackground);
        if (ask && (Settings.ConfirmTransferring || (OnePanel && target == Left)))
        {
            var dialog = new CopyDialog(this, source, items, target.IsLocal, directory, options, move, canQueue, queue, canSkip: !(OnePanel && target == Left));
            if (!await dialog.ShowAsync()) return;
            (directory, options, queue) = (dialog.Directory, dialog.Options, dialog.Background);
        }
        directory = target.IsLocal ? Path.GetFullPath(directory, target.Path) : session!.ResolvePath(directory, target.Path);
        if (source.IsLocal == target.IsLocal && !move && string.Equals(directory, source.Path, StringComparison.Ordinal) && !NameMask.IsEffective(options.NameMask)) throw new FileSystemException("The files cannot be copied onto themselves.");
        // The next download is offered the same folder.
        if (OnePanel && target == Left && Directory.Exists(directory) && !string.Equals(directory.TrimEnd('\\'), Left.Path.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)) await Left.NavigateAsync(directory, follow: false);
        if (queue)
        {
            Queue.Add(new QueueItem { Session = session!, Upload = source.IsLocal, Move = move, Items = items, SourceDirectory = source.Path, TargetDirectory = directory, Options = options, ConfirmOverwrite = !Settings.BackgroundWithoutConfirmation && Settings.ConfirmOverwriting });
            _queueView.ApplyVisibility();
            return;
        }
        source.SaveSelection();
        try
        {
            await TransferAsync(session, source.Fs, target.Fs, items, source.Path, directory, options, move, Settings.ConfirmOverwriting, canQueue: true);
            source.SelectNames([]);
        }
        finally { await RefreshPanelsAsync(); }
    }

    private async Task DuplicateAsync(FilePanel panel, bool move)
    {
        var items = panel.Selection;
        var text = panel.Fs.Combine(panel.Path, items.Count == 1 ? items[0].Name : "").TrimEnd('/', '\\') + (items.Count == 1 ? "" : panel.IsLocal ? "\\*.*" : "/*.*");
        var what = items.Count == 1 ? $"'{items[0].Name}'" : L.F($"{items.Count} files");
        if (await Messages.InputAsync(this, move ? "Move" : "Duplicate", move ? L.F($"Move {what} to:") : L.F($"Duplicate {what} to:"), text) is not { } target) return;
        var session = panel.State!.Session;
        var cut = panel.IsLocal ? target.LastIndexOfAny(['\\', '/']) : target.LastIndexOf('/');
        var (directory, mask) = (cut < 0 ? panel.Path : target[..(cut + 1)], target[(cut + 1)..]);
        directory = panel.IsLocal ? Path.GetFullPath(directory, panel.Path) : session!.ResolvePath(directory, panel.Path);
        var options = CurrentOptions() with { NameMask = mask.Length == 0 ? "*.*" : mask, Mode = TransferMode.Binary };
        try
        {
            if (panel.IsLocal) await TransferAsync(null, panel.Fs, panel.Fs, items, panel.Path, directory, options, move);
            else
            {
                var progress = new TransferProgress { Operation = move ? "Moving" : "Copying", FilesTotal = items.Count, Target = directory };
                await OperateAsync(progress, null, async ct =>
                {
                    foreach (var item in items)
                    {
                        ct.ThrowIfCancellationRequested();
                        progress.CurrentFile = item.Name;
                        var to = RemotePath.Combine(directory, NameMask.Apply(item.Name, options.NameMask));
                        if (to == item.FullPath) throw new FileSystemException(L.F($"'{item.Name}' cannot be copied or moved onto itself."));
                        if (move) await panel.Fs.RenameAsync(item.FullPath, to, ct).ConfigureAwait(false);
                        else if (panel.Fs.Capabilities.HasFlag(Capability.ServerCopy)) await panel.Fs.CopyAsync(item, to, ct).ConfigureAwait(false);
                        else await CopyThroughTempAsync(session!, item, to, options, ct).ConfigureAwait(false);
                        progress.FilesDone++;
                    }
                });
                session!.Invalidate(directory);
                session.Invalidate(panel.Path);
            }
        }
        finally { await RefreshPanelsAsync(); }
    }

    /// <summary>For servers that cannot copy: downloads and uploads again.</summary>
    private async Task CopyThroughTempAsync(Session session, FileItem item, string to, CopyOptions options, CancellationToken ct)
    {
        var temp = Directory.CreateTempSubdirectory("ssftp").FullName;
        try
        {
            var plain = options with { NameMask = "*.*", FileMask = "", ReplaceInvalidCharacters = true };
            var answers = new AutomaticAnswers(OverwriteAnswer.Yes, ErrorAnswer.Abort);
            await CreateEngine(session, session.FileSystem, LocalFileSystem.Instance, RemotePath.GetDirectory(item.FullPath), plain, answers).RunAsync([item], temp, ct).ConfigureAwait(false);
            var local = (await LocalFileSystem.Instance.ListAsync(temp, ct).ConfigureAwait(false)).First(i => !i.IsParent);
            await CreateEngine(session, LocalFileSystem.Instance, session.FileSystem, temp, plain with { NameMask = NameMask.Literal(RemotePath.GetFileName(to)) }, answers).RunAsync([local], RemotePath.GetDirectory(to), ct).ConfigureAwait(false);
        }
        finally { Directory.Delete(temp, true); }
    }

    // ---- Clipboard and drag & drop ----

    private (Func<Task<bool>> IsCurrent, PanelState State, string Path, List<FileItem> Items)? _clip;

    /// <summary>What other programs get when they take the files: remote ones are downloaded first. Called on another thread.</summary>
    public Func<Task<IReadOnlyList<string>>> Fetch(FilePanel panel, List<FileItem> items)
    {
        var (session, root) = (panel.State!.Session, panel.Path);
        IReadOnlyList<string> local = [.. items.Select(i => i.FullPath)];
        if (session == null) return () => Task.FromResult(local);
        return async () =>
        {
            var temp = Editors.NewTempFolder();
            try { await RunOnUiAsync(() => TransferAsync(session, session.FileSystem, LocalFileSystem.Instance, items, root, temp, CurrentOptions() with { NameMask = "*.*" }, confirm: false)); }
            catch (Exception e) when (e is IOException or OperationCanceledException or UnauthorizedAccessException) { DispatcherQueue.TryEnqueue(() => SetStatus(e.Message)); throw; }
            return [.. Directory.EnumerateFileSystemEntries(temp)];
        };
    }

    public Task RunOnUiAsync(Func<Task> action)
    {
        if (DispatcherQueue.HasThreadAccess) return action();
        var done = new TaskCompletionSource();
        if (!DispatcherQueue.TryEnqueue(async () => { try { await action(); done.SetResult(); } catch (Exception e) { done.SetException(e); } })) done.SetCanceled();
        return done.Task;
    }

    private async Task CopyToClipboardAsync(FilePanel panel)
    {
        var items = panel.Selection;
        _clip = (await FileOffer.ToClipboardAsync(Fetch(panel, items)), panel.State!, panel.Path, items);
        SetStatus(L.F($"{items.Count} file(s) copied to the clipboard."));
    }

    private async Task PasteAsync(FilePanel panel)
    {
        var view = Clipboard.GetContent();
        if (_clip is { } clip && await clip.IsCurrent() && (clip.State.Session == null || clip.State.Session.IsConnected))
        {
            var to = panel.Fs;
            if (clip.State.Session != null && to == clip.State.Fs) throw new FileSystemException("To copy files within the server, use Duplicate.");
            if (clip.State.IsLocal && panel.IsLocal && clip.Path == panel.Path) throw new FileSystemException("The files cannot be copied onto themselves.");
            try { await TransferAsync(panel.State!.Session ?? clip.State.Session, clip.State.Fs, to, clip.Items, clip.Path, panel.Path, CurrentOptions(), confirm: Settings.ConfirmOverwriting, canQueue: true); }
            finally { await RefreshPanelsAsync(); }
        }
        else if (view.Contains(StandardDataFormats.StorageItems)) await PathsInAsync([.. (await view.GetStorageItemsAsync()).Select(i => i.Path).Where(p => p.Length > 0)], panel, panel.Path, view.RequestedOperation.HasFlag(DataPackageOperation.Move));
        else if (view.Contains(StandardDataFormats.Text))
        {
            // Pasting text into a panel opens it as a path or a session URL.
            var text = (await view.GetTextAsync()).Trim();
            if (text.Contains("://")) await OpenSessionAsync(SessionUrl.Parse(text, App.Config.Sites).Session);
            else if (!text.Contains('\n') && text.Length < 1000) await panel.NavigateTextAsync(text);
        }
    }

    private async Task PathsInAsync(IReadOnlyList<string> paths, FilePanel panel, string target, bool move)
    {
        var items = new List<FileItem>();
        foreach (var p in paths) if (await LocalFileSystem.Instance.StatAsync(p) is { } item) items.Add(item);
        if (items.Count == 0) return;
        try { await TransferAsync(panel.State!.Session, LocalFileSystem.Instance, panel.Fs, items, Path.GetDirectoryName(paths[0]) ?? paths[0], target, CurrentOptions(), move, Settings.ConfirmOverwriting, canQueue: true); }
        finally { await RefreshPanelsAsync(); }
    }

    public Task DropPathsAsync(IReadOnlyList<string> paths, FilePanel panel, string target, bool move) => GuardAsync(() => PathsInAsync(paths, panel, target, move));

    public Task DropAsync(FilePanel source, IReadOnlyList<FileItem> items, FilePanel panel, string target, bool move) => GuardAsync(async () =>
    {
        if (items.Any(i => i.FullPath == target)) return;
        if (source.IsLocal || panel.IsLocal) { await CopyAsync(source, items, panel, target, move, false, ask: source != panel); return; }
        // Within the server: rename, or copy there.
        try
        {
            foreach (var i in items)
            {
                var to = RemotePath.Combine(target, i.Name);
                if (move) await panel.Fs.RenameAsync(i.FullPath, to); else await panel.Fs.CopyAsync(i, to);
            }
        }
        finally { Current!.Session!.Invalidate(target); Current.Session.Invalidate(source.Path); await RefreshPanelsAsync(); }
    });

    // ---- Opening and editing ----

    public Task OpenEntryAsync(FilePanel panel, FileEntry entry) => GuardAsync(async () =>
    {
        var item = entry.Item;
        if (item.IsDirectory) { await panel.NavigateAsync(item.FullPath); return; }
        if (item.IsLink && panel.IsLocal == false && item.LinkTarget is { } link && await panel.Fs.StatAsync(RemotePath.Combine(panel.Path, link)) is { IsDirectory: true } folder) { await panel.NavigateAsync(folder.FullPath); return; }
        // Local files behave as in Explorer; the setting is about remote ones.
        if (panel.IsLocal && Settings.DoubleClick != DoubleClickAction.Copy) { Launch.Open(item.FullPath); return; }
        switch (Settings.DoubleClick)
        {
            case DoubleClickAction.Copy: panel.SelectNames([item.Name]); await CopyAsync(panel, [item], panel.Other, panel.Other.Path, false, false, Settings.ConfirmDoubleClickCopy); break;
            case DoubleClickAction.Open: await OpenFileAsync(panel, item); break;
            default: await EditAsync(panel, [item]); break;
        }
    });

    private async Task OpenFileAsync(FilePanel panel, FileItem item)
    {
        if (item.IsDirectory) await panel.NavigateAsync(item.FullPath);
        else if (panel.IsLocal) Launch.Open(item.FullPath);
        else await Editors.OpenAsync(panel, item, new EditorPreference { SystemDefault = true });
    }

    private async Task EditAsync(FilePanel panel, IReadOnlyList<FileItem> items, EditorPreference? with = null)
    {
        foreach (var item in items) await Editors.OpenAsync(panel, item, with ?? Settings.Editors.Find(e => FileMask.TryParse(e.Mask, out var m, out _) && m.Matches(item)) ?? new());
    }

    private async Task EditWithAsync(FilePanel panel)
    {
        var program = await Pick.FileAsync(this, ".exe", ".cmd", ".bat");
        if (program != null) await EditAsync(panel, [.. panel.Selection.Where(i => !i.IsDirectory)], new EditorPreference { ExternalCommand = $"\"{program}\" !.!" });
    }

    // ---- Attributes and sizes ----

    private async Task PropertiesAsync(FilePanel panel)
    {
        var items = panel.Selection;
        var dialog = new PropertiesDialog(this, panel, items);
        if (!await dialog.ShowAsync()) return;
        if (panel.IsLocal) { await panel.RefreshAsync(quiet: true); return; }
        if (dialog.Change == null) return;
        var progress = new TransferProgress { Operation = "Setting properties" };
        try { await OperateAsync(progress, null, ct => FileOperations.SetAttributesAsync(panel.Fs, items, dialog.Change, dialog.Recursive, progress, ct)); }
        finally { panel.State!.Session?.Invalidate(panel.Path); await panel.RefreshAsync(quiet: true); }
    }

    public Task CalculateSizesAsync(FilePanel panel, IReadOnlyList<FileItem> folders) => GuardAsync(async () =>
    {
        var progress = new TransferProgress { Operation = "Calculating directory sizes", FilesTotal = folders.Count };
        await OperateAsync(progress, null, async ct =>
        {
            foreach (var folder in folders)
            {
                progress.CurrentFile = folder.Name;
                var size = await FileOperations.CalculateSizeAsync(panel.Fs, [folder], ct).ConfigureAwait(false);
                progress.FilesDone++;
                DispatcherQueue.TryEnqueue(() => panel.SetDirectorySize(folder, size.Bytes));
            }
        });
    });

    private async Task LockAsync(FilePanel panel, bool locked)
    {
        foreach (var item in panel.Selection) await panel.Fs.LockAsync(item.FullPath, locked);
        await panel.RefreshAsync(quiet: true);
        SetStatus(locked ? "Locked." : "Unlocked.");
    }

    // ---- Comparing and synchronizing ----

    private void CompareDirectories()
    {
        var (left, right) = DirectoryComparer.Compare(Left.Entries.Select(e => e.Item), Right.Entries.Select(e => e.Item), Settings.CompareByTime, Settings.CompareBySize);
        Left.SelectNames(left);
        Right.SelectNames(right);
        if (left.Count + right.Count == 0) _ = Messages.InfoAsync(this, "No differences found.");
    }

    private async Task SynchronizeAsync()
    {
        var dialog = new SynchronizeDialog(this, Left.Path, Right.Path, Right.IsLocal, CurrentOptions());
        if (!await dialog.ShowAsync()) return;
        App.Config.SaveSettings();
        await SynchronizeAsync(dialog.LocalDirectory, dialog.RemoteDirectory, dialog.Options with { OnlyNames = dialog.SelectedOnly ? Left.Selection.Concat(Right.Selection).Select(i => i.Name).ToHashSet(StringComparer.OrdinalIgnoreCase) : null }, dialog.Copy, dialog.Preview);
    }

    public async Task SynchronizeAsync(string left, string right, SyncOptions options, CopyOptions copy, bool preview)
    {
        var session = Current?.Session;
        var sync = new Synchronizer(LocalFileSystem.Instance, Right.Fs, options, copy);
        while (true)
        {
            var progress = new TransferProgress { Operation = "Comparing" };
            sync.Comparing += name => progress.CurrentFile = name;
            List<SyncItem> items = [];
            session?.ClearCache();
            await OperateAsync(progress, null, async ct => items = await sync.CompareAsync(left, right, ct));
            if (items.Count == 0) { await Messages.InfoAsync(this, "The directories are already synchronized."); return; }
            if (preview)
            {
                var list = new ChecklistWindow(this, items, session == null);
                var go = await list.ShowAsync();
                if (list.CompareAgain) continue;
                if (!go) return;
            }
            var total = new TransferProgress { Operation = "Synchronizing" };
            var failures = 0;
            var interaction = Interaction();
            try
            {
                var control = new TransferControl();
                await OperateAsync(total, control, ct => sync.ApplyAsync(items, interaction, (from, to, root, o) =>
                {
                    var engine = CreateEngine(session, from, to, root, o, interaction, confirm: false);
                    engine.FileTransferred += f => { if (f.Error != null) Interlocked.Increment(ref failures); };
                    return engine;
                }, session?.DeleteRecycleBin, Settings.LocalDeleteToRecycleBin, total, ct));
            }
            finally { session?.ClearCache(); await RefreshPanelsAsync(); }
            if (Settings.ConfirmSynchronizeSummary) await Messages.InfoAsync(this, L.F($"Synchronization finished. {total.FilesDone} item(s) done{(total.FilesSkipped + failures > 0 ? L.F($", {total.FilesSkipped + failures} skipped or failed") : "")}, {ColumnLayout.ShortSize(total.DoneBytes)} transferred."));
            return;
        }
    }

    public async Task KeepUpToDateAsync(string? local = null, string? remote = null, bool start = false)
    {
        var window = new KeepUpToDateWindow(this, Current!.Session!, local ?? Left.Path, remote ?? Right.Path, CurrentOptions());
        window.Open();
        if (start) await window.StartAsync();
    }

    // ---- Commands ----

    private void InsertNames(FilePanel panel)
    {
        if (!Settings.ShowCommandLine) { Settings.ShowCommandLine = true; ApplySettings(); }
        _commandBox.Text = (_commandBox.Text.TrimEnd() + " " + string.Join(' ', panel.Selection.Select(i => i.Name.Any(c => !char.IsLetterOrDigit(c) && c is not ('.' or '_' or '-')) ? panel.IsLocal ? $"\"{i.Name}\"" : RemotePath.ShellQuote(i.Name) : i.Name))).TrimStart() + " ";
        _commandBox.Focus(FocusState.Programmatic);
    }

    private Task RunCommandLineAsync() => GuardAsync(async () =>
    {
        var text = _commandBox.Text.Trim();
        if (text.Length == 0) return;
        Settings.CommandHistory.Remove(text);
        Settings.CommandHistory.Insert(0, text);
        if (Settings.CommandHistory.Count > 50) Settings.CommandHistory.RemoveAt(50);
        _commandBox.Text = "";
        var panel = ActivePanel;
        if (text.StartsWith("cd ", StringComparison.OrdinalIgnoreCase)) { await panel.NavigateTextAsync(text[3..]); return; }
        if (panel.IsLocal) { Launch.CommandPrompt(text, panel.Path); return; }
        new ConsoleWindow(this, Current!.Session!, panel.Path, text).Open();
    });

    private async Task AdHocCommandAsync(FilePanel panel)
    {
        var dialog = new CustomCommandDialog(this, new CustomCommand { Name = "Ad hoc", Command = Settings.CommandHistory.FirstOrDefault() ?? "", ShowResults = true, Local = panel.IsLocal }, adHoc: true);
        if (await dialog.ShowAsync()) await RunCustomCommandAsync(dialog.Command, panel);
    }

    public async Task RunCustomCommandAsync(CustomCommand command, FilePanel panel)
    {
        var template = new CustomCommandTemplate(command.Command, command.Local);
        var session = Current?.Session;
        if (!command.Local && session is not { IsConnected: true }) throw new FileSystemException("This command runs on a server, and no session is connected.");
        // Remote commands work on the server's files; local ones on whichever panel is active.
        var source = command.Local ? panel : Right;
        var items = template.UsesFiles ? source.Selection.Where(i => command.ApplyToDirectories || !i.IsDirectory).ToList() : [];
        if (template.UsesFiles && items.Count == 0) throw new FileSystemException("Select the files that the command is to work on.");
        if (template.UsesLocalFile && Left.Selection.Count == 0) throw new FileSystemException("Select a file in the left panel for this command.");
        string[] answers = [];
        if (template.Prompts.Count > 0)
        {
            var given = await Messages.PromptAsync(this, command.Name.TrimEnd('.'), "", [.. template.Prompts.Select(p => new Prompt(p.Label, true, p.Default))]);
            if (given == null) return;
            answers = given;
        }

        string? temp = null;
        if (command.Local && !source.IsLocal && items.Count > 0)
        {
            // A local program needs local copies.
            temp = Editors.NewTempFolder();
            await TransferAsync(session, session!.FileSystem, LocalFileSystem.Instance, items, source.Path, temp, new CopyOptions { FileMask = "" }, confirm: false);
        }
        var results = new System.Text.StringBuilder();
        var progress = new TransferProgress { Operation = command.Name, FilesTotal = Math.Max(1, items.Count) };
        var context = new CommandContext
        {
            Session = session?.Data, RemoteDirectory = session == null ? "" : Right.Path, LocalDirectory = Left.Path, LocalFile = Left.Selection.FirstOrDefault()?.FullPath ?? "",
        };
        var fs = command.Local ? LocalFileSystem.Instance : session!.FileSystem;
        var directory = command.Local ? Left.Path : Right.Path;
        var localRoot = temp ?? source.Path;
        string NameOf(FileItem i) => command.Local ? Path.Combine(localRoot, LocalFileSystem.ToValidName(i.Name)) : i.Name;
        try
        {
            await OperateAsync(progress, null, async ct =>
            {
                async Task Run(CommandContext c)
                {
                    var line = await template.ExpandAsync(c, answers, async inner => (await LocalFileSystem.Instance.ExecuteAsync(inner, Left.Path, ct).ConfigureAwait(false)).Output).ConfigureAwait(false);
                    progress.CurrentFile = c.File.Length > 0 ? c.File : line;
                    var r = await fs.ExecuteAsync(line, directory, ct).ConfigureAwait(false);
                    results.Append(r.Output).Append(r.Error);
                    if (r.ExitCode != 0 && !command.ShowResults) throw new FileSystemException(L.F($"Command '{command.Name}' failed with return code {r.ExitCode}.\n{r.Error}{r.Output}").Trim());
                    progress.FilesDone++;
                }
                if (!template.UsesFiles) await Run(context).ConfigureAwait(false);
                else if (template.UsesFileList) await Run(context with { Files = [.. items.Select(NameOf)] }).ConfigureAwait(false);
                else
                    foreach (var item in items)
                    {
                        if (command.Recursive && item.IsDirectory && !command.Local)
                            await FileOperations.FindAsync(fs, item.FullPath, FileMask.Any, false, f => { lock (results) _found.Add(f); }, null, ct).ConfigureAwait(false);
                        await Run(context with { File = NameOf(item) }).ConfigureAwait(false);
                        foreach (var f in _found.Where(f => !f.IsParent)) await Run(context with { File = f.FullPath }).ConfigureAwait(false);
                        _found.Clear();
                    }
            });
        }
        finally { _found.Clear(); session?.Invalidate(Right.Path); }
        if (command.CopyResults) ClipText(results.ToString());
        if (command.ShowResults) await new TextWindow(this, command.Name, results.Length > 0 ? results.ToString() : "The command printed nothing.").ShowAsync();
        await RefreshPanelsAsync();
    }
    private readonly List<FileItem> _found = [];
}
