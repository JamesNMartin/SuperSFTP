using SuperSFTP.Core.Config;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace SuperSFTP.Core.Files;

/// <summary>
/// WinSCP file mask: <c>include; include | exclude; exclude</c>. A trailing slash marks a directory mask, a
/// leading path constrains the folder, and <c>&gt;</c>/<c>&lt;</c> constrain size or modification time.
/// </summary>
public sealed class FileMask
{
    private enum Bound { None, Open, Closed }

    private sealed class Entry
    {
        public Func<string, bool> Name = static _ => true;
        public Func<string, bool>? Directory;
        public Bound LowSize, HighSize, LowTime, HighTime;
        public long LowSizeValue, HighSizeValue;
        public DateTime LowTimeValue, HighTimeValue;
    }

    private readonly List<Entry> _includeFiles = [], _excludeFiles = [], _includeDirectories = [], _excludeDirectories = [];
    private readonly string? _root;

    public string Text { get; }
    public bool IsEmpty { get; }
    public static FileMask Any { get; } = new("");

    /// <param name="root">Folder that a leading "./" in a mask refers to.</param>
    public FileMask(string text, string? root = null)
    {
        Text = text;
        _root = root == null ? null : ToUnix(root).TrimEnd('/');
        var include = true;
        foreach (var (part, delimiter) in Split(text, ";,|\r\n"))
        {
            var trimmed = part.Trim();
            if (trimmed.Length > 0) Add(trimmed, include);
            if (delimiter != '|') continue;
            if (!include) throw new FormatException(L.F($"File mask '{text}' has more than one '|'."));
            include = false;
        }
        IsEmpty = _includeFiles.Count + _excludeFiles.Count + _includeDirectories.Count + _excludeDirectories.Count == 0;
    }

    public static bool TryParse(string text, out FileMask mask, out string? error)
    {
        try { mask = new FileMask(text); error = null; return true; }
        catch (FormatException e) { mask = Any; error = e.Message; return false; }
    }

    public static bool IsMask(string text) => text.IndexOfAny(['*', '?', '[']) >= 0;

    /// <summary>Doubles delimiters and brackets wildcards so the name matches only itself.</summary>
    public static string Escape(string name)
    {
        var sb = new StringBuilder(name.Length);
        foreach (var c in name)
        {
            if (c is '[' or '*' or '?') sb.Append('[').Append(c).Append(']');
            else if (";,|<>".Contains(c)) sb.Append(c).Append(c);
            else sb.Append(c);
        }
        return sb.ToString();
    }

    public bool Matches(FileItem item) => Matches(item.FullPath, item.IsDirectory, item.Size, item.Modified);

    public bool Matches(string fullPath, bool directory, long? size = null, DateTime? modifiedUtc = null)
    {
        if (IsEmpty) return true;
        var path = ToUnix(fullPath).TrimEnd('/');
        var slash = path.LastIndexOf('/');
        var name = path[(slash + 1)..];
        var folder = slash > 0 ? path[..slash] : slash == 0 ? "/" : "";
        var includes = directory ? _includeDirectories : _includeFiles;
        var excludes = directory ? _excludeDirectories : _excludeFiles;
        return (includes.Count == 0 || MatchesAny(includes, name, folder, directory, size, modifiedUtc, recurse: true))
            && !MatchesAny(excludes, name, folder, directory, size, modifiedUtc, recurse: false);
    }

    private static bool MatchesAny(List<Entry> entries, string name, string folder, bool directory, long? size, DateTime? time, bool recurse)
    {
        while (true)
        {
            foreach (var e in entries)
            {
                if ((e.Directory == null || e.Directory(folder)) && e.Name(name)
                    && InBounds(size, e.LowSize, e.LowSizeValue, e.HighSize, e.HighSizeValue)
                    && InBounds(time?.Ticks, e.LowTime, e.LowTimeValue.Ticks, e.HighTime, e.HighTimeValue.Ticks))
                    return true;
            }
            // A folder is included when any of its parents is.
            if (!directory || !recurse || folder.Length <= 1) return false;
            var slash = folder.LastIndexOf('/');
            name = folder[(slash + 1)..];
            folder = slash > 0 ? folder[..slash] : slash == 0 ? "/" : "";
        }
    }

