using System.Diagnostics;
using System.Text;
using System.Threading.Channels;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using SuperSFTP.Core;
using SuperSFTP.Core.Config;
using SuperSFTP.Core.FileSystems;
using SuperSFTP.Main;
using SuperSFTP.Ui;
using Windows.ApplicationModel.DataTransfer;
using Windows.Foundation;
using Windows.System;
using Select = SuperSFTP.Terminals.TerminalLibrary.Select;
using Pointer = SuperSFTP.Terminals.TerminalLibrary.Pointer;

namespace SuperSFTP.Terminals;

/// <summary>
/// One terminal: the screen that the Rust library draws, the keyboard and mouse, and the shell behind it. A thread of its
/// own reads what the shell writes; what goes to the shell passes through a queue, so that the window never waits.
/// </summary>
public sealed partial class TerminalView : UserControl
{
    private readonly MainWindow _main;
    private readonly Func<int, int, Task<IShell>> _open;
    private readonly TerminalHandle _terminal;
    private readonly SwapChainPanel _screen = new();
    private readonly Surface _surface = new() { Padding = new Thickness(12, 4, 14, 4) };
    /// <summary>Takes the typing, with input methods and dead keys. It is only seen while an input method composes.</summary>
    private readonly TextBox _input = new()
    {
        Opacity = 0, IsHitTestVisible = false, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top, MinWidth = 8, MinHeight = 8, Padding = new Thickness(0), BorderThickness = new Thickness(0),
        IsSpellCheckEnabled = false, IsTextPredictionEnabled = false, TextWrapping = TextWrapping.NoWrap,
    };
    private readonly ScrollBar _scroll = new() { Orientation = Orientation.Vertical, IndicatorMode = ScrollingIndicatorMode.MouseIndicator, HorizontalAlignment = HorizontalAlignment.Right, SmallChange = 1, Visibility = Visibility.Collapsed };
    private readonly InfoBar _notice = new() { IsClosable = false, VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(8) };
    private readonly DispatcherTimer _settle = new() { Interval = TimeSpan.FromMilliseconds(120) };
    private readonly Lock _sending = new();

    private Channel<Action>? _toShell;
    private IShell? _shell;
    private TerminalLibrary.State _state;
    private (int Columns, int Rows) _size;
    private int _dirty;
    private bool _started, _closed, _focused, _composing;

    /// <summary>The tab of a session, or null for a shell of this computer.</summary>
    public SessionTab? Tab { get; }
    public string Caption { get; }
    /// <summary>What the shell calls itself.</summary>
    public string ShellTitle { get; private set; } = "";
    /// <summary>How a shell quotes the folder of a command that goes there.</summary>
    public Func<string, string> GoTo { get; }
    public event Action? TitleChanged;
    /// <summary>The user has left the shell.</summary>
    public event Action? Ended;
    public bool HasKeyboard => _focused;
    public bool HasSelection => _state.HasSelection;

