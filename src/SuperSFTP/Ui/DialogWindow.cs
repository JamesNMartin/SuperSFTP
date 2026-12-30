using SuperSFTP.Core.Config;
using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Markup;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Graphics;
using DispatcherQueue = Microsoft.UI.Dispatching.DispatcherQueue;
using VirtualKey = Windows.System.VirtualKey;

namespace SuperSFTP.Ui;

/// <summary>
/// Base of everything that opens over the main window. Questions and small forms appear as a ContentDialog inside the
/// window that asks; tools that stay open or need room (editor, site manager, preferences) get a window of their own.
/// </summary>
public class DialogWindow
{
    private readonly TaskCompletionSource<bool> _closed = new();
    private readonly Grid _root = new();
    private readonly TextBlock _heading = new() { Style = (Style)Application.Current.Resources["SubtitleTextBlockStyle"], TextWrapping = TextWrapping.Wrap, MaxLines = 4 };
    private readonly Grid _bodyHost = new();
    private readonly Grid _footer = new() { ColumnSpacing = 8 };
    private readonly List<Button> _buttons = [], _leftButtons = [];
    private readonly Window? _owner;
    /// <summary>Modal windows by the window they block. What the blocked window asks has to appear in front.</summary>
    private static readonly Dictionary<Window, Window> Blocking = [];
    private Window? _window;
    private TitleBar? _titleBar;
    private ContentDialog? _dialog;
    private string _title;
    private bool _result, _finished, _ended, _windowClosed;
    private Button? _default, _cancel;

    public bool Modal { get; init; } = true;
    public bool Resizable { get; init; }
    /// <summary>Client size in effective pixels; zero takes what the content needs.</summary>
    public (double Width, double Height) Size { get; init; }
    /// <summary>Checked before the dialog is accepted. A message keeps it open.</summary>
    public Func<string?>? Validate { get; set; }
    /// <summary>Progress never covers a question of the work it reports on, even when it appears after it.</summary>
    protected bool IsProgress { get; init; }
    /// <summary>More than zero while background work waits for an answer.</summary>
    internal static int Questions { get; set; }
    private readonly bool _asked = Questions > 0;
    internal bool IsQuestion => _asked && !IsProgress;
    internal bool GoesBelow(DialogWindow other) => IsProgress && other.IsQuestion;
    public Control? FocusFirst { get; set; }
    /// <summary>The help topic that F1 shows.</summary>
    public string HelpTopic { get; protected set; } = "start";
    public FrameworkElement Root => _root;
    public DispatcherQueue DispatcherQueue { get; } = DispatcherQueue.GetForCurrentThread();
    public Task WhenClosed => _closed.Task;
    public event EventHandler? Closed;
    protected virtual bool CanClose(bool accepted) => true;

    private bool Windowed => _owner == null || !Modal || Resizable;

    public DialogWindow(Window? owner, string title)
    {
        while (owner != null && Blocking.TryGetValue(owner, out var front)) owner = front;
        _owner = owner;
        _title = _heading.Text = L.T(title);
        _root.KeyDown += OnKey;
    }

    /// <summary>The window this appears in, which also hosts whatever it asks in turn.</summary>
    public Window Host => Windowed ? _window ??= CreateWindow() : _owner!;
    public static implicit operator Window(DialogWindow dialog) => dialog.Host;

    public string Title
    {
        get => _title;
        set
        {
            value = L.T(value);
            if (_title == value) return;
            _title = _heading.Text = value;
            if (_window != null) _window.Title = value;
            if (_titleBar != null) _titleBar.Title = value;
            if (_dialog != null) AutomationProperties.SetName(_dialog, value);
        }
    }

    public UIElement Body { set { _bodyHost.Children.Clear(); _bodyHost.Children.Add(value); } }

    public Button AddButton(string text, Action action, bool left = false, bool isDefault = false)
    {
        var button = new Button { Content = L.T(text), MinWidth = 100 };
        if (isDefault) { button.Style = (Style)Application.Current.Resources["AccentButtonStyle"]; _default = button; }
        button.Click += (_, _) => action();
        (left ? _leftButtons : _buttons).Add(button);
        return button;
    }

