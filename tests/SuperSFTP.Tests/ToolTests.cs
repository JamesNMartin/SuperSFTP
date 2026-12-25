using SuperSFTP.Core;
using SuperSFTP.Core.Config;
using SuperSFTP.Core.FileSystems;
using SuperSFTP.Core.Scripting;
using SuperSFTP.Core.Transfer;
using Xunit;

namespace SuperSFTP.Tests;

public class ToolTests
{
    private static ConfigStore Store(params string[] names)
    {
        var config = new ConfigStore { InMemory = true };
        foreach (var name in names) config.Sites.Add(new SessionData { Name = name, HostName = "example.com" });
        return config;
    }

    [Fact]
    public void BatchSettingsChangesMatchingSites()
    {
        var config = Store("work/web", "work/db", "home");
        config.Sites[1].Timeout = 40;
        Assert.Equal("2 site(s) matched, 1 changed.", SiteTools.BatchSettings(config, ["work/*", "Timeout=40"]).Last());
        Assert.Equal([new SessionData().Timeout, 40, 40], config.Sites.OrderBy(s => s.Name).Select(s => s.Timeout));
        Assert.Equal("3 site(s) matched, 3 changed.", SiteTools.BatchSettings(config, ["*", "Compression=1", "Timeout=20"]).Last());
        Assert.Equal("1 site(s) matched, 1 changed.", SiteTools.BatchSettings(config, ["home", "Timeout=21"]).Last());
    }

    [Theory]
    [InlineData("*")]
    [InlineData("*", "Nonsense=1")]
    [InlineData("*", "Timeout=30", "Timeout=soon")]
    public void BatchSettingsRefusesBadValuesBeforeChangingAnything(params string[] arguments)
    {
        var config = Store("a");
        var before = config.Sites[0].Timeout;
        Assert.Throws<ScriptException>(() => SiteTools.BatchSettings(config, arguments).ToList());
        Assert.Equal(before, config.Sites[0].Timeout);
    }

    [Fact]
    public void RawTransferSettingsUseTheNamesOfWinScp()
    {
        var a = ProgramArguments.Parse(["/ini=nul", "/rawtransfersettings", "PreserveTime=0", "CPSLimit=10240", "Text=rw-r-----", "ExcludeHiddenFiles=1", "/logsize=5*10M"]);
        var config = ProgramArguments.OpenConfig(a);
        var o = config.Settings.DefaultCopyOptions;
        Assert.Equal((false, 10, "640", true), (o.PreserveTime, o.SpeedLimit, o.Permissions, o.ExcludeHidden));
        Assert.Equal((10L << 20, 5), config.LogLimit);
        Assert.False(new CopyOptions().TrySetRaw("TransferMode", "7"));
        Assert.Throws<ScriptException>(() => ProgramArguments.OpenConfig(ProgramArguments.Parse(["/ini=nul", "/rawtransfersettings", "Nope=1"])));
    }

    [Fact]
    public void ListsOfValuesCanEndBeforeTheFiles()
    {
        var a = ProgramArguments.Parse(["/rawtransfersettings[2]", "A=1", "B=2", "site"]);
        Assert.Equal(["A=1", "B=2"], a.List("rawtransfersettings")!);
        Assert.Equal(["site"], a.Positional);
        a = ProgramArguments.Parse(["/rawtransfersettings", "A=1", "--", "/site"]);
        Assert.Equal(["A=1"], a.List("rawtransfersettings")!);
        Assert.Equal(["/site"], a.Positional);
        a = ProgramArguments.Parse(["/parameter", "//", "/one", "two"]);
        Assert.Equal(["/one", "two"], a.List("parameter")!);
    }

    [Theory]
    [InlineData("2048", 2048, 0)]
    [InlineData("3*1K", 1024, 3)]
    [InlineData("x*1K", 0, -1)]
    [InlineData("0", 0, -1)]
    [InlineData("", 0, -1)]
    [InlineData("99999999999G", 0, -1)]
    public void ReadsLogSizes(string text, long size, int count)
    {
        if (count < 0) Assert.Throws<ScriptException>(() => ProgramArguments.ParseLogSize(text));
        else Assert.Equal((size, count), ProgramArguments.ParseLogSize(text));
    }

    [Fact]
    public void LogsStartAnewWhenTheyAreFull()
    {
        var folder = Directory.CreateTempSubdirectory("ssftp-log-").FullName;
        try
        {
            var path = Path.Combine(folder, "a.log");
            using (var log = new SessionLog { MaxSize = 200, MaxCount = 2 })
            {
                log.OpenFile(path, append: false);
                for (var i = 0; i < 40; i++) log.Info($"line number {i}");
            }
            var files = Directory.GetFiles(folder);
            Assert.Equal(3, files.Length);
            Assert.All(files, f => Assert.InRange(new FileInfo(f).Length, 1, 300));
            Assert.Contains("line number 39", files.Select(File.ReadAllText).Aggregate(string.Concat));
        }
        finally { Directory.Delete(folder, true); }
    }
}
