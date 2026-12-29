using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using SuperSFTP.Core;
using SuperSFTP.Core.Config;
using SuperSFTP.Core.Files;
using SuperSFTP.Core.FileSystems;
using SuperSFTP.Core.Scripting;
using SuperSFTP.Core.Sync;
using SuperSFTP.Core.Transfer;
using Xunit;

namespace SuperSFTP.Tests;

/// <summary>Trusts the disposable test servers, whose keys change with every build.</summary>
internal sealed class TrustAll(string? password = null) : IInteraction
{
    public List<string> Trusted { get; } = [];
    public Task<string[]?> PromptAsync(string title, string instructions, IReadOnlyList<Prompt> prompts, CancellationToken ct) =>
        Task.FromResult(password == null ? null : prompts.Select(_ => password).ToArray());
    public Task<TrustAnswer> ConfirmTrustAsync(TrustQuestion question, CancellationToken ct) { lock (Trusted) Trusted.Add(question.Fingerprint); return Task.FromResult(TrustAnswer.Once); }
    public void Banner(string text) { }
}

/// <summary>Runs against the servers in tests/server/compose.yaml, and skips when they are not up.</summary>
public abstract class ServerTests : IAsyncLifetime
{
    protected const string User = "tester", TestPassword = "test-password";
    protected string LocalDir { get; } = Directory.CreateTempSubdirectory("ssftp-test").FullName;
    protected string RemoteDir { get; private set; } = "";
    protected Session Session { get; private set; } = null!;
    protected ConfigStore Config { get; private set; } = null!;
    protected IFileSystem Fs => Session.FileSystem;
    protected static IFileSystem Local => LocalFileSystem.Instance;

    protected abstract SessionData Data { get; }
    protected virtual string RemoteBase => "/home/tester";

    public async ValueTask InitializeAsync()
    {
        try { using var probe = new TcpClient(); await probe.ConnectAsync(Data.HostName, Data.PortNumber); }
        catch (SocketException) { Assert.Skip("Test servers are not running: docker compose -f tests/server/compose.yaml up -d --build"); }
        Config = new ConfigStore(Path.Combine(LocalDir, ".cfg")).Load();
        Session = new Session(Data, Config, new TrustAll());
        await Session.ConnectAsync();
        RemoteDir = $"{RemoteBase.TrimEnd('/')}/t-{Guid.NewGuid():N}";
        await PrepareAsync();
        await Fs.CreateDirectoryAsync(RemoteDir);
    }

    protected virtual Task PrepareAsync() => Task.CompletedTask;

    public async ValueTask DisposeAsync()
    {
        if (Session != null)
        {
            try { if (RemoteDir.Length > 0 && await Fs.StatAsync(RemoteDir) is { } folder) await FileOperations.DeleteAsync(Fs, [folder], null, false, new AutomaticAnswers(OverwriteAnswer.No, ErrorAnswer.Skip), new()); }
            catch (IOException) { } // some tests end with a broken connection
            await Session.DisposeAsync();
        }
        Directory.Delete(LocalDir, true);
        GC.SuppressFinalize(this);
    }

