using System.Globalization;
using System.Net;
using System.Runtime.InteropServices;
using System.Security;
using System.Text;
using SuperSFTP.Core.Config;

namespace SuperSFTP.Automation;

/// <summary>What <see cref="Session.Open"/> needs to know.</summary>
[Guid("0B1D2E9E-6C35-4B0C-9C2D-5F0D8E4A7A02"), ProgId("SuperSFTP.SessionOptions")]
public sealed class SessionOptions
{
    private readonly Dictionary<string, string> _raw = new(StringComparer.OrdinalIgnoreCase);
    private Protocol _protocol;
    private int _port;
    private TimeSpan _timeout = TimeSpan.FromSeconds(15);

    /// <summary>For logs; made from the user and the host when it is not set.</summary>
    public string? Name { get => string.IsNullOrEmpty(field) ? string.IsNullOrEmpty(UserName) ? HostName ?? "" : $"{UserName}@{HostName}" : field; set; }

    public Protocol Protocol
    {
        get => _protocol;
        set
        {
            _protocol = Enum.IsDefined(value) ? value : throw new ArgumentOutOfRangeException(nameof(value));
            if (value != Protocol.S3) return;
            // As in WinSCP: Amazon, and encrypted, unless something else is set afterwards.
            Secure = true;
            if (string.IsNullOrEmpty(HostName)) HostName = "s3.amazonaws.com";
        }
    }

    public string? HostName { get; set; }
    /// <summary>0 stands for the usual port of the protocol.</summary>
    public int PortNumber { get => _port; set => _port = value is >= 0 and <= 65535 ? value : throw new ArgumentOutOfRangeException(nameof(value)); }
    public string? UserName { get; set; }
    public string? Password { get; set; }
    public string? NewPassword { get; set; }
    [ComVisible(false)] public SecureString? SecurePassword { get => Protect(Password); set => Password = Reveal(value); }
    [ComVisible(false)] public SecureString? SecureNewPassword { get => Protect(NewPassword); set => NewPassword = Reveal(value); }
    [ComVisible(false)] public SecureString? SecurePrivateKeyPassphrase { get => Protect(PrivateKeyPassphrase); set => PrivateKeyPassphrase = Reveal(value); }

    [ComVisible(false)] public TimeSpan Timeout { get => _timeout; set => _timeout = value > TimeSpan.Zero ? value : throw new ArgumentOutOfRangeException(nameof(value)); }
    public int TimeoutInMilliseconds { get => (int)_timeout.TotalMilliseconds; set => Timeout = TimeSpan.FromMilliseconds(value); }
    public string? PrivateKeyPassphrase { get; set; }
    /// <summary>The path that a WebDAV or S3 session starts in.</summary>
    public string? RootPath { get; set; }
    /// <summary>TLS/SSL, for WebDAV and S3.</summary>
    public bool Secure { get; set; }

    public string? SshHostKeyFingerprint { get; set; }
    public SshHostKeyPolicy SshHostKeyPolicy { get; set; }
    public string? SshPrivateKeyPath { get; set; }
    /// <summary>The text of a private key file.</summary>
    public string? SshPrivateKey { get; set; }

    public FtpMode FtpMode { get; set; }
    public FtpSecure FtpSecure { get; set; }
    public string? TlsHostCertificateFingerprint { get; set; }
    public bool GiveUpSecurityAndAcceptAnyTlsHostCertificate { get; set; }
    public string? TlsClientCertificatePath { get; set; }

    /// <summary>Sets anything that has no property here. The names are those of the script switch -rawsettings.</summary>
    public void AddRawSettings(string setting, string value)
    {
        if (!new SessionData().TrySetRaw(setting, value)) throw new ArgumentException($"Unknown or invalid raw setting '{setting}={value}'.");
        _raw[setting] = value;
    }

