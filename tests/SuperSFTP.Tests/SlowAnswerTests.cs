using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using SuperSFTP.Core;
using SuperSFTP.Core.Config;
using SuperSFTP.Core.FileSystems;
using Xunit;

namespace SuperSFTP.Tests;

/// <summary>The connection timeout measures the server, not the person who compares a fingerprint or looks for a password.</summary>
public sealed class SlowAnswerTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("ssftp-slow").FullName;
    private static readonly TimeSpan Thinking = TimeSpan.FromSeconds(7); // longer than the timeout of 5 s

    private sealed class SlowUser : IInteraction
    {
        public int Prompts;
        public async Task<string[]?> PromptAsync(string title, string instructions, IReadOnlyList<Prompt> prompts, CancellationToken ct)
        {
            Interlocked.Increment(ref Prompts);
            await Task.Delay(Thinking, ct);
            return [.. prompts.Select(_ => "test-password")];
        }
        public async Task<TrustAnswer> ConfirmTrustAsync(TrustQuestion question, CancellationToken ct) { await Task.Delay(Thinking, ct); return TrustAnswer.Once; }
        public void Banner(string text) { }
    }

    private Session Open(SessionData data, IInteraction user) => new(data, new ConfigStore(Path.Combine(_folder, "cfg")).Load(), user);

    private static async Task RequireServerAsync(int port)
    {
        try { using var probe = new TcpClient(); await probe.ConnectAsync("127.0.0.1", port); }
        catch (SocketException) { Assert.Skip("Test servers are not running: docker compose -f tests/server/compose.yaml up -d --build"); }
    }

    [Fact]
    public async Task SshWaitsForTheUser()
    {
        await RequireServerAsync(2222);
        var user = new SlowUser();
        await using var session = Open(new() { HostName = "127.0.0.1", PortNumber = 2222, UserName = "tester", Timeout = 5 }, user);
        await session.ConnectAsync();
        Assert.Equal(1, user.Prompts);
    }

    [Fact]
    public async Task FtpsWaitsForTheUser()
    {
        await RequireServerAsync(2121);
        await using var session = Open(new() { HostName = "127.0.0.1", PortNumber = 2121, UserName = "tester", Password = "test-password", FSProtocol = FileProtocol.Ftp, Ftps = TlsMode.ExplicitTls, Timeout = 5 }, new SlowUser());
        await session.ConnectAsync();
    }

    [Theory]
    [InlineData(FileProtocol.Sftp)]
    [InlineData(FileProtocol.Ftp)]
    public async Task SilentServerStillTimesOut(FileProtocol protocol)
    {
        using var silent = new TcpListener(IPAddress.Loopback, 0);
        silent.Start();
        await using var session = Open(new() { HostName = "127.0.0.1", PortNumber = ((IPEndPoint)silent.LocalEndpoint).Port, UserName = "a", Password = "b", FSProtocol = protocol, Timeout = 5 }, new SlowUser());
        var clock = Stopwatch.StartNew();
        await Assert.ThrowsAnyAsync<IOException>(() => session.ConnectAsync());
        Assert.InRange(clock.Elapsed.TotalSeconds, 3, 15);
    }

    public void Dispose() => Directory.Delete(_folder, true);
}
