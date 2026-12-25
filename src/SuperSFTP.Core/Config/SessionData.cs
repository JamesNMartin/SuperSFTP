using System.Globalization;
using System.Reflection;
using System.Text.Json.Serialization;

namespace SuperSFTP.Core.Config;

// Numeric values match WinSCP's INI format, so raw settings and imports need no translation.
public enum FileProtocol { Scp = 0, Sftp = 1, SftpOnly = 2, Ftp = 5, WebDav = 6, S3 = 7 }
public enum TlsMode { None = 0, Implicit = 1, ExplicitSsl = 2, ExplicitTls = 3 }
public enum ProxyKind { None = 0, Socks4 = 1, Socks5 = 2, Http = 3, Telnet = 4, Command = 5 }
public enum AutoSwitch { On = 0, Off = 1, Auto = 2 }
/// <summary>As PuTTY and WinSCP store the workarounds for servers; the numbers differ from those of <see cref="AutoSwitch"/>.</summary>
public enum Workaround { Auto = 0, Off = 1, On = 2 }
public enum IpFamily { Auto = 0, IPv4 = 1, IPv6 = 2 }
public enum PingKind { Off = 0, NullPacket = 1, DummyCommand = 2 }

/// <summary>Marks values that are encrypted at rest and left out of exports unless asked for.</summary>
[AttributeUsage(AttributeTargets.Property)]
public sealed class SecretAttribute : Attribute;

/// <summary>
/// Everything needed to open a session. Property names equal WinSCP's INI keys, which is what makes
/// <c>-rawsettings</c>, <c>x-name</c> URL parameters and WinSCP.ini import work by reflection.
/// </summary>
public sealed class SessionData
{
    /// <summary>Site name, with folders separated by '/'. Empty for ad-hoc sessions.</summary>
    public string Name { get; set; } = "";

    public FileProtocol FSProtocol { get; set; } = FileProtocol.Sftp;
    public string HostName { get; set; } = "";
    public int PortNumber { get; set; } = 22;
    public string UserName { get; set; } = "";
    [Secret] public string Password { get; set; } = "";
    public TlsMode Ftps { get; set; }
    /// <summary>Sent when the server demands a password change; never stored.</summary>
    [JsonIgnore, Secret] public string NewPassword { get; set; } = "";
    public string Note { get; set; } = "";
    /// <summary>0xRRGGBB, or 0 for none.</summary>
    public int Color { get; set; }

    // Connection
    public int Timeout { get; set; } = 15;
    public int PingInterval { get; set; } = 30;
    public PingKind PingType { get; set; }
    public IpFamily AddressFamily { get; set; }
    public ProxyKind ProxyMethod { get; set; }
    public string ProxyHost { get; set; } = "";
    public int ProxyPort { get; set; } = 80;
    public string ProxyUsername { get; set; } = "";
    [Secret] public string ProxyPassword { get; set; } = "";
    public string ProxyTelnetCommand { get; set; } = "connect %host %port\\n";
    public string ProxyLocalCommand { get; set; } = "";
    public bool ProxyLocalhost { get; set; }

    /// <summary>The proxy to use for a host: none for this computer, unless the session asks for it.</summary>
    public ProxyKind ProxyFor(string host) => !ProxyLocalhost && host is "127.0.0.1" or "localhost" or "::1" ? ProxyKind.None : ProxyMethod;

    // SSH
    public bool Compression { get; set; }
    public string Cipher { get; set; } = "aes,chacha20,aesgcm,WARN,3des";
    public string KEX { get; set; } = "";
    public string SshHostKey { get; set; } = "";
    public bool TryAgent { get; set; } = true;
    public bool AgentFwd { get; set; }
    public bool AuthGSSAPI { get; set; } = true;
    public bool GSSAPIFwdTGT { get; set; }
    public bool AuthKI { get; set; } = true;
    public bool AuthKIPassword { get; set; } = true;
    public string PublicKeyFile { get; set; } = "";
    public string DetachedCertificate { get; set; } = "";
    [Secret] public string Passphrase { get; set; } = "";
    public Workaround BugOldGex2 { get; set; }
    public Workaround BugFilterKexinit { get; set; }
    public Workaround BugDropStart { get; set; }
    public Workaround BugIgnore2 { get; set; }
    /// <summary>
    /// Workarounds of WinSCP that need nothing here: the SSH library never does what they avoid, or they are about
    /// servers from before 2002. They are accepted, so that scripts and sites that set them work.
    /// </summary>
    private static readonly HashSet<string> NeedlessWorkarounds = new(StringComparer.OrdinalIgnoreCase)
        { "BugIgnore1", "BugPlainPW1", "BugRSA1", "BugHMAC2", "BugDeriveKey2", "BugRSAPad2", "BugPKSessID2", "BugRekey2", "BugMaxPkt2", "BugWinAdj", "BugChanReq", "BugRSASHA2CertUserauth" };
    public bool Tunnel { get; set; }
    public string TunnelHostName { get; set; } = "";
    public int TunnelPortNumber { get; set; } = 22;
    public string TunnelUserName { get; set; } = "";
    [Secret] public string TunnelPassword { get; set; } = "";
    public string TunnelPublicKeyFile { get; set; } = "";
    [Secret] public string TunnelPassphrase { get; set; } = "";
    public int TunnelLocalPortNumber { get; set; }
    public string TunnelHostKey { get; set; } = "";