    /// <summary>A button with a menu, at the left of the footer.</summary>
    public DropDownButton AddMenu(string text, MenuFlyout menu)
    {
        var button = new DropDownButton { Content = L.T(text), Flyout = menu };
        _menus.Add(button);
        return button;
    }
    private readonly List<DropDownButton> _menus = [];

    /// <summary>Adds the accepting and cancelling buttons.</summary>
    public DialogWindow WithButtons(string accept = "OK", string? cancel = "Cancel")
    {
        AddButton(accept, () => Accept(), isDefault: true);
        if (cancel != null) _cancel = AddButton(cancel, () => Finish(false));
        return this;
    }

    public void Accept()
    {
        if (Validate?.Invoke() is { } problem) { _ = Messages.ErrorAsync(this, problem); return; }
        Finish(true);
    }

    public void Finish(bool result)
    {
        if (_finished || !CanClose(result)) return;
        _result = result;
        Close();
    }

    /// <summary>Closes without asking.</summary>
    protected void Close()
    {
        if (_finished) return;
        _finished = true;
        // WinUI aborts the program when a window closes while it still handles a double-click in it.
        if (_dialog != null || _window == null || _windowClosed || !DispatcherQueue.TryEnqueue(End)) End();
    }

    /// <summary>Closes at once, together with the main window. Later, the program would already be shutting down.</summary>
    protected void CloseNow() { _finished = true; End(); }

    private void End()
    {
        if (_ended) return;
        _ended = true;
        if (_owner != null && _window != null && Blocking.TryGetValue(_owner, out var front) && front == _window) Blocking.Remove(_owner);
        if (_dialog != null) DialogStack.Of(_owner!).Remove(this);
        else if (!_windowClosed) _window?.Close();
        Closed?.Invoke(this, EventArgs.Empty);
        _closed.TrySetResult(_result);
        if (_dialog == null && Modal) _owner?.Activate();
    }

    private void OnKey(object sender, KeyRoutedEventArgs e)
    {
        if (e.Handled) return;
        if (e.Key == VirtualKey.F1 && App.Main is { } main) { e.Handled = true; Dialogs.HelpWindow.Show(main, HelpTopic); }
        else if (e.Key == VirtualKey.Escape) { e.Handled = true; Dismiss(); }
        else if (e.Key == VirtualKey.Enter && _default is { IsEnabled: true } && e.OriginalSource is not (Button or TextBox { AcceptsReturn: true } or ComboBox)) { e.Handled = true; Accept(); }
    }

    private void Dismiss() => Finish(_cancel == null && _default != null);

    /// <summary>Shows it and waits until it closes. True when it was accepted.</summary>
    public async Task<bool> ShowAsync()
    {
        Open();
        return await _closed.Task;
    }

    public void Activate() => Host.Activate();

    public void Open() { if (Windowed) OpenWindow(); else OpenDialog(); }

    private void TakeFocus()
    {
        if (FocusFirst is { } first) { first.Focus(FocusState.Programmatic); if (first is TextBox { AcceptsReturn: false } box) box.SelectAll(); }
        else (_default ?? _buttons.LastOrDefault())?.Focus(FocusState.Programmatic);
    }

    // ---- As a ContentDialog ----

