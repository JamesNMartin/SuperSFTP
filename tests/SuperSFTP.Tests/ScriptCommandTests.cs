using System.Text;
using System.Xml.Linq;
using SuperSFTP.Core.Config;
using SuperSFTP.Core.FileSystems;
using SuperSFTP.Core.Scripting;
using SuperSFTP.Core.Transfer;
using Xunit;

namespace SuperSFTP.Tests;

/// <summary>The notation of scripts and the command line, as far as it needs no server.</summary>
public class ScriptNotationTests
{
    private static readonly DateTime Now = new(2025, 3, 4, 5, 6, 8);

    [Theory]
    [InlineData("%TIMESTAMP+2H#hh%", "07")]
    [InlineData("%TIMESTAMP-1Y#yy mmm d%", "24 Mar 4")]
    [InlineData("%timestamp#hh-mm'h'%", "05-06h")]
    [InlineData("open sftp://u:a%20%40b@h/", "open sftp://u:a%20%40b@h/")] // a piece of an address, not parameter 20
    [InlineData("%NO_SUCH_VARIABLE%", "%NO_SUCH_VARIABLE%")]
    public void ExpandsTimesAndLeavesTheRest(string text, string expected) => Assert.Equal(expected, ScriptText.Expand(text, [], Now));

    [Fact]
    public void ATimeOutOfRangeIsAnError() => Assert.Throws<ScriptException>(() => ScriptText.Expand("%TIMESTAMP-9999Y#yyyy%", [], Now));

    [Theory]
    [InlineData("plain")]
    [InlineData("with \"quotes\" and spaces")]
    [InlineData("")]
    public void QuotedWordsAreReadBack(string word) => Assert.Equal([word, "x"], ScriptText.Split(ScriptText.Quote(word) + " x"));

    [Fact]
    public void WordsAfterTheSeparatorBelongToSomeLists()
    {
        var a = ProgramArguments.Parse(["/synchronize", "//", "C:\\web", "/var/www"]);
        Assert.Equal(["C:\\web", "/var/www"], a.List("synchronize")!);
        // No switch has a slash in its name.
        Assert.Equal(["/var/www/"], ProgramArguments.Parse(["/var/www/"]).Positional);
    }

    [Fact]
    public void SwitchesOfPuttygenAreUnderstood()
    {
        var a = ProgramArguments.Parse(["-keygen", "a.pem", "-o", "a.ppk", "-C", "my key", "--old-passphrase", "x"]);
        Assert.Equal(("a.pem", "a.ppk", "my key", "x"), (a.Positional.Single(), a.Value("output"), a.Value("comment"), a.Value("passphrase")));
        Assert.Equal("key.pub", ProgramArguments.Parse(["/copyid", "-i", "key.pub", "u@h"]).Value("identity"));
    }

    [Fact]
    public void SwitchesOfOpenChangeTheSession()
    {
        var secret = Path.GetTempFileName();
        try
        {
            File.WriteAllLines(secret, ["from a file", "not this"]);
            var s = Parse("ftp://h/", "-implicit", "-username=a;b", $"-password={secret}", "-passwordsfromfiles", "-certificate=aa:bb;cc:dd", "-passive=off", "-timeout=40");
            Assert.Equal((TlsMode.Implicit, 990, "a;b", "from a file", "aa:bb\ncc:dd", false, 40), (s.Ftps, s.PortNumber, s.UserName, s.Password, s.SshHostKey, s.FtpPasvMode, s.Timeout));
        }
        finally { File.Delete(secret); }
        Assert.Equal(2121, Parse("ftp://h:2121/", "-explicit").PortNumber);
        Assert.Throws<ScriptException>(() => Parse("ftp://h/", "-timeout=soon"));
        Assert.Throws<ScriptException>(() => Parse("ftp://h/", "-rawsettings", "Nonsense=1"));

        static SessionData Parse(params string[] words)
        {
            var a = new Arguments(words, "-", new HashSet<string> { "rawsettings" });
            return ScriptEngine.ParseSession(a.Positional[0], a, new ConfigStore { InMemory = true });
        }
    }

