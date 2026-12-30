using SuperSFTP.Core.Config;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using SuperSFTP.Panels;
using Windows.Foundation;
using Windows.System;

namespace SuperSFTP.Ui;

/// <summary>Something the user can do. Menus, toolbars and shortcuts all refer to it, and pass the panel it applies to.</summary>
public sealed record Command(string Id, string Text, string Glyph, string Shortcut, Func<FilePanel, Task> Run, Func<FilePanel, bool>? Enabled = null, Func<FilePanel, bool>? Checked = null)
{
    public string Hint { get; init; } = "";
}

/// <summary>A toolbar that wraps when it runs out of width.</summary>
public sealed partial class ToolStrip : Panel
{
    public int Count => Children.Count;
    private readonly List<(TextBlock Label, double Width)> _labels = [];

    public ToolStrip Add(params UIElement[] items)
    {
        foreach (var i in items)
        {
            Children.Add(i);
            var button = i as ButtonBase ?? (i as StackPanel)?.Children.OfType<ButtonBase>().FirstOrDefault();
            if (button?.Content is StackPanel { Children: [FontIcon, TextBlock label, ..] }) _labels.Add((label, 0));
        }
        return this;
    }

    public ToolStrip Separator()
    {
        if (Children.Count > 0) Children.Add(new Border { Width = 1, Height = 20, Margin = new Thickness(4, 6, 4, 6) }.SetBrush("DividerStrokeColorDefaultBrush"));
        return this;
    }

    /// <summary>In a narrow row the buttons lose their labels, from the last one on, before any button moves to another row.</summary>
    protected override Size MeasureOverride(Size available)
    {
        double needed = 0;
        foreach (var child in Children) { child.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity)); needed += child.DesiredSize.Width; }
        foreach (var (label, width) in _labels) if (label.Visibility == Visibility.Collapsed) needed += width;
        for (var i = _labels.Count - 1; i >= 0; i--)
        {
            var (label, width) = _labels[i];
            var fits = needed <= available.Width;
            if (label.Visibility == Visibility.Visible && label.DesiredSize.Width > 0) _labels[i] = (label, width = label.DesiredSize.Width + 8); // and the space before it
            if (!fits) needed -= width;
            var wanted = fits ? Visibility.Visible : Visibility.Collapsed;
            if (label.Visibility != wanted) label.Visibility = wanted;
        }
        return Walk(available.Width, false);
    }

    protected override Size ArrangeOverride(Size size) { Walk(size.Width, true); return size; }

    private Size Walk(double limit, bool arrange)
    {
        double x = 0, y = 0, row = 0, widest = 0;
        foreach (var child in Children)
        {
            if (!arrange) child.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            var size = child.DesiredSize;
            if (x > 0 && x + size.Width > limit) { y += row; x = row = 0; }
            row = Math.Max(row, size.Height);
            if (arrange) child.Arrange(new Rect(x, y, size.Width, Math.Max(size.Height, row)));
            x += size.Width;
            widest = Math.Max(widest, x);
        }
        return new Size(widest, y + row);
    }
}

/// <summary>
/// A menu item with a check mark where other items have their icon. A menu with both icons and a ToggleMenuFlyoutItem
/// gets a column for each, which leaves an empty space to the left of the icons.
/// </summary>
public sealed partial class CheckMenuItem : MenuFlyoutItem
{
    // The menu scales icons to 16 pixels. The margin keeps the mark at its usual 12.
    public CheckMenuItem() => Icon = new FontIcon { Glyph = "\uE73E", FontSize = 12, Margin = new Thickness(2) };

    public bool IsChecked { get; set; }

    protected override AutomationPeer OnCreateAutomationPeer() => new Peer(this);

