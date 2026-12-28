using SuperSFTP.Core.Config;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace SuperSFTP.Ui;

/// <summary>A yes-or-no setting: a check box in a form, a toggle switch on a settings card.</summary>
public sealed partial class ToggleBox : UserControl
{
    private readonly CheckBox? _check;
    private readonly ToggleSwitch? _switch;
    public event Action? Changed;

    public ToggleBox(string label, bool on, bool card)
    {
        label = L.T(label);
        if (card) { Content = _switch = new ToggleSwitch { IsOn = on, OnContent = L.T("On"), OffContent = L.T("Off"), MinWidth = 0, HorizontalAlignment = HorizontalAlignment.Right }; _switch.Toggled += (_, _) => Changed?.Invoke(); }
        else
        {
            Content = _check = new CheckBox { Content = new TextBlock { Text = label, TextWrapping = TextWrapping.Wrap }, IsChecked = on };
            _check.Checked += (_, _) => Changed?.Invoke();
            _check.Unchecked += (_, _) => Changed?.Invoke();
        }
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName((Control)Content, label);
    }

    public bool IsChecked => _switch?.IsOn ?? _check!.IsChecked == true;
}

/// <summary>
/// Builds forms in code, bound to getters and setters that run on <see cref="Commit"/>. Dialogs show a label above each
/// field; settings pages show each setting as a card, as Windows Settings does.
/// </summary>
public sealed class Form(bool cards = false)
{
    private readonly List<Action> _commit = [];
    private readonly List<Func<string?>> _validate = [];
    private readonly Stack<Panel> _targets = new();
    private readonly List<(Func<bool> Condition, Control[] Controls)> _rules = [];
    public StackPanel View { get; } = new() { Spacing = cards ? 4 : 12 };
    public event Action? Changed;

    private Panel Target => _targets.Count > 0 ? _targets.Peek() : View;

    private void Raise() { foreach (var (condition, controls) in _rules) { var on = condition(); foreach (var c in controls) c.IsEnabled = on; } Changed?.Invoke(); }

    public string? Commit()
    {
        foreach (var v in _validate) if (v() is { } problem) return problem;
        foreach (var c in _commit) c();
        return null;
    }

    public Form OnCommit(Action action) { _commit.Add(action); return this; }
    public Form Check(Func<string?> validate) { _validate.Add(validate); return this; }
    public Form Add(UIElement element) { Target.Children.Add(element); return this; }

    /// <summary>Enables controls only while a condition holds.</summary>
    public Form When(Func<bool> condition, params Control[] controls) { _rules.Add((condition, controls)); foreach (var c in controls) c.IsEnabled = condition(); return this; }

    public Form Group(string title, Action<Form> build)
    {
        var inner = new StackPanel { Spacing = cards ? 4 : 8 };
        Add(new TextBlock { Text = L.T(title), Style = (Style)Application.Current.Resources["BodyStrongTextBlockStyle"], Margin = new Thickness(0, cards ? 20 : 4, 0, cards ? 4 : -4) });
        Add(inner);
        _targets.Push(inner);
        build(this);
        _targets.Pop();
        return this;
    }

    /// <summary>Puts fields side by side, with the given shares of the width.</summary>
    public Form Row(Action<Form> build, params double[] shares)
    {
        var inner = new StackPanel();
        _targets.Push(inner);
        build(this);
        _targets.Pop();
        var grid = new Grid { ColumnSpacing = 12 };
        var items = inner.Children.OfType<FrameworkElement>().ToList();
        inner.Children.Clear();
        for (var i = 0; i < items.Count; i++) { grid.ColumnDefinitions.Add(new() { Width = new GridLength(shares[i], GridUnitType.Star) }); Grid.SetColumn(items[i], i); grid.Children.Add(items[i]); }
        return Add(grid);
    }

