using SuperSFTP.Core.Config;

namespace SuperSFTP.Core.Scripting;

/// <summary>Command-line switches shared by the window and the console program.</summary>
public static class ProgramArguments
{
    private static readonly HashSet<string> Known = new(StringComparer.OrdinalIgnoreCase)
    {
        "console", "script", "command", "parameter", "log", "loglevel", "xmllog", "xmlgroups", "ini", "rawconfig", "privatekey", "hostkey", "certificate", "clientcert", "passphrase",
        "passive", "implicit", "explicit", "timeout", "username", "password", "newpassword", "passwordsfromfiles", "rawsettings", "filezilla", "newinstance", "edit", "synchronize",
        "keepuptodate", "upload", "defaults", "refresh", "info", "stdin", "stdout", "nointeractiveinput", "help", "h", "version", "sessionname", "browse", "explore", "logsize", "workspace",
        "batchsettings", "fingerprintscan", "copyid", "identity", "rawtransfersettings",
        "unsafe", "setup", "uninstall", "silent", "folder", "desktop", "searchpath", "registerfordefaultprotocols", "unregisterforprotocols", "addsearchpath", "removesearchpath",
        "keygen", "output", "comment", "changepassphrase", "generate",
    };
    private static readonly HashSet<string> Greedy = new(StringComparer.OrdinalIgnoreCase)
        { "command", "parameter", "rawsettings", "rawconfig", "rawtransfersettings", "batchsettings", "synchronize", "keepuptodate", "upload", "edit", "refresh" };

    public static Arguments Parse(IEnumerable<string> args)
    {
        var list = args.ToList();
        // Windows starts the program this way for a link, whose text may try to add switches of its own.
        if (list.Count > 0 && list[0].Equals("/unsafe", StringComparison.OrdinalIgnoreCase))
            list = [.. list.Take(1), .. list.Skip(1).Take(1).Where(link => SessionUrl.LinkSchemes.Any(s => link.StartsWith(s + "://", StringComparison.OrdinalIgnoreCase)))];
        // "-?" and "/?" are not words, so they get a name here.
        var normal = list.Select(a => a is "/?" or "-?" or "--help" ? "/help" : a);
        return new(normal, "/-", Greedy, Known);
    }

    /// <summary>Opens the configuration that /ini names ("nul" for none) and applies /rawconfig.</summary>
    public static ConfigStore OpenConfig(Arguments a)
    {
        var ini = a.Value("ini");
        var none = ini != null && ini.Equals("nul", StringComparison.OrdinalIgnoreCase);
        var config = new ConfigStore(none || ini == null ? null : ini) { InMemory = none }.Load();
        config.Settings.DefaultCopyOptions.SetRaw(a.List("rawtransfersettings") ?? []);
        if (a.Value("logsize") is { } size) config.LogLimit = ParseLogSize(size);
        foreach (var raw in a.List("rawconfig") ?? [])
        {
            var eq = raw.IndexOf('=');
            var property = eq <= 0 ? null : typeof(AppSettings).GetProperty(raw[..eq], System.Reflection.BindingFlags.IgnoreCase | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance);
            var text = eq <= 0 ? "" : raw[(eq + 1)..];
            if (property == null) throw new ScriptException($"Unknown setting '{raw}'.");
            try
            {
                property.SetValue(config.Settings, property.PropertyType == typeof(bool) ? text is "1" or "true" or "on" : property.PropertyType.IsEnum ? Enum.Parse(property.PropertyType, text, true)
                    : Convert.ChangeType(text, property.PropertyType, System.Globalization.CultureInfo.InvariantCulture));
            }
            catch (Exception e) when (e is FormatException or InvalidCastException or ArgumentException or OverflowException) { throw new ScriptException($"Invalid value for setting '{raw}'.", e); }
        }
        return config;
    }

    /// <summary>"5*10M": rotate at 10 MB and keep five old files. Without a number of files all are kept.</summary>
    internal static (long Size, int Count) ParseLogSize(string text)
    {
        var star = text.IndexOf('*');
        var (count, size) = (0, text[(star + 1)..].Trim().ToUpperInvariant());
        var unit = size.Length == 0 ? 0 : size[^1] switch { 'K' => 1L << 10, 'M' => 1L << 20, 'G' => 1L << 30, _ => 0 };
        if ((star >= 0 && (!int.TryParse(text[..star], out count) || count < 0)) || !long.TryParse(unit > 0 ? size[..^1] : size, out var value) || value <= 0 || value > long.MaxValue / Math.Max(1, unit))
            throw new ScriptException($"Unknown value '{text}'. Use [<count>*]<size>, such as 5*10M.");
        return (value * Math.Max(1, unit), count);
    }

    public const string Usage = """
        SuperSFTP [ <site> | <session URL>[/path/[file]] ] [ switches ]

          /script=<file>          Run the commands in a file, then exit
          /command <cmd> ...      Run commands, then exit
          /parameter <value> ...  Values for %1%, %2% ... in the script
          /console                Interactive console
          /log=<file>             Session log. !S, !Y, !M, !D, !T are replaced
          /loglevel=0|1|2         Log detail
          /logsize=[<count>*]<size>  Start a new log at this size, such as 5*10M, and keep that many old ones
          /xmllog=<file>          Log of operations in XML; with /xmlgroups grouped by command
          /ini=<folder>|nul       Configuration folder, or none
          /rawconfig name=value   Overrides program settings
          /rawsettings name=value Overrides session settings
          /privatekey /hostkey /certificate /clientcert /passphrase /passive /implicit
          /explicit /timeout /username /password /newpassword /passwordsfromfiles /filezilla
                                  As with the script command 'open'
          /keygen <key file>      Convert a private key to PuTTY format, or change it
            [/output=<file>] [/comment=<text>] [/certificate=<file>] [/changepassphrase[=<new>]]
            [/passphrase=<current>]
          /keygen /generate[=ed25519|rsa|rsa4096|ecdsa|ecdsa384|ecdsa521] /output=<file>
          /rawtransfersettings name=value  Overrides transfer settings
          /batchsettings <site mask> name=value ...
                                  Change settings of all stored sites that match
          /fingerprintscan <session>   Show the key or certificate of a server
          /copyid /identity=<key file> <session>   Let the owner of a key log in to a server
          /stdin, /stdout         Read commands from standard input; write 'get file -' to standard output
          /nointeractiveinput     Never ask
          /info, /version, /help

        Only in the window:
          /upload <file> ...      Upload files to the session's directory
          /edit <file>            Edit the remote file
          /explore[=<file>]       Select the file in the panel. The file may be part of the session URL
          /refresh [<directory>]  Reload the remote panel of windows that are open. Give the session, too, to choose one
          /workspace              Take the name for a workspace rather than a site
          /synchronize [ <local> [ <remote> ] ]
          /keepuptodate [ <local> [ <remote> ] ]
          /defaults               Do not show the settings dialog of the operation first
          /newinstance            Open a new window
          /unsafe <session URL>   Open a link from another program: settings and switches in it are ignored
          /setup [/silent] [/folder=<folder>] [/desktop] [/searchpath]
                                  Install the program for the current user, or update it
          /uninstall [/silent]    Remove it again
          /registerfordefaultprotocols, /unregisterforprotocols
          /addsearchpath, /removesearchpath
        """;
}
