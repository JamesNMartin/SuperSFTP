using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SuperSFTP.Core.Config;
using SuperSFTP.Core.Files;
using SuperSFTP.Core.FileSystems;
using SuperSFTP.Core.Transfer;
using SuperSFTP.Dialogs;
using SuperSFTP.Panels;
using SuperSFTP.Ui;

namespace SuperSFTP.Main;

public sealed partial class MainWindow
{
    private const int Yellow = 0xF2B632, Green = 0x5DBB46, Blue = 0x3FA9F5, Cyan = 0x2BB7DA, Red = 0xE5534B, Orange = 0xF0913A, Violet = 0xA77BDB;

    private void RegisterCommands()
    {
        void Add(string id, string text, string glyph, string shortcut, Func<FilePanel, Task> run, Func<FilePanel, bool>? enabled = null, Func<FilePanel, bool>? check = null, string hint = "") =>
            Tools.Add(new(id, text, glyph, shortcut, run, enabled, check) { Hint = hint });
        static Task Do(Action action) { action(); return Task.CompletedTask; }
        void Option(string id, string text, Func<bool> get, Action<bool> set, string shortcut = "") => Add(id, text, "\uE73E", shortcut, async _ => { set(!get()); App.Config.SaveSettings(); ApplySettings(); await Task.CompletedTask; }, null, _ => get());
        void Bar(string id, string text, Func<List<string>> hidden, string key) => Option(id, text, () => !hidden().Contains(key), on => { if (on) hidden().Remove(key); else hidden().Add(key); });

        bool Remote(FilePanel _) => Current?.Session is { IsConnected: true };
        bool Can(Capability c) => Current?.Session is { IsConnected: true } s && s.FileSystem.Capabilities.HasFlag(c);
        bool Any(FilePanel p) => p.Selection.Count > 0 && (p.IsLocal || Remote(p));
        bool One(FilePanel p) => p.Selection.Count == 1 && (p.IsLocal || Remote(p));
        bool Ready(FilePanel p) => p.State != null && (p.IsLocal || Remote(p));

        // Going places
        Add("ChangePath", "Change Directory", "\uE8DA", "", p => Do(() => PathMenu(p).ShowAt(p, new Microsoft.UI.Xaml.Controls.Primitives.FlyoutShowOptions { Position = new(4, 40) })), Ready);
        Add("ChangePathLeft", "Change Left Directory", "\uE8DA", "Alt+F1", _ => RunAsync("ChangePath", Left), _ => !OnePanel);
        Add("ChangePathRight", "Change Right Directory", "\uE8DA", "Alt+F2", _ => RunAsync("ChangePath", Right));
        Add("OpenDirectory", "Open Directory/Bookmark…", "\uE838", "Ctrl+O", OpenDirectoryAsync, Ready);
        Add("Explore", "Explore Directory", "\uEC50", "Ctrl+Alt+E", p => Do(() => Launch.Open(p.Path)), p => p.IsLocal && p.State != null);
        Add("ParentDirectory", "Parent Directory", "\uE74A", "", p => p.NavigateAsync(p.Fs.GetParent(p.Path)!), p => Ready(p) && p.Fs.GetParent(p.Path) != null);
        Add("RootDirectory", "Root Directory", "\uE8B7", "Ctrl+\\", p => p.NavigateAsync(p.IsLocal ? Path.GetPathRoot(p.Path)! : "/"), Ready);
        Add("HomeDirectory", "Home Directory", "\uE80F", "", async p => await p.NavigateAsync(p.IsLocal ? await LocalFileSystem.Instance.GetHomeDirectoryAsync() : Current!.Session!.HomeDirectory), Ready);
        Add("OtherPath", "Path from Other Panel", "\uE8AB", "Ctrl+.", p => p.NavigateAsync(p.Other.Path), p => p.State != null && !OnePanel && p.IsLocal == p.Other.IsLocal);
        Add("Back", "Back", "\uE72B", "Alt+Left", p => p.GoAsync(true), p => p.State?.Back.Count > 0);
        Add("Forward", "Forward", "\uE72A", "Alt+Right", p => p.GoAsync(false), p => p.State?.Forward.Count > 0);
        Add("Refresh", "Refresh", "\uE72C", "Ctrl+R", async p => { if (p.State?.Session is { IsConnected: false } s) await ReconnectAsync(s); await p.RefreshAsync(); }, p => p.State != null);
        Add("AddBookmark", "Add Path to Bookmarks", "\uE8A4", "Ctrl+B", p => Do(() => AddBookmark(p)), Ready);
        Add("PathToClipboard", "Copy Path to Clipboard", "\uE8C8", "", p => Do(() => ClipText(p.Path)), Ready);
        Add("Tree", "Tree", "\uE8A9", "Ctrl+Alt+T", p => p.ToggleTreeAsync(), Ready, p => p.Settings.ShowTree);
        Add("ViewDetails", "Details", "\uE8FD", "", p => Do(() => p.SetThumbnails(false)), null, p => !p.Settings.Thumbnails);
        Add("ViewThumbnails", "Thumbnails", "\uECA5", "", p => Do(() => p.SetThumbnails(true)), null, p => p.Settings.Thumbnails);
        Add("ClearFilter", "Clear Filter", "\uE711", "", async p => { p.State!.Filter = ""; await p.RefreshAsync(quiet: true); }, p => p.State?.Filter.Length > 0);
        Add("Filter", "Filter…", "\uE71C", "Ctrl+Alt+F", FilterAsync, Ready);
        Add("HiddenFiles", "Show Hidden Files", "\uE7B3", "Ctrl+Alt+H", async _ => { Settings.ShowHiddenFiles = !Settings.ShowHiddenFiles; App.Config.SaveSettings(); await Left.RefreshAsync(); await Right.RefreshAsync(); }, null, _ => Settings.ShowHiddenFiles);
        Add("FileColors", "File Colors…", "\uE790", "", _ => ShowPreferencesAsync("File colors"));

        // Sorting and columns
        void Sort(string id, string text, string column, string shortcut, bool remote = false) => Add(id, text, "\uE8CB", shortcut, p => Do(() => p.SortBy(column)), p => !remote || !p.IsLocal, p => p.Settings.SortColumn == column);
        Add("SortAscending", "Ascending", "\uE74A", "", p => Do(() => p.SortBy(p.Settings.SortColumn, !p.Settings.SortDescending)), null, p => !p.Settings.SortDescending);
        Sort("SortName", "By Name", "Name", "Ctrl+F3");
        Sort("SortExt", "By Extension", "Ext", "Ctrl+F4");
        Sort("SortChanged", "By Date Modified", "Changed", "Ctrl+F5");
        Sort("SortSize", "By Size", "Size", "Ctrl+F6");
        Sort("SortType", "By Type", "Type", "");
        Add("SortRights", "By Permissions/Attributes", "\uE8CB", "Ctrl+F7", p => Do(() => p.SortBy(p.IsLocal ? "Attr" : "Rights")), null, p => p.Settings.SortColumn is "Attr" or "Rights");
        Sort("SortOwner", "By Owner", "Owner", "Ctrl+F8", true);
        Sort("SortGroup", "By Group", "Group", "Ctrl+F9", true);
        void ColumnCommand(string id, string text, bool? local) => Add("Column" + id, text, "\uE8CB", "", p => Do(() => p.ToggleColumn(id)), p => id != "Name" && (local == null || local == p.IsLocal), p => p.Layout.Columns.Any(c => c.Definition.Id == id && c.Visible));
        foreach (var (id, text, local) in new (string, string, bool?)[] { ("Name", "Name", null), ("Size", "Size", null), ("Type", "Type", null), ("Changed", "Date Modified", null), ("Attr", "Attributes", true), ("Rights", "Permissions", false), ("Owner", "Owner", false), ("Group", "Group", false), ("Link", "Link Target", false), ("Ext", "Extension", null) }) ColumnCommand(id, text, local);
        Add("ColumnsAuto", "Size Automatically", "\uE9A6", "Ctrl+Num +", p => Do(p.AutoSizeColumns));
        Add("ColumnsReset", "Reset Layout", "\uE777", "", p => Do(p.ResetColumns));

        // Marking
        Add("SelectOne", "Select/Unselect", "\uE762", "Ins", p => Do(p.ToggleFocused), Ready);
        Add("SelectMask", "Select Files…", "\uE710", "Num +", p => SelectMaskAsync(p, true), Ready);
        Add("UnselectMask", "Unselect Files…", "\uE738", "Num -", p => SelectMaskAsync(p, false), Any);
        Add("SelectAll", "Select All", "\uE8B3", "Ctrl+A", p => Do(p.SelectAll), Ready);
        Add("InvertSelection", "Invert Selection", "\uE8AB", "Num *", p => Do(p.InvertSelection), Ready);
        Add("ClearSelection", "Clear Selection", "\uE8E6", "Ctrl+Shift+L", p => Do(() => p.SelectNames([])), Any);
        Add("RestoreSelection", "Restore Selection", "\uE7A7", "Ctrl+Shift+S", p => Do(p.RestoreSelection), p => p.State?.SavedSelection.Count > 0);
        Add("SelectSameExt", "Select Files with Same Extension", "\uE710", "Alt+Num +", p => Do(() => SelectExtension(p, true)), Any);
        Add("UnselectSameExt", "Unselect Files with Same Extension", "\uE738", "Alt+Num -", p => Do(() => SelectExtension(p, false)), Any);

        // Files
        Add("NewFile", "New File…", "\uE7C3", "Shift+F4", NewFileAsync, Ready);
        Add("NewDirectory", "New Directory…", "\uE8F4", "F7", NewDirectoryAsync, Ready);
        Add("NewLink", "New Link…", "\uE71B", "Alt+F6", p => NewLinkAsync(p, null), p => p.IsLocal ? p.State != null : Can(Capability.SymbolicLinks));
        Add("EditLink", "Edit Link…", "\uE71B", "", p => NewLinkAsync(p, p.Selection[0]), p => One(p) && !p.IsLocal && p.Selection[0].IsLink);
        Add("Open", "Open", "\uE8E5", "", p => OpenFileAsync(p, p.Selection[0]), One);
        Add("Edit", "Edit", "\uE70F", "F4", p => EditAsync(p, p.Selection.Where(i => !i.IsDirectory).ToList()), p => Any(p) && p.Selection.Any(i => !i.IsDirectory));
        Add("EditWith", "Edit With…", "\uE7AC", "Ctrl+Alt+F4", EditWithAsync, p => Any(p) && p.Selection.Any(i => !i.IsDirectory));
        Add("Copy", "Copy…", "\uE8C8", "F5", p => CopyAsync(p, false, false), p => Any(p) && Ready(p.Other), hint: "Copy the selected files to the other panel");
        Add("CopyQueue", "Copy in Background…", "\uE896", "", p => CopyAsync(p, false, true), p => Any(p) && p.IsLocal != p.Other.IsLocal && Ready(p.Other));
        Add("Move", "Move…", "\uE8DE", "F6", p => CopyAsync(p, true, false), p => Any(p) && Ready(p.Other));
        Add("Upload", "Upload Files…", "\uE898", "", _ => UploadAsync(false), Remote, hint: "Choose files to put in this directory");
        Add("UploadFolder", "Upload Folder…", "\uE8F4", "", _ => UploadAsync(true), Remote);
        Add("Duplicate", "Duplicate…", "\uF413", "Shift+F5", p => DuplicateAsync(p, false), Any);
        Add("MoveTo", "Move To…", "\uE8DE", "Shift+F6", p => DuplicateAsync(p, true), Any);
        Add("Delete", "Delete", "\uE74D", "F8, Del", p => DeleteAsync(p, false), Any);
        Add("DeleteAlternative", "Delete Permanently", "\uE74D", "Shift+F8, Shift+Del", p => DeleteAsync(p, true), Any, hint: "Uses the recycle bin when deleting normally does not, and the other way round");
        Add("Rename", "Rename", "\uE8AC", "F2", p => Do(p.BeginRename), One);
        Add("ClipCopy", "Copy to Clipboard", "\uE8C8", "Ctrl+C", CopyToClipboardAsync, Any);
        Add("ClipPaste", "Paste from Clipboard", "\uE77F", "Ctrl+V", PasteAsync, Ready);
        Add("NamesToCommandLine", "Insert to Command Line", "\uE756", "Ctrl+Enter", p => Do(() => InsertNames(p)), Any);
        Add("NamesToClipboard", "Copy File Names to Clipboard", "\uE8C8", "Ctrl+Shift+C", p => Do(() => ClipText(string.Join("\r\n", p.Selection.Select(i => i.Name)))), Any);
        Add("PathsToClipboard", "Copy File Names to Clipboard (Include Paths)", "\uE8C8", "Ctrl+Alt+C", p => Do(() => ClipText(string.Join("\r\n", p.Selection.Select(i => i.FullPath)))), Any);
        Add("FileUrl", "Generate File URL…", "\uE71B", "", p => new GenerateUrlDialog(this, Current!.Snapshot(), Current.Session!, p.Selection).ShowAsync(), p => !p.IsLocal && Any(p));
        Add("Lock", "Lock", "\uE72E", "", p => LockAsync(p, true), p => !p.IsLocal && Any(p) && Can(Capability.Locking));
        Add("Unlock", "Unlock", "\uE785", "", p => LockAsync(p, false), p => !p.IsLocal && Any(p) && Can(Capability.Locking));
        Add("Properties", "Properties", "\uE946", "F9", PropertiesAsync, Any);
        Add("CalculateSizes", "Calculate Directory Sizes", "\uE8EF", "Shift+Alt+Enter", p => CalculateSizesAsync(p, p.Selection.Count > 0 ? [.. p.Selection.Where(i => i.IsDirectory)] : [.. p.Entries.Where(e => e.Item is { IsDirectory: true, IsParent: false }).Select(e => e.Item)]), Ready);

        // Commands
        Add("CompareDirectories", "Compare Directories", "\uE8AB", "Shift+F2", _ => Do(CompareDirectories), _ => !OnePanel && Ready(Left) && Ready(Right));
        Add("KeepUpToDate", "Keep Remote Directory up to Date…", "\uE895", "Ctrl+U", _ => KeepUpToDateAsync(), Remote);
        Add("Synchronize", "Synchronize…", "\uE117", "Ctrl+S", _ => SynchronizeAsync(), _ => Current != null && Ready(Right));
        Add("SynchronizeBrowsing", "Synchronize Browsing", "\uE8D4", "Ctrl+Alt+B", _ => Do(() => Current!.SynchronizeBrowsing = !Current.SynchronizeBrowsing), _ => Current != null && !OnePanel, _ => Current?.SynchronizeBrowsing == true);
        Add("FindFiles", "Find Files…", "\uE721", "Alt+F7", p => Do(() => new FindWindow(this, p).Open()), Ready);
        Add("Terminal", "Terminal", "\uE756", "Ctrl+`, Ctrl+Shift+T", _ => Do(() => { if (_terminals.IsOpen) _terminals.Hide(); else _terminals.Show(); }), null, _ => _terminals.IsOpen, "A shell on the server of the session, or on this computer");
        Add("TerminalNew", "New Terminal", "\uE710", "Ctrl+Shift+`", _ => Do(() => _terminals.New()));
        Add("TerminalLocal", "New Terminal on This Computer", "\uE7F8", "", _ => Do(() => _terminals.New(local: true)));
        Add("TerminalFolder", "Go to the Panel's Directory", "\uE8DA", "", _ => Do(_terminals.GoToFolder), _ => _terminals.Selected != null, hint: "Types a cd command into the terminal");
        Add("TerminalClear", "Clear Terminal", "\uE894", "", _ => Do(() => _terminals.Selected!.Clear()), _ => _terminals.Selected != null);
        Add("TerminalClose", "Close Terminal", "\uE711", "", _ => Do(() => _terminals.Close(_terminals.Selected!)), _ => _terminals.Selected != null);
        Add("Console", "Run Single Commands…", "\uE768", "", _ => Do(() => new ConsoleWindow(this, Current!.Session!, Right.Path).Open()), _ => Can(Capability.Commands));
        Add("Putty", "Open in PuTTY/Terminal", "\uE7F8", "Ctrl+P", _ => Do(() => Launch.Terminal(Current!.Session!.Data, Right.Path)), _ => Current?.Session?.Data.IsSsh == true);
        Add("ClearCaches", "Clear Caches", "\uE894", "", async p => { Current?.Session?.ClearCache(); await Right.RefreshAsync(); }, Remote);
        Add("Restore", "Open SuperSFTP", "\uE8A7", "", _ => Do(Restore));
        Add("Quit", "Quit", "\uE711", "F10", async _ => { if (!AppWindow.IsVisible) Restore(); if (await PrepareCloseAsync()) Exit(); });

        // Queue
        Add("QueueProcess", "Process Queue", "\uE768", "Ctrl+Shift+Q", _ => Do(() => { Queue.SetEnabled(!Queue.Enabled); Settings.QueueEnabled = Queue.Enabled; }), null, _ => Queue.Enabled);
        Add("QueueGoTo", "Go To", "\uE8FD", "Ctrl+Q", _ => Do(_queueView.FocusList), _ => _queueView.Visibility == Visibility.Visible);
        void QueueItemCommand(string id, string text, string glyph, Action<QueueItem> run, Func<QueueItem, bool> enabled) => Add(id, text, glyph, "", _ => Do(() => run(_queueView.Selected!)), _ => _queueView.Selected is { } i && enabled(i));
        Add("QueueAnswer", "Show Query", "\uE9CE", "", _ => Queue.AnswerAsync(_queueView.Selected!), _ => _queueView.Selected?.State == QueueState.NeedsAnswer);
        Add("QueueError", "Show Error", "\uEA39", "", _ => Messages.ErrorAsync(this, _queueView.Selected!.Error!), _ => _queueView.Selected?.Error != null);
        QueueItemCommand("QueueExecute", "Execute Now", "\uE768", Queue.ExecuteNow, i => i.State == QueueState.Pending);
        QueueItemCommand("QueuePause", "Suspend", "\uE769", Queue.Pause, i => i.State == QueueState.Running);
        QueueItemCommand("QueueResume", "Resume", "\uE768", Queue.Resume, i => i.State == QueueState.Paused);
        QueueItemCommand("QueueCancel", "Cancel", "\uE711", Queue.Cancel, _ => true);
        QueueItemCommand("QueueUp", "Move Up", "\uE74A", i => Queue.Move(i, -1), i => i.State == QueueState.Pending);
        QueueItemCommand("QueueDown", "Move Down", "\uE74B", i => Queue.Move(i, 1), i => i.State == QueueState.Pending);
        Add("QueueSpeed", "Speed Limit…", "\uEC4A", "", async _ => { var i = _queueView.Selected!; if (await Messages.InputAsync(this, "Speed", "Speed limit in KB/s (0 for unlimited):", i.SpeedLimit.ToString()) is { } t) i.SpeedLimit = int.TryParse(t, out var n) && n >= 0 ? n : throw new FormatException("Enter a whole number."); }, _ => _queueView.Selected is { IsFinished: false });
        Add("QueuePauseAll", "Suspend All", "\uE769", "", _ => Do(Queue.PauseAll), _ => Queue.PendingCount > 0);
        Add("QueueResumeAll", "Resume All", "\uE768", "", _ => Do(Queue.ResumeAll), _ => Queue.PendingCount > 0);
        Add("QueueCancelAll", "Cancel All", "\uE711", "", async _ => { if (await Messages.ConfirmAsync(this, "Cancel all background transfers?")) Queue.CancelAll(); }, _ => Queue.Items.Count > 0);
        Add("QueueClean", "Delete All Completed", "\uE894", "", _ => Do(Queue.RemoveFinished), _ => Queue.Items.Any(i => i.IsFinished));
        Add("QueueToggle", "Queue", "\uE8FD", "", _ => { Settings.QueueVisibility = _queueView.Visibility == Visibility.Visible ? QueueVisibility.Hide : QueueVisibility.Show; App.Config.SaveSettings(); _queueView.ApplyVisibility(); return Task.CompletedTask; }, null, _ => _queueView.Visibility == Visibility.Visible);
        foreach (var (id, text, mode) in new[] { ("QueueShow", "Show", QueueVisibility.Show), ("QueueHideWhenEmpty", "Hide when Empty", QueueVisibility.HideWhenEmpty), ("QueueHide", "Hide", QueueVisibility.Hide) }) Option(id, text, () => Settings.QueueVisibility == mode, _ => Settings.QueueVisibility = mode);
        foreach (var (id, text, action) in new[] { ("QueueIdle", "Once Empty: Stay Idle", OnceDone.Idle), ("QueueDisconnect", "Once Empty: Disconnect Session", OnceDone.Disconnect), ("QueueSleep", "Once Empty: Sleep Computer", OnceDone.Sleep), ("QueueShutDown", "Once Empty: Shut Down Computer", OnceDone.ShutDown) })
            Add(id, text, "\uE7E8", "", _ => Do(() => _onceQueueEmpty = action), null, _ => _onceQueueEmpty == action);

        // Tabs
        Add("NewTab", "New Tab", "\uE8A7", "", _ => NewTabAsync(Settings.NewTabIsRemote));
        Add("NewRemoteTab", "New Remote Tab…", "\uE968", "Ctrl+N", _ => NewTabAsync(true));
        Add("NewLocalTab", "New Local Tab", "\uE8B7", "Ctrl+Shift+N", _ => NewTabAsync(false));
        Option("NewTabRemote", "Default to Remote Tab", () => Settings.NewTabIsRemote, on => Settings.NewTabIsRemote = on);
        Add("SiteManager", "Site Manager…", "\uE774", "", _ => { if (!AppWindow.IsVisible) Restore(); return NewTabAsync(true); });
        Add("CloseTab", "Close Tab", "\uE711", "Ctrl+Shift+D, Ctrl+W", _ => CloseTabAsync(Current!), _ => Current != null);
        Add("DuplicateTab", "Duplicate Tab", "\uF413", "", _ => DuplicateTabAsync(), _ => Current != null);
        Add("RenameTab", "Rename Tab…", "\uE8AC", "", async _ => { if (await Messages.InputAsync(this, "Rename tab", "New name:", Current!.Title, allowEmpty: true) is { } n) { Current.CustomName = n.Length > 0 ? n : null; UpdateTitle(); } }, _ => Current != null);
        Add("Disconnect", "Disconnect Session", "\uE8CD", "", _ => DisconnectAsync(), Remote);
        Add("ReconnectSession", "Reconnect Session", "\uE703", "Ctrl+Shift+R", async _ => { await ReconnectAsync(Current!.Session!); await Right.RefreshAsync(); }, _ => Current?.Session is { IsConnected: false });
        Add("SaveSession", "Save Session as Site…", "\uE74E", "", _ => SaveSessionAsync(), _ => Current?.Session != null);
        Add("SessionInfo", "Server/Protocol Information", "\uE946", "", _ => Do(() => new InfoWindow(this, Current!.Session!, Right.Path).Open()), Remote);
        Add("SessionLog", "Session Log", "\uE9F9", "Ctrl+Shift+G", _ => Do(() => new LogWindow(this, Current!.Session!).Open()), _ => Current?.Session != null);
        Add("SessionUrl", "Generate Session URL/Code…", "\uE943", "", _ => new GenerateUrlDialog(this, Current!.Snapshot(), Current.Session!, null).ShowAsync(), _ => Current?.Session != null);
        Add("ChangePassword", "Change Password…", "\uE8D7", "", _ => ChangePasswordAsync(), _ => Current?.Session?.Data.IsSsh == true && Can(Capability.Commands));
        Add("InstallKey", "Install Public Key into Server…", "\uE192", "", _ => InstallKeyAsync(), _ => Current?.Session?.Data.IsSsh == true && Can(Capability.Commands));
        Add("KeyTool", "Generate or Convert SSH Key…", "\uE8D7", "", _ => new KeyDialog(this, "").ShowAsync());
        Add("SaveWorkspace", "Save Workspace…", "\uE74E", "", _ => SaveWorkspaceAsync(), _ => Tabs.Count > 0);

        // Options
        Bar("BarCommands", "Commands Buttons", () => Settings.HiddenToolbars, "Commands");
        Bar("BarSessions", "Sessions and Tabs Buttons", () => Settings.HiddenToolbars, "Sessions");
        Bar("BarPreferences", "Preferences Buttons", () => Settings.HiddenToolbars, "Preferences");
        Bar("BarSort", "Sort Buttons", () => Settings.HiddenToolbars, "Sort");
        Bar("BarTransfer", "Transfer Settings", () => Settings.HiddenToolbars, "Transfer");
        Bar("BarCustom", "Custom Command Buttons", () => Settings.HiddenToolbars, "CustomCommands");
        foreach (var (key, text) in new[] { ("History", "History Buttons"), ("Navigation", "Navigation Buttons"), ("File", "File Buttons"), ("Selection", "Selection Buttons") })
            Add("Panel" + key, text, "\uE73E", "", p => Do(() => { var h = p.Settings.HiddenToolbars; if (!h.Remove(key)) h.Add(key); App.Config.SaveSettings(); p.ReadSettings(); }), null, p => !p.Settings.HiddenToolbars.Contains(key));
        Add("PanelStatusBar", "Status Bar", "\uE73E", "", p => Do(() => { p.Settings.ShowStatusBar = !p.Settings.ShowStatusBar; App.Config.SaveSettings(); p.ReadSettings(); }), null, p => p.Settings.ShowStatusBar);
        Option("HotKeys", "Hot Keys Toolbar", () => Settings.ShowFunctionKeys, on => Settings.ShowFunctionKeys = on);
        Option("CommandLine", "Command Line", () => Settings.ShowCommandLine, on => { Settings.ShowCommandLine = on; if (on) DispatcherQueue.TryEnqueue(() => _commandBox.Focus(FocusState.Programmatic)); }, "Ctrl+Shift+M");
        Option("StatusBar", "Status Bar", () => Settings.ShowStatusBar, on => Settings.ShowStatusBar = on);
        Option("ShowTabs", "Tabs", () => Settings.ShowTabs, on => Settings.ShowTabs = on);
        Option("ExplorerInterface", "One Panel (Explorer Interface)", () => Settings.ExplorerInterface, on => Settings.ExplorerInterface = on);
        Option("SwapPanels", "Swap Panels", () => Settings.SwapPanels, on => Settings.SwapPanels = on);
        Add("Preferences", "Preferences…", "\uE713", "Ctrl+Alt+P", _ => { if (!AppWindow.IsVisible) Restore(); return ShowPreferencesAsync(null); });
        Add("QueuePreferences", "Customize…", "\uE713", "", _ => ShowPreferencesAsync("Background"));
        Add("CustomizeCommands", "Customize…", "\uE713", "", _ => ShowPreferencesAsync("Custom commands"));

        // Help
        Add("Help", "Help", "\uE897", "F1", _ => Do(() => HelpWindow.Show(this)));
        Add("Keys", "Keyboard Shortcuts", "\uE765", "", _ => Do(() => HelpWindow.Show(this, "keys")));
        Add("Homepage", "WinSCP Documentation", "\uE774", "", _ => Do(() => Launch.Open("https://winscp.net/eng/docs/")), hint: "The original program's documentation; most of it applies here");
        Add("Updates", "Check for Updates…", "\uE895", "", _ => CheckForUpdatesAsync());
        Add("About", "About…", "\uE946", "", _ => new AboutDialog(this).ShowAsync());
    }