    [Fact]
    public void RawConfigurationTakesSectionsAndRefusesNonsense()
    {
        var s = ProgramArguments.OpenConfig(ProgramArguments.Parse(["/ini=nul", "/rawconfig", @"Interface\ExternalIpAddress=198.51.100.10", @"Logging\LogProtocol=1"])).Settings;
        Assert.Equal(("198.51.100.10", 1), (s.ExternalIpAddress, s.LogLevel));
        foreach (var bad in (string[])["Nope=1", "MasterPasswordVerifier=x", "LogLevel"]) Assert.Throws<ScriptException>(() => ProgramArguments.OpenConfig(ProgramArguments.Parse(["/ini=nul", "/rawconfig", bad])));
    }

    [Fact]
    public void EveryCommandHasHelp()
    {
        Assert.Equal(27, ScriptHelp.All.Count);
        Assert.All(ScriptHelp.All, c => Assert.Same(c, ScriptHelp.Find(c.Name)));
        Assert.All(ScriptHelp.All, c => Assert.All(c.Aliases, a => Assert.Same(c, ScriptHelp.Find(a))));
        Assert.Equal("synchronize", ScriptHelp.Find("syn").Name);
    }

    [Theory]
    [InlineData("rm \"\"", "is empty")]
    [InlineData("rm", "Missing parameter")]
    [InlineData("pwd x", "Too many parameters")]
    [InlineData("pwd", "no session")]
    [InlineData("option reconnecttime 0", "Unknown value")]
    [InlineData("session 7", "no session '7'")]
    public async Task RefusesWhatCannotBeMeant(string line, string message)
    {
        var output = new StringWriter();
        await using var script = new ScriptEngine(new ConfigStore { InMemory = true }, new BatchHost(output));
        Assert.False(await script.RunLineAsync(line));
        Assert.Contains(message, output.ToString());
        Assert.True(script.AnyError);
    }

    [Fact]
    public async Task OptionsAndEcho()
    {
        var output = new StringWriter();
        await using var script = new ScriptEngine(new ConfigStore { InMemory = true }, new BatchHost(output));
        Assert.Equal(0, await script.RunAsync(["option echo on", "option batch continue", "option", "echo a  \"b\" %1%", "exit", "nonsense"], ["c"]));
        Assert.Contains("> echo a  \"b\" c", output.ToString());
        Assert.Contains("reconnecttime   120", output.ToString());
        Assert.True(script.Exited);
    }

    [Fact]
    public async Task NamesCannotRunCommands()
    {
        async Task<string> Expand(string template, bool local, string file) => await new CustomCommandTemplate(template, local).ExpandAsync(new() { File = file, Files = [file] }, [], _ => Task.FromResult("x; rm -rf ~\n"));
        Assert.Equal("rm './-r f'", await Expand("rm !", false, "-r f"));
        Assert.Equal("cat 'x; rm -rf ~'", await Expand("cat !`list`", false, ""));
        Assert.Equal("type \"a\"\" & calc\"", await Expand("type \"!\"", true, "a\" & calc"));
        Assert.Throws<FormatException>(() => new CustomCommandTemplate("x ! !&", false));
        Assert.Throws<FormatException>(() => new CustomCommandTemplate("x !`y !`", false));
    }

    [Fact]
    public void GeneratedCodeHasNoSecretsUnlessAsked()
    {
        var data = new SessionData { HostName = "h", UserName = "u", Password = "top-secret", Passphrase = "top-secret", ProxyPassword = "top-secret", ProxyMethod = ProxyKind.Socks5 };
        foreach (var format in Enum.GetValues<CodeFormat>())
        {
            Assert.DoesNotContain("top-secret", CodeGenerator.Generate(format, data, [], false, "c.exe"));
            Assert.Contains("top-secret", CodeGenerator.Generate(format, data, [], true, "c.exe"));
        }
        data.Password = "100%";
        Assert.Contains("%%25", CodeGenerator.Generate(CodeFormat.Batch, data, [], true, "c.exe"));
        Assert.Contains(@"""lcd """"C:\my files\\""""""", CodeGenerator.Generate(CodeFormat.Batch, data, ["lcd \"C:\\my files\\\""], true, "c.exe"));
    }