    protected string WriteLocal(string name, int size, int seed = 1)
    {
        var path = Path.Combine(LocalDir, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var data = new byte[size];
        new Random(seed).NextBytes(data);
        File.WriteAllBytes(path, data);
        File.SetLastWriteTimeUtc(path, new DateTime(2025, 3, 4, 5, 6, 8, DateTimeKind.Utc));
        return path;
    }

    protected static async Task<FileItem> Item(IFileSystem fs, string path) => await fs.StatAsync(path) ?? throw new FileNotFoundException(path);
    protected static string Hash(string file) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(file)));

    protected async Task<TransferEngine> Transfer(IFileSystem from, IFileSystem to, string source, string target, CopyOptions? options = null, bool move = false, OverwriteAnswer overwrite = OverwriteAnswer.Yes)
    {
        var engine = new TransferEngine(from, to, from.GetParent(source)!, options ?? new(), new AutomaticAnswers(overwrite, ErrorAnswer.Abort)) { Move = move };
        await engine.RunAsync([await Item(from, source)], target);
        return engine;
    }

    [Fact]
    public async Task RoundTripsATree()
    {
        WriteLocal(@"tree\small.txt", 10);
        WriteLocal(@"tree\empty.bin", 0);
        WriteLocal(@"tree\sub dir\bíg 'quoted' $x.bin", 9_500_000, 7);
        Directory.CreateDirectory(Path.Combine(LocalDir, @"tree\void"));
        var up = await Transfer(Local, Fs, Path.Combine(LocalDir, "tree"), RemoteDir);
        Assert.Equal((3, up.Progress.TotalBytes), (up.Progress.FilesDone, up.Progress.DoneBytes));
        var listed = await Fs.ListAsync(RemoteDir + "/tree");
        Assert.Equal(["empty.bin", "small.txt", "sub dir", "void"], listed.Select(i => i.Name).Order(StringComparer.Ordinal));
        Assert.Equal(10, listed.Single(i => i.Name == "small.txt").Size);
        Assert.True(listed.Single(i => i.Name == "sub dir").IsDirectory);
        Assert.DoesNotContain((await Fs.ListAsync(RemoteDir + "/tree/sub dir")), i => i.Name.EndsWith(".filepart"));

        var back = Directory.CreateDirectory(Path.Combine(LocalDir, "back")).FullName;
        await Transfer(Fs, Local, RemoteDir + "/tree", back);
        foreach (var f in (string[])["small.txt", "empty.bin", @"sub dir\bíg 'quoted' $x.bin"]) Assert.Equal(Hash(Path.Combine(LocalDir, "tree", f)), Hash(Path.Combine(back, "tree", f)));
        Assert.True(Directory.Exists(Path.Combine(back, @"tree\void")));
    }

    [Fact]
    public async Task RenamesCopiesAndDeletes()
    {
        await Transfer(Local, Fs, WriteLocal("a.bin", 1000), RemoteDir);
        await Transfer(Local, Fs, WriteLocal("b.bin", 500, 2), RemoteDir);
        await Fs.RenameAsync(RemoteDir + "/a.bin", RemoteDir + "/b.bin"); // replaces
        Assert.Equal(1000, (await Item(Fs, RemoteDir + "/b.bin")).Size);
        Assert.Null(await Fs.StatAsync(RemoteDir + "/a.bin"));
        await Fs.CreateDirectoryAsync(RemoteDir + "/d1");
        await Transfer(Local, Fs, WriteLocal("in.bin", 5), RemoteDir + "/d1");
        await Fs.RenameAsync(RemoteDir + "/d1", RemoteDir + "/d2");
        Assert.Single(await Fs.ListAsync(RemoteDir + "/d2"));
        if (Fs.Capabilities.HasFlag(Capability.ServerCopy))
        {
            await Fs.CopyAsync(await Item(Fs, RemoteDir + "/b.bin"), RemoteDir + "/c.bin");
            await Fs.CopyAsync(await Item(Fs, RemoteDir + "/d2"), RemoteDir + "/d3");
            Assert.Equal(1000, (await Item(Fs, RemoteDir + "/c.bin")).Size);
            Assert.Single(await Fs.ListAsync(RemoteDir + "/d3"));
        }
        await FileOperations.DeleteAsync(Fs, await Fs.ListAsync(RemoteDir), null, false, new AutomaticAnswers(OverwriteAnswer.Yes, ErrorAnswer.Abort), new TransferProgress());
        Assert.Empty(Fs is S3FileSystem ? [] : await Fs.ListAsync(RemoteDir));
    }

    [Fact]
    public async Task ReportsMissingFiles()
    {
        Assert.Null(await Fs.StatAsync(RemoteDir + "/nope"));
        await Assert.ThrowsAsync<RemoteFileNotFoundException>(() => Fs.ListAsync(RemoteDir + "/nope"));
        using var sink = new MemoryStream();
        await Assert.ThrowsAnyAsync<FileSystemException>(() => Fs.DownloadAsync(RemoteDir + "/nope", sink, 0));
        // The connection must survive an error.
        await Fs.ListAsync(RemoteDir);
    }

    [Fact]
    public async Task ResumesDownload()
    {
        if (!Fs.Capabilities.HasFlag(Capability.ResumeDownload)) Assert.Skip("Not supported by the protocol.");
        var original = WriteLocal("r.bin", 700_000, 3);
        await Transfer(Local, Fs, original, RemoteDir);
        var target = Directory.CreateDirectory(Path.Combine(LocalDir, "resume")).FullName;
        File.WriteAllBytes(Path.Combine(target, "r.bin.filepart"), File.ReadAllBytes(original)[..300_000]);
        var engine = await Transfer(Fs, Local, RemoteDir + "/r.bin", target);
        Assert.Equal(Hash(original), Hash(Path.Combine(target, "r.bin")));
        Assert.False(File.Exists(Path.Combine(target, "r.bin.filepart")));
        Assert.Equal(700_000, engine.Progress.DoneBytes);
    }

    [Fact]
    public async Task ResumesUpload()
    {
        if (!Fs.Capabilities.HasFlag(Capability.ResumeUpload)) Assert.Skip("Not supported by the protocol.");
        var original = WriteLocal("r.bin", 700_000, 4);
        await Fs.UploadAsync(new MemoryStream(File.ReadAllBytes(original)[..300_000]), RemoteDir + "/r.bin.filepart", 0, 300_000);
        await Transfer(Local, Fs, original, RemoteDir);
        Assert.Equal(["r.bin"], (await Fs.ListAsync(RemoteDir)).Select(i => i.Name));
        var check = Path.Combine(LocalDir, "check");
        await using (var file = File.Create(check)) await Fs.DownloadAsync(RemoteDir + "/r.bin", file, 0);
        Assert.Equal(Hash(original), Hash(check));
    }

    [Fact]
    public async Task PreservesTimeAndPermissions()
    {
        await Transfer(Local, Fs, WriteLocal("p.sh", 5), RemoteDir, new() { PreservePermissions = Fs.Capabilities.HasFlag(Capability.Permissions), Permissions = "750" });
        var item = (await Fs.ListAsync(RemoteDir)).Single();
        if (Fs.Capabilities.HasFlag(Capability.Permissions)) Assert.Equal("750", item.Permissions!.Value.Octal);
        if (Fs.Capabilities.HasFlag(Capability.SetModified) && Fs is not WebDavFileSystem)
            Assert.Equal(new DateTime(2025, 3, 4), item.Modified!.Value.Date);
    }

    [Fact]
    public async Task TextModeConvertsLineEnds()
    {
        var path = Path.Combine(LocalDir, "t.txt");
        File.WriteAllText(path, "one\r\ntwo\r\n");
        await Transfer(Local, Fs, path, RemoteDir, new() { Mode = TransferMode.Automatic });
        Assert.Equal(8, (await Item(Fs, RemoteDir + "/t.txt")).Size);
        var back = Directory.CreateDirectory(Path.Combine(LocalDir, "back")).FullName;
        await Transfer(Fs, Local, RemoteDir + "/t.txt", back, new() { Mode = TransferMode.Ascii });
        Assert.Equal("one\r\ntwo\r\n", File.ReadAllText(Path.Combine(back, "t.txt")));
    }

    [Fact]
    public async Task HonoursOverwriteMasksAndMove()
    {
        await Transfer(Local, Fs, WriteLocal("o.bin", 100), RemoteDir);
        await Transfer(Local, Fs, WriteLocal("o.bin", 200), RemoteDir, overwrite: OverwriteAnswer.No);
        Assert.Equal(100, (await Item(Fs, RemoteDir + "/o.bin")).Size);
        WriteLocal(@"m\keep.txt", 3);
        WriteLocal(@"m\skip.bak", 3);
        await Transfer(Local, Fs, Path.Combine(LocalDir, "m"), RemoteDir, new() { FileMask = "|*.bak" }, move: true);
        Assert.Equal(["keep.txt"], (await Fs.ListAsync(RemoteDir + "/m")).Select(i => i.Name));
        Assert.True(File.Exists(Path.Combine(LocalDir, @"m\skip.bak")));
        Assert.False(File.Exists(Path.Combine(LocalDir, @"m\keep.txt")));
        await Transfer(Local, Fs, WriteLocal("n.txt", 4), RemoteDir, new() { NameMask = "renamed.*" });
        Assert.NotNull(await Fs.StatAsync(RemoteDir + "/renamed.txt"));
    }

    [Fact]
    public async Task SynchronizesBothWays()
    {
        WriteLocal(@"s\same.txt", 10);
        WriteLocal(@"s\changed.txt", 10);
        WriteLocal(@"s\new\deep.txt", 10);
        await Fs.CreateDirectoryAsync(RemoteDir + "/s");
        await Transfer(Local, Fs, Path.Combine(LocalDir, @"s\same.txt"), RemoteDir + "/s");
        await Transfer(Local, Fs, Path.Combine(LocalDir, @"s\changed.txt"), RemoteDir + "/s");
        await Transfer(Local, Fs, WriteLocal("obsolete.txt", 1), RemoteDir + "/s");
        File.WriteAllBytes(Path.Combine(LocalDir, @"s\changed.txt"), new byte[20]);
        // WebDAV and S3 cannot keep the original time, so compare by size there.
        var time = Fs.Capabilities.HasFlag(Capability.SetModified) && Fs is not WebDavFileSystem;
        var sync = new Synchronizer(Local, Fs, new() { Direction = SyncDirection.Remote, Delete = true, ByTime = time, BySize = true }, new());
        var changes = await sync.CompareAsync(Path.Combine(LocalDir, "s"), RemoteDir + "/s");
        Assert.Equal([("changed.txt", SyncAction.UploadUpdate), ("new", SyncAction.UploadNew), ("obsolete.txt", SyncAction.DeleteRemote)], changes.Select(c => (c.Name, c.Action)).Order());
        var answers = new AutomaticAnswers(OverwriteAnswer.Yes, ErrorAnswer.Abort);
        await sync.ApplyAsync(changes, answers, (f, t, root, o) => new TransferEngine(f, t, root, o, answers, false), null, false, new TransferProgress());
        Assert.Empty(await sync.CompareAsync(Path.Combine(LocalDir, "s"), RemoteDir + "/s"));
        Assert.Single(await Fs.ListAsync(RemoteDir + "/s/new"));
    }

    [Fact]
    public async Task CancelsPromptlyAndSpeedLimitHolds()
    {
        var file = WriteLocal("slow.bin", 3_000_000);
        var engine = new TransferEngine(Local, Fs, LocalDir, new() { SpeedLimit = 500 }, new AutomaticAnswers(OverwriteAnswer.Yes, ErrorAnswer.Abort));
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(1.5));
        var watch = System.Diagnostics.Stopwatch.StartNew();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await engine.RunAsync([await Item(Local, file)], RemoteDir, cancel.Token));
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(6), $"Took {watch.Elapsed}");
        Assert.InRange(engine.Progress.DoneBytes, 100_000, 1_500_000);
    }

    [Fact]
    public async Task QueueRunsOnItsOwnConnections()
    {
        await using var queue = new TransferQueue(Config);
        for (var i = 0; i < 4; i++)
        {
            var path = WriteLocal($"q{i}.bin", 200_000, i);
            queue.Add(new QueueItem { Session = Session, Upload = true, Move = false, Items = [await Item(Local, path)], SourceDirectory = LocalDir, TargetDirectory = RemoteDir, Options = new() });
        }
        for (var i = 0; i < 300 && queue.PendingCount > 0; i++) await Task.Delay(100);
        Assert.All(queue.Items, i => Assert.Equal((QueueState.Done, null), (i.State, i.Error)));
        Assert.Equal(4, (await Fs.ListAsync(RemoteDir)).Count);
    }

    private async Task<string> WriteTreeAsync()
    {
        var tree = Path.Combine(LocalDir, "tree");
        Directory.CreateDirectory(Path.Combine(tree, "inner"));
        for (var i = 0; i < 10; i++) WriteLocal(Path.Combine("tree", i % 3 == 0 ? "inner" : "", $"f{i}.bin"), 300_000 + i, i);
        return tree;
    }

    private static Dictionary<string, string> Hashes(string folder) => Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories).ToDictionary(f => Path.GetRelativePath(folder, f), Hash);

    [Fact]
    public async Task OneTransferUsesSeveralConnections()
    {
        var tree = await WriteTreeAsync();
        var before = Hashes(tree);
        Config.Settings.QueueTransferLimit = 3;
        await using var queue = new TransferQueue(Config);
        async Task Run(bool upload, FileItem item, string from, string to)
        {
            var most = 0;
            var work = new QueueItem { Session = Session, Upload = upload, Move = true, Items = [item], SourceDirectory = from, TargetDirectory = to, Options = new() { SpeedLimit = 1500 } };
            queue.Add(work);
            for (var i = 0; i < 1500 && !work.IsFinished; i++) { most = Math.Max(most, queue.ExtraConnections); await Task.Delay(20); }
            Assert.True(work.State == QueueState.Done, work.Error);
            Assert.Equal((10, before.Count), (work.Progress!.FilesDone, work.Progress.FilesTotal));
            Assert.Equal(2, most);
        }
        await Run(true, await Item(Local, tree), LocalDir, RemoteDir);
        Assert.False(Directory.Exists(tree));
        await Run(false, await Item(Fs, RemoteDir + "/tree"), RemoteDir, LocalDir);
        Assert.Equal(before, Hashes(tree));
        Assert.Null(await Fs.StatAsync(RemoteDir + "/tree"));
        Assert.Equal(0, queue.ExtraConnections);
    }

    /// <summary>Fails the test when anything is asked.</summary>
    private sealed class NoQuestions : ITransferInteraction
    {
        public Task<OverwriteReply> AskOverwriteAsync(OverwriteQuestion question, CancellationToken ct) => throw new InvalidOperationException("Asked about overwriting " + question.Target.Name);
        public Task<bool> AskResumeAsync(FileItem source, FileItem partial, CancellationToken ct) => throw new InvalidOperationException("Asked about resuming " + source.Name);
        public Task<ErrorAnswer> AskErrorAsync(string message, CancellationToken ct) => throw new InvalidOperationException(message);
    }

    /// <summary>After an interruption, no reply may be taken for the answer to a later command.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CancellingLeavesTheSessionUsable(bool upload)
    {
        var big = Path.Combine(LocalDir, "big.bin");
        await File.WriteAllBytesAsync(big, new byte[4_000_000]);
        if (!upload) await Transfer(Local, Fs, big, RemoteDir);
        for (var i = 0; i < 3; i++)
        {
            var engine = upload ? new TransferEngine(Local, Fs, LocalDir, new() { SpeedLimit = 1000 }, new NoQuestions()) : new TransferEngine(Fs, Local, RemoteDir, new() { SpeedLimit = 1000 }, new NoQuestions());
            using var stop = new CancellationTokenSource(200 + 100 * i);
            var item = upload ? await Item(Local, big) : await Item(Fs, RemoteDir + "/big.bin");
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => engine.RunAsync([item], upload ? $"{RemoteDir}/out{i}" : Path.Combine(LocalDir, $"out{i}"), stop.Token));
            if (!Fs.IsConnected) await Fs.ConnectAsync();
            await Fs.CreateDirectoryAsync($"{RemoteDir}/made{i}");
            Assert.NotNull(await Fs.StatAsync($"{RemoteDir}/made{i}"));
            await Assert.ThrowsAsync<RemoteFileNotFoundException>(() => Fs.ListAsync(RemoteDir + "/missing"));
            Assert.Null(await Fs.StatAsync(RemoteDir + "/also missing"));
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnotherEngineGoesOn(bool upload)
    {
        var tree = await WriteTreeAsync();
        var before = Hashes(tree);
        var copy = Path.Combine(LocalDir, "copy");
        Directory.CreateDirectory(copy);
        if (!upload) await Transfer(Local, Fs, tree, RemoteDir);
        var item = upload ? await Item(Local, tree) : await Item(Fs, RemoteDir + "/tree");
        var (from, to, target) = upload ? (Local, Fs, RemoteDir) : (Fs, Local, copy);
        var first = new TransferEngine(from, to, upload ? LocalDir : RemoteDir, new() { SpeedLimit = 1200 }, new NoQuestions());
        using var stop = new CancellationTokenSource();
        var armed = 0;
        first.FileTransferred += _ => { if (Interlocked.Exchange(ref armed, 1) == 0) stop.CancelAfter(400); };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first.RunAsync([item], target, stop.Token));
        var checkpoint = first.Checkpoint();
        Assert.InRange(checkpoint.Handled.Count, 1, 9);
        Assert.NotEmpty(checkpoint.Started);

        if (!Fs.IsConnected) await Fs.ConnectAsync();
        var second = new TransferEngine(from, to, upload ? LocalDir : RemoteDir, new(), new NoQuestions()) { Continue = checkpoint };
        await second.RunAsync([item], target);
        Assert.Equal((10, 0), (second.Progress.FilesDone, second.Progress.FilesSkipped));
        Assert.Equal(second.Progress.TotalBytes, second.Progress.DoneBytes);
        if (upload) await Transfer(Fs, Local, RemoteDir + "/tree", copy);
        Assert.Equal(before, Hashes(Path.Combine(copy, "tree")));
    }
}

