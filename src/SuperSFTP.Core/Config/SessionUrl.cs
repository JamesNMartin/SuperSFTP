using System.Text;

namespace SuperSFTP.Core.Config;

/// <summary>Parses and builds session URLs such as <c>sftp://user:pass;fingerprint=…@host:22/path/</c>.</summary>
public static class SessionUrl
{
    private static readonly (string Scheme, FileProtocol Protocol, TlsMode Tls)[] Schemes =
    [
        ("sftp", FileProtocol.Sftp, TlsMode.None), ("ssh", FileProtocol.Sftp, TlsMode.None), ("scp", FileProtocol.Scp, TlsMode.None),
        ("ftp", FileProtocol.Ftp, TlsMode.None), ("ftps", FileProtocol.Ftp, TlsMode.Implicit), ("ftpes", FileProtocol.Ftp, TlsMode.ExplicitTls),
        ("dav", FileProtocol.WebDav, TlsMode.None), ("davs", FileProtocol.WebDav, TlsMode.Implicit),
        ("http", FileProtocol.WebDav, TlsMode.None), ("https", FileProtocol.WebDav, TlsMode.Implicit),
        ("s3", FileProtocol.S3, TlsMode.Implicit), ("s3plain", FileProtocol.S3, TlsMode.None),
    ];
    private static readonly string[] S3Hosts = ["amazonaws.com", "digitaloceanspaces.com", "storage.googleapis.com", "r2.cloudflarestorage.com"];

    /// <summary>The kinds of links that the program can open for other programs. Web addresses stay with the browser.</summary>
    public static IReadOnlyList<string> LinkSchemes { get; } = [.. Schemes.Select(s => s.Scheme).Where(s => s is not ("http" or "https"))];

    public sealed record Result(SessionData Session, string? FileName, bool FromSite);

    /// <summary>Resolves a site name, "site/path" or URL. When the path does not end in '/', its last part is the file name.</summary>
    /// <param name="untrusted">For a link from a web page or a document. Settings in it, some of which name programs to run, are ignored, and so is a host key that it claims to be right.</param>
    public static Result Parse(string text, IEnumerable<SessionData>? sites = null, bool untrusted = false)
    {
        text = text.Trim();
        var lower = text.ToLowerInvariant();
        foreach (var prefix in (string[])["winscp-", "supersftp-"])
            if (lower.StartsWith(prefix, StringComparison.Ordinal)) { text = text[prefix.Length..]; lower = lower[prefix.Length..]; }

        var scheme = Schemes.FirstOrDefault(s => lower.StartsWith(s.Scheme + ":", StringComparison.Ordinal) && lower.AsSpan(s.Scheme.Length + 1).StartsWith("//"));
        var hasProtocol = scheme.Scheme != null;
        if (!hasProtocol && sites != null)
        {
            var decoded = Uri.UnescapeDataString(text);
            var site = sites.Where(s => s.Name.Length > 0
                    && (decoded.Equals(s.Name, StringComparison.OrdinalIgnoreCase) || decoded.StartsWith(s.Name + "/", StringComparison.OrdinalIgnoreCase)))
                .MaxBy(s => s.Name.Length);
            if (site != null)
            {
                var clone = site.Clone();
                return new(clone, ApplyPath(clone, decoded[site.Name.Length..]), true);
            }
        }

        var data = new SessionData();
        if (hasProtocol) text = text[(scheme.Scheme!.Length + 3)..];
        var slash = text.IndexOf('/');
        var authority = slash < 0 ? text : text[..slash];
        var path = slash < 0 ? "" : text[slash..];
        var semicolon = path.IndexOf(';');
        if (semicolon >= 0) path = path[..semicolon];

        var at = authority.LastIndexOf('@');
        var host = authority[(at + 1)..];
        var explicitPort = false;
        if (host.StartsWith('[') && host.IndexOf(']') is > 0 and var close)
        {
            data.HostName = host[1..close];
            host = host[(close + 1)..].TrimStart(':');
        }
        else
        {
            var colon = host.IndexOf(':');
            data.HostName = Uri.UnescapeDataString(colon < 0 ? host : host[..colon]);
            host = colon < 0 ? "" : host[(colon + 1)..];
        }
        if (int.TryParse(host, out var port) && port is > 0 and <= 65535) { data.PortNumber = port; explicitPort = true; }

        if (hasProtocol)
        {
            data.FSProtocol = scheme.Protocol;
            data.Ftps = scheme.Tls;
            if (scheme.Protocol == FileProtocol.WebDav && S3Hosts.Any(h => data.HostName.EndsWith(h, StringComparison.OrdinalIgnoreCase)))
                data.FSProtocol = FileProtocol.S3;
            if (!explicitPort) data.PortNumber = data.DefaultPort;
        }

        if (at >= 0)
        {
            var parts = authority[..at].Split(';');
            foreach (var parameter in untrusted ? [] : parts.Skip(1))
            {
                var equals = parameter.IndexOf('=');
                if (equals < 0) continue;
                var key = Uri.UnescapeDataString(parameter[..equals]);
                var value = Uri.UnescapeDataString(parameter[(equals + 1)..]);
                if (key.Equals("fingerprint", StringComparison.OrdinalIgnoreCase)) data.SshHostKey = value;
                else if (key.StartsWith("x-", StringComparison.OrdinalIgnoreCase)) data.TrySetRaw(key[2..], value);
            }
            var colon = parts[0].IndexOf(':');
            data.UserName = Uri.UnescapeDataString(colon < 0 ? parts[0] : parts[0][..colon]);
            if (colon >= 0) data.Password = Uri.UnescapeDataString(parts[0][(colon + 1)..]);
        }
        if (data.HostName.Length == 0) throw new FormatException("No host name was specified.");
        return new(data, ApplyPath(data, Uri.UnescapeDataString(path)), false);
    }