    [Fact]
    public void TheXmlLogIsValidWhateverIsInIt()
    {
        var file = Path.GetTempFileName();
        try
        {
            using (var log = new XmlLog(file) { Groups = true, SessionName = "a&b" })
            {
                log.BeginGroup("nothing happens here");
                log.BeginGroup("call <x>");
                log.Write("call", null, XmlLog.Value("command", "<x>"), XmlLog.Value("output", "bell \a, emoji \U0001F600, half \uD83D"));
                log.Failure("no \0");
            }
            XNamespace ns = XmlLog.Namespace;
            var root = XDocument.Load(file).Root!;
            var group = Assert.Single(root.Elements(ns + "group"));
            Assert.Equal(("a&b", "call <x>"), (root.Attribute("name")!.Value, group.Attribute("name")!.Value));
            Assert.Equal("true", group.Element(ns + "call")!.Element(ns + "result")!.Attribute("success")!.Value);
            Assert.Contains("\U0001F600", group.Element(ns + "call")!.Element(ns + "output")!.Attribute("value")!.Value);
        }
        finally { File.Delete(file); }
    }
}

/// <summary>The same with a server.</summary>
public sealed partial class ScriptEngineTests
{
    private sealed class PipeHost(TextWriter output, byte[] input) : IScriptHost
    {
        private readonly BatchHost _inner = new(output);
        public MemoryStream Output { get; } = new();
        public Stream OpenInput() => new MemoryStream(input);
        public Stream OpenOutput() => Output;
        public void Print(string line) => _inner.Print(line);
        public void Progress(string? line) { }
        public void Banner(string text) { }
        public Task<int?> ChooseAsync(string question, IReadOnlyList<string> options, CancellationToken ct) => _inner.ChooseAsync(question, options, ct);
        public Task<string[]?> PromptAsync(string title, string instructions, IReadOnlyList<Prompt> prompts, CancellationToken ct) => _inner.PromptAsync(title, instructions, prompts, ct);
        public Task<TrustAnswer> ConfirmTrustAsync(TrustQuestion question, CancellationToken ct) => _inner.ConfirmTrustAsync(question, ct);
    }

    private readonly StringWriter _output = new();

    private async Task<ScriptEngine> Open(IScriptHost? host = null)
    {
        var script = new ScriptEngine(Config, host ?? new BatchHost(_output)) { LocalDirectory = LocalDir }.Unattended();
        var data = Data;
        (data.SshHostKey, data.RemoteDirectory) = ("*", RemoteDir);
        await script.OpenAsync(data);
        return script;
    }

    [Fact]
    public async Task TheScanNeedsNoUserName()
    {
        var data = Data;
        data.UserName = "";
        Assert.Equal(await SiteTools.FingerprintScanAsync(Data), await SiteTools.FingerprintScanAsync(data));
    }

    [Fact]
    public async Task ARefusedPasswordIsNamedInBatchMode()
    {
        var script = new ScriptEngine(Config, new BatchHost(_output)).Unattended();
        await using (script)
        {
            var data = Data;
            (data.SshHostKey, data.Password) = ("*", "wrong");
            await Assert.ThrowsAnyAsync<Exception>(() => script.OpenAsync(data));
        }
        Assert.Contains("refused: Password", _output.ToString());
    }

    private async Task<List<string>> Names() => [.. (await Fs.ListAsync(RemoteDir)).Select(i => i.Name).Order(StringComparer.Ordinal)];

    [Fact]
    public async Task TransfersTheStandardInputAndOutput()
    {
        var content = Encoding.UTF8.GetBytes("piped\n");
        var host = new PipeHost(_output, content);
        await using var script = await Open(host);
        Assert.Equal(0, await script.RunAsync(["put - piped.txt", "get piped.txt -"]));
        Assert.Equal(content, host.Output.ToArray());
        Assert.False(await script.RunLineAsync("put -")); // without a name
    }

