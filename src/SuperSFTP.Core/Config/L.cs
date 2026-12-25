using System.Collections.Frozen;
using System.Globalization;
using System.Text.Json;

namespace SuperSFTP.Core.Config;

/// <summary>
/// Translates the texts of the interface. The English text is the key; a text without a translation stays English.
/// A language is one JSON file in the Translations folder, beside the program or beside the settings.
/// </summary>
public static class L
{
    private const string NameKey = "$name";
    private static FrozenDictionary<string, string> _texts = FrozenDictionary<string, string>.Empty;
    public static string Language { get; private set; } = "en";
    public static string ProgramFolder { get; } = Path.Combine(AppContext.BaseDirectory, "Translations");

    /// <summary>Translates a fixed text.</summary>
    public static string T(string text)
    {
        if (_texts.Count == 0 || text.Length == 0) return text;
        if (_texts.TryGetValue(text, out var found)) return found;
        // Labels and menu items share a translation, whatever punctuation follows.
        foreach (var end in (string[])[":", "…"]) if (text.EndsWith(end, StringComparison.Ordinal) && _texts.TryGetValue(text[..^end.Length], out found)) return found + end;
        return text;
    }

    /// <summary>Translates a text with values in it; the key has {0}, {1} … in their places.</summary>
    public static string F(FormattableString text) => string.Format(CultureInfo.CurrentCulture, T(text.Format), text.GetArguments());

    /// <summary>Codes and names of the languages that can be chosen, English first.</summary>
    public static IReadOnlyList<(string Code, string Name)> Available(string settingsFolder)
    {
        var found = new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var folder in (string[])[ProgramFolder, Path.Combine(settingsFolder, "Translations")])
        {
            if (!Directory.Exists(folder)) continue;
            foreach (var file in Directory.EnumerateFiles(folder, "*.json"))
                if (Read(file) is { } texts) found[Path.GetFileNameWithoutExtension(file)] = texts.GetValueOrDefault(NameKey, Path.GetFileNameWithoutExtension(file));
        }
        found.Remove("en");
        return [("en", "English"), .. found.OrderBy(f => f.Value, StringComparer.CurrentCulture).Select(f => (f.Key, f.Value))];
    }

    /// <summary>Selects a language: a code such as "de", or nothing for the language of Windows.</summary>
    public static void Use(string code, string settingsFolder)
    {
        (_texts, Language) = (FrozenDictionary<string, string>.Empty, "en");
        // de-AT falls back to de.
        for (var culture = code.Length > 0 ? null : CultureInfo.CurrentUICulture; ; culture = culture.Parent)
        {
            var name = culture?.Name ?? code;
            if (name is "" or "en" || name.AsSpan().IndexOfAny('/', '\\', '.') >= 0) return;
            // A file of the user's own comes first and may hold only the texts that they want to change.
            var own = Read(Path.Combine(settingsFolder, "Translations", name + ".json"));
            var ours = Read(Path.Combine(ProgramFolder, name + ".json"));
            if (own != null || ours != null)
            {
                var all = ours ?? [];
                foreach (var (key, value) in own ?? []) all[key] = value;
                (_texts, Language) = (all.Where(t => t.Value.Length > 0 && IsUsable(t.Key, t.Value)).ToFrozenDictionary(), name);
                return;
            }
            if (culture == null) return;
        }
    }

    /// <summary>A translation that asks for values that do not exist would fail when it is shown.</summary>
    private static bool IsUsable(string key, string value)
    {
        if (!key.Contains('{')) return true;
        try
        {
            var values = System.Text.CompositeFormat.Parse(key).MinimumArgumentCount;
            return System.Text.CompositeFormat.Parse(value).MinimumArgumentCount <= values;
        }
        catch (FormatException) { return false; }
    }

    internal static Dictionary<string, string>? Read(string file)
    {
        try { return File.Exists(file) ? JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllBytes(file)) : null; }
        catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException) { return null; }
    }
}
