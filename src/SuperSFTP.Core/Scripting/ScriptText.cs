using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace SuperSFTP.Core.Scripting;

/// <summary>Splitting and expansion of script lines and command lines.</summary>
public static partial class ScriptText
{
    /// <summary>Splits at blanks. Double quotes group, and a doubled quote inside them is a literal quote.</summary>
    public static List<string> Split(string line)
    {
        var result = new List<string>();
        var i = 0;
        while (true)
        {
            while (i < line.Length && char.IsWhiteSpace(line[i])) i++;
            if (i >= line.Length) return result;
            var token = new StringBuilder();
            var quoted = false;
            for (; i < line.Length && (quoted || !char.IsWhiteSpace(line[i])); i++)
            {
                if (line[i] != '"') token.Append(line[i]);
                else if (quoted && i + 1 < line.Length && line[i + 1] == '"') { token.Append('"'); i++; }
                else quoted = !quoted;
            }
            result.Add(token.ToString());
        }
    }

    public static string Quote(string value) =>
        value.Length > 0 && !value.Any(c => char.IsWhiteSpace(c) || c == '"') ? value : "\"" + value.Replace("\"", "\"\"") + "\"";

    /// <summary>Replaces %1% (script parameters), %TIMESTAMP...% and environment variables. Unknown names stay as they are.</summary>
    public static string Expand(string text, IReadOnlyList<string> parameters, DateTime? now = null) => Variable().Replace(text, m =>
    {
        var name = m.Groups[1].Value;
        if (int.TryParse(name, out var index) && index > 0) return index <= parameters.Count ? parameters[index - 1] : "";
        if (name.StartsWith("TIMESTAMP", StringComparison.OrdinalIgnoreCase) && TryTimestamp(name[9..], now ?? DateTime.Now, out var stamp)) return stamp;
        return Environment.GetEnvironmentVariable(name) ?? m.Value;
    });

    // %TIMESTAMP-1D#yyyy-mm-dd%, using WinSCP's date letters: "mm" is the month, "nn" are minutes.
    private static bool TryTimestamp(string spec, DateTime when, out string result)
    {
        result = "";
        var m = TimestampSpec().Match(spec);
        if (!m.Success) return false;
        if (m.Groups[1].Success)
        {
            var n = int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
            when = m.Groups[2].Value.ToUpperInvariant() switch
            {
                "S" => when.AddSeconds(n), "N" => when.AddMinutes(n), "H" => when.AddHours(n), "D" => when.AddDays(n), "W" => when.AddDays(7 * n),
                "M" => when.AddMonths(n), _ => when.AddYears(n),
            };
        }
        result = FormatTime(when, m.Groups[3].Success ? m.Groups[3].Value : "yyyymmddhhnnss");
        return true;
    }

    internal static string FormatTime(DateTime when, string format)
    {
        var result = new StringBuilder();
        for (var i = 0; i < format.Length;)
        {
            var c = char.ToLowerInvariant(format[i]);
            var n = 1;
            while (i + n < format.Length && char.ToLowerInvariant(format[i + n]) == c) n++;
            var net = c switch { 'y' => 'y', 'm' => 'M', 'd' => 'd', 'h' => 'H', 'n' => 'm', 's' => 's', 'z' => 'f', _ => '\0' };
            result.Append(net == '\0' ? format.Substring(i, n) : when.ToString((n == 1 ? "%" : "") + new string(net, n), CultureInfo.InvariantCulture));
            i += n;
        }
        return result.ToString();
    }

    [GeneratedRegex("%([^%\r\n]+)%")] private static partial Regex Variable();
    [GeneratedRegex(@"^(?:([+-]\d+)([SNHDWMYsnhdwmy]))?(?:#(.+))?$")] private static partial Regex TimestampSpec();
}

/// <summary>Positional parameters and switches of a command line. Switches look like -name, -name=value or /name=value.</summary>
public sealed class Arguments
{
    private readonly List<(string Name, string? Value, List<string> Tail)> _switches = [];
    private readonly HashSet<string> _used = new(StringComparer.OrdinalIgnoreCase);
    public List<string> Positional { get; } = [];

    /// <param name="greedy">Switches that take every following argument, up to the next switch.</param>
    /// <param name="known">When given, other words that look like switches are kept as parameters.</param>
    public Arguments(IEnumerable<string> args, string prefixes, IReadOnlySet<string> greedy, IReadOnlySet<string>? known = null)
    {
        List<string>? collecting = null;
        var (plain, left) = (false, int.MaxValue);
        foreach (var arg in args)
        {
            // "--" also ends a list of values; "//" is for values that look like switches.
            if (!plain && arg is "--" or "//") { plain = true; if (arg == "--") collecting = null; continue; }
            if (!plain && arg.Length > 1 && prefixes.Contains(arg[0]))
            {
                var eq = arg.IndexOf('=');
                var name = eq < 0 ? arg[1..] : arg[1..eq];
                // "-rawsettings[2]" takes two values, so that others can follow.
                left = int.MaxValue;
                if (name.EndsWith(']') && name.IndexOf('[') is > 0 and var bracket && int.TryParse(name[(bracket + 1)..^1], out var limit) && greedy.Contains(name[..bracket])) (name, left) = (name[..bracket], limit);
                if (name.Length > 0 && name.All(c => char.IsAsciiLetterOrDigit(c)) && !char.IsAsciiDigit(name[0]) && (known == null || known.Contains(name)))
                {
                    var rest = new List<string>();
                    _switches.Add((name, eq < 0 ? null : arg[(eq + 1)..], rest));
                    collecting = greedy.Contains(name) ? rest : null;
                    continue;
                }
            }
            (left > 0 && collecting != null ? collecting : Positional).Add(arg);
            left--;
        }
    }

    public bool Has(string name) { _used.Add(name); return _switches.Exists(s => s.Name.Equals(name, StringComparison.OrdinalIgnoreCase)); }

    public string? Value(string name)
    {
        _used.Add(name);
        return _switches.FindLast(s => s.Name.Equals(name, StringComparison.OrdinalIgnoreCase)).Value;
    }

    public List<string>? List(string name)
    {
        _used.Add(name);
        var matches = _switches.Where(s => s.Name.Equals(name, StringComparison.OrdinalIgnoreCase)).ToList();
        return matches.Count == 0 ? null : [.. matches.SelectMany(s => s.Value == null ? s.Tail : [s.Value, .. s.Tail])];
    }

    public string? FirstUnused() => _switches.Select(s => s.Name).FirstOrDefault(n => !_used.Contains(n));
}
