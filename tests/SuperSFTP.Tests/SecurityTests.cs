using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using SuperSFTP.Core;
using SuperSFTP.Core.Config;
using SuperSFTP.Core.Files;
using SuperSFTP.Core.FileSystems;
using SuperSFTP.Core.Scripting;
using SuperSFTP.Core.Transfer;
using Xunit;

namespace SuperSFTP.Tests;

/// <summary>Servers, links and file names that mean harm.</summary>
public sealed class SecurityTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("ssftp-security").FullName;
    public void Dispose() => Directory.Delete(_folder, true);

    private static Task<string> ExpandAsync(string template, string directory) => new CustomCommandTemplate(template, true).ExpandAsync(new() { RemoteDirectory = directory }, []);

    [Fact]
    public async Task VariablesInNamesStayText()
    {
        Assert.Equal("echo \"/%%cd:~,%PATH%%cd:~,%\"", await ExpandAsync("echo !/", "/%PATH%"));
        Assert.Equal("echo \"/a b\"", await ExpandAsync("echo \"!/\"", "/a\r\nb"));
        Assert.Equal("echo %PATH% /a", await ExpandAsync("echo %PATH% !/", "/a"));
    }

    /// <summary>%CMDCMDLINE:~-1% is a quote, with which a name could end the quotes around it.</summary>
    [Theory]
    [InlineData("/%CMDCMDLINE:~-1%&echo broken&rem ")]
    [InlineData("/\"&echo broken&rem ")]
    [InlineData("/100% of %OS% & %cd%")]
    public async Task WindowsPrintsNamesAsTheyAre(string directory)
    {
        if (!OperatingSystem.IsWindows()) Assert.Skip("Needs the command processor of Windows.");
        var result = await new LocalFileSystem().ExecuteAsync(await ExpandAsync("echo !/", directory), _folder);
        Assert.Equal($"\"{directory.TrimEnd('/').Replace("\"", "\"\"")}\"", result.Output.Trim());
    }

    [Theory]
    [InlineData("sftp://-oProxyCommand=calc/")]
    [InlineData("sftp://a%26calc/")]
    [InlineData("sftp://a%22b/")]
    [InlineData("sftp://a%20b/")]
    [InlineData("ftp://a%0D%0ADELE%20x/")]
    [InlineData("ftp://u%0D%0ADELE%20x@h/")]
    [InlineData("ftp://u:p%0D%0ADELE%20x@h/")]
    public void LinksCannotHideCommands(string url) => Assert.Throws<FormatException>(() => SessionUrl.Parse(url, untrusted: true));

    [Theory]
    [InlineData("sftp://h_1.example-x.com/", "h_1.example-x.com")]
    [InlineData("sftp://[fe80::1%eth0]:22/", "fe80::1%eth0")]
    [InlineData("sftp://m%C3%BCnchen.example/", "münchen.example")]
    public void OrdinaryHostsAreAccepted(string url, string host) => Assert.Equal(host, SessionUrl.Parse(url).Session.HostName);

    [Theory]
    [InlineData(".. ")]
    [InlineData(". .")]
    [InlineData("...")]
    public async Task NamesOfOtherFoldersAreRefused(string name)
    {
        var local = new LocalFileSystem();
        var target = Directory.CreateDirectory(Path.Combine(_folder, "target")).FullName;
        var item = new FileItem { Name = name, FullPath = Path.Combine(_folder, "source"), Size = 1 };
        File.WriteAllText(item.FullPath, "x");
        var engine = new TransferEngine(local, local, _folder, new() { ReplaceInvalidCharacters = false }, new AutomaticAnswers(OverwriteAnswer.Yes, ErrorAnswer.Abort));
        var error = await Assert.ThrowsAnyAsync<Exception>(() => engine.RunAsync([item], target));
        Assert.Contains("not a valid target name", error.ToString());
        Assert.Empty(Directory.GetFileSystemEntries(target));
    }

    [Fact]
    public void ShortSecretsAreRefused()
    {
        var protector = new SecretProtector();
        protector.SetMasterPassword("master");
        var prefix = protector.Protect("x").Split(':')[0];
        Assert.False(protector.TryUnprotect(prefix + ":" + Convert.ToBase64String(new byte[5]), out _));
    }

    [Fact]
    public async Task ProxyCommandsGetNamesOnly()
    {
        var data = new SessionData { HostName = "a&calc", UserName = "u", Password = "p", ProxyMethod = ProxyKind.Command, ProxyLocalCommand = "connect %host", TryAgent = false };
        await using var session = new Session(data, new ConfigStore { InMemory = true }, new TrustAll());
        var error = await Assert.ThrowsAnyAsync<IOException>(() => session.ConnectAsync());
        Assert.Contains("proxy command", error.Message);
    }

    /// <summary>Entities that grow tenfold on every level.</summary>
    [Fact]
    public async Task EntitiesInListingsAreRefused()
    {
        var entities = string.Concat(Enumerable.Range(1, 5).Select(i => $"<!ENTITY e{i} \"{string.Concat(Enumerable.Repeat($"&e{i - 1};", 10))}\">"));
        var xml = $"<?xml version=\"1.0\"?><!DOCTYPE d [<!ENTITY e0 \"0123456789\">{entities}]><d:multistatus xmlns:d=\"DAV:\"><d:response><d:href>/&e5;</d:href></d:response></d:multistatus>";
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        _ = Task.Run(async () =>
        {
            while (true)
            {
                using var client = await listener.AcceptTcpClientAsync();
                var stream = client.GetStream();
                var buffer = new byte[8192];
                var request = "";
                int read;
                while (!request.Contains("propfind>") && (read = await stream.ReadAsync(buffer)) > 0) request += Encoding.UTF8.GetString(buffer, 0, read);
                await stream.WriteAsync(Encoding.UTF8.GetBytes($"HTTP/1.1 207 Multi-Status\r\nContent-Type: text/xml\r\nContent-Length: {xml.Length}\r\nConnection: close\r\n\r\n{xml}"));
            }
        });
        var data = new SessionData { HostName = "127.0.0.1", PortNumber = ((IPEndPoint)listener.LocalEndpoint).Port, FSProtocol = FileProtocol.WebDav, Timeout = 10 };
        await using var session = new Session(data, new ConfigStore { InMemory = true }, new TrustAll());
        var error = await Assert.ThrowsAnyAsync<IOException>(async () => { await session.ConnectAsync(); await session.FileSystem.ListAsync("/"); });
        for (Exception? e = error; ; e = e.InnerException) { Assert.NotNull(e); if (e is System.Xml.XmlException) break; }
    }

    /// <summary>An FTP server that names somebody else's address for the data, and writes down the commands.</summary>
    private sealed class FtpServer : IDisposable
    {
        private readonly TcpListener _control = new(IPAddress.Loopback, 0), _data = new(IPAddress.Loopback, 0);
        public List<string> Commands { get; } = [];
        public int Port => ((IPEndPoint)_control.LocalEndpoint).Port;

        public FtpServer() { _control.Start(); _data.Start(); _ = ServeAsync(); }
        public void Dispose() { _control.Stop(); _data.Stop(); }

        private async Task ServeAsync()
        {
            using var client = await _control.AcceptTcpClientAsync();
            using var reader = new StreamReader(client.GetStream());
            await using var writer = new StreamWriter(client.GetStream()) { NewLine = "\r\n", AutoFlush = true };
            await writer.WriteLineAsync("220 ready");
            while (await reader.ReadLineAsync() is { } line)
            {
                lock (Commands) Commands.Add(line);
                var port = ((IPEndPoint)_data.LocalEndpoint).Port;
                switch (line.Split(' ')[0].ToUpperInvariant())
                {
                    case "USER": await writer.WriteLineAsync("331 password"); break;
                    case "PASS": await writer.WriteLineAsync("230 welcome"); break;
                    case "PWD": await writer.WriteLineAsync("257 \"/\""); break;
                    case "PASV": await writer.WriteLineAsync($"227 Entering Passive Mode (203,0,113,5,{port >> 8},{port & 255})"); break;
                    case "LIST":
                        await writer.WriteLineAsync("150 here it comes");
                        using (var data = await _data.AcceptTcpClientAsync()) await data.GetStream().WriteAsync("-rw-r--r-- 1 a a 5 Jan 01 2026 file.txt\r\n"u8.ToArray());
                        await writer.WriteLineAsync("226 done");
                        break;
                    case "EPSV" or "FEAT" or "SYST" or "OPTS": await writer.WriteLineAsync("502 no"); break;
                    default: await writer.WriteLineAsync("250 fine"); break;
                }
            }
        }

        public async Task<Session> OpenAsync()
        {
            var data = new SessionData { HostName = "127.0.0.1", PortNumber = Port, UserName = "u", Password = "p", FSProtocol = FileProtocol.Ftp, Timeout = 5 };
            var session = new Session(data, new ConfigStore { InMemory = true }, new TrustAll());
            await session.ConnectAsync();
            return session;
        }
    }

    [Fact]
    public async Task FtpDataComesFromTheServerItself()
    {
        using var server = new FtpServer();
        await using var session = await server.OpenAsync();
        Assert.Equal("file.txt", Assert.Single(await session.FileSystem.ListAsync("/")).Name);
    }

    [Fact]
    public async Task FtpNamesCannotRunCommands()
    {
        using var server = new FtpServer();
        await using var session = await server.OpenAsync();
        const string bad = "/a\r\nDELE b";
        await Assert.ThrowsAnyAsync<IOException>(() => session.FileSystem.CreateDirectoryAsync(bad));
        await Assert.ThrowsAnyAsync<IOException>(() => session.FileSystem.RenameAsync("/a", bad));
        await Assert.ThrowsAnyAsync<IOException>(() => session.FileSystem.DeleteAsync(new FileItem { Name = "a", FullPath = bad }));
        await session.FileSystem.CreateDirectoryAsync("/good");
        lock (server.Commands) { Assert.Contains("MKD /good", server.Commands); Assert.DoesNotContain(server.Commands, c => c.StartsWith("DELE", StringComparison.Ordinal)); }
    }
}
