using Renci.SshNet;
using Renci.SshNet.Common;
using SuperSFTP.Core.Config;

namespace SuperSFTP.Core.FileSystems;

/// <summary>Builds authenticated SSH connections for a session: proxy, tunnel, algorithms, keys, agent and prompts.</summary>
internal sealed partial class SshConnector(ConnectionContext context) : IAsyncDisposable
{
    private readonly SessionData _data = context.Data;
    private SshClient? _tunnelClient;
    private ForwardedPortLocal? _tunnelPort;
    private ConnectionRelay? _relay;
    private bool _passwordTried;
    private string? _address;

    /// <summary>Connects a client, translating failures. A rejected host key is reported as such rather than as a protocol error.</summary>
    public async Task<T> ConnectAsync<T>(Func<ConnectionInfo, T> create, CancellationToken ct) where T : BaseClient
    {
        var (host, port) = await PrepareRouteAsync(ct).ConfigureAwait(false);
        for (var attempt = 0; ; attempt++)
        {
            var info = BuildInfo(host, port, _data.UserName, _data.Password, _data.PublicKeyFile, _data.Passphrase, useProxy: true, ct, retry: attempt > 0);
            if (_data.AgentFwd) AgentForwarding.Prepare();
            var client = create(info);
            try
            {
                await ConnectClientAsync(client, _data.HostName, _data.PortNumber, _data.SshHostKey, ct).ConfigureAwait(false);
                if (_data.AgentFwd && client is not SftpClient)
                {
                    if (SshAgent.Find() is { } agent) AgentForwarding.Attach(client, agent, context.Log);
                    else context.Log.Info("SSH agent forwarding is not possible, because no agent is running.");
                }
                return client;
            }
            catch (AuthenticationFailedException) when (attempt < 2 && context.Interaction is not NoInteraction && _passwordTried)
            {
                client.Dispose();
                context.AcceptedPassword = null;
                context.Log.Error("Access denied.");
            }
            catch { client.Dispose(); throw; }
        }
    }

    private async Task ConnectClientAsync(BaseClient client, string host, int port, string expectedKey, CancellationToken ct)
    {
        string? rejected = null;
        client.HostKeyReceived += (_, e) =>
        {
            var fingerprint = $"{e.HostKeyName} {e.KeyLength} SHA256:{e.FingerPrintSHA256}";
            var details = $"MD5: {e.FingerPrintMD5}";
            e.CanTrust = context.CheckTrustAsync(host, port, "SSH host key", fingerprint, details, expectedKey, ct).GetAwaiter().GetResult();
            if (!e.CanTrust) rejected = fingerprint;
        };
        // The algorithms are offered only after this, so the version of the server can still decide about them.
        client.ServerIdentificationReceived += (_, e) => { context.Log.Info($"Server version: {e.SshIdentification}"); WorkAround(client.ConnectionInfo, e.SshIdentification.SoftwareVersion ?? ""); };
        if (_data.PingType != PingKind.Off && _data.PingInterval > 0 && _data.BugIgnore2 != Workaround.On) client.KeepAliveInterval = TimeSpan.FromSeconds(_data.PingInterval);
        try
        {
            context.Log.Info($"Connecting to {host}:{port} ...");
            await ConnectInTimeAsync(client, ct).ConfigureAwait(false);
            context.Log.Info($"Authenticated. Cipher {client.ConnectionInfo.CurrentServerEncryption}, key exchange {client.ConnectionInfo.CurrentKeyExchangeAlgorithm}.");
        }
        catch (Exception e) when (e is SshException or System.Net.Sockets.SocketException or InvalidOperationException or ProxyException or IOException)
        {
            if (rejected != null) throw new FileSystemException(L.F($"The host key of {host} was not accepted: {rejected}"), e);
            ct.ThrowIfCancellationRequested();
            throw e switch
            {
                SshAuthenticationException or SshPassPhraseNullOrEmptyException => new AuthenticationFailedException(L.F($"Authentication failed for {client.ConnectionInfo.Username}@{host}. {e.Message}"), e),
                _ => Unreachable(host, port, e),
            };
        }
    }

