using System.Globalization;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SuperSFTP.Core.Config;
using SuperSFTP.Core.Files;
using SuperSFTP.Core.Transfer;
using SuperSFTP.Main;
using SuperSFTP.Ui;

namespace SuperSFTP.Dialogs;

public sealed partial class PreferencesWindow : DialogWindow
{
    public PreferencesWindow(MainWindow main, Window owner, string? page) : base(owner, "Preferences")
    {
        Size = (1000, 760);
        BodyMargin = new Thickness(0);
        Resizable = true;
        var s = App.Config.Settings;
        var pages = new PagedForm();
        pages.Turned += name => HelpTopic = name switch
        {
            "Panels" => "panels", "File colors" => "masks", "Editors" => "editing", "Transfer" or "Presets" or "Background" or "Endurance" => "transfers",
            "Custom commands" => "commands", "Terminal" => "terminal", "Logging" or "Network" => "problems", "Integration" => "automation", "Security" => "security", _ => "start",
        };

        pages.Add("Environment", "\uE713", f => f
            .Group("Confirmations", g => g
                .Toggle("Confirm overwriting of files", () => s.ConfirmOverwriting, v => s.ConfirmOverwriting = v)
                .Toggle("Confirm deleting of files", () => s.ConfirmDeleting, v => s.ConfirmDeleting = v)
                .Toggle("Confirm deleting of files to recycle bin", () => s.ConfirmRecycling, v => s.ConfirmRecycling = v)
                .Toggle("Show transfer settings before each transfer", () => s.ConfirmTransferring, v => s.ConfirmTransferring = v)
                .Toggle("Confirm resuming of transfers", () => s.ConfirmResume, v => s.ConfirmResume = v)
                .Toggle("Confirm closing of sessions on exit", () => s.ConfirmClosingSession, v => s.ConfirmClosingSession = v)
                .Toggle("Continue on error", () => s.ContinueOnError, v => s.ContinueOnError = v)
                .Toggle("Show synchronization summary", () => s.ConfirmSynchronizeSummary, v => s.ConfirmSynchronizeSummary = v))
            .Group("Notifications", g => g
                .Toggle("Show notifications while another program is in front", () => s.Notifications, v => s.Notifications = v)
                .Toggle("Beep when an operation finishes", () => s.BeepOnFinish, v => s.BeepOnFinish = v)
                .Number("…if it takes longer than (seconds):", () => s.BeepOnFinishAfterSeconds, v => s.BeepOnFinishAfterSeconds = (int)v, 0, 3600)));

        pages.Add("Interface", "\uE771", f => f
            .Radio("User interface", [(false, "Commander: the local and the remote directory side by side"), (true, "Explorer: only the remote directory")], () => s.ExplorerInterface, v => s.ExplorerInterface = v)
            .Choice("Language:", [("", L.T("Same as Windows")), .. L.Available(App.Config.Directory)], () => s.Language, v => s.Language = v)
                .Note("Another language is used from the next start on.")
                .Radio("Theme", [(AppTheme.System, "Use system setting"), (AppTheme.Light, "Light"), (AppTheme.Dark, "Dark")], () => s.Theme, v => s.Theme = v)
            .Radio("Window background", [(WindowMaterial.Mica, "Mica"), (WindowMaterial.MicaAlt, "Mica Alt"), (WindowMaterial.Acrylic, "Acrylic")], () => s.Material, v => s.Material = v)
                .Note("Mica takes on the colors of your wallpaper, Mica Alt more strongly. Acrylic lets what is behind the window shine through. If transparency effects are off in Windows, all three are a plain color.")
            .Toggle("Show the full path in the window title", () => s.FullPathInTitle, v => s.FullPathInTitle = v)
            .Toggle("Show tabs", () => s.ShowTabs, v => s.ShowTabs = v)
            .Toggle("New tabs are remote by default", () => s.NewTabIsRemote, v => s.NewTabIsRemote = v)
            .Toggle("Keep the main window open when the last tab is closed", () => s.KeepOpenWhenLastTabCloses, v => s.KeepOpenWhenLastTabCloses = v)
            .Toggle("Minimize the main window to the notification area", () => s.MinimizeToTray, v => s.MinimizeToTray = v)
            .Group("Workspace", g => g
                .Toggle("Save the workspace on exit and reopen it on start", () => s.AutoSaveWorkspace, v => s.AutoSaveWorkspace = v)
                .Toggle("Store passwords in it (not recommended)", () => s.WorkspaceSavePasswords, v => s.WorkspaceSavePasswords = v)));

        pages.Add("Panels", "\uE8A9", f => f
            .Toggle("Show hidden files", () => s.ShowHiddenFiles, v => s.ShowHiddenFiles = v)
            .Toggle("Show inaccessible directories", () => s.ShowInaccessibleDirectories, v => s.ShowInaccessibleDirectories = v)
            .Toggle("Use natural order numerical sorting", () => s.NaturalSort, v => s.NaturalSort = v)
            .Toggle("Always sort directories by name", () => s.AlwaysSortDirectoriesByName, v => s.AlwaysSortDirectoriesByName = v)
            .Toggle("Select whole name when renaming a file", () => s.RenameWholeName, v => s.RenameWholeName = v)
            .Toggle("Swap panels (local on the right)", () => s.SwapPanels, v => s.SwapPanels = v)
            .Choice("Show file sizes in:", [(SizeFormat.Bytes, "Bytes"), (SizeFormat.Kilobytes, "Kilobytes"), (SizeFormat.Short, "Short format")], () => s.SizeFormat, v => s.SizeFormat = v)
            .Choice("Double-click on a file:", [(DoubleClickAction.Edit, "Edit"), (DoubleClickAction.Open, "Open"), (DoubleClickAction.Copy, "Copy")], () => s.DoubleClick, v => s.DoubleClick = v)
            .Toggle("Confirm copy on double-click", () => s.ConfirmDoubleClickCopy, v => s.ConfirmDoubleClickCopy = v)
            .Toggle("Compact rows", () => s.CompactRows, v => s.CompactRows = v)
            .Text("Panel font:", () => s.PanelFont, v => s.PanelFont = v.Trim(), out _, "Default")
            .Number("Panel font size:", () => s.PanelFontSize, v => s.PanelFontSize = v, 8, 32)
            .Group("Local panel", g => g.Toggle("Delete local files to recycle bin", () => s.LocalDeleteToRecycleBin, v => s.LocalDeleteToRecycleBin = v))
            .Group("Refreshing", g => g
                .Toggle("Refresh panels after an operation", () => s.AutoRefreshAfterOperation, v => s.AutoRefreshAfterOperation = v)
                .Number("Refresh remote panel every (seconds, 0 = never):", () => s.RefreshRemotePanelSeconds, v => s.RefreshRemotePanelSeconds = (int)v, 0, 86400))
            .Group("Compare directories by", g => g
                .Toggle("Modification time", () => s.CompareByTime, v => s.CompareByTime = v)
                .Toggle("File size", () => s.CompareBySize, v => s.CompareBySize = v)));

        pages.Add("File colors", "\uE790", f => List(f, s.FileColors, v => s.FileColors = v, c => $"#{c.Color:X6}   {c.Mask}", async c =>
        {
            var form = new Form().Text("File mask:", () => c.Mask, v => c.Mask = v.Trim(), out var mask, "*.log; *.tmp").Add(MaskDialog.MaskHelp());
            var picker = new ColorPicker { IsAlphaEnabled = false, IsMoreButtonVisible = false, ColorSpectrumShape = ColorSpectrumShape.Box, Color = Panels.Colors.FromRgb(c.Color) };
            form.Add(picker).OnCommit(() => c.Color = picker.Color.R << 16 | picker.Color.G << 8 | picker.Color.B);
            return await EditAsync("File color", form, mask, () => mask.Text.Trim().Length == 0 ? "Enter a mask." : FileMask.TryParse(mask.Text, out _, out var e) ? null : e);
        }, () => new() { Mask = "" }, "The first rule that matches a file sets its color."));

        pages.Add("Editors", "\uE70F", f =>
        {
            List(f, s.Editors, v => s.Editors = v.Count > 0 ? v : [new()], e => $"{e.Mask}   –   {e.Describe()}", async e =>
            {
                var form = new Form().Radio("", [(0, "Internal editor"), (1, "Application associated in Windows"), (2, "External editor:")], () => e.SystemDefault ? 1 : e.ExternalCommand.Length > 0 ? 2 : 0, v => { e.SystemDefault = v == 1; if (v != 2) e.ExternalCommand = ""; }, out var kind)
                    .PathBox("Command (!.! is the file):", () => e.ExternalCommand, v => { if (kind.SelectedIndex == 2) e.ExternalCommand = v; }, this, false, out var command, ".exe")
                    .Text("Use this editor for files:", () => e.Mask, v => e.Mask = v.Trim(), out var mask);
                form.When(() => kind.SelectedIndex == 2, command);
                return await EditAsync("Editor", form, kind, () => kind.SelectedIndex == 2 && command.Text.Trim().Length == 0 ? "Choose the program." : FileMask.TryParse(mask.Text, out _, out var problem) ? null : problem);
            }, () => new(), "The first editor whose mask matches the file is used.");
            f.Group("Internal editor", g => g
                .Text("Font:", () => s.EditorFont, v => s.EditorFont = v.Trim().Length > 0 ? v.Trim() : "Consolas").Number("Font size:", () => s.EditorFontSize, v => s.EditorFontSize = v, 8, 40)
                .Toggle("Wrap long lines", () => s.EditorWordWrap, v => s.EditorWordWrap = v)
                .Choice("Default encoding:", [("utf-8", "UTF-8"), ("ansi", "Windows ANSI"), ("iso-8859-1", "ISO 8859-1"), ("utf-16", "UTF-16")], () => s.EditorEncoding, v => s.EditorEncoding = v)
                .Number("Warn about files larger than (KB, 0 = never):", () => s.EditorWarnAboveKilobytes, v => s.EditorWarnAboveKilobytes = (int)v, 0, 1_000_000)
                .Toggle("Check that the remote file was not changed before saving over it", () => s.EditorCheckNotModified, v => s.EditorCheckNotModified = v));
        });

        var defaults = s.DefaultCopyOptions with { };
        pages.Add("Transfer", "\uE8AB", f =>
        {
            f.Note("The default transfer settings. A preset can replace them for a session or a single transfer.");
            CopyOptionsForm.Fill(f, defaults).OnCommit(() => s.DefaultCopyOptions = defaults);
        });
        pages.Add("Presets", "\uE8FD", f => List(f, s.Presets, v => s.Presets = v, p => p.Name + (p.HasRule ? "   (automatic)" : "") + $"\n      {p.Options.Describe()}", async p =>
        {
            var options = p.Options with { };
            var form = new Form().Text("Preset description:", () => p.Name, v => p.Name = v.Trim(), out var name)
                .Action("Transfer settings…", async () => { if (await CopyOptionsForm.EditAsync(this, options) is { } o) options = o; }).OnCommit(() => p.Options = options)
                .Group("Autoselection rule (leave empty for none)", g => g
                    .Text("Host name mask:", () => p.AutoHostMask, v => p.AutoHostMask = v.Trim()).Text("User name mask:", () => p.AutoUserMask, v => p.AutoUserMask = v.Trim())
                    .Text("Remote directory mask:", () => p.AutoRemoteDirectoryMask, v => p.AutoRemoteDirectoryMask = v.Trim()).Text("Local directory mask:", () => p.AutoLocalDirectoryMask, v => p.AutoLocalDirectoryMask = v.Trim()));
            return await EditAsync("Transfer settings preset", form, name, () => name.Text.Trim().Length == 0 ? "Enter a description." : null);
        }, () => new()));

        pages.Add("Background", "\uE823", f => f
            .Number("Maximal number of transfers at the same time:", () => s.QueueTransferLimit, v => s.QueueTransferLimit = (int)v, 1, 9)
            .Toggle("Use several connections for a single transfer", () => s.QueueParallel, v => s.QueueParallel = v)
            .Toggle("Transfer in background by default", () => s.TransferInBackground, v => s.TransferInBackground = v)
            .Toggle("No confirmations for background transfers", () => s.BackgroundWithoutConfirmation, v => s.BackgroundWithoutConfirmation = v)
            .Number("Keep completed transfers in queue for (seconds):", () => s.KeepCompletedSeconds, v => s.KeepCompletedSeconds = (int)v, 0, 86400)
            .Radio("Queue view", [(QueueVisibility.Show, "Show queue"), (QueueVisibility.HideWhenEmpty, "Hide queue when empty"), (QueueVisibility.Hide, "Hide queue")], () => s.QueueVisibility, v => s.QueueVisibility = v)
            .Number("Queue height:", () => s.QueueHeight, v => s.QueueHeight = v, 80, 600));

        pages.Add("Endurance", "\uE8EE", f => f
            .Group("Automatic resume and transfer to temporary file names", g => g
                .Radio("", [(ResumeSupport.On, "Enable for all files"), (ResumeSupport.Smart, "Enable for files above the threshold"), (ResumeSupport.Off, "Disable")], () => defaults.Resume, v => defaults.Resume = v)
                .Number("Threshold (KB):", () => defaults.ResumeThreshold / 1024.0, v => defaults.ResumeThreshold = (long)(v * 1024), 0, 100_000_000))
            .Group("Automatic reconnect", g => g
                .Toggle("Reconnect sessions that broke during a transfer", () => s.AutoReconnect, v => s.AutoReconnect = v)
                .Number("Reconnect after (seconds):", () => s.ReconnectDelaySeconds, v => s.ReconnectDelaySeconds = (int)v, 1, 3600)
                .Number("Keep reconnecting for (seconds):", () => s.ReconnectForSeconds, v => s.ReconnectForSeconds = (int)v, 1, 86400)));

        pages.Add("Network", "\uE968", f => f
            .Group("FTP active mode", g => g
                .Text("External IP address:", () => s.ExternalIpAddress, v => s.ExternalIpAddress = v.Trim(), out _, "Detect")
                .Text("Local port range:", () => s.ActivePortRange, v => s.ActivePortRange = v.Trim(), out var range, "50000-50100")
                .Check(() => range.Text.Trim() is { Length: > 0 } t && !(t.Split('-') is [var a, var b] && int.TryParse(a, out var x) && int.TryParse(b, out var y) && x is > 0 and < 65536 && y >= x && y < 65536) ? "The port range must look like 50000-50100." : null)));

        pages.Add("Custom commands", "\uE756", f => List(f, s.CustomCommands, v => s.CustomCommands = v, c => $"{c.Name}   –   {(c.Local ? L.T("local") : L.T("remote"))}   –   {c.Command}{(c.Shortcut.Length > 0 ? $"   ({c.Shortcut})" : "")}", c => new CustomCommandDialog(this, c).ShowAsync(), () => new()));

        pages.Add("Applications", "\uE71D", f => f
            .PathBox("Terminal client:", () => s.TerminalPath, v => s.TerminalPath = v, this, false, ".exe")
            .Note("Empty uses PuTTY when it is installed, and the OpenSSH client of Windows otherwise. Passwords are never passed to it."));

        pages.Add("Terminal", "\uE7F8", f => f
            .Suggest("Terminal font:", Terminals.TerminalLibrary.Fonts, () => s.TerminalFont, v => s.TerminalFont = v.Trim(), "Default")
            .Note("The symbols that prompts such as Oh My Posh, Oh My Zsh and Starship use work with every font.")
            .Number("Terminal font size:", () => s.TerminalFontSize, v => s.TerminalFontSize = v, 6, 72)
            .Number("Lines to scroll back:", () => s.TerminalHistory, v => s.TerminalHistory = (int)v, 0, 200_000)
            .Text("Shell on this computer:", () => s.LocalShell, v => s.LocalShell = v.Trim(), out _, "PowerShell")
            .Note("Terminals that are already open keep their shell and their number of lines."));

        pages.Add("Logging", "\uE7C3", f => f
            .Toggle("Log sessions to a file", () => s.LogToFile, v => s.LogToFile = v, out var on)
            .Text("Log file:", () => s.LogPath, v => s.LogPath = v.Trim(), out var path)
            .Note("!S session name, !@ host, !Y year, !M month, !D day, !T time, !P process")
            .Radio("Existing files", [(true, "Append"), (false, "Overwrite")], () => s.LogAppend, v => s.LogAppend = v, out var append)
            .Number("Start a new file at (KB, 0 = never)", () => s.LogMaxSize, v => s.LogMaxSize = (int)v, 0, 10_000_000, out var size)
            .Number("Old files to keep (0 = all)", () => s.LogMaxCount, v => s.LogMaxCount = (int)v, 0, 10_000, out var count)
            .When(() => on.IsChecked == true, path, append, size, count)
            .Choice("Level:", [(0, "Normal"), (1, "Debug 1"), (2, "Debug 2")], () => s.LogLevel, v => s.LogLevel = v)
            .Toggle("Log passwords and other sensitive information", () => s.LogSensitive, v => s.LogSensitive = v));

        pages.Add("Storage", "\uEDA2", f => f
            .PathBox("Temporary directory:", () => s.TemporaryDirectory, v => s.TemporaryDirectory = v, this, true)
            .Note(L.F($"Holds copies of remote files while you edit them. Empty uses {Path.GetTempPath()}"))
            .Toggle("Delete temporary files on exit", () => s.CleanupTemporaryFiles, v => s.CleanupTemporaryFiles = v)
            .Note(L.F($"Sites and settings are stored in {App.Config.Directory}"))
            .Action("Open that folder", () => _ = main.GuardAsync(() => { Directory.CreateDirectory(App.Config.Directory); Launch.Open(App.Config.Directory); return Task.CompletedTask; })));

        pages.Add("Integration", "\uE71B", f =>
        {
            var (installation, program) = (new Installation(), Environment.ProcessPath!);
            var folder = Path.GetDirectoryName(program)!;
            f.Toggle("Open SFTP, FTP and other links", () => installation.HandlesLinks(program), v => { if (v != installation.HandlesLinks(program)) { if (v) installation.RegisterProtocols(program); else installation.UnregisterProtocols(program); } })
                .Note("Links that another program already opens stay with it until you choose SuperSFTP in Windows Settings.")
                .Action("Default apps in Windows Settings…", () => Launch.Open("ms-settings:defaultapps"))
                .Toggle("Add the folder to the search path, for use in scripts", () => installation.IsInSearchPath(folder), v => { if (v != installation.IsInSearchPath(folder)) { if (v) installation.AddToSearchPath(folder); else installation.RemoveFromSearchPath(folder); } })
                .Note(L.F($"SuperSFTP.Console.exe then runs from any folder. The folder is {folder}"));
            var server = Path.Combine(folder, Installation.AutomationServer);
            if (File.Exists(server)) f.Toggle("Let scripts and other programs use SuperSFTP (COM)", () => installation.OffersAutomation(server), v => { if (v != installation.OffersAutomation(server)) { if (v) installation.RegisterAutomation(server); else installation.UnregisterAutomation(server); } })
                .Note("VBScript, PowerShell, Excel and others can then create the object SuperSFTP.Session.");
        });
        if (Core.UpdateChecker.Feed.Length > 0) pages.Add("Updates", "\uE895", f => f
            .Choice("Check for updates:", [(0, "Never"), (1, "Daily"), (7, "Weekly"), (30, "Monthly")], () => s.UpdateCheckDays, v => s.UpdateCheckDays = v)
            .Note(L.F($"Asks {new Uri(Core.UpdateChecker.Feed).Host} for the newest version. Nothing about you or your sites is sent."))
            .Action("Check now", () => _ = main.GuardAsync(() => main.CheckForUpdatesAsync(this))));

        pages.Add("Security", "\uE72E", f =>
        {
            var state = new TextBlock { TextWrapping = TextWrapping.Wrap };
            Button change = null!, clear = null!;
            void Show()
            {
                var has = s.MasterPasswordVerifier.Length > 0;
                state.Text = L.T(has ? "Stored passwords are encrypted with your master password." : "Stored passwords are encrypted for your Windows account. A master password protects them even from programs that run in your account.");
                change.Content = L.T(has ? "Change master password…" : "Use master password…");
                clear.IsEnabled = has;
            }
            f.Add(state).Action("", async () => await main.GuardAsync(async () =>
            {
                var has = s.MasterPasswordVerifier.Length > 0;
                var answers = await Messages.PromptAsync(this, "Master password", "There is no way to recover stored passwords if you forget it.", [.. has ? new[] { new Core.FileSystems.Prompt("Current master password:", false) } : [], new("New master password:", false), new("Repeat it:", false)]);
                if (answers == null) return;
                if (has && !App.Config.Secrets.Unlock(answers[0], s.MasterPasswordVerifier)) throw new FormatException("The current master password is not correct.");
                if (answers[^1] != answers[^2]) throw new FormatException("The two entries differ.");
                if (answers[^1].Length < 6) throw new FormatException("Use at least 6 characters.");
                App.Config.SetMasterPassword(answers[^1]);
                Show();
            }), out change).Action("Stop using master password…", async () => await main.GuardAsync(async () =>
            {
                var answers = await Messages.PromptAsync(this, "Master password", "", [new("Current master password:", false)]);
                if (answers == null) return;
                if (!App.Config.Secrets.Unlock(answers[0], s.MasterPasswordVerifier)) throw new FormatException("The master password is not correct.");
                App.Config.SetMasterPassword(null);
                Show();
            }), out clear);
            Show();
            f.Toggle("Remember the password for the duration of a session", () => s.RememberPasswordForSession, v => s.RememberPasswordForSession = v);
        });

        pages.Show(page);
        Body = pages.View;
        WithButtons();
        Validate = pages.Commit;
    }

