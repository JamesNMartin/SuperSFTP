using SuperSFTP.Core.Config;
using Xunit;

namespace SuperSFTP.Tests;

public sealed class HelpTests
{
    private static readonly List<HelpTopic> Topics = HelpText.Parse(File.ReadAllText(Path.Combine(FindRoot(), "src", "SuperSFTP", "Help", "help.md")));

    private static string FindRoot()
    {
        var folder = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(folder, "SuperSFTP.slnx"))) folder = Path.GetDirectoryName(folder)!;
        return folder;
    }

    [Fact]
    public void LinksLeadSomewhere()
    {
        string[] generated = ["keys", "scriptcommands", "commandline"];
        Assert.Equal(Topics.Count, Topics.Select(t => t.Id).Distinct().Count());
        var spans = Topics.SelectMany(t => t.Blocks).SelectMany(b => b.Rows == null ? b.Spans : b.Rows.SelectMany(r => r).SelectMany(c => c)).ToList();
        Assert.All(spans.Where(s => s.Style == HelpStyle.Link), s => Assert.True(s.Target.StartsWith("https://", StringComparison.Ordinal) || Topics.Any(t => "#" + t.Id == s.Target) || generated.Contains(s.Target.TrimStart('#')), s.Target));
        // Nothing of the notation is left over in the text.
        Assert.All(spans.Where(s => s.Style is HelpStyle.Plain or HelpStyle.Strong), s => Assert.DoesNotContain("**", s.Text));
        Assert.All(spans.Where(s => s.Style is HelpStyle.Plain or HelpStyle.Strong), s => Assert.DoesNotContain("`", s.Text));
        Assert.All(Topics.SelectMany(t => t.Blocks).Where(b => b.Rows != null), b => Assert.All(b.Rows!, r => Assert.Equal(2, r.Count)));
    }

    [Fact]
    public void Notation()
    {
        var topic = Assert.Single(HelpText.Parse("# A | a | E80F\n\ntext **strong \\*** and *slanted* `co*de` [link](#b)\n\n| `x \\| y` | ``!`c` `` |\n\n```\n a\n```\n1. one\n- two"));
        Assert.Equal([HelpBlockKind.Paragraph, HelpBlockKind.Table, HelpBlockKind.Code, HelpBlockKind.Number, HelpBlockKind.Bullet], topic.Blocks.Select(b => b.Kind));
        Assert.Equal([(HelpStyle.Plain, "text "), (HelpStyle.Strong, "strong *"), (HelpStyle.Plain, " and "), (HelpStyle.Emphasis, "slanted"), (HelpStyle.Plain, " "), (HelpStyle.Code, "co*de"), (HelpStyle.Plain, " "), (HelpStyle.Link, "link")], topic.Blocks[0].Spans.Select(s => (s.Style, s.Text)));
        Assert.Equal("x | y\t!`c`", topic.Blocks[1].Text);
        Assert.Equal(" a", topic.Blocks[2].Text);
    }

    [Theory]
    [InlineData("pageant", "sshkeys")]
    [InlineData("file masks", "masks")]
    [InlineData("passive mode", "problems")]
    public void Search(string words, string first) => Assert.Equal(first, HelpText.Search(Topics, words).First().Id);

    [Fact]
    public void SearchWithoutWordsFindsNothing() => Assert.Empty(HelpText.Search(Topics, "  "));

    /// <summary>The masks in the help are ones that the program accepts.</summary>
    [Fact]
    public void MasksInTheHelpAreValid()
    {
        var table = Topics.Single(t => t.Id == "masks").Blocks.First(b => b.Rows != null).Rows!;
        Assert.All(table.Skip(1), r => Assert.True(SuperSFTP.Core.Files.FileMask.TryParse(r[0][0].Text, out _, out var error), error));
    }
}
