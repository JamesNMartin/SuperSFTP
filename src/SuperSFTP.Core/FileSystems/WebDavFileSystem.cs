using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Xml.Linq;
using SuperSFTP.Core.Config;
using SuperSFTP.Core.Files;

namespace SuperSFTP.Core.FileSystems;

public sealed class WebDavFileSystem(ConnectionContext context) : RemoteFileSystem
{
    private static readonly XNamespace Dav = "DAV:", Apache = "http://apache.org/dav/props/", Win32 = "urn:schemas-microsoft-com:";
    private static readonly HttpMethod PropFind = new("PROPFIND"), PropPatch = new("PROPPATCH"), MkCol = new("MKCOL"), Move = new("MOVE"), Copy = new("COPY"), Lock = new("LOCK"), Unlock = new("UNLOCK");
    private const string ListBody = """<?xml version="1.0" encoding="utf-8"?><propfind xmlns="DAV:"><prop><resourcetype/><getcontentlength/><getlastmodified/><displayname/><getetag/><lockdiscovery/><quota-available-bytes/><quota-used-bytes/></prop></propfind>""";

    private readonly SessionData _data = context.Data;
    private readonly Dictionary<string, string> _locks = [];
    private HttpClient? _http;
    private string _server = "";

    private HttpClient Http => _http ?? throw new ConnectionLostException("The session is not connected.");
    private Uri BaseUri => new($"{(_data.Ftps == TlsMode.None ? "http" : "https")}://{(_data.HostName.Contains(':') ? $"[{_data.HostName}]" : _data.HostName)}:{_data.PortNumber}");
    public override string Description => _data.Ftps == TlsMode.None ? "WebDAV" : "WebDAV over TLS";
    public override bool IsConnected => _http != null;
    public override Capability Capabilities => Capability.Rename | Capability.ServerCopy | Capability.SetModified | Capability.ResumeDownload | Capability.SpaceInfo | Capability.Locking | Capability.FileUrl | Capability.Concurrent;

    public override async Task ConnectAsync(CancellationToken ct = default)
    {
        _http?.Dispose();
        _http = null;
        var password = context.AcceptedPassword ?? _data.Password;
        var user = _data.UserName;
        for (var attempt = 0; ; attempt++)
        {
            var client = CreateClient(user, password, ct);
            var failed = true;
            try
            {
                using var response = await SendAsync(client, PropFind, _data.RemoteDirectory.Length > 0 ? _data.RemoteDirectory : "/", ct, r => { r.Headers.Add("Depth", "0"); r.Content = Xml(ListBody); }).ConfigureAwait(false);
                if (response.StatusCode == HttpStatusCode.Unauthorized)
                {
                    if (attempt >= 3 || context.Interaction is NoInteraction) throw new AuthenticationFailedException(L.F($"Authentication failed for {user}@{_data.HostName}."));
                    var prompts = user.Length == 0 ? (Prompt[])[new("Username:", true), new("Password:", false)] : [new("Password:", false)];
                    var answers = await context.Interaction.PromptAsync("Password", L.F($"Log in to {_data.HostName}"), prompts, ct).ConfigureAwait(false) ?? throw new OperationCanceledException("Login was cancelled.");
                    if (answers.Length == 2) user = _data.UserName = answers[0];
                    password = answers[^1];
                    continue;
                }
                if (!response.IsSuccessStatusCode && response.StatusCode != HttpStatusCode.NotFound) throw Failure(response, "/");
                _server = response.Headers.Server.ToString();
                if (context.Config.Settings.RememberPasswordForSession) context.AcceptedPassword = password;
                _http = client;
                failed = false;
                return;
            }
            finally { if (failed) client.Dispose(); }
        }
    }