public abstract class SshTests : ServerTests
{
    [Fact]
    public async Task RunsShellFeatures()
    {
        await Transfer(Local, Fs, WriteLocal("c.bin", 1234), RemoteDir);
        Assert.Equal(Hash(Path.Combine(LocalDir, "c.bin")), await Fs.ChecksumAsync(RemoteDir + "/c.bin", "sha-256"), ignoreCase: true);
        var result = await Fs.ExecuteAsync("pwd; echo oops >&2; exit 3", RemoteDir);
        Assert.Equal((3, RemoteDir + "\n", "oops\n"), (result.ExitCode, result.Output, result.Error));
        await Fs.CreateLinkAsync(RemoteDir + "/link", "c.bin", symbolic: true);
        await Fs.CreateDirectoryAsync(RemoteDir + "/dir");
        await Fs.CreateLinkAsync(RemoteDir + "/dirlink", "dir", symbolic: true);
        var items = (await Fs.ListAsync(RemoteDir)).ToDictionary(i => i.Name);
        Assert.Equal((FileKind.Link, "c.bin", false), (items["link"].Kind, items["link"].LinkTarget, items["link"].LinkToDirectory));
        Assert.True(items["dirlink"].LinkToDirectory);
        Assert.Equal("tester", items["c.bin"].Owner);
        await Fs.SetAttributesAsync(RemoteDir + "/c.bin", new() { Permissions = Permissions.Parse("4711") });
        Assert.Equal("4711", (await Item(Fs, RemoteDir + "/c.bin")).Permissions!.Value.Octal);
        Assert.True((await Fs.GetSpaceAsync(RemoteDir))!.Total > 0);
        // Deleting a linked folder removes the link, not what it points to.
        await FileOperations.DeleteAsync(Fs, [items["dirlink"]], null, false, new AutomaticAnswers(OverwriteAnswer.Yes, ErrorAnswer.Abort), new TransferProgress());
        Assert.NotNull(await Fs.StatAsync(RemoteDir + "/dir"));
    }

