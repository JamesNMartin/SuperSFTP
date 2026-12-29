using System.Xml.Linq;
using SuperSFTP.Core.Config;
using SuperSFTP.Core.Scripting;
using Xunit;

namespace SuperSFTP.Tests;

public class ScriptTextTests
{
    [Fact]
    public void SplitsQuotedArguments() => Assert.Equal(["put", @"C:\a b\*.txt", "say \"hi\"", ""], ScriptText.Split("put \"C:\\a b\\*.txt\" \"say \"\"hi\"\"\" \"\""));

    [Theory]
    [InlineData("get %1% %2%", "get a b c")]
    [InlineData("x%3%y", "xy")]
    [InlineData("%TIMESTAMP%", "20250304050608")]
    [InlineData("a-%TIMESTAMP-1D#yyyy-mm-dd%.zip", "a-2025-03-03.zip")]
    [InlineData("%TIMESTAMP#hh:nn:ss%", "05:06:08")]
    [InlineData("100% of 50%", "100% of 50%")]
    public void ExpandsVariables(string text, string expected) => Assert.Equal(expected, ScriptText.Expand(text, ["a", "b c"], new DateTime(2025, 3, 4, 5, 6, 8)));

    [Fact]
    public void ReadsProgramArguments()
    {
        var a = ProgramArguments.Parse(["/ini=nul", "sftp://u@h/", "/log=C:\\x.log", "/command", "open x", "ls /var", "/parameter", "one", "--", "/two", "/rawsettings", "Compression=1"]);
        Assert.Equal(["open x", "ls /var"], a.List("command")!);
        Assert.Equal("nul", a.Value("ini"));
        Assert.Contains("sftp://u@h/", a.Positional);
        Assert.False(a.Has("console"));
    }

    [Theory]
    [InlineData("touch \"!\"", false, "a $(x) \"b\".txt", "touch \"a \\$(x) \\\"b\\\".txt\"")]
    [InlineData("touch !", false, "it's; rm -rf ~", @"touch 'it'\''s; rm -rf ~'")]
    [InlineData("touch '!'", false, "it's", @"touch 'it'\''s'")]
    [InlineData("echo hey!! !/ !@:!# !U", false, "f", "echo hey! /var/www h:22 u")]
    [InlineData("notepad \"!\"", true, @"C:\a b.txt", "notepad \"C:\\a b.txt\"")]
    [InlineData("notepad !", true, @"C:\a&calc.txt", "notepad \"C:\\a&calc.txt\"")]
    public async Task ExpandsCustomCommands(string template, bool local, string file, string expected)
    {
        var context = new CommandContext { Session = new() { HostName = "h", UserName = "u" }, RemoteDirectory = "/var/www/", File = file };
        Assert.Equal(expected, await new CustomCommandTemplate(template, local).ExpandAsync(context, []));
    }

    [Fact]
    public async Task ExpandsPromptsAndFileLists()
    {
        var t = new CustomCommandTemplate("tar -cz -f \"!?&Archive name:?archive.tgz!\" !& !?Raw[\\]?x!", false);
        Assert.Equal([new("Archive name:", "archive.tgz"), new("Raw", "x")], t.Prompts);
        Assert.True(t.UsesFileList);
        Assert.Equal("tar -cz -f \"my \\\"x\\\".tgz\" 'a b' c.txt | wc", await t.ExpandAsync(new() { Files = ["a b", "c.txt"] }, ["my \"x\".tgz", "| wc"]));
        Assert.Throws<FormatException>(() => new CustomCommandTemplate("!?no end", false));
    }

    [Fact]
    public void GeneratedOpenCommandParsesBack()
    {
        var data = new SessionData { HostName = "h.example", UserName = "u", Password = "p @%\"", PublicKeyFile = @"C:\my keys\k.ppk", Compression = true, SshHostKey = "SHA256:abc", PostLoginCommands = "a b" };
        var tokens = ScriptText.Split(CodeGenerator.OpenCommand(data, true));
        var back = ScriptEngine.ParseSession(null, new Arguments(["x"], "-", new HashSet<string>()), new ConfigStore { InMemory = true });
        Assert.False(back.CanConnect);
        var args = new Arguments(tokens.Skip(1), "-", new HashSet<string> { "rawsettings" });
        back = ScriptEngine.ParseSession(args.Positional[0], args, new ConfigStore { InMemory = true });
        Assert.Equal((data.HostName, data.UserName, data.Password, data.PublicKeyFile, true, data.SshHostKey, "a b"), (back.HostName, back.UserName, back.Password, back.PublicKeyFile, back.Compression, back.SshHostKey, back.PostLoginCommands));
        foreach (var format in Enum.GetValues<CodeFormat>()) Assert.Contains("h.example", CodeGenerator.Generate(format, data, ["put x"], false, "c.exe"));
    }
}

public sealed partial class ScriptEngineTests : ServerTests
{
    protected override SessionData Data => new() { HostName = "127.0.0.1", PortNumber = 2222, UserName = User, Password = TestPassword, TryAgent = false };