    private HttpClient CreateClient(string user, string password, CancellationToken connectToken)
    {
        var handler = new SocketsHttpHandler
        {
            // The handler counts the certificate question too, so with a user present only reaching the server is limited.
            ConnectTimeout = context.Interaction is NoInteraction ? context.ConnectTimeout : Timeout.InfiniteTimeSpan, AllowAutoRedirect = false, UseCookies = true, ConnectCallback = Dialer.ForHttp(context),
            PooledConnectionIdleTimeout = TimeSpan.FromMinutes(2),
            Credentials = user.Length == 0 ? null : new CredentialCache
            {
                { BaseUri, "Digest", new NetworkCredential(user, password) }, { BaseUri, "Basic", new NetworkCredential(user, password) },
                { BaseUri, "NTLM", new NetworkCredential(user, password) }, { BaseUri, "Negotiate", new NetworkCredential(user, password) },
            },
            PreAuthenticate = true,
        };
        handler.SslOptions.EnabledSslProtocols = FtpFileSystem.TlsVersions(_data);
        handler.SslOptions.RemoteCertificateValidationCallback = (_, certificate, _, errors) => errors == System.Net.Security.SslPolicyErrors.None && _data.SshHostKey.Length == 0
            || FtpFileSystem.CheckCertificateAsync(context, certificate, errors.ToString(), connectToken).GetAwaiter().GetResult();
        if (_data.TlsCertificateFile.Length > 0) handler.SslOptions.ClientCertificates = [FtpFileSystem.LoadCertificate(_data)];
        return new HttpClient(WithProxy(handler, _data)) { BaseAddress = BaseUri, Timeout = Timeout.InfiniteTimeSpan };
    }

    /// <summary>Adds the proxy of the session, if any, to a handler.</summary>
    internal static HttpMessageHandler WithProxy(SocketsHttpHandler handler, SessionData data)
    {
        var kind = data.ProxyFor(data.HostName);
        if (kind == ProxyKind.None) return handler;
        handler.Proxy = CreateProxy(data);
        return kind == ProxyKind.Http && data.ProxyUsername.Length > 0 ? new ProxyLogin(handler, data) : handler;
    }

