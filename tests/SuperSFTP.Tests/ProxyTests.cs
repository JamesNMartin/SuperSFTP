using System.Net;
using System.Net.Sockets;
using System.Text;
using SuperSFTP.Core;
using SuperSFTP.Core.Config;
using SuperSFTP.Core.FileSystems;
using SuperSFTP.Core.Scripting;
using SuperSFTP.Core.Transfer;
using Xunit;

namespace SuperSFTP.Tests;

/// <summary>A small proxy on a loopback port that understands all kinds and asks for a name and password.</summary>
internal sealed class TestProxy : IDisposable
{
    public const string User = "proxyuser", Secret = "proxy-secret";
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private int _connections;
    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;
    public int Connections => _connections;

    public TestProxy() { _listener.Start(); _ = AcceptAsync(); }
    public void Dispose() => _listener.Stop();

    private async Task AcceptAsync()
    {
        try { while (true) _ = ServeAsync(await _listener.AcceptTcpClientAsync()); }
        catch (Exception e) when (e is SocketException or ObjectDisposedException) { }
    }

    private async Task ServeAsync(TcpClient client)
    {
        using (client)
        {
            try
            {
                var s = client.GetStream();
                var first = await ReadAsync(s, 1);
                var (host, port, forward) = first[0] switch { 4 => await Socks4Async(s), 5 => await Socks5Async(s), _ => await TextAsync(s, first[0]) };
                using var target = new TcpClient();
                // Windows takes two seconds to find that nothing listens on ::1.
                await target.ConnectAsync(host == "localhost" ? "127.0.0.1" : host, port);
                Interlocked.Increment(ref _connections);
                var t = target.GetStream();
                await t.WriteAsync(forward);
                await Task.WhenAny(s.CopyToAsync(t), t.CopyToAsync(s));
            }
            catch (Exception e) when (e is IOException or SocketException or ObjectDisposedException) { }
        }
    }

    private static async Task<byte[]> ReadAsync(Stream s, int count) { var b = new byte[count]; await s.ReadExactlyAsync(b); return b; }
    private static async Task<string> ReadUntilAsync(Stream s, string end, string start = "")
    {
        var text = new StringBuilder(start);
        while (!text.ToString().EndsWith(end, StringComparison.Ordinal)) text.Append((char)(await ReadAsync(s, 1))[0]);
        return text.ToString();
    }
    private static int Port16(byte[] b) => (b[0] << 8) | b[1];

    private async Task<(string, int, byte[])> Socks4Async(NetworkStream s)
    {
        var head = await ReadAsync(s, 7);
        if (await ReadUntilAsync(s, "\0") != User + "\0") { await s.WriteAsync(new byte[] { 0, 93, 0, 0, 0, 0, 0, 0 }); throw new IOException(); }
        var byName = head[3] == 0 && head[4] == 0 && head[5] == 0;
        var host = byName ? (await ReadUntilAsync(s, "\0")).TrimEnd('\0') : new IPAddress(head[3..7]).ToString();
        await s.WriteAsync(new byte[] { 0, 90, 0, 0, 0, 0, 0, 0 });
        return (host, Port16(head[1..3]), []);
    }

    private static async Task<(string, int, byte[])> Socks5Async(NetworkStream s)
    {
        var methods = await ReadAsync(s, (await ReadAsync(s, 1))[0]);
        if (!methods.Contains((byte)2)) { await s.WriteAsync(new byte[] { 5, 255 }); throw new IOException(); }
        await s.WriteAsync(new byte[] { 5, 2 });
        await ReadAsync(s, 1);
        var name = Encoding.UTF8.GetString(await ReadAsync(s, (await ReadAsync(s, 1))[0]));
        var password = Encoding.UTF8.GetString(await ReadAsync(s, (await ReadAsync(s, 1))[0]));
        var right = (name, password) == (User, Secret);
        await s.WriteAsync(new byte[] { 1, right ? (byte)0 : (byte)1 });
        if (!right) throw new IOException();
        var kind = (await ReadAsync(s, 4))[3];
        var host = kind switch { 1 => new IPAddress(await ReadAsync(s, 4)).ToString(), 4 => new IPAddress(await ReadAsync(s, 16)).ToString(), _ => Encoding.ASCII.GetString(await ReadAsync(s, (await ReadAsync(s, 1))[0])) };
        var port = Port16(await ReadAsync(s, 2));
        await s.WriteAsync(new byte[] { 5, 0, 0, 1, 0, 0, 0, 0, 0, 0 });
        return (host, port, []);
    }

