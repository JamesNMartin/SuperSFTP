using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using Xunit;

namespace SuperSFTP.Tests;

public partial class TranslationTests
{
    private static string Source([CallerFilePath] string file = "") => Path.GetFullPath(Path.Combine(Path.GetDirectoryName(file)!, "..", "..", "src"));
    private static Dictionary<string, string> Read(string code) =>
        JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllBytes(Path.Combine(Source(), "SuperSFTP", "Translations", code + ".json")))!;

    public static TheoryData<string> Languages => [.. Directory.GetFiles(Path.Combine(Source(), "SuperSFTP", "Translations"), "*.json").Select(f => Path.GetFileNameWithoutExtension(f)!)];

    [GeneratedRegex(@"\{\d[^}]*\}")]
    private static partial Regex Value();

    [Theory, MemberData(nameof(Languages))]
    public void KeepsTheValuesOfEveryText(string code)
    {
        var texts = Read(code);
        Assert.False(string.IsNullOrWhiteSpace(texts["$name"]));
        foreach (var (key, text) in texts)
        {
            Assert.False(string.IsNullOrWhiteSpace(text), key);
            Assert.True(Value().Matches(key).Select(m => m.Value).Order().SequenceEqual(Value().Matches(text).Select(m => m.Value).Order()), $"{code}: {key} -> {text}");
        }
    }

    [Fact]
    public void AllLanguagesHaveTheSameTexts()
    {
        var expected = Read("de").Keys.ToHashSet();
        foreach (string code in Languages.Select(l => l.Data)) Assert.Empty(expected.Except(Read(code).Keys).Concat(Read(code).Keys.Except(expected)).Select(k => code + ": " + k));
    }

    /// <summary>Finds translations that a changed English text left behind. Texts with values are not looked for, because the source has expressions in their places.</summary>
    [Fact]
    public void EveryTextIsStillInTheProgram()
    {
        var separator = Path.DirectorySeparatorChar;
        var source = string.Join('\n', Directory.EnumerateFiles(Source(), "*.cs", SearchOption.AllDirectories).Where(f => !f.Contains($"{separator}obj{separator}") && !f.Contains($"{separator}bin{separator}")).Select(File.ReadAllText));
        var lost = Read("de").Keys.Where(k => k != "$name" && !k.Contains('{') && !source.Contains(k.Replace("\\", @"\\").Replace("\n", @"\n").Replace("\t", @"\t").Replace("\"", "\\\"")) && !source.Contains(k)).ToList();
        Assert.True(lost.Count == 0, string.Join('\n', lost));
    }
}