    /// <summary>
    /// The library limits each step of the login, including the time the user takes to answer. So its own limit is lifted
    /// until the connection stands, and time is counted here only while no question is open.
    /// </summary>
    private async Task ConnectInTimeAsync(BaseClient client, CancellationToken ct)
    {
        var limit = client.ConnectionInfo.Timeout;
        client.ConnectionInfo.Timeout = TimeSpan.FromHours(1);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var connecting = Task.Run(() => client.ConnectAsync(stop.Token), CancellationToken.None);
        var tick = TimeSpan.FromMilliseconds(250);
        var waited = TimeSpan.Zero;
        while (await Task.WhenAny(connecting, Task.Delay(tick, CancellationToken.None)).ConfigureAwait(false) != connecting)
        {
            waited = context.IsAsking ? TimeSpan.Zero : waited + tick;
            if (waited < limit && !ct.IsCancellationRequested) continue;
            await stop.CancelAsync().ConfigureAwait(false);
            _ = connecting.ContinueWith(t => { _ = t.Exception; client.Dispose(); }, TaskScheduler.Default);
            ct.ThrowIfCancellationRequested();
            throw new SshOperationTimeoutException("The server did not respond in time.");
        }
        await connecting.ConfigureAwait(false);
        client.ConnectionInfo.Timeout = limit;
    }

    private static ConnectionLostException Unreachable(string host, int port, Exception e) => new(e is System.Net.Sockets.SocketException socket ? socket.SocketErrorCode switch
    {
        System.Net.Sockets.SocketError.HostNotFound => $"Host '{host}' does not exist.",
        System.Net.Sockets.SocketError.ConnectionRefused => $"{host} refused the connection on port {port}.",
        _ => $"Cannot connect to {host}:{port}. {e.Message}",
    } : $"Cannot connect to {host}:{port}. {e.Message}", e);

    private async Task<(string Host, int Port)> PrepareRouteAsync(CancellationToken ct)
    {
        if (_data.Tunnel)
        {
            if (_tunnelPort is { IsStarted: true } && _tunnelClient is { IsConnected: true }) return ("127.0.0.1", (int)_tunnelPort.BoundPort);
            _tunnelPort?.Dispose();
            _tunnelClient?.Dispose();
            var info = BuildInfo(_data.TunnelHostName, _data.TunnelPortNumber, _data.TunnelUserName.Length > 0 ? _data.TunnelUserName : _data.UserName,
                _data.TunnelPassword, _data.TunnelPublicKeyFile, _data.TunnelPassphrase, useProxy: true, ct, retry: false, isTunnel: true);
            _tunnelClient = new SshClient(info);
            await ConnectClientAsync(_tunnelClient, _data.TunnelHostName, _data.TunnelPortNumber, _data.TunnelHostKey, ct).ConfigureAwait(false);
            _tunnelPort = new ForwardedPortLocal("127.0.0.1", (uint)_data.TunnelLocalPortNumber, _data.HostName, (uint)_data.PortNumber);
            _tunnelClient.AddForwardedPort(_tunnelPort);
            _tunnelPort.Start();
            context.Log.Info($"Tunnel through {_data.TunnelHostName} is open on local port {_tunnelPort.BoundPort}.");
            return ("127.0.0.1", (int)_tunnelPort.BoundPort);
        }
        if (_data.ProxyFor(_data.HostName) is ProxyKind.Telnet or ProxyKind.Command)
        {
            _relay ??= new ConnectionRelay(_data, _data.HostName, _data.PortNumber);
            return ("127.0.0.1", _relay.LocalPort);
        }
        if (_data.ProxyFor(_data.HostName) != ProxyKind.None) return (_data.HostName, _data.PortNumber);
        if (_relay != null) return ("127.0.0.1", _relay.LocalPort);
        try
        {
            _address ??= (await Dialer.ChooseAsync(_data.HostName, _data.PortNumber, _data.AddressFamily, context.ConnectTimeout, ct).ConfigureAwait(false))?.ToString() ?? _data.HostName;
            if (_data.BugDropStart != Workaround.On) return (_address, _data.PortNumber);
            _relay = new ConnectionRelay(_data, _address, _data.PortNumber, direct: true);
            return ("127.0.0.1", _relay.LocalPort);
        }
        catch (System.Net.Sockets.SocketException e) { throw Unreachable(_data.HostName, _data.PortNumber, e); }
    }

