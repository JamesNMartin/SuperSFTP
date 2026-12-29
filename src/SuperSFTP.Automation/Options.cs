using System.Globalization;
using System.Net;
using System.Runtime.InteropServices;
using System.Security;
using SuperSFTP.Core.Config;
using SuperSFTP.Core.Files;
using SuperSFTP.Core.Transfer;

namespace SuperSFTP.Automation;

/// <summary>Where to connect, and how to log in.</summary>
/// <remarks>Written after the public description at https://winscp.net/eng/docs/library_sessionoptions.</remarks>
[ComVisible(true), ProgId("SuperSFTP.SessionOptions"), Guid("0B1D2E9E-6C35-4B0C-9C2D-5F0D8E4A7A02")]
public sealed class SessionOptions
{
    private const string AmazonHost = "s3.amazonaws.com";
    private readonly Dictionary<string, string> _raw = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>S3 fills in the host of Amazon and turns on <see cref="Secure"/> as long as there is no host name.</summary>
    public Protocol Protocol
    {
        get;
        set
        {
            field = Defined(value);
            if (value == Protocol.S3 && string.IsNullOrEmpty(HostName)) (HostName, Secure) = (AmazonHost, true);
        }
    }

    public string? HostName { get; set; }

    /// <summary>0 is the usual port of the protocol.</summary>
    public int PortNumber
    {
        get;
        set
        {
            ArgumentOutOfRangeException.ThrowIfNegative(value);
            ArgumentOutOfRangeException.ThrowIfGreaterThan(value, 65535);
            field = value;
        }
    }

    public string? UserName { get; set; }
    public string? Password { get; set; }
    /// <summary>What to change the password to when logging in.</summary>
    public string? NewPassword { get; set; }
    public string? PrivateKeyPassphrase { get; set; }
    public SecureString? SecurePassword { get => Protect(Password); set => Password = Reveal(value); }
    public SecureString? SecureNewPassword { get => Protect(NewPassword); set => NewPassword = Reveal(value); }
    public SecureString? SecurePrivateKeyPassphrase { get => Protect(PrivateKeyPassphrase); set => PrivateKeyPassphrase = Reveal(value); }

    /// <summary>How long to wait for an answer of the server.</summary>
    public TimeSpan Timeout
    {
        get;
        set
        {
            ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(value, TimeSpan.Zero);
            field = value;
        }
    } = TimeSpan.FromSeconds(15);
    public int TimeoutInMilliseconds { get => Milliseconds(Timeout); set => Timeout = TimeSpan.FromMilliseconds(value); }

    // SSH
    /// <summary>One or more, with semicolons between them.</summary>
    public string? SshHostKeyFingerprint { get; set; }
    public SshHostKeyPolicy SshHostKeyPolicy { get; set => field = Defined(value); }
    [Obsolete("Use SshHostKeyPolicy.")]
    public bool GiveUpSecurityAndAcceptAnySshHostKey
    {
        get => SshHostKeyPolicy == SshHostKeyPolicy.GiveUpSecurityAndAcceptAny;
        set => SshHostKeyPolicy = value ? SshHostKeyPolicy.GiveUpSecurityAndAcceptAny : SshHostKeyPolicy.Check;
    }
    public string? SshPrivateKeyPath { get; set; }
    /// <summary>What stands in the key file, instead of where it is.</summary>
    public string? SshPrivateKey { get; set; }

    // FTP
    public FtpMode FtpMode { get; set => field = Defined(value); }
    public FtpSecure FtpSecure { get; set => field = Defined(value); }

    // WebDAV and S3
    public bool Secure { get; set; }
    [Obsolete("Use Secure.")]
    public bool WebdavSecure { get => Secure; set => Secure = value; }
    /// <summary>The directory or bucket to begin with, for users who may not see what is above it.</summary>
    public string? RootPath { get; set; }
    [Obsolete("Use RootPath.")]
    public string? WebdavRoot { get => RootPath; set => RootPath = value; }

    // TLS
    /// <summary>One or more, with semicolons between them. Without any, Windows decides about the certificate.</summary>
    public string? TlsHostCertificateFingerprint { get; set; }
    public bool GiveUpSecurityAndAcceptAnyTlsHostCertificate { get; set; }
    public string? TlsClientCertificatePath { get; set; }