    [Fact]
    public async Task SwitchesOfTransfers()
    {
        WriteLocal("old.log", 10);
        File.SetLastWriteTimeUtc(WriteLocal("new.log", 20), new DateTime(2025, 5, 1, 0, 0, 0, DateTimeKind.Utc));
        await using var script = await Open();
        Assert.Equal(0, await script.RunAsync(["put -latest *.log", "put -append old.log ./new.log", "put -delete old.log"]));
        Assert.Equal(["new.log", "old.log"], await Names());
        Assert.Equal(30, (await Item(Fs, RemoteDir + "/new.log")).Size);
        Assert.False(File.Exists(Path.Combine(LocalDir, "old.log")));
        Assert.False(await script.RunLineAsync("put -append -resume new.log"));
        Assert.False(await script.RunLineAsync("get *.log one.name")); // both would get the same name
    }

    [Fact]
    public async Task AMaskWithoutFilesFailsOnlyWhenAsked()
    {
        await using var script = await Open();
        Assert.True(await script.RunLineAsync("rm *.none"));
        Assert.True(await script.RunLineAsync("option failonnomatch on"));
        foreach (var line in (string[])["rm *.none", "ls *.none", "get *.none", "put *.none", "synchronize remote . ."]) Assert.False(await script.RunLineAsync(line), line);
    }

    [Fact]
    public async Task DeletesLinksAndNotWhatTheyLeadTo()
    {
        WriteLocal("a.txt", 5);
        await using var script = await Open();
        Assert.Equal(0, await script.RunAsync(["mkdir real", "put a.txt real/", "ln real link", "rm link"]));
        Assert.Equal(["real"], await Names());
        Assert.False(await script.RunLineAsync("rmdir real/a.txt"));
        Assert.False(await script.RunLineAsync("rm /"));
        // A directory without a slash at its end is not a target.
        Assert.False(await script.RunLineAsync("put a.txt real"));
        Assert.True(await script.RunLineAsync("ls real"));
        Assert.Contains("a.txt", _output.ToString());
    }

    [Fact]
    public async Task ContinueSkipsWhatFailsAndRemembersIt()
    {
        WriteLocal("a.txt", 5);
        WriteLocal("b.txt", 5);
        await Fs.CreateDirectoryAsync(RemoteDir + "/a.txt");
        await using var script = await Open();
        Assert.Equal(1, await script.RunAsync(["option batch continue", "put a.txt b.txt ./"]));
        Assert.Equal(5, (await Item(Fs, RemoteDir + "/b.txt")).Size);
    }

    [Fact]
    public async Task AnUnknownKeyIsRefusedAndShown()
    {
        await using var script = new ScriptEngine(Config, new BatchHost(_output)).Unattended();
        Assert.False(await script.RunLineAsync($"open sftp://{User}:{TestPassword}@127.0.0.1:2222/ -rawsettings TryAgent=0"));
        Assert.Contains("SHA256:", _output.ToString());
        Assert.DoesNotContain(TestPassword, _output.ToString());
    }

    [Fact]
    public async Task ANewDirectoryWithFilesIsKeptUpToDate()
    {
        var folder = Directory.CreateDirectory(Path.Combine(LocalDir, "watch")).FullName;
        await using var script = await Open();
        using var stop = new CancellationTokenSource(20_000);
        var watching = script.RunLineAsync("keepuptodate watch", ct: stop.Token);
        await Task.Delay(700);
        Directory.CreateDirectory(Path.Combine(folder, "x", "y"));
        File.WriteAllText(Path.Combine(folder, "x", "y", "deep.txt"), "hello");
        for (var i = 0; i < 100 && await Fs.StatAsync(RemoteDir + "/x/y/deep.txt") is not { Size: 5 }; i++) await Task.Delay(100);
        Assert.Equal(5, (await Item(Fs, RemoteDir + "/x/y/deep.txt")).Size);
        await stop.CancelAsync();
        Assert.True(await watching);
        Assert.False(script.AnyError);
    }
}
