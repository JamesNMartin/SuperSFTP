using System.Text;

namespace SuperSFTP.Core.Config;

public enum HelpBlockKind { Heading, Paragraph, Bullet, Number, Code, Table }
public enum HelpStyle { Plain, Strong, Emphasis, Code, Link }

/// <param name="Target">For links: the id of a topic after "#", or a web address.</param>
public sealed record HelpSpan(HelpStyle Style, string Text, string Target = "");

/// <param name="Rows">Of a table: rows of cells.</param>
public sealed record HelpBlock(HelpBlockKind Kind, IReadOnlyList<HelpSpan> Spans, IReadOnlyList<IReadOnlyList<IReadOnlyList<HelpSpan>>>? Rows = null)
{
    public string Text => Rows == null ? string.Concat(Spans.Select(s => s.Text)) : string.Join('\n', Rows.Select(r => string.Join('\t', r.Select(c => string.Concat(c.Select(s => s.Text))))));
}

public sealed record HelpTopic(string Id, string Title, string Glyph, IReadOnlyList<HelpBlock> Blocks);

/// <summary>
/// Reads the help pages. They are written in a small part of Markdown; a topic begins with "# title | id | glyph".
/// </summary>
public static class HelpText
{
    public static List<HelpTopic> Parse(string text)
    {
        var topics = new List<HelpTopic>();
        var blocks = new List<HelpBlock>();
        var lines = text.ReplaceLineEndings("\n").Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i].TrimEnd();
            if (line.Length == 0) continue;
            if (line.StartsWith("# ", StringComparison.Ordinal))
            {
                if (line[2..].Split('|', StringSplitOptions.TrimEntries) is not [var title, var id, var glyph]) throw new FormatException($"Bad help topic in line {i + 1}.");
                topics.Add(new(id, title, ((char)Convert.ToInt32(glyph, 16)).ToString(), blocks = []));
            }
            else if (line.StartsWith("## ", StringComparison.Ordinal)) blocks.Add(new(HelpBlockKind.Heading, Spans(line[3..])));
            else if (line.StartsWith("- ", StringComparison.Ordinal)) blocks.Add(new(HelpBlockKind.Bullet, Spans(line[2..])));
            else if (char.IsAsciiDigit(line[0]) && line.IndexOf(". ", StringComparison.Ordinal) is > 0 and < 3 and var dot) blocks.Add(new(HelpBlockKind.Number, Spans(line[(dot + 2)..])));
            else if (line.StartsWith("```", StringComparison.Ordinal))
            {
                var code = new List<string>();
                while (++i < lines.Length && !lines[i].StartsWith("```", StringComparison.Ordinal)) code.Add(lines[i].TrimEnd());
                blocks.Add(new(HelpBlockKind.Code, [new(HelpStyle.Code, string.Join('\n', code))]));
            }
            else if (line[0] == '|')
            {
                var rows = new List<IReadOnlyList<IReadOnlyList<HelpSpan>>>();
                for (; i < lines.Length && lines[i].StartsWith('|'); i++) rows.Add([.. Cells(lines[i]).Select(Spans)]);
                i--;
                blocks.Add(new(HelpBlockKind.Table, [], rows));
            }
            else blocks.Add(new(HelpBlockKind.Paragraph, Spans(line)));
        }
        return topics;
    }

    /// <summary>The cells of "| a | b |". A line inside a cell is written as "\|".</summary>
    private static IEnumerable<string> Cells(string line)
    {
        line = line.Trim();
        if (line.EndsWith('|') && !line.EndsWith(@"\|", StringComparison.Ordinal)) line = line[..^1];
        return line[1..].Replace(@"\|", "\0").Split('|').Select(c => c.Replace('\0', '|').Trim());
    }

    private static List<HelpSpan> Spans(string text)
    {
        var spans = new List<HelpSpan>();
        var plain = new StringBuilder();
        void Add(HelpStyle style, string value, string target = "")
        {
            if (plain.Length > 0) spans.Add(new(HelpStyle.Plain, plain.ToString()));
            plain.Clear();
            spans.Add(new(style, value, target));
        }
        for (var i = 0; i < text.Length; i++)
        {
            string? Until(string mark)
            {
                var from = i + mark.Length;
                var end = text.IndexOf(mark, from, StringComparison.Ordinal);
                while (end > 0 && mark[0] == '*' && text[end - 1] == '\\') end = text.IndexOf(mark, end + 1, StringComparison.Ordinal);
                if (end <= from) return null;
                i = end + mark.Length - 1;
                return text[from..end];
            }
            var rest = text.AsSpan(i);
            if (rest.StartsWith(@"\*")) { plain.Append('*'); i++; }
            else if (rest.StartsWith("``") && Until("``") is { } code2) Add(HelpStyle.Code, code2.Trim());
            else if (rest[0] == '`' && Until("`") is { } code) Add(HelpStyle.Code, code);
            else if (rest.StartsWith("**") && Until("**") is { } strong) Add(HelpStyle.Strong, strong.Replace(@"\*", "*"));
            else if (rest[0] == '*' && Until("*") is { } emphasis) Add(HelpStyle.Emphasis, emphasis.Replace(@"\*", "*"));
            else if (rest[0] == '[' && rest.IndexOf("](") is > 0 and var middle && rest[middle..].IndexOf(')') is > 0 and var close)
            {
                Add(HelpStyle.Link, rest[1..middle].ToString(), rest[(middle + 2)..(middle + close)].ToString());
                i += middle + close;
            }
            else plain.Append(rest[0]);
        }
        if (plain.Length > 0) spans.Add(new(HelpStyle.Plain, plain.ToString()));
        return spans;
    }

    /// <summary>The topics that contain all words, those with the words in the title first.</summary>
    public static IEnumerable<HelpTopic> Search(IEnumerable<HelpTopic> topics, string words)
    {
        var all = words.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        bool Has(string text) => all.All(w => text.Contains(w, StringComparison.CurrentCultureIgnoreCase));
        return all.Length == 0 ? [] : topics.Select(t => (Topic: t, Rank: Has(t.Title) ? 0 : t.Blocks.Any(b => Has(b.Text)) ? 1 : Has(string.Join('\n', t.Blocks.Select(b => b.Text))) ? 2 : 3)).Where(t => t.Rank < 3).OrderBy(t => t.Rank).Select(t => t.Topic);
    }
}
