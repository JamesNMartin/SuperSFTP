using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using SuperSFTP.Core.Files;
using SuperSFTP.Ui;
using Windows.Foundation;

namespace SuperSFTP.Panels;

/// <summary>A detail row. Lays its cells out from the panel's shared columns, which is much cheaper than a Grid per row.</summary>
public sealed partial class FileRow : Panel
{
    private readonly Image _icon = new() { Width = 16, Height = 16 };
    private readonly FontIcon _overlay = new() { FontSize = 8, Visibility = Visibility.Collapsed };
    private readonly List<TextBlock> _cells = [];
    private FileEntry? _entry;
    private ColumnLayout? _layout;
    private TextBox? _editor;
    private static double RowHeight => App.Config.Settings.CompactRows ? 22 : 28;

    public FileRow()
    {
        Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
        Children.Add(_icon);
        Children.Add(_overlay);
        DataContextChanged += (_, e) => Bind(e.NewValue as FileEntry);
        Unloaded += (_, _) => { if (_layout != null) _layout.Resized -= InvalidateMeasure; _layout = null; if (_entry != null) _entry.Refreshed -= Update; };
        Loaded += (_, _) => { if (_layout == null && _entry != null) Bind(_entry); };
        ActualThemeChanged += (_, _) => Update();
    }

    private void Bind(FileEntry? entry)
    {
        if (_entry != null) _entry.Refreshed -= Update;
        if (_layout != null) _layout.Resized -= InvalidateMeasure;
        EndRename(false);
        _entry = entry;
        _layout = entry?.Panel.Layout;
        if (entry == null) return;
        entry.Refreshed += Update;
        _layout!.Resized += InvalidateMeasure;
        Update();
    }

    private void Update()
    {
        if (_entry == null || _layout == null) return;
        var item = _entry.Item;
        _icon.Source = item.IsParent ? null : ShellIcons.Get(item, _entry.Panel.IsLocal, false);
        _overlay.Visibility = item.IsLink || item.IsParent || item.Encrypted ? Visibility.Visible : Visibility.Collapsed;
        _overlay.Glyph = item.IsParent ? "\uE74A" : item.IsLink ? "\uE71B" : "\uE72E";
        _overlay.FontSize = item.IsParent ? 12 : 8;
        var visible = _layout.Visible.ToList();
        while (_cells.Count < visible.Count) { var cell = new TextBlock { TextTrimming = TextTrimming.CharacterEllipsis, IsHitTestVisible = false }; _cells.Add(cell); Children.Add(cell); }
        var settings = App.Config.Settings;
        var color = _entry.Panel.ColorOf(item);
        for (var i = 0; i < _cells.Count; i++)
        {
            var cell = _cells[i];
            if (i >= visible.Count) { cell.Text = ""; continue; }
            var d = visible[i].Definition;
            cell.Text = d.Text(_entry);
            cell.FontSize = settings.PanelFontSize;
            if (settings.PanelFont.Length > 0) cell.FontFamily = new FontFamily(settings.PanelFont); else cell.ClearValue(TextBlock.FontFamilyProperty);
            cell.TextAlignment = d.Right ? TextAlignment.Right : TextAlignment.Left;
            if (color is { } c) cell.Foreground = c; else cell.ClearValue(TextBlock.ForegroundProperty);
        }
        Opacity = item.Hidden && !item.IsParent ? 0.55 : 1;
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(this, item.Name);
        InvalidateMeasure();
    }

    protected override Size MeasureOverride(Size available)
    {
        var height = Math.Max(RowHeight, Math.Ceiling(App.Config.Settings.PanelFontSize * 1.6));
        _icon.Measure(new Size(16, 16));
        _overlay.Measure(new Size(20, height));
        if (_layout == null) return new Size(0, height);
        var i = 0;
        foreach (var column in _layout.Visible)
        {
            if (i >= _cells.Count) break;
            _cells[i++].Measure(new Size(Math.Max(0, column.Width - (column.Definition.Id == "Name" ? 42 : 12)), height));
        }
        _editor?.Measure(new Size(NameWidth, height + 4));
        return new Size(_layout.TotalWidth, height);
    }

    private double NameWidth => Math.Max(60, (_layout?.Visible.First(c => c.Definition.Id == "Name").Width ?? 100) - 34);

