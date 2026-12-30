using System.Net;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using FluentFTP;
using FluentFTP.Exceptions;
using FluentFTP.Proxy.AsyncProxy;
using SuperSFTP.Core.Config;
using SuperSFTP.Core.Files;

namespace SuperSFTP.Core.FileSystems;

/// <summary>FTP and FTPS. The control connection handles one operation at a time, so calls are serialized.</summary>
public sealed class FtpFileSystem(ConnectionContext context) : RemoteFileSystem
{
    private readonly SessionData _data = context.Data;
    private readonly SemaphoreSlim _gate = new(1);
    private AsyncFtpClient? _client;
    private string _home = "/";
    /// <summary>An operation ended halfway, so the next reply on the control connection may belong to an earlier command.</summary>
    private bool _outOfStep;

    private AsyncFtpClient Client => _client ?? throw new ConnectionLostException("The session is not connected.");
    public override string Description => _data.Ftps == TlsMode.None ? "FTP" : "FTPS";
    public override bool IsConnected => _client?.IsConnected == true;
    public override Capability Capabilities => Capability.Permissions | Capability.SetModified | Capability.Rename | Capability.Commands | Capability.ResumeDownload
        | Capability.ResumeUpload | Capability.AtomicUpload | (_client is { } c && c.HashAlgorithms != FtpHashAlgorithm.NONE ? Capability.Checksum : 0);

    public override async Task ConnectAsync(CancellationToken ct = default)
    {
        _client?.Dispose();
        var password = context.AcceptedPassword ?? _data.Password;
        var anonymous = _data.UserName.Length == 0;
        foreach (var text in (string[])[_data.HostName, _data.UserName, _data.FtpAccount]) CheckLine(text);
        for (var attempt = 0; ; attempt++)
        {
            if (!anonymous && (password.Length == 0 || attempt > 0))
            {
                var answer = await context.Interaction.PromptAsync("Password", L.F($"Enter the password for {_data.UserName}@{_data.HostName}"), [new("Password:", false)], ct).ConfigureAwait(false);
                password = answer?[0] ?? throw new OperationCanceledException("Login was cancelled.");
            }
            CheckLine(password);
            var user = anonymous ? "anonymous" : _data.UserName;
            var proxy = _data.ProxyFor(_data.HostName);
            // SOCKS4 proxies take an address; not all of them look names up.
            var host = proxy == ProxyKind.Socks4 ? await ResolveAsync(ct).ConfigureAwait(false) : _data.HostName;
            var client = proxy switch
            {
                ProxyKind.Socks4 => new Socks4FtpClient(ProxyProfile(host, user, password)),
                ProxyKind.Socks5 => new AsyncFtpClientSocks5Proxy(ProxyProfile(host, user, password)),
                ProxyKind.Http => new AsyncFtpClientHttp11Proxy(ProxyProfile(host, user, password)),
                ProxyKind.None => new AsyncFtpClient(_data.HostName, user, anonymous ? "anonymous@example.com" : password, _data.PortNumber),
                _ => throw new FileSystemException("Telnet and command proxies work with SSH protocols only."),
            };
            Configure(client, ct);
            try
            {
                context.Log.Info($"Connecting to {_data.HostName}:{_data.PortNumber} ...");
                // The library tries the addresses one after another; the certificate check needs the name, so pick only the family here.
                if (proxy == ProxyKind.None && _data.AddressFamily == IpFamily.Auto
                    && await Dialer.ChooseAsync(_data.HostName, _data.PortNumber, IpFamily.Auto, TimeSpan.FromMilliseconds(client.Config.ConnectTimeout), ct).ConfigureAwait(false) is { } address)
                    client.Config.InternetProtocolVersions = address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6 ? FtpIpVersion.IPv6 : FtpIpVersion.IPv4;
                await client.Connect(ct).ConfigureAwait(false);
                if (_data.FtpAccount.Length > 0) await client.Execute("ACCT " + _data.FtpAccount, ct).ConfigureAwait(false);
                foreach (var command in _data.PostLoginCommands.Split(['\n', '\r'], StringSplitOptions.RemoveEmptyEntries)) await client.Execute(command, ct).ConfigureAwait(false);
                _home = await client.GetWorkingDirectory(ct).ConfigureAwait(false);
                (_client, _outOfStep) = (client, false);
                if (context.Config.Settings.RememberPasswordForSession) context.AcceptedPassword = password;
                return;
            }
            catch (FtpAuthenticationException e)
            {
                client.Dispose();
                context.AcceptedPassword = null;
                if (anonymous || attempt >= 2 || context.Interaction is NoInteraction) throw new AuthenticationFailedException(L.F($"Authentication failed for {user}@{_data.HostName}. {e.Message}"), e);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                client.Dispose();
                ct.ThrowIfCancellationRequested();
                throw e is AuthenticationException or FtpInvalidCertificateException
                    ? new FileSystemException(L.F($"The TLS connection to {_data.HostName} could not be verified. {e.Message}"), e)
                    : new ConnectionLostException(L.F($"Cannot connect to {_data.HostName}:{_data.PortNumber}. {e.Message}"), e);
            }
        }
    }