    private static bool InBounds(long? value, Bound low, long lowValue, Bound high, long highValue)
    {
        if (low == Bound.None && high == Bound.None) return true;
        if (value is not { } v) return false;
        return (low switch { Bound.None => true, Bound.Open => v > lowValue, _ => v >= lowValue })
            && (high switch { Bound.None => true, Bound.Open => v < highValue, _ => v <= highValue });
    }

    private void Add(string mask, bool include)
    {
        var entry = new Entry();
        var directory = false;
        var previous = '\0';
        foreach (var (raw, delimiter) in Split(mask, "<>"))
        {
            var part = raw.Trim();
            var operation = previous;
            previous = delimiter;
            if (operation != '\0')
            {
                var bound = part.StartsWith('=') ? Bound.Closed : Bound.Open;
                if (bound == Bound.Closed) part = part[1..].Trim();
                AddConstraint(entry, operation == '>', bound, part, mask, directory);
                continue;
            }
            if (part.Length == 0) continue;
            directory = part[^1] is '/' or '\\';
            if (directory) part = part.TrimEnd('/', '\\');
            var slash = part.LastIndexOfAny(['/', '\\']);
            if (slash >= 0 || (directory && part.Length == 0))
            {
                var folder = part.Length == 0 ? "/" : ToUnix(part[..slash]).TrimEnd('/');
                if (folder.Length == 0) folder = "/";
                if (_root != null && (folder == "." || folder.StartsWith("./", StringComparison.Ordinal))) folder = _root + folder[1..];
                entry.Directory = Wildcard(folder);
                part = part[(slash + 1)..];
            }
            entry.Name = NameMatcher(part);
        }
        (directory ? include ? _includeDirectories : _excludeDirectories : include ? _includeFiles : _excludeFiles).Add(entry);
    }

    private static void AddConstraint(Entry e, bool low, Bound bound, string value, string mask, bool directory)
    {
        if (directory) throw new FormatException(L.F($"Size and time constraints cannot be used with folder mask '{mask}'."));
        if (!long.TryParse(value, out _) && TryParseTime(value, out var time))
        {
            if (low) { e.LowTime = bound; e.LowTimeValue = time; } else { e.HighTime = bound; e.HighTimeValue = time; }
        }
        else if (TryParseSize(value, out var size))
        {
            if (low) { e.LowSize = bound; e.LowSizeValue = size; } else { e.HighSize = bound; e.HighSizeValue = size; }
        }
        else throw new FormatException(L.F($"'{value}' is not a valid size or time in file mask '{mask}'."));
    }

    private static Func<string, bool> NameMatcher(string mask) => mask switch
    {
        "" or "*" or "*.*" => static _ => true,
        "*." => static n => !n.Contains('.'),
        _ => Wildcard(mask),
    };

    /// <summary>*, ? and [sets], case-insensitive.</summary>
    private static Func<string, bool> Wildcard(string mask)
    {
        var sb = new StringBuilder("^");
        for (var i = 0; i < mask.Length; i++)
        {
            var c = mask[i];
            var close = c == '[' ? mask.IndexOf(']', i + 1) : -1;
            if (close > i + 1)
            {
                var set = mask[(i + 1)..close];
                var negate = set.Length > 1 && set[0] == '!';
                if (negate) set = set[1..];
                sb.Append('[').Append(negate ? "^" : "").Append(set.Replace("\\", "\\\\").Replace("^", "\\^").Replace("[", "\\[")).Append(']');
                i = close;
            }
            else sb.Append(c switch { '*' => ".*", '?' => ".", _ => Regex.Escape(c.ToString()) });
        }
        var regex = new Regex(sb.Append('$').ToString(), RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Singleline);
        return regex.IsMatch;
    }

    private static string ToUnix(string path) => path.Replace('\\', '/');

