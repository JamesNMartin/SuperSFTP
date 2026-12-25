using SuperSFTP.Core.Config;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SuperSFTP.Core.Files;
using SuperSFTP.Core.Sync;
using SuperSFTP.Core.Transfer;
using SuperSFTP.Main;
using SuperSFTP.Panels;
using SuperSFTP.Ui;

namespace SuperSFTP.Dialogs;

/// <summary>The fields of transfer settings, shared by the copy dialog, presets and preferences.</summary>
public static class CopyOptionsForm
{
    public static Form Fill(Form form, CopyOptions o) => form
        .Group("Transfer mode", f => f
            .Radio("", [(TransferMode.Binary, "Binary (archives, documents, …)"), (TransferMode.Ascii, "Text (plain text, html, scripts, …)"), (TransferMode.Automatic, "Automatic")], () => o.Mode, v => o.Mode = v)
            .Text("Transfer following files in text mode:", () => o.TextMask, v => o.TextMask = v))
        .Group("Upload options", f => f
            .Toggle("Set permissions", () => o.PreservePermissions, v => o.PreservePermissions = v)
            .Text("Permissions (octal):", () => o.Permissions, v => o.Permissions = v.Trim(), out _)
            .Toggle("Add X to directories", () => o.AddExecuteToDirectories, v => o.AddExecuteToDirectories = v)
            .Toggle("Ignore permission errors", () => o.IgnorePermissionErrors, v => o.IgnorePermissionErrors = v)
            .Toggle("Clear 'Archive' attribute", () => o.ClearArchive, v => o.ClearArchive = v)
            .Toggle("Remove BOM from text files", () => o.RemoveBom, v => o.RemoveBom = v)
            .Toggle("Remove EOF mark (Ctrl+Z) from text files", () => o.RemoveCtrlZ, v => o.RemoveCtrlZ = v))
        .Group("Common options", f => f
            .Toggle("Preserve timestamp", () => o.PreserveTime, v => o.PreserveTime = v)
            .Toggle("Including directories", () => o.PreserveDirectoryTime, v => o.PreserveDirectoryTime = v)
            .Toggle("Preserve read-only (downloads)", () => o.PreserveReadOnly, v => o.PreserveReadOnly = v)
            .Toggle("Calculate total size", () => o.CalculateSize, v => o.CalculateSize = v)
            .Number("Speed limit (KB/s, 0 = none):", () => o.SpeedLimit, v => o.SpeedLimit = (int)v, 0, 10_000_000))
        .Group("File name modification", f => f
            .Choice("Names:", [(NameCase.NoChange, "No change"), (NameCase.Upper, "Upper case"), (NameCase.Lower, "Lower case"), (NameCase.FirstUpper, "First upper case")], () => o.NameCase, v => o.NameCase = v)
            .Toggle("Replace characters that Windows does not allow", () => o.ReplaceInvalidCharacters, v => o.ReplaceInvalidCharacters = v))
        .Group("Other", f => f
            .Text("File mask:", () => o.FileMask, v => o.FileMask = v.Trim(), out _, "*.txt | temp/")
            .Add(MaskDialog.MaskHelp())
            .Toggle("New and updated files only", () => o.NewerOnly, v => o.NewerOnly = v)
            .Toggle("Exclude hidden files", () => o.ExcludeHidden, v => o.ExcludeHidden = v)
            .Toggle("Exclude empty directories", () => o.ExcludeEmptyDirectories, v => o.ExcludeEmptyDirectories = v))
        .Check(() => !FileMask.TryParse(o.FileMask, out _, out var e) ? e : null)
        .OnCommit(() =>
        {
            if (!FileMask.TryParse(o.FileMask, out _, out var error)) throw new FormatException(error);
            if (!Permissions.TryParse(o.Permissions, out _)) throw new FormatException(L.F($"'{o.Permissions}' is not a valid octal permission."));
        });

    /// <summary>Edits a copy; returns null when cancelled.</summary>
    public static async Task<CopyOptions?> EditAsync(Window owner, CopyOptions options, string title = "Transfer settings")
    {
        var copy = options with { };
        var form = Fill(new Form(), copy);
        var dialog = new DialogWindow(owner, title) { Size = (600, 760) }.WithButtons();
        dialog.Body = form.Scroll();
        dialog.Validate = () => { try { return form.Commit(); } catch (FormatException e) { return e.Message; } };
        return await dialog.ShowAsync() ? copy : null;
    }
}

