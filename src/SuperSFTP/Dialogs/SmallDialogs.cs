using System.Globalization;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SuperSFTP.Core;
using SuperSFTP.Core.Config;
using SuperSFTP.Core.Files;
using SuperSFTP.Core.FileSystems;
using SuperSFTP.Core.Scripting;
using SuperSFTP.Core.Transfer;
using SuperSFTP.Main;
using SuperSFTP.Panels;
using SuperSFTP.Ui;

namespace SuperSFTP.Dialogs;

/// <summary>Read-only text that can be selected and copied.</summary>
public partial class TextWindow : DialogWindow
{
    protected TextBox Text { get; } = new() { IsReadOnly = true, AcceptsReturn = true, FontFamily = new("Consolas"), FontSize = 12, TextWrapping = TextWrapping.NoWrap, IsSpellCheckEnabled = false };

    public TextWindow(Window owner, string title, string text) : base(owner, title)
    {
        Size = (760, 500);
        Resizable = true;
        ScrollViewer.SetVerticalScrollBarVisibility(Text, ScrollBarVisibility.Auto);
        ScrollViewer.SetHorizontalScrollBarVisibility(Text, ScrollBarVisibility.Auto);
        Text.Text = text;
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(Text, L.T(title));
        Body = Text;
        AddButton("Copy", () => { var p = new Windows.ApplicationModel.DataTransfer.DataPackage(); p.SetText(Text.Text); Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(p); }, left: true);
        AddButton("Close", () => Finish(true), isDefault: true);
    }
}

/// <summary>The session's log, updated while it is open.</summary>
public sealed partial class LogWindow : TextWindow
{
    public LogWindow(Window owner, Session session) : base(owner, L.F($"Log – {session.Data.DisplayName}"), string.Join('\n', session.Log.Lines))
    {
        HelpTopic = "problems";
        Modal = false;
        void Added(string line) => DispatcherQueue.TryEnqueue(() => { Text.Text += "\n" + line; Text.Select(Text.Text.Length, 0); });
        session.Log.LineAdded += Added;
        Closed += (_, _) => session.Log.LineAdded -= Added;
    }
}

/// <summary>Shown while a session connects.</summary>
public sealed partial class ConnectWindow : DialogWindow
{
    public ConnectWindow(Window owner, Session session, CancellationTokenSource cancel) : base(owner, session.Data.DisplayName)
    {
        HelpTopic = "sites";
        Size = (520, 260);
        var log = new TextBlock { FontSize = 12, TextWrapping = TextWrapping.Wrap };
        var body = new Grid { RowSpacing = 8 };
        body.RowDefinitions.Add(new() { Height = GridLength.Auto });
        body.RowDefinitions.Add(new() { Height = new GridLength(1, GridUnitType.Star) });
        body.Children.Add(new ProgressBar { IsIndeterminate = true });
        var scroll = new ScrollViewer { Content = log };
        Grid.SetRow(scroll, 1);
        body.Children.Add(scroll);
        Body = body;
        AddButton("Cancel", () => Finish(false));
        void Added(string line) => DispatcherQueue.TryEnqueue(() => { if (line.Length > 26) log.Text += line[26..] + "\n"; scroll.UpdateLayout(); scroll.ChangeView(null, scroll.ScrollableHeight, null, true); });
        session.Log.LineAdded += Added;
        Closed += (_, _) => { session.Log.LineAdded -= Added; if (!_finished) cancel.Cancel(); };
    }

    private bool _finished;
    protected override bool CanClose(bool accepted) { _finished = accepted; return true; }
}

/// <summary>Progress of one foreground operation, polled five times a second.</summary>
public sealed partial class ProgressWindow : DialogWindow
{
    private static readonly List<ProgressWindow> Open_ = [];
    /// <summary>The front-most progress window, to own questions that come up meanwhile.</summary>
    public static ProgressWindow? Active => Open_.LastOrDefault();
    private readonly CancellationTokenSource _cancel;
    private bool _finished;
    public OnceDone WhenDone { get; private set; }
    /// <summary>The user wants the queue to go on with the operation, which this window has then cancelled.</summary>
    public bool ToBackground { get; private set; }

