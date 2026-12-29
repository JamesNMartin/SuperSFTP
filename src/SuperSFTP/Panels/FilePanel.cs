using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using SuperSFTP.Core.Config;
using SuperSFTP.Core.Files;
using SuperSFTP.Core.FileSystems;
using SuperSFTP.Main;
using SuperSFTP.Ui;
using Windows.ApplicationModel.DataTransfer;
using Windows.System;

namespace SuperSFTP.Panels;

/// <summary>One of the two file panels: toolbars, path, list, tree and status line.</summary>
public sealed partial class FilePanel : UserControl
{
    private readonly MainWindow _main;
    private readonly Grid _root = new() { CornerRadius = new CornerRadius(8), BorderThickness = new Thickness(1) };
    private readonly StackPanel _toolbars = new() { Padding = new Thickness(4) };
    private readonly Grid _caption = new() { Height = 36, Margin = new Thickness(4, 0, 4, 4), CornerRadius = new CornerRadius(4), ColumnSpacing = 8 };
    private readonly BreadcrumbBar _crumbs = new() { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(12, 0, 0, 0) };
    private readonly TextBlock _filterText = new() { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 12, 0), Opacity = 0.7 };
    private List<string> _places = [];
    private readonly AutoSuggestBox _pathBox = new() { Visibility = Visibility.Collapsed, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(2, 0, 2, 0) };
    private readonly Canvas _header = new() { Height = 32, HorizontalAlignment = HorizontalAlignment.Left };
    private readonly ScrollViewer _headerScroll;
    private readonly ListView _list;
    private readonly TreeView _tree = new() { SelectionMode = TreeViewSelectionMode.Single, CanDragItems = false, AllowDrop = false, ItemTemplate = (DataTemplate)Application.Current.Resources["TreeTemplate"] };
    private readonly TextBlock _status = new() { FontSize = 12, Margin = new Thickness(16, 6, 16, 7), TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly Border _statusBar;
    private readonly ProgressBar _busy = new() { IsIndeterminate = true, VerticalAlignment = VerticalAlignment.Top, Visibility = Visibility.Collapsed };
    private readonly ColumnDefinitionCollection _bodyColumns;
    private List<FileEntry> _entries = [];
    private int _loads;
    private string _typed = "";
    private long _typedAt;
    private FileSystemWatcher? _watcher;
    private readonly Microsoft.UI.Dispatching.DispatcherQueueTimer _watchTimer;
    private (FileMask Mask, Brush Brush)[] _colors = [];
    private FileEntry? _dropTarget;

    public ColumnLayout Layout { get; } = new();
    public PanelState? State { get; private set; }
    public bool IsLeft { get; }
    public bool IsLocal => State?.IsLocal != false;
    public string Path => State?.Path ?? "";
    public IFileSystem Fs => State?.Fs ?? LocalFileSystem.Instance;
    public IReadOnlyList<FileEntry> Entries => _entries;
    public PanelSettings Settings => IsLeft ? App.Config.Settings.LeftPanel : IsLocal ? App.Config.Settings.RightLocalPanel : App.Config.Settings.RightPanel;
    public FilePanel Other => IsLeft ? _main.Right : _main.Left;
    public event Action? Navigated;
    public event Action? SelectionChanged;

    public FilePanel(MainWindow main, bool left)
    {
        _main = main;
        IsLeft = left;
        _watchTimer = DispatcherQueue.CreateTimer();
        _watchTimer.Interval = TimeSpan.FromMilliseconds(600);
        _watchTimer.IsRepeating = false;
        _watchTimer.Tick += async (_, _) => { if (State is { IsLocal: true } && !_main.IsBusy) await RefreshAsync(quiet: true); };

        _root.SetBrush("CardBackgroundFillColorDefaultBrush").SetBrush("CardStrokeColorDefaultBrush", border: true);
        foreach (var h in new[] { GridLength.Auto, GridLength.Auto, new GridLength(1, GridUnitType.Star), GridLength.Auto }) _root.RowDefinitions.Add(new() { Height = h });
        _root.Children.Add(_toolbars);

        BuildCaption();
        Place(_caption, 1);

        var body = new Grid();
        body.ColumnDefinitions.Add(new() { Width = new GridLength(0) });
        body.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        _bodyColumns = body.ColumnDefinitions;
        body.Children.Add(_tree);
        var listArea = new Grid();
        listArea.RowDefinitions.Add(new() { Height = GridLength.Auto });
        listArea.RowDefinitions.Add(new() { Height = new GridLength(1, GridUnitType.Star) });
        _headerScroll = new ScrollViewer { Content = _header, HorizontalScrollBarVisibility = ScrollBarVisibility.Hidden, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled, HorizontalScrollMode = ScrollMode.Enabled, VerticalScrollMode = ScrollMode.Disabled };
        listArea.Children.Add(new Border { Child = _headerScroll, BorderThickness = new Thickness(0, 1, 0, 1) }.SetBrush("DividerStrokeColorDefaultBrush", border: true));

        _list = new ListView
        {
            SelectionMode = ListViewSelectionMode.Extended, ItemContainerStyle = (Style)Application.Current.Resources["DenseItem"], CanDragItems = true, AllowDrop = true, IsItemClickEnabled = false,
            Padding = new Thickness(0), IncrementalLoadingTrigger = IncrementalLoadingTrigger.None, ItemContainerTransitions = [], Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
        };
        ScrollViewer.SetHorizontalScrollBarVisibility(_list, ScrollBarVisibility.Auto);
        ScrollViewer.SetHorizontalScrollMode(_list, ScrollMode.Enabled);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(_list, L.T(left ? "Left panel" : "Right panel"));
        Grid.SetRow(_list, 1);
        listArea.Children.Add(_list);
        Grid.SetRow(_busy, 1);
        listArea.Children.Add(_busy);
        Grid.SetColumn(listArea, 1);
        body.Children.Add(listArea);
        Place(body, 2);

        _statusBar = new Border { Child = _status, BorderThickness = new Thickness(0, 1, 0, 0) };
        _statusBar.SetBrush("DividerStrokeColorDefaultBrush", border: true);
        Place(_statusBar, 3);
        Content = _root;

        _list.SelectionChanged += (_, _) => { UpdateStatus(); SelectionChanged?.Invoke(); };
        _list.DoubleTapped += (_, e) => { if (EntryAt(e.OriginalSource) is { } entry) _ = _main.OpenEntryAsync(this, entry); };
        _list.RightTapped += OnRightTapped;
        _list.PreviewKeyDown += OnListKey;
        _list.CharacterReceived += OnCharacter;
        _list.Loaded += (_, _) =>
        {
            if (Find<ScrollViewer>(_list) is { } scroll) scroll.ViewChanged += (_, _) => { _headerScroll.ChangeView(scroll.HorizontalOffset, null, null, true); };
        };
        _list.DragItemsStarting += OnDragStarting;
        _list.DragItemsCompleted += (_, _) => (DragSource, _dragged) = (null, []);
        _list.DragOver += OnDragOver;
        _list.DragLeave += (_, _) => _dropTarget = null;
        _list.Drop += OnDrop;
        _tree.Expanding += async (_, e) => await FillNodeAsync(e.Node);
        _tree.ItemInvoked += async (_, e) => { if (e.InvokedItem is TreeViewNode { Content: TreePath p }) await NavigateAsync(p.Path); };
        GotFocus += (_, _) => _main.Activate(this);
        ReadSettings();
    }

    private void Place(FrameworkElement element, int row) { Grid.SetRow(element, row); _root.Children.Add(element); }

    private static T? Find<T>(DependencyObject root) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if ((child as T ?? Find<T>(child)) is { } found) return found;
        }
        return null;
    }

    // ---- Appearance ----

    public void ReadSettings()
    {
        _colors = [.. App.Config.Settings.FileColors.Where(r => r.Mask.Length > 0).Select(r => (FileMask.TryParse(r.Mask, out var m, out _) ? m : null, (Brush)new SolidColorBrush(Colors.FromRgb(r.Color)))).Where(r => r.Item1 != null).Select(r => (r.Item1!, r.Item2))];
        _statusBar.Visibility = Settings.ShowStatusBar ? Visibility.Visible : Visibility.Collapsed;
        _bodyColumns[0].Width = new GridLength(Settings.ShowTree ? Settings.TreeWidth : 0);
        _tree.Visibility = Settings.ShowTree ? Visibility.Visible : Visibility.Collapsed;
        ApplyView();
        BuildToolbars();
    }

    public Brush? ColorOf(FileItem item) { foreach (var (mask, brush) in _colors) if (mask.Matches(item)) return brush; return null; }

    private void ApplyView()
    {
        var tiles = Settings.Thumbnails;
        _list.ItemsPanel = (ItemsPanelTemplate)Application.Current.Resources[tiles ? "TilesPanel" : "RowsPanel"];
        _list.ItemTemplate = (DataTemplate)Application.Current.Resources[tiles ? "FileTileTemplate" : "FileRowTemplate"];
        _headerScroll.Visibility = tiles ? Visibility.Collapsed : Visibility.Visible;
        ScrollViewer.SetHorizontalScrollMode(_list, tiles ? ScrollMode.Disabled : ScrollMode.Enabled);
    }

    public void SetThumbnails(bool on) { Settings.Thumbnails = on; ApplyView(); Show(null); }

    public async Task ToggleTreeAsync()
    {
        Settings.ShowTree = !Settings.ShowTree;
        ReadSettings();
        if (Settings.ShowTree) await SyncTreeAsync();
    }

    private void BuildToolbars()
    {
        _toolbars.Children.Clear();
        if (State == null) return;
        var first = new ToolStrip();
        var drives = _main.Tools.Button("ChangePath", this);
        drives.Content = DriveContent();
        drives.MinWidth = 110;
        drives.HorizontalContentAlignment = HorizontalAlignment.Left;
        first.Add(drives);
        first.Add(_main.Tools.Drop("OpenDirectory", this, BookmarkMenu), _main.Tools.Drop("Filter", this, ["Filter", "ClearFilter", "-", "HiddenFiles"]));
        if (!Settings.HiddenToolbars.Contains("History")) first.Separator().Add(_main.Tools.Drop("Back", this, () => HistoryMenu(true)), _main.Tools.Drop("Forward", this, () => HistoryMenu(false)));
        if (!Settings.HiddenToolbars.Contains("Navigation"))
        {
            first.Separator().Add(_main.Tools.Button("ParentDirectory", this), _main.Tools.Button("RootDirectory", this), _main.Tools.Button("HomeDirectory", this), _main.Tools.Button("Refresh", this));
            if (!IsLeft) first.Add(_main.Tools.Button("FindFiles", this, label: true));
            first.Add(_main.Tools.Button("Tree", this), _main.Tools.Drop("ViewDetails", this, ["ViewDetails", "ViewThumbnails"]));
        }
        _toolbars.Children.Add(first);
        var second = new ToolStrip();
        if (!Settings.HiddenToolbars.Contains("File"))
        {
            if (_main.OnePanel) second.Add(_main.Tools.Drop("Upload", this, ["Upload", "UploadFolder"], label: true, text: "Upload"));
            second.Add(_main.Tools.Drop("Copy", this, ["Copy", "CopyQueue", "Move", "-", "Duplicate", "MoveTo"], label: true), _main.Tools.Drop("Edit", this, ["Edit", "Open", "EditWith"], label: true), _main.Tools.Button("Delete", this), _main.Tools.Button("Rename", this),
                _main.Tools.Drop("Properties", this, ["Properties", "CalculateSizes"], label: true), _main.Tools.Drop("NewDirectory", this, ["NewFile", "NewDirectory", "NewLink"], label: true, text: "New"));
        }
        if (!Settings.HiddenToolbars.Contains("Selection")) second.Separator().Add(_main.Tools.Button("SelectMask", this), _main.Tools.Button("UnselectMask", this), _main.Tools.Button("SelectAll", this));
        if (second.Count > 0) _toolbars.Children.Add(second);
    }

    /// <summary>"C: Windows"; network drives go without a label, since asking for it can hang.</summary>
    private static string DriveText(string root)
    {
        var text = root.TrimEnd('\\');
        if (root.StartsWith("\\\\", StringComparison.Ordinal)) return text;
        try { return new DriveInfo(root) is { DriveType: DriveType.Fixed or DriveType.Removable, IsReady: true } d ? $"{text} {d.VolumeLabel}".Trim() : text; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { return text; }
    }

    private MenuFlyout HistoryMenu(bool back)
    {
        var menu = new MenuFlyout();
        var places = (back ? State?.Back : State?.Forward) ?? [];
        for (var steps = 1; steps <= Math.Min(20, places.Count); steps++)
        {
            var count = steps;
            var item = new MenuFlyoutItem { Text = places[^steps] };
            item.Click += (_, _) => _ = GoAsync(back, count);
            menu.Items.Add(item);
        }
        if (menu.Items.Count == 0) menu.Items.Add(new MenuFlyoutItem { Text = L.T("No history"), IsEnabled = false });
        return menu;
    }

    private MenuFlyout BookmarkMenu()
    {
        var menu = _main.Tools.Menu(this, ["OpenDirectory", "AddBookmark"]);
        var site = State?.Session?.Data.Name ?? "";
        var marks = App.Config.Settings.Bookmarks.Where(b => b.Local == IsLocal && (b.Site.Length == 0 || b.Site == site)).ToList();
        if (marks.Count > 0) menu.Items.Add(new MenuFlyoutSeparator());
        foreach (var mark in marks)
        {
            var item = new MenuFlyoutItem { Text = mark.Name.Length > 0 ? mark.Name : mark.Path };
            item.Click += (_, _) => _ = NavigateAsync(mark.Path);
            menu.Items.Add(item);
        }
        return menu;
    }

    private StackPanel DriveContent()
    {
        var content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        var root = IsLocal && Path.Length > 0 ? System.IO.Path.GetPathRoot(Path) ?? Path : "";
        if (IsLocal && root.Length > 0) content.Children.Add(new Image { Width = 16, Height = 16, Source = ShellIcons.GetPath(root) });
        else content.Children.Add(CommandTools.Icon("\uE968"));
        content.Children.Add(new TextBlock { Text = IsLocal ? DriveText(root) : Fs.GetName(Path), Width = IsLocal ? 84 : double.NaN, MaxWidth = 150, TextTrimming = TextTrimming.CharacterEllipsis });
        content.Children.Add(new FontIcon { Glyph = "\uE70D", FontSize = 8 });
        return content;
    }

    // ---- Path bar ----

    private void BuildCaption()
    {
        _caption.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        _caption.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        Grid.SetColumn(_filterText, 1);
        Grid.SetColumnSpan(_pathBox, 2);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(_crumbs, L.T("Path"));
        _crumbs.ItemClicked += async (_, e) => { var path = _places[e.Index]; if (path == Path) FocusList(); else await NavigateAsync(path); };
        _caption.Children.Add(_crumbs);
        _caption.Children.Add(_filterText);
        _caption.Children.Add(_pathBox);
        _caption.Tapped += (_, e) => { FocusList(); };
        _caption.DoubleTapped += (_, _) => EditPath();
        _caption.RightTapped += (_, e) => _main.Tools.Menu(this, ["PathToClipboard", "OpenDirectory", "AddBookmark", "-", "Explore"]).ShowAt(_caption, e.GetPosition(_caption));
        _pathBox.QuerySubmitted += async (_, e) => { var text = _pathBox.Text; EndEditPath(); await NavigateTextAsync(text); };
        _pathBox.LostFocus += (_, _) => { if (!IsInside(_pathBox)) EndEditPath(); };
        _pathBox.PreviewKeyDown += (_, e) => { if (e.Key == VirtualKey.Escape) { e.Handled = true; EndEditPath(); FocusList(); } };
        _pathBox.TextChanged += (_, e) =>
        {
            if (e.Reason != AutoSuggestionBoxTextChangeReason.UserInput) return;
            var history = State == null ? [] : State.Back.Concat(State.Forward).Concat(App.Config.Settings.Bookmarks.Where(b => b.Local == IsLocal).Select(b => b.Path)).Distinct();
            _pathBox.ItemsSource = history.Where(h => h.Contains(_pathBox.Text, StringComparison.OrdinalIgnoreCase)).Take(12).ToList();
        };
    }

    private bool IsInside(DependencyObject parent)
    {
        if (XamlRoot == null) return false;
        for (var o = FocusManager.GetFocusedElement(XamlRoot) as DependencyObject; o != null; o = VisualTreeHelper.GetParent(o)) if (o == parent) return true;
        return false;
    }

    public void EditPath()
    {
        _crumbs.Visibility = Visibility.Collapsed;
        _pathBox.Visibility = Visibility.Visible;
        _pathBox.Text = Path;
        _pathBox.Focus(FocusState.Programmatic);
    }

    private void EndEditPath() { _pathBox.Visibility = Visibility.Collapsed; _crumbs.Visibility = Visibility.Visible; }

    private void ShowPath()
    {
        _places = [];
        for (var p = Path; !string.IsNullOrEmpty(p); p = Fs.GetParent(p)) _places.Insert(0, p);
        _crumbs.ItemsSource = _places.Select(p => Fs.GetParent(p) == null ? p : Fs.GetName(p)).ToList();
        _filterText.Text = State?.Filter ?? "";
    }

    public void ShowActive(bool active) => _caption.SetBrush(active ? "ActiveCaptionBrush" : "InactiveCaptionBrush");

    // ---- Column header ----

    private void BuildHeader()
    {
        _header.Children.Clear();
        double x = 0;
        foreach (var column in Layout.Visible)
        {
            var d = column.Definition;
            var sorted = Settings.SortColumn == d.Id;
            var text = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, HorizontalAlignment = d.Right ? HorizontalAlignment.Right : HorizontalAlignment.Left };
            text.Children.Add(new TextBlock { Text = d.Title, FontSize = 12, VerticalAlignment = VerticalAlignment.Center });
            if (sorted) text.Children.Add(new FontIcon { Glyph = Settings.SortDescending ? "\uE70D" : "\uE70E", FontSize = 8 });
            var cell = new Button { Content = text, Width = column.Width, Height = 32, Style = (Style)Application.Current.Resources["ToolButton"], HorizontalContentAlignment = d.Right ? HorizontalAlignment.Right : HorizontalAlignment.Left, Padding = new Thickness(d.Id == "Name" ? 14 : 6, 0, 6, 0) };
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(cell, d.Title);
            cell.Click += (_, _) => SortBy(d.Id);
            cell.RightTapped += (_, e) => { e.Handled = true; ColumnMenu().ShowAt(cell); };
            Canvas.SetLeft(cell, x);
            _header.Children.Add(cell);
            x += column.Width;
            var grip = new SizeGrip { Width = 7, Height = 32 };
            grip.Children.Add(new Border { Width = 1, Height = 16, HorizontalAlignment = HorizontalAlignment.Center }.SetBrush("DividerStrokeColorDefaultBrush"));
            Canvas.SetLeft(grip, x - 4);
            var start = 0.0;
            grip.DragStarted += () => start = column.Width;
            grip.DragDelta += change => { start += change; column.Width = Math.Max(24, start); cell.Width = column.Width; PositionHeader(); Layout.RaiseResized(); };
            grip.DragCompleted += () => Layout.Save(Settings);
            grip.DoubleTapped += (_, _) => { AutoSize(column); Layout.Save(Settings); };
            _header.Children.Add(grip);
        }
        _header.Width = x;
    }

    private void PositionHeader()
    {
        double x = 0;
        var i = 0;
        foreach (var column in Layout.Visible)
        {
            if (i + 1 >= _header.Children.Count) return;
            Canvas.SetLeft(_header.Children[i], x);
            ((FrameworkElement)_header.Children[i]).Width = column.Width;
            x += column.Width;
            Canvas.SetLeft(_header.Children[i + 1], x - 4);
            i += 2;
        }
        _header.Width = x;
    }

    private void AutoSize(Column column)
    {
        var probe = new TextBlock { FontSize = App.Config.Settings.PanelFontSize };
        double width = 40;
        // The longest strings decide; measuring all of a large folder would stall.
        foreach (var text in _entries.Select(column.Definition.Text).OrderByDescending(t => t.Length).Take(60))
        {
            probe.Text = text;
            probe.Measure(new(4000, 100));
            width = Math.Max(width, probe.DesiredSize.Width + (column.Definition.Id == "Name" ? 48 : 16));
        }
        column.Width = Math.Min(900, width);
        PositionHeader();
        Layout.RaiseResized();
    }

    public void AutoSizeColumns() { foreach (var c in Layout.Visible) AutoSize(c); Layout.Save(Settings); }
    public void ResetColumns() { Settings.Columns = []; Layout.Use(IsLocal, Settings); BuildHeader(); Show(null); }
    public void ToggleColumn(string id)
    {
        if (id == "Name" || Layout.Columns.FirstOrDefault(c => c.Definition.Id == id) is not { } column) return;
        column.Visible = !column.Visible;
        Layout.Save(Settings);
        BuildHeader();
        Show(null);
    }

    public MenuFlyout ColumnMenu()
    {
        var menu = new MenuFlyout();
        foreach (var column in Layout.Columns)
        {
            var item = new ToggleMenuFlyoutItem { Text = column.Definition.Title, IsChecked = column.Visible, IsEnabled = column.Definition.Id != "Name" };
            item.Click += (_, _) => ToggleColumn(column.Definition.Id);
            menu.Items.Add(item);
        }
        menu.Items.Add(new MenuFlyoutSeparator());
        var auto = new MenuFlyoutItem { Text = L.T("Size Automatically") };
        auto.Click += (_, _) => AutoSizeColumns();
        var reset = new MenuFlyoutItem { Text = L.T("Reset Layout") };
        reset.Click += (_, _) => ResetColumns();
        menu.Items.Add(auto);
        menu.Items.Add(reset);
        return menu;
    }

    public void SortBy(string id, bool? descending = null)
    {
        Settings.SortDescending = descending ?? (Settings.SortColumn == id && !Settings.SortDescending);
        Settings.SortColumn = id;
        BuildHeader();
        _entries = Sort(_entries);
        Show(null);
    }

    private List<FileEntry> Sort(IEnumerable<FileEntry> entries)
    {
        var column = Layout.Columns.FirstOrDefault(c => c.Definition.Id == Settings.SortColumn) ?? Layout.Columns[0];
        var sign = Settings.SortDescending ? -1 : 1;
        var byName = App.Config.Settings.AlwaysSortDirectoriesByName;
        var sorted = entries.ToList();
        sorted.Sort((a, b) =>
        {
            if (a.Item.IsParent != b.Item.IsParent) return a.Item.IsParent ? -1 : 1;
            if (a.Item.IsDirectory != b.Item.IsDirectory) return a.Item.IsDirectory ? -1 : 1;
            if (byName && a.Item.IsDirectory) return ColumnLayout.CompareNames(a.Name, b.Name);
            var result = column.Definition.Compare(a, b) * sign;
            return result != 0 ? result : ColumnLayout.CompareNames(a.Name, b.Name);
        });
        return sorted;
    }

    // ---- Navigation ----

    /// <summary>Shows another tab's side.</summary>
    public async Task UseAsync(PanelState state)
    {
        RememberSelection();
        State = state;
        Layout.Use(IsLocal, Settings);
        ReadSettings();
        BuildHeader();
        _current = null;
        _entries = [];
        _list.ItemsSource = null;
        _tree.RootNodes.Clear();
        if (state.Session is { IsConnected: false }) { ShowPath(); UpdateStatus("Not connected"); return; }
        await LoadAsync(state.Path, false, false, state.FocusedName);
    }

    private void RememberSelection() { if (State != null) State.FocusedName = Focused?.Name; }

    public Task RefreshAsync(bool quiet = false, string? focus = null) => State == null ? Task.CompletedTask : LoadAsync(Path, true, quiet, focus);

    /// <summary>Opens what was typed: a folder, "~", a relative path, or a file whose folder is then shown.</summary>
    public Task NavigateTextAsync(string text)
    {
        text = text.Trim();
        if (State == null || text.Length == 0) return Task.CompletedTask;
        if (!IsLocal) return NavigateAsync(State.Session!.ResolvePath(text, Path));
        text = Environment.ExpandEnvironmentVariables(text.Trim('"'));
        if (text.StartsWith('~')) text = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) + text[1..];
        if (text.Length == 2 && text[1] == ':') text += "\\";
        string full;
        try { full = System.IO.Path.GetFullPath(text, Path); }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException) { return Messages.ErrorAsync(_main, e.Message); }
        return File.Exists(full) ? NavigateAsync(System.IO.Path.GetDirectoryName(full)!, focus: System.IO.Path.GetFileName(full)) : NavigateAsync(full);
    }

    public async Task<bool> NavigateAsync(string path, bool remember = true, string? focus = null, bool follow = true)
    {
        if (State == null) return false;
        var previous = Path;
        // Going up puts the cursor on the folder we came from.
        if (focus == null && Fs.GetParent(previous) is { } parent && Same(parent, path)) focus = Fs.GetName(previous);
        if (!await LoadAsync(path, false, false, focus)) return false;
        if (remember && !Same(previous, Path)) { State.Back.Add(previous); if (State.Back.Count > 50) State.Back.RemoveAt(0); State.Forward.Clear(); }
        Navigated?.Invoke();
        if (follow) await _main.FollowAsync(this, previous);
        return true;
    }

    private bool Same(string a, string b) => IsLocal ? string.Equals(System.IO.Path.TrimEndingDirectorySeparator(a), System.IO.Path.TrimEndingDirectorySeparator(b), StringComparison.OrdinalIgnoreCase) : a == b;

    public async Task GoAsync(bool back, int steps = 1)
    {
        if (State == null) return;
        var (from, to) = back ? (State.Back, State.Forward) : (State.Forward, State.Back);
        if (from.Count < steps) return;
        var (origin, target) = (Path, from[^steps]);
        if (!await NavigateAsync(target, remember: false)) { from.Remove(target); return; }
        for (var i = 1; i < steps; i++) { to.Add(origin); origin = from[^1]; from.RemoveAt(from.Count - 1); }
        from.RemoveAt(from.Count - 1);
        to.Add(origin);
        UpdateToolbars();
    }

    private async Task<bool> LoadAsync(string path, bool refresh, bool quiet, string? focus)
    {
        var state = State!;
        var load = ++_loads;
        var keep = Same(path, state.Path) ? SelectedNames() : [];
        focus ??= keep.Count > 0 || Same(path, state.Path) ? Focused?.Name ?? state.FocusedName : null;
        var timer = DispatcherQueue.CreateTimer();
        timer.Interval = TimeSpan.FromMilliseconds(250);
        timer.IsRepeating = false;
        timer.Tick += (_, _) => _busy.Visibility = Visibility.Visible;
        if (!quiet) timer.Start();
        try
        {
            if (state.IsLocal) path = System.IO.Path.GetFullPath(path);
            var items = state.Session == null ? await LocalFileSystem.Instance.ListAsync(path) : await _main.WithReconnectAsync(state.Session, ct => state.Session.ListAsync(path, refresh, ct));
            if (load != _loads || state != State) return false; // another load won
            state.Path = path;
            var settings = App.Config.Settings;
            FileMask.TryParse(state.Filter, out var filter, out _);
            var shown = items.Where(i => !i.IsParent && i.Name != "." && (settings.ShowHiddenFiles || !i.Hidden) && (state.Filter.Length == 0 || i.IsDirectory || filter?.Matches(i) != false));
            var entries = shown.Select(i => new FileEntry(i, this) { DirectorySize = state.DirectorySizes.TryGetValue(i.FullPath, out var size) ? size : null });
            if (Fs.GetParent(path) is { } parent) entries = entries.Prepend(new FileEntry(new FileItem { Name = "..", FullPath = parent, Kind = FileKind.Directory, Modified = IsLocal ? Directory.GetLastWriteTimeUtc(parent) : null }, this));
            _entries = Sort(entries);
            Show(keep, focus);
            ShowPath();
            UpdateToolbars();
            Watch();
            if (Settings.ShowTree) _ = SyncTreeAsync();
            return true;
        }
        catch (OperationCanceledException) { return false; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException or ArgumentException)
        {
            if (load != _loads) return false;
            if (!quiet) await Messages.ErrorAsync(_main, L.F($"Cannot open directory '{path}'."), e.Message);
            if (_entries.Count == 0 && state.IsLocal && state == State)
            {
                // The remembered folder is gone: climb to one that exists.
                var up = path;
                while (up != null && !Directory.Exists(up)) up = System.IO.Path.GetDirectoryName(up);
                if (up != path) return await LoadAsync(up ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), false, quiet, null);
            }
            return false;
        }
        finally { timer.Stop(); if (load == _loads) _busy.Visibility = Visibility.Collapsed; }
    }

    private void UpdateToolbars() => BuildToolbars();

    private void Watch()
    {
        _watcher?.Dispose();
        _watcher = null;
        if (!IsLocal) return;
        try
        {
            _watcher = new FileSystemWatcher(Path) { NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.Size | NotifyFilters.LastWrite };
            void Changed(object s, FileSystemEventArgs e) => DispatcherQueue.TryEnqueue(() => { if (s == _watcher) _watchTimer.Start(); });
            _watcher.Created += Changed;
            _watcher.Deleted += Changed;
            _watcher.Changed += Changed;
            _watcher.Renamed += (s, e) => Changed(s, e);
            _watcher.EnableRaisingEvents = true;
        }
        catch (Exception e) when (e is ArgumentException or IOException) { _watcher?.Dispose(); _watcher = null; } // some network folders cannot be watched
    }

    // ---- List and selection ----

    private void Show(IReadOnlyCollection<string>? select, string? focus = null)
    {
        select ??= SelectedNames();
        focus ??= Focused?.Name;
        var hadFocus = IsInside(_list);
        _list.ItemsSource = _entries;
        SelectNames(select);
        var target = _entries.Find(e => e.Name == focus) ?? _entries.FirstOrDefault();
        if (target != null)
        {
            if (select.Count == 0 && !target.Item.IsParent) _list.SelectedItem = target;
            _current = target;
            _list.ScrollIntoView(target);
            if (hadFocus || _main.ActivePanel == this) DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () => { if (!_main.IsTyping) (_list.ContainerFromItem(target) as Control ?? _list).Focus(FocusState.Programmatic); });
        }
        UpdateStatus();
    }

    public void FocusList()
    {
        var target = Focused;
        ((target == null ? null : _list.ContainerFromItem(target) as Control) ?? _list).Focus(FocusState.Programmatic);
    }

    private FileEntry? _current;
    public FileEntry? Focused => (XamlRoot == null ? null : (FocusManager.GetFocusedElement(XamlRoot) as ListViewItem) is { } item && _list.ItemFromContainer(item) is FileEntry f ? f : null) ?? _list.SelectedItem as FileEntry ?? _current;
    private List<string> SelectedNames() => [.. _list.SelectedItems.OfType<FileEntry>().Where(e => !e.Item.IsParent).Select(e => e.Name)];

    /// <summary>The files an operation applies to: the selection without "..".</summary>
    public List<FileItem> Selection => [.. _list.SelectedItems.OfType<FileEntry>().Where(e => !e.Item.IsParent).OrderBy(_entries.IndexOf).Select(e => e.Item)];

    private int _batching;
    public void SelectNames(IReadOnlyCollection<string> names)
    {
        var set = names as HashSet<string> ?? [.. names];
        _batching++;
        _list.SelectedItems.Clear();
        if (set.Count > 0)
        {
            // Ranges keep selecting thousands of files fast.
            var start = -1;
            for (var i = 0; i <= _entries.Count; i++)
            {
                var on = i < _entries.Count && set.Contains(_entries[i].Name) && !_entries[i].Item.IsParent;
                if (on && start < 0) start = i;
                if (!on && start >= 0) { _list.SelectRange(new Microsoft.UI.Xaml.Data.ItemIndexRange(start, (uint)(i - start))); start = -1; }
            }
        }
        _batching--;
        UpdateStatus();
    }

    public void SelectMask(FileMask mask, bool select, bool directories)
    {
        var names = SelectedNames().ToHashSet();
        foreach (var e in _entries.Where(e => !e.Item.IsParent && (directories || !e.Item.IsDirectory) && mask.Matches(e.Item))) if (select) names.Add(e.Name); else names.Remove(e.Name);
        SelectNames(names);
    }

    public void SelectAll() => SelectNames(_entries.Select(e => e.Name).ToHashSet());
    public void InvertSelection() { var now = SelectedNames().ToHashSet(); SelectNames(_entries.Select(e => e.Name).Where(n => !now.Contains(n)).ToHashSet()); }
    public void SaveSelection() { if (State != null) State.SavedSelection = [.. SelectedNames()]; }
    public void RestoreSelection() { if (State != null) SelectNames(State.SavedSelection); }

    private void UpdateStatus() { if (_batching == 0) UpdateStatus(null); }
    private void UpdateStatus(string? text)
    {
        if (text != null) { _status.Text = L.T(text); return; }
        var all = _entries.Where(e => !e.Item.IsParent).ToList();
        var selected = _list.SelectedItems.OfType<FileEntry>().Where(e => !e.Item.IsParent).ToList();
        _status.Text = L.F($"{ColumnLayout.ShortSize(selected.Sum(e => e.Size))} of {ColumnLayout.ShortSize(all.Sum(e => e.Size))} in {selected.Count} of {all.Count}");
    }

    public string StatusText => _status.Text;

    public void SetDirectorySize(FileItem item, long size)
    {
        if (State != null) State.DirectorySizes[item.FullPath] = size;
        if (_entries.Find(e => e.Item.FullPath == item.FullPath) is { } entry) { entry.DirectorySize = size; entry.Refresh(); }
        UpdateStatus();
    }

    private FileEntry? EntryAt(object source)
    {
        for (var o = source as DependencyObject; o != null && o != _list; o = VisualTreeHelper.GetParent(o)) if (o is ListViewItem item) return _list.ItemFromContainer(item) as FileEntry;
        return null;
    }

    private void OnRightTapped(object sender, RightTappedRoutedEventArgs e)
    {
        _main.Activate(this);
        if (EntryAt(e.OriginalSource) is { } entry)
        {
            if (!_list.SelectedItems.Contains(entry)) _list.SelectedItem = entry;
            _main.FileMenu(this).ShowAt(_list, e.GetPosition(_list));
        }
        else { _list.SelectedItems.Clear(); _main.DirectoryMenu(this).ShowAt(_list, e.GetPosition(_list)); }
        e.Handled = true;
    }

    private static bool Down(VirtualKey key) => InputKeyboardSource.GetKeyStateForCurrentThread(key).HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);

    private void OnListKey(object sender, KeyRoutedEventArgs e)
    {
        if (e.OriginalSource is TextBox) return;
        var (ctrl, shift, alt) = (Down(VirtualKey.Control), Down(VirtualKey.Shift), Down(VirtualKey.Menu));
        if (ctrl || alt) return;
        switch (e.Key)
        {
            case VirtualKey.Enter when !shift && Focused is { } entry: e.Handled = true; _ = _main.OpenEntryAsync(this, entry); break;
            case VirtualKey.Back: e.Handled = true; if (Fs.GetParent(Path) is { } parent) _ = NavigateAsync(parent); break;
            case VirtualKey.Tab when !_main.OnePanel: e.Handled = true; Other.FocusList(); break;
            case VirtualKey.Insert when !shift: e.Handled = true; MarkAndAdvance(); break;
            case VirtualKey.Space when _typed.Length == 0 || Environment.TickCount64 - _typedAt > 1000:
                e.Handled = true;
                if (Focused is { Item: { IsDirectory: true, IsParent: false } folder }) _ = _main.CalculateSizesAsync(this, [folder]);
                break;
        }
    }

    /// <summary>Norton-style marking: toggles the current file and moves on.</summary>
    private void MarkAndAdvance()
    {
        if (Focused is not { } entry) return;
        if (!entry.Item.IsParent) { if (_list.SelectedItems.Contains(entry)) _list.SelectedItems.Remove(entry); else _list.SelectedItems.Add(entry); }
        var next = Math.Min(_entries.Count - 1, _entries.IndexOf(entry) + 1);
        _list.ScrollIntoView(_entries[next]);
        _list.UpdateLayout();
        (_list.ContainerFromIndex(next) as Control)?.Focus(FocusState.Keyboard);
    }

    public void ToggleFocused() => MarkAndAdvance();

    /// <summary>Typing jumps to the file that starts with the typed text.</summary>
    private void OnCharacter(UIElement sender, CharacterReceivedRoutedEventArgs e)
    {
        if (e.OriginalSource is TextBox || char.IsControl(e.Character) || Down(VirtualKey.Control) || Down(VirtualKey.Menu) || e.Character is '+' or '-' or '*') return;
        var now = Environment.TickCount64;
        _typed = now - _typedAt > 1000 ? e.Character.ToString() : _typed + e.Character;
        _typedAt = now;
        var start = Focused is { } f ? _entries.IndexOf(f) : 0;
        // Repeating one letter walks through the matches.
        var walk = _typed.Length > 1 && _typed.All(c => c == _typed[0]);
        var text = walk ? _typed[..1] : _typed;
        for (var i = 0; i < _entries.Count; i++)
        {
            var entry = _entries[(start + i + (_typed.Length == 1 || walk ? 1 : 0)) % _entries.Count];
            if (!entry.Name.StartsWith(text, StringComparison.CurrentCultureIgnoreCase)) continue;
            FocusEntry(entry);
            break;
        }
        e.Handled = true;
    }

    public void FocusEntry(FileEntry entry)
    {
        _list.SelectedItem = entry;
        _list.ScrollIntoView(entry);
        _list.UpdateLayout();
        (_list.ContainerFromItem(entry) as Control)?.Focus(FocusState.Programmatic);
    }

    public void BeginRename()
    {
        if (Focused is not { Item.IsParent: false } entry) return;
        _list.ScrollIntoView(entry);
        _list.UpdateLayout();
        if (Settings.Thumbnails || (_list.ContainerFromItem(entry) as ListViewItem)?.ContentTemplateRoot is not FileRow row) { _ = RenameByDialogAsync(entry); return; }
        row.BeginRename();
    }

    private async Task RenameByDialogAsync(FileEntry entry) { if (await Messages.InputAsync(_main, "Rename", "New name:", entry.Name) is { } name && name != entry.Name) RaiseRename(entry, name); }
    internal void RaiseRename(FileEntry entry, string name) => _ = _main.RenameAsync(this, entry.Item, name);

    // ---- Drag and drop ----

    /// <summary>The panel a drag started in, while it lasts; other programs' drags leave it null.</summary>
    public static FilePanel? DragSource { get; private set; }
    private static List<FileItem> _dragged = [];
    private bool _dropMoves;

    private void OnDragStarting(object sender, DragItemsStartingEventArgs e)
    {
        var items = e.Items.OfType<FileEntry>().Where(i => !i.Item.IsParent).Select(i => i.Item).ToList();
        if (items.Count == 0) { e.Cancel = true; return; }
        (DragSource, _dragged) = (this, items);
        // Other programs get copies of the server's files, so they must not promise to move them. Our own panels can: see OnDragOver.
        e.Data.RequestedOperation = IsLocal ? DataPackageOperation.Copy | DataPackageOperation.Move : DataPackageOperation.Copy;
        FileOffer.Fill(e.Data, _main.Fetch(this, items));
    }

    private void OnDragOver(object sender, DragEventArgs e)
    {
        var entry = EntryAt(e.OriginalSource);
        _dropTarget = entry?.Item.IsDirectory == true ? entry : null;
        if (DragSource == null && !e.DataView.Contains(StandardDataFormats.StorageItems)) { e.AcceptedOperation = DataPackageOperation.None; return; }
        // Dropping a file onto its own folder does nothing.
        if (DragSource == this && _dropTarget == null) { e.AcceptedOperation = DataPackageOperation.None; return; }
        var move = e.Modifiers.HasFlag(Windows.ApplicationModel.DataTransfer.DragDrop.DragDropModifiers.Shift) || (DragSource == this && !e.Modifiers.HasFlag(Windows.ApplicationModel.DataTransfer.DragDrop.DragDropModifiers.Control));
        if (DragSource == null) move &= e.AllowedOperations.HasFlag(DataPackageOperation.Move);
        _dropMoves = move;
        e.AcceptedOperation = move && e.AllowedOperations.HasFlag(DataPackageOperation.Move) ? DataPackageOperation.Move : DataPackageOperation.Copy;
        e.DragUIOverride.Caption = (_dropTarget == null ? Path : _dropTarget.Name) is var place && move ? L.F($"Move to {place}") : L.F($"Copy to {place}");
    }

    private async void OnDrop(object sender, DragEventArgs e)
    {
        var target = _dropTarget?.Item.FullPath ?? Path;
        var move = _dropMoves;
        // The files that are dragged need not be the selected ones.
        if (DragSource is { } source) { await _main.DropAsync(source, _dragged, this, target, move); return; }
        var deferral = e.GetDeferral();
        IReadOnlyList<string> paths;
        try { paths = [.. (await e.DataView.GetStorageItemsAsync()).Select(i => i.Path).Where(p => p.Length > 0)]; }
        finally { deferral.Complete(); }
        await _main.DropPathsAsync(paths, this, target, move);
    }

    // ---- Tree ----

    private sealed record TreePath(string Path, string Name) : ITreeEntry { public string Text => Name; public string Glyph => "\uE8B7"; public override string ToString() => Name; }

    private TreeViewNode Node(string path, string? name = null) => new() { Content = new TreePath(path, name ?? Fs.GetName(path)), HasUnrealizedChildren = true };

    private async Task FillNodeAsync(TreeViewNode node)
    {
        if (!node.HasUnrealizedChildren || node.Content is not TreePath folder || State == null) return;
        var state = State;
        try
        {
            var items = state.Session == null ? await LocalFileSystem.Instance.ListAsync(folder.Path) : await state.Session.ListAsync(folder.Path, false);
            if (state != State || !node.HasUnrealizedChildren) return;
            foreach (var i in items.Where(i => i.IsDirectory && !i.IsParent && i.Name != "." && (App.Config.Settings.ShowHiddenFiles || !i.Hidden)).OrderBy(i => i.Name, Comparer<string>.Create(ColumnLayout.CompareNames))) node.Children.Add(Node(i.FullPath, i.Name));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } // shown as an empty folder
        node.HasUnrealizedChildren = false;
    }

    private async Task SyncTreeAsync()
    {
        if (_tree.RootNodes.Count == 0)
        {
            if (IsLocal) foreach (var d in DriveInfo.GetDrives()) _tree.RootNodes.Add(Node(d.Name, d.Name.TrimEnd('\\')));
            else _tree.RootNodes.Add(Node("/", State!.Session!.Data.DisplayName));
        }
        var path = Path;
        var chain = new List<string>();
        for (var p = path; p != null; p = Fs.GetParent(p)) chain.Insert(0, p);
        var nodes = _tree.RootNodes;
        TreeViewNode? last = null;
        foreach (var step in chain)
        {
            if (nodes.FirstOrDefault(n => n.Content is TreePath t && Same(t.Path, step)) is not { } node) break;
            if (last != null) last.IsExpanded = true;
            last = node;
            if (step != path) await FillNodeAsync(node);
            if (Path != path) return;
            nodes = node.Children;
        }
        if (last != null) _tree.SelectedNode = last;
    }
}

