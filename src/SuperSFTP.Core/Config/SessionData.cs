using System.Net;
using System.Reflection;
using System.Text.Json.Serialization;

namespace SuperSFTP.Core.Config;

// The numbers of these types are in the stored sites and in scripts. They must stay.

public enum FileProtocol { Scp = 0, Sftp = 1, SftpOnly = 2, Ftp = 5, WebDav = 6, S3 = 7 }

/// <summary>For WebDAV and S3, anything but <see cref="None"/> means HTTPS.</summary>
public enum TlsMode { None = 0, Implicit = 1, ExplicitSsl = 2, ExplicitTls = 3 }

public enum ProxyKind { None = 0, Socks4 = 1, Socks5 = 2, Http = 3, Telnet = 4, Command = 5 }

public enum IpFamily { Auto = 0, IPv4 = 1, IPv6 = 2 }

public enum PingKind { Off = 0, NullPacket = 1, DummyCommand = 2 }

public enum AutoSwitch { On = 0, Off = 1, Auto = 2 }

/// <summary>Whether to work around a mistake of the server. PuTTY counts these differently from <see cref="AutoSwitch"/>.</summary>
public enum Workaround { Auto = 0, Off = 1, On = 2 }

/// <summary>Marks what is encrypted when it is stored, and left out unless it is asked for.</summary>
[AttributeUsage(AttributeTargets.Property)]
internal sealed class SecretAttribute : Attribute;

/// <summary>
/// A site: where to connect, and how. The properties have the names that scripts and session addresses use for them, which are
/// those of https://winscp.net/eng/docs/rawsettings, so that they can be set by name.
/// </summary>
/// <remarks>Stored sites leave out what has its default value. Another default would therefore change the sites that people have.</remarks>
public sealed class SessionData
{
    // The site
    /// <summary>With the folders that it is in: <c>Work/Web server</c>.</summary>
    public string Name { get; set; } = "";
    public string Note { get; set; } = "";
    public int Color { get; set; }

    // The server
    public FileProtocol FSProtocol { get; set; } = FileProtocol.Sftp;
    public TlsMode Ftps { get; set; }
    public string HostName { get; set; } = "";
    public int PortNumber { get; set; } = 22;
    public string UserName { get; set; } = "";
    [Secret] public string Password { get; set; } = "";
    /// <summary>What to change the password to when connecting. Never stored.</summary>
    [Secret, JsonIgnore] public string NewPassword { get; set; } = "";
    /// <summary>Fingerprints of host keys or certificates to accept, one in each line.</summary>
    public string SshHostKey { get; set; } = "";

    // The connection
    /// <summary>In seconds, like the intervals.</summary>
    public int Timeout { get; set; } = 15;
    public PingKind PingType { get; set; }
    public int PingInterval { get; set; } = 30;
    public int FtpPingType { get; set; } = 2;
    public int FtpPingInterval { get; set; } = 30;
    public IpFamily AddressFamily { get; set; }

    // Proxy
    public ProxyKind ProxyMethod { get; set; }
    public string ProxyHost { get; set; } = "";
    public int ProxyPort { get; set; } = 80;
    public string ProxyUsername { get; set; } = "";
    [Secret] public string ProxyPassword { get; set; } = "";
    public string ProxyTelnetCommand { get; set; } = @"connect %host %port\n";
    public string ProxyLocalCommand { get; set; } = "";
    /// <summary>Also uses the proxy for servers on this computer.</summary>
    public bool ProxyLocalhost { get; set; }

    // Tunnel
    public bool Tunnel { get; set; }
    public string TunnelHostName { get; set; } = "";
    public int TunnelPortNumber { get; set; } = 22;
    public string TunnelUserName { get; set; } = "";
    [Secret] public string TunnelPassword { get; set; } = "";
    public string TunnelPublicKeyFile { get; set; } = "";
    [Secret] public string TunnelPassphrase { get; set; } = "";
    public string TunnelHostKey { get; set; } = "";
    /// <summary>0 takes any free port.</summary>
    public int TunnelLocalPortNumber { get; set; }

    // SSH
    public bool Compression { get; set; }
    /// <summary>Best first. What stands after WARN is not used.</summary>
    public string Cipher { get; set; } = "aes,chacha20,aesgcm,WARN,3des";
    public string KEX { get; set; } = "";
    public Workaround BugOldGex2 { get; set; }
    public Workaround BugFilterKexinit { get; set; }
    public Workaround BugDropStart { get; set; }
    public Workaround BugIgnore2 { get; set; }

