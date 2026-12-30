using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using SuperSFTP.Core.Config;
using SuperSFTP.Core.Files;
using SuperSFTP.Core.FileSystems;
using SuperSFTP.Main;
using SuperSFTP.Panels;
using SuperSFTP.Ui;

namespace SuperSFTP.Terminals;

/// <summary>The terminals at the bottom of the window. Each has a tab; those of a session appear and close with it.</summary>
public sealed partial class TerminalPanel : UserControl
{
    private const double Smallest = 120;
    private readonly MainWindow _main;
    private readonly TabView _tabs = new() { TabWidthMode = TabViewWidthMode.SizeToContent, CloseButtonOverlayMode = TabViewCloseButtonOverlayMode.OnPointerOver, CanReorderTabs = true, AllowDrop = true, VerticalAlignment = VerticalAlignment.Top };
    private readonly Grid _frame = new() { Margin = new Thickness(8, 0, 8, 8), CornerRadius = new CornerRadius(8), BorderThickness = new Thickness(1) };
    private readonly Grid _screens = new();
    private readonly StackPanel _empty = new() { Spacing = 12, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _emptyText = new() { TextAlignment = TextAlignment.Center };
    /// <summary>The terminal that a session showed last.</summary>
    private readonly System.Runtime.CompilerServices.ConditionalWeakTable<SessionTab, TerminalView> _last = [];
    private bool _changing, _restored;
    private TerminalView? _shown;

    public TerminalPanel(MainWindow main)
    {
        _main = main;
        Visibility = Visibility.Collapsed;
        _tabs.Resources["TabViewBackground"] = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
        _tabs.AddTabButtonClick += (_, _) => Open();
        _tabs.TabCloseRequested += (_, e) => { if (e.Tab.Tag is TerminalView view) Close(view); };
        // The tabs report a selection again once they are first laid out, which must not take the keyboard.
        _tabs.SelectionChanged += (_, _) => { if (!_changing && Selected != _shown) { ShowSelected(); if (Selected is { } view) DispatcherQueue.TryEnqueue(view.FocusInput); } };

        var tools = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 4, 0) };
        foreach (var id in new[] { "TerminalLocal", "TerminalFolder", "TerminalClear" }) tools.Children.Add(_main.Tools.Button(id));
        var hide = new Button { Style = (Style)Application.Current.Resources["ToolButton"], Content = new FontIcon { Glyph = "\uE70D", FontSize = 12 } };
        ToolTipService.SetToolTip(hide, L.T("Hide the terminal (Ctrl+`)"));
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(hide, L.T("Hide the terminal"));
        hide.Click += (_, _) => Hide();
        tools.Children.Add(hide);
        _tabs.TabStripFooter = tools;

        var open = new Button { Content = L.T("New Terminal"), HorizontalAlignment = HorizontalAlignment.Center };
        open.Click += (_, _) => Open();
        _empty.Children.Add(_emptyText);
        _empty.Children.Add(open);
        _screens.Children.Add(_empty);

        _frame.SetBrush("CardBackgroundFillColorDefaultBrush").SetBrush("CardStrokeColorDefaultBrush", border: true);
        _frame.RowDefinitions.Add(new() { Height = GridLength.Auto });
        _frame.RowDefinitions.Add(new() { Height = new GridLength(1, GridUnitType.Star) });
        _frame.Children.Add(_tabs);
        Grid.SetRow(_screens, 1);
        _frame.Children.Add(_screens);