public sealed partial class CopyDialog : DialogWindow
{
    public string Directory { get; private set; }
    public CopyOptions Options { get; private set; }
    public bool Background { get; private set; }

    public CopyDialog(MainWindow owner, FilePanel source, IReadOnlyList<FileItem> items, bool toLocal, string directory, CopyOptions options, bool move, bool canQueue, bool queue, bool canSkip = true)
        : base(owner, source.IsLocal == toLocal ? move ? "Move" : "Copy" : toLocal ? move ? "Download and delete original" : "Download" : move ? "Upload and delete original" : "Upload")
    {
        HelpTopic = "transfers";
        Size = (580, 0);
        (Directory, Options, Background) = (directory, options, queue);
        var what = items.Count == 1 ? $"'{items[0].Name}'" : L.F($"{items.Count} files and directories");
        var separator = toLocal ? "\\" : "/";
        var target = new TextBox { Header = source.IsLocal == toLocal ? move ? L.F($"Move {what} to directory:") : L.F($"Copy {what} to directory:") : toLocal ? L.F($"Download {what} to local directory:") : L.F($"Upload {what} to remote directory:"), Text = directory.TrimEnd('\\', '/') + separator + (NameMask.IsEffective(options.NameMask) ? options.NameMask : "*.*"), IsSpellCheckEnabled = false };
        var body = new StackPanel { Spacing = 12 };
        body.Children.Add(target);
        if (toLocal)
        {
            var browse = new Button { Content = L.T("Browse…") };
            browse.Click += async (_, _) => { if (await Pick.FolderAsync(this) is { } p) target.Text = p.TrimEnd('\\') + "\\*.*"; };
            body.Children.Add(browse);
        }
        var summary = new TextBlock { Text = options.Describe(), TextWrapping = TextWrapping.Wrap, FontSize = 12, Opacity = 0.8 };
        var presets = new ComboBox { Width = 230 };
        presets.Items.Add(L.T("Current settings"));
        foreach (var p in App.Config.Settings.Presets) presets.Items.Add(p.Name);
        presets.SelectedIndex = Math.Max(0, App.Config.Settings.Presets.FindIndex(p => p.Name == App.Config.Settings.SelectedPreset) + 1);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(presets, L.T("Transfer settings preset"));
        presets.SelectionChanged += (_, _) => { Options = presets.SelectedIndex > 0 ? App.Config.Settings.Presets[presets.SelectedIndex - 1].Options with { } : options; summary.Text = Options.Describe(); };
        var edit = new Button { Content = L.T("Transfer settings…") };
        edit.Click += async (_, _) => { if (await CopyOptionsForm.EditAsync(this, Options) is { } o) { Options = o; summary.Text = o.Describe(); } };
        var line = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        line.Children.Add(presets);
        line.Children.Add(edit);
        body.Children.Add(new StackPanel { Spacing = 6, Children = { new TextBlock { Text = L.T("Transfer settings") }, line, summary } });
        var background = new CheckBox { Content = L.T("Transfer in background (add to transfer queue)"), IsChecked = queue, Visibility = canQueue ? Visibility.Visible : Visibility.Collapsed };
        var never = new CheckBox { Content = L.T("Do not show this dialog box again"), Visibility = canSkip ? Visibility.Visible : Visibility.Collapsed };
        body.Children.Add(background);
        body.Children.Add(never);
        Body = body;
        FocusFirst = target;
        WithButtons(source.IsLocal == toLocal ? move ? "Move" : "Copy" : toLocal ? "Download" : "Upload");
        Validate = () =>
        {
            var text = target.Text.Trim();
            var cut = toLocal ? text.LastIndexOfAny(['\\', '/']) : text.LastIndexOf('/');
            var (folder, mask) = (cut < 0 ? directory : text[..(cut + 1)], text[(cut + 1)..]);
            if (mask is "." or "..") (folder, mask) = (text, "*.*");
            // "C:\target" without a trailing separator and an existing folder means the folder, not a new name.
            if (toLocal && mask.Length > 0 && !mask.Contains('*') && System.IO.Directory.Exists(text)) (folder, mask) = (text, "*.*");
            if (items.Count > 1 && mask.Length > 0 && !FileMask.IsMask(mask)) return L.F($"To transfer several files, end the target with '{separator}' or an operation mask such as '*.*'.");
            Directory = folder;
            Options = Options with { NameMask = mask.Length == 0 ? "*.*" : mask };
            Background = background.IsChecked == true;
            if (never.IsChecked == true) { App.Config.Settings.ConfirmTransferring = false; App.Config.SaveSettings(); }
            return null;
        };
    }
}