    private async Task<(int Code, string Output)> Run(params string[] lines)
    {
        var output = new StringWriter();
        await using var script = new ScriptEngine(Config, new BatchHost(output)) { LocalDirectory = LocalDir }.Unattended();
        script.Xml = new XmlLog(Path.Combine(LocalDir, "log.xml")) { Groups = true };
        var code = await script.RunAsync([$"open sftp://{User}:{TestPassword}@127.0.0.1:2222{RemoteDir}/ -hostkey=* -rawsettings TryAgent=0", .. lines]);
        return (code, output.ToString());
    }

    [Fact]
    public async Task RunsATypicalScript()
    {
        WriteLocal("a one.txt", 1000);
        WriteLocal("b.txt", 2000, 2);
        WriteLocal("site\\x\\deep.bin", 3000, 3);
        Directory.CreateDirectory(Path.Combine(LocalDir, "down"));
        var (code, output) = await Run("# comment", "mkdir up", "put -permissions=600 *.txt up/*.bak", "ls up", "cd up", "pwd", "mv \"a one.bak\" ../renamed.txt", "chmod 640 b.bak", "stat b.bak",
            "checksum sha-256 b.bak", "cp b.bak c.bak", "cd ..", "get *.txt down\\", "call echo $((40+2))", "synchronize remote site mirror", "mkdir mirror2", "synchronize -preview remote site mirror2",
            "synchronize remote site mirror2", "synchronize remote site mirror2", "ln renamed.txt link", "rm link", "rmdir up", "echo done  here", "exit");
        Assert.True(code == 1 && output.Contains("mirror"), output); // "mirror" does not exist: abort there
        Assert.DoesNotContain("done  here", output);
        Assert.Contains("rw-r-----", output);
        Assert.Contains("42", output);
        Assert.Equal(Hash(Path.Combine(LocalDir, "a one.txt")), Hash(Path.Combine(LocalDir, "down", "renamed.txt")));
        XNamespace ns = XmlLog.Namespace;
        var xml = XDocument.Load(Path.Combine(LocalDir, "log.xml"));
        Assert.Equal(2, xml.Descendants(ns + "upload").Count());
        Assert.Single(xml.Descendants(ns + "failure"));

        (code, output) = await Run("option batch continue", "synchronize -preview remote site mirror", "mkdir mirror2", "synchronize -preview remote site mirror2", "synchronize remote site mirror2", "synchronize remote site mirror2", "ln renamed.txt link", "rm link", "rmdir up", "ls", "echo done  here", "exit");
        Assert.Equal(1, code);
        Assert.Contains("New file:", output);
        Assert.Contains("Nothing to synchronize.", output);
        Assert.Contains("done  here", output);
        Assert.Equal(["mirror2", "renamed.txt"], (await Fs.ListAsync(RemoteDir)).Select(i => i.Name).Order());
        Assert.Equal(3000, (await Item(Fs, RemoteDir + "/mirror2/x/deep.bin")).Size);
    }

    [Theory]
    [InlineData("get nothing-here.txt", "does not exist")]
    [InlineData("frobnicate", "Unknown command")]
    [InlineData("s", "Ambiguous")]
    [InlineData("get -wrong=1 x", "Unknown switch")]
    [InlineData("call exit 3", "return code 3")]
    [InlineData("put a b c", "does not exist")]
    [InlineData("option batch maybe", "Unknown value")]
    public async Task ReportsErrors(string line, string message)
    {
        var (code, output) = await Run(line);
        Assert.Equal(1, code);
        Assert.Contains(message, output);
    }

    [Fact]
    public async Task ReconnectsToASecondSessionAndSwitches()
    {
        var (code, output) = await Run($"open sftp://{User}:{TestPassword}@127.0.0.1:2222/ -hostkey=* -rawsettings TryAgent=0", "session", "pwd", "session 1", "pwd", "close 2", "pwd");
        Assert.Equal(0, code);
        Assert.Contains("Active session: [2]", output);
        Assert.Contains(RemoteDir, output);
    }

    [Fact]
    public async Task KeepsRemoteUpToDate()
    {
        var folder = Directory.CreateDirectory(Path.Combine(LocalDir, "watch")).FullName;
        await using var script = new ScriptEngine(Config, new BatchHost(TextWriter.Null)) { LocalDirectory = LocalDir }.Unattended();
        using var stop = new CancellationTokenSource(20_000);
        var data = Data;
        data.SshHostKey = "*";
        await script.OpenAsync(data);
        var watching = script.RunLineAsync($"keepuptodate -delete watch {RemoteDir}", ct: stop.Token);
        await Task.Delay(700);
        File.WriteAllText(Path.Combine(folder, "new.txt"), "hello");
        await Until(async () => await Fs.StatAsync(RemoteDir + "/new.txt") is { Size: 5 });
        File.Delete(Path.Combine(folder, "new.txt"));
        await Until(async () => await Fs.StatAsync(RemoteDir + "/new.txt") == null);
        await stop.CancelAsync();
        Assert.True(await watching);
    }

    private static async Task Until(Func<Task<bool>> condition)
    {
        for (var i = 0; i < 100; i++) { if (await condition()) return; await Task.Delay(100); }
        Assert.Fail("The change did not arrive.");
    }
}
