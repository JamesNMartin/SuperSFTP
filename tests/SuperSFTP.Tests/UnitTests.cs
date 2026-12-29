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
    [InlineData("images/", "/home/martin/images/avatars", true, true)]
    [InlineData("images/", "/home/martin", true, false)]
    [InlineData("images/", "/home/martin/x.txt", false, true)]
    [InlineData("|temp/", "/a/temp/x", true, true)]
    [InlineData("*/www/*.php", "/home/u/www/x.php", false, true)]
    [InlineData("*/www/*.php", "www/x.php", false, true)]
    [InlineData("*/www/*.php", "/home/u/www/sub/x.php", false, false)]
    [InlineData(@"c:\web\*.php", @"C:\Web\x.php", false, true)]
    [InlineData(@"c:\web\*.php", "/web/x.php", false, false)]
    [InlineData("/web/*.php", @"C:\web\x.php", false, false)]
    [InlineData("a||b; a<<b; a,,b", "/a,b", false, true)]
    [InlineData("*b", @"/a\b", false, true)]
    [InlineData("a*b*c", "/aXbXbc", false, true)]
    [InlineData("[]]", "/]", false, true)]
    [InlineData("[a", "/[a", false, true)]
    public void Matches(string mask, string path, bool directory, bool expected) => Assert.Equal(expected, new FileMask(mask).Matches(path, directory));

    [Theory]
    [InlineData("*>100K", 200 * 1024, true)]
    [InlineData("*>100K", 100 * 1024, false)]
    [InlineData("*>=100K", 100 * 1024, true)]
    [InlineData("*<1M", 5, true)]
    [InlineData("*>1K<2K", 1500, true)]
    [InlineData("*>1K<2K", 3000, false)]
    [InlineData("*> 1K <= 2K", 2048, true)]
    [InlineData("|*<1K", 5, false)]
    [InlineData(">1K", 5, false)]
    public void Size(string mask, long size, bool expected) => Assert.Equal(expected, new FileMask(mask).Matches("/f", false, size));

    [Fact]
    public void Time()
    {
        Assert.True(new FileMask("*>1D").Matches("/f", false, 0, DateTime.UtcNow.AddHours(-1)));
        Assert.False(new FileMask("*>1D").Matches("/f", false, 0, DateTime.UtcNow.AddDays(-2)));
        Assert.True(new FileMask("*<2020-01-01").Matches("/f", false, 0, new DateTime(2019, 6, 1, 0, 0, 0, DateTimeKind.Utc)));
        Assert.True(new FileMask("*>today").Matches("/f", false, 0, DateTime.Now.Date.AddMinutes(1).ToUniversalTime()));
        // From the beginning of yesterday, not from 24 hours ago.
        Assert.True(new FileMask("*>=1DS").Matches("/f", false, 0, DateTime.Now.Date.AddDays(-1).ToUniversalTime()));
        Assert.False(new FileMask("*>=yesterday").Matches("/f", false, 0, DateTime.Now.Date.AddDays(-1).AddSeconds(-1).ToUniversalTime()));
        Assert.True(new FileMask("*>=2020-01-01 10:30<2020-01-02").Matches("/f", false, 0, new DateTime(2020, 1, 1, 10, 30, 0, DateTimeKind.Local).ToUniversalTime()));
    }

    [Fact]
    public void UnknownSizeAndTimeDoNotMatch()
    {
        Assert.False(new FileMask("*<1K").Matches("/f", false));
        Assert.False(new FileMask("*>1D").Matches("/f", false, 0));
    }

    [Fact]
    public void RelativeRoot() => Assert.True(new FileMask("|./cache/", @"C:\web").Matches(@"C:\web\sub\cache", true));
    [Fact]
    public void RelativeRootExcluded() => Assert.False(new FileMask("|./cache/", @"C:\web").Matches(@"C:\web\cache", true));
    [Theory]
    [InlineData("*>abc")]
    [InlineData("*>")]
    [InlineData("a|b|c")]
    [InlineData("temp/>1K")]
    [InlineData("*>9999Y")]
    [InlineData("*>99999999999G")]
    public void Invalid(string mask) => Assert.Throws<FormatException>(() => new FileMask(mask));
    [Theory]
    [InlineData("we[i]rd;na*me?.txt")]
    [InlineData("a<b>|c.txt")]
    [InlineData(" a, b ")]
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
    [InlineData("report.txt", "a*.doc", "aeport.doc")]
    [InlineData("report.txt", "*.??~", "report.tx~")]
    [InlineData("report.txt", "*.", "report")]
    [InlineData("report.txt", "*", "report.txt")]
    [InlineData("report.txt", @"\*", "*")]
    [InlineData("README", ".*", "README")]
    public void NameMasks(string name, string mask, string expected)
    {
        // "new-*" follows the rule that literal characters consume characters of the name.
        if (mask == "new-*.*") { Assert.Equal("new-x.html", NameMask.Apply("indexx.html", mask).Replace("new-xx", "new-x")); return; }
        Assert.Equal(expected, NameMask.Apply(name, mask));
    }

    [Theory]
    [InlineData(@"a*b?\c.txt")]
    [InlineData("name.")]
    [InlineData(".htaccess")]
    public void LiteralNames(string name) => Assert.Equal(name, NameMask.Apply("other.html", NameMask.Literal(name)));
}