    [Fact]
    public async Task OperationsOnLinksLeaveTheTargetAlone()
    {
        await Transfer(Local, Fs, WriteLocal("target.txt", 3), RemoteDir);
        await Fs.CreateLinkAsync(RemoteDir + "/a", "target.txt", symbolic: true);
        await Fs.RenameAsync(RemoteDir + "/a", RemoteDir + "/b");
        var items = await Fs.ListAsync(RemoteDir);
        Assert.Equal([("b", FileKind.Link), ("target.txt", FileKind.File)], items.Select(i => (i.Name, i.Kind)).Order());
        await Fs.DeleteAsync(items.Single(i => i.Name == "b"));
        Assert.Equal(["target.txt"], (await Fs.ListAsync(RemoteDir)).Select(i => i.Name));
    }

    [Fact]
    public async Task RecycleBinReceivesDeletedFiles()
    {
        await Transfer(Local, Fs, WriteLocal("x.txt", 3), RemoteDir);
        await FileOperations.DeleteAsync(Fs, await Fs.ListAsync(RemoteDir), RemoteDir + "/bin", false, new AutomaticAnswers(OverwriteAnswer.Yes, ErrorAnswer.Abort), new TransferProgress());
        Assert.Matches(@"^x-\d{8}-\d{6}\.txt$", (await Fs.ListAsync(RemoteDir + "/bin")).Single().Name);
    }
}

public class SftpTests : SshTests
{
    protected override SessionData Data => new() { HostName = "127.0.0.1", PortNumber = 2222, UserName = User, Password = TestPassword, TryAgent = false };

    [Fact]
    public async Task WrongPasswordFails()
    {
        var data = Data;
        data.Password = "wrong";
        await using var session = new Session(data, Config, new TrustAll("also wrong"));
        await Assert.ThrowsAsync<AuthenticationFailedException>(() => session.ConnectAsync());
    }