    // Login
    public bool TryAgent { get; set; } = true;
    public bool AgentFwd { get; set; }
    public string PublicKeyFile { get; set; } = "";
    public string DetachedCertificate { get; set; } = "";
    [Secret] public string Passphrase { get; set; } = "";
    public bool AuthKI { get; set; } = true;
    /// <summary>Answers the first question of the server with the password.</summary>
    public bool AuthKIPassword { get; set; } = true;
    public bool AuthGSSAPI { get; set; } = true;
    public bool GSSAPIFwdTGT { get; set; }

    // Directories
    public string LocalDirectory { get; set; } = "";
    public string RemoteDirectory { get; set; } = "";
    /// <summary>For a tab with two directories of this computer: the second one.</summary>
    public string OtherLocalDirectory { get; set; } = "";
    public bool SynchronizeBrowsing { get; set; }
    /// <summary>Remembers the last directories.</summary>
    public bool UpdateDirectories { get; set; } = true;
    public bool CacheDirectories { get; set; } = true;
    public bool ResolveSymlinks { get; set; } = true;
    public bool FollowDirectorySymlinks { get; set; }
    public bool DeleteToRecycleBin { get; set; }
    public bool OverwrittenToRecycleBin { get; set; }
    public string RecycleBinPath { get; set; } = "";

    // The server's ways
    /// <summary>0 for LF and 1 for CR LF.</summary>
    public int EOLType { get; set; }
    /// <summary>On when names are not in UTF-8.</summary>
    public AutoSwitch Utf { get; set; } = AutoSwitch.Auto;
    /// <summary>In hours, added to the times that the server says.</summary>
    public double TimeDifference { get; set; }
    /// <summary>Encrypts files with this key before they are sent.</summary>
    [Secret] public string EncryptKey { get; set; } = "";

    // SFTP and SCP
    public string SftpServer { get; set; } = "";
    public bool UsePosixRename { get; set; }
    public string Shell { get; set; } = "";
    public string ListingCommand { get; set; } = "ls -la";
    public bool ClearAliases { get; set; } = true;
    public bool UnsetNationalVars { get; set; } = true;
    public bool IgnoreLsWarnings { get; set; } = true;
    public AutoSwitch SCPLsFullTime { get; set; } = AutoSwitch.Auto;
    public AutoSwitch LookupUserGroups2 { get; set; } = AutoSwitch.Auto;

    // FTP
    public bool FtpPasvMode { get; set; } = true;
    public AutoSwitch FtpForcePasvIp2 { get; set; } = AutoSwitch.Auto;
    public AutoSwitch FtpUseMlsd { get; set; } = AutoSwitch.Auto;
    public AutoSwitch FtpListAll { get; set; } = AutoSwitch.Auto;
    public AutoSwitch FtpHost { get; set; } = AutoSwitch.Auto;
    public string FtpAccount { get; set; } = "";
    /// <summary>One in each line.</summary>
    public string PostLoginCommands { get; set; } = "";

    // TLS
    /// <summary>10 is TLS 1.0, 13 is TLS 1.3.</summary>
    public int MinTlsVersion { get; set; } = 12;
    public int MaxTlsVersion { get; set; } = 13;
    public string TlsCertificateFile { get; set; } = "";

    // S3 and WebDAV
    public string S3DefaultRegion { get; set; } = "";
    [Secret] public string S3SessionToken { get; set; } = "";
    public string S3RoleArn { get; set; } = "";
    public string S3RoleSessionName { get; set; } = "";
    public string S3Profile { get; set; } = "";
    /// <summary>0 puts the bucket into the host name and 1 into the path.</summary>
    public int S3UrlStyle { get; set; }
    public bool S3CredentialsEnv { get; set; }
    public bool S3RequesterPays { get; set; }
    public bool WebDavLiberalEscaping { get; set; }
    public bool WebDavCrossDomainRedirects { get; set; }

    /// <summary>The name without folders.</summary>
    [JsonIgnore] public string SiteName => Name[(Name.LastIndexOf('/') + 1)..];
    [JsonIgnore] public string Folder => Name.LastIndexOf('/') is > 0 and var end ? Name[..end] : "";
    [JsonIgnore] public string DisplayName => Name.Length > 0 ? SiteName : UserName.Length > 0 ? $"{UserName}@{HostName}" : HostName;
    [JsonIgnore] public bool IsSsh => FSProtocol is FileProtocol.Scp or FileProtocol.Sftp or FileProtocol.SftpOnly;
    /// <summary>A tab without a server.</summary>
    [JsonIgnore] public bool IsLocal => HostName.Length == 0 && OtherLocalDirectory.Length > 0;
    [JsonIgnore] public bool CanConnect => HostName.Length > 0;
    [JsonIgnore] public int DefaultPort => GetDefaultPort(FSProtocol, Ftps);

