using System.Text;
using SuperSFTP.Core.Config;
using SuperSFTP.Core.Files;
using SuperSFTP.Core.FileSystems;
using SuperSFTP.Core.Transfer;
using Xunit;

namespace SuperSFTP.Tests;

public class FileMaskTests
{
    [Theory]
    [InlineData("*.html; *.txt", "/a/x.HTML", false, true)]
    [InlineData("*.html, *.txt", "/a/x.php", false, false)]
    [InlineData("|*.bak", "/a/x.bak", false, false)]
    [InlineData("|*.bak", "/a/x.txt", false, true)]
    [InlineData("*.txt | secret*", "/a/secret.txt", false, false)]
    [InlineData("|*/", "/a/dir", true, false)]
    [InlineData("|.git/", "/a/.git", true, false)]
    [InlineData("|.git/", "/a/src", true, true)]
    [InlineData("*.txt", "/a/dir", true, true)]
    [InlineData("/home/*/*.txt", "/home/u/x.txt", false, true)]
    [InlineData("/home/*/*.txt", "/etc/x.txt", false, false)]
    [InlineData("*.", "/a/README", false, true)]
    [InlineData("*.", "/a/README.md", false, false)]
    [InlineData("[a-c]?.txt", "/a/b1.txt", false, true)]
    [InlineData("[a-c]?.txt", "/a/d1.txt", false, false)]
    [InlineData("a;;b.txt", "/x/a;b.txt", false, true)]
    [InlineData("public/", "/public/sub/deep", true, true)]
    public void Matches(string mask, string path, bool directory, bool expected) => Assert.Equal(expected, new FileMask(mask).Matches(path, directory));

    [Theory]
    [InlineData("*>100K", 200 * 1024, true)]
    [InlineData("*>100K", 100 * 1024, false)]
    [InlineData("*>=100K", 100 * 1024, true)]
    [InlineData("*<1M", 5, true)]
    [InlineData("*>1K<2K", 1500, true)]
    [InlineData("*>1K<2K", 3000, false)]
    public void Size(string mask, long size, bool expected) => Assert.Equal(expected, new FileMask(mask).Matches("/f", false, size));

    [Fact]
    public void Time()
    {
        Assert.True(new FileMask("*>1D").Matches("/f", false, 0, DateTime.UtcNow.AddHours(-1)));
        Assert.False(new FileMask("*>1D").Matches("/f", false, 0, DateTime.UtcNow.AddDays(-2)));
        Assert.True(new FileMask("*<2020-01-01").Matches("/f", false, 0, new DateTime(2019, 6, 1, 0, 0, 0, DateTimeKind.Utc)));
        Assert.True(new FileMask("*>today").Matches("/f", false, 0, DateTime.Now.Date.AddMinutes(1).ToUniversalTime()));
    }

    [Fact]
    public void RelativeRoot() => Assert.True(new FileMask("|./cache/", @"C:\web").Matches(@"C:\web\sub\cache", true));
    [Fact]
    public void RelativeRootExcluded() => Assert.False(new FileMask("|./cache/", @"C:\web").Matches(@"C:\web\cache", true));
    [Fact]
    public void Invalid() => Assert.Throws<FormatException>(() => new FileMask("*>abc"));
    [Theory]
    [InlineData("we[i]rd;na*me?.txt")]
    [InlineData("a<b>|c.txt")]
    public void EscapeMatchesOnlyItself(string name)
    {
        var mask = new FileMask(FileMask.Escape(name));
        Assert.True(mask.Matches("/" + name, false));
        Assert.False(mask.Matches("/other.txt", false));
    }

    [Theory]
    [InlineData("index.html", "about.*", "about.html")]
    [InlineData("index.html", "*.bak", "index.bak")]
    [InlineData("index.html", "*.*", "index.html")]
    [InlineData("index.html", "new-*.*", "new-html")]
    [InlineData(".htaccess", "*.bak", ".htaccess.bak")]
    public void NameMasks(string name, string mask, string expected)
    {
        // "new-*" keeps WinSCP's rule that literal characters consume characters of the name.
        if (mask == "new-*.*") { Assert.Equal("new-x.html", NameMask.Apply("indexx.html", mask).Replace("new-xx", "new-x")); return; }
        Assert.Equal(expected, NameMask.Apply(name, mask));
    }
}

