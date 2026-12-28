using Microsoft.UI.Input;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using SuperSFTP.Core;
using SuperSFTP.Core.Config;
using SuperSFTP.Core.FileSystems;
using SuperSFTP.Core.Transfer;
using SuperSFTP.Dialogs;
using SuperSFTP.Panels;
using SuperSFTP.Terminals;
using SuperSFTP.Ui;
using Windows.Graphics;
using Windows.System;

namespace SuperSFTP.Main;

public sealed partial class MainWindow : Window
{
    private readonly Grid _root = new();
    private readonly ToolStrip _toolbar = new();
    private readonly Border _toolbarHost;
    private readonly MenuBar _menu = new() { VerticalAlignment = VerticalAlignment.Center };
    private readonly TabView _tabs = new() { IsAddTabButtonVisible = false, TabWidthMode = TabViewWidthMode.SizeToContent, CloseButtonOverlayMode = TabViewCloseButtonOverlayMode.OnPointerOver, CanReorderTabs = true, AllowDrop = true, VerticalAlignment = VerticalAlignment.Top };
    private readonly TitleBar _titleBar;
    private readonly TrayIcon _tray;
    private readonly Grid _content = new();
    private readonly Grid _panels = new() { Margin = new Thickness(8) };
    private readonly SizeGrip _splitter = new() { HorizontalAlignment = HorizontalAlignment.Stretch, VerticalAlignment = VerticalAlignment.Stretch };
    private readonly QueueView _queueView;
    private readonly TerminalPanel _terminals;
    private readonly Grid _commandLine = new() { Margin = new Thickness(16, 0, 8, 8), ColumnSpacing = 8 };
    private readonly AutoSuggestBox _commandBox = new();
    private readonly TextBlock _commandPrompt = new() { VerticalAlignment = VerticalAlignment.Center };
    private readonly ToolStrip _functionKeys = new() { Margin = new Thickness(8, 0, 8, 4) };
    private readonly Grid _statusBar = new() { Height = 28, ColumnSpacing = 24, Padding = new Thickness(16, 0, 16, 4) };
    private readonly TextBlock _statusText = new() { VerticalAlignment = VerticalAlignment.Center, FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly TextBlock _statusProtocol = new() { VerticalAlignment = VerticalAlignment.Center, FontSize = 12 };
    private readonly TextBlock _statusTime = new() { VerticalAlignment = VerticalAlignment.Center, FontSize = 12 };
    private ComboBox _presets = new();
    private bool _loadingPresets, _switching, _closing;
    private int _busy;
    // A field, because a timer that nothing refers to is collected and stops.
    private readonly Microsoft.UI.Dispatching.DispatcherQueueTimer _clock;

    public CommandTools Tools { get; }
    public FilePanel Left { get; }
    public FilePanel Right { get; }
    public FilePanel ActivePanel { get; private set; }
    public TransferQueue Queue { get; }
    public List<SessionTab> Tabs { get; } = [];
    public new SessionTab? Current { get; private set; }
    public nint Handle { get; }
    public bool IsBusy => _busy > 0;
    private static AppSettings Settings => App.Config.Settings;

    public MainWindow()
    {
        Handle = WinRT.Interop.WindowNative.GetWindowHandle(this);
        _titleBar = Theme.Dress(this, "SuperSFTP");
        Title = "SuperSFTP";
        Queue = new TransferQueue(App.Config);
        Tools = new CommandTools(() => ActivePanel!, RunAsync);
        RegisterCommands();
        Left = new FilePanel(this, true);
        Right = new FilePanel(this, false);
        ActivePanel = Left;
        _queueView = new QueueView(this);
        _terminals = new TerminalPanel(this);
        Tools.Start();
        _toolbarHost = new Border { Child = _toolbar, Padding = new Thickness(8, 0, 8, 4) };
        BuildLayout();
        BuildToolbar();
        BuildMenu();
        ApplySettings();
        Theme.Apply(this);
        RestoreBounds();
        AppWindow.Closing += OnClosing;
        Closed += (_, _) => FileOffer.Withdraw();
        _tray = new TrayIcon(this, () => [Tools.Item("Restore"), new MenuFlyoutSeparator(), Tools.Item("SiteManager"), Tools.Item("Preferences"), new MenuFlyoutSeparator(), Tools.Item("Quit")]);
        AppWindow.Changed += (_, _) =>
        {
            if (!Settings.MinimizeToTray || !AppWindow.IsVisible || AppWindow.Presenter is not OverlappedPresenter { State: OverlappedPresenterState.Minimized }) return;
            AppWindow.Hide();
            _tray.Show(Title);
        };
        App.Config.SitesChanged += () => DispatcherQueue.TryEnqueue(BuildMenu);
        Activated += (_, e) => { if (e.WindowActivationState != WindowActivationState.Deactivated) _root.RequestedTheme = Theme.Current; };
        _clock = DispatcherQueue.CreateTimer();
        _clock.Interval = TimeSpan.FromSeconds(1);
        _clock.Tick += (_, _) => Tick();
        _clock.Start();
    }

    // ---- Layout ----

    private void BuildLayout()
    {
        var star = new GridLength(1, GridUnitType.Star);
        static void Put(Grid into, FrameworkElement e, GridLength height) { Grid.SetRow(e, into.RowDefinitions.Count); into.RowDefinitions.Add(new() { Height = height }); into.Children.Add(e); }
        Put(_root, _titleBar, GridLength.Auto);
        Put(_root, _menu, GridLength.Auto);
        Put(_root, _toolbarHost, GridLength.Auto);
        _tabs.TabStripFooter = NewTabButton();
        _tabs.SelectionChanged += async (_, _) => { if (!_switching && _tabs.SelectedItem is TabViewItem { Tag: SessionTab tab }) await SwitchAsync(tab); };
        _tabs.TabCloseRequested += async (_, e) => { if (e.Tab.Tag is SessionTab tab) await CloseTabAsync(tab); };
        _tabs.TabDragCompleted += (_, _) => { var order = _tabs.TabItems.OfType<TabViewItem>().Select(t => (SessionTab)t.Tag).ToList(); Tabs.Clear(); Tabs.AddRange(order); };
        Put(_root, _tabs, GridLength.Auto);
        // The page of the selected tab, in the colour TabView gives that tab.
        _content.SetBrush("LayerFillColorDefaultBrush");
        Put(_root, _content, star);

        Settings.PanelSplit = Math.Clamp(Settings.PanelSplit, 0.1, 0.9);
        for (var i = 0; i < 3; i++) _panels.ColumnDefinitions.Add(new());
        Grid.SetColumn(_splitter, 1);
        _splitter.DragDelta += change =>
        {
            var width = _panels.ActualWidth;
            if (width <= 0) return;
            Split(Math.Clamp(Settings.PanelSplit + change / width, 0.15, 0.85));
        };
        _splitter.DoubleTapped += (_, _) => Split(0.5);
        _panels.Children.Add(Left);
        _panels.Children.Add(_splitter);
        _panels.Children.Add(Right);
        Put(_content, _panels, star);
        Put(_content, _queueView, GridLength.Auto);
        Put(_content, _terminals, GridLength.Auto);
        _content.SizeChanged += (_, _) => DispatcherQueue.TryEnqueue(() => { if (_terminals.IsOpen) _terminals.FitHeight(); });

        _commandLine.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        _commandLine.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        _commandLine.Children.Add(_commandPrompt);
        Grid.SetColumn(_commandBox, 1);
        _commandLine.Children.Add(_commandBox);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(_commandBox, L.T("Command line"));
        _commandBox.GotFocus += (_, _) => _commandBox.ItemsSource = Settings.CommandHistory;
        _commandBox.QuerySubmitted += async (_, _) => await RunCommandLineAsync();
        Put(_content, _commandLine, GridLength.Auto);
        Put(_content, _functionKeys, GridLength.Auto);

        _statusBar.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        _statusBar.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        _statusBar.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        Grid.SetColumn(_statusProtocol, 1);
        Grid.SetColumn(_statusTime, 2);
        _statusBar.Children.Add(_statusText);
        _statusBar.Children.Add(_statusProtocol);
        _statusBar.Children.Add(_statusTime);
        _statusProtocol.DoubleTapped += async (_, _) => await RunAsync("SessionInfo", ActivePanel);
        Put(_content, _statusBar, GridLength.Auto);
        Content = _root;
        SetTitleBar(_titleBar);
        _root.PreviewKeyDown += OnKey;
        Left.SelectionChanged += Tools.Update;
        Right.SelectionChanged += Tools.Update;
        Left.Navigated += OnNavigated;
        Right.Navigated += OnNavigated;
    }

    public double PanelsHeight => _panels.ActualHeight;

    private void Split(double left)
    {
        Settings.PanelSplit = left;
        ArrangePanels();
    }

    /// <summary>Whether only the remote panel is on screen. A tab with two local folders always shows both.</summary>
    public bool OnePanel => Settings.ExplorerInterface && Current?.Session != null;
    private bool? _onePanel;

    private void ArrangePanels()
    {
        var one = OnePanel;
        var shown = one ? Visibility.Collapsed : Visibility.Visible;
        Left.Visibility = _splitter.Visibility = shown;
        for (var i = 0; i < 3; i += 2) _panels.ColumnDefinitions[i].MinWidth = one ? 0 : 150;
        var remote = Grid.GetColumn(Right);
        _panels.ColumnDefinitions[1].Width = new GridLength(one ? 0 : 8);
        _panels.ColumnDefinitions[0].Width = new GridLength(one ? remote == 0 ? 1 : 0 : Settings.PanelSplit, GridUnitType.Star);
        _panels.ColumnDefinitions[2].Width = new GridLength(one ? remote == 2 ? 1 : 0 : 1 - Settings.PanelSplit, GridUnitType.Star);
        if (one == _onePanel) return;
        _onePanel = one;
        Tools.Change("Copy", one ? "Download…" : "Copy…", one ? "\uE896" : "\uE8C8");
        Tools.Change("CopyQueue", one ? "Download in Background…" : "Copy in Background…", "\uE896");
        Tools.Change("Move", one ? "Download and Delete…" : "Move…", "\uE8DE");
        BuildMenu();
        BuildToolbar();
        BuildFunctionKeys();
        Right.ReadSettings();
        if (one) Activate(Right);
    }

    public void ApplySettings()
    {
        static Visibility V(bool on) => on ? Visibility.Visible : Visibility.Collapsed;
        _root.RequestedTheme = Theme.Current;
        Theme.Apply(this);
        Grid.SetColumn(Left, Settings.SwapPanels ? 2 : 0);
        Grid.SetColumn(Right, Settings.SwapPanels ? 0 : 2);
        _commandLine.Visibility = V(Settings.ShowCommandLine);
        _functionKeys.Visibility = V(Settings.ShowFunctionKeys);
        _statusBar.Visibility = V(Settings.ShowStatusBar);
        _tabs.Visibility = V(Settings.ShowTabs);
        BuildToolbar();
        BuildFunctionKeys();
        Left.ReadSettings();
        Right.ReadSettings();
        ArrangePanels();
        _queueView.ApplyVisibility();
        _terminals.ReadSettings();
        Tools.Update();
    }

    private void BuildFunctionKeys()
    {
        _functionKeys.Children.Clear();
        foreach (var (key, id) in new[] { ("F2", "Rename"), ("F4", "Edit"), ("F5", "Copy"), ("F6", "Move"), ("F7", "NewDirectory"), ("F8", "Delete"), ("F9", "Properties"), ("F10", "Quit") })
            _functionKeys.Add(Tools.Button(id, null, label: true, text: $"{key} {Tools.All[id].Text.TrimEnd('.', '…')}"));
    }

    private bool Shows(string toolbar) => !Settings.HiddenToolbars.Contains(toolbar);

    private void BuildToolbar()
    {
        _toolbar.Children.Clear();
        if (Shows("Commands"))
            _toolbar.Add(Tools.Button("CompareDirectories"), Tools.Button("KeepUpToDate"), Tools.Button("Synchronize", label: true)).Separator().Add(Tools.Button("Terminal"), Tools.Button("Putty")).Separator().Add(Tools.Button("SynchronizeBrowsing")).Separator();
        if (Shows("Preferences")) _toolbar.Add(Tools.Button("Preferences"), Tools.Drop("QueueToggle", null, ["QueueShow", "QueueHideWhenEmpty", "QueueHide", "-", "QueueProcess", "-", "QueueIdle", "QueueDisconnect", "QueueSleep", "QueueShutDown"], label: true, text: "Queue")).Separator();
        if (Shows("Transfer"))
        {
            _toolbar.Add(new TextBlock { Text = L.T("Transfer settings"), Margin = new Thickness(8, 6, 8, 0) });
            _presets = new ComboBox { MinWidth = 160, Margin = new Thickness(0, 0, 4, 0), IsTabStop = false };
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(_presets, L.T("Transfer settings preset"));
            FillPresets();
            _presets.SelectionChanged += async (_, _) =>
            {
                if (_loadingPresets) return;
                if (_presets.SelectedIndex == _presets.Items.Count - 1) { FillPresets(); await ShowPreferencesAsync("Presets"); return; }
                Settings.SelectedPreset = _presets.SelectedIndex <= 0 ? "" : (string)_presets.SelectedItem;
                App.Config.SaveSettings();
            };
            _toolbar.Add(_presets).Separator();
        }
        if (Shows("Sessions")) _toolbar.Add(Tools.Button("SiteManager"), Tools.Button("SaveSession"), Tools.Button("DuplicateTab"), Tools.Button("ReconnectSession")).Separator();
        if (Shows("Sort")) _toolbar.Add(Tools.Button("SortName"), Tools.Button("SortExt"), Tools.Button("SortSize"), Tools.Button("SortChanged"), Tools.Button("SortRights")).Separator();
        if (Shows("CustomCommands")) foreach (var c in Settings.CustomCommands) { var b = new Button { Style = (Style)Application.Current.Resources["ToolButton"], Content = c.Name.TrimEnd('.') }; ToolTipService.SetToolTip(b, c.Command); b.Click += async (_, _) => await GuardAsync(() => RunCustomCommandAsync(c, ActivePanel)); _toolbar.Add(b); }
        _toolbarHost.Visibility = _toolbar.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void FillPresets()
    {
        _loadingPresets = true;
        _presets.Items.Clear();
        _presets.Items.Add(L.T("Default"));
        foreach (var p in Settings.Presets) _presets.Items.Add(p.Name);
        _presets.Items.Add(L.T("Configure…"));
        _presets.SelectedIndex = Math.Max(0, Settings.Presets.FindIndex(p => p.Name == Settings.SelectedPreset) + 1);
        _loadingPresets = false;
    }

    private void RestoreBounds()
    {
        var b = Settings.WindowBounds;
        var scale = Native.GetDpiForWindow(Handle) / 96.0;
        var size = b is [_, _, > 300, > 200] ? new SizeInt32(b[2], b[3]) : new SizeInt32((int)(1440 * scale), (int)(940 * scale));
        var area = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary).WorkArea;
        size = new(Math.Min(size.Width, area.Width), Math.Min(size.Height, area.Height));
        AppWindow.Resize(size);
        if (b.Length == 4 && DisplayArea.GetFromPoint(new(b[0] + 50, b[1] + 10), DisplayAreaFallback.None) != null) AppWindow.Move(new(b[0], b[1]));
        else AppWindow.Move(new(area.X + (area.Width - size.Width) / 2, area.Y + (area.Height - size.Height) / 2));
        if (Settings.WindowMaximized) ((OverlappedPresenter)AppWindow.Presenter).Maximize();
    }

    private void SaveBounds()
    {
        var presenter = (OverlappedPresenter)AppWindow.Presenter;
        Settings.WindowMaximized = presenter.State == OverlappedPresenterState.Maximized;
        if (presenter.State == OverlappedPresenterState.Restored) Settings.WindowBounds = [AppWindow.Position.X, AppWindow.Position.Y, AppWindow.Size.Width, AppWindow.Size.Height];
    }

    // ---- State ----

    public bool IsTyping => Content.XamlRoot != null && FocusManager.GetFocusedElement(Content.XamlRoot) is TextBox or PasswordBox;

    public void Activate(FilePanel panel)
    {
        if (OnePanel) panel = Right;
        ActivePanel = panel;
        Left.ShowActive(panel == Left);
        Right.ShowActive(panel == Right);
        UpdateStatus();
        Tools.Update();
    }

    private void OnNavigated() { UpdateTitle(); UpdateStatus(); Tools.Update(); }

    private void UpdateTitle()
    {
        if (Current == null) { Title = _titleBar.Title = "SuperSFTP"; return; }
        Title = (Settings.FullPathInTitle ? ActivePanel.Path + " – " : "") + (Current.Session == null ? Current.Left.Path.Length > 0 ? Current.Title : "Local" : $"{Current.Title}") + " – SuperSFTP";
        _titleBar.Title = Title;
        foreach (var item in _tabs.TabItems.OfType<TabViewItem>()) if (item.Tag is SessionTab t) DressTab(item, t);
    }

    private void UpdateStatus()
    {
        var prompt = ActivePanel.IsLocal ? ActivePanel.Path + ">" : (Current?.Session?.Data.UserName ?? "") + ":" + ActivePanel.Path + (Current?.Session?.Data.UserName == "root" ? " #" : " $");
        _commandPrompt.Text = prompt;
        _statusProtocol.Text = Current?.Session is { } s ? s.IsConnected ? s.FileSystem.Description : L.T("Disconnected") : "";
        if (Current?.Session == null) _statusTime.Text = "";
    }

    /// <summary>Brings the window back from the notification area, or to the front.</summary>
    public void Restore()
    {
        _tray.Hide();
        AppWindow.Show();
        if (AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Minimized } p) p.Restore();
        Activate();
        Native.SetForegroundWindow(Handle);
    }

