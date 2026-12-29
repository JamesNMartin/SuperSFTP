namespace SuperSFTP.Core.Scripting;

/// <summary>A command of scripts: how it is called, and what the help says.</summary>
/// <param name="Usage">The words after the name.</param>
/// <param name="Summary">One sentence, without the full stop.</param>
/// <param name="Minimum">How many parameters it needs.</param>
/// <param name="Maximum">How many it can have; null for any number.</param>
/// <param name="Switches">Names of the switches with what to show for them.</param>
public sealed record ScriptCommand(string Name, string Usage, string Summary, int Minimum, int? Maximum, params IReadOnlyList<ScriptSwitch> Switches)
{
    public IReadOnlyList<string> Aliases { get; init; } = [];
    public string Notes { get; init; } = "";
    public IReadOnlyList<string> Examples { get; init; } = [];
    /// <summary>Takes the rest of the line as it is, without switches and quotes.</summary>
    internal bool TakesText { get; init; }

    /// <summary>The whole description.</summary>
    public string Text
    {
        get
        {
            List<string> lines = [$"{Name} {Usage}".TrimEnd()];
            if (Aliases.Count > 0) lines.Add($"Also: {string.Join(", ", Aliases)}");
            if (Notes.Length > 0) lines.AddRange(["", Notes]);
            if (Switches.Count > 0)
            {
                lines.Add("");
                var width = Switches.Max(s => s.Shown.Length) + 2;
                lines.AddRange(Switches.Select(s => $"  {s.Shown.PadRight(width)}{s.Meaning}"));
            }
            if (Examples.Count > 0) lines.AddRange(["", .. Examples.Select(e => "  " + e)]);
            return string.Join('\n', lines);
        }
    }
}

/// <param name="Shown">With the dash and the value, as in <c>-speed=&lt;KB/s&gt;</c>.</param>
public sealed record ScriptSwitch(string Shown, string Meaning)
{
    public string Name { get; } = Shown[1..].Split('=', '[', ' ')[0];
}

/// <summary>All commands of scripts. The engine reads from here what it accepts, so that the help cannot differ from it.</summary>
/// <remarks>The commands are those of https://winscp.net/eng/docs/scripting.</remarks>
public static class ScriptHelp
{
    private static readonly ScriptSwitch[] Transfer =
    [
        new("-speed=<KB/s>", "Highest speed"),
        new("-transfer=<mode>", "binary, ascii or automatic"),
        new("-filemask=<mask>", "Which files, such as *.html or |*.tmp"),
        new("-resumesupport=<state>", "Temporary names: on, off, or from this size in KB"),
        new("-rawtransfersettings <name>=<value> ...", "Any other transfer setting; comes last"),
    ];

    private static readonly ScriptSwitch[] Rights = [new("-permissions=<mode>", "Permissions on the server, such as 644"), new("-nopermissions", "Leaves the permissions to the server")];

    private static readonly ScriptSwitch[] Times = [new("-preservetime", "Keeps the time of the files"), new("-nopreservetime", "Does not keep it")];

    private static readonly ScriptSwitch[] Files =
    [
        new("-delete", "Deletes each file after it is transferred"),
        new("-latest", "Only the newest of the files"),
        new("-neweronly", "Only files that are new or newer than those at the target"),
        new("-resume", "Goes on with files that are there in part"),
        new("-append", "Adds to the end of the files at the target"),
    ];