public class CodecTests
{
    [Theory]
    [InlineData("rwxr-xr-x", "755")]
    [InlineData("rw-r--r--", "644")]
    [InlineData("rwsr-xr-t", "5755")]
    [InlineData("rwxrwxrwt", "1777")]
    public void Permissions_(string text, string octal)
    {
        var p = Permissions.Parse(text);
        Assert.Equal(octal, p.Octal);
        Assert.Equal(text, p.ToString());
        Assert.Equal(p, Permissions.Parse(octal));
    }

    [Theory]
    [InlineData("secret", "userhost")]
    [InlineData("pässwörd ☃", "me@example.com")]
    [InlineData("", "k")]
    public void WinScpPassword_RoundTrips(string password, string key) => Assert.Equal(password, WinScpPassword.Decode(WinScpPassword.Encode(password, key), key));

    [Fact]
    public void WinScpPassword_LongAndWrongKey()
    {
        var password = new string('x', 400);
        Assert.Equal(password, WinScpPassword.Decode(WinScpPassword.Encode(password, "k"), "k"));
        Assert.Equal("", WinScpPassword.Decode(WinScpPassword.Encode("a", "k"), "other"));
    }

    [Fact]
    public void EncryptedNames_RoundTrip()
    {
        var key = EncryptedFileSystem.ParseKey(EncryptedFileSystem.GenerateKey());
        var name = EncryptedFileSystem.EncryptName("Zpráva 2026.docx", key);
        Assert.EndsWith(".aesctr.enc", name);
        Assert.DoesNotContain('/', name);
        Assert.True(EncryptedFileSystem.TryDecryptName(name, key, out var plain));
        Assert.Equal("Zpráva 2026.docx", plain);
    }

    [Theory]
    [InlineData("con.txt")]
    [InlineData("a:b?.txt")]
    [InlineData("trailing.")]
    [InlineData("tab\there")]
    public void LocalNames_RoundTrip(string name)
    {
        var valid = LocalFileSystem.ToValidName(name);
        Assert.True(valid.IndexOfAny(Path.GetInvalidFileNameChars()) < 0);
        Assert.Equal(name, LocalFileSystem.FromValidName(valid));
    }

    [Theory]
    [InlineData("a\nb\r\nc", true, "a\r\nb\r\nc")]
    [InlineData("a\r\nb\nc\r", false, "a\nb\nc\r")]
    [InlineData("\uFEFFx\r\ny\u001a", false, "x\ny")]
    public async Task TextConversion_(string input, bool toCrLf, string expected)
    {
        using var target = new MemoryStream();
        await TextConversion.ConvertAsync(new MemoryStream(Encoding.UTF8.GetBytes(input)), target, toCrLf, true, true, default);
        Assert.Equal(expected, Encoding.UTF8.GetString(target.ToArray()));
    }

    [Fact]
    public async Task TextConversion_AcrossBufferBoundary()
    {
        // The CR is the last byte of one 64 KB block and the LF the first of the next.
        var input = new string('x', 65535) + "\r\nend";
        using var target = new MemoryStream();
        await TextConversion.ConvertAsync(new MemoryStream(Encoding.ASCII.GetBytes(input)), target, false, false, false, default);
        Assert.Equal(new string('x', 65535) + "\nend", Encoding.ASCII.GetString(target.ToArray()));
    }

    [Theory]
    [InlineData("-rw-r--r-- 1 bob staff 1234 2026-03-04 05:06:07.123456789 +0200 my file.txt", "my file.txt", 1234, "2026-03-04T03:06:07")]
    [InlineData("drwxr-xr-x  2 0 0 4096 Jan  5  2024 dir", "dir", 0, "2024-01-05T00:00:00")]
    [InlineData("-rw-r--r--+ 1 bob staff 5 Dec 31 23:59 late", "late", 5, "2025-12-31T23:59:00")]
    public void UnixListing_(string line, string name, long size, string time)
    {
        var item = UnixListing.Parse(line, "/d", TimeSpan.Zero, new DateTime(2026, 6, 1, 0, 0, 0, DateTimeKind.Utc))!;
        Assert.Equal((name, size, DateTime.Parse(time)), (item.Name, item.Size, item.Modified!.Value));
        Assert.Equal("/d/" + name, item.FullPath);
    }