    /// <summary>HTTP, or "connect host port" as with a telnet proxy.</summary>
    private static async Task<(string, int, byte[])> TextAsync(NetworkStream s, byte first)
    {
        var line = await ReadUntilAsync(s, "\n", ((char)first).ToString());
        if (line.StartsWith("connect ", StringComparison.Ordinal)) { var words = line.Split(' '); return (words[1], int.Parse(words[2]), []); }
        while (true)
        {
            var request = await ReadUntilAsync(s, "\r\n\r\n", line);
            if (request.Contains("Proxy-Authorization: Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes($"{User}:{Secret}")), StringComparison.OrdinalIgnoreCase))
            {
                var target = line.Split(' ')[1];
                if (line.StartsWith("CONNECT ", StringComparison.Ordinal))
                {
                    await s.WriteAsync("HTTP/1.1 200 Connection established\r\n\r\n"u8.ToArray());
                    var colon = target.LastIndexOf(':');
                    return (target[..colon].Trim('[', ']'), int.Parse(target[(colon + 1)..]), []);
                }
                var uri = new Uri(target);
                return (uri.Host, uri.Port, Encoding.ASCII.GetBytes(request));
            }
            // The refused request may carry a body.
            if (request.Split("\r\n").FirstOrDefault(h => h.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase)) is { } header) await ReadAsync(s, int.Parse(header[15..]));
            await s.WriteAsync("HTTP/1.1 407 Proxy Authentication Required\r\nProxy-Authenticate: Basic realm=\"test\"\r\nContent-Length: 0\r\n\r\n"u8.ToArray());
            line = await ReadUntilAsync(s, "\n");
        }
    }
}

public class ProxyTests
{
    private const string Sftp = "sftp://tester:test-password@localhost:2222/", Scp = "scp://tester:test-password@localhost:2222/", Ftp = "ftp://tester:test-password@localhost:2121/",
        Ftpes = "ftpes://tester:test-password@localhost:2121/", Dav = "dav://tester:test-password@localhost:8088/", S3 = "s3plain://testkey:testsecret@localhost:9100/ssftp-tests/";

    public static TheoryData<ProxyKind, string> Cases { get; } =
        [.. from kind in new[] { ProxyKind.Socks4, ProxyKind.Socks5, ProxyKind.Http, ProxyKind.Telnet } from url in new[] { Sftp, Scp, Ftp, Ftpes, Dav, S3 } where kind != ProxyKind.Telnet || url is Sftp or Scp select (kind, url)];