    private ConnectionInfo BuildInfo(string host, int port, string user, string password, string keyFile, string passphrase,
        bool useProxy, CancellationToken ct, bool retry, bool isTunnel = false)
    {
        string[]? Ask(string title, string instructions, params Prompt[] prompts) =>
            context.AskAsync(i => i.PromptAsync(title, instructions, prompts, ct)).GetAwaiter().GetResult();

        if (user.Length == 0)
        {
            user = Ask("Username", L.F($"Log in to {(isTunnel ? host : _data.HostName)}"), new Prompt("Username:", true))?[0] ?? throw new OperationCanceledException("Login was cancelled.");
            if (!isTunnel) _data.UserName = user;
        }
        if (!isTunnel && context.AcceptedPassword != null) password = context.AcceptedPassword;
        var label = $"{user}@{(isTunnel ? host : _data.HostName)}";
        var passwordUsed = retry || password.Length == 0;
        string GetPassword()
        {
            if (passwordUsed)
            {
                password = Ask("Password", L.F($"Enter the password for {label}"), new Prompt("Password:", false))?[0] ?? throw new OperationCanceledException("Login was cancelled.");
                if (!isTunnel && context.Config.Settings.RememberPasswordForSession) context.AcceptedPassword = password;
            }
            passwordUsed = true;
            if (!isTunnel) _passwordTried = true;
            return password;
        }

        string GetNewPassword()
        {
            var changed = !isTunnel && _data.NewPassword.Length > 0 ? _data.NewPassword
                : Ask("New password", L.F($"The server requires a new password for {label}"), new Prompt("New password:", false))?[0] ?? throw new OperationCanceledException("Login was cancelled.");
            if (!isTunnel) context.AcceptedPassword = changed;
            return changed;
        }

        var methods = new List<AuthenticationMethod> { new NoneAuthenticationMethod(user) };
        if (_data.AuthGSSAPI) methods.Add(new GssApiMethod(user, isTunnel ? host : _data.HostName, _data.GSSAPIFwdTGT, context.Log.Info));
        var keys = new List<IPrivateKeySource>();
        if (keyFile.Length > 0) keys.Add(LoadKey(keyFile, passphrase, _data.DetachedCertificate, p => Ask("Key passphrase", L.F($"Passphrase for key '{Path.GetFileName(p)}'"), new Prompt("Passphrase:", false))?[0]));
        if (_data.TryAgent) keys.AddRange(SshAgent.GetKeys(context.Log));
        if (keys.Count > 0) methods.Add(new PrivateKeyAuthenticationMethod(user, [.. keys]));
        methods.Add(new LazyPasswordMethod(user, GetPassword, GetNewPassword).Method);
        if (_data.AuthKI)
        {
            var interactive = new KeyboardInteractiveAuthenticationMethod(user);
            interactive.AuthenticationPrompt += (_, e) =>
            {
                if (e.Prompts.Count == 0) return;
                if (_data.AuthKIPassword && e.Prompts.Count == 1 && !e.Prompts[0].IsEchoed && !passwordUsed) { e.Prompts[0].Response = GetPassword(); return; }
                if (!isTunnel) _passwordTried = true;
                var answers = Ask("Server prompt", e.Instruction.Length > 0 ? e.Instruction : L.F($"Log in as {label}"), [.. e.Prompts.Select(p => new Prompt(p.Request, p.IsEchoed))])
                    ?? throw new OperationCanceledException("Login was cancelled.");
                for (var i = 0; i < answers.Length; i++) e.Prompts[i].Response = answers[i];
            };
            // Interactive first when there is no stored password: it is what OTP and PAM servers expect.
            methods.Insert(password.Length > 0 ? methods.Count : methods.Count - 1, interactive);
        }

        var proxy = !useProxy || (isTunnel && _data.ProxyMethod is ProxyKind.Telnet or ProxyKind.Command) || (!isTunnel && _data.Tunnel)
            ? ProxyTypes.None
            : _data.ProxyFor(host) switch { ProxyKind.Socks4 => ProxyTypes.Socks4, ProxyKind.Socks5 => ProxyTypes.Socks5, ProxyKind.Http => ProxyTypes.Http, _ => ProxyTypes.None };
        var info = proxy == ProxyTypes.None
            ? new ConnectionInfo(host, port, user, [.. methods])
            : new ConnectionInfo(host, port, user, proxy, _data.ProxyHost, _data.ProxyPort, _data.ProxyUsername, _data.ProxyPassword, [.. methods]);
        info.Timeout = context.ConnectTimeout;
        info.MaxSessions = 10;
        if (_data.Compression && info.CompressionAlgorithms.TryGetValue("zlib@openssh.com", out var zlib))
        {
            info.CompressionAlgorithms.Remove("zlib@openssh.com");
            info.CompressionAlgorithms.Insert(0, "zlib@openssh.com", zlib);
        }
        OrderCiphers(info);
        OrderKeyExchange(info);
        info.AuthenticationBanner += (_, e) => { context.Log.Info(e.BannerMessage); context.Interaction.Banner(e.BannerMessage); };
        return info;
    }

