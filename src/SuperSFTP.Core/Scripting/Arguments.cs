namespace SuperSFTP.Core.Scripting;

/// <summary>Switches such as <c>-delete</c>, <c>-speed=10</c> or <c>-rawsettings a=1 b=2</c>, and the other words of a command.</summary>
public sealed class Arguments
{
    private readonly Dictionary<string, string?> _values = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, List<string>> _lists = new(StringComparer.OrdinalIgnoreCase);

    public List<string> Positional { get; } = [];
    /// <summary>The switches that were given.</summary>
    public IReadOnlyCollection<string> Names => _values.Keys;

    /// <param name="marks">The characters that a switch can begin with.</param>
    /// <param name="lists">Switches that take the words after them, up to the next switch.</param>
    /// <param name="longLists">Those of them that also take the words after "--" or "//". For the others, that ends the list.</param>
    public Arguments(IEnumerable<string> words, string marks, IReadOnlySet<string> lists, IReadOnlySet<string>? longLists = null)
    {
        List<string>? list = null;
        var (left, onlyWords, isLong) = (int.MaxValue, false, false);
        foreach (var word in words)
        {
            if (!onlyWords && word.Length == 2 && word[0] == word[1] && marks.Contains(word[0]))
            {
                onlyWords = true;
                if (!isLong) list = null;
            }
            else if (!onlyWords && IsSwitch(word, marks))
            {
                var (name, value) = ReadSwitch(word);
                (var count, name) = ReadCount(name);
                (list, left, isLong) = (null, count, false);
                _values[name] = value;
                if (!lists.Contains(name)) continue;
                if (!_lists.TryGetValue(name, out list)) _lists[name] = list = [];
                isLong = longLists?.Contains(name) == true;
                if (value != null) list.Add(value);
            }
            else if (list != null && left > 0) { list.Add(word); left--; }
            else Positional.Add(word);
        }
    }

    /// <summary>No switch has a slash in its name, so "/var/www" is a directory.</summary>
    private static bool IsSwitch(string word, string marks) => word.Length > 1 && marks.Contains(word[0]) && !word.AsSpan(1, (word.IndexOf('=') is > 0 and var equals ? equals : word.Length) - 1).Contains('/');

    private static (string Name, string? Value) ReadSwitch(string word)
    {
        word = word[(word.StartsWith("--", StringComparison.Ordinal) ? 2 : 1)..];
        var equals = word.IndexOf('=');
        return equals < 0 ? (word, null) : (word[..equals], word[(equals + 1)..]);
    }

    /// <summary>In "rawsettings[2]", the number says how many words belong to the list.</summary>
    private static (int Count, string Name) ReadCount(string name)
    {
        var open = name.IndexOf('[');
        return open > 0 && name.EndsWith(']') && int.TryParse(name.AsSpan(open + 1, name.Length - open - 2), out var count) && count >= 0 ? (count, name[..open]) : (int.MaxValue, name);
    }

    public bool Has(string name) => _values.ContainsKey(name);
    /// <summary>What stands after the equals sign; null when there is none.</summary>
    public string? Value(string name) => _values.GetValueOrDefault(name);
    /// <summary>The words of a list; null when the switch was not given.</summary>
    public List<string>? List(string name) => _lists.GetValueOrDefault(name);
}
