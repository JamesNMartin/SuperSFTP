using System.Text;
using System.Xml.Linq;
using Microsoft.Win32;

namespace SuperSFTP.Core.Config;

/// <summary>Reads sites from other clients. Nothing here writes to the source.</summary>
public static class Importers
{
    private const string WinScpKey = @"Software\Martin Prikryl\WinSCP 2\Sessions";
    private const string PuttyKey = @"Software\SimonTatham\PuTTY\Sessions";

    public static List<SessionData> FromWinScpRegistry() => FromRegistry(WinScpKey, FromWinScpValues);

    public static List<SessionData> FromPutty() => FromRegistry(PuttyKey, (name, values) =>
    {
        if (!values.TryGetValue("HostName", out var host) || host.Length == 0) return null;
        if (values.TryGetValue("Protocol", out var protocol) && protocol != "ssh") return null;
        var s = new SessionData { Name = name };
        foreach (var key in (string[])["HostName", "PortNumber", "UserName", "PublicKeyFile", "DetachedCertificate", "Compression", "TryAgent", "AgentFwd", "AuthGSSAPI", "ProxyHost", "ProxyPort", "ProxyUsername"])
            if (values.TryGetValue(key, out var value)) s.TrySetRaw(key, value);
        if (host.Split('@') is [var user, var bare]) { s.UserName = user; s.HostName = bare; }
        return s;
    });

    private static List<SessionData> FromRegistry(string path, Func<string, Dictionary<string, string>, SessionData?> convert)
    {
        var result = new List<SessionData>();
        using var root = Registry.CurrentUser.OpenSubKey(path);
        if (root == null) return result;
        foreach (var keyName in root.GetSubKeyNames())
        {
            using var key = root.OpenSubKey(keyName);
            if (key == null) continue;
            var values = key.GetValueNames().ToDictionary(n => n, n => Convert.ToString(key.GetValue(n), System.Globalization.CultureInfo.InvariantCulture) ?? "", StringComparer.OrdinalIgnoreCase);
            if (convert(Unmunge(keyName), values) is { } site) result.Add(site);
        }
        return result;
    }