    public Form Note(string text)
    {
        var note = new TextBlock { Text = L.T(text), TextWrapping = TextWrapping.Wrap, Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"], Margin = new Thickness(cards ? 2 : 0, cards ? 2 : -4, 0, cards ? 8 : 0), Opacity = 0.8 };
        return Add(note);
    }

    public static Border Card(UIElement content) => new Border { Child = content, Padding = new Thickness(16, 12, 16, 12), MinHeight = 56, CornerRadius = new CornerRadius(4), BorderThickness = new Thickness(1) }.SetBrush("CardBackgroundFillColorDefaultBrush").SetBrush("CardStrokeColorDefaultBrush", border: true);

    private T Line<T>(string label, T editor, bool wide = false) where T : FrameworkElement
    {
        label = L.T(label);
        if (label.Length > 0) Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(editor, label.TrimEnd(':'));
        var text = new TextBlock { Text = label.TrimEnd(':'), TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
        if (cards && !wide)
        {
            var grid = new Grid { ColumnSpacing = 24 };
            grid.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
            grid.Children.Add(text);
            editor.VerticalAlignment = VerticalAlignment.Center;
            editor.HorizontalAlignment = HorizontalAlignment.Right;
            if (editor is TextBox or PasswordBox) editor.Width = 280; else if (editor is Grid) editor.Width = 340; else if (editor is ComboBox) editor.MinWidth = 160;
            Grid.SetColumn(editor, 1);
            grid.Children.Add(editor);
            Add(Card(grid));
            return editor;
        }
        if (label.Length == 0) { Add(cards ? Card(editor) : editor); return editor; }
        var stack = new StackPanel { Spacing = cards ? 8 : 4 };
        stack.Children.Add(text);
        stack.Children.Add(editor);
        Add(cards ? Card(stack) : stack);
        return editor;
    }

    public Form Text(string label, Func<string> get, Action<string> set, out TextBox box, string placeholder = "", bool multiline = false)
    {
        var editor = box = Line(label, new TextBox { Text = get().ReplaceLineEndings("\r"), PlaceholderText = L.T(placeholder), AcceptsReturn = multiline, TextWrapping = multiline ? TextWrapping.Wrap : TextWrapping.NoWrap, Height = multiline ? 84 : double.NaN, IsSpellCheckEnabled = false }, wide: multiline);
        editor.TextChanged += (_, _) => Raise();
        _commit.Add(() => set(multiline ? editor.Text.ReplaceLineEndings("\n") : editor.Text));
        return this;
    }
    public Form Text(string label, Func<string> get, Action<string> set, string placeholder = "", bool multiline = false) => Text(label, get, set, out _, placeholder, multiline);

    public Form Secret(string label, Func<string> get, Action<string> set, out PasswordBox box)
    {
        var editor = box = Line(label, new PasswordBox { Password = get() });
        editor.PasswordChanged += (_, _) => Raise();
        _commit.Add(() => set(editor.Password));
        return this;
    }
    public Form Secret(string label, Func<string> get, Action<string> set) => Secret(label, get, set, out _);

    public Form Toggle(string label, Func<bool> get, Action<bool> set, out ToggleBox box)
    {
        var editor = box = new ToggleBox(label, get(), cards);
        if (cards) Line(label, editor); else Add(editor);
        editor.Changed += Raise;
        _commit.Add(() => set(editor.IsChecked));
        return this;
    }
    public Form Toggle(string label, Func<bool> get, Action<bool> set) => Toggle(label, get, set, out _);

    public Form Number(string label, Func<double> get, Action<double> set, double min, double max, out NumberBox box)
    {
        var editor = box = Line(label, new NumberBox { Value = get(), Minimum = min, Maximum = max, SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact, HorizontalAlignment = HorizontalAlignment.Stretch, MinWidth = 120, ValidationMode = NumberBoxValidationMode.InvalidInputOverwritten });
        editor.ValueChanged += (_, _) => Raise();
        _commit.Add(() => { if (!double.IsNaN(editor.Value)) set(editor.Value); });
        return this;
    }
    public Form Number(string label, Func<double> get, Action<double> set, double min, double max) => Number(label, get, set, min, max, out _);

    public Form Choice<T>(string label, IReadOnlyList<(T Value, string Text)> options, Func<T> get, Action<T> set, out ComboBox box) where T : notnull
    {
        var editor = box = Line(label, new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch });
        foreach (var o in options) editor.Items.Add(L.T(o.Text));
        editor.SelectedIndex = Math.Max(0, options.ToList().FindIndex(o => o.Value.Equals(get())));
        editor.SelectionChanged += (_, _) => Raise();
        _commit.Add(() => set(options[editor.SelectedIndex].Value));
        return this;
    }
    public Form Choice<T>(string label, IReadOnlyList<(T Value, string Text)> options, Func<T> get, Action<T> set) where T : notnull => Choice(label, options, get, set, out _);

    /// <summary>A text with suggestions, which may take a moment to collect. An empty text shows as <paramref name="none"/>.</summary>
    public Form Suggest(string label, Func<IReadOnlyList<string>> options, Func<string> get, Action<string> set, string none)
    {
        none = L.T(none);
        var start = get() is { Length: > 0 } value ? value : none;
        var editor = Line(label, new ComboBox { IsEditable = true, HorizontalAlignment = HorizontalAlignment.Stretch });
        if (cards) editor.Width = 280;
        // A text without an item does not survive until the box appears.
        foreach (var o in new[] { none, start }.Distinct()) editor.Items.Add(o);
        editor.SelectedItem = start;
        editor.TextSubmitted += (_, _) => Raise();
        editor.SelectionChanged += (_, _) => Raise();
        _commit.Add(() => set(editor.Text.Trim() is var text && text == none ? "" : text));
        _ = FillAsync();
        return this;

        async Task FillAsync()
        {
            try { foreach (var o in await Task.Run(options)) if (!editor.Items.Contains(o)) editor.Items.Add(o); }
            catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException) { } // the text can still be typed
        }
    }