    /// <summary>Tells screen readers whether the item is checked.</summary>
    private sealed partial class Peer(CheckMenuItem item) : MenuFlyoutItemAutomationPeer(item), IToggleProvider
    {
        public ToggleState ToggleState => item.IsChecked ? ToggleState.On : ToggleState.Off;
        public void Toggle() => Invoke();
        protected override object GetPatternCore(PatternInterface pattern) => pattern == PatternInterface.Toggle ? this : base.GetPatternCore(pattern);
    }
}

/// <summary>Creates buttons and menu items for commands and keeps them enabled and checked.</summary>
public sealed class CommandTools(Func<FilePanel> active, Func<string, FilePanel, Task> run)
{
    private readonly Dictionary<string, Command> _commands = [];
    private readonly List<WeakReference<Action>> _updates = [];
    private readonly System.Runtime.CompilerServices.ConditionalWeakTable<object, Action> _keep = [];
    public IReadOnlyDictionary<string, Command> All => _commands;

    public void Add(Command command) => _commands[command.Id] = command with { Text = L.T(command.Text), Hint = L.T(command.Hint) };
    /// <summary>Applies to controls made from now on.</summary>
    public void Change(string id, string text, string glyph) => _commands[id] = _commands[id] with { Text = L.T(text), Glyph = glyph };

    private void Track(object owner, Action update)
    {
        // The control keeps its updater alive; the list must not keep the control alive.
        _keep.AddOrUpdate(owner, update);
        _updates.Add(new(update));
        if (_ready) update();
    }

    private bool _ready;
    /// <summary>Called once everything that commands look at exists.</summary>
    public void Start() { _ready = true; Update(); }

    public void Update()
    {
        if (!_ready) return;
        for (var i = _updates.Count - 1; i >= 0; i--) if (_updates[i].TryGetTarget(out var update)) update(); else _updates.RemoveAt(i);
    }

    /// <summary>An icon in the given color, such as that of a site, or else in the one that belongs to the symbol.</summary>
    public static FontIcon Icon(string glyph, int color = 0, double size = 16, string command = "")
    {
        var icon = new FontIcon { Glyph = glyph, FontSize = size };
        if (color != 0) icon.Foreground = new SolidColorBrush(Colors.FromRgb(color));
        else if (IconTint.StyleFor(glyph, command) is { } style) icon.Style = (Style)Application.Current.Resources[style];
        return icon;
    }

    private static object Face(Command c, bool label, string? text, bool arrow)
    {
        var content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        content.Children.Add(Icon(c.Glyph, command: c.Id));
        if (label) content.Children.Add(new TextBlock { Text = text != null ? L.T(text) : c.Text.TrimEnd('.', '…'), VerticalAlignment = VerticalAlignment.Center });
        if (arrow) content.Children.Add(new FontIcon { Glyph = "\uE70D", FontSize = 8 });
        return content;
    }

    private static string Tip(Command c) => c.Text + (c.Shortcut.Length > 0 ? $" ({c.Shortcut})" : "") + (c.Hint.Length > 0 ? "\n" + c.Hint : "");

    private static void Describe(FrameworkElement e, Command c) { ToolTipService.SetToolTip(e, Tip(c)); AutomationProperties.SetName(e, c.Text.TrimEnd('.', '…')); }

    // A disabled command greys its icon, tint included.
    private static void Dim(ButtonBase b, bool enabled) { b.IsEnabled = enabled; if (b.Content is UIElement content) content.Opacity = enabled ? 1 : 0.4; }

    public ButtonBase Button(string id, FilePanel? panel = null, bool label = false, string? text = null)
    {
        var c = _commands[id];
        ButtonBase button;
        if (c.Checked != null)
        {
            var toggle = new ToggleButton { Style = (Style)Application.Current.Resources["ToolToggle"] };
            toggle.Click += (_, _) => toggle.IsChecked = c.Checked(panel ?? active());
            button = toggle;
            Track(button, () => { toggle.IsChecked = c.Checked(panel ?? active()); Dim(toggle, c.Enabled?.Invoke(panel ?? active()) != false); });
        }
        else
        {
            button = new Button { Style = (Style)Application.Current.Resources["ToolButton"] };
            Track(button, () => Dim(button, c.Enabled?.Invoke(panel ?? active()) != false));
        }
        button.Content = Face(c, label, text, false);
        Describe(button, c);
        button.Click += (_, _) => _ = run(id, panel ?? active());
        return button;
    }