    [Fact]
    public async Task WrongHostKeyFails()
    {
        var data = Data;
        data.SshHostKey = "ssh-ed25519 255 AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA";
        await using var session = new Session(data, Config, new TrustAll());
        Assert.Contains("host key", (await Assert.ThrowsAsync<FileSystemException>(() => session.ConnectAsync())).Message);
    }

    [Fact]
    public async Task PinnedHostKeyAndPromptedPasswordWork()
    {
        var probe = new TrustAll();
        await using (var first = new Session(Data, Config, probe)) await first.ConnectAsync();
        var data = Data;
        data.Password = "";
        data.SshHostKey = probe.Trusted[0];
        var prompted = new TrustAll(TestPassword);
        await using var session = new Session(data, Config, prompted);
        await session.ConnectAsync();
        Assert.Empty(prompted.Trusted);
    }

    [Fact]
    public async Task PublicKeyAndTunnelWork()
    {
        var key = Path.Combine(LocalDir, "id");
        using (var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("ssh-keygen", $"-q -t ed25519 -N \"phrase\" -f \"{key}\"") { UseShellExecute = false })!) await p.WaitForExitAsync();
        await Fs.ExecuteAsync($"mkdir -p ~/.ssh && chmod 700 ~/.ssh && echo '{File.ReadAllText(key + ".pub").Trim()}' >> ~/.ssh/authorized_keys && chmod 600 ~/.ssh/authorized_keys", null);
        var data = Data;
        (data.Password, data.PublicKeyFile, data.Passphrase) = ("", key, "phrase");
        (data.Tunnel, data.TunnelHostName, data.TunnelPortNumber, data.TunnelUserName, data.TunnelPassword) = (true, "127.0.0.1", 2222, User, TestPassword);
        data.PortNumber = 22; // as seen from the tunnel host
        await using var session = new Session(data, Config, new TrustAll());
        await session.ConnectAsync();
        Assert.Equal("/home/tester", session.HomeDirectory);
    }

    [Theory]
    [InlineData(KeyKind.Ed25519)]
    [InlineData(KeyKind.Rsa3072)]
    [InlineData(KeyKind.NistP256)]
    [InlineData(KeyKind.NistP384)]
    [InlineData(KeyKind.NistP521)]
    public async Task PuttyReadsOurKeys(KeyKind kind)
    {
        foreach (var phrase in (string[])["", "phrase"])
        {
            var key = SshKeyFile.Generate(kind, "a comment");
            var file = Path.Combine(LocalDir, $"key{phrase}.ppk");
            key.Save(file, phrase);
            await Transfer(Local, Fs, file, RemoteDir);
            var result = await Fs.ExecuteAsync($"cd {RemoteDir} && chmod 600 key{phrase}.ppk && printf %s '{phrase}' > p && puttygen key{phrase}.ppk --old-passphrase p -O private-openssh-new -o converted --new-passphrase /dev/null && ssh-keygen -y -f converted; rm -f converted", null);
            Assert.True(result.ExitCode == 0, result.Error);
            Assert.StartsWith(string.Join(' ', key.PublicLine.Split(' ').Take(2)), result.Output);
        }
    }

    [Theory]
    [InlineData("ed25519")]
    [InlineData("rsa")]
    [InlineData("ecdsa")]
    public async Task CertificatesLogIn(string type)
    {
        // The server signs the key with an authority of its own, and trusts what that signs.
        var marker = "ca-" + Guid.NewGuid().ToString("N");
        var made = await Fs.ExecuteAsync($"cd {RemoteDir} && ssh-keygen -q -t ed25519 -N '' -C {marker} -f ca && ssh-keygen -q -t {type} -N phrase -C me -f id && ssh-keygen -q -s ca -I me -n {User} id.pub && mkdir -p ~/.ssh && echo \"cert-authority $(cat ca.pub)\" >> ~/.ssh/authorized_keys && printf %s phrase > p", null);
        Assert.True(made.ExitCode == 0, made.Error);
        try
        {
            foreach (var name in (string[])["id", "id.pub", "id-cert.pub"]) await Transfer(Fs, Local, $"{RemoteDir}/{name}", LocalDir);
            string At(string name) => Path.Combine(LocalDir, name);
            async Task Login(string key, string certificate, string phrase)
            {
                var data = Data;
                (data.Password, data.PublicKeyFile, data.DetachedCertificate, data.Passphrase) = ("", key, certificate, phrase);
                await using var session = new Session(data, Config, new TrustAll());
                await session.ConnectAsync();
            }
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Login(At("id"), "", "phrase"));
            await Login(At("id"), At("id-cert.pub"), "phrase");

            var key = SshKeyFile.Load(At("id"), "phrase");
            var plain = key.PublicLine;
            key.SetCertificate(At("id-cert.pub"));
            foreach (var phrase in (string[])["", "phrase"])
            {
                key.Save(At("ours.ppk"), phrase);
                await Login(At("ours.ppk"), "", phrase);
                Assert.Equal(plain, PublicKeyReader.ReadAuthorizedKeyLine(At("ours.ppk")));
                await Transfer(Local, Fs, At("ours.ppk"), RemoteDir);
                // PuTTY reads ours, and we read PuTTY's.
                var putty = await Fs.ExecuteAsync($"cd {RemoteDir} && chmod 600 ours.ppk && : > none && puttygen ours.ppk --old-passphrase {(phrase.Length > 0 ? "p" : "none")} -O public-openssh && puttygen id --old-passphrase p --certificate id-cert.pub --new-passphrase {(phrase.Length > 0 ? "p" : "none")} -O private -o theirs.ppk", null);
                Assert.True(putty.ExitCode == 0, putty.Error);
                Assert.Contains(key.CertificateLine!.Split(' ')[1], putty.Output);
                await Transfer(Fs, Local, $"{RemoteDir}/theirs.ppk", LocalDir);
                Assert.Equal(key.CertificateLine!.Split(' ')[1], SshKeyFile.Load(At("theirs.ppk"), phrase).CertificateLine!.Split(' ')[1]);
                await Login(At("theirs.ppk"), "", phrase);
            }
            Assert.Throws<PassphraseException>(() => SshKeyFile.Load(At("ours.ppk"), null));
            Assert.Throws<PassphraseException>(() => SshKeyFile.Load(At("ours.ppk"), "wrong"));
            Assert.Throws<FormatException>(() => SshKeyFile.Generate(KeyKind.Ed25519, "").SetCertificate(At("id-cert.pub")));
            Assert.Throws<FormatException>(() => key.SetCertificate(At("id.pub")));
        }
        finally { await Fs.ExecuteAsync($"grep -v {marker} ~/.ssh/authorized_keys > ~/.ssh/k; cat ~/.ssh/k > ~/.ssh/authorized_keys; rm ~/.ssh/k", null); }
    }

    [Fact]
    public async Task AnInstalledKeyLogsInAndTheScanFindsTheHostKey()
    {
        var file = Path.Combine(LocalDir, "id.ppk");
        SshKeyFile.Generate(KeyKind.Ed25519, "test " + Guid.NewGuid()).Save(file, "");
        var line = PublicKeyReader.ReadAuthorizedKeyLine(file);
        try
        {
            Assert.True(await SiteTools.InstallPublicKeyAsync(Fs, line));
            Assert.False(await SiteTools.InstallPublicKeyAsync(Fs, line));
            var data = Data;
            (data.Password, data.PublicKeyFile) = ("", file);
            var trust = new TrustAll();
            await using (var session = new Session(data, Config, trust)) await session.ConnectAsync();
            Assert.Contains(trust.Trusted.Single().Replace("SHA256:", ""), await SiteTools.FingerprintScanAsync(data));
        }
        finally { await Fs.ExecuteAsync($"grep -vxF {RemotePath.ShellQuote(line)} ~/.ssh/authorized_keys > ~/.ssh/k; cat ~/.ssh/k > ~/.ssh/authorized_keys; rm ~/.ssh/k", null); }
    }

    [Fact]
    public async Task CommandsOnTheServerCanUseTheLocalAgent()
    {
        using var agent = new TestAgent("forwarded-test-key");
        SshAgent.Substitute = agent.Answer;
        try
        {
            var data = Data;
            data.AgentFwd = true;
            await using var session = new Session(data, Config, new TrustAll());
            await session.ConnectAsync();
            Assert.Contains("forwarded-test-key", (await session.FileSystem.ExecuteAsync("ssh-add -l", null)).Output);
            await session.FileSystem.ExecuteAsync($"mkdir -p ~/.ssh; chmod 700 ~/.ssh; echo '{agent.PublicKey} forwarded' >> ~/.ssh/authorized_keys; chmod 600 ~/.ssh/authorized_keys", null);
            for (var i = 0; i < 3; i++)
            {
                var hop = await session.FileSystem.ExecuteAsync("ssh -o StrictHostKeyChecking=no -o UserKnownHostsFile=/dev/null -o PasswordAuthentication=no -o KbdInteractiveAuthentication=no localhost echo hopped", null);
                Assert.Equal((0, "hopped\n"), (hop.ExitCode, hop.Output));
            }
            Assert.True(agent.Signed >= 3);
            // The agent can log the program itself in, too.
            var login = Data;
            (login.Password, login.TryAgent) = ("", true);
            var before = agent.Signed;
            await using (var other = new Session(login, Config, new TrustAll())) await other.ConnectAsync();
            Assert.True(agent.Signed > before);
            // Without the setting the server must not reach the agent.
            Assert.DoesNotContain("forwarded-test-key", (await Fs.ExecuteAsync("ssh-add -l", null)).Output);
        }
        finally
        {
            SshAgent.Substitute = null;
            await Fs.ExecuteAsync("sed -i '/ forwarded$/d' ~/.ssh/authorized_keys", null);
        }
    }

    [Fact]
    public async Task TheAgentOfWindowsLogsIn()
    {
        const string pipe = "openssh-ssh-agent";
        if (Directory.GetFiles(@"\\.\pipe\").Any(p => p.EndsWith(pipe, StringComparison.Ordinal))) Assert.Skip("The user's own agent is running.");
        using var agent = new TestAgent("pipe-test-key");
        using var stop = new CancellationTokenSource();
        var serving = agent.ServeAsync(pipe, stop.Token);
        try
        {
            // The client that comes with Windows shows that this pipe speaks as the real agent does.
            var client = Path.Combine(Environment.SystemDirectory, "OpenSSH", "ssh-add.exe");
            if (File.Exists(client))
            {
                using var list = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(client, "-l") { RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true })!;
                Assert.Contains("pipe-test-key", await list.StandardOutput.ReadToEndAsync());
            }
            await Fs.ExecuteAsync($"mkdir -p ~/.ssh; chmod 700 ~/.ssh; echo '{agent.PublicKey} by-pipe' >> ~/.ssh/authorized_keys; chmod 600 ~/.ssh/authorized_keys", null);
            var data = Data;
            (data.Password, data.TryAgent) = ("", true);
            await using (var session = new Session(data, Config, new TrustAll())) await session.ConnectAsync();
            Assert.True(agent.Signed > 0);
        }
        finally
        {
            await stop.CancelAsync();
            await serving;
            await Fs.ExecuteAsync("sed -i '/ by-pipe$/d' ~/.ssh/authorized_keys", null);
        }
    }

    [Fact]
    public async Task DownloadsPartsOfALargeFileAtOnce()
    {
        var file = WriteLocal("large.bin", 40_000_000, 3);
        await Transfer(Local, Fs, file, RemoteDir);
        var opened = 0;
        TransferEngine Engine(int speed) => new(Fs, Local, RemoteDir, new() { SpeedLimit = speed }, new AutomaticAnswers(OverwriteAnswer.Yes, ErrorAnswer.Abort))
        {
            OpenExtra = async ct => Interlocked.Increment(ref opened) <= 3 ? await Session.OpenAnotherAsync(ct: ct) : null,
            CloseExtra = async extra => await extra.DisposeAsync(),
        };
        var source = await Item(Fs, RemoteDir + "/large.bin");
        var target = Directory.CreateDirectory(Path.Combine(LocalDir, "parts")).FullName;
        await Engine(0).RunAsync([source], target);
        Assert.Equal(4, opened);
        Assert.Equal(Hash(file), Hash(Path.Combine(target, "large.bin")));
        Assert.Single(Directory.GetFiles(target));

        // What an interruption leaves behind is the beginning of the file and nothing else.
        File.Delete(Path.Combine(target, "large.bin"));
        opened = 0;
        using (var stop = new CancellationTokenSource(3000)) await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Engine(4000).RunAsync([source], target, stop.Token));
        var partial = Assert.Single(Directory.GetFiles(target));
        Assert.EndsWith(".filepart", partial);
        var start = await File.ReadAllBytesAsync(partial);
        Assert.InRange(start.Length, 1, 39_999_999);
        Assert.True((await File.ReadAllBytesAsync(file)).AsSpan(0, start.Length).SequenceEqual(start));
        opened = 0;
        await Engine(0).RunAsync([source], target);
        Assert.Equal(Hash(file), Hash(Path.Combine(target, "large.bin")));
    }

    [Fact]
    public async Task ReconnectsAndResumesAfterABreak()
    {
        var file = WriteLocal("break.bin", 6_000_000, 9);
        var engine = new TransferEngine(Local, Fs, LocalDir, new() { SpeedLimit = 2000 }, new AutomaticAnswers(OverwriteAnswer.Yes, ErrorAnswer.Abort)) { ReconnectDelay = TimeSpan.FromMilliseconds(300) };
        var messages = new List<string>();
        engine.Message += messages.Add;
        var run = engine.RunAsync([await Item(Local, file)], RemoteDir);
        await Task.Delay(1200);
        await using (var killer = new Session(Data, Config, new TrustAll()))
        {
            await killer.ConnectAsync();
            // Kill every other connection of the user, sparing the one that runs the command.
            await killer.FileSystem.ExecuteAsync("me=$(ps -o ppid= -p $$ | tr -d ' '); for p in $(pgrep -u tester sshd); do [ $p != $me ] && kill -9 $p; done", null);
        }
        engine.Control.SpeedLimit = 0;
        await run;
        Assert.Contains(messages, m => m.Contains("Reconnected"));
        Assert.Equal(Hash(file), await Fs.ChecksumAsync(RemoteDir + "/break.bin", "sha-256"), ignoreCase: true);
    }

    [Fact]
    public async Task ThroughputIsReasonable()
    {
        var file = WriteLocal("fast.bin", 64 << 20);
        var watch = System.Diagnostics.Stopwatch.StartNew();
        await Transfer(Local, Fs, file, RemoteDir);
        var up = 64 / watch.Elapsed.TotalSeconds;
        watch.Restart();
        await Transfer(Fs, Local, RemoteDir + "/fast.bin", Directory.CreateDirectory(Path.Combine(LocalDir, "f")).FullName);
        var down = 64 / watch.Elapsed.TotalSeconds;
        TestContext.Current.TestOutputHelper!.WriteLine($"up {up:F0} MB/s, down {down:F0} MB/s");
        Assert.True(up > 5 && down > 5, $"up {up:F1}, down {down:F1} MB/s");
    }
}