    public ProgressWindow(Window owner, TransferProgress progress, TransferControl? control, CancellationTokenSource cancel, bool canQueue = false) : base(owner, progress.Operation)
    {
        HelpTopic = "transfers";
        Size = (520, 0);
        IsProgress = true;
        _cancel = cancel;
        var file = new TextBlock { TextTrimming = TextTrimming.CharacterEllipsis };
        var target = new TextBlock { TextTrimming = TextTrimming.CharacterEllipsis, FontSize = 12, Opacity = 0.75, Text = " " };
        var fileBar = new ProgressBar { Maximum = 1 };
        var totalBar = new ProgressBar { Maximum = 1, IsIndeterminate = true };
        var times = new TextBlock { FontSize = 12, Text = " " };
        var amounts = new TextBlock { FontSize = 12, Text = " " };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(fileBar, L.T("File progress"));
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(totalBar, L.T("Total progress"));
        var body = new StackPanel { Spacing = 8 };
        foreach (var e in new UIElement[] { file, target, fileBar, totalBar, times, amounts }) body.Children.Add(e);

        if (control != null)
        {
            var speed = new ComboBox { IsEditable = true, Width = 130, Header = L.T("Speed limit (KB/s)") };
            foreach (var s in new[] { "Unlimited", "8192", "4096", "2048", "1024", "512", "256", "128", "64", "32" }) speed.Items.Add(L.T(s));
            speed.Text = control.SpeedLimit > 0 ? (control.SpeedLimit / 1024).ToString(CultureInfo.InvariantCulture) : L.T("Unlimited");
            speed.SelectedIndex = control.SpeedLimit > 0 ? -1 : 0;
            void SetSpeed(string? text) => control.SpeedLimit = long.TryParse(text, out var kb) && kb > 0 ? kb * 1024 : 0;
            speed.SelectionChanged += (_, _) => SetSpeed(speed.SelectedItem as string);
            speed.TextSubmitted += (_, e) => SetSpeed(e.Text);
            var once = new ComboBox { Width = 190, Header = L.T("Once done") };
            foreach (var s in new[] { "Stay idle", "Disconnect session", "Sleep computer", "Shut down computer" }) once.Items.Add(L.T(s));
            once.SelectedIndex = 0;
            once.SelectionChanged += (_, _) => WhenDone = (OnceDone)once.SelectedIndex;
            var line = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12 };
            line.Children.Add(speed);
            line.Children.Add(once);
            body.Children.Add(line);
            Button? pause = null;
            pause = AddButton("Pause", () => { if (control.IsPaused) control.Resume(); else control.Pause(); pause!.Content = control.IsPaused ? "Resume" : "Pause"; }, left: true);
            if (canQueue) AddButton("Move to background", () => { ToBackground = true; Finish(false); }, left: true);
        }
        Body = body;
        AddButton("Cancel", () => Finish(false));

        var timer = DispatcherQueue.CreateTimer();
        timer.Interval = TimeSpan.FromMilliseconds(200);
        void Update()
        {
            Title = totalBar.IsIndeterminate ? progress.Operation : $"{progress.TotalFraction:P0} {progress.Operation}";
            file.Text = progress.CurrentFile;
            target.Text = progress.Target.Length > 0 ? L.F($"To: {progress.Target}") : " ";
            fileBar.Visibility = progress.FileSize > 0 ? Visibility.Visible : Visibility.Collapsed;
            fileBar.Value = progress.FileFraction;
            totalBar.IsIndeterminate = !progress.TotalKnown && progress.FilesTotal <= 1;
            totalBar.Value = progress.TotalFraction;
            static string Span(TimeSpan t) => t.ToString(@"h\:mm\:ss", CultureInfo.InvariantCulture);
            times.Text = L.F($"Elapsed: {Span(progress.Elapsed)}{(progress.Remaining is { } left ? L.F($"     Left: {Span(left)}") : "")}{(progress.FilesTotal > 0 ? L.F($"     Files: {progress.FilesDone} of {progress.FilesTotal}") : "")}");
            amounts.Text = progress.DoneBytes == 0 ? " " : progress.TotalKnown ? L.F($"Transferred: {ColumnLayout.ShortSize(progress.DoneBytes)} of {ColumnLayout.ShortSize(progress.TotalBytes)}     Speed: {ColumnLayout.ShortSize(progress.BytesPerSecond)}/s") : L.F($"Transferred: {ColumnLayout.ShortSize(progress.DoneBytes)}     Speed: {ColumnLayout.ShortSize(progress.BytesPerSecond)}/s");
        }
        timer.Tick += (_, _) => Update();
        timer.Start();
        Update();
        Open_.Add(this);
        Closed += (_, _) => { timer.Stop(); Open_.Remove(this); if (!_finished) { cancel.Cancel(); control?.Resume(); } };
    }

    protected override bool CanClose(bool accepted) { _finished = accepted; return true; }
}

public sealed partial class OverwriteDialog : DialogWindow
{
    public OverwriteReply Reply { get; private set; } = new(OverwriteAnswer.Cancel);

    public OverwriteDialog(Window owner, OverwriteQuestion q) : base(owner, L.F($"Overwrite '{q.Target.Name}'?"))
    {
        HelpTopic = "transfers";
        Size = (700, 0);
        static string Describe(FileItem i) => L.F($"{i.Size.ToString("N0", CultureInfo.CurrentCulture)} bytes, {i.Modified?.ToLocalTime().ToString("G", CultureInfo.CurrentCulture) ?? L.T("unknown time")}");
        var body = new StackPanel { Spacing = 12 };
        body.Children.Add(new TextBlock { Text = q.Target.FullPath, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true, Opacity = 0.75 });
        body.Children.Add(new TextBlock { Text = L.F($"New:\t{Describe(q.Source)}\nExisting:\t{Describe(q.Target)}") });
        Body = body;
        void Answer(string text, OverwriteAnswer answer, bool isDefault = false) => AddButton(text, () => { Reply = new(answer); Finish(true); }, isDefault: isDefault);
        Answer("Yes", OverwriteAnswer.Yes, true);
        Answer("Yes to all", OverwriteAnswer.YesToAll);
        Answer("No", OverwriteAnswer.No);
        Answer("No to all", OverwriteAnswer.NoToAll);
        var menu = new MenuFlyout();
        void Item(string text, Func<Task<OverwriteReply?>> reply) { var i = new MenuFlyoutItem { Text = L.T(text) }; i.Click += async (_, _) => { if (await reply() is { } r) { Reply = r; Finish(true); } }; menu.Items.Add(i); }
        Item("Rename…", async () => await Messages.InputAsync(this, "Rename", "New name:", q.Source.Name) is { } n ? new(OverwriteAnswer.Rename, n) : null);
        Item("Newer only", () => Task.FromResult<OverwriteReply?>(new(OverwriteAnswer.NewerOnly)));
        if (q.CanResume) Item("Resume", () => Task.FromResult<OverwriteReply?>(new(OverwriteAnswer.Resume)));
        if (q.CanAppend) Item("Append", () => Task.FromResult<OverwriteReply?>(new(OverwriteAnswer.Append)));
        AddMenu("More", menu);
        AddButton("Cancel", () => Finish(false));
    }
}

