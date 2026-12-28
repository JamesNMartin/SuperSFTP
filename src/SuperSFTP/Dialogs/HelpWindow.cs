using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;
using SuperSFTP.Core.Config;
using SuperSFTP.Core.Scripting;
using SuperSFTP.Main;
using SuperSFTP.Ui;

namespace SuperSFTP.Dialogs;

/// <summary>The help pages, with a list of topics and a search. The pages are in Help/help.md; the lists of keys and commands are made here.</summary>
public sealed partial class HelpWindow : DialogWindow
{
    private static HelpWindow? _open;
    private readonly List<HelpTopic> _topics;
    private readonly NavigationView _view = new() { PaneDisplayMode = NavigationViewPaneDisplayMode.Left, IsSettingsVisible = false, IsBackButtonVisible = NavigationViewBackButtonVisible.Collapsed, IsPaneToggleButtonVisible = false, OpenPaneLength = 270, AlwaysShowHeader = true };
    private readonly Dictionary<string, NavigationViewItem> _items = [];
    private string _words = "";

    /// <summary>Shows a topic, in the help window that is open if there is one.</summary>
    public static void Show(MainWindow main, string topic = "start")
    {
        if (_open == null) { _open = new HelpWindow(main); _open.Closed += (_, _) => _open = null; _open.Open(); }
        else _open.Activate();
        _open.GoTo(topic);
    }

    private HelpWindow(MainWindow main) : base(null, "Help")
    {
        Modal = false;
        Resizable = true;
        Size = (1000, 680);
        _topics = HelpText.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Help", "help.md")));
        _topics.Add(Keys(main));
        _topics.Add(new("scriptcommands", L.T("Commands of scripts"), "\uE943", [.. ScriptHelp.All.SelectMany(c => new[] { Heading(c.Name), Text(c.Summary + "."), Code(c.Text) })]));
        _topics.Add(new("commandline", L.T("Command line"), "\uE756", [Code(ProgramArguments.Usage)]));

        AutomationProperties.SetName(_view, L.T("Topics"));
        foreach (var t in _topics)
        {
            var item = _items[t.Id] = new NavigationViewItem { Content = t.Title, Icon = new FontIcon { Glyph = t.Glyph } };
            ToolTipService.SetToolTip(item, t.Title);
            _view.MenuItems.Add(item);
        }
        _view.SelectionChanged += (_, e) => { if (_topics.Find(t => ReferenceEquals(_items[t.Id], e.SelectedItem)) is { } topic) { _view.Header = topic.Title; _view.Content = Page(topic); } };
        var search = new AutoSuggestBox { PlaceholderText = L.T("Search"), QueryIcon = new SymbolIcon(Symbol.Find) };
        AutomationProperties.SetName(search, L.T("Search"));
        search.TextChanged += (_, e) =>
        {
            if (e.Reason != AutoSuggestionBoxTextChangeReason.UserInput) return;
            var found = HelpText.Search(_topics, search.Text).Select(t => t.Title).ToList();
            search.ItemsSource = found.Count > 0 || search.Text.Trim().Length == 0 ? found : [L.T("Nothing found")];
        };
        search.UpdateTextOnSelect = false;
        search.QuerySubmitted += (_, e) =>
        {
            var topic = e.ChosenSuggestion is string title ? _topics.Find(t => t.Title == title) : HelpText.Search(_topics, search.Text).FirstOrDefault();
            if (topic == null) return;
            _words = search.Text.Trim();
            GoTo(topic.Id, keepWords: true);
        };
        _view.AutoSuggestBox = search;
        Body = _view;
        BodyMargin = new(0);
        main.Closed += (_, _) => CloseNow();
        AddButton("Close", () => Finish(true), isDefault: true);
    }

    private void GoTo(string id, bool keepWords = false)
    {
        if (!keepWords) _words = "";
        if (!_items.TryGetValue(id, out var item)) return;
        if (ReferenceEquals(_view.SelectedItem, item)) _view.Content = Page(_topics.Find(t => t.Id == id)!);
        else _view.SelectedItem = item;
    }

    // ---- Lists that are made from the program ----

