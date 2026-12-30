using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;
using SuperSFTP.Core;
using SuperSFTP.Core.Config;
using Xunit;

namespace SuperSFTP.Tests;

/// <summary>The settings for old SSH servers, against a server that only listens to how the client begins.</summary>
public class WorkaroundTests
{
    /// <summary>Greets as the given version. Returns what came before the greeting, and the lists that the client offered.</summary>
    private static async Task<(int Early, string Kex, string Ciphers, int Length)> OfferAsync(string version, params (string Name, string Value)[] settings)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var data = new SessionData { HostName = "127.0.0.1", PortNumber = ((IPEndPoint)listener.LocalEndpoint).Port, UserName = "u", Password = "p", TryAgent = false, Timeout = 10 };
        foreach (var (name, value) in settings) Assert.True(data.TrySetRaw(name, value));
        await using var session = new Session(data, new ConfigStore { InMemory = true }, new TrustAll());
        var connecting = session.ConnectAsync();
        using var client = await listener.AcceptTcpClientAsync();
        await Task.Delay(400);
        var early = client.Available;
        var stream = client.GetStream();
        await stream.WriteAsync(Encoding.ASCII.GetBytes($"SSH-2.0-{version}\r\n"));
        while (stream.ReadByte() is not ('\n' or -1)) { }
        var head = new byte[4];
        await stream.ReadExactlyAsync(head);
        var packet = new byte[BinaryPrimitives.ReadInt32BigEndian(head)];
        await stream.ReadExactlyAsync(packet);
        Assert.Equal(20, packet[1]); // KEXINIT, followed by a cookie and lists
        var at = 18;
        string Next() { var n = BinaryPrimitives.ReadInt32BigEndian(packet.AsSpan(at)); at += 4 + n; return Encoding.ASCII.GetString(packet, at - n, n); }
        var (kex, _, ciphers) = (Next(), Next(), Next());
        client.Close();
        await Assert.ThrowsAnyAsync<IOException>(() => connecting);
        return (early, kex, ciphers, packet.Length);
    }

    [Theory]
    [InlineData("OpenSSH_9.9", 0, true)]
    [InlineData("OpenSSH_2.5.2p2", 0, false)]
    [InlineData("OpenSSH_2.5.2p2", 1, true)]
    [InlineData("OpenSSH_9.9", 2, false)]
    public async Task OldGroupExchange(string version, int setting, bool offered)
    {
        var (_, kex, _, _) = await OfferAsync(version, ("BugOldGex2", setting.ToString()));
        Assert.Equal(offered, kex.Contains("group-exchange"));
        Assert.Contains("group14", kex);
    }

    [Fact]
    public async Task ShortLists()
    {
        var full = await OfferAsync("Old_1.0");
        var brief = await OfferAsync("Old_1.0", ("BugFilterKexinit", "2"));
        Assert.True(brief.Length < full.Length);
        Assert.Contains("gcm", full.Ciphers);
        Assert.Equal(["3des-cbc", "aes128-cbc", "aes128-ctr", "aes256-cbc", "aes256-ctr"], (await OfferAsync("Old_1.0", ("BugFilterKexinit", "2"), ("Cipher", "aes,3des,WARN"))).Ciphers.Split(',').Order());
    }

    [Fact]
    public async Task WeakAlgorithmsComeLastOrNotAtAll()
    {
        var offer = await OfferAsync("OpenSSH_9.9");
        Assert.DoesNotContain("group1-sha1", offer.Kex);
        var ciphers = offer.Ciphers.Split(',').ToList();
        Assert.True(ciphers.FindIndex(c => c.EndsWith("-cbc")) > ciphers.FindLastIndex(c => !c.EndsWith("-cbc")), offer.Ciphers);
        Assert.Contains("group1-sha1", (await OfferAsync("OpenSSH_9.9", ("KEX", "ecdh,dh-group1-sha1"))).Kex);
    }

    [Fact]
    public async Task NothingIsSentBeforeTheGreeting()
    {
        Assert.True((await OfferAsync("Old_1.0")).Early > 0);
        Assert.Equal(0, (await OfferAsync("Old_1.0", ("BugDropStart", "2"))).Early);
    }

    [Fact]
    public async Task ARealServerWorksWithAllWorkarounds()
    {
        try { using var probe = new TcpClient(); await probe.ConnectAsync("127.0.0.1", 2222); }
        catch (SocketException) { Assert.Skip("Test servers are not running."); }
        var data = new SessionData { HostName = "127.0.0.1", PortNumber = 2222, UserName = "tester", Password = "test-password", TryAgent = false };
        foreach (var name in new[] { "BugOldGex2", "BugFilterKexinit", "BugDropStart", "BugIgnore2", "BugWinAdj", "BugMaxPkt2" }) Assert.True(data.TrySetRaw(name, "2"));
        await using var session = new Session(data, new ConfigStore { InMemory = true }, new TrustAll());
        await session.ConnectAsync();
        Assert.Contains(await session.FileSystem.ListAsync("/"), i => i.Name == "home");
    }

    [Fact]
    public void Names()
    {
        var data = new SessionData();
        Assert.False(data.TrySetRaw("BugNoSuchThing", "2"));
        Assert.False(data.TrySetRaw("BugOldGex2", "7"));
        Assert.True(data.TrySetRaw("BugOldGex2", "2"));
        Assert.Equal(Workaround.On, data.BugOldGex2);
    }
}