        // The edge above, between the terminal and the panels.
        var grip = new SizeGrip(vertical: true) { Height = 8, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(8, -8, 8, 0) };
        grip.DragDelta += change => SetHeight(_frame.ActualHeight - change);
        grip.DragCompleted += App.Config.SaveSettings;
        grip.DoubleTapped += (_, _) => { SetHeight(new AppSettings().TerminalHeight); App.Config.SaveSettings(); };
        var all = new Grid();
        all.Children.Add(_frame);
        all.Children.Add(grip);
        Content = all;
    }

    private void SetHeight(double height) { App.Config.Settings.TerminalHeight = height; FitHeight(); App.Config.Settings.TerminalHeight = _frame.Height; }

    /// <summary>Leaves the panels some room, also when the window is made smaller.</summary>
    public void FitHeight()
    {
        var most = Math.Max(Smallest, _main.PanelsHeight + (IsOpen ? _frame.ActualHeight : 0) - 200);
        _frame.Height = Math.Clamp(App.Config.Settings.TerminalHeight, Smallest, most);
    }

    private void Open() => _ = _main.GuardAsync(() => { New(); return Task.CompletedTask; });

    private IEnumerable<TerminalView> Views => _tabs.TabItems.OfType<TabViewItem>().Select(t => (TerminalView)t.Tag);
    public TerminalView? Selected => (_tabs.SelectedItem as TabViewItem)?.Tag as TerminalView;
    public bool IsOpen => Visibility == Visibility.Visible;
    public bool HasKeyboard => IsOpen && Selected is { HasKeyboard: true };

    // ---- Showing ----

    /// <summary>Whether the shell of a tab runs on its server. Other protocols have none, and get one of this computer.</summary>
    private static bool IsRemote(SessionTab? tab) => tab?.Session?.Data.IsSsh == true;
    private static bool Belongs(TerminalView view, SessionTab? tab) => IsRemote(tab) ? view.Tab == tab : view.Tab == null;

    /// <summary>Shows the panel with the first tab of the window when it was open the last time. The keyboard stays where it is.</summary>
    public void Restore()
    {
        if (_restored) return;
        _restored = true;
        if (App.Config.Settings.TerminalOpen && !IsOpen) _ = _main.GuardAsync(() => { New(focus: false); return Task.CompletedTask; });
    }

    private static void Remember(bool open)
    {
        if (App.Config.Settings.TerminalOpen == open) return;
        App.Config.Settings.TerminalOpen = open;
        App.Config.SaveSettings();
    }

    public void Show()
    {
        if (!IsOpen) FitHeight();
        Visibility = Visibility.Visible;
        Follow();
        if (Selected == null) New(); else FocusTerminal();
        _main.Tools.Update();
        Remember(true);
    }

    public void Hide()
    {
        Collapse();
        Remember(false);
    }

    private void Collapse()
    {
        var focused = HasKeyboard;
        Visibility = Visibility.Collapsed;
        ShowSelected();
        if (focused) _main.ActivePanel.FocusList();
        _main.Tools.Update();
    }

    public void FocusTerminal() => Selected?.FocusInput();

    /// <summary>Shows a terminal of the session whose tab is in front, so that nothing is typed into the wrong server.</summary>
    public void Follow()
    {
        var tab = _main.Current;
        if (Selected is not { } now || !Belongs(now, tab))
            Choose(tab != null && _last.TryGetValue(tab, out var last) && Views.Contains(last) ? last : Views.FirstOrDefault(v => Belongs(v, tab)));
        ShowSelected();
    }

    private void Choose(TerminalView? view)
    {
        _changing = true;
        _tabs.SelectedItem = view == null ? null : _tabs.TabItems.OfType<TabViewItem>().First(t => ReferenceEquals(t.Tag, view));
        _changing = false;
    }

    private void ShowSelected()
    {
        var selected = _shown = Selected;
        foreach (var view in Views) view.Show(IsOpen && view == selected);
        _empty.Visibility = selected == null ? Visibility.Visible : Visibility.Collapsed;
        _emptyText.Text = IsRemote(_main.Current) ? L.F($"No terminal is open on {_main.Current!.Title}.") : L.T("No terminal is open on this computer.");
        if (selected != null && _main.Current is { } tab && Belongs(selected, tab)) _last.AddOrUpdate(tab, selected);
        _main.Tools.Update();
    }

    public void ReadSettings()
    {
        foreach (var view in Views) view.ReadSettings();
        foreach (var item in _tabs.TabItems.OfType<TabViewItem>()) Dress(item);
    }

    private static void Dress(TabViewItem item)
    {
        var view = (TerminalView)item.Tag;
        var glyph = view.Tab == null ? "\uE756" : "\uE968";
        item.Header = view.Caption;
        item.IconSource = new FontIconSource { Glyph = glyph, Foreground = view.Tab is { Color: not 0 } tab ? new SolidColorBrush(Colors.FromRgb(tab.Color)) : IconTint.BrushFor(glyph) };
        ToolTipService.SetToolTip(item, view.ShellTitle.Length > 0 ? view.ShellTitle : view.Caption);
    }

    // ---- Opening and closing ----

    /// <summary>Opens a terminal where the active tab is, or on this computer.</summary>
    public void New(bool local = false, bool focus = true)
    {
        var tab = _main.Current;
        if (local || !IsRemote(tab)) OpenLocal(focus); else OpenRemote(tab!, focus);
    }

    private void OpenRemote(SessionTab tab, bool focus)
    {
        var session = tab.Session!;
        Add(new TerminalView(_main, Unused(tab.Title), tab, async (columns, rows) =>
        {
            if (!await _main.EnsureConnectedAsync(session)) throw new OperationCanceledException(L.T("The session is disconnected."));
            // A shell begins in the home directory by itself.
            var folder = tab.Right.Path.Length > 0 && tab.Right.Path != session.HomeDirectory ? tab.Right.Path : null;
            return await Task.Run(() => session.FileSystem.OpenShellAsync(folder, columns, rows));
        }, folder => $" cd {RemotePath.ShellQuote(folder)}"), focus);
    }

    private string LocalFolder => _main.ActivePanel.IsLocal ? _main.ActivePanel.Path : _main.Left.Path;

    private void OpenLocal(bool focus)
    {
        var command = LocalShell.DefaultCommand();
        var program = (command.StartsWith('"') ? command[1..].Split('"')[0] : File.Exists(command) ? command : command.Split(' ')[0]).Trim();
        var name = Path.GetFileNameWithoutExtension(program).ToLowerInvariant();
        var folder = LocalFolder;
        Add(new TerminalView(_main, Unused(name switch { "pwsh" or "powershell" => "PowerShell", "cmd" => L.T("Command Prompt"), _ => name }), null,
            (columns, rows) => Task.Run<IShell>(() => new LocalShell(command, Directory.Exists(folder) ? folder : "", columns, rows)),
            path => name == "cmd" ? $"cd /d \"{path}\"" : $" cd '{path.Replace("'", name is "pwsh" or "powershell" ? "''" : "'\\''")}'"), focus);
    }

    private string Unused(string name)
    {
        var taken = Views.Select(v => v.Caption).ToHashSet();
        if (!taken.Contains(name)) return name;
        for (var i = 2; ; i++) if (!taken.Contains($"{name} ({i})")) return $"{name} ({i})";
    }

    private void Add(TerminalView view, bool focus)
    {
        var item = new TabViewItem { Tag = view };
        Dress(item);
        view.TitleChanged += () => Dress(item);
        view.Ended += () => Close(view);
        _screens.Children.Add(view);
        _changing = true;
        _tabs.TabItems.Add(item);
        _changing = false;
        Choose(view);
        if (!IsOpen) FitHeight();
        Visibility = Visibility.Visible;
        ShowSelected();
        // Once it is laid out it can take the keyboard.
        if (focus) DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, view.FocusInput);
        Remember(true);
    }

    /// <summary>Closes one terminal. Without a word from the user about the panel itself, the next start shows it again.</summary>
    public void Close(TerminalView view, bool remember = true)
    {
        if (_tabs.TabItems.OfType<TabViewItem>().FirstOrDefault(t => ReferenceEquals(t.Tag, view)) is not { } item) return;
        var (focused, selected) = (view.HasKeyboard, Selected == view);
        view.Close();
        _changing = true;
        _tabs.TabItems.Remove(item);
        _changing = false;
        _screens.Children.Remove(view);
        if (selected) Choose(Views.LastOrDefault(v => Belongs(v, _main.Current)));
        // The last one takes the panel with it.
        if (!Views.Any()) { if (remember) Hide(); else Collapse(); if (focused) _main.ActivePanel.FocusList(); return; }
        ShowSelected();
        if (focused) { if (Selected != null) FocusTerminal(); else _main.ActivePanel.FocusList(); }
    }

    /// <summary>Closes the terminals of a session that goes away.</summary>
    public void CloseFor(SessionTab tab) { foreach (var view in Views.Where(v => v.Tab == tab).ToList()) Close(view, remember: false); }
    public void CloseAll() { foreach (var view in Views.ToList()) view.Close(); }

    /// <summary>Goes to the folder that the panel shows.</summary>
    public void GoToFolder()
    {
        if (Selected is not { } view) return;
        view.Enter(view.GoTo(view.Tab == null ? LocalFolder : view.Tab.Right.Path));
        view.FocusInput();
    }
}