    private void OpenDialog()
    {
        // The dialog's own parts are laid out here, because it offers three buttons at most, and some questions need more.
        _root.RowDefinitions.Add(new() { Height = GridLength.Auto });
        _root.RowDefinitions.Add(new() { Height = new GridLength(1, GridUnitType.Star) });
        _root.RowDefinitions.Add(new() { Height = GridLength.Auto });
        _heading.Margin = new Thickness(24, 24, 24, 12);
        _root.Children.Add(_heading);

        FrameworkElement body = _bodyHost;
        if (_bodyHost.Children is [ScrollViewer own]) own.Padding = new Thickness(24, 0, 24, 24);
        else if (Size.Height > 0) _bodyHost.Margin = new Thickness(24, 0, 24, 24);
        else { _bodyHost.Padding = new Thickness(24, 0, 24, 24); body = new ScrollViewer { Content = _bodyHost, VerticalScrollBarVisibility = ScrollBarVisibility.Auto }; }
        Grid.SetRow(body, 1);
        _root.Children.Add(body);

        BuildFooter(equal: true);
        var command = new Border { Child = _footer, Padding = new Thickness(24), BorderThickness = new Thickness(0, 1, 0, 0) };
        command.SetBrush("SolidBackgroundFillColorBaseBrush").SetBrush("CardStrokeColorDefaultBrush", border: true);
        Grid.SetRow(command, 2);
        _root.Children.Add(command);

        _dialog = new ContentDialog { Style = (Style)Application.Current.Resources["DefaultContentDialogStyle"], Content = _root, RequestedTheme = Theme.Current };
        AutomationProperties.SetName(_dialog, _title);
        _dialog.Resources["ContentDialogPadding"] = new Thickness(0);
        _dialog.Resources["ContentDialogTitleMargin"] = new Thickness(0);
        _dialog.Resources["ContentDialogSeparatorThickness"] = new Thickness(0);
        _dialog.Resources["ContentDialogMaxWidth"] = 1200.0;
        _dialog.Resources["ContentDialogMaxHeight"] = 1000.0;
        _dialog.Resources["ContentDialogMinHeight"] = 0.0;
        _dialog.Opened += async (_, _) => { await Task.Delay(150); if (!_finished) TakeFocus(); }; // the dialog, and SelectorBar, choose for themselves first
        DialogStack.Of(_owner!).Add(this);
    }

    internal void Dismissed() { if (!_finished) Dismiss(); }

    internal void Abandon() => Close();

    internal ContentDialog Prepare(XamlRoot root)
    {
        _dialog!.XamlRoot = root;
        _root.Width = Math.Min(Size.Width > 0 ? Size.Width : 460, Math.Max(280, root.Size.Width - 48));
        if (Size.Height > 0) _root.Height = Math.Min(Size.Height, Math.Max(200, root.Size.Height - 48));
        return _dialog;
    }

    private void BuildFooter(bool equal)
    {
        var column = 0;
        void Put(FrameworkElement e, GridLength width) { _footer.ColumnDefinitions.Add(new() { Width = width }); Grid.SetColumn(e, column++); _footer.Children.Add(e); }
        foreach (var b in _menus) Put(b, GridLength.Auto);
        foreach (var b in _leftButtons) Put(b, GridLength.Auto);
        var star = new GridLength(1, GridUnitType.Star);
        if (!equal || column > 0 || _buttons.Count == 1) { _footer.ColumnDefinitions.Add(new() { Width = star }); column++; }
        foreach (var b in _buttons)
        {
            var stretch = equal && _leftButtons.Count + _menus.Count == 0;
            if (stretch) b.HorizontalAlignment = HorizontalAlignment.Stretch;
            Put(b, stretch ? star : GridLength.Auto);
        }
        if (_buttons.Count + _leftButtons.Count + _menus.Count == 0) _footer.Visibility = Visibility.Collapsed;
    }

    // ---- As a window ----

    private Window CreateWindow()
    {
        var window = new Window { Title = _title };
        _titleBar = Theme.Dress(window, _title);
        var frame = new Grid();
        frame.RowDefinitions.Add(new() { Height = GridLength.Auto });
        frame.RowDefinitions.Add(new() { Height = new GridLength(1, GridUnitType.Star) });
        frame.Children.Add(_titleBar);
        Grid.SetRow(_root, 1);
        frame.Children.Add(_root);
        window.Content = frame;
        window.SetTitleBar(_titleBar);
        return window;
    }

    /// <summary>Space around the body in a window. The editor uses all of it.</summary>
    protected Thickness BodyMargin { get; init; } = new(24, 8, 24, 0);