    private static HelpBlock Heading(string text) => new(HelpBlockKind.Heading, [new(HelpStyle.Plain, text)]);
    private static HelpBlock Text(string text) => new(HelpBlockKind.Paragraph, [new(HelpStyle.Plain, text)]);
    private static HelpBlock Code(string text) => new(HelpBlockKind.Code, [new(HelpStyle.Code, text)]);
    private static HelpBlock Table(IEnumerable<(string Key, string Text)> rows) =>
        new(HelpBlockKind.Table, [], [.. rows.Prepend((L.T("Keys"), L.T("Command"))).Select(r => (IReadOnlyList<IReadOnlyList<HelpSpan>>)[[new HelpSpan(HelpStyle.Strong, r.Item1)], [new HelpSpan(HelpStyle.Plain, r.Item2)]])]);

    private static HelpTopic Keys(MainWindow main)
    {
        (string Key, string Text)[] basics = [("Enter", "Open the directory or file"), ("Backspace", "Parent directory"), ("Tab", "Other panel"), ("Space", "Size of the directory"), ("A … Z", "Jump to a file by name"), ("Ctrl+Tab", "Next tab")];
        string[] mouse = ["Drag to the other panel, to a directory, or to Explorer. Hold Shift to move. Explorer always gets copies of the server's files.", "Click a part of the path to go there; double-click the bar to type a path.", "Right-click a column header to choose columns; double-click a divider to fit."];
        (string Key, string Text)[] terminal =
        [
            ("Ctrl+C, Ctrl+Shift+C", "Copy the selected text; without a selection, Ctrl+C interrupts the program"), ("Ctrl+V, Shift+Ins", "Paste text"), ("Ctrl+Shift+A", "Select All"),
            ("Shift+PgUp, Shift+PgDn", "Scroll by a page"), ("Ctrl+Click", "Open a link"), ("Shift+Drag", "Select text while a program uses the mouse"),
        ];
        return new("keys", L.T("Keyboard and mouse"), "\uE765",
        [
            Heading(L.T("Mouse")), .. mouse.Select(m => new HelpBlock(HelpBlockKind.Bullet, [new(HelpStyle.Plain, L.T(m))])),
            Heading(L.T("Keyboard")), Table(basics.Select(b => (L.T(b.Key), L.T(b.Text)))),
            Heading(L.T("In the terminal")), Table(terminal.Select(b => (L.T(b.Key), L.T(b.Text)))),
            Heading(L.T("Commands")), Table(main.Tools.All.Values.Where(c => c.Shortcut.Length > 0).OrderBy(c => c.Text, StringComparer.CurrentCulture).Select(c => (c.Shortcut, c.Text.TrimEnd('…')))),
        ]);
    }

    // ---- Pages ----