    public static List<SessionData> FromWinScpIni(string file)
    {
        var result = new List<SessionData>();
        string? section = null;
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        void Flush()
        {
            const string prefix = @"Sessions\";
            if (section?.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) == true && FromWinScpValues(Unmunge(section[prefix.Length..]), values) is { } site) result.Add(site);
            values = new(StringComparer.OrdinalIgnoreCase);
        }
        foreach (var line in File.ReadLines(file))
        {
            if (line.StartsWith('[') && line.EndsWith(']')) { Flush(); section = line[1..^1]; }
            else if (line.IndexOf('=') is > 0 and var i) values[line[..i]] = line[(i + 1)..];
        }
        Flush();
        return result;
    }

    private static SessionData? FromWinScpValues(string name, Dictionary<string, string> values)
    {
        if (name == "Default Settings" || (values.TryGetValue("IsWorkspace", out var w) && w == "1")) return null;
        var s = new SessionData { Name = name.Replace('\\', '/') };
        foreach (var (key, value) in values)
            if (!SessionData.IsSecret(key)) s.TrySetRaw(key, Unmunge(value));
        if (values.TryGetValue("FtpPasvMode", out var pasv)) s.FtpPasvMode = pasv != "0";
        if (values.TryGetValue("PingIntervalSecs", out var seconds) && int.TryParse(seconds, out var sec))
            s.PingInterval = (values.TryGetValue("PingInterval", out var minutes) && int.TryParse(minutes, out var min) ? min * 60 : 0) + sec;
        string Secret(string key, string salt) => values.TryGetValue(key, out var v) ? WinScpPassword.Decode(v, salt) : "";
        s.Password = Secret("Password", s.UserName + s.HostName);
        s.Passphrase = Secret("Passphrase", s.PublicKeyFile);
        s.ProxyPassword = Secret("ProxyPasswordEnc", s.ProxyUsername + s.ProxyHost);
        s.TunnelPassword = Secret("TunnelPassword", s.TunnelUserName + s.TunnelHostName);
        s.EncryptKey = Secret("EncryptKey", s.UserName + s.HostName);
        if (s.PublicKeyFile.StartsWith("file:", StringComparison.OrdinalIgnoreCase)) s.PublicKeyFile = s.PublicKeyFile[5..];
        return s.HostName.Length > 0 || s.LocalDirectory.Length > 0 ? s : null;
    }

    /// <summary>Decodes %XX escapes; WinSCP marks UTF-8 strings with an escaped byte-order mark.</summary>
    internal static string Unmunge(string value)
    {
        if (!value.Contains('%')) return value;
        var bytes = new List<byte>();
        for (var i = 0; i < value.Length; i++)
        {
            if (value[i] == '%' && i + 2 < value.Length && byte.TryParse(value.AsSpan(i + 1, 2), System.Globalization.NumberStyles.HexNumber, null, out var b)) { bytes.Add(b); i += 2; }
            else bytes.AddRange(Encoding.UTF8.GetBytes(value[i].ToString()));
        }
        var data = bytes.ToArray();
        return data.AsSpan().StartsWith(Encoding.UTF8.Preamble) ? Encoding.UTF8.GetString(data, 3, data.Length - 3) : Encoding.UTF8.GetString(data);
    }

    public static string FileZillaDefaultFile => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "FileZilla", "sitemanager.xml");

    public static List<SessionData> FromFileZilla(string file)
    {
        var result = new List<SessionData>();
        void Walk(XElement parent, string folder)
        {
            foreach (var element in parent.Elements())
            {
                if (element.Name == "Folder")
                {
                    var name = (element.Nodes().OfType<XText>().FirstOrDefault()?.Value ?? "").Trim();
                    Walk(element, folder + name.Replace('/', '-') + "/");
                }
                else if (element.Name == "Server")
                {
                    string Text(string n) => element.Element(n)?.Value ?? "";
                    var (protocol, tls) = Text("Protocol") switch
                    {
                        "1" => (FileProtocol.Sftp, TlsMode.None), "3" => (FileProtocol.Ftp, TlsMode.Implicit), "4" => (FileProtocol.Ftp, TlsMode.ExplicitTls),
                        "7" => (FileProtocol.S3, TlsMode.Implicit), _ => (FileProtocol.Ftp, TlsMode.None),
                    };
                    var password = element.Element("Pass");
                    var s = new SessionData
                    {
                        Name = folder + (Text("Name") is { Length: > 0 } n ? n.Replace('/', '-') : Text("Host")),
                        HostName = Text("Host"), UserName = Text("User"), FSProtocol = protocol, Ftps = tls,
                        PublicKeyFile = Text("Keyfile"), LocalDirectory = Text("LocalDir"), Note = Text("Comments"),
                        FtpPasvMode = Text("PasvMode") != "MODE_ACTIVE",
                        Password = password == null ? "" : (string?)password.Attribute("encoding") == "base64" ? Encoding.UTF8.GetString(Convert.FromBase64String(password.Value)) : (string?)password.Attribute("encoding") == "crypt" ? "" : password.Value,
                    };
                    s.PortNumber = int.TryParse(Text("Port"), out var port) ? port : s.DefaultPort;
                    // "1 0 4 home 3 www": pairs of length and name after two leading numbers.
                    var remote = Text("RemoteDir").Split(' ');
                    if (remote.Length > 3) s.RemoteDirectory = "/" + string.Join('/', remote.Skip(3).Where((_, i) => i % 2 == 0));
                    result.Add(s);
                }
            }
        }
        if (XDocument.Load(file).Root?.Element("Servers") is { } servers) Walk(servers, "");
        return result;
    }

    public static string OpenSshDefaultFile => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".ssh", "config");

    public static List<SessionData> FromOpenSshConfig(string file)
    {
        var blocks = new List<(string[] Patterns, List<(string Key, string Value)> Options)> { (["*"], []) };
        foreach (var raw in File.ReadLines(file))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line[0] == '#') continue;
            var split = line.IndexOfAny([' ', '\t', '=']);
            if (split < 0) continue;
            var key = line[..split].ToLowerInvariant();
            var value = line[(split + 1)..].Trim(' ', '\t', '=', '"');
            if (key == "host") blocks.Add((value.Split(' ', StringSplitOptions.RemoveEmptyEntries), []));
            else if (key == "match") blocks.Add(([], []));
            else blocks[^1].Options.Add((key, value));
        }
        var result = new List<SessionData>();
        foreach (var host in blocks.Skip(1).SelectMany(b => b.Patterns).Where(p => p.IndexOfAny(['*', '?', '!']) < 0).Distinct())
        {
            // The first value obtained for each option wins, as in ssh itself.
            var options = new Dictionary<string, string>();
            foreach (var block in blocks.Where(b => b.Patterns.Any(p => new Files.FileMask(p).Matches(host, false))))
                foreach (var (key, value) in block.Options) options.TryAdd(key, value);
            string Get(string key) => options.GetValueOrDefault(key, "");
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            var s = new SessionData
            {
                Name = host.Replace('/', '-'),
                HostName = Get("hostname") is { Length: > 0 } h ? h.Replace("%h", host) : host,
                UserName = Get("user"),
                PublicKeyFile = Get("identityfile").Replace("~", home).Replace("%d", home).Replace('/', '\\'),
                Compression = Get("compression") == "yes", AgentFwd = Get("forwardagent") == "yes", GSSAPIFwdTGT = Get("gssapidelegatecredentials") == "yes",
                PortNumber = int.TryParse(Get("port"), out var port) ? port : 22,
            };
            if (Get("proxyjump") is { Length: > 0 } jump && jump != "none")
            {
                var parsed = SessionUrl.Parse(jump.Split(',')[0]).Session;
                (s.Tunnel, s.TunnelHostName, s.TunnelPortNumber, s.TunnelUserName) = (true, parsed.HostName, parsed.PortNumber, parsed.UserName);
            }
            result.Add(s);
        }
        return result;
    }
}
