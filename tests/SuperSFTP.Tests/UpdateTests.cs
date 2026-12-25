using System.Net;
using System.Text;
using SuperSFTP.Core;
using Xunit;

namespace SuperSFTP.Tests;

public class UpdateTests
{
    private static async Task<Release?> Ask(string answer, string current)
    {
        using var port = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        port.Start();
        var address = $"http://127.0.0.1:{((IPEndPoint)port.LocalEndpoint).Port}/";
        port.Stop();
        using var server = new HttpListener { Prefixes = { address } };
        server.Start();
        var serve = Task.Run(async () =>
        {
            var context = await server.GetContextAsync();
            await context.Response.OutputStream.WriteAsync(Encoding.UTF8.GetBytes(answer));
            context.Response.Close();
        });
        try { return await UpdateChecker.CheckAsync(address, Version.Parse(current)); }
        finally { await serve; }
    }

    [Theory]
    [InlineData("v1.2.0", "1.1.9", "1.2.0")]
    [InlineData("1.2", "1.1.9.0", "1.2.0")]
    [InlineData("v1.2.0", "1.2.0.0", null)]
    [InlineData("v1.2.0", "1.3.0", null)]
    public async Task ComparesVersions(string tag, string current, string? found) =>
        Assert.Equal(found, (await Ask($$"""{"tag_name":"{{tag}}","html_url":"https://example.com/r","body":"Notes"}""", current))?.Version.ToString());

    [Fact]
    public async Task RefusesBadAnswers()
    {
        await Assert.ThrowsAsync<FormatException>(() => Ask("""{"tag_name":"v9.0","html_url":"file:///c:/windows/notepad.exe"}""", "1.0"));
        await Assert.ThrowsAsync<FormatException>(() => Ask("{}", "1.0"));
        await Assert.ThrowsAsync<IOException>(() => Ask("<html>", "1.0"));
        await Assert.ThrowsAsync<FormatException>(() => UpdateChecker.CheckAsync("http://example.com/", new Version(1, 0)));
    }
}
