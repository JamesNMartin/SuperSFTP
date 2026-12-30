using System.Globalization;

namespace SuperSFTP.Core.Config;

/// <summary>
/// Reads and writes addresses such as <c>sftp://user:password;fingerprint=…;x-name=value@host:port/directory/file</c>.
/// </summary>
public static class SessionUrl
{
    /// <param name="FileName">What stands after the last slash: a file to transfer, or empty.</param>
    /// <param name="FromSite">Whether the text began with the name of a stored site.</param>
    public sealed record Result(SessionData Session, string FileName, bool FromSite);

    private static readonly Dictionary<string, (FileProtocol Protocol, TlsMode Tls)> Schemes = new(StringComparer.OrdinalIgnoreCase)
    {
        ["sftp"] = (FileProtocol.Sftp, TlsMode.None),
        ["ssh"] = (FileProtocol.Sftp, TlsMode.None),
        ["scp"] = (FileProtocol.Scp, TlsMode.None),
        ["ftp"] = (FileProtocol.Ftp, TlsMode.None),
        ["ftps"] = (FileProtocol.Ftp, TlsMode.Implicit),
        ["ftpes"] = (FileProtocol.Ftp, TlsMode.ExplicitTls),
        ["dav"] = (FileProtocol.WebDav, TlsMode.None),
        ["davs"] = (FileProtocol.WebDav, TlsMode.Implicit),
        ["http"] = (FileProtocol.WebDav, TlsMode.None),
        ["https"] = (FileProtocol.WebDav, TlsMode.Implicit),
        ["s3"] = (FileProtocol.S3, TlsMode.Implicit),
        ["s3plain"] = (FileProtocol.S3, TlsMode.None),
    };

    /// <summary>What the program can open for other programs. Web addresses stay with the browser.</summary>
    public static IReadOnlyList<string> LinkSchemes { get; } = ["sftp", "ssh", "scp", "ftp", "ftps", "ftpes", "dav", "davs", "s3", "s3plain"];

    private static readonly string[] S3Hosts = ["s3.amazonaws.com", "digitaloceanspaces.com", "storage.googleapis.com", "r2.cloudflarestorage.com"];

    /// <param name="sites">Stored sites, whose names can stand in the place of an address: <c>folder/site/directory/</c>.</param>
    /// <param name="untrusted">For links from other programs: leaves out settings and fingerprints, which could run commands or make a false server look right.</param>
    /// <exception cref="FormatException">The text has no host, or a port that is none.</exception>
    public static Result Parse(string text, IEnumerable<SessionData>? sites = null, bool untrusted = false)
    {
        text = text.Trim();
        var (scheme, rest) = SplitScheme(text);
        if (scheme == null && FindSite(text, sites ?? []) is { } found) return found;

        var data = new SessionData();
        if (scheme != null) (data.FSProtocol, data.Ftps) = Schemes[scheme];
        var slash = rest.IndexOf('/');
        var (server, path) = slash < 0 ? (rest, "") : (rest[..slash], rest[slash..]);
        // A user name may have an unescaped "@".
        var at = server.LastIndexOf('@');
        if (at >= 0) ReadLogin(server[..at], data, untrusted);
        var port = ReadHost(server[(at + 1)..], data);
        if (data.HostName.Length == 0) throw new FormatException(L.T("No host name was specified."));
        // Other programs get the host and the user on their command line, and protocols send them in lines of their own.
        if (data.HostName.StartsWith('-') || data.HostName.Any(c => char.IsControl(c) || char.IsWhiteSpace(c) || "\"'`<>|&^;$!()\\".Contains(c)) || data.UserName.Any(char.IsControl) || data.Password.Any(char.IsControl))
            throw new FormatException(L.T("The address has characters that are not allowed in a host name or a login."));
        if (scheme is "http" or "https" && IsS3(data.HostName)) data.FSProtocol = FileProtocol.S3;
        data.PortNumber = port ?? data.DefaultPort;
        return new(data, ReadPath(path, data), false);
    }

    /// <summary>The scheme is null when there is none. "sftp:host" is accepted, too, because browsers leave its semicolons alone.</summary>
    private static (string? Scheme, string Remainder) SplitScheme(string text)
    {
        var colon = text.IndexOf(':');
        if (colon < 1) return (null, text);
        var scheme = text[..colon].ToLowerInvariant();
        const string prefix = "supersftp-";
        if (scheme.StartsWith(prefix, StringComparison.Ordinal)) scheme = scheme[prefix.Length..];
        var rest = text[(colon + 1)..];
        var slashes = rest.StartsWith("//", StringComparison.Ordinal);
        if (Schemes.ContainsKey(scheme))
        {
            // "ftp:2121" is a host with a port.
            var port = rest.Split('/')[0];
            return slashes ? (scheme, rest[2..]) : port.Length == 0 || port.All(char.IsAsciiDigit) ? (null, text) : (scheme, rest);
        }
        if (slashes && scheme.All(c => char.IsAsciiLetterOrDigit(c) || c is '+' or '-' or '.')) throw new FormatException(L.F($"The protocol '{scheme}' is not supported."));
        return (null, text);
    }

    private static Result? FindSite(string text, IEnumerable<SessionData> sites)
    {
        // The longest name wins, so that a site in a folder comes before one with the name of the folder.
        var site = sites.Where(s => s.Name.Length > 0 && text.StartsWith(s.Name, StringComparison.OrdinalIgnoreCase) && (text.Length == s.Name.Length || text[s.Name.Length] == '/'))
            .MaxBy(s => s.Name.Length);
        if (site == null) return null;
        var data = site.Clone();
        return new(data, ReadPath(text[site.Name.Length..], data), true);
    }