    /// <summary>Leaves out of the offer what the server is known, or said, to stumble over.</summary>
    private void WorkAround(ConnectionInfo info, string server)
    {
        static void Keep<T>(IOrderedDictionary<string, T> algorithms, Func<string, bool> wanted)
        {
            var unwanted = algorithms.Keys.Where(k => !wanted(k)).ToList();
            if (unwanted.Count < algorithms.Count) foreach (var k in unwanted) algorithms.Remove(k);
        }
        if (_data.BugOldGex2 == Workaround.On || (_data.BugOldGex2 == Workaround.Auto && OldGroupExchange().IsMatch(server)))
        {
            context.Log.Info("Key exchange with negotiated groups is left out, since the server only knows an early form of it.");
            Keep(info.KeyExchangeAlgorithms, k => !k.Contains("group-exchange"));
        }
        if (_data.BugFilterKexinit != Workaround.On) return;
        context.Log.Info("Only common algorithms are offered, since the server cannot read long lists.");
        Keep(info.KeyExchangeAlgorithms, k => k is "curve25519-sha256" or "ecdh-sha2-nistp256" or "diffie-hellman-group-exchange-sha256" or "diffie-hellman-group14-sha256" or "diffie-hellman-group14-sha1" or "diffie-hellman-group1-sha1");
        Keep(info.Encryptions, k => k is "aes256-ctr" or "aes128-ctr" or "aes256-cbc" or "aes128-cbc" or "3des-cbc");
        Keep(info.HmacAlgorithms, k => k is "hmac-sha2-256" or "hmac-sha1");
        Keep(info.HostKeyAlgorithms, k => k is "ssh-ed25519" or "ecdsa-sha2-nistp256" or "rsa-sha2-256" or "ssh-rsa");
    }

    [System.Text.RegularExpressions.GeneratedRegex(@"^OpenSSH_2\.[235]")] private static partial System.Text.RegularExpressions.Regex OldGroupExchange();

    /// <summary>Applies the cipher list: earlier is preferred, everything after WARN is disabled.</summary>
    private void OrderCiphers(ConnectionInfo info)
    {
        Reorder(info.Encryptions, _data.Cipher, CipherGroup);
        // CBC lets an attacker on the line learn parts of the text (CVE-2008-5161), so it is only for servers that know nothing better.
        foreach (var old in info.Encryptions.Where(a => a.Key.EndsWith("-cbc", StringComparison.Ordinal)).ToList())
        {
            info.Encryptions.Remove(old.Key);
            info.Encryptions.Add(old.Key, old.Value);
        }
    }

    private static Func<string, bool> CipherGroup(string group) => group switch
    {
        "aes" => n => n.StartsWith("aes", StringComparison.Ordinal) && !n.Contains("gcm"),
        "aesgcm" => n => n.Contains("gcm"), "chacha20" => n => n.StartsWith("chacha20", StringComparison.Ordinal), "3des" => n => n.StartsWith("3des", StringComparison.Ordinal), _ => _ => false,
    };

    private void OrderKeyExchange(ConnectionInfo info)
    {
        // The group of 1024 bits can be broken with enough effort (CVE-2015-4000), so only a site that names it uses it.
        if (_data.KEX.Length == 0) info.KeyExchangeAlgorithms.Remove("diffie-hellman-group1-sha1");
        Reorder(info.KeyExchangeAlgorithms, _data.KEX, KeyExchangeGroup);
    }

    private static Func<string, bool> KeyExchangeGroup(string group) => group switch
    {
        "mlkem-curve25519" => n => n.StartsWith("mlkem", StringComparison.Ordinal), "ntru-curve25519" => n => n.StartsWith("sntrup", StringComparison.Ordinal),
        "ecdh" => n => n.StartsWith("ecdh", StringComparison.Ordinal) || n.StartsWith("curve25519", StringComparison.Ordinal),
        "dh-gex-sha1" => n => n.Contains("group-exchange"), "dh-group14-sha1" => n => n.Contains("group14"), "dh-group16-sha512" => n => n.Contains("group16"),
        "dh-group18-sha512" => n => n.Contains("group18"), "dh-group1-sha1" => n => n.EndsWith("group1-sha1", StringComparison.Ordinal), _ => _ => false,
    };

