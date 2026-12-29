using System.Globalization;
using System.Reflection;
using System.Text.RegularExpressions;
using SuperSFTP.Core.Config;

namespace SuperSFTP.Core.Scripting;

/// <summary>The command line of the programs.</summary>
/// <remarks>The switches are those of https://winscp.net/eng/docs/commandline, as far as they make sense here.</remarks>
public static partial class ProgramArguments
{
    public const string Usage = """
        SuperSFTP.exe [site | workspace | folder | address] [switches]
        SuperSFTP.Console.exe [site | address] [switches]

        An address looks like sftp://user@example.com:22/directory/file. Switches begin with / or -.
        Put // before words that begin with a slash and are no switches.

        Session
          /username=<name>  /password=<text>  Instead of writing them into the address
          /privatekey=<file>                  Private key to log in with
          /passphrase=<text>                  For the private key or client certificate
          /passwordsfromfiles                 Passwords are the names of files whose first line is the password
          /hostkey=<fingerprint>              Host key to accept; several with ; between them; acceptnew
          /certificate=<fingerprint>          TLS certificate to accept
          /clientcert=<file>                  TLS certificate to log in with
          /passive[=on|off]                   Connection mode of FTP
          /implicit  /explicit                Kind of TLS for FTP
          /timeout=<seconds>                  How long to wait for the server
          /rawsettings <name>=<value> ...     Any other setting of a site
          /sessionname=<name>                 Name of the tab
          /newinstance                        Opens a new window

        Scripts (they run in the console program)
          /script=<file>                      Runs the commands in a file
          /command <command> ...              Runs these commands, after those of the file
          /parameter <value> ...              Values for %1%, %2% ... in the script
          /nointeractiveinput                 Never asks for anything
          /stdin  /stdout                     For "put -" and "get <file> -"
          /console                            Opens the console

        Window
          /synchronize [local] [remote]       Synchronizes directories
          /keepuptodate [local] [remote]      Keeps the remote directory up to date
          /upload <file> ...                  Uploads files
          /edit <file>                        Opens a remote file in the editor
          /explore[=<file>]                   Selects a remote file in the panel
          /refresh [directory]                Reloads the panels of running programs
          /defaults                           Begins without showing the options

        Logs
          /log=<file>                         Session log
          /loglevel=<0..2>[*]                 How much to log; * includes passwords
          /logsize=[<count>*]<size>[K|M|G]    Starts a new file at this size and keeps so many old ones
          /xmllog=<file>  /xmlgroups          What was done, in a form for programs; grouped by command

        Settings
          /ini=<folder>                       Folder of the settings; nul for none
          /rawconfig <name>=<value> ...       Any setting of the program
          /rawtransfersettings <name>=<value> ...
                                              Settings for transfers

        Tools
          /keygen <file> [/output=<file>] [/passphrase=<text>] [/changepassphrase[=<text>]]
                  [/comment=<text>] [/certificate=<file>]
                                              Converts or changes a private key
          /keygen /generate[=<type>] /output=<file>
                                              Makes a key: ed25519, rsa3072, rsa4096, nistp256, nistp384, nistp521
          /copyid /identity=<key file> <address>
                                              Installs a public key on the server
          /fingerprintscan <address>          Shows the fingerprint of a server
          /batchsettings <mask> <name>=<value> ...
                                              Changes settings of stored sites
          /info  /version  /help
        """;