    /// <summary>The user and the host.</summary>
    public string Name => string.IsNullOrEmpty(HostName) ? "session" : string.IsNullOrEmpty(UserName) ? HostName : $"{UserName}@{HostName}";
    public override string ToString() => Name;

    /// <summary>Sets anything else that a site can have; see https://winscp.net/eng/docs/rawsettings for the names.</summary>
    /// <exception cref="ArgumentException">There is no such setting, or the value is not valid for it.</exception>
    public void AddRawSettings(string setting, string value)
    {
        ArgumentNullException.ThrowIfNull(setting);
        ArgumentNullException.ThrowIfNull(value);
        if (!new SessionData().TrySetRaw(setting, value)) throw new ArgumentException($"Unknown setting '{setting}', or invalid value for it.", nameof(setting));
        _raw[setting] = value;
    }

    private static readonly HashSet<string> HaveProperties = new(StringComparer.OrdinalIgnoreCase)
    {
        nameof(SessionData.FSProtocol), nameof(SessionData.Ftps), nameof(SessionData.HostName), nameof(SessionData.PortNumber), nameof(SessionData.UserName),
        nameof(SessionData.Password), nameof(SessionData.SshHostKey), nameof(SessionData.RemoteDirectory),
    };

    /// <summary>Takes everything from an address such as <c>sftp://user:password;fingerprint=…@host:port/</c>. What it does not say gets its default value.</summary>
    /// <exception cref="ArgumentException">The address is not valid.</exception>
    public void ParseUrl(string url)
    {
        ArgumentNullException.ThrowIfNull(url);
        url = url.Trim();
        if (!url.Contains("://", StringComparison.Ordinal)) throw new ArgumentException("The address does not begin with a protocol.", nameof(url));
        SessionData data;
        try { data = SessionUrl.Parse(url).Session; }
        catch (FormatException e) { throw new ArgumentException(e.Message, nameof(url), e); }

        HostName = data.HostName;
        Protocol = data.FSProtocol switch
        {
            FileProtocol.Scp => Protocol.Scp, FileProtocol.Ftp => Protocol.Ftp, FileProtocol.WebDav => Protocol.Webdav, FileProtocol.S3 => Protocol.S3, _ => Protocol.Sftp,
        };
        var web = Protocol is Protocol.Webdav or Protocol.S3;
        FtpSecure = Protocol != Protocol.Ftp ? FtpSecure.None : data.Ftps switch { TlsMode.None => FtpSecure.None, TlsMode.Implicit => FtpSecure.Implicit, _ => FtpSecure.Explicit };
        Secure = web && data.Ftps != TlsMode.None;
        PortNumber = data.PortNumber == data.DefaultPort ? 0 : data.PortNumber;
        (UserName, Password) = (OrNull(data.UserName), OrNull(data.Password));
        var fingerprint = OrNull(data.SshHostKey);
        (SshHostKeyFingerprint, TlsHostCertificateFingerprint) = (data.IsSsh ? fingerprint : null, data.IsSsh ? null : fingerprint);
        RootPath = web ? OrNull(data.RemoteDirectory) : null;

        (SshHostKeyPolicy, GiveUpSecurityAndAcceptAnyTlsHostCertificate) = (SshHostKeyPolicy.Check, false);
        (NewPassword, PrivateKeyPassphrase, SshPrivateKey, SshPrivateKeyPath, TlsClientCertificatePath) = (null, null, null, null, null);
        (FtpMode, Timeout) = (FtpMode.Passive, TimeSpan.FromSeconds(15));
        _raw.Clear();
        foreach (var (name, value) in data.GetRawSettings(includeSecrets: true)) if (!HaveProperties.Contains(name)) _raw[name] = value;
    }

