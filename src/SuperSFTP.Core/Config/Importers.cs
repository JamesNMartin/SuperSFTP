using System.Globalization;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using Microsoft.Win32;
using SuperSFTP.Core.Files;

namespace SuperSFTP.Core.Config;

/// <summary>Takes over sites from other programs.</summary>
public static class Importers
{
    private const string PuttyKey = @"Software\SimonTatham\PuTTY\Sessions", WinScpKey = @"Software\Martin Prikryl\WinSCP 2\Sessions";

    public static string FileZillaDefaultFile { get; } = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "FileZilla", "sitemanager.xml");
    public static string OpenSshDefaultFile { get; } = Path.Combine(Home, ".ssh", "config");
    private static string Home => Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    // ---- WinSCP and PuTTY keep names and values, WinSCP in the registry or in an INI file ----

    public static List<SessionData> FromWinScpRegistry() => FromRegistry(WinScpKey, ReadWinScp);

    public static List<SessionData> FromPutty() => FromRegistry(PuttyKey, ReadPutty);

    private static List<SessionData> FromRegistry(string path, Func<string, Dictionary<string, string>, SessionData?> read)
    {
        var result = new List<SessionData>();
        using var root = Registry.CurrentUser.OpenSubKey(path);
        foreach (var name in root?.GetSubKeyNames() ?? [])
        {
            using var key = root!.OpenSubKey(name);
            if (key == null) continue;
            var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var value in key.GetValueNames()) values[value] = Convert.ToString(key.GetValue(value), CultureInfo.InvariantCulture) ?? "";
            if (read(Unescape(name), values) is { } site) result.Add(site);
        }
        return result;
    }

    public static List<SessionData> FromWinScpIni(string file)
    {
        const string prefix = @"Sessions\";
        var result = new List<SessionData>();
        string? section = null;
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in File.ReadLines(file).Append("[]"))
        {
            var line = raw.Trim();
            if (line.StartsWith('[') && line.EndsWith(']'))
            {
                if (section?.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) == true && ReadWinScp(Unescape(section[prefix.Length..]), values) is { } site) result.Add(site);
                section = line[1..^1];
                values.Clear();
            }
            else if (line.IndexOf('=') is > 0 and var equals && line[0] != ';') values[line[..equals]] = line[(equals + 1)..];
        }
        return result;
    }

    private static SessionData? ReadWinScp(string name, Dictionary<string, string> values)
    {
        // Workspaces are lists of tabs, not sites.
        if (name == "Default Settings" || values.GetValueOrDefault("IsWorkspace") == "1" || values.GetValueOrDefault("HostName", "").Length == 0) return null;
        var site = new SessionData { Name = name };
        foreach (var (key, value) in values) if (!SessionData.IsSecret(key)) site.TrySetRaw(key, Unescape(value));
        if (!values.ContainsKey(nameof(SessionData.PortNumber))) site.PortNumber = site.DefaultPort;

        // WinSCP does not document how it hides passwords. Only WinScpPassword knows about it.
        string Password(string key, string salt) => values.TryGetValue(key, out var hidden) ? WinScpPassword.Decode(hidden, salt) : "";
        site.Password = Password("Password", site.UserName + site.HostName);
        site.TunnelPassword = Password("TunnelPassword", site.TunnelUserName + site.TunnelHostName) is { Length: > 0 } tunnel ? tunnel : site.TunnelPassword;
        site.ProxyPassword = Password("ProxyPasswordEnc", site.ProxyUsername + site.ProxyHost);
        site.EncryptKey = Password("EncryptKey", site.UserName + site.HostName) is { Length: > 0 } encryption ? encryption : site.EncryptKey;
        site.Passphrase = Password("Passphrase", "");
        return site;
    }

    private static readonly string[] PuttySettings =
    [
        "HostName", "PortNumber", "UserName", "PublicKeyFile", "DetachedCertificate", "Compression", "TryAgent", "AgentFwd", "AuthKI", "AuthGSSAPI", "AddressFamily",
        "ProxyMethod", "ProxyHost", "ProxyPort", "ProxyUsername", "ProxyPassword", "ProxyTelnetCommand", "ProxyLocalhost", "BugOldGex2", "BugFilterKexinit", "BugDropStart", "BugIgnore2",
    ];

    private static SessionData? ReadPutty(string name, Dictionary<string, string> values)
    {
        if (name == "Default Settings" || values.GetValueOrDefault("HostName", "").Length == 0 || values.GetValueOrDefault("Protocol", "ssh") != "ssh") return null;
        var site = new SessionData { Name = name.Replace('/', '-') };
        foreach (var key in PuttySettings) if (values.TryGetValue(key, out var value)) site.TrySetRaw(key, value);
        // PuTTY has one command for both kinds of proxy.
        if (site.ProxyMethod == ProxyKind.Command) (site.ProxyLocalCommand, site.ProxyTelnetCommand) = (site.ProxyTelnetCommand, new SessionData().ProxyTelnetCommand);
        if (site.HostName.LastIndexOf('@') is > 0 and var at) (site.UserName, site.HostName) = (site.HostName[..at], site.HostName[(at + 1)..]);
        int Number(string key) => int.TryParse(values.GetValueOrDefault(key), NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : 0;
        if (Number("PingInterval") * 60 + Number("PingIntervalSecs") is > 0 and var seconds) (site.PingType, site.PingInterval) = (PingKind.NullPacket, seconds);
        return site;
    }

    /// <summary>Both programs write special characters as %XX. WinSCP puts a byte order mark before texts in UTF-8.</summary>
    private static string Unescape(string text)
    {
        if (!text.Contains('%')) return text;
        var bytes = new List<byte>();
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] == '%' && i + 2 < text.Length && byte.TryParse(text.AsSpan(i + 1, 2), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var code)) { bytes.Add(code); i += 2; }
            else if (char.IsHighSurrogate(text[i]) && i + 1 < text.Length) bytes.AddRange(Encoding.UTF8.GetBytes(text.Substring(i++, 2)));
            else bytes.AddRange(Encoding.UTF8.GetBytes(text[i].ToString()));
        }
        return Encoding.UTF8.GetString([.. bytes]).TrimStart('\uFEFF');
    }

    // ---- FileZilla ----

    public static List<SessionData> FromFileZilla(string file)
    {
        using var reader = XmlReader.Create(file, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
        var result = new List<SessionData>();
        if (XDocument.Load(reader).Root?.Element("Servers") is { } servers) Walk(servers, "");
        return result;

        void Walk(XElement parent, string folder)
        {
            foreach (var element in parent.Elements())
            {
                // The name of a folder is the text beside its elements.
                if (element.Name == "Folder") Walk(element, folder + Clean(string.Concat(element.Nodes().OfType<XText>().Select(t => t.Value))) + "/");
                else if (element.Name == "Server" && ReadFileZilla(element, folder) is { } site) result.Add(site);
            }
        }
    }

    private static string Clean(string name) => name.Trim().Replace('/', '-');

    private static SessionData? ReadFileZilla(XElement server, string folder)
    {
        string Text(string name) => server.Element(name)?.Value.Trim() ?? "";
        (FileProtocol, TlsMode)? kind = Text("Protocol") switch
        {
            // "0" also uses TLS when the server offers it, for which there is no setting here.
            "" or "0" or "6" => (FileProtocol.Ftp, TlsMode.None),
            "1" => (FileProtocol.Sftp, TlsMode.None),
            "3" => (FileProtocol.Ftp, TlsMode.Implicit),
            "4" => (FileProtocol.Ftp, TlsMode.ExplicitTls),
            "7" => (FileProtocol.S3, TlsMode.Implicit),
            "9" => (FileProtocol.WebDav, TlsMode.Implicit),
            _ => null, // cloud services
        };
        if (kind is not var (protocol, tls) || Text("Host").Length == 0) return null;
        var name = Clean(Text("Name"));
        var site = new SessionData
        {
            Name = folder + (name.Length > 0 ? name : Clean(Text("Host"))), FSProtocol = protocol, Ftps = tls, HostName = Text("Host"), UserName = Text("User"),
            PublicKeyFile = Text("Keyfile"), LocalDirectory = Text("LocalDir"), RemoteDirectory = ReadFileZillaPath(Text("RemoteDir")), Note = Text("Comments"),
            FtpPasvMode = Text("PasvMode") != "MODE_ACTIVE", SynchronizeBrowsing = Text("SyncBrowsing") == "1",
        };
        site.PortNumber = int.TryParse(Text("Port"), NumberStyles.None, CultureInfo.InvariantCulture, out var port) && port is > 0 and <= 65535 ? port : site.DefaultPort;
        if (server.Element("Pass") is { } pass)
        {
            site.Password = (string?)pass.Attribute("encoding") switch
            {
                null => pass.Value,
                "base64" => FromBase64(pass.Value),
                _ => "", // encrypted with a master password
            };
        }
        return site;
    }

    private static string FromBase64(string text)
    {
        try { return Encoding.UTF8.GetString(Convert.FromBase64String(text)); }
        catch (FormatException) { return ""; }
    }

    /// <summary>"1 0 4 home 3 www" is /home/www: the kind of server, the length of a prefix, then each name after its length.</summary>
    private static string ReadFileZillaPath(string text)
    {
        var at = 0;
        int? Number()
        {
            var end = text.IndexOf(' ', at);
            if (end < 0) end = text.Length;
            var valid = int.TryParse(text.AsSpan(at, end - at), NumberStyles.None, CultureInfo.InvariantCulture, out var number);
            at = Math.Min(end + 1, text.Length);
            return valid ? number : null;
        }
        if (text.Length == 0 || Number() == null || Number() is not { } prefix) return "";
        if (prefix > 0) at = Math.Min(at + prefix + 1, text.Length);
        var path = new StringBuilder();
        while (at < text.Length)
        {
            if (Number() is not { } length || length > text.Length - at) return "";
            path.Append('/').Append(text, at, length);
            at = Math.Min(at + length + 1, text.Length);
        }
        return path.Length == 0 ? "/" : path.ToString();
    }

    // ---- OpenSSH: man ssh_config ----

    private sealed record Block(string[] Patterns, List<(string Name, string[] Values)> Options)
    {
        /// <summary>One pattern has to fit, and none with "!" may.</summary>
        public bool Fits(string host) => Patterns.Any(p => p[0] != '!' && Same(p, host)) && !Patterns.Any(p => p[0] == '!' && Same(p[1..], host));
        private static bool Same(string pattern, string host) => new Wildcard(pattern.Replace("[", "[[]")).Matches(host);
    }

    public static List<SessionData> FromOpenSshConfig(string file)
    {
        var blocks = new List<Block> { new(["*"], []) };
        foreach (var line in File.ReadLines(file))
        {
            var words = SplitWords(line);
            if (words.Count < 2) continue;
            var (name, values) = (words[0].ToLowerInvariant(), words.Skip(1).ToArray());
            if (name == "host") blocks.Add(new(values, []));
            // Other conditions of "Match" depend on the moment of the connection.
            else if (name == "match") blocks.Add(new(values is [var all] && all.Equals("all", StringComparison.OrdinalIgnoreCase) ? ["*"] : ["!*"], []));
            else blocks[^1].Options.Add((name, values));
        }
        var hosts = blocks.Skip(1).SelectMany(b => b.Patterns).Where(p => p.IndexOfAny(['*', '?', '!']) < 0).Distinct(StringComparer.OrdinalIgnoreCase);
        return [.. hosts.Select(host => ReadOpenSsh(host, blocks))];
    }

    /// <summary>Words, with quotes around those that have spaces. The first may have "=" after it, and "#" begins a comment.</summary>
    private static List<string> SplitWords(string line)
    {
        var words = new List<string>();
        for (var i = 0; i < line.Length;)
        {
            if (char.IsWhiteSpace(line[i]) || (line[i] == '=' && words.Count == 1)) { i++; continue; }
            if (line[i] == '#') break;
            int end;
            if (line[i] == '"')
            {
                end = line.IndexOf('"', i + 1);
                if (end < 0) end = line.Length;
                words.Add(line[(i + 1)..end]);
                i = end + 1;
                continue;
            }
            end = i;
            while (end < line.Length && !char.IsWhiteSpace(line[end]) && !(line[end] == '=' && words.Count == 0)) end++;
            words.Add(line[i..end]);
            i = end;
        }
        words.RemoveAll(w => w.Length == 0);
        return words;
    }

    private static SessionData ReadOpenSsh(string host, List<Block> blocks)
    {
        // The first value that is found counts.
        string Option(string of, string name) => blocks.Where(b => b.Fits(of)).SelectMany(b => b.Options).FirstOrDefault(o => o.Name == name).Values?[0] ?? "";
        int? Number(string of, string name) => int.TryParse(Option(of, name), NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : null;
        bool Yes(string name) => Option(host, name).Equals("yes", StringComparison.OrdinalIgnoreCase);
        string Address(string of) => Option(of, "hostname") is { Length: > 0 } name ? name.Replace("%h", of) : of;
        string File(string of, string name)
        {
            var path = Option(of, name);
            if (path.Length == 0 || path.Equals("none", StringComparison.OrdinalIgnoreCase)) return "";
            path = path.Replace("%d", Home).Replace("%h", Address(of));
            if (path.StartsWith("~/", StringComparison.Ordinal)) path = Path.Combine(Home, path[2..]);
            return path.Replace('/', Path.DirectorySeparatorChar);
        }

        var site = new SessionData
        {
            Name = host.Replace('/', '-'), HostName = Address(host), PortNumber = Number(host, "port") ?? 22, UserName = Option(host, "user"),
            PublicKeyFile = File(host, "identityfile"), DetachedCertificate = File(host, "certificatefile"), Compression = Yes("compression"), AgentFwd = Yes("forwardagent"),
            AddressFamily = Option(host, "addressfamily").ToLowerInvariant() switch { "inet" => IpFamily.IPv4, "inet6" => IpFamily.IPv6, _ => IpFamily.Auto },
        };
        if (Number(host, "connecttimeout") is > 0 and var timeout) site.Timeout = timeout;
        if (Number(host, "serveraliveinterval") is > 0 and var interval) (site.PingType, site.PingInterval) = (PingKind.NullPacket, interval);

        var jump = Option(host, "proxyjump");
        if (jump.Length == 0 || jump.Equals("none", StringComparison.OrdinalIgnoreCase)) return site;
        // Only one computer can stand between here. Of several, the first one can be reached from here.
        jump = jump.Split(',')[0].Trim();
        try
        {
            var through = SessionUrl.Parse(jump.Contains("://") ? jump : "ssh://" + jump).Session;
            var name = through.HostName;
            site.Tunnel = true;
            // It can have a block of its own.
            site.TunnelHostName = Address(name);
            site.TunnelPortNumber = through.PortNumber != 22 ? through.PortNumber : Number(name, "port") ?? 22;
            site.TunnelUserName = through.UserName.Length > 0 ? through.UserName : Option(name, "user");
            site.TunnelPublicKeyFile = File(name, "identityfile");
        }
        catch (FormatException) { } // not an address: without the tunnel
        return site;
    }
}