    private static readonly HashSet<string> Settings = new(StringComparer.OrdinalIgnoreCase) { "rawsettings", "rawconfig", "rawtransfersettings" };
    private static readonly HashSet<string> Words = new(StringComparer.OrdinalIgnoreCase) { "command", "parameter", "batchsettings", "upload", "synchronize", "keepuptodate", "edit", "refresh" };
    private static readonly HashSet<string> Lists = new(Settings.Concat(Words), StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Reads a command line. What follows <c>/unsafe</c> comes from another program, such as a web browser: only one address
    /// is taken from there, whatever else it says.
    /// </summary>
    public static Arguments Parse(IReadOnlyList<string> words)
    {
        var link = words.ToList().FindIndex(w => w.Equals("/unsafe", StringComparison.OrdinalIgnoreCase));
        if (link < 0) return new(OtherSpellings(words), "/-", Lists, Words);
        var address = words.Skip(link + 1).FirstOrDefault();
        return new([.. words.Take(link), "/unsafe", .. address != null && IsAddress(address) ? (string[])[address] : []], "/-", Lists, Words);
    }

    private static bool IsAddress(string text)
    {
        var colon = text.IndexOf(':');
        if (colon < 1) return false;
        var scheme = text[..colon];
        foreach (var prefix in (string[])["winscp-", "supersftp-"]) if (scheme.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) scheme = scheme[prefix.Length..];
        return SessionUrl.LinkSchemes.Contains(scheme, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>Turns the switches of puttygen and ssh-copy-id, whose values are words of their own, into ours.</summary>
    private static IEnumerable<string> OtherSpellings(IReadOnlyList<string> words)
    {
        bool Given(string name) => words.Any(w => w.Length > 1 && w[0] is '/' or '-' && w.TrimStart('/', '-').Equals(name, StringComparison.OrdinalIgnoreCase));
        var (keygen, copy) = (Given("keygen"), Given("copyid"));
        for (var i = 0; i < words.Count; i++)
        {
            var name = (keygen, copy, words[i]) switch
            {
                (true, _, "-o") => "output",
                (true, _, "-C") => "comment",
                (true, _, "--certificate") => "certificate",
                (true, _, "--old-passphrase") => "passphrase",
                (true, _, "--new-passphrase") => "changepassphrase",
                (_, true, "-i") => "identity",
                _ => null,
            };
            if (name != null && i + 1 < words.Count) yield return $"/{name}={words[++i]}";
            else if (keygen && words[i] == "-P") yield return "/changepassphrase";
            else yield return words[i];
        }
    }

    /// <summary>Loads the settings that the command line asks for, and changes them as it says.</summary>
    public static ConfigStore OpenConfig(Arguments a)
    {
        var place = a.Value("ini");
        var config = place == null ? new ConfigStore().Load()
            : place.Equals("nul", StringComparison.OrdinalIgnoreCase) ? new ConfigStore { InMemory = true }
            : File.Exists(place) ? throw new ScriptException($"'{place}' is a file. /ini needs the folder of the settings, or nul for none.")
            : new ConfigStore(Path.GetFullPath(place)).Load();
        if (a.Value("logsize") is { } size) config.LogLimit = ParseLogSize(size);
        foreach (var setting in a.List("rawconfig") ?? []) SetConfig(config.Settings, setting);
        if (a.List("rawtransfersettings") is { } transfer) config.Settings.DefaultCopyOptions.SetRaw(transfer);
        return config;
    }

    /// <summary>Settings have the names of the properties. The section that WinSCP writes before them can stay.</summary>
    private static void SetConfig(AppSettings settings, string text)
    {
        var (name, value) = SplitSetting(text);
        name = name[(name.LastIndexOf('\\') + 1)..];
        name = name.ToUpperInvariant() switch
        {
            "LOGFILEAPPEND" => nameof(AppSettings.LogAppend),
            "LOGPROTOCOL" => nameof(AppSettings.LogLevel),
            _ => name,
        };
        var property = typeof(AppSettings).GetProperty(name, BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase);
        var simple = property != null && property.Name != nameof(AppSettings.MasterPasswordVerifier) && (property.PropertyType.IsEnum || property.PropertyType == typeof(string) || property.PropertyType == typeof(bool) || property.PropertyType == typeof(int) || property.PropertyType == typeof(double));
        if (!simple || RawValue.Read(property!.PropertyType, value) is not { } read) throw new ScriptException($"Unknown or invalid raw setting '{text}'.");
        // WinSCP counts bytes, and here it is KB.
        if (property.Name == nameof(AppSettings.LogMaxSize)) read = (int)Math.Ceiling((int)read / 1024.0);
        property.SetValue(settings, read);
    }

    internal static (string Name, string Value) SplitSetting(string text)
    {
        var equals = text.IndexOf('=');
        return equals > 0 ? (text[..equals].Trim(), text[(equals + 1)..]) : throw new ScriptException($"'{text}' has to have the form name=value.");
    }

    [GeneratedRegex(@"^(?:(?<count>\d{1,6})\*)?(?<size>\d{1,18})(?<unit>[KMG]?)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex LogSize();

    /// <summary>Reads "5*10M": five old files, and a new one after 10 MB.</summary>
    public static (long Size, int Count) ParseLogSize(string text)
    {
        var match = LogSize().Match(text.Trim());
        if (match.Success)
        {
            var size = long.Parse(match.Groups["size"].Value, CultureInfo.InvariantCulture);
            var unit = match.Groups["unit"].Value.ToUpperInvariant() switch { "K" => 1L << 10, "M" => 1L << 20, "G" => 1L << 30, _ => 1 };
            var count = match.Groups["count"].Success ? int.Parse(match.Groups["count"].Value, CultureInfo.InvariantCulture) : 0;
            // More than a petabyte is a mistake.
            if (size > 0 && size <= (1L << 50) / unit) return (size * unit, count);
        }
        throw new ScriptException($"'{text}' is not a valid log size. Write it like 10M, or 5*10M to keep five old files.");
    }
}
