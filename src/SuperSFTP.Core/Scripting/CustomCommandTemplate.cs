using System.Text;
using SuperSFTP.Core.Config;
using SuperSFTP.Core.Files;

namespace SuperSFTP.Core.Scripting;

public sealed record CommandPrompt(string Label, string Default);

/// <summary>What the patterns of a custom command stand for.</summary>
public sealed record CommandContext
{
    public SessionData? Session { get; init; }
    public string RemoteDirectory { get; init; } = "";
    public string LocalDirectory { get; init; } = "";
    /// <summary>File name for "!" (relative for remote commands, a full path for local ones).</summary>
    public string File { get; init; } = "";
    public IReadOnlyList<string> Files { get; init; } = [];
    /// <summary>File selected in the local panel, for "!^!".</summary>
    public string LocalFile { get; init; } = "";
}

/// <summary>
/// A custom command in WinSCP's pattern language: ! file, !&amp; files, !/ and !\ directories, !@ host, !U user, !P password,
/// !# port, !K key, !N site, !S URL, !? prompt, !` command output, !^! local file, !! exclamation mark.
/// </summary>
public sealed class CustomCommandTemplate
{
    private sealed record Part(char Kind, string Text, bool Raw = false);
    private readonly List<Part> _parts = [];
    private readonly bool _local;

    public IReadOnlyList<CommandPrompt> Prompts { get; }
    public bool UsesFiles { get; }
    /// <summary>Runs once for all files rather than once for each.</summary>
    public bool UsesFileList { get; }
    public bool UsesLocalFile { get; }
    public bool UsesPassword { get; }
    public bool UsesSession { get; }

    public CustomCommandTemplate(string command, bool local)
    {
        _local = local;
        var text = new StringBuilder();
        void Flush() { if (text.Length > 0) _parts.Add(new('t', text.ToString())); text.Clear(); }
        void Add(char kind, string value = "", bool raw = false) { Flush(); _parts.Add(new(kind, value, raw)); }
        for (var i = 0; i < command.Length; i++)
        {
            if (command[i] != '!') { text.Append(command[i]); continue; }
            var next = i + 1 < command.Length ? command[i + 1] : '\0';
            switch (next)
            {
                case '!': text.Append('!'); i++; break;
                case '^' when i + 2 < command.Length && command[i + 2] == '!': Add('^'); i += 2; break;
                case '&' or '/' or '\\' or '@' or '#': Add(next); i++; break;
                case 'U' or 'P' or 'K' or 'N' or 'S' or 'E' or 'u' or 'p' or 'k' or 'n' or 's' or 'e'
                    when i + 2 >= command.Length || !char.IsLetterOrDigit(command[i + 2]):
                    Add(char.ToUpperInvariant(next)); i++; break;
                case '`':
                {
                    var end = command.IndexOf('`', i + 2);
                    if (end < 0) throw new FormatException("The !`command` pattern has no closing backtick.");
                    Add('`', command[(i + 2)..end]);
                    i = end;
                    break;
                }
                case '?':
                {
                    var middle = command.IndexOf('?', i + 2);
                    var end = middle < 0 ? -1 : command.IndexOf('!', middle + 1);
                    if (end < 0) throw new FormatException("The prompt pattern must look like !?prompt?default!.");
                    var label = command[(i + 2)..middle];
                    var raw = label.EndsWith("[\\]", StringComparison.Ordinal);
                    if (raw) label = label[..^3];
                    Add('?', label.Replace("&", "") + "\n" + command[(middle + 1)..end], raw);
                    i = end;
                    break;
                }
                default: Add('f'); break;
            }
        }
        Flush();
        Prompts = [.. _parts.Where(p => p.Kind == '?').Select(p => p.Text.Split('\n', 2)).Select(p => new CommandPrompt(p[0], p[1]))];
        UsesFileList = _parts.Exists(p => p.Kind == '&');
        UsesFiles = UsesFileList || _parts.Exists(p => p.Kind == 'f');
        UsesLocalFile = _parts.Exists(p => p.Kind == '^');
        UsesPassword = _parts.Exists(p => p.Kind is 'P' or 'S' or 'E');
        UsesSession = _parts.Exists(p => p.Kind is '/' or '@' or '#' or 'U' or 'P' or 'K' or 'N' or 'S' or 'E');
    }

    /// <param name="answers">One per prompt.</param>
    /// <param name="run">Runs a local command and returns its output, for the !` pattern.</param>
    public async Task<string> ExpandAsync(CommandContext context, IReadOnlyList<string> answers, Func<string, Task<string>>? run = null)
    {
        var result = new StringBuilder();
        var answer = 0;
        var s = context.Session;
        foreach (var part in _parts)
        {
            string? value = part.Kind switch
            {
                't' => null,
                'f' => context.File,
                '^' => context.LocalFile,
                '/' => context.RemoteDirectory.TrimEnd('/'),
                '\\' => context.LocalDirectory.TrimEnd('\\'),
                '@' => s?.HostName ?? "",
                '#' => s?.PortNumber.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "",
                'U' => s?.UserName ?? "",
                'P' => s?.Password ?? "",
                'K' => s?.PublicKeyFile ?? "",
                'N' => s?.Name ?? "",
                'S' => s == null ? "" : SessionUrl.Format(s, password: true, hostKey: true),
                'E' => s == null ? "" : SessionUrl.Format(s, password: true, hostKey: true, rawSettings: true),
                '?' => answers[answer++],
                '`' => run == null ? "" : (await run(part.Text).ConfigureAwait(false)).TrimEnd('\r', '\n'),
                _ => null,
            };
            if (part.Kind == 't') result.Append(part.Text);
            else if (part.Kind == '&') result.AppendJoin(' ', context.Files.Select(f => Escape(f, '\0', list: true)));
            else if (part.Raw) result.Append(value);
            else result.Append(Escape(value!, OpenQuote(result), list: false));
        }
        return result.ToString();
    }

    /// <summary>The quote the end of the text is inside of, or '\0'.</summary>
    private char OpenQuote(StringBuilder text)
    {
        var quote = '\0';
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (!_local && c == '\\' && quote != '\'') i++;
            else if (quote == '\0' && (c == '"' || (c == '\'' && !_local))) quote = c;
            else if (c == quote) quote = '\0';
        }
        return quote;
    }

    /// <summary>Makes a value one literal word where it stands, so that a file name can never become a command.</summary>
    private string Escape(string value, char quote, bool list)
    {
        if (_local)
        {
            if (quote == '"') return value.Replace("\"", "\"\"");
            return list || value.IndexOfAny([' ', '\t', '&', '|', '<', '>', '^', '(', ')', ';', ',', '%', '"']) >= 0 ? "\"" + value.Replace("\"", "\"\"") + "\"" : value;
        }
        if (quote == '\'') return value.Replace("'", "'\\''");
        if (quote == '"')
        {
            var escaped = new StringBuilder();
            foreach (var c in value) { if (c is '"' or '\\' or '$' or '`') escaped.Append('\\'); escaped.Append(c); }
            return escaped.ToString();
        }
        return value.Length > 0 && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '/' or '-' or ':' or '@' or '+' or ',' or '=') ? value : RemotePath.ShellQuote(value);
    }
}