    /// <summary>Splits on any delimiter; a doubled delimiter stands for the character itself.</summary>
    private static IEnumerable<(string Part, char Delimiter)> Split(string text, string delimiters)
    {
        var sb = new StringBuilder();
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (!delimiters.Contains(c)) { sb.Append(c); continue; }
            if (i + 1 < text.Length && text[i + 1] == c && c is not ('\r' or '\n')) { sb.Append(c); i++; continue; }
            yield return (sb.ToString(), c);
            sb.Clear();
        }
        yield return (sb.ToString(), '\0');
    }

    public static bool TryParseSize(string text, out long size)
    {
        size = 0;
        text = text.Trim();
        var digits = text.TakeWhile(char.IsAsciiDigit).Count();
        if (digits == 0 || !long.TryParse(text[..digits], out size)) return false;
        var multiplier = text[digits..].Trim().ToUpperInvariant() switch { "" => 1L, "K" => 1L << 10, "M" => 1L << 20, "G" => 1L << 30, _ => 0 };
        size *= multiplier;
        return multiplier != 0;
    }

    /// <summary>Absolute "yyyy-MM-dd[ HH:mm[:ss]]" or relative "5D", "1DS", "today", "yesterday".</summary>
    public static bool TryParseTime(string text, out DateTime utc, bool future = false)
    {
        text = text.Trim();
        string[] formats = ["yyyy-MM-dd", "yyyy-MM-dd HH:mm", "yyyy-MM-dd HH:mm:ss", "yyyy-MM-ddTHH:mm:ss", "yyyy/MM/dd", "yyyy/MM/dd HH:mm:ss"];
        if (DateTime.TryParseExact(text, formats, CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal | DateTimeStyles.AdjustToUniversal, out utc)) return true;
        text = text.ToUpperInvariant() switch { "TODAY" => "0DS", "YESTERDAY" => "1DS", var other => other };
        var match = Regex.Match(text, @"^(\d+)\s*([SNHDY])(S?)$");
        if (!match.Success || !int.TryParse(match.Groups[1].Value, out var n)) return false;
        if (!future) n = -n;
        var now = DateTime.Now;
        var start = match.Groups[3].Length > 0;
        try
        {
            var t = match.Groups[2].Value switch
            {
                "S" => now.AddSeconds(n), "N" => now.AddMinutes(n), "H" => now.AddHours(n), "D" => now.AddDays(n), _ => now.AddYears(n),
            };
            if (start)
                t = match.Groups[2].Value switch
                {
                    "S" => t.AddTicks(-(t.Ticks % TimeSpan.TicksPerSecond)), "N" => t.AddTicks(-(t.Ticks % TimeSpan.TicksPerMinute)),
                    "H" => t.AddTicks(-(t.Ticks % TimeSpan.TicksPerHour)), "D" => t.Date, _ => new DateTime(t.Year, 1, 1, 0, 0, 0, DateTimeKind.Local),
                };
            utc = t.ToUniversalTime();
            return true;
        }
        catch (ArgumentOutOfRangeException) { return false; }
    }
}

/// <summary>Operation masks such as "*.bak", which rename files as they are copied.</summary>
public static class NameMask
{
    /// <summary>A mask that always gives this very name.</summary>
    public static string Literal(string name) => name.Replace("\\", "\\\\").Replace("*", "\\*").Replace("?", "\\?");

    public static bool IsEffective(string mask) => mask.Length > 0 && mask is not ("*" or "*.*");

    public static string Apply(string fileName, string mask)
    {
        if (!IsEffective(mask)) return fileName;
        var maskDot = mask.LastIndexOf('.');
        if (maskDot < 0) return ApplyPart(fileName, mask);
        var nameDot = fileName.LastIndexOf('.');
        var extension = nameDot > 0 ? fileName[(nameDot + 1)..] : "";
        var stem = nameDot > 0 ? fileName[..nameDot] : fileName;
        extension = ApplyPart(extension, mask[(maskDot + 1)..]);
        stem = ApplyPart(stem, mask[..maskDot]);
        return extension.Length > 0 ? stem + "." + extension : stem;
    }

    private static string ApplyPart(string part, string mask)
    {
        var sb = new StringBuilder();
        var rest = 0;
        var escaped = false;
        foreach (var c in mask)
        {
            if (!escaped && c == '\\') { escaped = true; continue; }
            if (!escaped && c == '*') { if (rest < part.Length) sb.Append(part, rest, part.Length - rest); rest = part.Length; }
            else if (!escaped && c == '?') { if (rest < part.Length) sb.Append(part[rest++]); }
            else { sb.Append(c); rest++; }
            escaped = false;
        }
        return sb.ToString();
    }
}