    // Directories and environment
    public string LocalDirectory { get; set; } = "";
    public string RemoteDirectory { get; set; } = "";
    /// <summary>Set for local-only tabs: the directory shown in the right panel.</summary>
    public string OtherLocalDirectory { get; set; } = "";
    public bool SynchronizeBrowsing { get; set; }
    public bool UpdateDirectories { get; set; } = true;
    public bool CacheDirectories { get; set; } = true;
    public bool ResolveSymlinks { get; set; } = true;
    public bool FollowDirectorySymlinks { get; set; }
    public bool DeleteToRecycleBin { get; set; }
    public bool OverwrittenToRecycleBin { get; set; }
    public string RecycleBinPath { get; set; } = "";
    /// <summary>0 = LF, 1 = CRLF.</summary>
    public int EOLType { get; set; }
    /// <summary>WinSCP's inverted "not UTF-8" switch: Off means UTF-8 is forced.</summary>
    public AutoSwitch Utf { get; set; } = AutoSwitch.Auto;
    /// <summary>Hours added to listed times, for servers that report the wrong zone.</summary>
    public double TimeDifference { get; set; }
    [Secret] public string EncryptKey { get; set; } = "";

    // SFTP / SCP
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
    public int FtpPingInterval { get; set; } = 30;
    public int FtpPingType { get; set; } = 2;
    public string PostLoginCommands { get; set; } = "";
    public int MinTlsVersion { get; set; } = 12;
    public int MaxTlsVersion { get; set; } = 13;
    public string TlsCertificateFile { get; set; } = "";

    // S3
    public string S3DefaultRegion { get; set; } = "";
    [Secret] public string S3SessionToken { get; set; } = "";
    public string S3RoleArn { get; set; } = "";
    public string S3RoleSessionName { get; set; } = "";
    public string S3Profile { get; set; } = "";
    /// <summary>0 = virtual host, 1 = path.</summary>
    public int S3UrlStyle { get; set; }
    public bool S3CredentialsEnv { get; set; }
    public bool S3RequesterPays { get; set; }

    // WebDAV
    public bool WebDavLiberalEscaping { get; set; }
    public bool WebDavCrossDomainRedirects { get; set; }

    [JsonIgnore] public string SiteName => Name.Length > 0 ? Name[(Name.LastIndexOf('/') + 1)..] : "";
    [JsonIgnore] public string Folder => Name.LastIndexOf('/') is >= 0 and var i ? Name[..i] : "";
    [JsonIgnore] public string DisplayName => Name.Length > 0 ? SiteName : UserName.Length > 0 ? $"{UserName}@{HostName}" : HostName;
    [JsonIgnore] public bool IsSsh => FSProtocol is FileProtocol.Scp or FileProtocol.Sftp or FileProtocol.SftpOnly;
    [JsonIgnore] public bool IsLocal => HostName.Length == 0 && OtherLocalDirectory.Length > 0;
    [JsonIgnore] public bool CanConnect => HostName.Length > 0;
    [JsonIgnore] public int DefaultPort => GetDefaultPort(FSProtocol, Ftps);

    public static int GetDefaultPort(FileProtocol protocol, TlsMode tls) => protocol switch
    {
        FileProtocol.Ftp => tls == TlsMode.Implicit ? 990 : 21,
        FileProtocol.WebDav or FileProtocol.S3 => tls == TlsMode.None ? 80 : 443,
        _ => 22,
    };

    public SessionData Clone() => (SessionData)MemberwiseClone();

    private static readonly PropertyInfo[] Settings =
        [.. typeof(SessionData).GetProperties().Where(p => p.CanWrite && p.Name != nameof(Name))];
    private static readonly Dictionary<string, PropertyInfo> SettingsByName =
        Settings.ToDictionary(p => p.Name, StringComparer.OrdinalIgnoreCase);

    internal static IEnumerable<PropertyInfo> SecretProperties => Settings.Where(p => p.GetCustomAttribute<SecretAttribute>() != null);
    internal static bool IsSecret(string name) => SettingsByName.TryGetValue(name, out var p) && p.GetCustomAttribute<SecretAttribute>() != null;

    /// <summary>Applies one INI-style value. Returns false for unknown names or unparsable values.</summary>
    public bool TrySetRaw(string name, string value)
    {
        if (!SettingsByName.TryGetValue(name, out var p)) return NeedlessWorkarounds.Contains(name) && int.TryParse(value, out _);
        object? parsed;
        if (p.PropertyType == typeof(string)) parsed = value;
        else if (p.PropertyType == typeof(bool)) parsed = value.Trim() is not ("0" or "" or "false" or "off");
        else if (p.PropertyType == typeof(double)) parsed = double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d : null;
        else if (!int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var i)) parsed = null;
        else parsed = p.PropertyType.IsEnum ? Enum.IsDefined(p.PropertyType, i) ? Enum.ToObject(p.PropertyType, i) : null : i;
        if (parsed == null) return false;
        p.SetValue(this, parsed);
        return true;
    }

    /// <summary>Settings that differ from the defaults, in INI form.</summary>
    public IEnumerable<KeyValuePair<string, string>> GetRawSettings(bool includeSecrets = false)
    {
        var defaults = new SessionData();
        foreach (var p in Settings)
        {
            var value = p.GetValue(this);
            if (Equals(value, p.GetValue(defaults)) || (!includeSecrets && p.GetCustomAttribute<SecretAttribute>() != null)) continue;
            yield return new(p.Name, value switch
            {
                bool b => b ? "1" : "0",
                Enum e => Convert.ToInt32(e, CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture),
                IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
                _ => (string)value!,
            });
        }
    }
}