/// <summary>Asks for a file mask, with help on its syntax.</summary>
public static class MaskDialog
{
    public sealed record Choice(string Mask, bool Directories);

    public static async Task<Choice?> ShowAsync(Window owner, string title, string label, string mask, bool directories = false, bool allowEmpty = false)
    {
        var dialog = new DialogWindow(owner, title) { Size = (520, 0) }.WithButtons();
        var body = new StackPanel { Spacing = 10 };
        var box = new TextBox { Header = L.T(label), Text = mask, IsSpellCheckEnabled = false };
        var apply = new CheckBox { Content = L.T("Apply to directories"), IsChecked = false, Visibility = directories ? Visibility.Visible : Visibility.Collapsed };
        body.Children.Add(box);
        body.Children.Add(apply);
        body.Children.Add(MaskHelp());
        dialog.Body = body;
        dialog.FocusFirst = box;
        dialog.Validate = () => box.Text.Trim().Length == 0 && !allowEmpty ? "Enter a mask." : FileMask.TryParse(box.Text, out _, out var error) ? null : error;
        if (allowEmpty) dialog.AddButton("Clear", () => { box.Text = ""; dialog.Accept(); }, left: true);
        return await dialog.ShowAsync() ? new(box.Text.Trim(), apply.IsChecked == true) : null;
    }

    public static Expander MaskHelp() => new()
    {
        Header = L.T("Mask syntax"), HorizontalAlignment = HorizontalAlignment.Stretch,
        Content = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap, FontSize = 12, IsTextSelectionEnabled = true,
            Text = L.T("*.txt; *.htm\tseveral masks\n*.html | index.*\tinclude | exclude\n*/ or | */\tdirectories, or everything but directories\n*/public/*.php\tfiles in a directory of that name\n? [a-z]\tone character\n*.zip>1G\tlarger than; also <, >=, <= with K, M, G\n*<2024-01-15\tolder than a date; >=7D for the last week"),
        },
    };
}

public sealed partial class NewDirectoryDialog : DialogWindow
{
    public string DirectoryName { get; private set; } = "";
    public Permissions? Permissions { get; private set; }

    public NewDirectoryDialog(Window owner, FilePanel panel) : base(owner, "Create directory")
    {
        Size = (460, 0);
        var name = new TextBox { Header = L.T("New directory name:"), Text = L.T("New directory"), IsSpellCheckEnabled = false };
        var body = new StackPanel { Spacing = 10 };
        body.Children.Add(name);
        PermissionsEditor? editor = null;
        CheckBox? set = null;
        if (!panel.IsLocal && panel.Fs.Capabilities.HasFlag(Capability.Permissions))
        {
            editor = new PermissionsEditor(new(0x1ED), 0) { IsEnabled = false };
            set = new CheckBox { Content = L.T("Set permissions") };
            set.Checked += (_, _) => editor.IsEnabled = true;
            set.Unchecked += (_, _) => editor.IsEnabled = false;
            body.Children.Add(set);
            body.Children.Add(editor);
        }
        Body = body;
        FocusFirst = name;
        WithButtons();
        Validate = () =>
        {
            DirectoryName = name.Text.Trim();
            Permissions = set?.IsChecked == true ? editor!.Value : null;
            return DirectoryName.Length == 0 ? "Enter a name." : null;
        };
    }
}

public sealed partial class LinkDialog : DialogWindow
{
    public string LinkName { get; private set; } = "";
    public string Target { get; private set; } = "";
    public bool Symbolic { get; private set; } = true;

    public LinkDialog(Window owner, FilePanel panel, FileItem? existing) : base(owner, existing == null ? "Create link" : "Edit link")
    {
        Size = (480, 0);
        var form = new Form().Text("Link file:", () => existing?.Name ?? "", v => LinkName = v.Trim(), out var name).Text("Point link to:", () => existing?.LinkTarget ?? panel.Selection.FirstOrDefault()?.Name ?? "", v => Target = v.Trim(), out var target)
            .Toggle("Symbolic link", () => true, v => Symbolic = v, out var symbolic);
        symbolic.IsEnabled = panel.Fs.Capabilities.HasFlag(Capability.HardLinks) && existing == null;
        name.IsEnabled = existing == null;
        Body = form.View;
        FocusFirst = existing == null ? name : target;
        WithButtons();
        Validate = () => name.Text.Trim().Length == 0 || target.Text.Trim().Length == 0 ? "Enter both the link and its target." : form.Commit();
    }
}

