using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text;
using SuperSFTP.Core.Config;

namespace SuperSFTP.Core.Files;

/// <summary>
/// Says which files and directories are meant: <c>*.html; images/ | *.bak; .git/</c>. What stands after the line is left out.
/// A slash at the end makes a mask for directories, one inside compares the whole path, and "./" at the beginning stands for
/// the directory where the operation starts. Masks for files can go on with sizes and times: <c>*.log&gt;1M&lt;=7D</c>.
/// </summary>
/// <remarks>Written after the public description at https://winscp.net/eng/docs/file_mask.</remarks>
public sealed class FileMask
{
    private const string Operators = "<>", Special = "|;,<>";
    private static readonly string[] TimeFormats = ["yyyy-M-d", "yyyy-M-d H:mm", "yyyy-M-d H:mm:ss"];

    /// <summary>One side of the line. Masks for files say nothing about directories, and the other way round.</summary>
    private sealed class Side
    {
        public List<Rule> Files { get; } = [];
        public List<Rule> Directories { get; } = [];
    }

    private sealed record Rule(PathPattern Pattern, List<Limit> Limits);

    /// <summary>A size, or a time in UTC, that the file has to be above or below.</summary>
    private readonly record struct Limit(bool Above, bool OrEqual, long? Size, DateTime Time)
    {
        public bool Allows(long? size, DateTime? time)
        {
            if ((Size == null ? time?.CompareTo(Time) : size?.CompareTo(Size.Value)) is not { } order) return false; // not known
            return order == 0 ? OrEqual : order > 0 == Above;
        }
    }

    private readonly Side _include = new(), _exclude = new();

    public static FileMask Any { get; } = new("");

    public string Text { get; }

    /// <param name="root">The directory that "./" stands for.</param>
    /// <exception cref="FormatException">The mask is not valid.</exception>
    public FileMask(string text, string? root = null)
    {
        Text = text;
        var now = DateTime.Now;
        var side = _include;
        var entry = new StringBuilder();
        var limits = -1; // where the sizes and times begin in the entry
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            var special = Special.Contains(c);
            if (special && limits < 0 && i + 1 < text.Length && text[i + 1] == c) i++; // doubled: the character itself
            else if (special && !Operators.Contains(c))
            {
                Finish();
                if (c != '|') continue;
                if (side == _exclude) throw new FormatException(L.F($"File mask '{text}' has more than one '|'."));
                side = _exclude;
                continue;
            }
            else if (special && limits < 0) limits = entry.Length;
            entry.Append(c);
        }
        Finish();

