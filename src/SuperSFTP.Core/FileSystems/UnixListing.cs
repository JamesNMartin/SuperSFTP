using System.Globalization;
using System.Text.RegularExpressions;
using SuperSFTP.Core.Files;

namespace SuperSFTP.Core.FileSystems;

/// <summary>Parses "ls -la" output, both classic and --time-style=full-iso.</summary>
internal static partial class UnixListing
{
    [GeneratedRegex(@"^(?<type>[-dlbcpsDP])(?<perm>[-rwxsStTlL]{9})[@+.]?\s+\d+\s+(?<owner>\S+)\s+(?<group>\S+)\s+(?:(?<size>\d+)|\d+,\s*\d+)\s+(?:(?<iso>\d{4}-\d\d-\d\d \d\d:\d\d(?::\d\d(?:\.\d+)?)?(?: [+-]\d{4})?)|(?<mon>[A-Za-z]{3})\s+(?<day>\d{1,2})\s+(?<ty>\d{4}|\d{1,2}:\d\d)|(?<day>\d{1,2})\.?\s+(?<mon>[A-Za-z]{3})\s+(?<ty>\d{4}|\d{1,2}:\d\d)) (?<name>.+)$")]
    private static partial Regex Line();

    public static FileItem? Parse(string line, string directory, TimeSpan offset, DateTime? now = null)
    {
        var m = Line().Match(line);
        if (!m.Success) return null;
        var type = m.Groups["type"].Value[0];
        var name = m.Groups["name"].Value;
        string? target = null;
        if (type == 'l' && name.IndexOf(" -> ", StringComparison.Ordinal) is > 0 and var arrow) { target = name[(arrow + 4)..]; name = name[..arrow]; }
        if (name.Length > 1) name = name.TrimEnd('/');
        if (name.Contains('/')) name = RemotePath.GetFileName(name);
        var (time, precision) = ParseTime(m, now ?? DateTime.UtcNow);
        return new FileItem
        {
            Name = name, FullPath = RemotePath.Combine(directory, name),
            Kind = type switch { 'd' => FileKind.Directory, 'l' => FileKind.Link, '-' => FileKind.File, _ => FileKind.Special },
            Size = long.TryParse(m.Groups["size"].Value, out var size) && type != 'd' ? size : 0,
            Modified = time + offset, ModifiedPrecision = precision,
            Permissions = Permissions.TryParse(m.Groups["perm"].Value, out var p) ? p : null,
            Owner = m.Groups["owner"].Value, Group = m.Groups["group"].Value, LinkTarget = target, Hidden = name.StartsWith('.') && name != "..",
        };
    }

    private static (DateTime?, TimeSpan) ParseTime(Match m, DateTime now)
    {
        if (m.Groups["iso"].Success)
        {
            var iso = m.Groups["iso"].Value;
            var match = Regex.Match(iso, @"^(\S+ \d\d:\d\d(?::\d\d)?)(?:\.\d+)?(?: ([+-]\d\d)(\d\d))?$");
            var hasSeconds = match.Groups[1].Length > 16;
            var text = match.Groups[1].Value + (match.Groups[2].Success ? $" {match.Groups[2].Value}:{match.Groups[3].Value}" : " +00:00");
            return DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed)
                ? (parsed.UtcDateTime, hasSeconds ? TimeSpan.FromSeconds(1) : TimeSpan.FromMinutes(1)) : (null, TimeSpan.Zero);
        }
        var month = Array.FindIndex(CultureInfo.InvariantCulture.DateTimeFormat.AbbreviatedMonthNames, n => n.Equals(m.Groups["mon"].Value, StringComparison.OrdinalIgnoreCase)) + 1;
        if (month == 0) return (null, TimeSpan.Zero);
        var day = int.Parse(m.Groups["day"].Value, CultureInfo.InvariantCulture);
        var ty = m.Groups["ty"].Value;
        try
        {
            if (!ty.Contains(':')) return (new DateTime(int.Parse(ty, CultureInfo.InvariantCulture), month, day, 0, 0, 0, DateTimeKind.Utc), TimeSpan.FromDays(1));
            var hm = ty.Split(':');
            var time = new DateTime(now.Year, month, day, int.Parse(hm[0], CultureInfo.InvariantCulture), int.Parse(hm[1], CultureInfo.InvariantCulture), 0, DateTimeKind.Utc);
            // ls omits the year for recent files, so a date in the future means last year.
            return (time > now.AddDays(1) ? time.AddYears(-1) : time, TimeSpan.FromMinutes(1));
        }
        catch (ArgumentOutOfRangeException) { return (null, TimeSpan.Zero); }
    }
}