public sealed partial class SynchronizeDialog : DialogWindow
{
    public string LocalDirectory { get; private set; } = "";
    public string RemoteDirectory { get; private set; } = "";
    public SyncOptions Options { get; private set; } = new();
    public CopyOptions Copy { get; private set; }
    public bool Preview { get; private set; }
    public bool SelectedOnly { get; private set; }

    public SynchronizeDialog(MainWindow owner, string left, string right, bool bothLocal, CopyOptions copy) : base(owner, "Synchronize")
    {
        HelpTopic = "synchronize";
        Size = (600, 0);
        Copy = copy;
        var d = App.Config.Settings.Synchronize;
        ToggleBox delete = null!, existing = null!, byTime = null!, bySize = null!, byChecksum = null!;
        RadioButtons direction = null!, mode = null!;
        var form = new Form()
            .PathBox(bothLocal ? "Left directory:" : "Local directory:", () => left, v => LocalDirectory = v, this, true)
            .Text(bothLocal ? "Right directory:" : "Remote directory:", () => right, v => RemoteDirectory = v.Trim())
            .Group("Direction/Target directory", f => f.Radio("", [(SyncDirection.Both, "Both"), (SyncDirection.Remote, bothLocal ? "Right" : "Remote"), (SyncDirection.Local, bothLocal ? "Left" : "Local")], () => d.Direction, v => d.Direction = v, out direction))
            .Group("Mode", f => f.Radio("", [(SyncMode.Files, "Synchronize files"), (SyncMode.Mirror, "Mirror files (also replace newer ones)"), (SyncMode.Timestamps, "Synchronize timestamps")], () => d.Mode, v => d.Mode = v, out mode))
            .Group("Synchronize options", f => f
                .Toggle("Delete files", () => d.Delete, v => d.Delete = v, out delete)
                .Toggle("Existing files only", () => d.ExistingOnly, v => d.ExistingOnly = v, out existing)
                .Toggle("Selected files only", () => d.SelectedOnly, v => d.SelectedOnly = v)
                .Toggle("Preview changes", () => d.Preview, v => d.Preview = v))
            .Group("Comparison criteria", f => f
                .Toggle("Modification time", () => d.ByTime, v => d.ByTime = v, out byTime)
                .Toggle("File size", () => d.BySize, v => d.BySize = v, out bySize)
                .Toggle("Checksum (slow)", () => d.ByChecksum, v => d.ByChecksum = v, out byChecksum));
        SyncMode Mode() => (SyncMode)Math.Max(0, mode.SelectedIndex);
        bool Both() => direction.SelectedIndex == 0;
        form.When(() => !Both() && Mode() != SyncMode.Timestamps, delete).When(() => Mode() != SyncMode.Timestamps, existing).When(() => Mode() == SyncMode.Files, byTime).When(() => !Both(), bySize);
        Body = form.Scroll();
        AddButton("Transfer settings…", async () => { if (await CopyOptionsForm.EditAsync(this, Copy) is { } o) Copy = o; }, left: true);
        WithButtons();
        Validate = () =>
        {
            if (form.Commit() is { } problem) return problem;
            if (!System.IO.Directory.Exists(LocalDirectory)) return L.F($"Directory '{LocalDirectory}' does not exist.");
            if (bothLocal && !System.IO.Directory.Exists(RemoteDirectory)) return L.F($"Directory '{RemoteDirectory}' does not exist.");
            if (d.Direction == SyncDirection.Both && d.Mode == SyncMode.Mirror) return "Mirroring needs one target. Choose a direction.";
            (Preview, SelectedOnly) = (d.Preview, d.SelectedOnly);
            Options = new()
            {
                Direction = d.Direction, Mode = d.Mode, Delete = d.Delete && d.Direction != SyncDirection.Both && d.Mode != SyncMode.Timestamps, ExistingOnly = d.ExistingOnly || d.Mode == SyncMode.Timestamps,
                ByTime = d.ByTime || d.Mode != SyncMode.Files, BySize = d.BySize && d.Direction != SyncDirection.Both, ByChecksum = d.ByChecksum,
            };
            return !Options.ByTime && !Options.BySize && !Options.ByChecksum && Options is { ExistingOnly: true } ? "With no criteria and existing files only, there is nothing to do." : null;
        };
    }
}

