namespace SuperSFTP.Core.Files;

/// <summary>A pattern with *, ? and sets such as [abc] or [a-z]. Upper and lower case are the same.</summary>
internal sealed class Wildcard
{
    private enum Kind { Text, One, Many, Set }
    private readonly record struct Step(Kind Kind, char Text = '\0', (char Low, char High)[]? Set = null);

    private readonly List<Step> _steps = [];

    public Wildcard(string pattern)
    {
        for (var i = 0; i < pattern.Length; i++)
        {
            switch (pattern[i])
            {
                case '*':
                    if (_steps.Count == 0 || _steps[^1].Kind != Kind.Many) _steps.Add(new(Kind.Many));
                    break;
                case '?':
                    _steps.Add(new(Kind.One));
                    break;
                // A set has at least one character, so "[]]" is a set with a bracket. Without an end it is plain text.
                case '[' when i + 2 < pattern.Length && pattern.IndexOf(']', i + 2) is var end and > 0:
                    _steps.Add(new(Kind.Set, Set: ReadSet(pattern[(i + 1)..end])));
                    i = end;
                    break;
                default:
                    _steps.Add(new(Kind.Text, char.ToUpperInvariant(pattern[i])));
                    break;
            }
        }
    }

    private static (char, char)[] ReadSet(string text)
    {
        var set = new List<(char, char)>();
        for (var i = 0; i < text.Length; i++)
        {
            var (low, high) = (text[i], text[i]);
            if (i + 2 < text.Length && text[i + 1] == '-') { high = text[i + 2]; i += 2; }
            set.Add(low <= high ? (low, high) : (high, low));
        }
        return [.. set];
    }

    public bool Matches(ReadOnlySpan<char> text)
    {
        int step = 0, position = 0;
        // Where to go on when the text after the last "*" does not fit: that "*" then takes one character more.
        int star = -1, taken = 0;
        while (position < text.Length)
        {
            if (step < _steps.Count && _steps[step].Kind == Kind.Many) (star, taken) = (step++, position);
            else if (step < _steps.Count && Fits(_steps[step], text[position])) { step++; position++; }
            else if (star >= 0) (step, position) = (star + 1, ++taken);
            else return false;
        }
        while (step < _steps.Count && _steps[step].Kind == Kind.Many) step++;
        return step == _steps.Count;
    }

    private static bool Fits(Step step, char c)
    {
        if (step.Kind == Kind.One) return true;
        if (step.Kind == Kind.Text) return step.Text == char.ToUpperInvariant(c);
        var (upper, lower) = (char.ToUpperInvariant(c), char.ToLowerInvariant(c));
        foreach (var (low, high) in step.Set!) if ((upper >= low && upper <= high) || (lower >= low && lower <= high)) return true;
        return false;
    }
}