/// <summary>Read, write and execute boxes for owner, group and others, tied to an octal field.</summary>
public sealed partial class PermissionsEditor : UserControl
{
    private readonly CheckBox[] _bits = new CheckBox[12];
    private readonly TextBox _octal = new() { Width = 80, MaxLength = 4 };
    private readonly int _undefined;
    private bool _updating;

    /// <param name="undefined">Bits that differ between the files; they stay untouched until clicked.</param>
    public PermissionsEditor(Permissions value, int undefined)
    {
        _undefined = undefined;
        var grid = new Grid { ColumnSpacing = 6, RowSpacing = 0 };
        for (var c = 0; c < 5; c++) grid.ColumnDefinitions.Add(new() { Width = c == 0 ? new GridLength(60) : GridLength.Auto });
        string[] who = ["Owner", "Group", "Others"], what = ["R", "W", "X"], special = ["Set UID", "Set GID", "Sticky bit"];
        for (var r = 0; r < 3; r++)
        {
            grid.RowDefinitions.Add(new());
            var label = new TextBlock { Text = L.T(who[r]), VerticalAlignment = VerticalAlignment.Center };
            Grid.SetRow(label, r);
            grid.Children.Add(label);
            for (var c = 0; c < 4; c++)
            {
                var bit = c < 3 ? 8 - (r * 3 + c) : 11 - r;
                var on = (value.Mode & (1 << bit)) != 0;
                var mixed = (undefined & (1 << bit)) != 0;
                var box = _bits[bit] = new CheckBox { Content = c < 3 ? what[c] : L.T(special[r]), MinWidth = 0, Margin = new Thickness(0, 0, 14, 0), IsThreeState = mixed, IsChecked = mixed ? null : on };
                Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(box, $"{L.T(who[r])} {(c < 3 ? new[] { L.T("read"), L.T("write"), L.T("execute") }[c] : L.T(special[r]))}");
                box.Click += (_, _) => ShowOctal();
                Grid.SetRow(box, r);
                Grid.SetColumn(box, c + 1);
                grid.Children.Add(box);
            }
        }
        var stack = new StackPanel { Spacing = 8 };
        stack.Children.Add(grid);
        var line = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        line.Children.Add(new TextBlock { Text = L.T("Octal:"), Width = 60, VerticalAlignment = VerticalAlignment.Center });
        line.Children.Add(_octal);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(_octal, L.T("Octal"));
        stack.Children.Add(line);
        _octal.TextChanged += (_, _) =>
        {
            if (_updating || !Core.Files.Permissions.TryParse(_octal.Text, out var p)) return;
            for (var b = 0; b < 12; b++) _bits[b].IsChecked = (p.Mode & (1 << b)) != 0;
        };
        Content = stack;
        ShowOctal();
    }

    private void ShowOctal() { _updating = true; _octal.Text = _bits.Any(b => b.IsChecked == null) ? "" : Value.Octal; _updating = false; }

    public Permissions Value => Apply(new(0));

    /// <summary>The chosen bits over a file's own ones where the box is undecided.</summary>
    public Permissions Apply(Permissions current)
    {
        var mode = 0;
        for (var b = 0; b < 12; b++) if (_bits[b].IsChecked ?? (current.Mode & (1 << b)) != 0) mode |= 1 << b;
        return new(mode);
    }

    public string Snapshot => string.Concat(_bits.Select(b => b.IsChecked switch { true => '1', false => '0', _ => '?' }));
    public bool HasMixed => _undefined != 0;
}

public sealed partial class PropertiesDialog : DialogWindow
{
    public Func<FileItem, AttributeChange>? Change { get; private set; }
    public bool Recursive { get; private set; }