    private async Task<string> ResolveAsync(CancellationToken ct)
    {
        try { return (await Dialer.ResolveAsync(_data.HostName, IpFamily.IPv4, ct).ConfigureAwait(false))[0].ToString(); }
        catch (System.Net.Sockets.SocketException e) { throw new ConnectionLostException(L.F($"Cannot connect to {_data.HostName}:{_data.PortNumber}. {e.Message}"), e); }
    }

    private FtpProxyProfile ProxyProfile(string host, string user, string password) => new()
    {
        ProxyHost = _data.ProxyHost, ProxyPort = _data.ProxyPort, ProxyCredentials = new NetworkCredential(_data.ProxyUsername, _data.ProxyPassword),
        FtpHost = host, FtpPort = _data.PortNumber, FtpCredentials = new NetworkCredential(user, password),
    };

    private void Configure(AsyncFtpClient client, CancellationToken ct)
    {
        var c = client.Config;
        var timeout = Math.Max(5, _data.Timeout) * 1000;
        (c.ConnectTimeout, c.ReadTimeout, c.DataConnectionConnectTimeout, c.DataConnectionReadTimeout) = (timeout, timeout, timeout, timeout);
        c.EncryptionMode = _data.Ftps switch { TlsMode.None => FtpEncryptionMode.None, TlsMode.Implicit => FtpEncryptionMode.Implicit, _ => FtpEncryptionMode.Explicit };
        // TLS 1.3 servers send session tickets that an uploading client never reads; closing the data connection then resets it
        // and the server reports a failed transfer. Use 1.3 only when the site demands it.
        c.SslProtocols = _data.MinTlsVersion >= 13 ? SslProtocols.Tls13 : TlsVersions(_data) & ~SslProtocols.Tls13;
        // The address in the answer to PASV can lead anywhere, so only a site that asks for it uses it. An address of the server's own is
        // the one that is connected already. Behind a proxy, only EPSV reaches servers with IPv6, and the proxy makes the connection.
        c.DataConnectionType = !_data.FtpPasvMode ? FtpDataConnectionType.AutoActive : _data.FtpForcePasvIp2 switch
        {
            AutoSwitch.On => FtpDataConnectionType.PASVEX, AutoSwitch.Off => FtpDataConnectionType.PASV,
            _ => _data.ProxyFor(_data.HostName) == ProxyKind.None ? FtpDataConnectionType.PASVEX : FtpDataConnectionType.AutoPassive,
        };
        c.InternetProtocolVersions = _data.AddressFamily switch { IpFamily.IPv4 => FtpIpVersion.IPv4, IpFamily.IPv6 => FtpIpVersion.IPv6, _ => FtpIpVersion.ANY };
        c.TimeConversion = FtpDate.UTC;
        c.RetryAttempts = 0;
        c.SendHost = _data.FtpHost == AutoSwitch.On;
        c.SendHostDomain = _data.HostName;
        c.Noop = _data.FtpPingType != 0;
        c.NoopInterval = _data.FtpPingInterval * 1000;
        c.LogPassword = context.Config.Settings.LogSensitive;
        // The library's default is ASCII until the server advertises UTF-8, which would replace other letters by "?".
        client.Encoding = _data.Utf == AutoSwitch.On ? System.Text.Encoding.Latin1 : new System.Text.UTF8Encoding(false);
        var settings = context.Config.Settings;
        if (settings.ExternalIpAddress.Length > 0) c.AddressResolver = () => settings.ExternalIpAddress;
        if (settings.ActivePortRange.Split('-') is [var a, var b] && int.TryParse(a, out var first) && int.TryParse(b, out var last) && last >= first)
            c.ActivePorts = Enumerable.Range(first, last - first + 1);
        if (_data.TlsCertificateFile.Length > 0) c.ClientCertificates.Add(LoadCertificate(_data));
        client.LegacyLogger = (level, text) =>
        {
            if (level == FtpTraceLevel.Error) context.Log.Error(text);
            else if (text.StartsWith("Command:", StringComparison.Ordinal)) context.Log.Command(text[8..].Trim());
            else if (text.StartsWith("Response:", StringComparison.Ordinal)) context.Log.Reply(text[9..].Trim());
            else if (level != FtpTraceLevel.Verbose || settings.LogLevel > 0) context.Log.Info(text);
        };
        client.ValidateCertificate += (_, e) => e.Accept = e.PolicyErrors == System.Net.Security.SslPolicyErrors.None && _data.SshHostKey.Length == 0
            || CheckCertificateAsync(context, e.Certificate, e.PolicyErrors.ToString(), ct).GetAwaiter().GetResult();
    }