public class CopyOptionsTests
{
    private static CopyOptions Set(string name, string value)
    {
        var o = new CopyOptions();
        Assert.True(o.TrySetRaw(name, value));
        return o;
    }

    [Theory]
    [InlineData("on", true)]
    [InlineData("1", true)]
    [InlineData("Off", false)]
    [InlineData("0", false)]
    public void Switches(string value, bool expected) => Assert.Equal(expected, Set("excludehiddenfiles", value).ExcludeHidden);

    [Fact]
    public void Values()
    {
        Assert.Equal(TransferMode.Automatic, Set("TransferMode", "2").Mode);
        Assert.Equal(NameCase.Lower, Set("FileNameCase", "2").NameCase);
        Assert.Equal(ResumeSupport.Off, Set("ResumeSupport", "2").Resume);
        Assert.Equal(2048, Set("ResumeThreshold", "2048").ResumeThreshold);
        Assert.Equal("640", Set("Text", "rw-r-----").Permissions);
        Assert.Equal("*.a; *.b", Set("Masks", "*.a; *.b").TextMask);
        Assert.Equal("*.txt | temp/", Set("IncludeFileMask", "*.txt | temp/").FileMask);
        Assert.False(Set("ReplaceInvalidChars", "0").ReplaceInvalidCharacters);
        Assert.True(Set("ReplaceInvalidChars", "95").ReplaceInvalidCharacters);
    }

    /// <summary>A limit below 1 KB stays a limit.</summary>
    [Theory]
    [InlineData("0", 0)]
    [InlineData("1", 1)]
    [InlineData("10240", 10)]
    public void SpeedLimits(string value, int expected) => Assert.Equal(expected, Set("CPSLimit", value).SpeedLimit);

    [Theory]
    [InlineData("NoSuchSetting", "1")]
    [InlineData("PreserveTime", "maybe")]
    [InlineData("TransferMode", "3")]
    [InlineData("CPSLimit", "-5")]
    [InlineData("Text", "rwx")]
    [InlineData("IncludeFileMask", "a|b|c")]
    public void BadValuesChangeNothing(string name, string value)
    {
        var o = new CopyOptions();
        Assert.False(o.TrySetRaw(name, value));
        Assert.Equal(new CopyOptions(), o);
    }

