using System.Globalization;
using System.Text;
using SuperSFTP.Core.Config;

namespace SuperSFTP.Core.Scripting;

/// <summary>The order is that of the list in the window.</summary>
public enum CodeFormat { Script, Batch, PowerShell, CSharp }

/// <summary>Writes a script or program that opens a session.</summary>
/// <remarks>What it offers follows https://winscp.net/eng/docs/ui_generateurl. The texts are our own.</remarks>
public static class CodeGenerator
{
    /// <summary>Settings that the address or a switch says, or that are about the window.</summary>
    private static readonly HashSet<string> NotRaw =
    [
        nameof(SessionData.FSProtocol), nameof(SessionData.Ftps), nameof(SessionData.HostName), nameof(SessionData.PortNumber), nameof(SessionData.UserName), nameof(SessionData.Password), nameof(SessionData.NewPassword),
        nameof(SessionData.SshHostKey), nameof(SessionData.PublicKeyFile), nameof(SessionData.Passphrase), nameof(SessionData.TlsCertificateFile),
        nameof(SessionData.RemoteDirectory), nameof(SessionData.LocalDirectory), nameof(SessionData.OtherLocalDirectory), nameof(SessionData.SynchronizeBrowsing), nameof(SessionData.UpdateDirectories),
        nameof(SessionData.CacheDirectories), nameof(SessionData.Note), nameof(SessionData.Color),
    ];

    private static IEnumerable<KeyValuePair<string, string>> RawSettings(SessionData s, bool withPassword) => s.GetRawSettings(includeSecrets: withPassword).Where(r => !NotRaw.Contains(r.Key));

    /// <summary>A line of a script cannot hold a value of several lines.</summary>
    private static List<string> LeftOut(SessionData s, bool withPassword) => [.. RawSettings(s, withPassword).Where(r => r.Value.Contains('\n')).Select(r => r.Key)];