    protected override Size ArrangeOverride(Size size)
    {
        if (_layout == null) return size;
        double x = 0;
        var i = 0;
        foreach (var column in _layout.Visible)
        {
            if (i >= _cells.Count) break;
            var cell = _cells[i++];
            var y = Math.Max(0, (size.Height - cell.DesiredSize.Height) / 2);
            if (column.Definition.Id == "Name")
            {
                _icon.Arrange(new Rect(x + 14, (size.Height - 16) / 2, 16, 16));
                _overlay.Arrange(_entry?.Item.IsParent == true ? new Rect(x + 14, 0, 16, size.Height) : new Rect(x + 22, size.Height / 2 - 1, 10, 10));
                cell.Arrange(new Rect(x + 38, y, Math.Max(0, column.Width - 42), cell.DesiredSize.Height));
                _editor?.Arrange(new Rect(x + 33, -1, NameWidth, size.Height + 2));
            }
            else cell.Arrange(new Rect(x + 6, y, Math.Max(0, column.Width - 12), cell.DesiredSize.Height));
            x += column.Width;
        }
        return size;
    }

    /// <summary>Edits the name in place.</summary>
    public void BeginRename()
    {
        if (_entry == null || _editor != null) return;
        var entry = _entry;
        _editor = new TextBox { Text = entry.Name, MinHeight = 0, Height = 26, Padding = new Thickness(5, 2, 4, 0), FontSize = App.Config.Settings.PanelFontSize, IsSpellCheckEnabled = false };
        Children.Add(_editor);
        _editor.Loaded += (s, _) =>
        {
            var box = (TextBox)s;
            box.Focus(FocusState.Programmatic);
            var dot = entry.Item.IsDirectory || App.Config.Settings.RenameWholeName ? -1 : entry.Name.LastIndexOf('.');
            box.Select(0, dot > 0 ? dot : entry.Name.Length);
        };
        _editor.LostFocus += (_, _) => EndRename(true);
        _editor.PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Windows.System.VirtualKey.Enter) { e.Handled = true; EndRename(true); entry.Panel.FocusList(); }
            else if (e.Key == Windows.System.VirtualKey.Escape) { e.Handled = true; EndRename(false); entry.Panel.FocusList(); }
        };
        InvalidateMeasure();
    }

    private void EndRename(bool accept)
    {
        if (_editor is not { } editor) return;
        _editor = null;
        Children.Remove(editor);
        var name = editor.Text.Trim();
        if (accept && _entry is { } entry && name.Length > 0 && name != entry.Name) entry.Panel.RaiseRename(entry, name);
    }
}

/// <summary>A thumbnail: a large icon, or the picture itself for local images, above the name.</summary>
public sealed partial class FileTile : UserControl
{
    private readonly Image _image = new() { Width = 72, Height = 56, Stretch = Stretch.Uniform };
    private readonly TextBlock _name = new() { TextTrimming = TextTrimming.CharacterEllipsis, TextAlignment = TextAlignment.Center, TextWrapping = TextWrapping.Wrap, MaxLines = 2, FontSize = 12 };
    private static readonly string[] Pictures = ["png", "jpg", "jpeg", "gif", "bmp", "webp", "ico", "tif", "tiff"];

    public FileTile()
    {
        var stack = new StackPanel { Width = 112, Height = 108, Padding = new Thickness(8), Spacing = 4 };
        stack.Children.Add(_image);
        stack.Children.Add(_name);
        Content = stack;
        DataContextChanged += (_, e) =>
        {
            if (e.NewValue is not FileEntry entry) return;
            _name.Text = entry.Name;
            Opacity = entry.Item.Hidden && !entry.Item.IsParent ? 0.55 : 1;
            var picture = entry.Panel.IsLocal && !entry.Item.IsDirectory && Pictures.Contains(entry.Item.Extension.ToLowerInvariant()) && entry.Item.Size < 30_000_000;
            _image.Stretch = picture ? Stretch.Uniform : Stretch.None;
            _image.Source = picture ? new Microsoft.UI.Xaml.Media.Imaging.BitmapImage(new Uri(entry.Item.FullPath)) { DecodePixelHeight = 112 } : ShellIcons.Get(entry.Item, entry.Panel.IsLocal, true);
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(this, entry.Name);
        };
    }
}
