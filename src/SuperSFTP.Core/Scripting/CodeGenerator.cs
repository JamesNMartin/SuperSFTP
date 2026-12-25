using System.Text;
using SuperSFTP.Core.Config;

namespace SuperSFTP.Core.Scripting;

public enum CodeFormat { Script, Batch, PowerShell, CSharp }

/// <summary>Turns a session, and optionally the commands for a transfer, into something that can be scheduled.</summary>
public static class CodeGenerator
{
    /// <summary>The "open" command for a session. Everything a script needs to connect without questions is included.</summary>
    public static string OpenCommand(SessionData session, bool password)
    {
        // Key, host key and credentials have their own switches; what is left goes to -rawsettings.
        var url = SessionUrl.Format(session, password);
        var command = new StringBuilder("open ").Append(ScriptText.Quote(url));
        void Switch(string name, string value) { if (value.Length > 0) command.Append($" -{name}=").Append(ScriptText.Quote(value)); }
        Switch(session.IsSsh ? "hostkey" : "certificate", session.SshHostKey);
        Switch("privatekey", session.PublicKeyFile);
        Switch("clientcert", session.TlsCertificateFile);
        if (password) Switch("passphrase", session.Passphrase);
        if (session.FSProtocol == FileProtocol.Ftp && !session.FtpPasvMode) command.Append(" -passive=off");
        string[] covered = [nameof(SessionData.FSProtocol), nameof(SessionData.HostName), nameof(SessionData.PortNumber), nameof(SessionData.UserName), nameof(SessionData.Password), nameof(SessionData.Ftps),
            nameof(SessionData.SshHostKey), nameof(SessionData.PublicKeyFile), nameof(SessionData.TlsCertificateFile), nameof(SessionData.Passphrase), nameof(SessionData.FtpPasvMode),
            nameof(SessionData.Note), nameof(SessionData.Color), nameof(SessionData.LocalDirectory), nameof(SessionData.RemoteDirectory), nameof(SessionData.OtherLocalDirectory), nameof(SessionData.SynchronizeBrowsing)];
        var raw = session.GetRawSettings(password).Where(r => !covered.Contains(r.Key)).ToList();
        if (raw.Count > 0) command.Append(" -rawsettings ").AppendJoin(' ', raw.Select(r => ScriptText.Quote($"{r.Key}={r.Value}")));
        return command.ToString();
    }

    public static string Generate(CodeFormat format, SessionData session, IEnumerable<string> commands, bool password, string consolePath)
    {
        List<string> lines = [OpenCommand(session, password), .. commands, "exit"];
        switch (format)
        {
            case CodeFormat.Script:
                return string.Join(Environment.NewLine, lines);
            case CodeFormat.Batch:
            {
                // cmd halves %% and the C runtime reads \" as a quote.
                static string Arg(string s) => "\"" + s.Replace("%", "%%").Replace("\"", "\\\"") + "\"";
                return $"""
                    @echo off

                    "{consolePath}" ^
                      /log="%TEMP%\SuperSFTP.log" /ini=nul ^
                      /command ^
                        {string.Join($" ^{Environment.NewLine}    ", lines.Select(Arg))}

                    if %ERRORLEVEL% neq 0 (
                      echo Error
                      exit /b 1
                    )
                    echo Success
                    """;
            }
            case CodeFormat.PowerShell:
                return $"""
                    & '{consolePath.Replace("'", "''")}' `
                      /log="$env:TEMP\SuperSFTP.log" /ini=nul `
                      /command `
                        {string.Join($" `{Environment.NewLine}    ", lines.Select(l => "'" + l.Replace("'", "''") + "'"))}

                    if ($LASTEXITCODE -ne 0) {"{"} throw "SuperSFTP failed with exit code $LASTEXITCODE." {"}"}
                    Write-Host "Success"
                    """;
            default: return Program(session, commands, password);
        }
    }