    /// <summary>Shows the pointer for text.</summary>
    private sealed partial class Surface : Grid
    {
        public Surface() { Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent); ProtectedCursor = InputSystemCursor.Create(InputSystemCursorShape.IBeam); }
    }

    internal TerminalView(MainWindow main, string caption, SessionTab? tab, Func<int, int, Task<IShell>> open, Func<string, string> goTo)
    {
        (_main, Caption, Tab, _open, GoTo) = (main, caption, tab, open, goTo);
        _terminal = TerminalLibrary.term_new(((WinRT.IWinRTObject)_screen).NativeObject.ThisPtr, (uint)Math.Clamp(App.Config.Settings.TerminalHistory, 0, 200_000));
        if (_terminal.IsInvalid) throw new InvalidOperationException(L.T("The terminal needs Direct2D, which is not available."));
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(_input, L.T("Terminal"));
        _surface.Children.Add(_screen);
        _surface.Children.Add(_input);
        var all = new Grid();
        all.Children.Add(_surface);
        all.Children.Add(_scroll);
        all.Children.Add(_notice);
        Content = all;
        ReadSettings();

        _screen.SizeChanged += (_, _) => Fit();
        _screen.CompositionScaleChanged += (_, _) => Fit();
        ActualThemeChanged += (_, _) => ReadTheme();
        Loaded += (_, _) => ReadGround();
        _settle.Tick += (_, _) => { _settle.Stop(); var (c, r) = _size; Post(s => s.Resize(c, r)); };
        _scroll.Scroll += (_, e) => { TerminalLibrary.term_scroll_to(_terminal, (uint)Math.Max(0, Math.Round(e.NewValue))); Invalidate(); };

        _input.GotFocus += (_, _) => Focused(true);
        _input.LostFocus += (_, _) => Focused(false);
        _input.PreviewKeyDown += OnKey;
        // TextChanged comes a frame later, which one feels while typing.
        _input.TextChanging += (_, _) => TakeText();
        _input.TextCompositionStarted += (_, _) => { _composing = true; _input.Opacity = 1; };
        _input.TextCompositionEnded += (_, _) => { _composing = false; _input.Opacity = 0; TakeText(); };

        _surface.PointerPressed += OnPressed;
        _surface.PointerMoved += OnMoved;
        _surface.PointerReleased += OnReleased;
        _surface.PointerCaptureLost += (_, _) => (_selecting, _button) = (false, NoButton);
        _surface.PointerWheelChanged += OnWheel;
    }

    // ---- Look ----

    public void ReadSettings()
    {
        var settings = App.Config.Settings;
        var family = Encoding.UTF8.GetBytes(settings.TerminalFont);
        TerminalLibrary.term_font(_terminal, family, (nuint)family.Length, (float)Math.Clamp(settings.TerminalFontSize, 6, 72));
        _input.FontFamily = new FontFamily(settings.TerminalFont.Length > 0 ? settings.TerminalFont : "Cascadia Mono, Consolas");
        _input.FontSize = Math.Clamp(settings.TerminalFontSize, 6, 72);
        ReadTheme();
        Fit();
    }

    private void ReadTheme()
    {
        if (_closed) return;
        var accent = (Windows.UI.Color)Application.Current.Resources["SystemAccentColor"];
        TerminalLibrary.term_theme(_terminal, Theme.IsDark ? 1u : 0, (uint)(accent.R << 16 | accent.G << 8 | accent.B));
        Invalidate();
        DispatcherQueue.TryEnqueue(ReadGround); // the elements around this one may get their new colors later
    }

    /// <summary>
    /// A SwapChainPanel shows the material of the window directly, without what lies between the two. So the terminal paints
    /// that itself: the fills of everything around it, as one color.
    /// </summary>
    private void ReadGround()
    {
        if (_closed) return;
        var (a, r, g, b) = (0.0, 0.0, 0.0, 0.0); // the colors are multiplied by the opacity
        for (DependencyObject? e = this; e != null; e = VisualTreeHelper.GetParent(e))
        {
            var brush = e switch { Panel p => p.Background, Border o => o.Background, _ => null };
            if (brush is not SolidColorBrush fill) continue;
            var share = (1 - a) * fill.Color.A / 255.0 * fill.Opacity;
            (a, r, g, b) = (a + share, r + share * fill.Color.R, g + share * fill.Color.G, b + share * fill.Color.B);
        }
        static uint Whole(double v) => (uint)Math.Clamp(Math.Round(v), 0, 255);
        TerminalLibrary.term_ground(_terminal, a == 0 ? 0 : Whole(a * 255) << 24 | Whole(r / a) << 16 | Whole(g / a) << 8 | Whole(b / a));
        Invalidate();
    }

    private void Fit()
    {
        var scale = _screen.CompositionScaleX;
        var (width, height) = ((int)(_screen.ActualWidth * scale), (int)(_screen.ActualHeight * scale));
        if (_closed || width < 20 || height < 10) return;
        var size = TerminalLibrary.term_resize(_terminal, (uint)width, (uint)height, scale);
        if (size == 0) return;
        var now = ((int)(size >> 16), (int)(size & 0xffff));
        if (now != _size)
        {
            _size = now;
            // While the edge is being dragged, the shell hears only of the last size.
            _settle.Stop();
            _settle.Start();
        }
        Draw();
        if (!_started) { _started = true; _ = StartAsync(); }
    }

    /// <summary>
    /// Has the screen drawn again: at once after a pause, so that what is typed shows without delay, and otherwise with the
    /// next frame. Any thread may call this.
    /// </summary>
    private void Invalidate()
    {
        if (Interlocked.Exchange(ref _dirty, 1) == 0) DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.High, () =>
        {
            if (_closed) return;
            if (Stopwatch.GetElapsedTime(_drawn) > TimeSpan.FromMilliseconds(8)) Draw(); else CompositionTarget.Rendering += OnFrame;
        });
    }
    private long _drawn;

    /// <summary>Typing ends a selection and the look at older lines. The rest of the picture changes only when the shell answers.</summary>
    private void Typed()
    {
        Send();
        if (_state.HasSelection || _state.First != _state.History) Invalidate();
    }

    private void OnFrame(object? sender, object e) { CompositionTarget.Rendering -= OnFrame; Draw(); }

    private void Draw()
    {
        Interlocked.Exchange(ref _dirty, 0);
        // What is hidden is drawn when it appears.
        if (_closed || _size.Columns == 0 || Visibility != Visibility.Visible) return;
        TerminalLibrary.term_render(_terminal, _focused ? 1u : 0, out var s);
        _drawn = Stopwatch.GetTimestamp();
        _state = s;
        var scale = _screen.CompositionScaleX;
        if (!_composing) _input.Margin = new Thickness(s.CursorX / scale, s.CursorY / scale, 0, 0);
        _scroll.Visibility = s.History > 0 ? Visibility.Visible : Visibility.Collapsed;
        (_scroll.Maximum, _scroll.ViewportSize, _scroll.LargeChange, _scroll.Value) = (s.History, s.Rows, Math.Max(1, s.Rows - 1), s.First);
        if (!s.HasNewTitle) return;
        unsafe { ShellTitle = TerminalLibrary.Read((to, room) => TerminalLibrary.term_title(_terminal, to, room)); }
        TitleChanged?.Invoke();
    }

    public void Show(bool visible)
    {
        Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        if (visible) { ReadGround(); Invalidate(); }
    }

    // ---- Shell ----

    private void Notice(string title, string message, InfoBarSeverity severity, string? button = null)
    {
        (_notice.Title, _notice.Message, _notice.Severity, _notice.ActionButton) = (L.T(title), message, severity, null);
        if (button != null)
        {
            var again = new Button { Content = L.T(button) };
            again.Click += (_, _) => _ = StartAsync();
            _notice.ActionButton = again;
        }
        _notice.IsOpen = true;
    }

    private bool _starting;
    private async Task StartAsync()
    {
        if (_starting || _closed) return;
        _starting = true;
        Notice("Connecting…", "", InfoBarSeverity.Informational);
        try
        {
            var (columns, rows) = _size;
            var shell = await _open(columns, rows);
            if (_closed) { _ = Task.Run(shell.Dispose); return; }
            TerminalLibrary.term_restart(_terminal);
            _shell = shell;
            var queue = _toShell = Channel.CreateUnbounded<Action>(new() { SingleReader = true });
            _ = Task.Run(async () => { await foreach (var action in queue.Reader.ReadAllAsync()) action(); });
            new Thread(() => Read(shell)) { IsBackground = true, Name = "Terminal" }.Start();
            if (_size != (columns, rows)) { _settle.Stop(); _settle.Start(); }
            _notice.IsOpen = false;
            Invalidate();
        }
        catch (Exception e) when (e is IOException or OperationCanceledException or UnauthorizedAccessException or InvalidOperationException or NotSupportedException)
        {
            if (!_closed) Notice("The terminal cannot be opened.", e.Message, InfoBarSeverity.Error, "Try again");
        }
        finally { _starting = false; }
    }

    /// <summary>Runs on the thread of the shell until that ends.</summary>
    private void Read(IShell shell)
    {
        var since = Stopwatch.StartNew();
        var buffer = new byte[64 * 1024];
        try
        {
            while (shell.Read(buffer) is > 0 and var count)
            {
                TerminalLibrary.term_feed(_terminal, buffer, (nuint)count);
                Send(); // some sequences ask for an answer
                Invalidate();
            }
        }
        catch (ObjectDisposedException)
        {
            // Closed meanwhile. A console only ends once somebody has taken the rest of its output.
            while (shell.Read(buffer) > 0) { }
            return;
        }
        // A connection that breaks ends its shells before it says that it is gone.
        Thread.Sleep(300);
        var connected = shell.IsConnected;
        DispatcherQueue.TryEnqueue(() =>
        {
            if (_closed || _shell != shell) return;
            _shell = null;
            _toShell?.Writer.TryComplete();
            _toShell = null;
            _ = Task.Run(shell.Dispose);
            if (!connected) Notice("Connection lost", L.T("The terminal is no longer connected."), InfoBarSeverity.Warning, "Reconnect");
            else if (since.Elapsed < TimeSpan.FromSeconds(2)) Notice("The shell has ended.", "", InfoBarSeverity.Informational, "Start again");
            else Ended?.Invoke();
        });
    }

    private void Post(Action<IShell> action)
    {
        if (_shell is { } shell) _toShell?.Writer.TryWrite(() => action(shell));
    }

    /// <summary>Passes on what the terminal has for the shell. The lock keeps the order between the two threads that do this.</summary>
    private void Send()
    {
        lock (_sending)
        {
            var data = TerminalLibrary.Output(_terminal);
            if (data.Length > 0) Post(s => s.Write(data));
        }
    }

    /// <summary>Types a line, as the user would.</summary>
    public void Enter(string line)
    {
        var text = Encoding.UTF8.GetBytes(line + "\r");
        TerminalLibrary.term_text(_terminal, text, (nuint)text.Length);
        Send();
        Invalidate();
    }

    public void Close()
    {
        if (_closed) return;
        _closed = true;
        _settle.Stop();
        CompositionTarget.Rendering -= OnFrame;
        _toShell?.Writer.TryComplete();
        if (_shell is { } shell) _ = Task.Run(shell.Dispose); // may wait for the server
        _shell = null;
        TerminalLibrary.term_detach(_terminal);
        _terminal.Dispose();
    }

    // ---- Keyboard ----

    public void FocusInput() => _input.Focus(FocusState.Programmatic);

    private void Focused(bool on)
    {
        _focused = on;
        if (_closed) return;
        TerminalLibrary.term_focus(_terminal, on ? 1u : 0);
        Send();
        Invalidate();
    }

    private static bool Down(VirtualKey k) => InputKeyboardSource.GetKeyStateForCurrentThread(k).HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);
    private static uint Modifiers() => (Down(VirtualKey.Shift) ? 1u : 0) | (Down(VirtualKey.Menu) ? 2u : 0) | (Down(VirtualKey.Control) ? 4u : 0);

    private void OnKey(object sender, KeyRoutedEventArgs e)
    {
        if (_composing || _closed || e.Handled) return;
        TakeText(); // what was typed before this key goes first
        var modifiers = Modifiers();
        var (key, shift, ctrl) = (e.Key, modifiers == 1, modifiers == 4);
        e.Handled = true;
        if (ctrl && key == VirtualKey.C && _state.HasSelection || modifiers == 5 && key == VirtualKey.C || ctrl && key == VirtualKey.Insert) Copy();
        else if (key == VirtualKey.V && modifiers is 4 or 5 || shift && key == VirtualKey.Insert) _ = PasteAsync();
        else if (modifiers == 5 && key == VirtualKey.A) SelectAll();
        else if (shift && key is VirtualKey.PageUp or VirtualKey.PageDown) Scroll(key == VirtualKey.PageUp ? -(int)_state.Rows + 1 : (int)_state.Rows - 1);
        else if (TerminalLibrary.term_key(_terminal, (uint)key, modifiers) != 0) Typed();
        else e.Handled = false; // comes as text
    }

    private void Scroll(int lines) { TerminalLibrary.term_scroll_to(_terminal, (uint)Math.Max(0, (int)_state.First + lines)); Invalidate(); }

    private void TakeText()
    {
        if (_composing || _closed || _input.Text.Length == 0) return;
        var typed = string.Concat(_input.Text.Where(c => !char.IsControl(c)));
        _input.Text = "";
        if (typed.Length == 0) return;
        var text = Encoding.UTF8.GetBytes(typed);
        TerminalLibrary.term_text(_terminal, text, (nuint)text.Length);
        Typed();
    }

    // ---- Clipboard ----

    public unsafe void Copy()
    {
        var text = TerminalLibrary.Read((to, room) => TerminalLibrary.term_selection(_terminal, to, room));
        if (text.Length == 0) return;
        var package = new DataPackage();
        package.SetText(text);
        Clipboard.SetContent(package);
        Mark(Select.None, default);
    }

    public Task PasteAsync() => _main.GuardAsync(async () =>
    {
        var content = Clipboard.GetContent();
        if (!content.Contains(StandardDataFormats.Text)) return;
        var text = await content.GetTextAsync();
        if (text.Length == 0 || _closed) return;
        var lines = text.TrimEnd('\r', '\n').ReplaceLineEndings("\n").Count(c => c == '\n') + 1;
        // A shell that knows about pasting waits for the Enter key. Any other runs every line at once.
        if (!_state.MarksPaste && lines > 1 && !await Messages.ConfirmAsync(_main, L.F($"Paste {lines} lines? The shell runs each of them at once."))) return;
        if (_closed) return;
        var data = Encoding.UTF8.GetBytes(text);
        TerminalLibrary.term_paste(_terminal, data, (nuint)data.Length);
        Send();
        Invalidate();
        FocusInput();
    });

    public void SelectAll() => Mark(Select.All, default);
    public void Clear() { TerminalLibrary.term_clear(_terminal); Invalidate(); }

    private void Mark(Select how, Point at)
    {
        var (x, y) = Pixels(at);
        TerminalLibrary.term_select(_terminal, how, x, y);
        Invalidate();
    }

    // ---- Mouse ----

    private const uint NoButton = 3;
    private uint _button = NoButton;
    private bool _selecting;
    private (long Time, Point At, int Count) _click;

    private (float X, float Y) Pixels(Point p) => ((float)(p.X * _screen.CompositionScaleX), (float)(p.Y * _screen.CompositionScaleY));

    private void OnPressed(object sender, PointerRoutedEventArgs e)
    {
        if (_closed) return;
        e.Handled = true;
        FocusInput();
        var point = e.GetCurrentPoint(_screen);
        var (x, y) = Pixels(point.Position);
        var modifiers = Modifiers();
        var button = point.Properties.IsLeftButtonPressed ? 0u : point.Properties.IsMiddleButtonPressed ? 1u : point.Properties.IsRightButtonPressed ? 2u : NoButton;
        if (button == NoButton) return;
        // With the shift key, the mouse is for the terminal even when a program wants it.
        if ((modifiers & 1) == 0 && TerminalLibrary.term_mouse(_terminal, Pointer.Down, button, x, y, modifiers) != 0)
        {
            _button = button;
            _surface.CapturePointer(e.Pointer);
            Send();
            return;
        }
        if (button == 2) { ShowMenu(e.GetCurrentPoint(_surface).Position); return; }
        if (button != 0) return;
        if (modifiers == 4 && OpenLink(x, y)) return;
        var now = Environment.TickCount64;
        var again = now - _click.Time < 500 && Math.Abs(point.Position.X - _click.At.X) + Math.Abs(point.Position.Y - _click.At.Y) < 6;
        _click = (now, point.Position, again ? _click.Count % 3 + 1 : 1);
        _selecting = _surface.CapturePointer(e.Pointer);
        Mark((modifiers & 1) != 0 && _click.Count == 1 && _state.HasSelection ? Select.Extend : _click.Count switch { 2 => Select.Word, 3 => Select.Line, _ => Select.Start }, point.Position);
    }

    private void OnMoved(object sender, PointerRoutedEventArgs e)
    {
        if (_closed) return;
        var at = e.GetCurrentPoint(_screen).Position;
        if (_selecting) { Mark(Select.Extend, at); return; }
        if (_button == NoButton && Down(VirtualKey.Shift)) return;
        var (x, y) = Pixels(at);
        if (TerminalLibrary.term_mouse(_terminal, Pointer.Move, _button, x, y, Modifiers()) != 0) Send();
    }

    private void OnReleased(object sender, PointerRoutedEventArgs e)
    {
        e.Handled = true;
        var button = _button;
        _surface.ReleasePointerCapture(e.Pointer); // which resets the state
        (_selecting, _button) = (false, NoButton);
        if (_closed || button == NoButton) return;
        var (x, y) = Pixels(e.GetCurrentPoint(_screen).Position);
        TerminalLibrary.term_mouse(_terminal, Pointer.Up, button, x, y, Modifiers());
        Send();
    }

    private double _wheel;
    private void OnWheel(object sender, PointerRoutedEventArgs e)
    {
        if (_closed) return;
        e.Handled = true;
        var point = e.GetCurrentPoint(_screen);
        // Touchpads send small parts of a step.
        _wheel += point.Properties.MouseWheelDelta / 40.0;
        var lines = (int)_wheel;
        if (lines == 0) return;
        _wheel -= lines;
        var (x, y) = Pixels(point.Position);
        TerminalLibrary.term_wheel(_terminal, lines, x, y, Modifiers());
        Send();
        Invalidate();
    }

    private unsafe bool OpenLink(float x, float y)
    {
        var link = TerminalLibrary.Read((to, room) => TerminalLibrary.term_link(_terminal, x, y, to, room));
        if (!Uri.TryCreate(link, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https")) return false;
        _ = Windows.System.Launcher.LaunchUriAsync(uri);
        return true;
    }

    private void ShowMenu(Point at)
    {
        var menu = new MenuFlyout();
        void Add(string text, string glyph, string keys, Action action, bool enabled = true)
        {
            var item = new MenuFlyoutItem { Text = L.T(text), Icon = CommandTools.Icon(glyph), KeyboardAcceleratorTextOverride = keys, IsEnabled = enabled };
            item.Click += (_, _) => { if (!_closed) action(); };
            menu.Items.Add(item);
        }
        Add("Copy", "\uE8C8", "Ctrl+Shift+C", Copy, _state.HasSelection);
        Add("Paste", "\uE77F", "Ctrl+V", () => _ = PasteAsync());
        Add("Select All", "\uE8B3", "Ctrl+Shift+A", SelectAll);
        menu.Items.Add(new MenuFlyoutSeparator());
        foreach (var id in new[] { "TerminalFolder", "TerminalClear", "-", "TerminalNew", "TerminalLocal", "-", "TerminalClose" }) menu.Items.Add(_main.Tools.Item(id));
        menu.ShowAt(_surface, at);
    }
}