    public static IReadOnlyList<ScriptCommand> All { get; } =
    [
        new("call", "<command>", "Runs a command on the server", 1, 1)
        {
            Aliases = ["!"], TakesText = true, Notes = "The command cannot ask for input. With FTP it is a command of the protocol.\nIt counts as failed when it returns an error code, or prints errors and nothing else.",
            Examples = ["call tar -czf backup.tar.gz public_html"],
        },
        new("cd", "[<directory>]", "Changes the remote directory", 0, 1) { Notes = "Without a directory it goes to the home directory." },
        new("checksum", "<algorithm> <file>", "Shows the checksum of a remote file", 2, 2) { Examples = ["checksum sha-256 backup.zip"] },
        new("chmod", "<mode> <file> ...", "Changes the permissions of remote files", 2, null) { Notes = "The mode has three or four octal digits.", Examples = ["chmod 644 *.html"] },
        new("close", "[<number>]", "Closes a session", 0, 1) { Notes = "Without a number it closes the active one." },
        new("cp", "<file> ... [<directory>/][<new name>]", "Copies remote files on the server", 2, null) { Notes = "A directory has to end with a slash. The new name can be a mask.", Examples = ["cp index.html backup/", "cp *.html backup/*.bak"] },
        new("echo", "<text>", "Prints a text", 0, null) { TakesText = true },
        new("exit", "", "Closes all sessions and ends the program", 0, 0) { Aliases = ["bye"] },
        new("get", "<file> ... [<directory>\\[<new name>]]", "Downloads files", 1, null, [.. Files, .. Times, .. Transfer])
        {
            Aliases = ["recv", "mget"], Notes = "With one file, it goes to the local working directory. Otherwise the last word is the target, and\na directory has to end with a backslash. The new name can be a mask. \"-\" writes to the standard output.",
            Examples = ["get index.html", "get *.log C:\\logs\\", "get -delete -latest *.zip C:\\backup\\*.old"],
        },
        new("help", "[<command> ...]", "Shows the commands, or how to use them", 0, null) { Aliases = ["man"] },
        new("keepuptodate", "[<local directory> [<remote directory>]]", "Uploads every change of a local directory", 0, 2, [new("-delete", "Also deletes what is deleted here"), .. Rights, .. Transfer])
        {
            Notes = "It runs until it is stopped with Ctrl+C. After \"option batch continue\" it also goes on after errors.",
        },
        new("lcd", "<directory>", "Changes the local directory", 1, 1),
        new("lls", "[<directory>\\][<mask>]", "Lists a local directory", 0, 1),
        new("ln", "<target> <link>", "Makes a symbolic link on the server", 2, 2) { Aliases = ["symlink"] },
        new("lpwd", "", "Shows the local directory", 0, 0),
        new("ls", "[<directory>/][<mask>]", "Lists a remote directory", 0, 1) { Aliases = ["dir"], Examples = ["ls /var/www/*.html"] },
        new("mkdir", "<directory>", "Makes a remote directory", 1, 1),
        new("mv", "<file> ... [<directory>/][<new name>]", "Moves or renames remote files", 2, null) { Aliases = ["rename"], Notes = "A directory has to end with a slash. The new name can be a mask.", Examples = ["mv index.html old/", "mv *.html old/*.bak"] },
        new("open", "<address or site>", "Connects to a server", 0, 1,
            new("-username=<name>", "Instead of writing it into the address"),
            new("-password=<text>", "Instead of writing it into the address"),
            new("-newpassword=<text>", "Changes the password to this one"),
            new("-privatekey=<file>", "Private key to log in with"),
            new("-passphrase=<text>", "For the private key or client certificate"),
            new("-passwordsfromfiles", "Passwords are the names of files whose first line is the password"),
            new("-hostkey=<fingerprint>", "Host key to accept; several with ; between them; acceptnew; * for any"),
            new("-certificate=<fingerprint>", "TLS certificate to accept; * for any"),
            new("-clientcert=<file>", "TLS certificate to log in with"),
            new("-passive[=on|off]", "Connection mode of FTP"),
            new("-implicit", "FTP with TLS from the beginning"),
            new("-explicit", "FTP that changes to TLS"),
            new("-timeout=<seconds>", "How long to wait for the server"),
            new("-filezilla", "The name is a site of FileZilla"),
            new("-rawsettings <name>=<value> ...", "Any other setting of a site; comes last"))
        {
            Examples = ["open sftp://user@example.com/ -privatekey=C:\\keys\\web.ppk -hostkey=\"SHA256:...\"", "open \"My site\""],
        },
        new("option", "[<option> [<value>]]", "Shows or changes how scripts run", 0, 2)
        {
            Notes = """
                batch on|off|abort|continue  Answers questions by itself. "abort" also ends the script at the first
                                             error, and "continue" skips what fails.
                confirm on|off               Asks before files are overwritten
                echo on|off                  Prints each command
                failonnomatch on|off         A mask without files, or nothing to synchronize, is an error
                reconnecttime off|<seconds>  How long to try to connect again
                """.ReplaceLineEndings("\n"),
        },
        new("put", "<file> ... [<directory>/[<new name>]]", "Uploads files", 1, null, [.. Files, .. Times, .. Rights, .. Transfer])
        {
            Aliases = ["send", "mput"], Notes = "With one file, it goes to the remote working directory. Otherwise the last word is the target, and\na directory has to end with a slash. The new name can be a mask. \"-\" reads from the standard input.",
            Examples = ["put index.html", "put -permissions=644 *.html /var/www/"],
        },
        new("pwd", "", "Shows the remote directory", 0, 0),
        new("rm", "<file> ...", "Deletes remote files and directories", 1, null) { Notes = "Directories are deleted with everything in them. Sites with a recycle bin move the files there." },
        new("rmdir", "<directory> ...", "Deletes remote directories with everything in them", 1, null),
        new("session", "[<number>]", "Shows the sessions, or makes one active", 0, 1),
        new("stat", "<file>", "Shows the properties of a remote file", 1, 1),
        new("synchronize", "local|remote|both [<local directory> [<remote directory>]]", "Makes two directories the same", 1, 3,
        [
            new("-preview", "Only shows what would be done"),
            new("-delete", "Deletes what the other side does not have (not for both)"),
            new("-mirror", "Also replaces newer files with older ones (not for both)"),
            new("-criteria=<criteria>", "time, size, checksum, several with commas, either or none (not for both)"),
            .. Times, .. Rights, .. Transfer,
        ])
        {
            Notes = "The first word says which side is changed.", Examples = ["synchronize remote -delete C:\\web /var/www", "synchronize both -filemask=\"|*.bak; *.tmp\""],
        },
    ];

    /// <summary>Finds a command by its name, another name, or the beginning of one that fits no other.</summary>
    /// <exception cref="ScriptException">There is none, or more than one.</exception>
    public static ScriptCommand Find(string word)
    {
        bool Any(ScriptCommand c, Predicate<string> fits) => fits(c.Name) || c.Aliases.Any(a => fits(a));
        if (All.FirstOrDefault(c => Any(c, n => n.Equals(word, StringComparison.OrdinalIgnoreCase))) is { } exact) return exact;
        var found = word.Length == 0 ? [] : All.Where(c => Any(c, n => n.StartsWith(word, StringComparison.OrdinalIgnoreCase))).ToList();
        return found.Count switch
        {
            1 => found[0],
            0 => throw new ScriptException($"Unknown command '{word}'. \"help\" shows all commands."),
            _ => throw new ScriptException($"Ambiguous command '{word}'. It could be {string.Join(", ", found.Select(c => c.Name))}."),
        };
    }

    public static string Overview()
    {
        var width = All.Max(c => c.Name.Length) + 2;
        return string.Join('\n', All.Select(c => c.Name.PadRight(width) + c.Summary));
    }
}