    /// <summary>The "open" command for a session.</summary>
    public static string OpenCommand(SessionData s, bool withPassword)
    {
        List<string> words = ["open", SessionUrl.Format(s, password: withPassword)];
        void Add(string name, string value) { if (value.Length > 0) words.Add($"-{name}={value}"); }
        Add(s.IsSsh ? "hostkey" : "certificate", string.Join(';', s.SshHostKey.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)));
        Add("privatekey", s.PublicKeyFile);
        Add("clientcert", s.TlsCertificateFile);
        if (withPassword) Add("passphrase", s.Passphrase);
        // The address has no place for a password without a user.
        if (withPassword && s.UserName.Length == 0) Add("password", s.Password);
        var raw = RawSettings(s, withPassword).Where(r => !r.Value.Contains('\n')).Select(r => $"{r.Key}={r.Value}").ToList();
        if (raw.Count > 0) words.AddRange(["-rawsettings", .. raw]);
        return string.Join(' ', words.Select(QuoteValue));
    }

    /// <summary>Quotes only the value of a switch, which is easier to read.</summary>
    private static string QuoteValue(string word)
    {
        var equals = word.StartsWith('-') ? word.IndexOf('=') : -1;
        return equals < 0 ? ScriptText.Quote(word) : word[..(equals + 1)] + ScriptText.Quote(word[(equals + 1)..]);
    }

    /// <param name="commands">What to do after connecting, as commands of scripts.</param>
    /// <param name="program">The path of the console program.</param>
    public static string Generate(CodeFormat format, SessionData s, IEnumerable<string> commands, bool withPassword, string program)
    {
        var all = commands.ToList();
        var notes = LeftOut(s, withPassword).Select(n => $"The setting {n} has several lines and has to be added by other means.").ToList();
        if (s.SshHostKey.Length == 0 && (s.IsSsh || s.Ftps != TlsMode.None)) notes.Add(s.IsSsh ? "Add the fingerprint of the server with -hostkey, or the connection is refused." : "Add the fingerprint of the certificate with -certificate if Windows does not trust it.");
        return format switch
        {
            CodeFormat.Script => Script(s, all, notes, withPassword),
            CodeFormat.Batch => Batch(s, all, notes, withPassword, program),
            CodeFormat.PowerShell => PowerShell(s, all, notes, withPassword, program),
            _ => CSharp(s, all, notes, withPassword),
        };
    }

    private static string Script(SessionData s, List<string> commands, List<string> notes, bool withPassword) =>
        string.Join('\n', [.. notes.Select(n => "# " + n), "option batch abort", "option confirm off", "", OpenCommand(s, withPassword), .. commands, "", "exit", ""]);

    /// <summary>Doubles quotes, and backslashes where Windows would read them as part of a quote.</summary>
    private static string InsideQuotes(string text)
    {
        var result = new StringBuilder();
        var backslashes = 0;
        foreach (var c in text)
        {
            if (c == '"') result.Append('\\', backslashes).Append('"');
            backslashes = c == '\\' ? backslashes + 1 : 0;
            result.Append(c);
        }
        return result.Append('\\', backslashes).ToString();
    }

    private static string Batch(SessionData s, List<string> commands, List<string> notes, bool withPassword, string program)
    {
        // In a batch file a percent sign has to be doubled.
        static string Word(string text) => $"\"{InsideQuotes(text).Replace("%", "%%")}\"";
        List<string> steps = [OpenCommand(s, withPassword), .. commands, "exit"];
        return string.Join("\r\n",
        [
            "@echo off", .. notes.Select(n => "rem " + n), "",
            $"{Word(program)} /ini=nul /log=\"%~dpn0.log\" /command ^",
            .. steps.Select((c, i) => "  " + Word(c) + (i < steps.Count - 1 ? " ^" : "")),
            "", "set RESULT=%ERRORLEVEL%", "if %RESULT% equ 0 (echo Success) else (echo Failed. See the log for the reason.)", "exit /b %RESULT%", "",
        ]);
    }

    private static string PowerShell(SessionData s, List<string> commands, List<string> notes, bool withPassword, string program)
    {
        static string Literal(string text) => $"'{text.Replace("'", "''").Replace("\u2018", "\u2018\u2018").Replace("\u2019", "\u2019\u2019")}'";
        List<string> steps = [OpenCommand(s, withPassword), .. commands, "exit"];
        return string.Join("\r\n",
        [
            .. notes.Select(n => "# " + n),
            "# Newer versions of PowerShell would change the quotes in the commands.", "$PSNativeCommandArgumentPassing = 'Legacy'", "",
            $"& {Literal(program)} /ini=nul \"/log=$PSScriptRoot\\supersftp.log\" /command `",
            .. steps.Select((c, i) => "  " + Literal(c.Replace("\"", "\"\"")) + (i < steps.Count - 1 ? " `" : "")),
            "", "$result = $LASTEXITCODE", "if ($result -eq 0) { 'Success' } else { 'Failed. See the log for the reason.' }", "exit $result", "",
        ]);
    }

    private static string CSharp(SessionData s, List<string> commands, List<string> notes, bool withPassword)
    {
        static string Text(string value)
        {
            var result = new StringBuilder("\"");
            foreach (var c in value)
            {
                if (c is '"' or '\\') result.Append('\\').Append(c);
                else if (char.IsControl(c)) result.Append(CultureInfo.InvariantCulture, $"\\u{(int)c:x4}");
                else result.Append(c);
            }
            return result.Append('"').ToString();
        }

        var properties = new List<string>
        {
            "Protocol = Protocol." + s.FSProtocol switch { FileProtocol.Scp => "Scp", FileProtocol.Ftp => "Ftp", FileProtocol.WebDav => "Webdav", FileProtocol.S3 => "S3", _ => "Sftp" },
            $"HostName = {Text(s.HostName)}",
        };
        if (s.PortNumber != s.DefaultPort) properties.Add($"PortNumber = {s.PortNumber.ToString(CultureInfo.InvariantCulture)}");
        if (s.UserName.Length > 0) properties.Add($"UserName = {Text(s.UserName)}");
        if (withPassword && s.Password.Length > 0) properties.Add($"Password = {Text(s.Password)}");
        var prints = string.Join(';', s.SshHostKey.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        if (prints.Length > 0) properties.Add($"{(s.IsSsh ? "SshHostKeyFingerprint" : "TlsHostCertificateFingerprint")} = {Text(prints)}");
        if (s.PublicKeyFile.Length > 0) properties.Add($"SshPrivateKeyPath = {Text(s.PublicKeyFile)}");
        if (s.TlsCertificateFile.Length > 0) properties.Add($"TlsClientCertificatePath = {Text(s.TlsCertificateFile)}");
        if (withPassword && s.Passphrase.Length > 0) properties.Add($"PrivateKeyPassphrase = {Text(s.Passphrase)}");
        if (s.FSProtocol == FileProtocol.Ftp && s.Ftps != TlsMode.None) properties.Add($"FtpSecure = FtpSecure.{(s.Ftps == TlsMode.Implicit ? "Implicit" : "Explicit")}");
        if (s.FSProtocol is FileProtocol.WebDav or FileProtocol.S3 && s.Ftps != TlsMode.None) properties.Add("Secure = true");

        var lines = new List<string> { "using SuperSFTP.Automation;", "" };
        // C# can hold several lines, so only the notes about the server are of use.
        lines.AddRange(notes.Where(n => n.StartsWith("Add", StringComparison.Ordinal)).Select(n => "// " + n.Replace("-hostkey", "SshHostKeyFingerprint").Replace("-certificate", "TlsHostCertificateFingerprint")));
        lines.AddRange(["var options = new SessionOptions", "{", .. properties.Select(p => $"    {p},"), "};"]);
        lines.AddRange(RawSettings(s, withPassword).Select(r => $"options.AddRawSettings({Text(r.Key)}, {Text(r.Value)});"));
        lines.AddRange(["", "using var session = new Session();", "session.Open(options);", ""]);
        lines.AddRange(commands.Where(c => !c.StartsWith('#')).Select(c => "// In a script: " + c));
        lines.AddRange(["// Add your code here, such as:", "// session.PutFiles(@\"C:\\web\\*\", \"/var/www/\").Check();", ""]);
        return string.Join("\r\n", lines);
    }
}