    private void OpenWindow()
    {
        var window = Host;
        var handle = WinRT.Interop.WindowNative.GetWindowHandle(window);
        _root.RowDefinitions.Add(new() { Height = new GridLength(1, GridUnitType.Star) });
        _root.RowDefinitions.Add(new() { Height = GridLength.Auto });
        _bodyHost.Margin = BodyMargin;
        if (_owner == null && Modal) { _root.RowDefinitions.Insert(0, new() { Height = GridLength.Auto }); _heading.Margin = new Thickness(24, 8, 24, 4); _root.Children.Add(_heading); Grid.SetRow(_bodyHost, 1); Grid.SetRow(_footer, 2); }
        else Grid.SetRow(_footer, 1);
        _root.Children.Add(_bodyHost);
        _footer.Margin = new Thickness(24, 16, 24, 24);
        BuildFooter(equal: false);
        _root.Children.Add(_footer);

        var presenter = OverlappedPresenter.CreateForDialog();
        if (_owner != null) Native.SetWindowLongPtr(handle, Native.GwlpHwndParent, WinRT.Interop.WindowNative.GetWindowHandle(_owner));
        window.AppWindow.SetPresenter(presenter);
        presenter.IsResizable = Resizable;
        presenter.IsMaximizable = Resizable;
        presenter.IsMinimizable = !Modal;
        if (Modal && _owner != null) { presenter.IsModal = true; Blocking[_owner] = window; }
        Theme.Apply(window);
        window.AppWindow.Closing += (_, e) => { if (_finished) return; e.Cancel = true; Finish(false); };
        window.Closed += (_, _) => { _windowClosed = true; _finished = true; End(); };
        window.Activated += (_, _) => { if (!_finished) Theme.Apply(window); };
        var scale = Math.Max(1, Native.GetDpiForWindow(_owner == null ? handle : WinRT.Interop.WindowNative.GetWindowHandle(_owner)) / 96.0);
        window.AppWindow.Resize(new SizeInt32((int)((Size.Width > 0 ? Size.Width : 480) * scale), (int)((Size.Height > 0 ? Size.Height : 400) * scale)));
        Place(window);
        _root.Loaded += (_, _) => { FitContent(); Place(window); TakeFocus(); };
        window.Activate();
    }

    private void FitContent()
    {
        if (Size.Height > 0 || _window?.Content is not FrameworkElement content) return;
        var scale = content.XamlRoot?.RasterizationScale ?? 1;
        var width = Size.Width > 0 ? Size.Width : 480;
        content.Measure(new Windows.Foundation.Size(width, 2000));
        var area = DisplayArea.GetFromWindowId(_window.AppWindow.Id, DisplayAreaFallback.Nearest).WorkArea;
        _window.AppWindow.ResizeClient(new SizeInt32((int)Math.Min(area.Width * 0.95, Math.Ceiling(width * scale)), (int)Math.Min(area.Height * 0.95, Math.Ceiling(content.DesiredSize.Height * scale))));
    }

    private void Place(Window window)
    {
        var area = DisplayArea.GetFromWindowId(_owner?.AppWindow.Id ?? window.AppWindow.Id, DisplayAreaFallback.Nearest).WorkArea;
        var (x, y, w, h) = _owner == null ? (area.X, area.Y, area.Width, area.Height)
            : (_owner.AppWindow.Position.X, _owner.AppWindow.Position.Y, _owner.AppWindow.Size.Width, _owner.AppWindow.Size.Height);
        var size = window.AppWindow.Size;
        window.AppWindow.Move(new PointInt32(Math.Clamp(x + (w - size.Width) / 2, area.X, Math.Max(area.X, area.X + area.Width - size.Width)),
            Math.Clamp(y + (h - size.Height) / 2, area.Y, Math.Max(area.Y, area.Y + area.Height - size.Height))));
    }
}

/// <summary>
/// The dialogs open in one window. ContentDialog allows one at a time, so a dialog that asks something steps aside for
/// the question and comes back, with everything typed into it, once that is answered.
/// </summary>
internal sealed class DialogStack
{
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Window, DialogStack> All = [];
    private readonly Window _window;
    private readonly List<DialogWindow> _dialogs = [];
    private DialogWindow? _shown;
    private ContentDialog? _dialog;
    private Task _hidden = Task.CompletedTask, _opened = Task.CompletedTask;
    private bool _working, _hiding;