    private async Task<bool> EditAsync(string title, Form form, Control first, Func<string?> check)
    {
        var dialog = new DialogWindow(this, title) { Size = (560, 0) }.WithButtons();
        dialog.Body = form.View;
        dialog.FocusFirst = first;
        dialog.Validate = () => check() ?? form.Commit();
        return await dialog.ShowAsync();
    }

    /// <summary>An editable, ordered list. Works on copies, so that Cancel really cancels.</summary>
    private static Form List<T>(Form form, List<T> source, Action<List<T>> store, Func<T, string> describe, Func<T, Task<bool>> edit, Func<T> create, string note = "") where T : class
    {
        var items = source.Select(App.Config.Clone).ToList();
        var list = new ListView { Height = 320, SelectionMode = ListViewSelectionMode.Single };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(list, L.T("Entries"));
        void Fill(int select) { list.Items.Clear(); foreach (var i in items) list.Items.Add(describe(i)); list.SelectedIndex = Math.Clamp(select, -1, items.Count - 1); }
        async Task Edit()
        {
            var i = list.SelectedIndex;
            if (i < 0) return;
            var copy = App.Config.Clone(items[i]);
            if (await edit(copy)) { items[i] = copy; Fill(i); }
        }
        list.DoubleTapped += async (_, _) => await Edit();
        var tools = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        void Tool(string text, Func<Task> action) { var b = new Button { Content = L.T(text) }; b.Click += async (_, _) => await action(); tools.Children.Add(b); }
        Tool("Add…", async () => { var item = create(); if (await edit(item)) { items.Insert(list.SelectedIndex + 1, item); Fill(list.SelectedIndex + 1); } });
        Tool("Edit…", Edit);
        Tool("Remove", () => { var i = list.SelectedIndex; if (i >= 0) { items.RemoveAt(i); Fill(i); } return Task.CompletedTask; });
        Task Shift(int by) { var i = list.SelectedIndex; if (i >= 0 && i + by >= 0 && i + by < items.Count) { (items[i], items[i + by]) = (items[i + by], items[i]); Fill(i + by); } return Task.CompletedTask; }
        Tool("Up", () => Shift(-1));
        Tool("Down", () => Shift(1));
        Fill(-1);
        if (note.Length > 0) form.Note(note);
        return form.Add(Form.Card(list)).Add(tools).OnCommit(() => store(items));
    }
}