    internal static SslProtocols TlsVersions(SessionData data)
    {
#pragma warning disable SYSLIB0039, CA5397 // TLS 1.0 and 1.1 are offered only when the user lowers the minimum for an old server.
        var result = SslProtocols.None;
        foreach (var (version, protocol) in ((int, SslProtocols)[])[(10, SslProtocols.Tls), (11, SslProtocols.Tls11), (12, SslProtocols.Tls12), (13, SslProtocols.Tls13)])
            if (version >= data.MinTlsVersion && version <= data.MaxTlsVersion) result |= protocol;
#pragma warning restore SYSLIB0039, CA5397
        return result;
    }

    internal static X509Certificate2 LoadCertificate(SessionData data)
    {
        var file = Environment.ExpandEnvironmentVariables(data.TlsCertificateFile);
        if (Path.GetExtension(file).ToLowerInvariant() is ".pfx" or ".p12") return X509CertificateLoader.LoadPkcs12FromFile(file, data.Passphrase);
        using var pem = data.Passphrase.Length > 0 ? X509Certificate2.CreateFromEncryptedPemFile(file, data.Passphrase) : X509Certificate2.CreateFromPemFile(file);
        // Schannel cannot use ephemeral PEM keys, so round-trip through PKCS#12.
        return X509CertificateLoader.LoadPkcs12(pem.Export(X509ContentType.Pkcs12), null);
    }

    internal static Task<bool> CheckCertificateAsync(ConnectionContext context, X509Certificate? certificate, string problems, CancellationToken ct)
    {
        if (certificate == null) return Task.FromResult(false);
        var bytes = certificate.GetRawCertData();
        var fingerprint = string.Join(':', SHA256.HashData(bytes).Select(b => b.ToString("x2")));
        var details = $"Subject: {certificate.Subject}\nIssuer: {certificate.Issuer}\nValid: {certificate.GetEffectiveDateString()} - {certificate.GetExpirationDateString()}\nProblem: {problems}";
        return context.CheckTrustAsync(context.Data.HostName, context.Data.PortNumber, "TLS certificate", fingerprint, details, context.Data.SshHostKey, ct);
    }

    /// <summary>A line break in a name would end the command, and what follows it would be a command of its own.</summary>
    private static void CheckLine(string text)
    {
        if (text.AsSpan().IndexOfAny('\r', '\n', '\0') >= 0) throw new FileSystemException("FTP cannot send names or commands with line breaks.");
    }