    /// <summary>
    /// Sends the name and password for the proxy with the first request. Waiting for the proxy to ask would use up the
    /// file that is being uploaded. Encrypted connections log in when they are opened, so nothing is added there.
    /// </summary>
    private sealed class ProxyLogin(HttpMessageHandler inner, SessionData data) : DelegatingHandler(inner)
    {
        private readonly AuthenticationHeaderValue _login = new("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes($"{data.ProxyUsername}:{data.ProxyPassword}")));

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.RequestUri?.Scheme == "http") request.Headers.ProxyAuthorization = _login;
            return base.SendAsync(request, ct);
        }
    }

    private static WebProxy CreateProxy(SessionData data)
    {
        var scheme = data.ProxyMethod switch
        {
            ProxyKind.Socks4 => "socks4", ProxyKind.Socks5 => "socks5", ProxyKind.Http => "http",
            _ => throw new FileSystemException("Telnet and command proxies work with SSH protocols only."),
        };
        return new WebProxy(new Uri($"{scheme}://{data.ProxyHost}:{data.ProxyPort}")) { Credentials = data.ProxyUsername.Length > 0 ? new NetworkCredential(data.ProxyUsername, data.ProxyPassword) : null };
    }

    private static StringContent Xml(string body) => new(body, Encoding.UTF8, "application/xml");
    private static string Encode(string path) => string.Join('/', path.Split('/').Select(Uri.EscapeDataString));

    private async Task<HttpResponseMessage> SendAsync(HttpClient client, HttpMethod method, string path, CancellationToken ct, Action<HttpRequestMessage>? configure = null)
    {
        var target = new Uri(BaseUri, Encode(path));
        for (var redirect = 0; ; redirect++)
        {
            using var request = new HttpRequestMessage(method, target);
            configure?.Invoke(request);
            if (_locks.TryGetValue(RemotePath.TrimEnd(path), out var token) && method != Unlock) request.Headers.TryAddWithoutValidation("If", $"(<{token}>)");
            context.Log.Command($"{method} {target.AbsolutePath}");
            try
            {
                var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
                context.Log.Reply($"{(int)response.StatusCode} {response.ReasonPhrase}");
                if ((int)response.StatusCode is not (301 or 302 or 307 or 308) || response.Headers.Location is not { } location || redirect >= 5) return response;
                var next = new Uri(target, location);
                if (next.Host != target.Host && !_data.WebDavCrossDomainRedirects) throw new FileSystemException(L.F($"The server redirects to another host ({next.Host}), which is disabled for this site."));
                if (target.Scheme == "https" && next.Scheme != "https") throw new FileSystemException("The server redirects to an unencrypted address.");
                response.Dispose();
                target = next;
            }
            catch (HttpRequestException e) { throw new ConnectionLostException(L.F($"Cannot reach {_data.HostName}. {(e.InnerException ?? e).Message}"), e); }
        }
    }

    private async Task<HttpResponseMessage> SendCheckedAsync(HttpMethod method, string path, CancellationToken ct, Action<HttpRequestMessage>? configure = null)
    {
        var response = await SendAsync(Http, method, path, ct, configure).ConfigureAwait(false);
        if (response.IsSuccessStatusCode && (response.StatusCode != HttpStatusCode.MultiStatus || method == PropFind)) return response;
        using (response) throw Failure(response, path);
    }

    private static FileSystemException Failure(HttpResponseMessage response, string path) => response.StatusCode switch
    {
        HttpStatusCode.NotFound or HttpStatusCode.Gone => new RemoteFileNotFoundException(path),
        HttpStatusCode.Unauthorized => new AuthenticationFailedException("The server no longer accepts the login."),
        HttpStatusCode.Forbidden => new FileSystemException(L.F($"Permission denied: '{path}'.")),
        HttpStatusCode.Locked => new FileSystemException(L.F($"'{path}' is locked.")),
        HttpStatusCode.Conflict => new FileSystemException(L.F($"The parent folder of '{path}' does not exist.")),
        HttpStatusCode.InsufficientStorage => new FileSystemException("There is not enough space on the server."),
        _ => new FileSystemException(L.F($"The server answered {(int)response.StatusCode} {response.ReasonPhrase} for '{path}'.")),
    };

    public override Task<string> GetHomeDirectoryAsync(CancellationToken ct = default) => Task.FromResult("/");

    private async Task<List<(string Path, FileItem Item, XElement Props)>> PropFindAsync(string path, int depth, CancellationToken ct)
    {
        using var response = await SendCheckedAsync(PropFind, path, ct, r => { r.Headers.Add("Depth", depth.ToString(CultureInfo.InvariantCulture)); r.Content = Xml(ListBody); }).ConfigureAwait(false);
        await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        XDocument document;
        // Entities could blow a small answer up until the memory is full.
        using var reader = System.Xml.XmlReader.Create(stream, new System.Xml.XmlReaderSettings { Async = true, DtdProcessing = System.Xml.DtdProcessing.Prohibit, XmlResolver = null });
        try { document = await XDocument.LoadAsync(reader, LoadOptions.None, ct).ConfigureAwait(false); }
        catch (System.Xml.XmlException e) { throw new FileSystemException(L.F($"The server sent an invalid listing for '{path}'."), e); }
        var result = new List<(string, FileItem, XElement)>();
        foreach (var entry in document.Descendants(Dav + "response"))
        {
            var href = entry.Element(Dav + "href")?.Value ?? "";
            if (Uri.TryCreate(href, UriKind.Absolute, out var absolute) && absolute.Scheme.StartsWith("http", StringComparison.Ordinal)) href = absolute.AbsolutePath;
            var full = RemotePath.TrimEnd(Uri.UnescapeDataString(href));
            var props = entry.Elements(Dav + "propstat").Where(p => p.Element(Dav + "status")?.Value.Contains("200") != false).Elements(Dav + "prop").FirstOrDefault() ?? new XElement(Dav + "prop");
            var folder = props.Element(Dav + "resourcetype")?.Element(Dav + "collection") != null;
            var stamp = props.Element(Win32 + "Win32LastModifiedTime")?.Value ?? props.Element(Dav + "getlastmodified")?.Value;
            var name = RemotePath.GetFileName(full);
            result.Add((full, new FileItem
            {
                Name = name, FullPath = full, Kind = folder ? FileKind.Directory : FileKind.File, Hidden = IsHidden(name),
                Size = long.TryParse(props.Element(Dav + "getcontentlength")?.Value, out var size) && !folder ? size : 0,
                Modified = DateTimeOffset.TryParse(stamp, CultureInfo.InvariantCulture, DateTimeStyles.None, out var time) ? time.UtcDateTime.AddHours(_data.TimeDifference) : null,
                ETag = props.Element(Dav + "getetag")?.Value,
                Owner = props.Element(Dav + "lockdiscovery")?.Descendants(Dav + "owner").FirstOrDefault()?.Value.Trim() ?? "",
            }, props));
        }
        return result;
    }

    public override async Task<IReadOnlyList<FileItem>> ListAsync(string directory, CancellationToken ct = default)
    {
        var self = RemotePath.TrimEnd(directory);
        var entries = await PropFindAsync(RemotePath.WithSlash(directory), 1, ct).ConfigureAwait(false);
        return [.. entries.Where(e => e.Path != self && e.Item.Name.Length > 0).Select(e => e.Item with { FullPath = RemotePath.Combine(directory, e.Item.Name) })];
    }

    public override async Task<FileItem?> StatAsync(string path, CancellationToken ct = default)
    {
        try { return (await PropFindAsync(path, 0, ct).ConfigureAwait(false)).FirstOrDefault().Item is { } item ? item with { FullPath = RemotePath.TrimEnd(path) } : null; }
        catch (RemoteFileNotFoundException) { return null; }
    }

    public override async Task CreateDirectoryAsync(string path, CancellationToken ct = default) { using var _ = await SendCheckedAsync(MkCol, RemotePath.WithSlash(path), ct).ConfigureAwait(false); }
    public override async Task DeleteAsync(FileItem item, CancellationToken ct = default) { using var _ = await SendCheckedAsync(HttpMethod.Delete, item.IsDirectory ? RemotePath.WithSlash(item.FullPath) : item.FullPath, ct).ConfigureAwait(false); }

    private async Task MoveOrCopyAsync(HttpMethod method, string from, string to, CancellationToken ct)
    {
        using var _ = await SendCheckedAsync(method, from, ct, r =>
        {
            r.Headers.Add("Destination", new Uri(BaseUri, Encode(to)).AbsoluteUri);
            r.Headers.Add("Overwrite", "T");
        }).ConfigureAwait(false);
    }

    public override async Task RenameAsync(string from, string to, CancellationToken ct = default)
    {
        // Apache wants the trailing slash on folders, and redirects a MOVE without it.
        var folder = (await StatAsync(from, ct).ConfigureAwait(false))?.IsDirectory == true;
        await MoveOrCopyAsync(Move, folder ? RemotePath.WithSlash(from) : from, folder ? RemotePath.WithSlash(to) : to, ct).ConfigureAwait(false);
    }

    public override Task CopyAsync(FileItem source, string to, CancellationToken ct = default) => MoveOrCopyAsync(Copy, source.FullPath, to, ct);

    public override async Task SetAttributesAsync(string path, AttributeChange change, CancellationToken ct = default)
    {
        if (change.Permissions != null || change.Owner != null || change.Group != null) throw Unsupported("Changing permissions");
        if (change.Modified is not { } m) return;
        // Servers disagree on how clients may set times. Set the common properties and accept a refusal: it is best effort.
        var body = new XDocument(new XElement(Dav + "propertyupdate", new XElement(Dav + "set", new XElement(Dav + "prop",
            new XElement(Dav + "getlastmodified", m.AddHours(-_data.TimeDifference).ToString("R", CultureInfo.InvariantCulture)),
            new XElement(Win32 + "Win32LastModifiedTime", m.AddHours(-_data.TimeDifference).ToString("R", CultureInfo.InvariantCulture))))));
        using var _ = await SendAsync(Http, PropPatch, path, ct, r => r.Content = Xml(body.ToString(SaveOptions.DisableFormatting))).ConfigureAwait(false);
    }

    public override async Task DownloadAsync(string path, Stream destination, long offset, CancellationToken ct = default)
    {
        using var response = await SendCheckedAsync(HttpMethod.Get, path, ct, r => { if (offset > 0) r.Headers.Range = new RangeHeaderValue(offset, null); }).ConfigureAwait(false);
        if (offset > 0 && response.StatusCode != HttpStatusCode.PartialContent) throw new FileSystemException("The server does not support resuming downloads.");
        try
        {
            await using var source = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            await source.CopyToAsync(destination, 1 << 17, ct).ConfigureAwait(false);
        }
        catch (Exception e) when (e is HttpIOException or HttpRequestException) { throw new ConnectionLostException("The connection to the server was lost.", e); }
    }

    public override async Task UploadAsync(Stream source, string path, long offset, long length, CancellationToken ct = default)
    {
        if (offset > 0) throw Unsupported("Resuming uploads");
        // Authenticate with a cheap request first: a challenge after the body was sent would need the body again.
        using (await SendAsync(Http, HttpMethod.Head, path, ct).ConfigureAwait(false)) { }
        using var _ = await SendCheckedAsync(HttpMethod.Put, path, ct, r =>
        {
            r.Content = new StreamContent(source, 1 << 17);
            r.Content.Headers.ContentLength = length;
        }).ConfigureAwait(false);
    }

    public override async Task<SpaceInfo?> GetSpaceAsync(string path, CancellationToken ct = default)
    {
        var props = (await PropFindAsync(path, 0, ct).ConfigureAwait(false)).FirstOrDefault().Props;
        return long.TryParse(props?.Element(Dav + "quota-available-bytes")?.Value, out var free) && long.TryParse(props?.Element(Dav + "quota-used-bytes")?.Value, out var used)
            ? new SpaceInfo(free + used, free, free) : null;
    }

    public override async Task LockAsync(string path, bool locked, CancellationToken ct = default)
    {
        var key = RemotePath.TrimEnd(path);
        if (!locked)
        {
            if (!_locks.TryGetValue(key, out var token)) throw new FileSystemException(L.F($"'{path}' was not locked by this session."));
            using var __ = await SendCheckedAsync(Unlock, path, ct, r => r.Headers.TryAddWithoutValidation("Lock-Token", $"<{token}>")).ConfigureAwait(false);
            _locks.Remove(key);
            return;
        }
        var body = new XDocument(new XElement(Dav + "lockinfo", new XElement(Dav + "lockscope", new XElement(Dav + "exclusive")), new XElement(Dav + "locktype", new XElement(Dav + "write")), new XElement(Dav + "owner", _data.UserName)));
        using var response = await SendCheckedAsync(Lock, path, ct, r => { r.Headers.Add("Timeout", "Infinite, Second-86400"); r.Content = Xml(body.ToString()); }).ConfigureAwait(false);
        if (response.Headers.TryGetValues("Lock-Token", out var tokens)) _locks[key] = tokens.First().Trim('<', '>');
    }

    public override string? GetPublicUrl(string path, TimeSpan validity) => new Uri(BaseUri, Encode(path)).AbsoluteUri;
    public override IReadOnlyList<InfoLine> GetInfo() => [new("Session protocol", Description), new("Server", _server)];
    public override Task KeepAliveAsync(CancellationToken ct = default) => PropFindAsync("/", 0, ct);

    public override ValueTask DisposeAsync() { _http?.Dispose(); _http = null; return ValueTask.CompletedTask; }
}