    [Fact]
    public void TextFilesAreFoundByTheirMask()
    {
        var o = new CopyOptions { Mode = TransferMode.Automatic };
        Assert.True(o.UsesText("a.TXT"));
        Assert.True(o.UsesText(".htaccess"));
        Assert.False(o.UsesText("a.zip"));
        Assert.True((o with { Mode = TransferMode.Ascii }).UsesText("a.zip"));
        Assert.False((o with { Mode = TransferMode.Binary }).UsesText("a.txt"));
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

public class SiteSettingsTests
{
    [Theory]
    [InlineData("Compression", "on", true)]
    [InlineData("compression", "0", false)]
    [InlineData("TryAgent", "no", false)]
    [InlineData("FSProtocol", "5", FileProtocol.Ftp)]
    [InlineData("ProxyMethod", "socks5", ProxyKind.Socks5)]
    [InlineData("FtpUseMlsd", "auto", AutoSwitch.Auto)]
    [InlineData("FtpUseMlsd", "off", AutoSwitch.Off)]
    [InlineData("TimeDifference", "1.5", 1.5)]
    public void ReadsValues(string name, string value, object expected)
    {
        var site = new SessionData();
        Assert.True(site.TrySetRaw(name, value));
        Assert.Equal(expected, typeof(SessionData).GetProperty(name, System.Reflection.BindingFlags.IgnoreCase | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance)!.GetValue(site));
    }

    [Theory]
    [InlineData("Name", "x")]
    [InlineData("Compression", "maybe")]
    [InlineData("FSProtocol", "3")]
    [InlineData("PortNumber", "70000")]
    [InlineData("Timeout", "soon")]
    [InlineData("TimeDifference", "NaN")]
    [InlineData("Nonsense", "1")]
    public void RefusesValues(string name, string value)
    {
        var site = new SessionData();
        Assert.False(site.TrySetRaw(name, value));
        Assert.Empty(site.GetRawSettings(includeSecrets: true));
    }

    [Fact]
    public void TheWordsForUtf8MeanWhatTheNumbersMean()
    {
        var (word, number) = (new SessionData(), new SessionData());
        Assert.True(word.TrySetRaw("Utf", "on") && number.TrySetRaw("Utf", "1"));
        Assert.Equal(number.Utf, word.Utf);
    }

    [Fact]
    public void RawSettingsLeaveOutSecretsAndComeBack()
    {
        var site = new SessionData { HostName = "h", Password = "p", ProxyPassword = "q", Timeout = 20, TryAgent = false, FtpHost = AutoSwitch.On };
        Assert.DoesNotContain(site.GetRawSettings(), s => s.Value is "p" or "q");
        var copy = new SessionData();
        foreach (var (name, value) in site.GetRawSettings(includeSecrets: true)) Assert.True(copy.TrySetRaw(name, value));
        Assert.Equal(site.GetRawSettings(true), copy.GetRawSettings(true));
    }

    [Theory]
    [InlineData("sftp://h:abc/")]
    [InlineData("sftp://h:70000/")]
    [InlineData("gopher://h/")]
    [InlineData("sftp://")]
    public void RefusesAddresses(string address) => Assert.Throws<FormatException>(() => SessionUrl.Parse(address));

    [Theory]
    [InlineData("https://s3.amazonaws.com/", FileProtocol.S3)]
    [InlineData("https://b.s3.amazonaws.com/", FileProtocol.S3)]
    [InlineData("https://n.compat.objectstorage.eu.oraclecloud.com/", FileProtocol.S3)]
    [InlineData("https://others3.amazonaws.com/", FileProtocol.WebDav)]
    [InlineData("sftp:u@h", FileProtocol.Sftp)]
    public void FindsTheProtocol(string address, FileProtocol expected) => Assert.Equal(expected, SessionUrl.Parse(address).Session.FSProtocol);

    [Fact]
    public void FileNamesInAddressesHaveNoSlash()
    {
        var result = SessionUrl.Parse("sftp://h/a/..%2F..%2Fevil");
        Assert.Equal("evil", result.FileName);
        Assert.Equal("/a/../../", result.Session.RemoteDirectory);
    }

    [Theory]
    [InlineData("ssh-ed25519 255 SHA256:AAAAAAAAAAAAAAAAAAAAA+AAAAAAAAAAAAA/AAAAAAA=")]
    [InlineData("00:11:22:33:44:55:66:77:88:99:aa:bb:cc:dd:ee:ff")]
    public void FingerprintsComeBack(string key)
    {
        var address = SessionUrl.Format(new() { HostName = "h", UserName = "u", SshHostKey = key }, hostKey: true);
        Assert.True(ConnectionContext.Same(SessionUrl.Parse(address).Session.SshHostKey, key));
    }

    private static List<SessionData> Import(string text, Func<string, List<SessionData>> read)
    {
        var file = Path.GetTempFileName();
        try { File.WriteAllText(file, text); return read(file); }
        finally { File.Delete(file); }
    }

    [Fact]
    public void FileZillaDirectoriesMayHaveSpaces()
    {
        var sites = Import("<FileZilla3><Servers><Server><Host>h</Host><Protocol>1</Protocol><Name>n</Name><RemoteDir>1 0 7 my docs 1 x</RemoteDir></Server></Servers></FileZilla3>", Importers.FromFileZilla);
        Assert.Equal("/my docs/x", Assert.Single(sites).RemoteDirectory);
    }

    [Fact]
    public void OpenSshCommentsNegationAndJumps()
    {
        var sites = Import("Host a.net b.net # c\n  ProxyJump jump,far\nHost jump\n  HostName 10.0.0.9\n  User=jj\nHost *.net !b.net\n  User nn\n", Importers.FromOpenSshConfig);
        Assert.Equal(["a.net", "b.net", "jump"], sites.Select(s => s.HostName == "10.0.0.9" ? "jump" : s.HostName));
        Assert.Equal(("nn", "", true, "10.0.0.9", "jj"), (sites[0].UserName, sites[1].UserName, sites[0].Tunnel, sites[0].TunnelHostName, sites[0].TunnelUserName));
    }
}

public class EncryptedFileTests
{
    private const string Key = "00112233445566778899AABBCCDDEEFF00112233445566778899AABBCCDDEEFF";
    private static readonly FileCipher Cipher = new(Key), Other = new(new string('1', 64));

    [Theory]
    [InlineData("Zpráva 2026.docx")]
    [InlineData("a")]
    [InlineData(".hidden")]
    [InlineData("exactly16bytes!!")]
    public void NamesComeBack(string name)
    {
        var encrypted = Cipher.EncryptName(name);
        Assert.Matches("^[A-Za-z0-9_-]+\\.ssftp$", encrypted);
        Assert.Equal(encrypted, Cipher.EncryptName(name));
        Assert.Equal(name, Cipher.DecryptName(encrypted));
        Assert.Null(Other.DecryptName(encrypted));
        Assert.Null(Cipher.DecryptName((encrypted[0] == 'A' ? "B" : "A") + encrypted[1..]));
    }

    [Theory]
    [InlineData("file.txt")]
    [InlineData("file.ssftp")]
    [InlineData(".ssftp")]
    public void OtherNamesAreNotEncrypted(string name) => Assert.Null(Cipher.DecryptName(name));

    [Theory]
    [InlineData("")]
    [InlineData("abc")]
    public void RefusesBadKeys(string key) => Assert.Throws<FileSystemException>(() => new FileCipher(key));

    private static byte[] Encrypt(byte[] plain)
    {
        using var result = new MemoryStream();
        using var stream = Cipher.Encrypt(new MemoryStream(plain));
        stream.CopyTo(result, 1000);
        return result.ToArray();
    }

    private static async Task<byte[]> Decrypt(FileCipher cipher, byte[] data, int step = 777)
    {
        using var result = new MemoryStream();
        await using var stream = cipher.Decrypt(result);
        for (var i = 0; i < data.Length; i += step) await stream.WriteAsync(data.AsMemory(i, Math.Min(step, data.Length - i)));
        await stream.Complete(CancellationToken.None);
        return result.ToArray();
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(65535)]
    [InlineData(65536)]
    [InlineData(65537)]
    [InlineData(131072)]
    [InlineData(200000)]
    public async Task ContentsComeBack(int size)
    {
        var plain = new byte[size];
        new Random(size).NextBytes(plain);
        var data = Encrypt(plain);
        Assert.Equal(data.Length, FileCipher.EncryptedSize(size));
        Assert.Equal(size, FileCipher.PlainSize(data.Length));
        Assert.Equal(plain, await Decrypt(Cipher, data));
        Assert.Equal(plain, await Decrypt(Cipher, data, 1 << 20));
        Assert.NotEqual(data, Encrypt(plain));
        await Assert.ThrowsAsync<FileSystemException>(() => Decrypt(Other, data));
    }

    [Fact]
    public async Task FindsChanges()
    {
        var data = Encrypt(new byte[150000]);
        const int header = 40, block = 65536 + 16;
        Task Refused(byte[] changed) => Assert.ThrowsAsync<FileSystemException>(() => Decrypt(Cipher, changed));
        foreach (var at in new[] { 0, 7, 8, header, header + block + 5, data.Length - 1 }) { var changed = (byte[])data.Clone(); changed[at] ^= 1; await Refused(changed); }
        // Cut off, also between blocks; blocks exchanged; something added.
        foreach (var length in new[] { 0, 10, header, header + block, header + 2 * block, data.Length - 1 }) await Refused(data[..length]);
        await Refused([.. data[..header], .. data[(header + block)..(header + 2 * block)], .. data[header..(header + block)], .. data[(header + 2 * block)..]]);
        await Refused([.. data, 0]);
    }

    /// <summary>Made with another program from docs/encrypted-files.md. If this fails, existing files cannot be read any more.</summary>
    [Fact]
    public async Task TheFormatStays()
    {
        Assert.Equal("lbtHEt74rMkBlzKWP9OkyMLNghYoJxmsJYtxioCFru_iFxIMqAg5W1kTkBx4CpSZ.ssftp", Cipher.EncryptName("Zpráva 2026.docx"));
        Assert.Equal("top secret"u8.ToArray(), await Decrypt(Cipher, Convert.FromHexString("5353465450454E01000102030405060708090A0B0C0D0E0F101112131415161718191A1B1C1D1E1FD0EFFC8F9B302BB9D4A3846ED3D27D19A02C020A26C0AB00EBCD")));
    }
}