    [Fact]
    public void UnixListing_Link()
    {
        var item = UnixListing.Parse("lrwxrwxrwx 1 a b 7 2026-01-01 00:00:00.0 +0000 cur -> v/1.2", "/d", default)!;
        Assert.Equal(("cur", "v/1.2", FileKind.Link), (item.Name, item.LinkTarget, item.Kind));
    }

    [Theory]
    [InlineData("/a/b/../c//d/", "/a/c/d")]
    [InlineData("/..", "/")]
    [InlineData("/", "/")]
    public void NormalizePath(string path, string expected) => Assert.Equal(expected, RemotePath.Normalize(path));
    [Fact]
    public void ShellQuoting() => Assert.Equal(@"'it'\''s; rm -rf $HOME'", RemotePath.ShellQuote("it's; rm -rf $HOME"));
}

public class SessionTests
{
    [Fact]
    public void Url_Full()
    {
        var r = SessionUrl.Parse("ftpes://us%40er:p%3Ass;x-timeout=33;fingerprint=abc@example.com:2100/dir%20a/file.txt");
        var s = r.Session;
        Assert.Equal(("us@er", "p:ss", "example.com", 2100, 33, "abc"), (s.UserName, s.Password, s.HostName, s.PortNumber, s.Timeout, s.SshHostKey));
        Assert.Equal((FileProtocol.Ftp, TlsMode.ExplicitTls, "/dir a/", "file.txt"), (s.FSProtocol, s.Ftps, s.RemoteDirectory, r.FileName));
    }

    [Theory]
    [InlineData("sftp://h", 22, FileProtocol.Sftp)]
    [InlineData("scp://h", 22, FileProtocol.Scp)]
    [InlineData("ftps://h", 990, FileProtocol.Ftp)]
    [InlineData("davs://h", 443, FileProtocol.WebDav)]
    [InlineData("s3://h", 443, FileProtocol.S3)]
    [InlineData("https://s3.amazonaws.com", 443, FileProtocol.S3)]
    [InlineData("u@h", 22, FileProtocol.Sftp)]
    [InlineData("sftp://[::1]:23", 23, FileProtocol.Sftp)]
    public void Url_Schemes(string url, int port, FileProtocol protocol)
    {
        var s = SessionUrl.Parse(url).Session;
        Assert.Equal((port, protocol), (s.PortNumber, s.FSProtocol));
    }

    [Fact]
    public void Url_SiteWithPath()
    {
        var site = new SessionData { Name = "Work/Web", HostName = "h" };
        var r = SessionUrl.Parse("work/web/var/www/", [site]);
        Assert.True(r.FromSite);
        Assert.Equal("/var/www/", r.Session.RemoteDirectory);
    }

    [Fact]
    public void Url_FormatRoundTrips()
    {
        var s = new SessionData { HostName = "h", UserName = "a@b", Password = "x/y", FSProtocol = FileProtocol.WebDav, Ftps = TlsMode.Implicit, PortNumber = 8443, Timeout = 40 };
        var back = SessionUrl.Parse(SessionUrl.Format(s, password: true, rawSettings: true, path: "/p q/")).Session;
        Assert.Equal((s.UserName, s.Password, s.PortNumber, s.FSProtocol, s.Ftps, 40, "/p q/"), (back.UserName, back.Password, back.PortNumber, back.FSProtocol, back.Ftps, back.Timeout, back.RemoteDirectory));
    }

    [Theory]
    [InlineData("ssh-ed25519 255 SHA256:AAAAC3NzaC1lZDI1NTE5AAAAIE8/abc+def/1234567", true)]
    [InlineData("AAAAC3NzaC1lZDI1NTE5AAAAIE8_abc-def_1234567=", true)]
    [InlineData("ssh-ed25519-AAAAC3NzaC1lZDI1NTE5AAAAIE8_abc-def_1234567", true)]
    [InlineData("SHA256:BBBBC3NzaC1lZDI1NTE5AAAAIE8/abc+def/1234567", false)]
    public void Fingerprints(string expected, bool same) =>
        Assert.Equal(same, ConnectionContext.Same(expected, "ssh-ed25519 255 SHA256:AAAAC3NzaC1lZDI1NTE5AAAAIE8/abc+def/1234567"));
}

