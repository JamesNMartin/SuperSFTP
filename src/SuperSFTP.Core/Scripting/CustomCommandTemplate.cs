using System.Globalization;
using System.Text;
using SuperSFTP.Core.Config;
using SuperSFTP.Core.Files;

namespace SuperSFTP.Core.Scripting;

/// <summary>A value that a custom command asks for.</summary>
public sealed record CommandPrompt(string Label, string Default);

/// <summary>What the patterns of a custom command stand for.</summary>
public sealed record CommandContext
{
    public SessionData? Session { get; init; }
    public string RemoteDirectory { get; init; } = "";
    public string LocalDirectory { get; init; } = "";
    /// <summary>For <c>!^!</c>.</summary>
    public string LocalFile { get; init; } = "";
    /// <summary>For <c>!</c>.</summary>
    public string File { get; init; } = "";
    /// <summary>For <c>!&amp;</c>.</summary>
    public IReadOnlyList<string> Files { get; init; } = [];
}

/// <summary>A command with patterns such as <c>!</c> for the name of a file.</summary>
/// <remarks>
/// Values are escaped for the place
/// where they stand, so that a file name cannot run a command of its own.
/// </remarks>
public sealed class CustomCommandTemplate
{
    private enum Kind { Text, File, FileList, LocalFile, Prompt, Output, RemoteDirectory, LocalDirectory, Host, User, Port, Password, Key, SiteName, Address, FullAddress }
    /// <param name="Quote">The quote that is open where the pattern stands, or 0.</param>
    /// <param name="Raw">For prompts: the answer is put in as it is.</param>
    private sealed record Part(Kind Kind, string Text = "", char Quote = '\0', bool Raw = false);

    private readonly List<Part> _parts = [];
    private readonly List<CommandPrompt> _prompts = [];
    private readonly bool _local;

    public IReadOnlyList<CommandPrompt> Prompts => _prompts;
    /// <summary>Whether the command runs once for each file.</summary>
    private bool UsesFile => _parts.Exists(p => p.Kind == Kind.File);
    /// <summary>Whether the command runs once, for all files.</summary>
    public bool UsesFileList => _parts.Exists(p => p.Kind == Kind.FileList);
    public bool UsesFiles => UsesFile || UsesFileList;
    public bool UsesLocalFile => _parts.Exists(p => p.Kind == Kind.LocalFile);

    /// <param name="local">Whether the command is for Windows rather than for the shell of a server.</param>
    /// <exception cref="FormatException">A pattern has no end, or patterns do not go together.</exception>
    public CustomCommandTemplate(string text, bool local)
    {
        _local = local;
        Read(text);
        if (UsesFile && UsesFileList) throw new FormatException(L.T("A command cannot use both ! and !&."));
    }