/// <summary>The proposed changes, to check, reverse and confirm.</summary>
public sealed partial class ChecklistWindow : DialogWindow
{
    public bool CompareAgain { get; private set; }
    private sealed record Line(SyncItem Item, Grid View, CheckBox Box, TextBlock Action);

    public ChecklistWindow(MainWindow owner, List<SyncItem> items, bool bothLocal) : base(owner, "Synchronization checklist")
    {
        HelpTopic = "synchronize";
        Size = (1100, 640);
        Resizable = true;
        var summary = new TextBlock { VerticalAlignment = VerticalAlignment.Center };
        var list = new ListView { SelectionMode = ListViewSelectionMode.Extended, ItemContainerStyle = (Style)Application.Current.Resources["DenseItem"], ItemTemplate = (DataTemplate)Application.Current.Resources["RowHost"] };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(list, L.T("Changes"));
        static Grid Row(double height = 32)
        {
            var g = new Grid { ColumnSpacing = 8, Height = height, Padding = new Thickness(12, 0, 12, 0) };
            foreach (var w in new[] { 26.0, 180, 200, 80, 140, 54, 200, 80, 140 }) g.ColumnDefinitions.Add(new() { Width = w is 180 or 200 ? new GridLength(w, GridUnitType.Star) : new GridLength(w) });
            return g;
        }
        static TextBlock Cell(Grid g, int column, string text, TextAlignment align = TextAlignment.Left)
        {
            var t = new TextBlock { Text = text, FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center, TextAlignment = align };
            Grid.SetColumn(t, column);
            g.Children.Add(t);
            return t;
        }
        static (string Text, int Color) Symbol(SyncItem i) => i.Action switch
        {
            SyncAction.UploadNew => ("+ →", 0x5DBB46), SyncAction.UploadUpdate => ("→", 0x3FA9F5), SyncAction.DownloadNew => ("← +", 0x5DBB46), SyncAction.DownloadUpdate => ("←", 0x3FA9F5),
            SyncAction.DeleteRemote => ("× →", 0xE5534B), SyncAction.DeleteLocal => ("← ×", 0xE5534B), _ => ("=", 0x888888),
        };
        void Count()
        {
            var (selected, up, down, deletions) = (items.Count(i => i.Checked), items.Count(i => i.Checked && i.IsUpload), items.Count(i => i.Checked && i.IsDownload), items.Count(i => i.Checked && i.IsDelete));
            var size = ColumnLayout.ShortSize(items.Where(i => i.Checked).Sum(i => i.Size));
            summary.Text = bothLocal ? L.F($"{selected} of {items.Count} changes selected: {up} to the right, {down} to the left, {deletions} deletions, {size}") : L.F($"{selected} of {items.Count} changes selected: {up} uploads, {down} downloads, {deletions} deletions, {size}");
        }
        static string Time(DateTime? t) => t?.ToLocalTime().ToString("G", System.Globalization.CultureInfo.CurrentCulture) ?? "";
        void Paint(Line l) { var (text, color) = Symbol(l.Item); l.Action.Text = text; l.Action.Foreground = new Microsoft.UI.Xaml.Media.SolidColorBrush(Colors.FromRgb(color)); }

        var header = Row(32);
        foreach (var (c, t) in new[] { (1, "Name"), (2, bothLocal ? "Left directory" : "Local directory"), (3, "Size"), (4, "Changed"), (6, bothLocal ? "Right directory" : "Remote directory"), (7, "Size"), (8, "Changed") }) Cell(header, c, L.T(t), c is 3 or 7 ? TextAlignment.Right : TextAlignment.Left).FontWeight = Microsoft.UI.Text.FontWeights.SemiBold;
        // Rows are made as they scroll into view: a first synchronization can list a hundred thousand files.
        var lines = new Dictionary<SyncItem, Line>();
        list.ContainerContentChanging += (_, e) =>
        {
            e.Handled = true;
            if (e.InRecycleQueue || e.Item is not SyncItem item || e.ItemContainer.ContentTemplateRoot is not Border host) return;
            var g = Row();
            var box = new CheckBox { IsChecked = item.Checked, MinWidth = 0, MinHeight = 0, Padding = new Thickness(0) };
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(box, item.Name);
            box.Click += (_, _) => { item.Checked = box.IsChecked == true; Count(); };
            g.Children.Add(box);
            Cell(g, 1, item.Name + (item.IsDirectory ? "/" : ""));
            if (item.Local != null || item.Action == SyncAction.DownloadNew) Cell(g, 2, item.LocalDirectory);
            if (item.Local is { } l) { Cell(g, 3, l.IsDirectory ? "" : ColumnLayout.FormatSize(l.Size), TextAlignment.Right); Cell(g, 4, Time(l.Modified)); }
            if (item.Remote != null || item.Action == SyncAction.UploadNew) Cell(g, 6, item.RemoteDirectory);
            if (item.Remote is { } r) { Cell(g, 7, r.IsDirectory ? "" : ColumnLayout.FormatSize(r.Size), TextAlignment.Right); Cell(g, 8, Time(r.Modified)); }
            var line = lines[item] = new(item, g, box, Cell(g, 5, "", TextAlignment.Center));
            Paint(line);
            host.Child = g;
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(e.ItemContainer, item.Name);
        };
        list.ItemsSource = items;
        void Update() { foreach (var l in lines.Values) { l.Box.IsChecked = l.Item.Checked; Paint(l); } Count(); }
        IEnumerable<SyncItem> Selected() => list.SelectedItems.Count > 0 ? list.SelectedItems.Cast<SyncItem>() : items;
        void Tool(string text, Action action) => AddButton(text, () => { action(); Update(); }, left: true);
        Tool("Check", () => { foreach (var i in Selected()) i.Checked = true; });
        Tool("Uncheck", () => { foreach (var i in Selected()) i.Checked = false; });
        Tool("Reverse", () => { foreach (var i in list.SelectedItems.Cast<SyncItem>()) i.Reverse(); });
        Tool("Uncheck deletions", () => { foreach (var i in items.Where(i => i.IsDelete)) i.Checked = false; });
        AddButton("Compare again", () => { CompareAgain = true; Finish(false); }, left: true);
        var body = new Grid { RowSpacing = 6 };
        foreach (var (e, star) in new (FrameworkElement, bool)[] { (header, false), (list, true), (summary, false) }) { body.RowDefinitions.Add(new() { Height = star ? new GridLength(1, GridUnitType.Star) : GridLength.Auto }); Grid.SetRow(e, body.RowDefinitions.Count - 1); body.Children.Add(e); }
        Body = body;
        Count();
        WithButtons();
        Validate = () => items.Any(i => i.Checked) ? null : "No change is selected.";
    }
}