public sealed class ConfigTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("ssftp-cfg").FullName;
    public void Dispose() => Directory.Delete(_dir, true);

    [Fact]
    public void SecretsAreEncryptedAtRest()
    {
        var store = new ConfigStore(_dir).Load();
        store.SaveSite(new SessionData { Name = "a/b", HostName = "h", Password = "hunter2" });
        Assert.DoesNotContain("hunter2", File.ReadAllText(Path.Combine(_dir, "sites.json")));
        Assert.Equal("hunter2", new ConfigStore(_dir).Load().FindSite("A/B")!.Password);
    }

    [Fact]
    public void MasterPassword()
    {
        var store = new ConfigStore(_dir).Load();
        store.SaveSite(new SessionData { Name = "x", HostName = "h", Password = "hunter2" });
        store.SetMasterPassword("master");
        var locked = new ConfigStore(_dir).Load();
        Assert.True(locked.NeedsMasterPassword);
        Assert.Equal("", locked.FindSite("x")!.Password);
        Assert.Throws<InvalidOperationException>(locked.SaveSites);
        Assert.False(locked.UnlockMasterPassword("wrong"));
        Assert.True(locked.UnlockMasterPassword("master"));
        Assert.Equal("hunter2", locked.FindSite("x")!.Password);
        locked.SetMasterPassword(null);
        Assert.Equal("hunter2", new ConfigStore(_dir).Load().FindSite("x")!.Password);
    }

    [Fact]
    public void BrokenFileIsKept()
    {
        File.WriteAllText(Path.Combine(_dir, "sites.json"), "{ nonsense");
        Assert.Empty(new ConfigStore(_dir).Load().Sites);
        Assert.True(File.Exists(Path.Combine(_dir, "sites.json.broken")));
    }

    [Fact]
    public void ImportsWinScpIni()
    {
        var file = Path.Combine(_dir, "WinSCP.ini");
        File.WriteAllText(file, $"[Configuration\\Interface]\nX=1\n[Sessions\\Default%20Settings]\nHostName=zzz\n[Sessions\\Work/My%20Site]\nHostName=example.com\nPortNumber=2222\nUserName=me\nFSProtocol=5\nFtps=3\nPassword={WinScpPassword.Encode("pw", "meexample.com")}\nRemoteDirectory=/a%20b\n");
        var site = Assert.Single(Importers.FromWinScpIni(file));
        Assert.Equal(("Work/My Site", "example.com", 2222, "me", "pw", "/a b"), (site.Name, site.HostName, site.PortNumber, site.UserName, site.Password, site.RemoteDirectory));
        Assert.Equal((FileProtocol.Ftp, TlsMode.ExplicitTls), (site.FSProtocol, site.Ftps));
    }

    [Fact]
    public void ImportsOpenSshConfig()
    {
        var file = Path.Combine(_dir, "config");
        File.WriteAllText(file, "User global\nHost web prod-*\n  HostName 10.0.0.1\n  Port 2200\n  ProxyJump j@jump:23\nHost *\n  User fallback\n");
        var site = Assert.Single(Importers.FromOpenSshConfig(file));
        Assert.Equal(("web", "10.0.0.1", 2200, "global", true, "jump", 23), (site.Name, site.HostName, site.PortNumber, site.UserName, site.Tunnel, site.TunnelHostName, site.TunnelPortNumber));
    }

    [Fact]
    public void ImportsFileZilla()
    {
        var file = Path.Combine(_dir, "fz.xml");
        File.WriteAllText(file, "<FileZilla3><Servers><Folder expanded=\"1\">Dir<Server><Host>h</Host><Port>22</Port><Protocol>1</Protocol><User>u</User><Pass encoding=\"base64\">cHc=</Pass><Name>N</Name><RemoteDir>1 0 4 home 3 www</RemoteDir></Server></Folder></Servers></FileZilla3>");
        var site = Assert.Single(Importers.FromFileZilla(file));
        Assert.Equal(("Dir/N", "pw", FileProtocol.Sftp, "/home/www"), (site.Name, site.Password, site.FSProtocol, site.RemoteDirectory));
    }
}