        void Finish()
        {
            var all = entry.ToString();
            var pattern = (limits < 0 ? all : all[..limits]).Trim();
            var rest = limits < 0 ? "" : all[limits..];
            entry.Clear();
            limits = -1;
            if (pattern.Length == 0 && rest.Length == 0) return;
            var directory = pattern.EndsWith('/') || pattern.EndsWith('\\');
            if (directory && rest.Length > 0) throw new FormatException(L.F($"Size and time constraints cannot be used with folder mask '{all.Trim()}'."));
            var path = new PathPattern(pattern.Length == 0 ? "*" : directory ? pattern[..^1] : pattern, root);
            (directory ? side.Directories : side.Files).Add(new(path, ReadLimits(rest, all.Trim(), now)));
        }
    }

    public static bool TryParse(string text, [NotNullWhen(true)] out FileMask? mask, [NotNullWhen(false)] out string? error)
    {
        try { (mask, error) = (new(text), null); return true; }
        catch (FormatException e) { (mask, error) = (null, e.Message); return false; }
    }

    /// <summary>Whether the text can stand for several names.</summary>
    public static bool IsMask(string text) => text.AsSpan().ContainsAny('*', '?', '[');

    /// <summary>Makes a mask that matches only this name.</summary>
    public static string Escape(string name)
    {
        var result = new StringBuilder();
        for (var i = 0; i < name.Length; i++)
        {
            var c = name[i];
            // Spaces at the ends would be cut off.
            if (c is '*' or '?' or '[' || (c == ' ' && (i == 0 || i == name.Length - 1))) result.Append('[').Append(c).Append(']');
            else if (Special.Contains(c)) result.Append(c, 2);
            else result.Append(c);
        }
        return result.ToString();
    }

    public bool Matches(FileItem item) => Matches(item.FullPath, item.IsDirectory, item.Size, item.Modified);

    /// <summary>A file whose size or time is not known does not match a mask that asks for it.</summary>
    public bool Matches(string fullPath, bool directory, long? size = null, DateTime? modifiedUtc = null)
    {
        var path = PathPattern.Unify(fullPath);
        if (!directory)
        {
            bool Fits(Rule rule) => rule.Pattern.Matches(path) && rule.Limits.TrueForAll(l => l.Allows(size, modifiedUtc));
            return (_include.Files.Count == 0 || _include.Files.Exists(Fits)) && !_exclude.Files.Exists(Fits);
        }
        // What is below a chosen directory belongs to it. A directory that is left out is never entered, so what is below
        // it only gets here when somebody starts there, and then it is meant.
        return (_include.Directories.Count == 0 || _include.Directories.Exists(r => r.Pattern.MatchesOrContains(path))) && !_exclude.Directories.Exists(r => r.Pattern.Matches(path));
    }

    private static List<Limit> ReadLimits(string text, string mask, DateTime now)
    {
        var result = new List<Limit>();
        for (var i = 0; i < text.Length;)
        {
            var above = text[i++] == '>';
            var orEqual = i < text.Length && text[i] == '=';
            if (orEqual) i++;
            var end = text.IndexOfAny(['<', '>'], i);
            if (end < 0) end = text.Length;
            var value = text[i..end].Trim();
            i = end;
            if (ReadSize(value) is { } size) result.Add(new(above, orEqual, size, default));
            else if (ReadTime(value, now) is { } time) result.Add(new(above, orEqual, null, time.ToUniversalTime()));
            else throw new FormatException(L.F($"'{value}' is not a valid size or time in file mask '{mask}'."));
        }
        return result;
    }

    private static long? ReadSize(string text)
    {
        if (text.Length == 0) return null;
        var shift = char.ToUpperInvariant(text[^1]) switch { 'K' => 10, 'M' => 20, 'G' => 30, _ => 0 };
        return long.TryParse(shift > 0 ? text[..^1] : text, NumberStyles.None, CultureInfo.InvariantCulture, out var number) && number <= long.MaxValue >> shift ? number << shift : null;
    }

    /// <summary>A date with or without a time, or how long ago: <c>7D</c>, or <c>7DS</c> from the beginning of that day.</summary>
    private static DateTime? ReadTime(string text, DateTime now)
    {
        if (DateTime.TryParseExact(text, TimeFormats, CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal | DateTimeStyles.AllowInnerWhite, out var date)) return date;
        text = text.ToUpperInvariant();
        if (text == "TODAY") text = "0DS";
        if (text == "YESTERDAY") text = "1DS";
        var digits = text.AsSpan().IndexOfAnyExceptInRange('0', '9');
        if (digits < 1 || !int.TryParse(text[..digits], NumberStyles.None, CultureInfo.InvariantCulture, out var number)) return null;
        var unit = text[digits];
        var whole = text.Length == digits + 2 && text[^1] == 'S';
        if (!whole && text.Length != digits + 1) return null;
        try
        {
            return unit switch
            {
                'Y' => now.AddYears(-number) is var t && whole ? new DateTime(t.Year, 1, 1, 0, 0, 0, DateTimeKind.Local) : t,
                'D' => now.AddDays(-number) is var t && whole ? t.Date : t,
                'H' => Back(TimeSpan.FromHours(number), TimeSpan.TicksPerHour),
                'N' => Back(TimeSpan.FromMinutes(number), TimeSpan.TicksPerMinute),
                'S' => Back(TimeSpan.FromSeconds(number), TimeSpan.TicksPerSecond),
                _ => null,
            };
        }
        catch (ArgumentOutOfRangeException) { return null; } // before the year 1

        DateTime Back(TimeSpan time, long ticks)
        {
            var t = now - time;
            return whole ? t.AddTicks(-(t.Ticks % ticks)) : t;
        }
    }

    /// <summary>A mask for a name, or for a whole path when it has a slash.</summary>
    private sealed class PathPattern
    {
        private readonly Wildcard _name;
        private readonly bool _withoutExtension;
        private readonly string _root = "";
        /// <summary>Compared with everything before the name, including the last slash. Null when only the name counts.</summary>
        private readonly Wildcard? _directory;
        /// <summary>For a mask that begins with "*/", which is any directory or none: the directory without that part.</summary>
        private readonly Wildcard? _withoutStart;

        public PathPattern(string text, string? root)
        {
            text = text.Replace('\\', '/');
            var cut = text.LastIndexOf('/') + 1;
            var name = text[cut..];
            // "*.*" is any name, also one without a dot.
            _name = new(name == "*.*" ? "*" : name);
            _withoutExtension = name == "*.";
            if (_withoutExtension) _name = new("*");
            if (cut == 0) return;
            var directory = text[..cut];
            if (directory.StartsWith("./", StringComparison.Ordinal))
            {
                directory = directory[2..];
                if (!string.IsNullOrEmpty(root)) _root = Unify(root).TrimEnd('/') + "/";
            }
            else if (directory.StartsWith("*/", StringComparison.Ordinal)) _withoutStart = new(directory[2..]);
            _directory = new(directory);
        }

        /// <summary>Makes slashes of backslashes, except on a server, where a backslash is part of a name.</summary>
        public static string Unify(string path)
        {
            if (!path.StartsWith('/')) path = path.Replace('\\', '/');
            return path.TrimEnd('/');
        }

        public bool Matches(ReadOnlySpan<char> path)
        {
            var cut = path.LastIndexOf('/') + 1;
            var name = path[cut..];
            if (!_name.Matches(name) || (_withoutExtension && name.Contains('.'))) return false;
            if (_directory == null) return true;
            var directory = path[..cut];
            if (_withoutStart?.Matches(directory) == true) return true;
            return directory.StartsWith(_root, StringComparison.OrdinalIgnoreCase) && _directory.Matches(directory[_root.Length..]);
        }

        /// <summary>Whether the pattern stands for the path or for a directory above it.</summary>
        public bool MatchesOrContains(ReadOnlySpan<char> path)
        {
            while (true)
            {
                if (Matches(path)) return true;
                var cut = path.LastIndexOf('/');
                if (cut < 0) return false;
                path = path[..cut];
            }
        }
    }
}