public class EncryptedSftpTests : ServerTests
{
    private const string Key = "00112233445566778899AABBCCDDEEFF00112233445566778899AABBCCDDEEFF";
    protected override SessionData Data => new() { HostName = "127.0.0.1", PortNumber = 2222, UserName = User, Password = TestPassword, TryAgent = false, EncryptKey = Key };

    [Fact]
    public async Task ServerSeesOnlyCiphertext()
    {
        await Fs.UploadAsync(new MemoryStream("top secret"u8.ToArray()), RemoteDir + "/plain.txt", 0, 10);
        var data = Data;
        data.EncryptKey = "";
        await using var raw = new Session(data, Config, new TrustAll());
        await raw.ConnectAsync();
        Assert.DoesNotContain(await raw.FileSystem.ListAsync("/home/tester"), i => RemoteDir.EndsWith(i.Name));
        var cipher = new FileCipher(Key);
        var dir = (await raw.FileSystem.ListAsync("/home/tester")).Single(n => cipher.DecryptName(n.Name) is { } p && RemoteDir.EndsWith(p));
        var file = (await raw.FileSystem.ListAsync(dir.FullPath)).Single();
        Assert.Equal(FileCipher.EncryptedSize(10), file.Size);
        Assert.Equal("plain.txt", cipher.DecryptName(file.Name));
        using var content = new MemoryStream();
        await raw.FileSystem.DownloadAsync(file.FullPath, content, 0);
        Assert.Equal(-1, content.ToArray().AsSpan().IndexOf("secret"u8));
        // A fresh connection finds the file by its plain name.
        await using var fresh = await Session.OpenAnotherAsync();
        using var sink = new MemoryStream();
        await fresh.DownloadAsync(RemoteDir + "/plain.txt", sink, 0);
        Assert.Equal("top secret"u8.ToArray(), sink.ToArray());
    }