    public PropertiesDialog(MainWindow owner, FilePanel panel, IReadOnlyList<FileItem> items) : base(owner, items.Count == 1 ? L.F($"{items[0].Name} – Properties") : L.F($"{items.Count} files – Properties"))
    {
        HelpTopic = "panels";
        Size = (520, 0);
        var fs = panel.Fs;
        var form = new Form();
        void Fact(string label, string value, out TextBlock block)
        {
            var line = new Grid { ColumnSpacing = 10 };
            line.ColumnDefinitions.Add(new() { Width = new GridLength(110) });
            line.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
            line.Children.Add(new TextBlock { Text = L.T(label), Opacity = 0.75 });
            block = new TextBlock { Text = value, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true };
            Grid.SetColumn(block, 1);
            line.Children.Add(block);
            form.Add(line);
        }
        Fact("Location:", panel.Path, out _);
        Fact("Size:", items.Any(i => i.IsDirectory) ? L.T("Not calculated") : L.F($"{items.Sum(i => i.Size):N0} bytes ({ColumnLayout.ShortSize(items.Sum(i => i.Size))})"), out var size);
        if (items.Any(i => i.IsDirectory)) form.Action("Calculate", async () => await owner.GuardAsync(async () =>
        {
            FileOperations.SizeResult? r = null;
            await owner.OperateAsync(new TransferProgress { Operation = "Calculating size" }, null, async ct => r = await FileOperations.CalculateSizeAsync(fs, items, ct), this);
            if (r != null) size.Text = L.F($"{r.Bytes:N0} bytes ({ColumnLayout.ShortSize(r.Bytes)}) in {r.Files} files and {r.Directories} directories");
        }));
        if (items.Count == 1)
        {
            if (items[0].Modified is { } time) Fact("Modified:", time.ToLocalTime().ToString("F", CultureInfo.CurrentCulture), out _);
            if (items[0].LinkTarget is { } link) Fact("Points to:", link, out _);
        }

        // Attributes of local files; those that differ between the files are left out.
        var attributes = new List<(FileAttributes Flag, bool Before, ToggleBox Box)>();
        if (fs.IsLocal)
        {
            var current = items.Select(i => File.GetAttributes(i.FullPath)).ToList();
            foreach (var (flag, text) in new[] { (FileAttributes.ReadOnly, "Read-only"), (FileAttributes.Hidden, "Hidden"), (FileAttributes.Archive, "Archive") })
            {
                if (current.Select(a => a.HasFlag(flag)).Distinct().Count() != 1) continue;
                var on = current[0].HasFlag(flag);
                form.Toggle(text, () => on, _ => { }, out var box);
                attributes.Add((flag, on, box));
            }
            if (items.Count == 1) AddButton("Windows properties…", () => { Finish(false); Native.SHObjectProperties(owner.Handle, 2, items[0].FullPath, null); }, left: true);
        }

        PermissionsEditor? permissions = null;
        TextBox? user = null, group = null;
        ToggleBox? addX = null;
        var before = "";
        string Common(Func<FileItem, string> get) => items.Select(get).Distinct().Count() == 1 ? get(items[0]) : "";
        if (fs.Capabilities.HasFlag(Capability.Owner))
            form.Text("Owner:", () => Common(i => i.Owner), _ => { }, out user).Text("Group:", () => Common(i => i.Group), _ => { }, out group);
        var modes = items.Where(i => i.Permissions != null).Select(i => i.Permissions!.Value.Mode & 0xFFF).ToList();
        if (fs.Capabilities.HasFlag(Capability.Permissions))
        {
            var all = modes.Count == 0 ? 0x1A4 : modes.Aggregate((a, b) => a & b);
            var any = modes.Count == 0 ? 0x1A4 : modes.Aggregate((a, b) => a | b);
            form.Group("Permissions", f => f.Add(permissions = new PermissionsEditor(new(all), all ^ any)).Toggle("Add X to directories", () => false, _ => { }, out addX));
            before = permissions!.Snapshot;
            addX!.Visibility = items.Any(i => i.IsDirectory) ? Visibility.Visible : Visibility.Collapsed;
        }
        ToggleBox? recursive = null;
        if (items.Any(i => i.IsDirectory) && (permissions != null || user != null)) form.Toggle("Set group, owner and permissions recursively", () => false, _ => { }, out recursive);

        if (fs.IsLocal || fs.Capabilities.HasFlag(Capability.Checksum) || fs.Capabilities.HasFlag(Capability.Commands))
        {
            var algorithm = new ComboBox { Width = 140 };
            foreach (var a in new[] { "sha-256", "sha-512", "sha-1", "md5", "crc32" }) algorithm.Items.Add(a);
            algorithm.SelectedIndex = 0;
            var results = new TextBox { IsReadOnly = true, AcceptsReturn = true, FontFamily = new("Consolas"), FontSize = 12, Visibility = Visibility.Collapsed, MaxHeight = 160, TextWrapping = TextWrapping.Wrap };
            var line = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            line.Children.Add(algorithm);
            var calculate = new Button { Content = L.T("Calculate checksum") };
            calculate.Click += async (_, _) => await owner.GuardAsync(async () =>
            {
                var name = (string)algorithm.SelectedItem;
                var lines = new List<string>();
                await owner.OperateAsync(new TransferProgress { Operation = "Calculating checksum" }, null, async ct => { foreach (var i in items.Where(i => !i.IsDirectory)) lines.Add($"{await fs.ChecksumAsync(i.FullPath, name, ct)}  {i.Name}"); }, this);
                results.Text = string.Join('\n', lines);
                results.Visibility = Visibility.Visible;
            });
            line.Children.Add(calculate);
            form.Group("Checksum", f => f.Add(line).Add(results));
        }
        Body = form.Scroll();
        WithButtons();
        Validate = () =>
        {
            var changed = attributes.Where(a => a.Box.IsChecked != a.Before).ToList();
            try
            {
                foreach (var i in changed.Count > 0 ? items : [])
                {
                    var now = File.GetAttributes(i.FullPath);
                    foreach (var (flag, before, _) in changed) now = before ? now & ~flag : now | flag;
                    File.SetAttributes(i.FullPath, now == 0 ? FileAttributes.Normal : now);
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return e.Message; }
            Recursive = recursive?.IsChecked == true;
            var changedMode = permissions != null && (permissions.Snapshot != before || (Recursive && !permissions.Snapshot.Contains('?')));
            var owner_ = user != null && user.Text != Common(i => i.Owner) && user.Text.Length > 0 ? user.Text.Trim() : null;
            var group_ = group != null && group.Text != Common(i => i.Group) && group.Text.Length > 0 ? group.Text.Trim() : null;
            if (!changedMode && owner_ == null && group_ == null) return null;
            // Read the controls now: the change itself runs on another thread.
            var (snapshot, x) = (permissions?.Snapshot ?? "", addX?.IsChecked == true);
            Change = item =>
            {
                Permissions? mode = null;
                if (changedMode)
                {
                    var m = 0;
                    for (var b = 0; b < 12; b++) if (snapshot[b] == '1' || (snapshot[b] == '?' && ((item.Permissions?.Mode ?? 0) & (1 << b)) != 0)) m |= 1 << b;
                    mode = x && item.IsDirectory ? new Permissions(m).WithExecuteForReadable() : new Permissions(m);
                }
                return new() { Permissions = mode, Owner = owner_, Group = group_ };
            };
            return null;
        };
    }
}

/// <summary>Bookmarks and location profiles.</summary>
public sealed partial class OpenDirectoryDialog : DialogWindow
{
    public string ChosenPath { get; private set; } = "";
    public LocationProfile? Profile { get; private set; }