    /// <summary>Takes the options from a session URL.</summary>
    public void ParseUrl(string url)
    {
        ArgumentNullException.ThrowIfNull(url);
        SessionData data;
        try { data = SessionUrl.Parse(url).Session; }
        catch (Exception e) when (e is FormatException or IOException) { throw new ArgumentException(e.Message, nameof(url), e); }
        if (!data.CanConnect || !url.Contains("://")) throw new ArgumentException($"'{url}' is not a session URL.", nameof(url));
        Protocol = data.FSProtocol switch { FileProtocol.Scp => Protocol.Scp, FileProtocol.Ftp => Protocol.Ftp, FileProtocol.WebDav => Protocol.Webdav, FileProtocol.S3 => Protocol.S3, _ => Protocol.Sftp };
        Secure = Protocol is Protocol.Webdav or Protocol.S3 && data.Ftps != TlsMode.None;
        FtpSecure = Protocol != Protocol.Ftp ? FtpSecure.None : data.Ftps switch { TlsMode.None => FtpSecure.None, TlsMode.Implicit => FtpSecure.Implicit, _ => FtpSecure.Explicit };
        FtpMode = data.FtpPasvMode ? FtpMode.Passive : FtpMode.Active;
        (HostName, PortNumber, UserName, Password) = (data.HostName, data.PortNumber == data.DefaultPort ? 0 : data.PortNumber, None(data.UserName), None(data.Password));
        RootPath = Protocol is Protocol.Webdav or Protocol.S3 ? None(data.RemoteDirectory) : null;
        if (data.IsSsh) SshHostKeyFingerprint = None(data.SshHostKey); else TlsHostCertificateFingerprint = None(data.SshHostKey);
        if (data.Name.Length > 0) Name = data.Name;
        string[] covered = [nameof(data.FSProtocol), nameof(data.HostName), nameof(data.PortNumber), nameof(data.UserName), nameof(data.Password), nameof(data.Ftps), nameof(data.FtpPasvMode), nameof(data.SshHostKey),
            .. RootPath != null ? [nameof(data.RemoteDirectory)] : (string[])[]];
        foreach (var (name, value) in data.GetRawSettings(includeSecrets: true)) if (!covered.Contains(name)) _raw[name] = value;
    }

    private static string? None(string text) => text.Length == 0 ? null : text;
    private static string? Reveal(SecureString? text) => text == null ? null : new NetworkCredential("", text).Password;
    private static SecureString? Protect(string? text) => text == null ? null : new NetworkCredential("", text).SecurePassword;
    private bool IsSsh => Protocol is Protocol.Sftp or Protocol.Scp;
    private bool UsesTls => Protocol == Protocol.Ftp ? FtpSecure != FtpSecure.None : Protocol is Protocol.Webdav or Protocol.S3 && Secure;

    /// <param name="scan">Only the key of the server is asked for, so nothing has to be known of it.</param>
    internal SessionData ToSession(bool defaultConfiguration, bool scan = false)
    {
        static void Demand(bool ok, string problem) { if (!ok) throw new ArgumentException(problem); }
        Demand(!string.IsNullOrEmpty(HostName), "SessionOptions.HostName is not set.");
        var data = new SessionData
        {
            FSProtocol = Protocol switch { Protocol.Scp => FileProtocol.Scp, Protocol.Ftp => FileProtocol.Ftp, Protocol.Webdav => FileProtocol.WebDav, Protocol.S3 => FileProtocol.S3, _ => FileProtocol.Sftp },
            Ftps = Protocol == Protocol.Ftp ? FtpSecure switch { FtpSecure.Implicit => TlsMode.Implicit, FtpSecure.Explicit => TlsMode.ExplicitTls, _ => TlsMode.None } : UsesTls ? TlsMode.Implicit : TlsMode.None,
            HostName = HostName!, UserName = UserName ?? "", Password = Password ?? "", NewPassword = NewPassword ?? "", Passphrase = PrivateKeyPassphrase ?? "",
            Timeout = Math.Max(1, (int)Math.Ceiling(_timeout.TotalSeconds)), FtpPasvMode = FtpMode == FtpMode.Passive, TlsCertificateFile = TlsClientCertificatePath ?? "", RemoteDirectory = RootPath ?? "",
        };
        data.PortNumber = _port == 0 ? data.DefaultPort : _port;
        if (scan) { foreach (var (name, value) in _raw) data.TrySetRaw(name, value); return data; }

        var (hasPath, hasKey) = (!string.IsNullOrEmpty(SshPrivateKeyPath), !string.IsNullOrEmpty(SshPrivateKey));
        var (hostKey, certificate) = (SshHostKeyFingerprint ?? "", TlsHostCertificateFingerprint ?? "");
        Demand(IsSsh || (hostKey.Length == 0 && SshHostKeyPolicy == SshHostKeyPolicy.Check), "SessionOptions.SshHostKeyFingerprint or SshHostKeyPolicy is set, but the protocol is neither SFTP nor SCP.");
        Demand(IsSsh || !(hasPath || hasKey), "SessionOptions.SshPrivateKeyPath or SshPrivateKey is set, but the protocol is neither SFTP nor SCP.");
        Demand(!(hasPath && hasKey), "Set only one of SessionOptions.SshPrivateKeyPath and SshPrivateKey.");
        Demand(FtpSecure == FtpSecure.None || Protocol == Protocol.Ftp, "SessionOptions.FtpSecure is set, but the protocol is not FTP.");
        Demand(FtpMode == FtpMode.Passive || Protocol == Protocol.Ftp, "SessionOptions.FtpMode is set, but the protocol is not FTP.");
        Demand(!Secure || Protocol is Protocol.Webdav or Protocol.S3, "SessionOptions.Secure is set, but the protocol is neither WebDAV nor S3.");
        Demand(string.IsNullOrEmpty(RootPath) || Protocol is Protocol.Webdav or Protocol.S3, "SessionOptions.RootPath is set, but the protocol is neither WebDAV nor S3.");
        Demand(UsesTls || (certificate.Length == 0 && !GiveUpSecurityAndAcceptAnyTlsHostCertificate), "A TLS host certificate is set or any is accepted, but the session does not use TLS/SSL.");
        Demand(PrivateKeyPassphrase == null || hasPath || hasKey || !string.IsNullOrEmpty(TlsClientCertificatePath), "SessionOptions.PrivateKeyPassphrase is set, but there is no private key or client certificate.");
        Demand(NewPassword == null || Password != null, "SessionOptions.NewPassword is set, but Password is not.");
        // Without a stored configuration nothing says which key is the right one, and nobody can be asked.
        Demand(!IsSsh || hostKey.Length > 0 || SshHostKeyPolicy != SshHostKeyPolicy.Check || !defaultConfiguration, "SessionOptions.SshHostKeyFingerprint is not set.");
        Demand(SshHostKeyPolicy != SshHostKeyPolicy.AcceptNew || hostKey.Length == 0, "SessionOptions.SshHostKeyFingerprint is set, but SshHostKeyPolicy is AcceptNew.");

        data.PublicKeyFile = hasPath ? SshPrivateKeyPath! : hasKey ? "@" + Convert.ToHexString(Encoding.UTF8.GetBytes(SshPrivateKey!)) : "";
        var trusted = (IsSsh ? hostKey : certificate).Replace(';', '\n');
        if (IsSsh ? SshHostKeyPolicy == SshHostKeyPolicy.GiveUpSecurityAndAcceptAny : GiveUpSecurityAndAcceptAnyTlsHostCertificate) trusted = "*";
        else if (SshHostKeyPolicy == SshHostKeyPolicy.AcceptNew) trusted = "acceptnew";
        data.SshHostKey = trusted;
        foreach (var (name, value) in _raw) data.TrySetRaw(name, value);
        return data;
    }
}