    public void SetStatus(string text) => _statusText.Text = L.T(text);

    private void Tick()
    {
        if (Current?.Session is { IsConnected: true } && _connectedAt.TryGetValue(Current.Session, out var since)) _statusTime.Text = (DateTime.UtcNow - since).ToString(@"h\:mm\:ss", System.Globalization.CultureInfo.InvariantCulture);
        if (UpdateChecker.Feed.Length > 0 && Settings.UpdateCheckDays > 0 && !IsBusy && Tabs.Count > 0 && !_checkedForUpdates && DateTime.UtcNow - Settings.LastUpdateCheck > TimeSpan.FromDays(Settings.UpdateCheckDays))
        {
            _checkedForUpdates = true;
            _ = GuardAsync(() => CheckForUpdatesAsync(quiet: true));
        }
        Queue.Expire();
        _queueView.Refresh();
        if (Settings.RefreshRemotePanelSeconds > 0 && !IsBusy && (!IsTyping || _terminals.HasKeyboard) && Current?.Session is { IsConnected: true } && ++_sinceRefresh >= Settings.RefreshRemotePanelSeconds) { _sinceRefresh = 0; _ = Right.RefreshAsync(quiet: true); }
    }
    private int _sinceRefresh;
    private bool _checkedForUpdates;