/// <summary>An invisible handle that reports dragging in one direction and shows the resize cursor.</summary>
public sealed partial class SizeGrip : Grid
{
    public event Action? DragStarted;
    /// <summary>Distance since the last event.</summary>
    public event Action<double>? DragDelta;
    public event Action? DragCompleted;
    private double? _last;

    public SizeGrip(bool vertical = false)
    {
        Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
        ProtectedCursor = InputSystemCursor.Create(vertical ? InputSystemCursorShape.SizeNorthSouth : InputSystemCursorShape.SizeWestEast);
        double At(Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e) { var p = e.GetCurrentPoint(null).Position; return vertical ? p.Y : p.X; }
        PointerPressed += (_, e) => { if (!CapturePointer(e.Pointer)) return; e.Handled = true; _last = At(e); DragStarted?.Invoke(); };
        PointerMoved += (_, e) =>
        {
            if (_last is not { } last) return;
            var x = At(e);
            _last = x;
            e.Handled = true;
            if (x != last) DragDelta?.Invoke(x - last);
        };
        PointerReleased += (_, e) => { e.Handled = true; ReleasePointerCapture(e.Pointer); };
        PointerCaptureLost += (_, _) => { if (_last == null) return; _last = null; DragCompleted?.Invoke(); };
    }
}

public static class Colors
{
    public static Windows.UI.Color FromRgb(int rgb) => Microsoft.UI.ColorHelper.FromArgb(255, (byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb);
}