    public OpenDirectoryDialog(MainWindow owner, FilePanel panel) : base(owner, "Open directory")
    {
        HelpTopic = "panels";
        Size = (620, 560);
        var settings = App.Config.Settings;
        var site = owner.Current?.Session?.Data.Name ?? "";
        var tabs = new SelectorBar { Margin = new Thickness(-12, 0, 0, 0) };

        var path = new TextBox { Header = L.T("Open directory:"), Text = panel.Path, IsSpellCheckEnabled = false };
        var list = new ListView();
        List<Bookmark> Shown() => [.. settings.Bookmarks.Where(b => b.Local == panel.IsLocal && (b.Site.Length == 0 || b.Site == site))];
        void Fill() { list.Items.Clear(); foreach (var b in Shown()) list.Items.Add((b.Name.Length > 0 ? $"{b.Name}  –  " : "") + b.Path + (b.Site.Length == 0 && !b.Local ? "  (shared)" : "")); }
        Fill();
        list.SelectionChanged += (_, _) => { if (list.SelectedIndex >= 0) path.Text = Shown()[list.SelectedIndex].Path; };
        list.DoubleTapped += (_, _) => { if (list.SelectedIndex >= 0) Accept(); };
        var tools = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        void Tool(string text, Action action) { var b = new Button { Content = L.T(text) }; b.Click += (_, _) => action(); tools.Children.Add(b); }
        Tool("Add", async () =>
        {
            var name = await Messages.InputAsync(this, "Add bookmark", "Name (optional):", "", allowEmpty: true);
            if (name == null) return;
            settings.Bookmarks.Add(new() { Path = path.Text.Trim(), Name = name.Trim(), Local = panel.IsLocal, Site = panel.IsLocal ? "" : site });
            Fill();
        });
        Tool("Remove", () => { if (list.SelectedIndex >= 0) { settings.Bookmarks.Remove(Shown()[list.SelectedIndex]); Fill(); } });
        Tool("Share", () => { if (list.SelectedIndex >= 0) { Shown()[list.SelectedIndex].Site = ""; Fill(); } });
        void Shift(int delta)
        {
            var (shown, i) = (Shown(), list.SelectedIndex);
            if (i < 0 || i + delta < 0 || i + delta >= shown.Count) return;
            var (a, b) = (settings.Bookmarks.IndexOf(shown[i]), settings.Bookmarks.IndexOf(shown[i + delta]));
            (settings.Bookmarks[a], settings.Bookmarks[b]) = (settings.Bookmarks[b], settings.Bookmarks[a]);
            Fill();
            list.SelectedIndex = i + delta;
        }
        Tool("Up", () => Shift(-1));
        Tool("Down", () => Shift(1));
        static Grid Page(params (FrameworkElement Element, bool Star)[] rows)
        {
            var g = new Grid { RowSpacing = 12 };
            foreach (var (e, star) in rows) { g.RowDefinitions.Add(new() { Height = star ? new GridLength(1, GridUnitType.Star) : GridLength.Auto }); Grid.SetRow(e, g.RowDefinitions.Count - 1); g.Children.Add(e); }
            return g;
        }
        tabs.Items.Add(new() { Text = L.T("Bookmarks"), Icon = CommandTools.Icon("\uE8A4") });
        var bookmarks = Page((path, false), (list, true), (tools, false));

        var profiles = new ListView();
        void FillProfiles() { profiles.Items.Clear(); foreach (var p in settings.LocationProfiles) profiles.Items.Add($"{p.Name}\n    {p.Local}\n    {p.Remote}"); }
        FillProfiles();
        profiles.DoubleTapped += (_, _) => { if (profiles.SelectedIndex >= 0) Accept(); };
        var profileTools = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        var add = new Button { Content = L.T("Add current directories") };
        add.Click += async (_, _) => { if (await Messages.InputAsync(this, "Add location profile", "Profile name:") is { } n) { settings.LocationProfiles.Add(new() { Name = n.Trim(), Local = owner.Left.Path, Remote = owner.Right.Path, Site = site }); FillProfiles(); } };
        var remove = new Button { Content = L.T("Remove") };
        remove.Click += (_, _) => { if (profiles.SelectedIndex >= 0) { settings.LocationProfiles.RemoveAt(profiles.SelectedIndex); FillProfiles(); } };
        profileTools.Children.Add(add);
        profileTools.Children.Add(remove);
        tabs.Items.Add(new() { Text = L.T("Location profiles"), Icon = CommandTools.Icon("\uE8B7") });
        var locations = Page((profiles, true), (profileTools, false));
        bool Profiles() => tabs.SelectedItem == tabs.Items[1];
        void Turn() { bookmarks.Visibility = Profiles() ? Visibility.Collapsed : Visibility.Visible; locations.Visibility = Profiles() ? Visibility.Visible : Visibility.Collapsed; }
        tabs.SelectedItem = tabs.Items[settings.UseLocationProfiles ? 1 : 0];
        Turn();
        tabs.SelectionChanged += (_, _) => Turn();
        Body = Page((tabs, false), (new Grid { Children = { bookmarks, locations } }, true));
        FocusFirst = path;
        WithButtons("Open");
        Validate = () =>
        {
            settings.UseLocationProfiles = Profiles();
            if (Profiles())
            {
                if (profiles.SelectedIndex < 0) return "Select a profile.";
                Profile = settings.LocationProfiles[profiles.SelectedIndex];
                return null;
            }
            ChosenPath = path.Text.Trim();
            return ChosenPath.Length == 0 ? "Enter a directory." : null;
        };
    }
}

public sealed partial class CustomCommandDialog : DialogWindow
{
    public CustomCommand Command { get; }