    private DialogStack(Window window) { _window = window; window.Closed += (_, _) => { foreach (var d in _dialogs.ToList()) d.Abandon(); }; }
    public static DialogStack Of(Window window) => All.GetValue(window, w => new(w));

    public void Add(DialogWindow dialog)
    {
        var at = _dialogs.Count;
        while (at > 0 && dialog.GoesBelow(_dialogs[at - 1])) at--;
        _dialogs.Insert(at, dialog);
        _ = SettleAsync();
    }
    public void Remove(DialogWindow dialog) { _dialogs.Remove(dialog); _ = SettleAsync(); }

    /// <summary>Brings what is on screen in line with the top of the stack.</summary>
    private async Task SettleAsync()
    {
        if (_working) return;
        _working = true;
        try
        {
            while (_dialogs.LastOrDefault() is var wanted && wanted != _shown)
            {
                if (_shown != null)
                {
                    await Task.WhenAny(_opened, _hidden); // hiding one that is still opening is ignored
                    _hiding = true;
                    _dialog!.Hide();
                    await _hidden;
                    _hiding = false;
                    _shown = null;
                    continue;
                }
                if (_window.Content?.XamlRoot is not { } root) { if (_window.Content is not FrameworkElement content) return; var loaded = new TaskCompletionSource(); content.Loaded += (_, _) => loaded.TrySetResult(); await loaded.Task; continue; }
                var opened = new TaskCompletionSource();
                _opened = opened.Task;
                _shown = wanted;
                _dialog = wanted!.Prepare(root);
                void Opened(ContentDialog s, ContentDialogOpenedEventArgs e) { s.Opened -= Opened; opened.TrySetResult(); }
                void Closing(ContentDialog s, ContentDialogClosingEventArgs e)
                {
                    if (_hiding) { s.Closing -= Closing; return; }
                    // Escape: the dialog decides, as it may have something to ask first.
                    e.Cancel = true;
                    _window.DispatcherQueue.TryEnqueue(wanted.Dismissed);
                }
                _dialog.Opened += Opened;
                _dialog.Closing += Closing;
                _hidden = ShowAsync(_dialog);
            }
        }
        finally { _working = false; }
    }

    private static async Task ShowAsync(ContentDialog dialog)
    {
        try { await dialog.ShowAsync(); }
        catch (System.Runtime.InteropServices.COMException) { } // the window closed under it
    }
}

/// <summary>The chosen light or dark theme, applied to every window.</summary>
public static class Theme
{
    private static readonly Windows.UI.ViewManagement.UISettings System = new();
    public static ElementTheme Current => App.Config.Settings.Theme switch { Core.Config.AppTheme.Light => ElementTheme.Light, Core.Config.AppTheme.Dark => ElementTheme.Dark, _ => ElementTheme.Default };
    public static bool IsDark => Current == ElementTheme.Dark || (Current == ElementTheme.Default && System.GetColorValue(Windows.UI.ViewManagement.UIColorType.Background).R < 128);

    /// <summary>Windows itself falls back to a plain color where it has no such material or transparency is switched off.</summary>
    private static void SetMaterial(Window window)
    {
        var wanted = App.Config.Settings.Material;
        var current = window.SystemBackdrop switch
        {
            DesktopAcrylicBackdrop => Core.Config.WindowMaterial.Acrylic,
            MicaBackdrop { Kind: Microsoft.UI.Composition.SystemBackdrops.MicaKind.BaseAlt } => Core.Config.WindowMaterial.MicaAlt,
            MicaBackdrop => Core.Config.WindowMaterial.Mica,
            _ => (Core.Config.WindowMaterial?)null,
        };
        if (current == wanted) return; // a new one would flicker
        window.SystemBackdrop = wanted switch
        {
            Core.Config.WindowMaterial.Acrylic => new DesktopAcrylicBackdrop(),
            Core.Config.WindowMaterial.MicaAlt => new MicaBackdrop { Kind = Microsoft.UI.Composition.SystemBackdrops.MicaKind.BaseAlt },
            _ => new MicaBackdrop(),
        };
    }