    /// <summary>A button with an arrow that opens a menu of related commands.</summary>
    public UIElement Drop(string id, FilePanel? panel, IReadOnlyList<string> menu, bool label = false, string? text = null) => Drop(id, panel, () => Menu(panel, menu), label, text);

    public UIElement Drop(string id, FilePanel? panel, Func<MenuFlyout> menu, bool label = false, string? text = null)
    {
        var c = _commands[id];
        var main = Button(id, panel, label, text);
        main.Padding = new Thickness(8, 5, 6, 5);
        var arrow = new Button { Style = (Style)Application.Current.Resources["ToolButton"], Content = new FontIcon { Glyph = "\uE70D", FontSize = 8 }, MinWidth = 20, Padding = new Thickness(5, 5, 5, 5) };
        AutomationProperties.SetName(arrow, L.F($"{(text != null ? L.T(text) : c.Text.TrimEnd('.', '…'))} menu"));
        arrow.Click += (_, _) => menu().ShowAt(arrow);
        var both = new StackPanel { Orientation = Orientation.Horizontal };
        both.Children.Add(main);
        both.Children.Add(arrow);
        return both;
    }

    public MenuFlyout Menu(FilePanel? panel, IEnumerable<string> ids)
    {
        var menu = new MenuFlyout();
        foreach (var id in ids) menu.Items.Add(Item(id, panel));
        return menu;
    }

    /// <summary>A menu item; "-" is a separator.</summary>
    public MenuFlyoutItemBase Item(string id, FilePanel? panel = null)
    {
        if (id == "-") return new MenuFlyoutSeparator();
        var c = _commands[id];
        var item = c.Checked != null ? new CheckMenuItem() : new MenuFlyoutItem();
        item.Text = c.Text;
        item.KeyboardAcceleratorTextOverride = c.Shortcut;
        if (c.Checked == null) item.Icon = Icon(c.Glyph, command: c.Id);
        item.Click += (_, _) => _ = run(id, panel ?? active());
        Track(item, () => { item.IsEnabled = c.Enabled?.Invoke(panel ?? active()) != false; if (item is CheckMenuItem check) check.IsChecked = c.Checked!(panel ?? active()); if (item.Icon is { } icon) icon.Opacity = item is CheckMenuItem { IsChecked: false } ? 0 : item.IsEnabled ? 1 : 0.4; });
        return item;
    }

    /// <summary>Finds the command for a key press.</summary>
    public Command? Find(string keys) => _commands.Values.FirstOrDefault(c => c.Shortcut.Split(", ").Contains(keys));

    public static string Describe(VirtualKey key, bool ctrl, bool shift, bool alt)
    {
        var name = key switch
        {
            >= VirtualKey.F1 and <= VirtualKey.F24 or >= VirtualKey.A and <= VirtualKey.Z => key.ToString(), >= VirtualKey.Number0 and <= VirtualKey.Number9 => ((int)key - 48).ToString(System.Globalization.CultureInfo.InvariantCulture),
            VirtualKey.Add => "Num +", VirtualKey.Subtract => "Num -", VirtualKey.Multiply => "Num *", VirtualKey.Delete => "Del", VirtualKey.Insert => "Ins", VirtualKey.Enter => "Enter",
            VirtualKey.Left => "Left", VirtualKey.Right => "Right", (VirtualKey)220 => "\\", (VirtualKey)190 => ".", (VirtualKey)192 => "`", VirtualKey.Tab => "Tab", _ => "",
        };
        return name.Length == 0 ? "" : (ctrl ? "Ctrl+" : "") + (shift ? "Shift+" : "") + (alt ? "Alt+" : "") + name;
    }
}