/// <summary>Whether, and from which size on, broken transfers can be resumed.</summary>
public sealed class TransferResumeSupport
{
    private int _threshold = 100;
    public TransferResumeSupportState State { get; set; }
    /// <summary>In KB; setting it chooses <see cref="TransferResumeSupportState.Smart"/>.</summary>
    public int Threshold
    {
        get => _threshold;
        set { _threshold = value > 0 ? value : throw new ArgumentOutOfRangeException(nameof(value)); State = TransferResumeSupportState.Smart; }
    }
    public override string ToString() => State == TransferResumeSupportState.Smart ? _threshold.ToString(CultureInfo.InvariantCulture) : State.ToString().ToLowerInvariant();
}

[Guid("0B1D2E9E-6C35-4B0C-9C2D-5F0D8E4A7A04"), ProgId("SuperSFTP.TransferOptions")]
public sealed class TransferOptions
{
    private readonly Dictionary<string, string> _raw = new(StringComparer.OrdinalIgnoreCase);
    private int _speed;

    public bool PreserveTimestamp { get; set; } = true;
    /// <summary>For uploads; null leaves them to the server.</summary>
    public FilePermissions? FilePermissions { get; set; }
    public TransferMode TransferMode { get; set; }
    public string? FileMask { get; set; }
    public TransferResumeSupport ResumeSupport { get; } = new();
    /// <summary>In KB per second; 0 for none.</summary>
    public int SpeedLimit { get => _speed; set => _speed = value >= 0 ? value : throw new ArgumentOutOfRangeException(nameof(value)); }
    public OverwriteMode OverwriteMode { get; set; }

    /// <summary>Sets anything that has no property here. The names are those of the script switch -rawtransfersettings.</summary>
    public void AddRawSettings(string setting, string value)
    {
        if (!new Core.Transfer.CopyOptions().TrySetRaw(setting, value)) throw new ArgumentException($"Unknown or invalid raw setting '{setting}={value}'.");
        _raw[setting] = value;
    }

    internal IEnumerable<string> ToSwitches()
    {
        yield return FilePermissions == null ? "-nopermissions" : $"-permissions={FilePermissions.Octal}";
        yield return PreserveTimestamp ? "-preservetime" : "-nopreservetime";
        yield return $"-transfer={TransferMode.ToString().ToLowerInvariant()}";
        if (!string.IsNullOrEmpty(FileMask)) yield return $"-filemask={FileMask}";
        if (ResumeSupport.State != TransferResumeSupportState.Default) yield return $"-resumesupport={ResumeSupport}";
        if (_speed > 0) yield return $"-speed={_speed.ToString(CultureInfo.InvariantCulture)}";
        if (OverwriteMode != OverwriteMode.Overwrite) yield return OverwriteMode == OverwriteMode.Resume ? "-resume" : "-append";
        if (_raw.Count == 0) yield break;
        yield return $"-rawtransfersettings[{_raw.Count}]";
        foreach (var (name, value) in _raw) yield return $"{name}={value}";
    }
}