    public static int GetDefaultPort(FileProtocol protocol, TlsMode tls) => protocol switch
    {
        FileProtocol.Ftp => tls == TlsMode.Implicit ? 990 : 21,
        FileProtocol.WebDav or FileProtocol.S3 => tls == TlsMode.None ? 80 : 443,
        _ => 22,
    };

    /// <summary>The proxy to use for a host.</summary>
    public ProxyKind ProxyFor(string host)
    {
        var here = host.Equals("localhost", StringComparison.OrdinalIgnoreCase) || (IPAddress.TryParse(host, out var address) && IPAddress.IsLoopback(address));
        return here && !ProxyLocalhost ? ProxyKind.None : ProxyMethod;
    }

    public SessionData Clone() => (SessionData)MemberwiseClone();

    private static readonly PropertyInfo[] Settings = [.. typeof(SessionData).GetProperties().Where(p => p.CanWrite)];
    private static readonly Dictionary<string, PropertyInfo> ByName = Settings.Where(p => p.Name != nameof(Name)).ToDictionary(p => p.Name, StringComparer.OrdinalIgnoreCase);

    internal static IReadOnlyList<PropertyInfo> SecretProperties { get; } = [.. Settings.Where(p => p.IsDefined(typeof(SecretAttribute)))];
    internal static bool IsSecret(string name) => ByName.TryGetValue(name, out var property) && SecretProperties.Contains(property);

    /// <summary>Other names for settings, from WinSCP's documentation.</summary>
    private static readonly Dictionary<string, string> OtherNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ["PingIntervalSecs"] = nameof(PingInterval),
        ["EncryptKeyPlain"] = nameof(EncryptKey),
        ["TunnelPasswordPlain"] = nameof(TunnelPassword),
    };

    /// <summary>
    /// Workarounds that PuTTY and WinSCP know and that need nothing here, since the SSH library does not do what they avoid.
    /// Scripts may still set them.
    /// </summary>
    private static readonly HashSet<string> Needless = new(StringComparer.OrdinalIgnoreCase)
    {
        "BugIgnore1", "BugPlainPW1", "BugRSA1", "BugChanReq", "BugDeriveKey2", "BugHMAC2", "BugMaxPkt2", "BugPKSessID2", "BugRekey2", "BugRSAPad2", "BugWinAdj",
    };

    /// <summary>Changes one setting by its name. False, and nothing changed, when the name is not known or the value not valid.</summary>
    public bool TrySetRaw(string name, string value)
    {
        if (Needless.Contains(name)) return RawValue.Read(typeof(Workaround), value) != null;
        if (!ByName.TryGetValue(OtherNames.GetValueOrDefault(name, name), out var property)) return false;
        object? read;
        if (property.Name == nameof(TimeDifference) && RawValue.ReadDays(value) is { } days) read = Math.Round(days * 24, 6);
        else if (property.Name == nameof(ProxyMethod) && Array.FindIndex(ProxyNames, n => n.Equals(value.Trim(), StringComparison.OrdinalIgnoreCase)) is >= 0 and var kind) read = (ProxyKind)kind;
        // Its numbers are those of WinSCP, where 1 is UTF-8. The words mean UTF-8, too, but the property means the opposite.
        else if (property.Name == nameof(Utf) && !int.TryParse(value, out _) && RawValue.ReadSwitch(value) is { } utf8) read = utf8 ? AutoSwitch.Off : AutoSwitch.On;
        else read = RawValue.Read(property.PropertyType, value);
        if (read == null || (read is int port && property.Name.EndsWith("PortNumber", StringComparison.Ordinal) && port is < 0 or > 65535)) return false;
        property.SetValue(this, read);
        return true;
    }

    private static readonly string[] ProxyNames = ["None", "SOCKS4", "SOCKS5", "HTTP", "Telnet", "Cmd"];

    /// <summary>What differs from the defaults, for <see cref="TrySetRaw"/>.</summary>
    public IEnumerable<KeyValuePair<string, string>> GetRawSettings(bool includeSecrets = false)
    {
        var defaults = new SessionData();
        foreach (var property in ByName.Values)
        {
            if (!includeSecrets && SecretProperties.Contains(property)) continue;
            var value = property.GetValue(this);
            if (value != null && !value.Equals(property.GetValue(defaults))) yield return new(property.Name, RawValue.Write(value));
        }
    }
}