    private ScrollViewer Page(HelpTopic topic)
    {
        var page = new StackPanel { Padding = new Thickness(56, 4, 40, 32), MaxWidth = 860, HorizontalAlignment = HorizontalAlignment.Left };
        var number = 0;
        foreach (var b in topic.Blocks)
        {
            number = b.Kind == HelpBlockKind.Number ? number + 1 : 0;
            page.Children.Add(b.Kind switch
            {
                HelpBlockKind.Heading => HeadingLine(b.Spans),
                HelpBlockKind.Bullet or HelpBlockKind.Number => Item(number == 0 ? "•" : number + ".", b.Spans),
                HelpBlockKind.Code => CodeBox(b.Text),
                HelpBlockKind.Table => TableCard(b.Rows!),
                _ => Line(b.Spans, new Thickness(0, 0, 0, 12)),
            });
        }
        return new ScrollViewer { Content = page, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
    }

    private TextBlock HeadingLine(IReadOnlyList<HelpSpan> spans)
    {
        var line = Line(spans, new Thickness(0, 16, 0, 8));
        line.Style = (Style)Application.Current.Resources["BodyStrongTextBlockStyle"];
        line.FontSize = 16;
        line.LineHeight = 22;
        AutomationProperties.SetHeadingLevel(line, Microsoft.UI.Xaml.Automation.Peers.AutomationHeadingLevel.Level2);
        return line;
    }

    private Grid Item(string mark, IReadOnlyList<HelpSpan> spans)
    {
        var grid = new Grid { Margin = new Thickness(4, 0, 0, 8), ColumnDefinitions = { new() { Width = new GridLength(22) }, new() } };
        grid.Children.Add(new TextBlock { Text = mark, LineHeight = 20 });
        var line = Line(spans, default);
        Grid.SetColumn(line, 1);
        grid.Children.Add(line);
        return grid;
    }

    private static Grid CodeBox(string text)
    {
        var code = new TextBlock { Text = text, FontFamily = new FontFamily("Cascadia Mono, Consolas"), FontSize = 12, IsTextSelectionEnabled = true, Margin = new Thickness(16, 12, 48, 12) };
        var copy = new Button { Style = (Style)Application.Current.Resources["ToolButton"], Content = CommandTools.Icon("\uE8C8"), HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(6) };
        copy.Click += (_, _) => { var p = new Windows.ApplicationModel.DataTransfer.DataPackage(); p.SetText(text.ReplaceLineEndings("\r\n")); Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(p); };
        ToolTipService.SetToolTip(copy, L.T("Copy"));
        AutomationProperties.SetName(copy, L.T("Copy"));
        return new Grid
        {
            Margin = new Thickness(0, 0, 0, 16), CornerRadius = new CornerRadius(4), BorderThickness = new Thickness(1),
            Children = { new ScrollViewer { Content = code, HorizontalScrollMode = ScrollMode.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollMode = ScrollMode.Disabled, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled }, copy },
        }.SetBrush("CardBackgroundFillColorSecondaryBrush").SetBrush("CardStrokeColorDefaultBrush", border: true);
    }

    private Border TableCard(IReadOnlyList<IReadOnlyList<IReadOnlyList<HelpSpan>>> rows)
    {
        var grid = new Grid { ColumnDefinitions = { new() { Width = GridLength.Auto, MinWidth = 150, MaxWidth = 320 }, new() } };
        for (var r = 0; r < rows.Count; r++)
        {
            grid.RowDefinitions.Add(new() { Height = GridLength.Auto });
            if (r > 0) { var rule = new Border { Height = 1, VerticalAlignment = VerticalAlignment.Top }.SetBrush("DividerStrokeColorDefaultBrush"); Grid.SetRow(rule, r); Grid.SetColumnSpan(rule, 2); grid.Children.Add(rule); }
            for (var c = 0; c < rows[r].Count; c++)
            {
                var cell = Line(rows[r][c], new Thickness(16, 9, 16, 9));
                if (r == 0) { cell.Opacity = 0.7; foreach (var i in cell.Inlines) i.FontWeight = FontWeights.Normal; }
                Grid.SetRow(cell, r);
                Grid.SetColumn(cell, c);
                grid.Children.Add(cell);
            }
        }
        return new Border { Child = grid, Margin = new Thickness(0, 0, 0, 16), CornerRadius = new CornerRadius(4), BorderThickness = new Thickness(1) }.SetBrush("CardBackgroundFillColorDefaultBrush").SetBrush("CardStrokeColorDefaultBrush", border: true);
    }

    private TextBlock Line(IReadOnlyList<HelpSpan> spans, Thickness margin)
    {
        var line = new TextBlock { TextWrapping = TextWrapping.Wrap, LineHeight = 20, Margin = margin, IsTextSelectionEnabled = true };
        foreach (var s in spans)
        {
            var run = new Run { Text = s.Text };
            switch (s.Style)
            {
                case HelpStyle.Strong: run.FontWeight = FontWeights.SemiBold; break;
                case HelpStyle.Emphasis: run.FontStyle = Windows.UI.Text.FontStyle.Italic; break;
                case HelpStyle.Code: run.FontFamily = new FontFamily("Cascadia Mono, Consolas"); run.FontSize = 13; break;
                case HelpStyle.Link:
                    var link = new Hyperlink { Inlines = { run }, UnderlineStyle = UnderlineStyle.None };
                    link.Click += (_, _) => { if (s.Target.StartsWith('#')) GoTo(s.Target[1..]); else Launch.Open(s.Target); };
                    line.Inlines.Add(link);
                    continue;
            }
            line.Inlines.Add(run);
        }
        var text = string.Concat(spans.Select(s => s.Text));
        foreach (var word in _words.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            var mark = new TextHighlighter { Background = new SolidColorBrush(Microsoft.UI.Colors.Gold), Foreground = new SolidColorBrush(Microsoft.UI.Colors.Black) };
            for (var at = text.IndexOf(word, StringComparison.CurrentCultureIgnoreCase); at >= 0; at = text.IndexOf(word, at + word.Length, StringComparison.CurrentCultureIgnoreCase)) mark.Ranges.Add(new TextRange(at, word.Length));
            if (mark.Ranges.Count > 0) line.TextHighlighters.Add(mark);
        }
        return line;
    }
}