    /// <param name="storedKeys">Whether there is a configuration that can hold trusted host keys.</param>
    /// <exception cref="ArgumentException">The options do not fit together.</exception>
    internal SessionData ToData(bool storedKeys)
    {
        var ssh = Protocol is Protocol.Sftp or Protocol.Scp;
        var tls = Protocol switch { Protocol.Ftp => FtpSecure != FtpSecure.None, Protocol.Webdav or Protocol.S3 => Secure, _ => false };
        static void Require(bool condition, string message) { if (!condition) throw new ArgumentException(message); }
        static bool Has(string? text) => !string.IsNullOrEmpty(text);

        Require(Has(HostName), "SessionOptions.HostName is not set.");
        Require(ssh || !Has(SshHostKeyFingerprint), "SessionOptions.SshHostKeyFingerprint is set, but the protocol is neither SFTP nor SCP.");
        Require(ssh || SshHostKeyPolicy == SshHostKeyPolicy.Check, "SessionOptions.SshHostKeyPolicy is set, but the protocol is neither SFTP nor SCP.");
        Require(ssh || (!Has(SshPrivateKeyPath) && !Has(SshPrivateKey)), "A private key is set, but the protocol is neither SFTP nor SCP.");
        Require(!Has(SshPrivateKeyPath) || !Has(SshPrivateKey), "SessionOptions.SshPrivateKeyPath and SessionOptions.SshPrivateKey cannot be used together.");
        Require(!Has(SshHostKeyFingerprint) || SshHostKeyPolicy == SshHostKeyPolicy.Check, "SessionOptions.SshHostKeyFingerprint cannot be used with a SshHostKeyPolicy other than Check.");
        Require(Protocol == Protocol.Ftp || (FtpSecure == FtpSecure.None && FtpMode == FtpMode.Passive), "SessionOptions.FtpSecure or SessionOptions.FtpMode is set, but the protocol is not FTP.");
        Require(Protocol is Protocol.Webdav or Protocol.S3 || !Secure, "SessionOptions.Secure is set, but the protocol is neither WebDAV nor S3.");
        Require(Protocol is Protocol.Webdav or Protocol.S3 || !Has(RootPath), "SessionOptions.RootPath is set, but the protocol is neither WebDAV nor S3.");
        Require(tls || (!Has(TlsHostCertificateFingerprint) && !GiveUpSecurityAndAcceptAnyTlsHostCertificate && !Has(TlsClientCertificatePath)),
            "Options for TLS certificates are set, but the connection does not use TLS.");
        Require(!Has(TlsHostCertificateFingerprint) || !GiveUpSecurityAndAcceptAnyTlsHostCertificate,
            "SessionOptions.TlsHostCertificateFingerprint and SessionOptions.GiveUpSecurityAndAcceptAnyTlsHostCertificate cannot be used together.");
        Require(!Has(NewPassword) || Has(Password), "SessionOptions.NewPassword is set, but SessionOptions.Password is not.");

        var data = Address();
        (data.Password, data.NewPassword, data.Passphrase) = (Password ?? "", NewPassword ?? "", PrivateKeyPassphrase ?? "");
        data.PublicKeyFile = Has(SshPrivateKey) ? "@" + Convert.ToHexString(System.Text.Encoding.UTF8.GetBytes(SshPrivateKey!)) : SshPrivateKeyPath ?? "";
        data.TlsCertificateFile = TlsClientCertificatePath ?? "";
        data.FtpPasvMode = FtpMode == FtpMode.Passive;
        data.RemoteDirectory = RootPath ?? "";
        var fingerprints = ssh ? SshHostKeyFingerprint : TlsHostCertificateFingerprint;
        data.SshHostKey = SshHostKeyPolicy == SshHostKeyPolicy.GiveUpSecurityAndAcceptAny || GiveUpSecurityAndAcceptAnyTlsHostCertificate ? "*"
            : SshHostKeyPolicy == SshHostKeyPolicy.AcceptNew ? "acceptnew"
            : string.Join('\n', (fingerprints ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        AddRaw(data);
        Require(!ssh || storedKeys || data.SshHostKey.Length > 0, "SessionOptions.SshHostKeyFingerprint is not set.");
        return data;
    }

    /// <summary>Only what is needed to reach the server.</summary>
    internal SessionData ToAddress()
    {
        if (string.IsNullOrEmpty(HostName)) throw new ArgumentException("SessionOptions.HostName is not set.");
        var data = Address();
        AddRaw(data);
        return data;
    }

    private SessionData Address()
    {
        var data = new SessionData
        {
            HostName = HostName!, UserName = UserName ?? "",
            FSProtocol = Protocol switch
            {
                Protocol.Scp => FileProtocol.Scp, Protocol.Ftp => FileProtocol.Ftp, Protocol.Webdav => FileProtocol.WebDav, Protocol.S3 => FileProtocol.S3, _ => FileProtocol.Sftp,
            },
            Ftps = Protocol == Protocol.Ftp ? FtpSecure switch { FtpSecure.Implicit => TlsMode.Implicit, FtpSecure.Explicit => TlsMode.ExplicitTls, _ => TlsMode.None } : Secure ? TlsMode.Implicit : TlsMode.None,
            Timeout = (int)Math.Clamp(Math.Ceiling(Timeout.TotalSeconds), 1, int.MaxValue),
        };
        data.PortNumber = PortNumber > 0 ? PortNumber : data.DefaultPort;
        return data;
    }

    private void AddRaw(SessionData data) { foreach (var (name, value) in _raw) data.TrySetRaw(name, value); }

    internal static T Defined<T>(T value) where T : struct, Enum => Enum.IsDefined(value) ? value : throw new ArgumentOutOfRangeException(nameof(value), value, "There is no such choice.");
    internal static int Milliseconds(TimeSpan time) => (int)Math.Min(time.TotalMilliseconds, int.MaxValue);
    private static string? OrNull(string text) => text.Length > 0 ? text : null;
    private static SecureString? Protect(string? text) => text == null ? null : new NetworkCredential("", text).SecurePassword;
    private static string? Reveal(SecureString? text) => text == null ? null : new NetworkCredential("", text).Password;
}

/// <summary>How files are transferred, and which.</summary>
/// <remarks>Written after the public description at https://winscp.net/eng/docs/library_transferoptions.</remarks>
[ComVisible(true), ProgId("SuperSFTP.TransferOptions"), Guid("0B1D2E9E-6C35-4B0C-9C2D-5F0D8E4A7A04")]
public sealed class TransferOptions
{
    private readonly List<(string Name, string Value)> _raw = [];

    public TransferMode TransferMode { get; set => field = SessionOptions.Defined(value); }
    /// <summary>For uploads. Null leaves them to the server.</summary>
    public FilePermissions? FilePermissions { get; set; }
    public bool PreserveTimestamp { get; set; } = true;
    public string? FileMask { get; set; }
    public TransferResumeSupport ResumeSupport { get; } = new();
    /// <summary>In KB per second; 0 is no limit.</summary>
    public int SpeedLimit { get; set { ArgumentOutOfRangeException.ThrowIfNegative(value); field = value; } }
    public OverwriteMode OverwriteMode { get; set => field = SessionOptions.Defined(value); }

    /// <summary>Sets anything else about transfers; see https://winscp.net/eng/docs/rawtransfersettings for the names.</summary>
    /// <exception cref="ArgumentException">There is no such setting, or the value is not valid for it.</exception>
    public void AddRawSettings(string setting, string value)
    {
        ArgumentNullException.ThrowIfNull(setting);
        ArgumentNullException.ThrowIfNull(value);
        if (!new CopyOptions().TrySetRaw(setting, value)) throw new ArgumentException($"Unknown setting '{setting}', or invalid value for it.", nameof(setting));
        _raw.Add((setting, value));
    }

    /// <exception cref="ArgumentException">The file mask is not valid.</exception>
    internal CopyOptions ToCopyOptions(bool upload)
    {
        if (!Core.Files.FileMask.TryParse(FileMask ?? "", out _, out var error)) throw new ArgumentException(error, nameof(FileMask));
        var result = new CopyOptions
        {
            Mode = (Core.Transfer.TransferMode)(int)TransferMode,
            PreserveTime = PreserveTimestamp, FileMask = FileMask ?? "", SpeedLimit = SpeedLimit,
            PreservePermissions = upload && FilePermissions != null,
            Resume = ResumeSupport.State switch { TransferResumeSupportState.On => Core.Transfer.ResumeSupport.On, TransferResumeSupportState.Off => Core.Transfer.ResumeSupport.Off, _ => Core.Transfer.ResumeSupport.Smart },
        };
        if (upload && FilePermissions != null) result.Permissions = FilePermissions.Octal;
        if (ResumeSupport.State == TransferResumeSupportState.Smart) result.ResumeThreshold = ResumeSupport.Threshold * 1024L;
        foreach (var (name, value) in _raw) result.TrySetRaw(name, value);
        return result;
    }
}

/// <summary>Which files get a temporary name until they are complete, so that their transfer can be resumed.</summary>
public sealed class TransferResumeSupport
{
    internal TransferResumeSupport() { }

    /// <summary>The default is all files above 100 KB.</summary>
    public TransferResumeSupportState State { get; set => field = SessionOptions.Defined(value); }

    /// <summary>In KB. Setting it makes the state <see cref="TransferResumeSupportState.Smart"/>.</summary>
    public int Threshold
    {
        get;
        set
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(value);
            (field, State) = (value, TransferResumeSupportState.Smart);
        }
    } = 100;

    public override string ToString() => State == TransferResumeSupportState.Smart ? Threshold.ToString(CultureInfo.InvariantCulture) : State.ToString();
}

/// <summary>What the owner, the group and others may do with a remote file.</summary>
/// <remarks>Written after the public description at https://winscp.net/eng/docs/library_filepermissions.</remarks>
[ComVisible(true), ProgId("SuperSFTP.FilePermissions"), Guid("0B1D2E9E-6C35-4B0C-9C2D-5F0D8E4A7A03")]
public sealed class FilePermissions
{
    private readonly bool _fixed;