    private async Task<string> Read(string path)
    {
        using var sink = new MemoryStream();
        await Fs.DownloadAsync(path, sink, 0);
        return Encoding.UTF8.GetString(sink.ToArray());
    }

    [Fact]
    public async Task WorksBesideFilesThatAreNotEncrypted()
    {
        var data = Data;
        data.EncryptKey = "";
        await using var raw = new Session(data, Config, new TrustAll());
        await raw.ConnectAsync();
        var dir = "/home/tester/mixed" + Guid.NewGuid().ToString("N");
        try
        {
            await raw.FileSystem.CreateDirectoryAsync(dir);
            foreach (var name in new[] { "old.txt", "stays.txt" }) await raw.FileSystem.UploadAsync(new MemoryStream("open"u8.ToArray()), $"{dir}/{name}", 0, 4);
            Assert.Equal("open", await Read(dir + "/old.txt"));
            // Replacing it removes the readable file.
            await Fs.UploadAsync(new MemoryStream("hidden"u8.ToArray()), dir + "/old.txt", 0, 6);
            Assert.Equal("hidden", await Read(dir + "/old.txt"));
            Assert.Null(await raw.FileSystem.StatAsync(dir + "/old.txt"));
            // Renaming does not encrypt, so the name stays readable, too, and replaces the encrypted file.
            await Fs.RenameAsync(dir + "/stays.txt", dir + "/old.txt");
            Assert.Equal("open", await Read(dir + "/old.txt"));
            Assert.Equal("old.txt", Assert.Single(await raw.FileSystem.ListAsync(dir)).Name);
            Assert.False(Assert.Single(await Fs.ListAsync(dir)).Encrypted);
            // Another connection does not know yet that the directory changed.
            await raw.FileSystem.DeleteAsync((await raw.FileSystem.StatAsync(dir + "/old.txt"))!);
            Assert.Null(await Fs.StatAsync(dir + "/old.txt"));
            var error = await Assert.ThrowsAsync<RemoteFileNotFoundException>(() => Read(dir + "/old.txt"));
            Assert.Contains("old.txt", error.Message);
        }
        finally { await raw.FileSystem.ExecuteAsync("rm -rf " + RemotePath.ShellQuote(dir), null); }
    }

