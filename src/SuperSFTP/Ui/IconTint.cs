using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;

namespace SuperSFTP.Ui;

/// <summary>Which color each icon of the Windows icon font has. The colors themselves, one for each theme, are in App.xaml.</summary>
public static class IconTint
{
    private static readonly Dictionary<string, string> ByGlyph = new (string Color, string Glyphs)[]
    {
        // folders, bookmarks, keys
        ("Yellow", "\uE8DA\uE838\uEC50\uE8B7\uE8F4\uE8A4\uE734\uE8D7\uE192\uE72E\uE785\uE8A9\uE8D4\uE894"),
        // what brings up to date, starts or arrives
        ("Green", "\uE72C\uE895\uE117\uE896\uE768\uE703\uE73E\uE762\uE8B5\uE9F9"),
        // where to go, what to look at and what to copy
        ("Blue", "\uE72B\uE72A\uE74A\uE74B\uE8AB\uE8C8\uF413\uE898\uE77F\uE74E\uE792\uE946\uE897\uE9CE\uE774\uE753\uE721\uE710\uE738\uE8B3\uE8E6\uE8E5\uE8A7\uE71B\uE7A7\uE7A6\uE8AD\uE751\uE7C3\uE737"),
        // what removes or fails
        ("Red", "\uE74D\uE711\uEA39\uE8CD"),
        // changes and settings
        ("Orange", "\uE70F\uE7AC\uE8AC\uE8DE\uE713\uE769\uE80F\uE777\uEC4A"),
        // servers, views
        ("Teal", "\uE968\uE71C\uE8FD\uECA5\uE7F8\uE756\uEDA2\uE9A6\uE8EF\uE7B3"),
        ("Purple", "\uE790\uE943\uE8CB\uE765"),
    }.SelectMany(t => t.Glyphs.Select(g => (Glyph: g.ToString(), t.Color))).ToDictionary(t => t.Glyph, t => t.Color);

    /// <summary>Commands whose symbol has another meaning elsewhere.</summary>
    private static readonly Dictionary<string, string> ByCommand = new() { ["ParentDirectory"] = "Yellow", ["SiteManager"] = "Teal", ["QueueCancelAll"] = "Red" };

    /// <summary>The key of the style in App.xaml, or null for an icon in the color of the text.</summary>
    public static string? StyleFor(string glyph, string command = "") => ByCommand.TryGetValue(command, out var color) || ByGlyph.TryGetValue(glyph, out color) ? $"Icon{color}" : null;

    /// <summary>For what takes no style, such as the icon of a tab.</summary>
    public static Brush? BrushFor(string glyph) =>
        StyleFor(glyph) is { } style && Application.Current.Resources.ThemeDictionaries[Theme.IsDark ? "Dark" : "Light"] is ResourceDictionary colors ? (Brush)colors[style + "Brush"] : null;
}