    private static async Task<Session> OpenAsync(ProxyKind kind, string url, int port, string secret)
    {
        var data = SessionUrl.Parse(url).Session;
        try { using var probe = new TcpClient(); await probe.ConnectAsync(data.HostName, data.PortNumber); }
        catch (SocketException) { Assert.Skip("Test servers are not running."); }
        (data.ProxyMethod, data.ProxyHost, data.ProxyPort, data.ProxyUsername, data.ProxyPassword, data.ProxyLocalhost) = (kind, "127.0.0.1", port, TestProxy.User, secret, true);
        if (url == S3) data.TrySetRaw("S3UrlStyle", "1");
        return new Session(data, new ConfigStore { InMemory = true }, new TrustAll());
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task EverythingGoesThroughTheProxy(ProxyKind kind, string url)
    {
        using var proxy = new TestProxy();
        await using var session = await OpenAsync(kind, url, proxy.Port, TestProxy.Secret);
        await session.ConnectAsync();
        var folder = Directory.CreateTempSubdirectory("ssftp-proxy").FullName;
        var remote = RemotePathOf(session, $"proxy-{Guid.NewGuid():N}.bin");
        try
        {
            var file = Path.Combine(folder, "a.bin");
            var content = new byte[100_000];
            new Random(5).NextBytes(content);
            File.WriteAllBytes(file, content);
            await using (var input = File.OpenRead(file)) await session.FileSystem.UploadAsync(input, remote, 0, content.Length);
            using var output = new MemoryStream();
            await session.FileSystem.DownloadAsync(remote, output, 0);
            Assert.Equal(content, output.ToArray());
            Assert.True(proxy.Connections > 0);
        }
        finally
        {
            Directory.Delete(folder, true);
            if (await session.FileSystem.StatAsync(remote) is { } left) await session.FileSystem.DeleteAsync(left);
        }
    }

    private static string RemotePathOf(Session session, string name) => (session.Data.RemoteDirectory is { Length: > 0 } start ? start : session.HomeDirectory).TrimEnd('/') + "/" + name;

    /// <summary>PowerShell, which every Windows has, carries the connection between its standard streams and the server.</summary>
    [Fact]
    public async Task ALocalCommandCarriesTheConnection()
    {
        await using var session = await OpenAsync(ProxyKind.Command, Sftp, 0, "");
        var script = Path.Combine(Directory.CreateTempSubdirectory("ssftp-proxy").FullName, "relay.ps1");
        File.WriteAllText(script, """
            $c = [Net.Sockets.TcpClient]::new($args[0], [int]$args[1]); $s = $c.GetStream()
            $up = [Console]::OpenStandardInput().CopyToAsync($s); $out = [Console]::OpenStandardOutput()
            $b = [byte[]]::new(32768); while (($n = $s.Read($b, 0, $b.Length)) -gt 0) { $out.Write($b, 0, $n); $out.Flush() }
            """);
        session.Data.ProxyLocalCommand = $"powershell.exe -NoProfile -ExecutionPolicy Bypass -File \"{script}\" 127.0.0.1 %port";
        try
        {
            await session.ConnectAsync();
            var remote = RemotePathOf(session, $"command-{Guid.NewGuid():N}.bin");
            var content = new byte[500_000];
            new Random(6).NextBytes(content);
            await session.FileSystem.UploadAsync(new MemoryStream(content), remote, 0, content.Length);
            using var output = new MemoryStream();
            await session.FileSystem.DownloadAsync(remote, output, 0);
            await session.FileSystem.DeleteAsync((await session.FileSystem.StatAsync(remote))!);
            Assert.Equal(content, output.ToArray());
        }
        finally { Directory.Delete(Path.GetDirectoryName(script)!, true); }
    }

    [Theory]
    [InlineData(ProxyKind.Socks5, Sftp)]
    [InlineData(ProxyKind.Http, Sftp)]
    [InlineData(ProxyKind.Socks5, Ftp)]
    [InlineData(ProxyKind.Http, Dav)]
    public async Task AWrongProxyPasswordFails(ProxyKind kind, string url)
    {
        using var proxy = new TestProxy();
        await using var session = await OpenAsync(kind, url, proxy.Port, "wrong");
        await Assert.ThrowsAnyAsync<IOException>(() => session.ConnectAsync());
        Assert.Equal(0, proxy.Connections);
    }

    [Theory]
    [InlineData(Sftp)]
    [InlineData(Ftp)]
    [InlineData(Dav)]
    public async Task ThisComputerIsReachedDirectlyUnlessAskedOtherwise(string url)
    {
        using var proxy = new TestProxy();
        await using var session = await OpenAsync(ProxyKind.Socks5, url, proxy.Port, TestProxy.Secret);
        session.Data.ProxyLocalhost = false;
        await session.ConnectAsync();
        Assert.Equal(0, proxy.Connections);
    }
}
