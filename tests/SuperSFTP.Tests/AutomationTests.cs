extern alias automation;
using System.Diagnostics;
using System.Text;
using automation::SuperSFTP.Automation;
using SuperSFTP.Core.Config;
using SuperSFTP.Core.Files;
using SuperSFTP.Core.FileSystems;
using Xunit;
using AutomationSession = automation::SuperSFTP.Automation.Session;
using EnumerationOptions = automation::SuperSFTP.Automation.EnumerationOptions;
using FilePermissions = automation::SuperSFTP.Automation.FilePermissions;
using Paths = automation::SuperSFTP.Automation.RemotePath;
using TransferMode = automation::SuperSFTP.Automation.TransferMode;

namespace SuperSFTP.Tests;

public sealed class AutomationTypeTests
{
    [Fact]
    public void PathsAreTranslated()
    {
        Assert.Equal("/a/b[*]c", Paths.EscapeFileMask("/a/b*c"));
        Assert.True(new FileMask(Paths.EscapeFileMask("a<b[1]*.txt")).Matches("a<b[1]*.txt", false));
        Assert.Equal(@"/a/b\*c", Paths.EscapeOperationMask("/a/b*c"));
        Assert.Equal(@"C:\web\x\y.txt", Paths.TranslateRemotePathToLocal("/var/www/x/y.txt", "/var/www", @"C:\web"));
        Assert.Equal("/var/www/x/y.txt", Paths.TranslateLocalPathToRemote(@"C:\web\x\y.txt", @"C:\web\", "/var/www/"));
        Assert.Equal(@"C:\web\", Paths.TranslateRemotePathToLocal("/var/www", "/var/www/", @"C:\web"));
        Assert.Throws<InvalidOperationException>(() => Paths.TranslateRemotePathToLocal("/etc/x", "/var/www", @"C:\web"));
        Assert.Equal(["/", "", null, "/a"], new[] { "/a", "a", "/", "/a/b" }.Select(Paths.GetDirectoryName));
        Assert.Equal(["/a/b", "/b", "a/", "b"], [Paths.Combine("/a", "b"), Paths.Combine("/a", "/b"), Paths.Combine("a/", ""), Paths.Combine("", "b")]);
    }

    [Fact]
    public void PermissionsHaveAllForms()
    {
        var p = new FilePermissions { Octal = "0644" };
        Assert.Equal(("rw-r--r--", 0x1A4, true, false), (p.Text, p.Numeric, p.OtherRead, p.OtherWrite));
        (p.UserExecute, p.SetUid) = (true, true);
        Assert.Equal(("4744", "rwsr--r--"), (p.Octal, p.ToString()));
        Assert.Throws<ArgumentException>(() => p.Octal = "9");
    }

    [Fact]
    public void OptionsAreCheckedBeforeConnecting()
    {
        static void Fails(string text, SessionOptions options)
        {
            using var session = new AutomationSession();
            Assert.Contains(text, Assert.Throws<ArgumentException>(() => session.Open(options)).Message);
        }
        Fails("HostName", new());
        Fails("SshHostKeyFingerprint is not set", new() { HostName = "h" });
        Fails("neither SFTP nor SCP", new() { HostName = "h", Protocol = Protocol.Ftp, SshHostKeyFingerprint = "x" });
        Fails("TLS", new() { HostName = "h", Protocol = Protocol.Ftp, TlsHostCertificateFingerprint = "x" });
        Fails("NewPassword", new() { HostName = "h", NewPassword = "x", SshHostKeyFingerprint = "x" });
        Assert.Throws<ArgumentException>(() => new SessionOptions().AddRawSettings("NoSuchSetting", "1"));
        Assert.Throws<ArgumentException>(() => new TransferOptions().AddRawSettings("NoSuchSetting", "1"));
        using var closed = new AutomationSession();
        Assert.Throws<InvalidOperationException>(() => closed.ListDirectory("/"));
    }

    [Fact]
    public void AUrlFillsTheOptions()
    {
        var o = new SessionOptions();
        o.ParseUrl("ftpes://us%40er:pa%3Ass@example.com:2100/");
        Assert.Equal((Protocol.Ftp, FtpSecure.Explicit, "example.com", 2100, "us@er", "pa:ss"), (o.Protocol, o.FtpSecure, o.HostName, o.PortNumber, o.UserName, o.Password));
        o = new();
        o.ParseUrl("davs://example.com/files/;x-Timeout=3");
        Assert.Equal((Protocol.Webdav, true, 0), (o.Protocol, o.Secure, o.PortNumber));
        Assert.Equal(("s3.amazonaws.com", true), new SessionOptions { Protocol = Protocol.S3 } is var s3 ? (s3.HostName, s3.Secure) : default);
        Assert.Throws<ArgumentException>(() => o.ParseUrl("example.com"));
    }

    [Fact]
    public void TheClassNumbersAreThoseThatSetupRegisters()
    {
        var classes = typeof(AutomationSession).Assembly.GetExportedTypes().Where(t => t.GetCustomAttributes(typeof(System.Runtime.InteropServices.ProgIdAttribute), false).Length > 0)
            .Select(t => ((System.Runtime.InteropServices.ProgIdAttribute)t.GetCustomAttributes(typeof(System.Runtime.InteropServices.ProgIdAttribute), false)[0]).Value + t.GUID.ToString("B").ToUpperInvariant());
        Assert.Equal(classes.Order(), Installation.AutomationClasses.Select(c => $"SuperSFTP.{c.Name}{c.Id}").Order());
    }
}

public abstract class AutomationTests : ServerTests
{
    protected abstract SessionOptions Options { get; }

    [Fact]
    public void ASessionDoesItsWork()
    {
        using var session = new AutomationSession { SessionLogPath = Path.Combine(LocalDir, "s.log"), XmlLogPath = Path.Combine(LocalDir, "x.xml"), DebugLogPath = Path.Combine(LocalDir, "d.log") };
        var events = new List<string>();
        var thread = Environment.CurrentManagedThreadId;
        session.FileTransferred += (_, e) => { Assert.Equal(thread, Environment.CurrentManagedThreadId); events.Add($"{Path.GetFileName(e.FileName)} {e.Error?.Message}"); };
        session.Open(Options);
        Assert.True(session.Opened);

        // Uploads
        WriteLocal(@"up\a.txt", 100); WriteLocal(@"up\sub\b.bin", 70_000); WriteLocal(@"up\skip.tmp", 5); WriteLocal("one [1].txt", 10);
        var put = session.PutFilesToDirectory(Path.Combine(LocalDir, "up"), RemoteDir, "*", options: new() { FileMask = "|*.tmp" });
        put.Check();
        Assert.Equal(["a.txt", "b.bin"], put.Transfers.Select(t => Path.GetFileName(t.FileName)).Order());
        Assert.Equal(["a.txt ", "b.bin "], events.Order());
        Assert.All(put.Transfers, t => Assert.Equal(ProgressSide.Local, t.Side));
        Assert.Equal(RemoteDir + "/one [1].txt", session.PutFileToDirectory(Path.Combine(LocalDir, "one [1].txt"), RemoteDir).Destination);
        Assert.Throws<FileNotFoundException>(() => session.PutFileToDirectory(Path.Combine(LocalDir, "none"), RemoteDir));

        // Listing
        Assert.Equal(["a.txt", "one [1].txt", "sub"], session.ListDirectory(RemoteDir).Files.Where(f => !f.IsParentDirectory).Select(f => f.Name));
        Assert.Equal(["a.txt", "b.bin", "one [1].txt"], session.EnumerateRemoteFiles(RemoteDir, null, EnumerationOptions.AllDirectories).Select(f => f.Name).Order());
        Assert.Equal([RemoteDir + "/sub/b.bin"], session.EnumerateRemoteFiles(RemoteDir, "*.BIN", EnumerationOptions.AllDirectories).Select(f => f.FullName));
        Assert.Equal((70_000, false), session.GetFileInfo(RemoteDir + "/sub/b.bin") is var info ? (info.Length32, info.IsDirectory) : default);
        Assert.True(session.FileExists(RemoteDir + "/sub"));
        Assert.False(session.FileExists(RemoteDir + "/none"));
        Assert.Throws<SessionRemoteException>(() => session.GetFileInfo(RemoteDir + "/none"));

        // Streams
        session.PutFile(new MemoryStream(Encoding.UTF8.GetBytes("streamed")), RemoteDir + "/stream.txt");
        using (var reader = new StreamReader(session.GetFile(RemoteDir + "/stream.txt")))
        {
            Assert.Throws<InvalidOperationException>(() => session.ListDirectory("/"));
            Assert.Equal("streamed", reader.ReadToEnd());
        }
        using (var early = session.GetFile(RemoteDir + "/sub/b.bin")) early.ReadExactly(new byte[10]);
        Assert.Throws<SessionRemoteException>(() => session.GetFile(RemoteDir + "/none"));

        // Files
        session.CreateDirectory(RemoteDir + "/made");
        session.MoveFile(RemoteDir + "/stream.txt", RemoteDir + "/made/moved.txt");
        session.RemoveFile(RemoteDir + "/made/moved.txt");
        Assert.Throws<SessionRemoteException>(() => session.RemoveFile(RemoteDir + "/made/moved.txt"));

        // Downloads
        Directory.CreateDirectory(Path.Combine(LocalDir, "down"));
        var got = session.GetFilesToDirectory(RemoteDir, Path.Combine(LocalDir, "down"));
        got.Check();
        Assert.Equal(3, got.Transfers.Count);
        Assert.Equal(File.ReadAllBytes(Path.Combine(LocalDir, @"up\sub\b.bin")), File.ReadAllBytes(Path.Combine(LocalDir, @"down\sub\b.bin")));
        var one = session.GetFileToDirectory(RemoteDir + "/one [1].txt", LocalDir, remove: true);
        Assert.Equal(RemoteDir + "/one [1].txt", one.Removal?.FileName);
        Assert.NotNull(one.Touch);
        Assert.False(session.FileExists(RemoteDir + "/one [1].txt"));

        // Synchronization
        var mirror = Path.Combine(LocalDir, "mirror");
        Directory.CreateDirectory(mirror);
        WriteLocal(@"mirror\new.txt", 20);
        var differences = session.CompareDirectories(SynchronizationMode.Remote, mirror, RemoteDir, true);
        Assert.Contains(differences, d => d.Action == SynchronizationAction.UploadNew && d.Local!.FileName.EndsWith("new.txt") && d.ToString().EndsWith($"==> {RemoteDir}/*"));
        Assert.Equal(3, differences.Count(d => d.Action == SynchronizationAction.DeleteRemote));
        var single = differences.First(d => d.Remote?.FileName.EndsWith("a.txt") == true);
        single.Reverse();
        Assert.Equal(Path.Combine(mirror, "a.txt"), ((TransferEventArgs)single.Resolve(session)!).Destination);
        var sync = session.SynchronizeDirectories(SynchronizationMode.Remote, mirror, RemoteDir, true);
        sync.Check();
        Assert.Contains(sync.Uploads, u => u.FileName.EndsWith("new.txt"));
        Assert.Equal(["a.txt", "new.txt"], session.ListDirectory(RemoteDir).Files.Where(f => !f.IsParentDirectory).Select(f => f.Name));

        // Failures are collected, and thrown by Check.
        var failed = session.GetFiles(RemoteDir + "/none", LocalDir + "\\");
        Assert.False(failed.IsSuccess);
        Assert.Throws<SessionRemoteException>(failed.Check);
        session.RemoveFiles(RemoteDir + "/*").Check();
        Assert.DoesNotContain(session.ListDirectory(RemoteDir).Files, f => !f.IsParentDirectory);

        session.Close();
        Assert.False(session.Opened);
        Assert.Contains("<upload", File.ReadAllText(Path.Combine(LocalDir, "x.xml")));
        Assert.True(new FileInfo(Path.Combine(LocalDir, "s.log")).Length > 100);
        session.Open(Options);
        session.ListDirectory(RemoteDir);
    }
}

public sealed class SftpAutomationTests : AutomationTests
{
    protected override SessionData Data => new() { HostName = "127.0.0.1", PortNumber = 2222, UserName = User, Password = TestPassword, TryAgent = false };
    protected override SessionOptions Options
    {
        get
        {
            var o = new SessionOptions { HostName = "127.0.0.1", PortNumber = 2222, UserName = User, Password = TestPassword, SshHostKeyPolicy = SshHostKeyPolicy.GiveUpSecurityAndAcceptAny };
            o.AddRawSettings("TryAgent", "0");
            return o;
        }
    }

    [Fact]
    public void HostKeysAreChecked()
    {
        using var session = new AutomationSession();
        var o = Options;
        o.SshHostKeyPolicy = SshHostKeyPolicy.Check;
        o.SshHostKeyFingerprint = session.ScanFingerprint(o, "SHA-256");
        session.Open(o);
        session.Close();
        o.SshHostKeyFingerprint = "ssh-ed25519 255 AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA";
        Assert.ThrowsAny<SessionException>(() => session.Open(o));

        // A key is accepted on the first visit, and kept in the configuration.
        var folder = Path.Combine(LocalDir, "new-config");
        using var second = new AutomationSession { DefaultConfiguration = false, IniFilePath = folder };
        (o.SshHostKeyFingerprint, o.SshHostKeyPolicy) = (null, SshHostKeyPolicy.AcceptNew);
        second.Open(o);
        second.Close();
        Assert.Single(new ConfigStore(folder).Load().TrustedKeys);
        o.SshHostKeyPolicy = SshHostKeyPolicy.Check;
        second.Open(o);
        second.Close();
        var changed = new ConfigStore(folder).Load();
        changed.Trust(changed.TrustedKeys.Keys.Single(), "SHA256:other", true);
        o.SshHostKeyPolicy = SshHostKeyPolicy.AcceptNew;
        Assert.ThrowsAny<SessionException>(() => second.Open(o));
    }

    [Fact]
    public async Task KeysCanBeGivenAsText()
    {
        var file = Path.Combine(LocalDir, "k");
        // Other tests change the same list of keys meanwhile, so only this line is taken out again.
        var marker = "text-" + Guid.NewGuid().ToString("N");
        await Fs.ExecuteAsync($"cd {RemoteDir} && ssh-keygen -q -t ed25519 -N secret -C {marker} -f k && cat k.pub >> ~/.ssh/authorized_keys; chmod 600 ~/.ssh/authorized_keys", null);
        try
        {
            using var admin = new AutomationSession();
            admin.Open(Options);
            var key = new StreamReader(admin.GetFile(RemoteDir + "/k")).ReadToEnd();
            var o = Options;
            (o.Password, o.SshPrivateKey, o.PrivateKeyPassphrase) = (null, key, "secret");
            using var session = new AutomationSession();
            session.Open(o);
            Assert.True(session.Opened);
            await File.WriteAllTextAsync(file, key);
            (o.SshPrivateKey, o.SshPrivateKeyPath) = (null, file);
            using var fromFile = new AutomationSession();
            fromFile.Open(o);
        }
        finally { await Fs.ExecuteAsync($"sed -i '/ {marker}$/d' ~/.ssh/authorized_keys", null); }
    }

    [Fact]
    public void CommandsPermissionsAndChecksums()
    {
        using var session = new AutomationSession();
        session.Open(Options);
        WriteLocal("p.sh", 50);
        var sent = session.PutFiles(Path.Combine(LocalDir, "p.sh"), RemoteDir + "/", false, new() { FilePermissions = new() { Octal = "750" }, TransferMode = TransferMode.Binary });
        sent.Check();
        Assert.Equal("750", sent.Transfers[0].Chmod?.FilePermissions.Octal);
        Assert.Equal("rwxr-x---", session.GetFileInfo(RemoteDir + "/p.sh").FilePermissions?.Text);
        Assert.Equal(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(Path.Combine(LocalDir, "p.sh"))), session.CalculateFileChecksum("sha-256", RemoteDir + "/p.sh"));
        session.DuplicateFile(RemoteDir + "/p.sh", RemoteDir + "/copy.sh");
        Assert.True(session.FileExists(RemoteDir + "/copy.sh"));
        var result = session.ExecuteCommand($"cd {RemoteDir} && ls *.sh | wc -l; echo \"50%  of %PATH%\"");
        Assert.Equal((true, "2\n50%  of %PATH%\n", 0), (result.IsSuccess, result.Output, result.ExitCode));
        result = session.ExecuteCommand("echo bad >&2; exit 3");
        Assert.Equal((false, "bad\n", 3), (result.IsSuccess, result.ErrorOutput, result.ExitCode));
        // The next command starts afresh.
        Assert.True(session.ExecuteCommand("true").IsSuccess);
        Assert.Throws<SessionRemoteException>(() => session.CreateDirectory("/no/such/folder"));
    }

    [Fact]
    public void HandlersCanStopAndAnswer()
    {
        using var session = new AutomationSession();
        session.Open(Options);
        WriteLocal("big.bin", 6_000_000);
        var fractions = new List<double>();
        session.FileTransferProgress += (_, e) => { fractions.Add(e.FileProgress); e.Cancel = fractions.Count == 2; };
        var slow = new TransferOptions { SpeedLimit = 500 };
        var stopped = session.PutFiles(Path.Combine(LocalDir, "big.bin"), RemoteDir + "/", false, slow);
        Assert.False(stopped.IsSuccess);
        Assert.InRange(fractions[^1], 0.01, 0.9);
        // The session still works after that.
        session.ListDirectory(RemoteDir);

        // A handler may not call the session, but it may abort it.
        using var second = new AutomationSession();
        second.Open(Options);
        Exception? nested = null;
        second.FileTransferred += (_, _) => { nested = Record.Exception(() => second.ListDirectory("/")); second.Abort(); };
        WriteLocal(@"m\1", 5);
        Assert.Throws<SessionLocalException>(() => second.PutFiles(Path.Combine(LocalDir, @"m\*"), RemoteDir + "/"));
        Assert.IsType<InvalidOperationException>(nested);
        Assert.Throws<SessionLocalException>(() => second.ListDirectory("/"));

        // Without a handler files that fail are left out; a handler decides.
        session.ExecuteCommand($"mkdir {RemoteDir}/src && cd {RemoteDir}/src && echo a > a && echo b > b && echo c > c && chmod 0 b").Check();
        var from = RemoteDir + "/src/*";
        var target = Path.Combine(LocalDir, "partly") + "\\";
        Directory.CreateDirectory(target);
        var partly = session.GetFiles(from, target);
        Assert.Equal((1, 3), (partly.Failures.Count, partly.Transfers.Count));
        Assert.Equal(["a", "c"], Directory.GetFiles(target).Select(Path.GetFileName).Order());
        foreach (var go in new[] { true, false })
        {
            using var asked = new AutomationSession();
            var questions = new List<string>();
            asked.QueryReceived += (_, e) => { questions.Add(e.Message); if (go) e.Continue(); else e.Abort(); };
            asked.Open(Options);
            Assert.False(asked.GetFiles(from, target).IsSuccess);
            Assert.Single(questions);
        }
    }

    [Fact]
    public void ASilentServerIsGivenUp()
    {
        using var session = new AutomationSession { Timeout = TimeSpan.FromSeconds(2) };
        session.Open(Options);
        Assert.Throws<TimeoutException>(() => session.ExecuteCommand("sleep 20"));
    }

    [Theory]
    [InlineData("powershell.exe")]
    [InlineData("pwsh.exe")]
    [InlineData("cscript.exe")]
    [InlineData(@"..\SysWOW64\cscript.exe")]
    public async Task ScriptsUseItThroughCom(string interpreter)
    {
        // Its own class numbers are known to Windows as long as the server runs, so nothing is registered for the test.
        var server = Path.Combine(AppContext.BaseDirectory, "SuperSFTP.Automation.exe");
        using var process = Process.Start(new ProcessStartInfo(server, "-Embedding") { UseShellExecute = false })!;
        try
        {
            await Task.Delay(1500);
            WriteLocal(@"com\a.txt", 11); WriteLocal(@"com\b.txt", 12);
            var vb = interpreter.Contains("cscript");
            var script = Path.Combine(LocalDir, vb ? "t.vbs" : "t.ps1");
            string Id(string name) => Installation.AutomationClasses.First(c => c.Name == name).Id;
            await File.WriteAllTextAsync(script, vb ? $$"""
                Set session = GetObject("new:{{Id("Session")}}")
                Set options = GetObject("new:{{Id("SessionOptions")}}")
                options.Protocol = 0
                options.HostName = "127.0.0.1"
                options.PortNumber = 2222
                options.UserName = "{{User}}"
                options.Password = "{{TestPassword}}"
                options.SshHostKeyPolicy = 1
                options.AddRawSettings "TryAgent", "0"
                Set transfer = GetObject("new:{{Id("TransferOptions")}}")
                Set mode = GetObject("new:{{Id("FilePermissions")}}")
                mode.Octal = "644"
                Set transfer.FilePermissions = mode
                Sub Transferred(sender, e)
                  WScript.Echo "event " & e.Length32
                End Sub
                session.SetEventHandler "FileTransferred", GetRef("Transferred")
                session.Open options
                Set result = session.PutFiles("{{LocalDir}}\com\*", "{{RemoteDir}}/", False, transfer)
                result.Check
                WScript.Echo "sent " & result.Transfers.Count & " " & result.IsSuccess
                For Each file In session.ListDirectory("{{RemoteDir}}").Files
                  If Not file.IsParentDirectory Then WScript.Echo file.Name & " " & file.Length32 & " " & file.FilePermissions.Octal
                Next
                WScript.Echo "first " & Len(session.ListDirectory("{{RemoteDir}}").Files.Item(1).Name)
                On Error Resume Next
                session.GetFileInfo "/none"
                WScript.Echo "error " & Err.Description
                session.Dispose
                """ : $$"""
                $ErrorActionPreference = 'Stop'
                function New-Automation($id) { [Activator]::CreateInstance([Type]::GetTypeFromCLSID([Guid]$id)) }
                $session = New-Automation '{{Id("Session")}}'
                $options = New-Automation '{{Id("SessionOptions")}}'
                $options.Protocol = 0; $options.HostName = '127.0.0.1'; $options.PortNumber = 2222; $options.UserName = '{{User}}'; $options.Password = '{{TestPassword}}'
                $options.SshHostKeyPolicy = 1
                $options.AddRawSettings('TryAgent', '0')
                $transfer = New-Automation '{{Id("TransferOptions")}}'
                $mode = New-Automation '{{Id("FilePermissions")}}'
                $mode.Octal = '644'
                $transfer.FilePermissions = $mode
                $session.Open($options)
                $result = $session.PutFiles('{{LocalDir}}\com\*', '{{RemoteDir}}/', $false, $transfer)
                $result.Check()
                foreach ($t in $result.Transfers) { "event $($t.Length32)" }
                "sent $($result.Transfers.Count) $($result.IsSuccess)"
                foreach ($file in $session.ListDirectory('{{RemoteDir}}').Files) { if (-not $file.IsParentDirectory) { "$($file.Name) $($file.Length) $($file.FilePermissions.Octal)" } }
                "first $($session.ListDirectory('{{RemoteDir}}').Files.Item(1).Name.Length)"
                try { $null = $session.GetFileInfo('/none') } catch { "error $($_.Exception.Message)" }
                $session.Dispose()
                """);
            var program = interpreter == "pwsh.exe" ? (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';').Select(f => Path.Combine(f, interpreter)).FirstOrDefault(File.Exists)
                : Path.Combine(Environment.SystemDirectory, vb ? interpreter : @"WindowsPowerShell\v1.0\" + interpreter);
            Assert.SkipWhen(program == null, "PowerShell 7 is not installed.");
            var start = new ProcessStartInfo(program!) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (var a in vb ? ["//nologo", script] : (string[])["-NoProfile", "-ExecutionPolicy", "Bypass", "-File", script]) start.ArgumentList.Add(a);
            using var run = Process.Start(start)!;
            var (output, errors) = (run.StandardOutput.ReadToEndAsync(), run.StandardError.ReadToEndAsync());
            await run.WaitForExitAsync(new CancellationTokenSource(60_000).Token);
            Assert.Equal(["event 11", "event 12", "sent 2 True", "a.txt 11 644", "b.txt 12 644", "first 5", "error File or folder '/none' does not exist."],
                ((await output) + await errors).Split(["\r\n", "\n"], StringSplitOptions.RemoveEmptyEntries));
            Assert.False(process.HasExited);
            // Nobody holds an object any more, so the server ends by itself.
            await process.WaitForExitAsync(new CancellationTokenSource(40_000).Token);
        }
        finally { if (!process.HasExited) process.Kill(); }
    }
}

public sealed class ScpAutomationTests : AutomationTests
{
    protected override SessionData Data => new() { HostName = "127.0.0.1", PortNumber = 2222, UserName = User, Password = TestPassword, TryAgent = false, FSProtocol = FileProtocol.Scp };
    protected override SessionOptions Options => new() { Protocol = Protocol.Scp, HostName = "127.0.0.1", PortNumber = 2222, UserName = User, Password = TestPassword, SshHostKeyPolicy = SshHostKeyPolicy.GiveUpSecurityAndAcceptAny };
}

public sealed class FtpAutomationTests : AutomationTests
{
    protected override SessionData Data => new() { HostName = "127.0.0.1", PortNumber = 2121, UserName = User, Password = TestPassword, FSProtocol = FileProtocol.Ftp };
    protected override SessionOptions Options => new() { Protocol = Protocol.Ftp, HostName = "127.0.0.1", PortNumber = 2121, UserName = User, Password = TestPassword };
}

public sealed class WebDavAutomationTests : AutomationTests
{
    protected override SessionData Data => new() { HostName = "127.0.0.1", PortNumber = 8088, UserName = User, Password = TestPassword, FSProtocol = FileProtocol.WebDav };
    protected override string RemoteBase => "/";
    protected override SessionOptions Options => new() { Protocol = Protocol.Webdav, HostName = "127.0.0.1", PortNumber = 8088, UserName = User, Password = TestPassword };
}

public sealed class S3AutomationTests : AutomationTests
{
    protected override SessionData Data => new() { HostName = "127.0.0.1", PortNumber = 9100, UserName = "testkey", Password = "testsecret", FSProtocol = FileProtocol.S3, S3UrlStyle = 1 };
    protected override string RemoteBase => "/ssftp-tests";
    protected override async Task PrepareAsync() { if ((await Fs.ListAsync("/")).All(b => b.Name != "ssftp-tests")) await Fs.CreateDirectoryAsync("/ssftp-tests"); }
    protected override SessionOptions Options
    {
        get
        {
            var o = new SessionOptions { Protocol = Protocol.S3, HostName = "127.0.0.1", PortNumber = 9100, UserName = "testkey", Password = "testsecret", Secure = false };
            o.AddRawSettings("S3UrlStyle", "1");
            return o;
        }
    }
}