    /// <summary>A C# program for the library SuperSFTP.Automation.</summary>
    private static string Program(SessionData s, IEnumerable<string> commands, bool password)
    {
        static string Literal(string text) => "@\"" + text.Replace("\"", "\"\"") + "\"";
        var options = new List<string>();
        var covered = new HashSet<string> { nameof(s.FSProtocol), nameof(s.HostName), nameof(s.UserName), nameof(s.Password), nameof(s.NewPassword), nameof(s.Passphrase), nameof(s.PortNumber), nameof(s.Ftps),
            nameof(s.SshHostKey), nameof(s.PublicKeyFile), nameof(s.TlsCertificateFile), nameof(s.FtpPasvMode), nameof(s.Note), nameof(s.Color), nameof(s.LocalDirectory), nameof(s.OtherLocalDirectory) };
        void Set(string name, string value) => options.Add($"{name} = {value},");
        void Text(string name, string value) { if (value.Length > 0) Set(name, Literal(value)); }
        Set("Protocol", "Protocol." + s.FSProtocol switch { FileProtocol.Scp => "Scp", FileProtocol.Ftp => "Ftp", FileProtocol.WebDav => "Webdav", FileProtocol.S3 => "S3", _ => "Sftp" });
        Text("HostName", s.HostName);
        if (s.PortNumber != s.DefaultPort) Set("PortNumber", s.PortNumber.ToString(System.Globalization.CultureInfo.InvariantCulture));
        Text("UserName", s.UserName);
        if (password) { Text("Password", s.Password); Text("PrivateKeyPassphrase", s.Passphrase); }
        var trusted = s.SshHostKey.Replace('\n', ';');
        if (s.IsSsh)
        {
            // Without it the library refuses to connect, so it stands there to be filled in.
            Set("SshHostKeyFingerprint", Literal(trusted.Length > 0 ? trusted : "SHA256:..."));
            Text("SshPrivateKeyPath", s.PublicKeyFile);
        }
        else if (s.Ftps != TlsMode.None) Text("TlsHostCertificateFingerprint", trusted);
        Text("TlsClientCertificatePath", s.TlsCertificateFile);
        if (s.FSProtocol == FileProtocol.Ftp)
        {
            if (s.Ftps != TlsMode.None) Set("FtpSecure", s.Ftps == TlsMode.Implicit ? "FtpSecure.Implicit" : "FtpSecure.Explicit");
            if (!s.FtpPasvMode) Set("FtpMode", "FtpMode.Active");
        }
        else if (s.FSProtocol == FileProtocol.WebDav && s.Ftps != TlsMode.None) Set("Secure", "true");
        else if (s.FSProtocol == FileProtocol.S3 && s.Ftps == TlsMode.None) Set("Secure", "false");

        var list = commands.Where(c => c.Trim().Length > 0).ToList();
        // The session starts in the folder that the script would change to first.
        if (list.Count > 0 && ScriptText.Split(list[0]) is ["cd", var start]) { (s = s.Clone()).RemoteDirectory = start; list.RemoveAt(0); }
        var code = new List<string>();
        foreach (var (name, value) in s.GetRawSettings(password)) if (!covered.Contains(name)) code.Add($"options.AddRawSettings({Literal(name)}, {Literal(value)});");
        code.AddRange(["", "using var session = new Session();", "session.Open(options);"]);
        foreach (var command in list)
        {
            var words = command[0] == '#' ? [] : ScriptText.Split(command);
            // Transfers without switches have a method of their own; whatever else is in the script stays readable.
            code.Add(words is ["put" or "get", var from, var to] && !from.StartsWith('-') ? $"session.{(words[0] == "put" ? "PutFiles" : "GetFiles")}({Literal(from)}, {Literal(to)}).Check();" : $"// {command.TrimStart('#', ' ')}");
        }
        return $$"""
            // Reference SuperSFTP.Automation.dll.
            using SuperSFTP.Automation;

            var options = new SessionOptions
            {
                {{string.Join(Environment.NewLine + "    ", options)}}
            };
            {{string.Join(Environment.NewLine, code)}}
            """;
    }
}