    public Form Radio<T>(string title, IReadOnlyList<(T Value, string Text)> options, Func<T> get, Action<T> set, out RadioButtons box) where T : notnull
    {
        var editor = box = new RadioButtons();
        foreach (var o in options) editor.Items.Add(L.T(o.Text));
        // Side by side when the texts are short enough, as WinSCP lays them out.
        if (!cards && options.Sum(o => L.T(o.Text).Length + 6) <= 60) editor.MaxColumns = options.Count;
        editor.SelectedIndex = Math.Max(0, options.ToList().FindIndex(o => o.Value.Equals(get())));
        editor.SelectionChanged += (_, _) => Raise();
        _commit.Add(() => { if (editor.SelectedIndex >= 0) set(options[editor.SelectedIndex].Value); });
        Line(title, editor, wide: true);
        return this;
    }
    public Form Radio<T>(string title, IReadOnlyList<(T Value, string Text)> options, Func<T> get, Action<T> set) where T : notnull => Radio(title, options, get, set, out _);

    /// <summary>A path with a browse button.</summary>
    public Form PathBox(string label, Func<string> get, Action<string> set, Window owner, bool folder, out TextBox box, params string[] extensions)
    {
        var grid = new Grid { ColumnSpacing = 8 };
        grid.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        var editor = box = new TextBox { Text = get(), IsSpellCheckEnabled = false };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(editor, L.T(label).TrimEnd(':'));
        editor.TextChanged += (_, _) => Raise();
        var browse = new Button { Content = L.T("Browse…") };
        browse.Click += async (_, _) => { if ((folder ? await Pick.FolderAsync(owner) : await Pick.FileAsync(owner, extensions)) is { } path) editor.Text = path; };
        Grid.SetColumn(browse, 1);
        grid.Children.Add(editor);
        grid.Children.Add(browse);
        Line(label, grid);
        _commit.Add(() => set(editor.Text.Trim()));
        return this;
    }
    public Form PathBox(string label, Func<string> get, Action<string> set, Window owner, bool folder, params string[] extensions) => PathBox(label, get, set, owner, folder, out _, extensions);

    public Form Action(string text, Action action, out Button button)
    {
        button = new Button { Content = L.T(text), Margin = new Thickness(0, cards ? 4 : 0, 0, cards ? 4 : 0) };
        button.Click += (_, _) => action();
        return Add(button);
    }
    public Form Action(string text, Action action) => Action(text, action, out _);

    public ScrollViewer Scroll() => new() { Content = View, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Padding = cards ? new Thickness(24, 20, 24, 24) : new Thickness(0, 0, 14, 0) };
}

/// <summary>Classic file dialogs, parented to a window.</summary>
public static class Pick
{
    private static T Init<T>(T picker, Window owner) { WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(owner)); return picker; }

    public static async Task<string?> FileAsync(Window owner, params string[] extensions)
    {
        var picker = Init(new Windows.Storage.Pickers.FileOpenPicker(), owner);
        foreach (var e in extensions) picker.FileTypeFilter.Add(e);
        picker.FileTypeFilter.Add("*");
        return (await picker.PickSingleFileAsync())?.Path;
    }

    public static async Task<IReadOnlyList<string>> FilesAsync(Window owner)
    {
        var picker = Init(new Windows.Storage.Pickers.FileOpenPicker(), owner);
        picker.FileTypeFilter.Add("*");
        return [.. (await picker.PickMultipleFilesAsync()).Select(f => f.Path)];
    }

    public static async Task<string?> FolderAsync(Window owner)
    {
        var picker = Init(new Windows.Storage.Pickers.FolderPicker(), owner);
        picker.FileTypeFilter.Add("*");
        return (await picker.PickSingleFolderAsync())?.Path;
    }

    public static async Task<string?> SaveAsync(Window owner, string name, string extension)
    {
        var picker = Init(new Windows.Storage.Pickers.FileSavePicker { SuggestedFileName = name }, owner);
        picker.FileTypeChoices.Add(extension.TrimStart('.').ToUpperInvariant(), [extension]);
        return (await picker.PickSaveFileAsync())?.Path;
    }
}