    private static void ReadLogin(string text, SessionData data, bool untrusted)
    {
        var parts = text.Split(';');
        var colon = parts[0].IndexOf(':');
        data.UserName = Decode(colon < 0 ? parts[0] : parts[0][..colon]);
        if (colon >= 0) data.Password = Decode(parts[0][(colon + 1)..]);
        if (untrusted) return;
        foreach (var part in parts.Skip(1))
        {
            var equals = part.IndexOf('=');
            if (equals < 0) continue;
            var (name, value) = (Decode(part[..equals]), Decode(part[(equals + 1)..]));
            if (name.Equals("fingerprint", StringComparison.OrdinalIgnoreCase)) data.SshHostKey = value;
            // Settings that are not known here do not keep anybody from connecting.
            else if (name.StartsWith("x-", StringComparison.OrdinalIgnoreCase)) data.TrySetRaw(name[2..], value);
        }
    }

    private static int? ReadHost(string text, SessionData data)
    {
        var end = text.StartsWith('[') ? text.IndexOf(']') : -1;
        var colon = text.IndexOf(':', end + 1);
        data.HostName = end > 0 ? text[1..end] : Decode(colon < 0 ? text : text[..colon]);
        if (colon < 0 || colon == text.Length - 1) return null;
        return int.TryParse(text.AsSpan(colon + 1), NumberStyles.None, CultureInfo.InvariantCulture, out var port) && port is > 0 and <= 65535
            ? port : throw new FormatException(L.F($"'{text[(colon + 1)..]}' is not a valid port number."));
    }

    /// <summary>Sets the directory and returns the file name after it. "/" alone leaves the directory to the server or the site.</summary>
    private static string ReadPath(string path, SessionData data)
    {
        if (path.Length <= 1) return "";
        // Decoded first, so that no file name can have a slash in it and lead out of the local directory.
        path = Decode(path);
        var cut = path.LastIndexOf('/') + 1;
        data.RemoteDirectory = path[..cut];
        return path[cut..];
    }

    private static bool IsS3(string host)
    {
        host = host.ToLowerInvariant();
        return S3Hosts.Any(h => host == h || host.EndsWith("." + h, StringComparison.Ordinal))
            || (host.EndsWith(".oraclecloud.com", StringComparison.Ordinal) && ("." + host).Contains(".compat.objectstorage.", StringComparison.Ordinal));
    }

    private static string Decode(string text) => Uri.UnescapeDataString(text);

    public static string GetScheme(SessionData s) => s.FSProtocol switch
    {
        FileProtocol.Scp => "scp",
        FileProtocol.Ftp => s.Ftps switch { TlsMode.None => "ftp", TlsMode.Implicit => "ftps", _ => "ftpes" },
        FileProtocol.WebDav => s.Ftps == TlsMode.None ? "dav" : "davs",
        FileProtocol.S3 => s.Ftps == TlsMode.None ? "s3plain" : "s3",
        _ => "sftp",
    };

    /// <summary>What the other parts of an address say, or what is about this computer and not about the server.</summary>
    private static readonly HashSet<string> NotInSettings =
    [
        nameof(SessionData.FSProtocol), nameof(SessionData.Ftps), nameof(SessionData.HostName), nameof(SessionData.PortNumber), nameof(SessionData.UserName),
        nameof(SessionData.SshHostKey), nameof(SessionData.RemoteDirectory), nameof(SessionData.LocalDirectory), nameof(SessionData.Note), nameof(SessionData.Color),
    ];

    /// <param name="rawSettings">Adds the other settings, but no passwords.</param>
    /// <param name="path">The path after the host; without one it is "/".</param>
    public static string Format(SessionData s, bool password = false, bool hostKey = false, bool rawSettings = false, string? path = null)
    {
        var login = Uri.EscapeDataString(s.UserName);
        if (password && s.UserName.Length > 0 && s.Password.Length > 0) login += ":" + Uri.EscapeDataString(s.Password);
        if (hostKey && s.SshHostKey.Length > 0) login += ";fingerprint=" + FormatFingerprint(s.SshHostKey);
        if (rawSettings)
            foreach (var (name, value) in s.GetRawSettings())
                if (!NotInSettings.Contains(name)) login += $";x-{name.ToLowerInvariant()}={Uri.EscapeDataString(value)}";
        var host = s.HostName.Contains(':') ? $"[{s.HostName}]" : s.HostName;
        var port = s.PortNumber == s.DefaultPort ? "" : string.Create(CultureInfo.InvariantCulture, $":{s.PortNumber}");
        var place = string.Join('/', (path ?? "").Split('/').Select(Uri.EscapeDataString)).TrimStart('/');
        return $"{GetScheme(s)}://{login}{(login.Length > 0 ? "@" : "")}{host}{port}/{place}";
    }

    /// <summary>Makes "ssh-rsa-ab-c_d" of "ssh-rsa 2048 SHA256:ab+c/d=": without the length, and with characters that need no escaping.</summary>
    private static string FormatFingerprint(string hostKeys)
    {
        var parts = hostKeys.Split('\n')[0].Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
        if (parts.Count == 0) return "";
        if (parts.Count == 3) parts.RemoveAt(1);
        var print = parts[^1];
        foreach (var prefix in (string[])["SHA256:", "MD5:"]) if (print.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) print = print[prefix.Length..];
        // Pairs of digits, as MD5 and certificates have them, stand alone.
        if (print.Contains(':')) return Uri.EscapeDataString(print);
        parts[^1] = print.TrimEnd('=').Replace('+', '-').Replace('/', '_');
        return Uri.EscapeDataString(string.Join('-', parts));
    }
}