    public FilePermissions() { }
    public FilePermissions(int numeric) => Numeric = numeric;
    /// <summary>Permissions that a file has, which cannot be changed through this object.</summary>
    internal FilePermissions(Permissions permissions) { Numeric = permissions.Mode & 0xFFF; _fixed = true; }

    public int Numeric
    {
        get;
        set
        {
            if (_fixed) throw new InvalidOperationException("These permissions are read-only.");
            ArgumentOutOfRangeException.ThrowIfNegative(value);
            ArgumentOutOfRangeException.ThrowIfGreaterThan(value, 0xFFF);
            field = value;
        }
    }

    /// <summary>Such as "rwxr-xr-x".</summary>
    public string Text
    {
        get => new Permissions(Numeric).ToString();
        set => Numeric = value?.Length == 9 && Permissions.TryParse(value, out var p) ? p.Mode : throw new ArgumentException($"'{value}' does not describe permissions.", nameof(value));
    }

    /// <summary>Such as "755".</summary>
    public string Octal
    {
        get => new Permissions(Numeric).Octal;
        set => Numeric = value?.Length is 3 or 4 && Permissions.TryParse(value, out var p) ? p.Mode : throw new ArgumentException($"'{value}' does not describe permissions.", nameof(value));
    }

    private bool Get(int bit) => (Numeric & bit) != 0;
    private void Set(int bit, bool on) => Numeric = on ? Numeric | bit : Numeric & ~bit;

    public bool UserRead { get => Get(0x100); set => Set(0x100, value); }
    public bool UserWrite { get => Get(0x80); set => Set(0x80, value); }
    public bool UserExecute { get => Get(0x40); set => Set(0x40, value); }
    public bool GroupRead { get => Get(0x20); set => Set(0x20, value); }
    public bool GroupWrite { get => Get(0x10); set => Set(0x10, value); }
    public bool GroupExecute { get => Get(0x8); set => Set(0x8, value); }
    public bool OtherRead { get => Get(0x4); set => Set(0x4, value); }
    public bool OtherWrite { get => Get(0x2); set => Set(0x2, value); }
    public bool OtherExecute { get => Get(0x1); set => Set(0x1, value); }
    public bool SetUid { get => Get(0x800); set => Set(0x800, value); }
    public bool SetGid { get => Get(0x400); set => Set(0x400, value); }
    public bool Sticky { get => Get(0x200); set => Set(0x200, value); }

    public override string ToString() => Text;
}