    private async Task<T> Run<T>(string path, Func<AsyncFtpClient, Task<T>> action, CancellationToken ct)
    {
        CheckLine(path);
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            // Taking an old reply for a new one could make a failed command look successful. Only a new connection rules that out.
            if (_outOfStep) { context.Log.Info("Connecting again, because the last operation was interrupted."); await ConnectAsync(ct).ConfigureAwait(false); }
            return await action(Client).ConfigureAwait(false);
        }
        catch (Exception e)
        {
            var known = Translate(e, path, ct);
            _outOfStep |= known is OperationCanceledException or ConnectionLostException || Innermost(e) is not (FtpCommandException or FtpMissingObjectException or FileSystemException);
            throw known;
        }
        finally { _gate.Release(); }
    }

    private Task Run(string path, Func<AsyncFtpClient, Task> action, CancellationToken ct) => Run(path, async c => { await action(c).ConfigureAwait(false); return true; }, ct);

    private static Exception Innermost(Exception e)
    {
        while (e is FtpException and not FtpCommandException && e.InnerException != null) e = e.InnerException;
        return e;
    }

    private Exception Translate(Exception e, string path, CancellationToken ct)
    {
        if (e is OperationCanceledException || ct.IsCancellationRequested) return e is OperationCanceledException ? e : new OperationCanceledException(ct);
        var inner = Innermost(e);
        return inner switch
        {
            FileSystemException => inner,
            FtpMissingObjectException => new RemoteFileNotFoundException(path, e),
            FtpCommandException { CompletionCode: "550" } c when c.Message.Contains("No such", StringComparison.OrdinalIgnoreCase) || c.Message.Contains("not found", StringComparison.OrdinalIgnoreCase) => new RemoteFileNotFoundException(path, e),
            FtpCommandException { CompletionCode: "421" } => new ConnectionLostException("The server closed the connection.", e),
            FtpCommandException c => new FileSystemException($"{c.Message} ('{path}')", e),
            IOException or TimeoutException or System.Net.Sockets.SocketException => new ConnectionLostException("The connection to the server was lost.", e),
            FtpException => new FileSystemException($"{inner.Message} ('{path}')", e),
            _ => e,
        };
    }

    public override Task<string> GetHomeDirectoryAsync(CancellationToken ct = default) => Task.FromResult(_home);

    public override Task<IReadOnlyList<FileItem>> ListAsync(string directory, CancellationToken ct = default) => Run<IReadOnlyList<FileItem>>(directory, async c =>
    {
        var options = _data.FtpUseMlsd == AutoSwitch.Off ? FtpListOption.ForceList : FtpListOption.Auto;
        if (_data.FtpListAll != AutoSwitch.Off) options |= FtpListOption.AllFiles;
        // Changing into the folder first gives a clear error for missing ones: many servers list them as empty.
        try { await c.SetWorkingDirectory(directory, ct).ConfigureAwait(false); }
        catch (FtpCommandException e) when (e.CompletionCode == "550") { throw new RemoteFileNotFoundException(directory, e); }
        var items = await c.GetListing(directory, options, ct).ConfigureAwait(false);
        return [.. items.Where(i => i.Name is not ("." or "..")).Select(i => ToItem(i, directory))];
    }, ct);

    private FileItem ToItem(FtpListItem i, string directory)
    {
        var time = i.Modified > DateTime.UnixEpoch ? DateTime.SpecifyKind(i.Modified, DateTimeKind.Utc).AddHours(_data.TimeDifference) : (DateTime?)null;
        return new FileItem
        {
            Name = i.Name, FullPath = RemotePath.Combine(directory, i.Name),
            Kind = i.Type switch { FtpObjectType.Directory => FileKind.Directory, FtpObjectType.Link => FileKind.Link, _ => FileKind.File },
            LinkTarget = i.LinkTarget, LinkToDirectory = i.Type == FtpObjectType.Link && i.LinkObject?.Type == FtpObjectType.Directory,
            Size = i.Type == FtpObjectType.Directory ? 0 : Math.Max(0, i.Size), Modified = time,
            ModifiedPrecision = Client.HasFeature(FtpCapability.MLST) && _data.FtpUseMlsd != AutoSwitch.Off ? TimeSpan.FromSeconds(1)
                : time is { TimeOfDay.Ticks: 0 } ? TimeSpan.FromDays(1) : TimeSpan.FromMinutes(1),
            Permissions = Permissions.TryParse(i.RawPermissions ?? "", out var p) ? p : i.Chmod > 0 ? new Permissions(Convert.ToInt32(i.Chmod.ToString(), 8)) : null,
            Owner = i.RawOwner ?? "", Group = i.RawGroup ?? "", Hidden = IsHidden(i.Name),
        };
    }

    public override async Task<FileItem?> StatAsync(string path, CancellationToken ct = default)
    {
        if (path == "/") return new FileItem { Name = "/", FullPath = "/", Kind = FileKind.Directory };
        try { return (await ListAsync(RemotePath.GetDirectory(path), ct).ConfigureAwait(false)).FirstOrDefault(i => i.Name == RemotePath.GetFileName(path)); }
        catch (RemoteFileNotFoundException) { return null; }
    }

    public override Task CreateDirectoryAsync(string path, CancellationToken ct = default) => Command($"MKD {path}", path, ct);
    public override Task DeleteAsync(FileItem item, CancellationToken ct = default) => Command((item.Kind == FileKind.Directory ? "RMD " : "DELE ") + item.FullPath, item.FullPath, ct);

    private Task Command(string command, string path, CancellationToken ct) => Run(path, async c =>
    {
        var reply = await c.Execute(command, ct).ConfigureAwait(false);
        if (!reply.Success) throw new FtpCommandException(reply);
    }, ct);

    public override Task RenameAsync(string from, string to, CancellationToken ct = default) => Run(from, async c =>
    {
        CheckLine(to);
        try { await c.Rename(from, to, ct).ConfigureAwait(false); }
        catch (FtpCommandException) when (from != to)
        {
            // Some servers refuse to rename over an existing file.
            if (!await c.FileExists(to, ct).ConfigureAwait(false)) throw;
            await c.DeleteFile(to, ct).ConfigureAwait(false);
            await c.Rename(from, to, ct).ConfigureAwait(false);
        }
    }, ct);

    public override Task SetAttributesAsync(string path, AttributeChange change, CancellationToken ct = default) => Run(path, async c =>
    {
        if (change.Permissions is { } p) await c.Chmod(path, int.Parse(p.Octal), ct).ConfigureAwait(false);
        if (change.Modified is { } m && (c.HasFeature(FtpCapability.MFMT) || c.HasFeature(FtpCapability.MDTM)))
        {
            var command = c.HasFeature(FtpCapability.MFMT) ? "MFMT" : "MDTM";
            var reply = await c.Execute($"{command} {m.AddHours(-_data.TimeDifference):yyyyMMddHHmmss} {path}", ct).ConfigureAwait(false);
            if (!reply.Success) context.Log.Info("The server does not allow setting the modification time.");
        }
        if (change.Owner != null || change.Group != null) throw Unsupported("Changing the owner");
    }, ct);

    public override Task DownloadAsync(string path, Stream destination, long offset, CancellationToken ct = default) => Run(path, async c =>
    {
        if (!await c.DownloadStream(destination, path, offset, null!, ct, 0).ConfigureAwait(false)) throw new FileSystemException(L.F($"Could not download '{path}'."));
    }, ct);

    public override Task UploadAsync(Stream source, string path, long offset, long length, CancellationToken ct = default) => Run(path, async c =>
    {
        await using (var stream = offset > 0
            ? await c.OpenAppend(path, FtpDataType.Binary, offset, ct).ConfigureAwait(false)
            : await c.OpenWrite(path, FtpDataType.Binary, false, ct).ConfigureAwait(false))
            await source.CopyToAsync(stream, 1 << 16, ct).ConfigureAwait(false);
        var reply = await c.GetReply(ct).ConfigureAwait(false);
        if (!reply.Success) throw new FtpCommandException(reply);
    }, ct);

    public override Task<CommandResult> ExecuteAsync(string command, string? workingDirectory, CancellationToken ct = default) => Run(command, async c =>
    {
        var reply = await c.Execute(command, ct).ConfigureAwait(false);
        var text = $"{(string.IsNullOrEmpty(reply.InfoMessages) ? "" : reply.InfoMessages + "\n")}{reply.Code} {reply.Message}";
        return new CommandResult(reply.Success ? 0 : 1, reply.Success ? text : "", reply.Success ? "" : text);
    }, ct);

    public override Task<string> ChecksumAsync(string path, string algorithm, CancellationToken ct = default) => Run(path, async c =>
    {
        var kind = algorithm.ToLowerInvariant().Replace("-", "") switch { "md5" => FtpHashAlgorithm.MD5, "sha1" => FtpHashAlgorithm.SHA1, "sha256" => FtpHashAlgorithm.SHA256, "sha512" => FtpHashAlgorithm.SHA512, _ => throw Unsupported($"Checksum {algorithm}") };
        var hash = await c.GetChecksum(path, kind, ct).ConfigureAwait(false);
        return hash.IsValid ? hash.Value.ToLowerInvariant() : throw Unsupported($"Checksum {algorithm}");
    }, ct);

    public override Task KeepAliveAsync(CancellationToken ct = default) => Run("", c => c.Execute("NOOP", ct), ct);

    public override IReadOnlyList<InfoLine> GetInfo() => _client is not { } c ? [] :
    [
        new("Session protocol", Description), new("Server", c.ServerType.ToString()), new("System", c.SystemType ?? ""),
        new("TLS", c.IsEncrypted ? $"{c.SslProtocol}, {c.SslCipherSuite}" : "none"), new("Features", string.Join(", ", c.Capabilities)),
    ];

    public override async ValueTask DisposeAsync()
    {
        if (_client is not { } client) return;
        _client = null;
        try { await client.DisposeAsync().ConfigureAwait(false); }
        catch (Exception e) when (e is IOException or FtpException or TimeoutException or OperationCanceledException) { }
    }
}
