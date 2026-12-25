using System.Globalization;
using System.Runtime.InteropServices;
using Microsoft.UI.Xaml;
using SuperSFTP.Core.Config;
using SuperSFTP.Core.Files;
using SuperSFTP.Ui;

namespace SuperSFTP.Panels;

/// <summary>One line of a panel.</summary>
public sealed class FileEntry(FileItem item, FilePanel panel)
{
    public FileItem Item { get; } = item;
    public FilePanel Panel { get; } = panel;
    /// <summary>Filled in by "Calculate Directory Sizes".</summary>
    public long? DirectorySize { get; set; }
    public string Name => Item.Name;
    public event Action? Refreshed;
    public void Refresh() => Refreshed?.Invoke();
    public string TypeName => ShellIcons.TypeName(Item);
    public long Size => Item.IsDirectory ? DirectorySize ?? 0 : Item.Size;
}

public sealed class ColumnDefinition(string id, string title, double width, Func<FileEntry, string> text, Comparison<FileEntry> compare, bool right = false, bool visible = true)
{
    public string Id { get; } = id;
    public string Title => Core.Config.L.T(title);
    public double DefaultWidth { get; } = width;
    public Func<FileEntry, string> Text { get; } = text;
    public Comparison<FileEntry> Compare { get; } = compare;
    public bool Right { get; } = right;
    public bool DefaultVisible { get; } = visible;
}

public sealed class Column(ColumnDefinition definition)
{
    public ColumnDefinition Definition { get; } = definition;
    public double Width { get; set; } = definition.DefaultWidth;
    public bool Visible { get; set; } = definition.DefaultVisible;
}

/// <summary>The columns of one panel, shared by its header and its rows.</summary>
public sealed class ColumnLayout
{
    public IReadOnlyList<Column> Columns { get; private set; } = [];
    public IEnumerable<Column> Visible => Columns.Where(c => c.Visible);
    public double TotalWidth => Visible.Sum(c => c.Width);
    /// <summary>Widths changed; rows only need another layout pass.</summary>
    public event Action? Resized;

    public void Use(bool local, PanelSettings settings)
    {
        var all = (local ? Local : Remote).Select(d => new Column(d)).ToList();
        foreach (var c in all)
        {
            if (settings.Columns.Find(s => s.Id == c.Definition.Id) is not { } saved) continue;
            c.Width = Math.Clamp(saved.Width, 24, 2000);
            c.Visible = saved.Visible || c.Definition.Id == "Name";
        }
        Columns = [.. all.OrderBy(c => settings.Columns.FindIndex(s => s.Id == c.Definition.Id) is >= 0 and var i ? i : 100)];
    }

    public void Save(PanelSettings settings) => settings.Columns = [.. Columns.Select(c => new ColumnSetting { Id = c.Definition.Id, Width = c.Width, Visible = c.Visible })];
    public void RaiseResized() => Resized?.Invoke();

    [DllImport("shlwapi", CharSet = CharSet.Unicode)] private static extern int StrCmpLogicalW(string a, string b);

    public static int CompareNames(string a, string b) => App.Config.Settings.NaturalSort ? StrCmpLogicalW(a, b) : string.Compare(a, b, StringComparison.CurrentCultureIgnoreCase);
    private static int ByName(FileEntry a, FileEntry b) => CompareNames(a.Name, b.Name);
    private static Comparison<FileEntry> By<T>(Func<FileEntry, T> key) where T : IComparable<T> => (a, b) => key(a).CompareTo(key(b));
    private static Comparison<FileEntry> ByText(Func<FileEntry, string> key) => (a, b) => string.Compare(key(a), key(b), StringComparison.CurrentCultureIgnoreCase);

    public static string FormatSize(long bytes) => App.Config.Settings.SizeFormat switch
    {
        SizeFormat.Bytes => bytes.ToString("N0", CultureInfo.CurrentCulture),
        SizeFormat.Kilobytes => ((bytes + 1023) / 1024).ToString("N0", CultureInfo.CurrentCulture) + " KB",
        _ => ShortSize(bytes),
    };

    public static string ShortSize(double bytes)
    {
        string[] units = ["B", "KB", "MB", "GB", "TB", "PB"];
        var i = 0;
        while (bytes >= 1024 && i < units.Length - 1) { bytes /= 1024; i++; }
        return $"{(i == 0 || bytes >= 100 ? bytes.ToString("0", CultureInfo.CurrentCulture) : bytes.ToString("0.#", CultureInfo.CurrentCulture))} {units[i]}";
    }

    private static string FormatTime(FileEntry e) => e.Item.Modified is not { } t ? "" : e.Item.ModifiedPrecision >= TimeSpan.FromDays(1) ? t.ToLocalTime().ToShortDateString() : t.ToLocalTime().ToString("G", CultureInfo.CurrentCulture);

    private static string Attributes(FileEntry e)
    {
        var a = e.Item.LocalAttributes;
        return string.Concat(a.HasFlag(FileAttributes.ReadOnly) ? "r" : "", a.HasFlag(FileAttributes.Hidden) ? "h" : "", a.HasFlag(FileAttributes.System) ? "s" : "", a.HasFlag(FileAttributes.Archive) ? "a" : "", a.HasFlag(FileAttributes.Compressed) ? "c" : "", a.HasFlag(FileAttributes.Encrypted) ? "e" : "");
    }

    private static readonly ColumnDefinition[] Shared =
    [
        new("Name", "Name", 250, e => e.Name, ByName),
        new("Size", "Size", 80, e => e.Item.IsDirectory && e.DirectorySize == null ? "" : FormatSize(e.Size), By(e => e.Size), right: true),
        new("Type", "Type", 130, e => e.TypeName, ByText(e => e.TypeName)),
        new("Changed", "Changed", 145, FormatTime, By(e => e.Item.Modified ?? DateTime.MinValue)),
    ];
    private static readonly ColumnDefinition[] Local = [.. Shared,
        new("Attr", "Attr", 50, Attributes, ByText(Attributes), visible: false), new("Ext", "Ext", 50, e => e.Item.Extension, ByText(e => e.Item.Extension), visible: false)];
    private static readonly ColumnDefinition[] Remote = [Shared[0], Shared[1], new("Type", "Type", 130, e => e.TypeName, ByText(e => e.TypeName), visible: false), Shared[3],
        new("Rights", "Rights", 85, e => e.Item.Permissions?.ToString() ?? "", ByText(e => e.Item.Permissions?.ToString() ?? "")),
        new("Owner", "Owner", 80, e => e.Item.Owner, ByText(e => e.Item.Owner)), new("Group", "Group", 80, e => e.Item.Group, ByText(e => e.Item.Group), visible: false),
        new("Link", "Link target", 120, e => e.Item.LinkTarget ?? "", ByText(e => e.Item.LinkTarget ?? ""), visible: false), new("Ext", "Ext", 50, e => e.Item.Extension, ByText(e => e.Item.Extension), visible: false)];
}