    /// <summary>The protocols read and write streams in different ways, and some need the exact length before.</summary>
    [Theory]
    [InlineData(FileProtocol.Sftp, 2222, "/home/tester")]
    [InlineData(FileProtocol.Scp, 2222, "/home/tester")]
    [InlineData(FileProtocol.Ftp, 2121, "/home/tester")]
    [InlineData(FileProtocol.WebDav, 8088, "")]
    [InlineData(FileProtocol.S3, 9100, "/ssftp-encrypted")]
    public async Task EveryProtocolCarriesIt(FileProtocol protocol, int port, string place)
    {
        var data = Data;
        (data.FSProtocol, data.PortNumber) = (protocol, port);
        if (protocol == FileProtocol.S3) (data.UserName, data.Password, data.S3UrlStyle) = ("testkey", "testsecret", 1);
        await using var session = new Session(data, Config, new TrustAll());
        await session.ConnectAsync();
        var fs = session.FileSystem;
        // Buckets keep their names.
        if (protocol == FileProtocol.S3 && (await fs.ListAsync("/")).All(b => b.Name != place[1..])) await fs.CreateDirectoryAsync(place);
        if (protocol == FileProtocol.Ftp && await fs.StatAsync(place) == null) place = session.HomeDirectory.TrimEnd('/');
        var dir = $"{place}/enc {Guid.NewGuid():N}";
        await fs.CreateDirectoryAsync(dir);
        foreach (var size in new[] { 0, 1, 65536, 9_000_000 })
        {
            var content = RandomNumberGenerator.GetBytes(size);
            await fs.UploadAsync(new MemoryStream(content), $"{dir}/f {size}.bin", 0, size);
            Assert.Equal(size, (await fs.StatAsync($"{dir}/f {size}.bin"))!.Size);
            await fs.RenameAsync($"{dir}/f {size}.bin", $"{dir}/é{size}");
            using var sink = new MemoryStream();
            await fs.DownloadAsync($"{dir}/é{size}", sink, 0);
            Assert.True(content.AsSpan().SequenceEqual(sink.ToArray()));
        }
        var items = await fs.ListAsync(dir);
        Assert.Equal([0, 1, 65536, 9_000_000], items.Select(i => i.Size).Order());
        Assert.All(items, i => Assert.True(i.Encrypted && i.Name.StartsWith('é')));
        foreach (var item in items) await fs.DeleteAsync(item);
        await fs.DeleteAsync((await fs.StatAsync(dir))!);
        Assert.Null(await fs.StatAsync(dir));
    }

    [Fact]
    public async Task LinksAndRenamedDirectories()
    {
        await Fs.CreateDirectoryAsync(RemoteDir + "/a");
        await Fs.UploadAsync(new MemoryStream("x"u8.ToArray()), RemoteDir + "/a/f.txt", 0, 1);
        await Fs.CreateLinkAsync(RemoteDir + "/link", "a/f.txt", symbolic: true);
        Assert.Equal("x", await Read(RemoteDir + "/link"));
        Assert.Equal("a/f.txt", (await Fs.ListAsync(RemoteDir)).Single(i => i.Name == "link").LinkTarget);
        await Fs.RenameAsync(RemoteDir + "/a", RemoteDir + "/b");
        Assert.Equal("x", await Read(RemoteDir + "/b/f.txt"));
        Assert.Null(await Fs.StatAsync(RemoteDir + "/a/f.txt"));
    }
}

public class ScpTests : SshTests
{
    protected override SessionData Data => new() { HostName = "127.0.0.1", PortNumber = 2222, UserName = User, Password = TestPassword, TryAgent = false, FSProtocol = FileProtocol.Scp };
}

public class FtpTests : ServerTests
{
    protected override SessionData Data => new() { HostName = "127.0.0.1", PortNumber = 2121, UserName = User, Password = TestPassword, FSProtocol = FileProtocol.Ftp };
}

public class FtpsTests : ServerTests
{
    protected override SessionData Data => new() { HostName = "127.0.0.1", PortNumber = 2121, UserName = User, Password = TestPassword, FSProtocol = FileProtocol.Ftp, Ftps = TlsMode.ExplicitTls };

    [Fact]
    public async Task AsksAboutTheSelfSignedCertificate()
    {
        var ask = new TrustAll();
        await using var session = new Session(Data, Config, ask);
        await session.ConnectAsync();
        Assert.Single(ask.Trusted.Distinct());
        await using var refused = new Session(Data, Config, NoInteraction.Instance);
        await Assert.ThrowsAsync<FileSystemException>(() => refused.ConnectAsync());
    }
}

public class WebDavTests : ServerTests
{
    protected override SessionData Data => new() { HostName = "127.0.0.1", PortNumber = 8088, UserName = User, Password = TestPassword, FSProtocol = FileProtocol.WebDav };
    protected override string RemoteBase => "/";

    [Fact]
    public async Task Locks()
    {
        await Transfer(Local, Fs, WriteLocal("l.txt", 3), RemoteDir);
        await Fs.LockAsync(RemoteDir + "/l.txt", true);
        await using var other = await Session.OpenAnotherAsync();
        await Assert.ThrowsAnyAsync<FileSystemException>(() => other.DeleteAsync(new FileItem { Name = "l.txt", FullPath = RemoteDir + "/l.txt" }));
        await Fs.LockAsync(RemoteDir + "/l.txt", false);
        await other.DeleteAsync(new FileItem { Name = "l.txt", FullPath = RemoteDir + "/l.txt" });
    }
}

public class S3Tests : ServerTests
{
    protected override SessionData Data => new() { HostName = "127.0.0.1", PortNumber = 9100, UserName = "testkey", Password = "testsecret", FSProtocol = FileProtocol.S3, S3UrlStyle = 1 };
    protected override string RemoteBase => "/ssftp-tests";
    protected override async Task PrepareAsync() { if ((await Fs.ListAsync("/")).All(b => b.Name != "ssftp-tests")) await Fs.CreateDirectoryAsync("/ssftp-tests"); }

    [Fact]
    public async Task PresignedUrlDownloads()
    {
        await Transfer(Local, Fs, WriteLocal("u.bin", 100), RemoteDir);
        using var http = new HttpClient();
        Assert.Equal(100, (await http.GetByteArrayAsync(Fs.GetPublicUrl(RemoteDir + "/u.bin", TimeSpan.FromMinutes(5)))).Length);
    }
}