/// <summary>Watches the local directory and mirrors changes to the server.</summary>
public sealed partial class KeepUpToDateWindow : DialogWindow
{
    private readonly Func<Task> _start;
    public Task StartAsync() => _start();

    public KeepUpToDateWindow(MainWindow owner, Core.Session session, string left, string right, CopyOptions copy) : base(owner, "Keep remote directory up to date")
    {
        HelpTopic = "synchronize";
        Modal = false;
        Size = (640, 600);
        Resizable = true;
        var d = App.Config.Settings.Synchronize;
        var (local, remote) = (left, right);
        var form = new Form().PathBox("Watch local directory:", () => left, v => local = v, this, true).Text("Reflect changes in:", () => right, v => remote = v.Trim())
            .Toggle("Delete files", () => d.KeepDelete, v => d.KeepDelete = v).Toggle("Include subdirectories", () => d.KeepRecurse, v => d.KeepRecurse = v).Toggle("Synchronize first, before watching", () => d.KeepSynchronizeFirst, v => d.KeepSynchronizeFirst = v);
        var log = new ListView { SelectionMode = ListViewSelectionMode.None, ItemContainerStyle = (Style)Application.Current.Resources["DenseItem"] };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(log, L.T("Log"));
        void Write(string text) => DispatcherQueue.TryEnqueue(() => { log.Items.Add(new TextBlock { Text = $"{DateTime.Now:HH:mm:ss}  {text}", FontSize = 12, TextWrapping = TextWrapping.Wrap }); if (log.Items.Count > 1000) log.Items.RemoveAt(0); log.ScrollIntoView(log.Items[^1]); });
        var body = new Grid { RowSpacing = 10 };
        body.RowDefinitions.Add(new() { Height = GridLength.Auto });
        body.RowDefinitions.Add(new() { Height = new GridLength(1, GridUnitType.Star) });
        var fields = new UserControl { Content = form.View };
        body.Children.Add(fields);
        Grid.SetRow(log, 1);
        body.Children.Add(log);
        Body = body;
        CancellationTokenSource? cancel = null;
        Button start = null!;
        AddButton("Transfer settings…", async () => { if (await CopyOptionsForm.EditAsync(this, copy) is { } o) copy = o; }, left: true);
        start = AddButton("Start", async () => await _start!(), isDefault: true);
        AddButton("Close", () => Finish(false));
        Closed += (_, _) => cancel?.Cancel();
        _start = async () =>
        {
            if (cancel != null) { cancel.Cancel(); return; }
            if (form.Commit() is { } problem) { await Messages.ErrorAsync(this, problem); return; }
            if (!System.IO.Directory.Exists(local)) { await Messages.ErrorAsync(this, L.F($"Directory '{local}' does not exist.")); return; }
            App.Config.SaveSettings();
            cancel = new();
            var ct = cancel.Token;
            start.Content = L.T("Stop");
            fields.IsEnabled = false;
            var target = session.ResolvePath(remote, right);
            var transferred = 0;
            async Task Sync(string folder, bool recurse, CancellationToken token)
            {
                var (from, to) = (folder.Length == 0 ? local : Path.Combine(local, folder), RemotePath.Combine(target, folder.Replace('\\', '/')));
                var sync = new Synchronizer(Core.FileSystems.LocalFileSystem.Instance, session.FileSystem, new() { Direction = SyncDirection.Remote, Delete = d.KeepDelete, Recurse = recurse && d.KeepRecurse }, copy);
                if (await session.FileSystem.StatAsync(to, token).ConfigureAwait(false) == null) await session.FileSystem.CreateDirectoryAsync(to, token).ConfigureAwait(false);
                var items = await sync.CompareAsync(from, to, token).ConfigureAwait(false);
                var answers = new AutomaticAnswers(OverwriteAnswer.Yes, ErrorAnswer.Skip);
                await sync.ApplyAsync(items, answers, (f, t, root, o) =>
                {
                    var engine = owner.CreateEngine(session, f, t, root, o, answers, confirm: false);
                    engine.FileTransferred += x => { if (x.Error != null) Write($"{x.Source}: {x.Error}"); };
                    return engine;
                }, session.DeleteRecycleBin, false, new TransferProgress(), token, i => { transferred++; Write($"{(i.IsDelete ? L.T("Deleted") : L.T("Uploaded"))} {RemotePath.Combine(i.RemoteDirectory, i.Name)}"); }).ConfigureAwait(false);
                session.Invalidate(to);
            }
            try
            {
                using var watcher = new DirectoryWatcher(local, d.KeepRecurse);
                if (d.KeepSynchronizeFirst) { Write("Synchronizing…"); await Task.Run(() => Sync("", true, ct)); }
                Write(L.F($"Watching {local}"));
                await Task.Run(() => watcher.RunAsync(Sync, e => Write(e.Message), ct));
            }
            catch (OperationCanceledException) { Write(L.F($"Stopped. {transferred} change(s) were reflected.")); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Write(L.F($"Stopped: {e.Message}")); }
            cancel = null;
            try { start.Content = L.T("Start"); fields.IsEnabled = true; }
            catch (System.Runtime.InteropServices.COMException) { } // the window is gone
        };
    }
}