    /// <summary>The chosen material behind the content and a title bar in the same one.</summary>
    public static TitleBar Dress(Window window, string title)
    {
        SetMaterial(window);
        window.ExtendsContentIntoTitleBar = true;
        return new TitleBar { Title = title, IconSource = new ImageIconSource { ImageSource = new BitmapImage(new Uri(IconPath)) } };
    }

    public static string IconPath { get; } = Path.Combine(AppContext.BaseDirectory, "Assets", "app.ico");

    public static void Apply(Window window)
    {
        if (window.Content is FrameworkElement root) root.RequestedTheme = Current;
        SetMaterial(window);
        window.AppWindow.SetIcon(IconPath);
        window.AppWindow.TitleBar.PreferredTheme = Current switch { ElementTheme.Dark => TitleBarTheme.Dark, ElementTheme.Light => TitleBarTheme.Light, _ => TitleBarTheme.UseDefaultAppMode };
        // The title bar control colours its buttons for the theme of the application, which cannot change while it runs.
        window.AppWindow.TitleBar.ButtonForegroundColor = window.AppWindow.TitleBar.ButtonHoverForegroundColor = window.AppWindow.TitleBar.ButtonPressedForegroundColor = IsDark ? Colors.White : Colors.Black;
        window.AppWindow.TitleBar.ButtonInactiveForegroundColor = Colors.Gray;
        window.AppWindow.TitleBar.ButtonHoverBackgroundColor = IsDark ? ColorHelper.FromArgb(0x18, 0xFF, 0xFF, 0xFF) : ColorHelper.FromArgb(0x10, 0, 0, 0);
        window.AppWindow.TitleBar.ButtonPressedBackgroundColor = IsDark ? ColorHelper.FromArgb(0x0C, 0xFF, 0xFF, 0xFF) : ColorHelper.FromArgb(0x08, 0, 0, 0);
    }

    private sealed record Look(Style? Original) { public string? Fill, Edge; }
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<FrameworkElement, Look> Looks = [];

    /// <summary>
    /// Binds the background, or the border, to a theme brush. It goes through a style, since only {ThemeResource} in
    /// markup resolves by the theme of the element; a lookup from code uses that of the application.
    /// </summary>
    public static T SetBrush<T>(this T element, string key, bool border = false) where T : FrameworkElement
    {
        var look = Looks.GetValue(element, e => new(e.Style));
        if ((border ? look.Edge : look.Fill) == key) return element;
        if (border) look.Edge = key; else look.Fill = key;
        static string Setter(string property, string? key) => key == null ? "" : $"<Setter Property=\"{property}\" Value=\"{{ThemeResource {key}}}\"/>";
        var style = (Style)XamlReader.Load($"<Style xmlns=\"http://schemas.microsoft.com/winfx/2006/xaml/presentation\" TargetType=\"{(element is Grid ? "Grid" : "Border")}\">{Setter("Background", look.Fill)}{Setter("BorderBrush", look.Edge)}</Style>");
        if (look.Original != null) style.BasedOn = look.Original;
        element.Style = style;
        return element;
    }
}

/// <summary>What a tree shows for a node.</summary>
public interface ITreeEntry
{
    string Text { get; }
    string Glyph { get; }
    int Color => 0;
}

/// <summary>An icon and a name, for the content of a TreeViewNode.</summary>
public sealed partial class TreeRow : StackPanel
{
    public TreeRow()
    {
        Orientation = Orientation.Horizontal;
        Spacing = 8;
        DataContextChanged += (_, e) =>
        {
            Children.Clear();
            if (e.NewValue is not TreeViewNode { Content: ITreeEntry entry }) return;
            Children.Add(CommandTools.Icon(entry.Glyph, entry.Color));
            Children.Add(new TextBlock { Text = entry.Text, VerticalAlignment = VerticalAlignment.Center });
        };
    }
}