    public CustomCommandDialog(Window owner, CustomCommand command, bool adHoc = false) : base(owner, adHoc ? "Custom command" : "Edit custom command")
    {
        HelpTopic = "commands";
        Size = (560, 0);
        Command = command;
        var form = new Form();
        TextBox? name = null;
        if (!adHoc) form.Text("Description:", () => command.Name, v => command.Name = v.Trim(), out name);
        form.Text("Custom command:", () => command.Command, v => command.Command = v, out var text)
            .Radio("", [(false, "Remote command"), (true, "Local command")], () => command.Local, v => command.Local = v)
            .Toggle("Apply to directories", () => command.ApplyToDirectories, v => command.ApplyToDirectories = v)
            .Toggle("Execute recursively (remote commands)", () => command.Recursive, v => command.Recursive = v)
            .Toggle("Show results", () => command.ShowResults, v => command.ShowResults = v)
            .Toggle("Copy results to clipboard", () => command.CopyResults, v => command.CopyResults = v);
        if (!adHoc) form.Text("Keyboard shortcut:", () => command.Shortcut, v => command.Shortcut = v.Trim(), "for example Ctrl+Shift+1");
        form.Add(new Expander
        {
            Header = L.T("Patterns"), HorizontalAlignment = HorizontalAlignment.Stretch,
            Content = new TextBlock
            {
                FontSize = 12, IsTextSelectionEnabled = true, TextWrapping = TextWrapping.Wrap,
                Text = L.T("!\tfile name; the command runs for each file\n!&\tall selected files, quoted\n!/\tremote directory\n!\\\tlocal directory\n!^!\tfile selected in the left panel\n!@ !# !U !P\thost, port, user, password\n!K !N !S !E\tkey file, site name, session URL, URL with all settings\n!?Prompt?default!\tasks for a value\n!`command`\toutput of a local command\n!!\texclamation mark"),
            },
        });
        Body = form.View;
        FocusFirst = adHoc ? text : name;
        WithButtons();
        Validate = () =>
        {
            if (text.Text.Trim().Length == 0 || name?.Text.Trim().Length == 0) return "Enter a description and a command.";
            try { _ = new CustomCommandTemplate(text.Text, false); } catch (FormatException e) { return e.Message; }
            return form.Commit();
        };
    }
}

public sealed partial class GenerateUrlDialog : DialogWindow
{
    public GenerateUrlDialog(MainWindow owner, SessionData data, Session session, IReadOnlyList<FileItem>? files) : base(owner, files == null ? "Generate session URL/code" : "Generate file URL")
    {
        HelpTopic = "scripting";
        Size = (720, 560);
        var output = new TextBox { IsReadOnly = true, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, FontFamily = new("Consolas"), FontSize = 12 };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(output, L.T("Result"));
        ScrollViewer.SetVerticalScrollBarVisibility(output, ScrollBarVisibility.Auto);
        var kind = new ComboBox { Header = L.T("Format") };
        var publicUrl = files != null && session.FileSystem.Capabilities.HasFlag(Capability.FileUrl);
        List<string> kinds = files == null ? ["URL", "Script file", "Batch file", "PowerShell", "C#"] : publicUrl ? ["URL", "Public link, valid for 7 days"] : ["URL"];
        foreach (var k in kinds) kind.Items.Add(L.T(k));
        kind.SelectedIndex = 0;
        CheckBox Option(string text, bool on) => new() { Content = L.T(text), IsChecked = on, MinWidth = 0 };
        var (user, password, key, raw, directory) = (Option("User name", true), Option("Password", false), Option("Host key", files == null), Option("All settings", false), Option("Remote directory", true));
        var line = new ToolStrip();
        foreach (var o in new[] { user, password, key, raw, directory }) { o.Margin = new Thickness(0, 0, 14, 0); line.Add(o); o.Checked += (_, _) => Update(); o.Unchecked += (_, _) => Update(); }
        if (session.Context.AcceptedPassword is { } accepted && data.Password.Length == 0) data.Password = accepted;
        void Update()
        {
            var s = data.Clone();
            if (user.IsChecked != true) { s.UserName = ""; s.Password = ""; }
            if (key.IsChecked != true) s.SshHostKey = "";
            else if (s.SshHostKey.Length == 0) s.SshHostKey = session.Context.ServerFingerprint;
            var withPassword = password.IsChecked == true;
            var folder = directory.IsChecked == true ? RemotePath.WithSlash(s.RemoteDirectory) : null;
            if (files != null)
                output.Text = string.Join('\n', files.Select(f => kind.SelectedIndex == 1 ? session.FileSystem.GetPublicUrl(f.FullPath, TimeSpan.FromDays(7)) ?? "" : SessionUrl.Format(s, withPassword, key.IsChecked == true, raw.IsChecked == true, f.IsDirectory ? RemotePath.WithSlash(f.FullPath) : f.FullPath)));
            else if (kind.SelectedIndex <= 0) output.Text = SessionUrl.Format(s, withPassword, key.IsChecked == true, raw.IsChecked == true, folder);
            else
            {
                List<string> commands = [];
                if (folder != null) commands.Add("cd " + ScriptText.Quote(folder));
                commands.Add("# Add your commands here");
                output.Text = CodeGenerator.Generate((CodeFormat)(kind.SelectedIndex - 1), s, commands.Where(c => c[0] != '#' || kind.SelectedIndex == 1), withPassword, Path.Combine(AppContext.BaseDirectory, "SuperSFTP.Console.exe"));
            }
        }
        kind.SelectionChanged += (_, _) => Update();
        Update();
        var body = new Grid { RowSpacing = 10 };
        foreach (var (e, star) in new (FrameworkElement, bool)[] { (kind, false), (line, false), (output, true) }) { body.RowDefinitions.Add(new() { Height = star ? new GridLength(1, GridUnitType.Star) : GridLength.Auto }); Grid.SetRow(e, body.RowDefinitions.Count - 1); body.Children.Add(e); }
        Body = body;
        AddButton("Copy to clipboard", () => { var p = new Windows.ApplicationModel.DataTransfer.DataPackage(); p.SetText(output.Text); Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(p); }, left: true);
        AddButton("Close", () => Finish(true), isDefault: true);
    }
}

public sealed partial class InfoWindow : DialogWindow
{
    public InfoWindow(MainWindow owner, Session session, string path) : base(owner, "Server and protocol information")
    {
        Modal = false;
        Size = (600, 540);
        Resizable = true;
        var text = new TextBox { IsReadOnly = true, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, FontSize = 12, FontFamily = new("Consolas") };
        ScrollViewer.SetVerticalScrollBarVisibility(text, ScrollBarVisibility.Auto);
        Body = text;
        AddButton("Close", () => Finish(true), isDefault: true);
        async void Load()
        {
            var lines = new List<string>();
            void Section(string title, IEnumerable<InfoLine> items) { lines.Add(L.T(title)); lines.AddRange(items.Select(i => $"  {L.T(i.Name),-28} {i.Value}")); lines.Add(""); }
            Section("Session", session.FileSystem.GetInfo());
            Section("Capabilities", Enum.GetValues<Capability>().Where(c => c != Capability.None).Select(c => new InfoLine(System.Text.RegularExpressions.Regex.Replace(c.ToString(), "(?<=[a-z])(?=[A-Z])", " "), session.FileSystem.Capabilities.HasFlag(c) ? L.T("Yes") : L.T("No"))));
            text.Text = string.Join('\n', lines);
            try
            {
                if (await Task.Run(() => session.FileSystem.GetSpaceAsync(path)) is { } space)
                    Section(L.F($"Space available on {path}"), [new("Total", L.F($"{space.Total:N0} bytes ({ColumnLayout.ShortSize(space.Total)})")), new("Free", L.F($"{space.Free:N0} bytes ({ColumnLayout.ShortSize(space.Free)})")), .. space.Available is { } a ? new[] { new InfoLine("Available to you", L.F($"{a:N0} bytes ({ColumnLayout.ShortSize(a)})")) } : []]);
                text.Text = string.Join('\n', lines);
            }
            catch (IOException) { } // not every server tells
        }
        Load();
    }
}

public sealed partial class AboutDialog : DialogWindow
{
    public AboutDialog(Window owner) : base(owner, "About SuperSFTP")
    {
        Size = (500, 0);
        var version = typeof(AboutDialog).Assembly.GetName().Version?.ToString(3);
        Body = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true,
            Text = L.F($"SuperSFTP {version}\n\nA file manager for SFTP, SCP, FTP, WebDAV and S3, written in .NET {Environment.Version.Major} and WinUI 3. It is based on WinSCP, Copyright © 2000-2026 Martin Přikryl (winscp.net), and has been rewritten and changed since December 2026. It is not affiliated with or supported by the WinSCP project.\n\nLicensed under the GNU General Public License, version 3 or later. It comes with absolutely no warranty.\n\nUses SSH.NET, FluentFTP, the AWS SDK for .NET, the Windows App SDK and others. Their licenses are in THIRD-PARTY-NOTICES.txt in the program folder."),
        };
        AddButton("OK", () => Finish(true), isDefault: true);
    }
}