    private static string? ApplyPath(SessionData data, string path)
    {
        if (path.Length <= 1) return null;
        if (path.EndsWith('/')) { data.RemoteDirectory = path; return null; }
        data.RemoteDirectory = Files.RemotePath.WithSlash(Files.RemotePath.GetDirectory(path));
        return Files.RemotePath.GetFileName(path);
    }

    public static string GetScheme(SessionData s) => s.FSProtocol switch
    {
        FileProtocol.Scp => "scp",
        FileProtocol.Ftp => s.Ftps switch { TlsMode.None => "ftp", TlsMode.Implicit => "ftps", _ => "ftpes" },
        FileProtocol.WebDav => s.Ftps == TlsMode.None ? "dav" : "davs",
        FileProtocol.S3 => s.Ftps == TlsMode.None ? "s3plain" : "s3",
        _ => "sftp",
    };

    public static string Format(SessionData s, bool password = false, bool hostKey = false, bool rawSettings = false, string? path = null)
    {
        var sb = new StringBuilder(GetScheme(s)).Append("://");
        if (s.UserName.Length > 0)
        {
            sb.Append(Uri.EscapeDataString(s.UserName));
            if (password && s.Password.Length > 0) sb.Append(':').Append(Uri.EscapeDataString(s.Password));
            if (hostKey && s.SshHostKey.Length > 0)
                sb.Append(";fingerprint=").Append(Uri.EscapeDataString(s.SshHostKey.Replace("SHA256:", "").Replace(' ', '-').Replace('+', '-').Replace('/', '_').TrimEnd('=')));
            if (rawSettings)
            {
                string[] inUrl = [nameof(s.HostName), nameof(s.PortNumber), nameof(s.UserName), nameof(s.FSProtocol), nameof(s.Ftps), nameof(s.SshHostKey), nameof(s.RemoteDirectory), nameof(s.LocalDirectory), nameof(s.Note), nameof(s.Color)];
                foreach (var (key, value) in s.GetRawSettings())
                    if (!inUrl.Contains(key)) sb.Append(";x-").Append(key.ToLowerInvariant()).Append('=').Append(Uri.EscapeDataString(value));
            }
            sb.Append('@');
        }
        sb.Append(s.HostName.Contains(':') ? $"[{s.HostName}]" : Uri.EscapeDataString(s.HostName));
        if (s.PortNumber != s.DefaultPort) sb.Append(':').Append(s.PortNumber);
        if (string.IsNullOrEmpty(path)) return sb.Append('/').ToString();
        if (!path.StartsWith('/')) sb.Append('/');
        return sb.Append(string.Join('/', path.Split('/').Select(Uri.EscapeDataString))).ToString();
    }
}
