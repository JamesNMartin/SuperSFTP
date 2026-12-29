using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace SuperSFTP.Core.Scripting;

/// <summary>A mistake in a script, a command line or a custom command, or a command that failed. The message is for the user.</summary>
public sealed class ScriptException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>The notation of script lines: quotes and variables.</summary>
/// <remarks>Written after the public description at https://winscp.net/eng/docs/scripting.</remarks>
public static partial class ScriptText
{
    /// <summary>Splits a line at spaces. Quotes keep spaces together, and two quotes inside of quotes are one.</summary>
    public static List<string> Split(string line)
    {
        var result = new List<string>();
        for (var i = 0; i < line.Length;)
        {
            if (char.IsWhiteSpace(line[i])) { i++; continue; }
            result.Add(ReadWord(line, ref i));
        }
        return result;
    }

    /// <summary>The first word of a line and what follows it, unchanged but for spaces at the ends.</summary>
    internal static (string Word, string Remainder) SplitFirst(string line)
    {
        line = line.Trim();
        // The other name of "call" needs no space after it.
        if (line.StartsWith('!')) return ("!", line[1..].Trim());
        var i = 0;
        var word = line.Length == 0 ? "" : ReadWord(line, ref i);
        return (word, line[i..].Trim());
    }

    private static string ReadWord(string line, ref int i)
    {
        var word = new StringBuilder();
        var quoted = false;
        for (; i < line.Length; i++)
        {
            var c = line[i];
            if (c == '"')
            {
                if (quoted && i + 1 < line.Length && line[i + 1] == '"') { word.Append('"'); i++; }
                else quoted = !quoted;
            }
            else if (!quoted && char.IsWhiteSpace(c)) break;
            else word.Append(c);
        }
        return word.ToString();
    }

    /// <summary>Writes a word so that <see cref="Split"/> reads it back.</summary>
    public static string Quote(string word) => word.Length > 0 && !word.Any(c => c == '"' || char.IsWhiteSpace(c)) ? word : $"\"{word.Replace("\"", "\"\"")}\"";

    /// <summary>
    /// Puts in the values of <c>%1%</c> (a parameter of the script), <c>%NAME%</c> (an environment variable) and
    /// <c>%TIMESTAMP-1D#yyyy-mm-dd%</c>. A percent sign that belongs to none of them stays.
    /// </summary>
    public static string Expand(string line, IReadOnlyList<string> parameters, DateTime now)
    {
        var result = new StringBuilder();
        for (var i = 0; i < line.Length;)
        {
            var end = line[i] == '%' ? line.IndexOf('%', i + 1) : -1;
            if (end > i + 1 && ValueOf(line[(i + 1)..end], parameters, now) is { } value) { result.Append(value); i = end + 1; }
            else result.Append(line[i++]);
        }
        return result.ToString();
    }

    private static string? ValueOf(string name, IReadOnlyList<string> parameters, DateTime now)
    {
        if (name.All(char.IsAsciiDigit) && name.Length < 4)
        {
            var number = int.Parse(name, CultureInfo.InvariantCulture);
            if (number >= 1 && number <= parameters.Count) return parameters[number - 1];
            // Two digits without a parameter are more likely a piece of an address, as in "a%20%40b".
            return number is >= 1 and <= 9 && name.Length == 1 ? "" : null;
        }
        if (Timestamp().Match(name) is { Success: true } match) return FormatTime(match, now);
        return Environment.GetEnvironmentVariable(name);
    }

    [GeneratedRegex(@"^TIMESTAMP(?:(?<amount>[+-]\d+)(?<unit>[YDHNS]))?(?:#(?<format>.+))?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Timestamp();

    private static string FormatTime(Match match, DateTime now)
    {
        if (match.Groups["amount"].Success)
        {
            try
            {
                var amount = int.Parse(match.Groups["amount"].Value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture);
                now = match.Groups["unit"].Value.ToUpperInvariant() switch
                {
                    "Y" => now.AddYears(amount), "D" => now.AddDays(amount), "H" => now.AddHours(amount), "N" => now.AddMinutes(amount), _ => now.AddSeconds(amount),
                };
            }
            catch (Exception e) when (e is OverflowException or ArgumentOutOfRangeException) { throw new ScriptException($"The time in '%{match.Value}%' is out of range.", e); }
        }
        return FormatTime(match.Groups["format"] is { Success: true } format ? format.Value : "yyyymmddhhnnss", now);
    }

    /// <summary>Formats a time with the letters y, m, d, h, n (minutes), s and z (milliseconds). Text in quotes stays as it is.</summary>
    private static string FormatTime(string format, DateTime time)
    {
        var result = new StringBuilder();
        var last = '\0';
        for (var i = 0; i < format.Length;)
        {
            var c = format[i];
            if (c is '"' or '\'')
            {
                var close = format.IndexOf(c, i + 1);
                if (close < 0) close = format.Length;
                result.Append(format, i + 1, close - i - 1);
                i = close + 1;
                continue;
            }
            var letter = char.ToLowerInvariant(c);
            var length = 1;
            while (i + length < format.Length && char.ToLowerInvariant(format[i + length]) == letter) length++;
            // After hours, "mm" means minutes, too.
            var text = letter == 'm' && last == 'h' && length <= 2 ? "n" : letter.ToString();
            var net = text switch
            {
                "y" => length <= 2 ? "yy" : "yyyy",
                "m" => new string('M', Math.Min(length, 4)),
                "d" => new string('d', Math.Min(length, 4)),
                "h" => length == 1 ? "%H" : "HH",
                "n" => length == 1 ? "%m" : "mm",
                "s" => length == 1 ? "%s" : "ss",
                "z" => "fff",
                _ => null,
            };
            if (net is "M" or "d") net = "%" + net;
            if (net == null) result.Append(format, i, length);
            else { result.Append(time.ToString(net, CultureInfo.InvariantCulture)); last = letter; }
            i += length;
        }
        return result.ToString();
    }
}