    // ---- Commands ----

    /// <summary>Runs something the user asked for, and shows what goes wrong instead of losing it.</summary>
    public async Task GuardAsync(Func<Task> action)
    {
        _busy++;
        try { await action(); }
        catch (OperationCanceledException) { }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or FormatException or ArgumentException or InvalidOperationException or NotSupportedException or System.ComponentModel.Win32Exception or System.Security.Cryptography.CryptographicException)
        {
            if (!AppWindow.IsVisible) Restore();
            await Messages.ErrorAsync(this, e.Message, e.InnerException is { } inner && inner.Message != e.Message ? inner.Message : null);
        }
        finally { _busy--; Tools.Update(); UpdateStatus(); }
    }

    private Task RunAsync(string id, FilePanel panel)
    {
        var command = Tools.All[id];
        return command.Enabled?.Invoke(panel) == false ? Task.CompletedTask : GuardAsync(() => command.Run(panel));
    }

    private void OnKey(object sender, KeyRoutedEventArgs e)
    {
        static bool Down(VirtualKey k) => InputKeyboardSource.GetKeyStateForCurrentThread(k).HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);
        var (ctrl, shift, alt) = (Down(VirtualKey.Control), Down(VirtualKey.Shift), Down(VirtualKey.Menu));
        var keys = CommandTools.Describe(e.Key, ctrl, shift, alt);
        if (keys.Length == 0) return;
        // The terminal takes every key but those that lead out of it.
        if (_terminals.HasKeyboard && keys is not ("Ctrl+Tab" or "Ctrl+Shift+Tab" or "Ctrl+Shift+T" or "Ctrl+`" or "Ctrl+Shift+`")) return;
        // The key that hides the terminal first goes to it.
        if (keys is "Ctrl+Shift+T" or "Ctrl+`" && _terminals is { IsOpen: true, HasKeyboard: false, Selected: not null }) { e.Handled = true; _terminals.FocusTerminal(); return; }
        // In a text box, plain keys and editing shortcuts belong to the text.
        if (IsTyping && !(e.Key is >= VirtualKey.F1 and <= VirtualKey.F12) && !(ctrl && keys is not ("Ctrl+A" or "Ctrl+C" or "Ctrl+V" or "Ctrl+X" or "Ctrl+Z" or "Ctrl+Y" or "Ctrl+Left" or "Ctrl+Right" or "Ctrl+Shift+Left" or "Ctrl+Shift+Right")) && !(alt && e.Key is not (VirtualKey.Left or VirtualKey.Right))) return;
        if (keys is "Ctrl+Tab" or "Ctrl+Shift+Tab") { e.Handled = true; CycleTab(shift ? -1 : 1); return; }
        if (Tools.Find(keys) is { } command) { e.Handled = true; _ = RunAsync(command.Id, ActivePanel); return; }
        if (Settings.CustomCommands.Find(c => c.Shortcut == keys) is { } custom) { e.Handled = true; _ = GuardAsync(() => RunCustomCommandAsync(custom, ActivePanel)); }
    }

    // ---- Closing ----

    private async void OnClosing(AppWindow sender, AppWindowClosingEventArgs e)
    {
        if (_closing) return;
        e.Cancel = true;
        if (await PrepareCloseAsync()) Exit();
    }

    /// <summary>
    /// Ends the program once sessions, files and settings are taken care of. Closing the windows one by one instead can
    /// make WinUI abort while it shuts down.
    /// </summary>
    private void Exit()
    {
        _closing = true;
        FileOffer.Withdraw();
        Environment.Exit(0);
    }

    private bool _asking;
    private async Task<bool> PrepareCloseAsync()
    {
        if (_asking) return false;
        _asking = true;
        try
        {
            if (Editors.HasUnsaved && !await Messages.ConfirmAsync(this, "Some files are still open in the editor with unsaved changes. Close anyway and lose them?")) return false;
            if (Queue.PendingCount > 0 && !await Messages.ConfirmAsync(this, L.F($"{Queue.PendingCount} background transfer(s) have not finished. Cancel them and exit?"))) return false;
            var open = Tabs.Count(t => t.Session?.IsConnected == true);
            if (open > 0 && Settings.ConfirmClosingSession)
            {
                var (button, never) = await Messages.AskAsync(this, "Confirm", L.F($"Close {open} open session(s) and exit?"), ["Exit", "Save workspace and exit", "Cancel"], checkbox: "Never ask again");
                if (button == 2) return false;
                if (never) Settings.ConfirmClosingSession = false;
                if (button == 1 && !await SaveWorkspaceAsync()) return false;
            }
            if (Settings.AutoSaveWorkspace) StoreWorkspace("Last session", Settings.WorkspaceSavePasswords);
        }
        finally { _asking = false; }
        SaveBounds();
        Settings.LeftPanel.LastDirectory = Left.Path;
        if (Current?.Session == null) Settings.RightLocalPanel.LastDirectory = Right.Path;
        try { App.Config.SaveSettings(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException) { await Messages.ErrorAsync(this, L.F($"The settings could not be saved. {ex.Message}")); }
        AppWindow.Hide();
        _tray.Dispose();
        Editors.CloseAll();
        _terminals.CloseAll();
        await Queue.DisposeAsync();
        foreach (var tab in Tabs) if (tab.Session != null) await tab.Session.DisposeAsync();
        return true;
    }
}