    private void BuildMenu()
    {
        _menu.Items.Clear();
        MenuBarItem Top(string title) { var m = new MenuBarItem { Title = L.T(title) }; _menu.Items.Add(m); return m; }
        void Fill(IList<MenuFlyoutItemBase> items, FilePanel? panel, params string[] ids) { foreach (var id in ids) items.Add(Tools.Item(id, panel)); }
        MenuFlyoutSubItem Sub(IList<MenuFlyoutItemBase> parent, string text, FilePanel? panel, params string[] ids) { var s = new MenuFlyoutSubItem { Text = L.T(text) }; Fill(s.Items, panel, ids); parent.Add(s); return s; }

        void PanelMenu(string title, FilePanel panel)
        {
            var m = Top(title).Items;
            Fill(m, panel, panel == Left ? "ChangePathLeft" : "ChangePathRight");
            Sub(m, "Go To", panel, "OpenDirectory", "Explore", "-", "ParentDirectory", "RootDirectory", "HomeDirectory", "OtherPath", "-", "Back", "Forward");
            Fill(m, panel, "Refresh", "AddBookmark", "PathToClipboard", "-");
            Sub(m, "View", panel, "ViewDetails", "ViewThumbnails");
            Sub(m, "Sort", panel, "SortAscending", "-", "SortName", "SortExt", "SortSize", "SortType", "SortChanged", "SortRights", "SortOwner", "SortGroup");
            Sub(m, "Columns", panel, "ColumnName", "ColumnSize", "ColumnType", "ColumnChanged", "ColumnAttr", "ColumnRights", "ColumnOwner", "ColumnGroup", "ColumnLink", "ColumnExt", "-", "ColumnsAuto", "ColumnsReset");
            Fill(m, panel, "Filter", "HiddenFiles");
        }

        if (!OnePanel) PanelMenu("Left", Left);
        Fill(Top("Mark").Items, null, "SelectOne", "SelectMask", "UnselectMask", "SelectAll", "-", "InvertSelection", "ClearSelection", "RestoreSelection", "-", "SelectSameExt", "UnselectSameExt");

        var files = Top("Files").Items;
        Sub(files, "New", null, "NewFile", "NewDirectory", "NewLink");
        Fill(files, null, "-", "Open", "Edit", "EditWith", "EditLink", "-", "Copy", "CopyQueue", "Move", "Upload", "UploadFolder", "Duplicate", "MoveTo", "Delete", "DeleteAlternative", "Rename", "-", "ClipCopy", "ClipPaste", "-");
        files.Add(CustomCommandMenu("File Custom Commands", true, null));
        Sub(files, "File Names", null, "NamesToCommandLine", "NamesToClipboard", "PathsToClipboard", "FileUrl");
        Sub(files, "Locking", null, "Lock", "Unlock");
        Fill(files, null, "-", "Properties", "CalculateSizes");

        var commands = Top("Commands").Items;
        Fill(commands, null, "CompareDirectories", "KeepUpToDate", "Synchronize", "SynchronizeBrowsing", "-", "FindFiles", "-");
        var queue = Sub(commands, "Queue", null, "QueueProcess", "QueueGoTo", "-", "QueueAnswer", "QueueError", "-", "QueueExecute", "QueuePause", "QueueResume", "QueueCancel", "QueueSpeed", "-", "QueueUp", "QueueDown");
        Sub(queue.Items, "All", null, "QueuePauseAll", "QueueResumeAll", "QueueCancelAll", "QueueClean");
        commands.Add(CustomCommandMenu("Static Custom Commands", false, null));
        Fill(commands, null, "-");
        Sub(commands, "Terminal", null, "Terminal", "-", "TerminalNew", "TerminalLocal", "-", "TerminalFolder", "TerminalClear", "TerminalClose");
        Fill(commands, null, "Console", "Putty", "-", "ClearCaches", "-", "Quit");

        var tabs = Top("Tabs").Items;
        Fill(tabs, null, "NewRemoteTab", "NewLocalTab", "NewTabRemote", "-", "CloseTab", "DuplicateTab", "RenameTab");
        tabs.Add(ColorMenu(() => Current));
        Fill(tabs, null, "-", "Disconnect", "ReconnectSession", "SaveSession", "-", "SessionInfo", "SessionLog", "SessionUrl", "ChangePassword", "InstallKey", "KeyTool", "-");
        var workspaces = new MenuFlyoutSubItem { Text = L.T("Workspaces"), IsEnabled = Settings.Workspaces.Count > 0 };
        foreach (var w in Settings.Workspaces) { var i = new MenuFlyoutItem { Text = w.Name }; i.Click += async (_, _) => await GuardAsync(() => OpenWorkspaceAsync(w)); workspaces.Items.Add(i); }
        tabs.Add(workspaces);
        Fill(tabs, null, "SaveWorkspace", "-");
        var sites = new MenuFlyoutSubItem { Text = L.T("Sites") };
        FillSites(sites.Items, "");
        tabs.Add(sites);

        var options = Top("Options").Items;
        Sub(options, "Toolbars", null, "BarCommands", "BarSessions", "BarPreferences", "BarSort", "BarTransfer", "BarCustom", "HotKeys");
        foreach (var (text, panel) in new[] { ("Left Panel", Left), (OnePanel ? "Panel" : "Right Panel", Right) }) if (panel == Right || !OnePanel) Sub(options, text, panel, "PanelHistory", "PanelNavigation", "PanelFile", "PanelSelection", "-", "Tree", "PanelStatusBar");
        Fill(options, null, "ExplorerInterface", "SwapPanels", "ShowTabs", "Terminal", "CommandLine", "StatusBar");
        Sub(options, "Queue", null, "QueueShow", "QueueHideWhenEmpty", "QueueHide", "-", "QueueIdle", "QueueDisconnect", "QueueSleep", "QueueShutDown", "-", "QueuePreferences");
        Fill(options, null, "-", "Preferences");

        PanelMenu(OnePanel ? "Directory" : "Right", Right);
        Fill(Top("Help").Items, null, Core.UpdateChecker.Feed.Length > 0 ? ["Help", "Keys", "Homepage", "-", "Updates", "About"] : ["Help", "Keys", "Homepage", "-", "About"]);
    }