    private void Read(string text)
    {
        var plain = new StringBuilder();
        var quote = '\0';
        void Add(Part part)
        {
            if (plain.Length > 0) { _parts.Add(new(Kind.Text, plain.ToString())); plain.Clear(); }
            _parts.Add(part);
        }

        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (c != '!')
            {
                plain.Append(c);
                if (!_local && c == '\\' && quote != '\'' && i + 1 < text.Length && text[i + 1] != '!') plain.Append(text[++i]);
                else if (c == quote) quote = '\0';
                else if (quote == '\0' && (c == '"' || (c == '\'' && !_local))) quote = c;
                continue;
            }
            var next = i + 1 < text.Length ? text[i + 1] : '\0';
            switch (next)
            {
                case '!':
                    plain.Append('!');
                    i++;
                    break;
                case '^' when i + 2 < text.Length && text[i + 2] == '!':
                    Add(new(Kind.LocalFile, Quote: quote));
                    i += 2;
                    break;
                case '?':
                {
                    var middle = text.IndexOf('?', i + 2);
                    var end = middle < 0 ? -1 : text.IndexOf('!', middle + 1);
                    if (end < 0) throw new FormatException(L.F($"The pattern '{text[i..]}' has no end. It has to look like !?Question?default!."));
                    var label = text[(i + 2)..middle];
                    // A backslash before the second question mark asks for the answer as it is typed.
                    var raw = label.EndsWith("[\\]", StringComparison.Ordinal) ? 3 : label.EndsWith('\\') ? 1 : 0;
                    // "&" marks a key of the dialog and is not shown.
                    _prompts.Add(new(label[..^raw].Replace("&", ""), text[(middle + 1)..end]));
                    Add(new(Kind.Prompt, (_prompts.Count - 1).ToString(CultureInfo.InvariantCulture), quote, raw > 0));
                    i = end;
                    break;
                }
                case '`':
                {
                    var end = text.IndexOf('`', i + 2);
                    if (end < 0) throw new FormatException(L.F($"The pattern '{text[i..]}' has no end. It has to look like !`command`."));
                    var command = text[(i + 2)..end];
                    if (new CustomCommandTemplate(command, true) is { UsesFiles: true } or { Prompts.Count: > 0 }) throw new FormatException(L.T("A command inside of !`…` cannot use files or ask for values."));
                    Add(new(Kind.Output, command, quote));
                    i = end;
                    break;
                }
                default:
                {
                    var kind = next switch
                    {
                        '&' => Kind.FileList, '/' => Kind.RemoteDirectory, '\\' => Kind.LocalDirectory, '@' => Kind.Host, 'U' => Kind.User, '#' => Kind.Port, 'P' => Kind.Password,
                        'K' => Kind.Key, 'N' => Kind.SiteName, 'S' => Kind.Address, 'E' => Kind.FullAddress, _ => Kind.File,
                    };
                    Add(new(kind, Quote: quote));
                    if (kind != Kind.File) i++;
                    break;
                }
            }
        }
        if (plain.Length > 0) _parts.Add(new(Kind.Text, plain.ToString()));
    }

    /// <param name="answers">For <see cref="Prompts"/>, in the same order. A default takes the place of one that is missing.</param>
    /// <param name="run">Runs a command on this computer and returns what it prints.</param>
    public async Task<string> ExpandAsync(CommandContext context, IReadOnlyList<string> answers, Func<string, Task<string>>? run = null)
    {
        var result = new StringBuilder();
        foreach (var part in _parts)
        {
            switch (part.Kind)
            {
                case Kind.Text:
                    result.Append(part.Text);
                    break;
                case Kind.FileList:
                    // Inside of quotes the names cannot have their own, so the open one is closed for them.
                    var quote = part.Quote == '\0' ? "" : part.Quote.ToString();
                    result.Append(quote).AppendJoin(' ', context.Files.Select(f => Escape(FileName(f), '\0'))).Append(quote);
                    break;
                case Kind.Prompt:
                    var index = int.Parse(part.Text, CultureInfo.InvariantCulture);
                    var answer = index < answers.Count ? answers[index] : _prompts[index].Default;
                    result.Append(part.Raw ? answer : Escape(answer, part.Quote));
                    break;
                case Kind.Output:
                    if (run == null) throw new FormatException(L.T("Local commands cannot be run here."));
                    var command = await new CustomCommandTemplate(part.Text, true).ExpandAsync(context, []).ConfigureAwait(false);
                    var words = string.Join(' ', (await run(command).ConfigureAwait(false)).Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries));
                    // Several plain words may be meant as such.
                    result.Append(part.Quote == '\0' && words.All(c => c == ' ' || IsPlain(c)) ? words : Escape(words, part.Quote));
                    break;
                default:
                    result.Append(Escape(ValueOf(part.Kind, context), part.Quote));
                    break;
            }
        }
        return result.ToString();
    }

    private string ValueOf(Kind kind, CommandContext c)
    {
        var s = c.Session ?? new SessionData();
        return kind switch
        {
            Kind.File => FileName(c.File),
            Kind.LocalFile => c.LocalFile,
            Kind.RemoteDirectory => RemotePath.TrimEnd(c.RemoteDirectory),
            Kind.LocalDirectory => Path.TrimEndingDirectorySeparator(c.LocalDirectory),
            Kind.Host => s.HostName,
            Kind.User => s.UserName,
            Kind.Port => s.PortNumber.ToString(CultureInfo.InvariantCulture),
            Kind.Password => s.Password,
            Kind.Key => s.PublicKeyFile,
            Kind.SiteName => s.DisplayName,
            Kind.Address => SessionUrl.Format(s, hostKey: true, path: c.RemoteDirectory.Length > 0 ? RemotePath.WithSlash(c.RemoteDirectory) : null),
            Kind.FullAddress => SessionUrl.Format(s, password: true, hostKey: true, rawSettings: true, path: c.RemoteDirectory.Length > 0 ? RemotePath.WithSlash(c.RemoteDirectory) : null),
            _ => throw new InvalidOperationException(),
        };
    }

    /// <summary>On a server, a name such as "-rf" would be taken for a switch.</summary>
    private string FileName(string name) => !_local && name.StartsWith('-') ? "./" + name : name;

    private static bool IsPlain(char c) => char.IsLetterOrDigit(c) || c is '_' or '-' or '.' or '/' or ':' or '@' or '+' or '=' or ',';

    private string Escape(string value, char quote)
    {
        if (quote == '\0' && value.Length > 0 && value.All(c => IsPlain(c) || (_local && c == '\\'))) return value;
        if (_local)
        {
            // Two quotes are one for most programs, and cmd.exe stays inside of the quotes.
            // It replaces %NAME% even there, and the value of a variable could end the quotes. Its own way to write "%" works in
            // batch files only, so each one is followed by a variable part of no length, which cuts every name short.
            value = value.ReplaceLineEndings(" ").Replace("\"", "\"\"").Replace("%", "%%cd:~,%");
            return quote == '\0' ? $"\"{value}\"" : value;
        }
        if (quote == '\0') return RemotePath.ShellQuote(value);
        if (quote == '\'') return value.Replace("'", @"'\''");
        var result = new StringBuilder();
        foreach (var c in value)
        {
            if (c is '\\' or '"' or '$' or '`') result.Append('\\');
            result.Append(c);
        }
        return result.ToString();
    }
}
