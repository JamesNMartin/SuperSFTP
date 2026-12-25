using Microsoft.Win32;
using SuperSFTP.Core.Config;
using SuperSFTP.Core.Scripting;
using Xunit;

namespace SuperSFTP.Tests;

/// <summary>Installs a few small files with a registry key and folders of its own, so nothing on this computer changes.</summary>
public sealed class InstallationTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("ssftp-install-").FullName;
    private readonly string _keyName = $@"Software\SuperSFTP-Tests-{Guid.NewGuid():N}";
    private readonly RegistryKey _key;
    private readonly Installation _installation;
    private string Source => Path.Combine(_root, "source");
    private string Target => Path.Combine(_root, "target [1]");

    public InstallationTests()
    {
        _key = Registry.CurrentUser.CreateSubKey(_keyName);
        _installation = new() { User = _key, StartMenuFolder = Path.Combine(_root, "start"), DesktopFolder = Path.Combine(_root, "desktop"), SendToFolder = Path.Combine(_root, "sendto") };
        Put(Source, "SuperSFTP.exe", "1"); Put(Source, "SuperSFTP.Automation.exe", "1"); Put(Source, "Translations/de.json", "{}"); Put(Source, "old/gone.dll", "x"); Put(Source, "Settings/sites.json", "private");
    }

    public void Dispose() { _key.Dispose(); Registry.CurrentUser.DeleteSubKeyTree(_keyName, false); Directory.Delete(_root, true); }

    private static void Put(string folder, string name, string text) { var file = Path.Combine(folder, name); Directory.CreateDirectory(Path.GetDirectoryName(file)!); File.WriteAllText(file, text); }
    private InstallOptions All => new(Target, true, true, true, true, true);

    [Fact]
    public void InstallsUpdatesAndRemoves()
    {
        using (var environment = _key.CreateSubKey("Environment")) environment.SetValue("Path", @"%USERPROFILE%\bin;C:\Tools", RegistryValueKind.ExpandString);
        _installation.Install(Source, All, "1.0.0");
        Assert.Equal(All, _installation.Current);
        Assert.True(File.Exists(Path.Combine(Target, "Translations", "de.json")));
        Assert.False(Directory.Exists(Path.Combine(Target, "Settings")));
        Assert.True(File.Exists(Path.Combine(_root, "start", "SuperSFTP.lnk")) && File.Exists(Path.Combine(_root, "desktop", "SuperSFTP.lnk")) && File.Exists(Path.Combine(_root, "sendto", "SuperSFTP (upload).lnk")));
        Assert.True(_installation.HandlesLinks(Path.Combine(Target, "SuperSFTP.exe")));
        foreach (var (name, id) in Installation.AutomationClasses)
        {
            using (var progId = _key.OpenSubKey($@"Software\Classes\SuperSFTP.{name}\CLSID")) Assert.Equal(id, progId?.GetValue(""));
            foreach (var part in new[] { "", @"Wow6432Node\" })
                using (var command = _key.OpenSubKey($@"Software\Classes\{part}CLSID\{id}\LocalServer32")) Assert.Equal($"\"{Path.Combine(Target, "SuperSFTP.Automation.exe")}\"", command?.GetValue(""));
        }
        using (var environment = _key.OpenSubKey("Environment")!)
        {
            Assert.Equal(@"%USERPROFILE%\bin;C:\Tools;" + Target, environment.GetValue("Path", null, RegistryValueOptions.DoNotExpandEnvironmentNames));
            Assert.Equal(RegistryValueKind.ExpandString, environment.GetValueKind("Path"));
        }

        File.Delete(Path.Combine(Source, "old", "gone.dll"));
        Put(Source, "SuperSFTP.exe", "2");
        Put(Target, "mine.txt", "kept");
        _installation.Install(Source, All with { Desktop = false }, "1.1.0");
        Assert.Equal("2", File.ReadAllText(Path.Combine(Target, "SuperSFTP.exe")));
        Assert.False(Directory.Exists(Path.Combine(Target, "old")));
        Assert.False(File.Exists(Path.Combine(_root, "desktop", "SuperSFTP.lnk")));

        Assert.True(_installation.Uninstall());
        Assert.Null(_installation.Current);
        Assert.Equal(["mine.txt"], Directory.EnumerateFileSystemEntries(Target).Select(f => Path.GetFileName(f)!));
        Assert.Empty(Directory.EnumerateFiles(Path.Combine(_root, "start")).Concat(Directory.EnumerateFiles(Path.Combine(_root, "sendto"))));
        using (var environment = _key.OpenSubKey("Environment")!) Assert.Equal(@"%USERPROFILE%\bin;C:\Tools", environment.GetValue("Path", null, RegistryValueOptions.DoNotExpandEnvironmentNames));
        using var classes = _key.OpenSubKey(@"Software\Classes");
        // The containers of class numbers belong to Windows, so they stay even when they are empty.
        Assert.DoesNotContain(classes?.GetSubKeyNames() ?? [], n => n is not ("CLSID" or "Wow6432Node"));
        using var ids = _key.OpenSubKey(@"Software\Classes\CLSID");
        Assert.Empty(ids?.GetSubKeyNames() ?? []);
        using var software = _key.OpenSubKey(@"Software\SuperSFTP");
        Assert.Null(software);
    }

    [Fact]
    public void MovesToAnotherFolder()
    {
        _installation.Install(Source, All, "1.0.0");
        var other = Path.Combine(_root, "other");
        _installation.Install(Source, All with { Folder = other }, "1.0.0");
        Assert.False(Directory.Exists(Target));
        Assert.Equal(other, _installation.Current!.Folder);
    }

    [Fact]
    public void RefusesFoldersOfOtherThings()
    {
        Put(Target, "SuperSFTP.exe", "somebody else's");
        Assert.Throws<IOException>(() => _installation.Install(Source, All, "1.0.0"));
        Assert.Throws<IOException>(() => _installation.Install(Source, All with { Folder = @"C:\" }, "1.0.0"));
        Assert.Throws<IOException>(() => _installation.Install(Source, All with { Folder = "relative" }, "1.0.0"));
        Assert.Throws<IOException>(() => _installation.Install(Source, All with { Folder = Path.Combine(Source, "sub") }, "1.0.0"));
        Assert.Throws<IOException>(() => _installation.Install(Source, All with { Folder = _root }, "1.0.0"));
        Assert.Equal("somebody else's", File.ReadAllText(Path.Combine(Target, "SuperSFTP.exe")));
        Assert.Null(_installation.Current);
    }

    [Fact]
    public void ADamagedListDoesNotReachOtherFolders()
    {
        _installation.Install(Source, All, "1.0.0");
        Put(_root, "precious.txt", "x");
        File.AppendAllLines(Path.Combine(Target, "installed-files.txt"), [@"..\precious.txt", Path.Combine(_root, "precious.txt")]);
        _installation.Uninstall();
        Assert.True(File.Exists(Path.Combine(_root, "precious.txt")));
    }

    [Fact]
    public void LinksOfOtherProgramsStay()
    {
        using (var other = _key.CreateSubKey(@"Software\Classes\sftp\shell\open\command")) other.SetValue("", "\"C:\\other.exe\" \"%1\"");
        _installation.Install(Source, All, "1.0.0");
        _installation.Uninstall();
        using var left = _key.OpenSubKey(@"Software\Classes\sftp\shell\open\command");
        Assert.Equal("\"C:\\other.exe\" \"%1\"", left?.GetValue(""));
    }

    [Fact]
    public void LinksCannotBringSwitchesOrSettings()
    {
        var a = ProgramArguments.Parse(["/unsafe", "sftp://u;fingerprint=abc;x-proxytelnetcommand=calc;x-proxymethod=5@example.com/dir/", "/upload", @"C:\secret.txt", "/console"]);
        Assert.Single(a.Positional);
        Assert.False(a.Has("upload") || a.Has("console"));
        var s = ScriptEngine.ParseSession(a.Positional[0], a, new ConfigStore { InMemory = true });
        Assert.Equal(("u", "example.com", "/dir/"), (s.UserName, s.HostName, s.RemoteDirectory));
        Assert.Equal((new SessionData().ProxyTelnetCommand, new SessionData().ProxyMethod, ""), (s.ProxyTelnetCommand, s.ProxyMethod, s.SshHostKey));
        Assert.Empty(ProgramArguments.Parse(["/unsafe", "/script=http://example.com/x"]).Positional);
        Assert.False(ProgramArguments.Parse(["/unsafe", "/script=http://example.com/x"]).Has("script"));
        Assert.Empty(ProgramArguments.Parse(["/unsafe", "my stored site"]).Positional);
    }
}