    private void FillSites(IList<MenuFlyoutItemBase> items, string folder)
    {
        var prefix = folder.Length == 0 ? "" : folder + "/";
        var inside = App.Config.Sites.Where(s => s.Name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)).ToList();
        foreach (var name in inside.Select(s => s.Name[prefix.Length..]).Where(n => n.Contains('/')).Select(n => n[..n.IndexOf('/')]).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var sub = new MenuFlyoutSubItem { Text = name, Icon = CommandTools.Icon("\uE8B7") };
            FillSites(sub.Items, prefix + name);
            items.Add(sub);
        }
        foreach (var site in inside.Where(s => !s.Name[prefix.Length..].Contains('/')))
        {
            var item = new MenuFlyoutItem { Text = site.SiteName, Icon = CommandTools.Icon("\uE968", site.Color) };
            item.Click += async (_, _) => await GuardAsync(() => OpenSessionAsync(site));
            items.Add(item);
        }
        if (folder.Length == 0) { if (items.Count > 0) items.Add(new MenuFlyoutSeparator()); items.Add(Tools.Item("SiteManager")); }
    }

    private MenuFlyoutSubItem ColorMenu(Func<SessionTab?> tab)
    {
        var menu = new MenuFlyoutSubItem { Text = L.T("Color") };
        foreach (var (name, color) in new[] { ("None", 0), ("Red", Red), ("Orange", Orange), ("Yellow", Yellow), ("Green", Green), ("Cyan", Cyan), ("Blue", Blue), ("Violet", Violet) })
        {
            var item = new MenuFlyoutItem { Text = L.T(name) };
            if (color != 0) item.Icon = CommandTools.Icon("\uE91F", color);
            item.Click += (_, _) => { if (tab() is { } t) { t.Color = color; UpdateTitle(); } };
            menu.Items.Add(item);
        }
        return menu;
    }

    private MenuFlyoutSubItem CustomCommandMenu(string text, bool files, FilePanel? panel)
    {
        var menu = new MenuFlyoutSubItem { Text = L.T(text) };
        foreach (var c in Settings.CustomCommands.Where(c => UsesFiles(c) == files))
        {
            var item = new MenuFlyoutItem { Text = c.Name, KeyboardAcceleratorTextOverride = c.Shortcut };
            ToolTipService.SetToolTip(item, c.Command);
            item.Click += async (_, _) => await GuardAsync(() => RunCustomCommandAsync(c, panel ?? ActivePanel));
            menu.Items.Add(item);
        }
        if (menu.Items.Count > 0) menu.Items.Add(new MenuFlyoutSeparator());
        var adhoc = new MenuFlyoutItem { Text = L.T("Enter command…") };
        adhoc.Click += async (_, _) => await GuardAsync(() => AdHocCommandAsync(panel ?? ActivePanel));
        menu.Items.Add(adhoc);
        menu.Items.Add(Tools.Item("CustomizeCommands"));
        return menu;
    }

    private static bool UsesFiles(CustomCommand c)
    {
        try { return new Core.Scripting.CustomCommandTemplate(c.Command, c.Local).UsesFiles; }
        catch (FormatException) { return false; }
    }

    public MenuFlyout FileMenu(FilePanel panel)
    {
        var menu = Tools.Menu(panel, ["Open", "Edit", "EditWith", "-", "Copy", "CopyQueue", "Move", "Duplicate", "MoveTo", "Delete", "Rename", "-", "ClipCopy", "ClipPaste", "-"]);
        menu.Items.Add(CustomCommandMenu("Custom Commands", true, panel));
        var names = new MenuFlyoutSubItem { Text = L.T("File Names") };
        foreach (var id in new[] { "NamesToCommandLine", "NamesToClipboard", "PathsToClipboard", "FileUrl" }) names.Items.Add(Tools.Item(id, panel));
        menu.Items.Add(names);
        menu.Items.Add(new MenuFlyoutSeparator());
        menu.Items.Add(Tools.Item("CalculateSizes", panel));
        menu.Items.Add(Tools.Item("Properties", panel));
        return menu;
    }

    public MenuFlyout DirectoryMenu(FilePanel panel)
    {
        var menu = Tools.Menu(panel, ["ParentDirectory", "RootDirectory", "HomeDirectory", "Refresh", "-"]);
        var create = new MenuFlyoutSubItem { Text = L.T("New") };
        foreach (var id in new[] { "NewFile", "NewDirectory", "NewLink" }) create.Items.Add(Tools.Item(id, panel));
        menu.Items.Add(create);
        foreach (var id in new[] { "ClipPaste", "Upload", "UploadFolder", "-", "AddBookmark", "PathToClipboard", "OpenDirectory", "FindFiles", "Filter", "HiddenFiles", "-", "Explore" }) menu.Items.Add(Tools.Item(id, panel));
        return menu;
    }
}