    private static void Reorder<T>(IOrderedDictionary<string, T> algorithms, string preference, Func<string, Func<string, bool>> group)
    {
        if (preference.Length == 0) return;
        var ordered = new List<KeyValuePair<string, T>>();
        foreach (var name in preference.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            if (name == "WARN") break;
            var match = group(name.ToLowerInvariant());
            ordered.AddRange(algorithms.Where(a => match(a.Key) && !ordered.Exists(o => o.Key == a.Key)));
        }
        if (ordered.Count == 0) return;
        algorithms.Clear();
        foreach (var (key, value) in ordered) algorithms.Add(key, value);
    }

    private static PrivateKeyFile WithCertificate(string file, string passphrase, string certificate)
    {
        if (!File.Exists(certificate)) throw new AuthenticationFailedException(L.F($"Certificate file '{certificate}' does not exist."));
        var key = SshKeyFile.Load(file, passphrase.Length > 0 ? passphrase : null);
        key.SetCertificate(certificate);
        return key.ToLoginKey();
    }

    private PrivateKeyFile LoadKey(string file, string passphrase, string certificate, Func<string, string?> ask)
    {
        // "@" and hexadecimal digits: the key itself, which programs may pass.
        byte[]? inMemory = null;
        if (file.StartsWith('@'))
        {
            try { inMemory = Convert.FromHexString(file.AsSpan(1)); }
            catch (FormatException e) { throw new AuthenticationFailedException(L.F($"Cannot use private key '{"@"}'. {e.Message}"), e); }
            file = "@";
        }
        else file = Environment.ExpandEnvironmentVariables(file);
        if (inMemory == null && !File.Exists(file)) throw new AuthenticationFailedException(L.F($"Private key file '{file}' does not exist."));
        if (context.AcceptedPassphrase is { } accepted) passphrase = accepted;
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                var key = inMemory != null ? new PrivateKeyFile(new MemoryStream(inMemory), passphrase) : certificate.Length > 0 ? WithCertificate(file, passphrase, Environment.ExpandEnvironmentVariables(certificate)) : SshKeyFile.HoldsCertificate(file) ? SshKeyFile.Load(file, passphrase).ToLoginKey() : new PrivateKeyFile(file, passphrase);
                if (context.Config.Settings.RememberPasswordForSession && passphrase.Length > 0) context.AcceptedPassphrase = passphrase;
                return key;
            }
            catch (Exception e) when (e is SshException or InvalidOperationException or System.Security.Cryptography.CryptographicException or ArgumentException or NotSupportedException or PassphraseException or FormatException)
            {
                var needsPassphrase = e is SshPassPhraseNullOrEmptyException or PassphraseException || (e is not FormatException && passphrase.Length > 0);
                if (!needsPassphrase || attempt >= 3) throw new AuthenticationFailedException(L.F($"Cannot use private key '{file}'. {e.Message}"), e);
                passphrase = ask(file) ?? throw new OperationCanceledException("Login was cancelled.");
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        _tunnelPort?.Dispose();
        _tunnelClient?.Dispose();
        if (_relay != null) await _relay.DisposeAsync().ConfigureAwait(false);
    }

    /// <summary>
    /// Password authentication that asks only when the server gets that far. SSH.NET's own method needs the
    /// password up front, so this answers the "password" method through a derived class.
    /// </summary>
    private sealed class LazyPasswordMethod(string user, Func<string> password, Func<string> newPassword)
    {
        public AuthenticationMethod Method { get; } = new Lazy(user, password, newPassword);

        private sealed class Lazy(string user, Func<string> password, Func<string> newPassword) : AuthenticationMethod(user)
        {
            private PasswordAuthenticationMethod? _inner;
            public override string Name => "password";
            public override AuthenticationResult Authenticate(Renci.SshNet.Session session)
            {
                if (_inner == null)
                {
                    _inner = new PasswordAuthenticationMethod(Username, password());
                    _inner.PasswordExpired += (_, e) => e.NewPassword = System.Text.Encoding.UTF8.GetBytes(newPassword());
                }
                var result = _inner.Authenticate(session);
                AllowedAuthentications = _inner.AllowedAuthentications;
                return result;
            }
            protected override void Dispose(bool disposing) { if (disposing) _inner?.Dispose(); base.Dispose(disposing); }
        }
    }
}
