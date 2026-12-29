using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using SuperSFTP.Core.Config;
using SuperSFTP.Core.Files;
using SuperSFTP.Core.FileSystems;
using SuperSFTP.Core.Sync;
using SuperSFTP.Core.Transfer;
using CoreSession = SuperSFTP.Core.Session;
using Paths = SuperSFTP.Core.Files.RemotePath;

namespace SuperSFTP.Automation;

// Uploads, downloads, synchronization, and the fingerprint of a server
public sealed partial class Session
{
    private static readonly LocalFileSystem Local = LocalFileSystem.Instance;

    /// <param name="remotePath">A directory and, after a slash, a name that can have * and ?.</param>
    /// <param name="localPath">A directory and, after a backslash, the new name or a mask for new names. Without one the names stay.</param>
    /// <param name="remove">Deletes the remote files after their transfer.</param>
    public TransferOperationResult GetFiles(string remotePath, string localPath, bool remove = false, TransferOptions? options = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(remotePath);
        ArgumentException.ThrowIfNullOrEmpty(localPath);
        localPath = Path.GetFullPath(localPath);
        var cut = localPath.LastIndexOf('\\') + 1;
        return Transfer($"GetFiles {remotePath} {localPath}", false, core => Resolve(core, remotePath, keepMask: true), _ => (localPath[..cut], localPath[cut..]), remove, options);
    }

    /// <param name="localPath">A directory and, after a backslash, a name that can have * and ?.</param>
    /// <param name="remotePath">A directory and, after a slash, the new name or a mask for new names. Without one the names stay.</param>
    /// <param name="remove">Deletes the local files after their transfer.</param>
    public TransferOperationResult PutFiles(string localPath, string remotePath, bool remove = false, TransferOptions? options = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(localPath);
        ArgumentException.ThrowIfNullOrEmpty(remotePath);
        localPath = Path.GetFullPath(localPath);
        return Transfer($"PutFiles {localPath} {remotePath}", true, _ => localPath, core =>
        {
            var full = Resolve(core, remotePath, keepMask: true);
            var cut = full.LastIndexOf('/') + 1;
            return (Paths.TrimEnd(full[..cut]), full[cut..]);
        }, remove, options);
    }

    /// <param name="filemask">Which files and directories to take, with * and ?. Null takes all.</param>
    public TransferOperationResult GetFilesToDirectory(string remoteDirectory, string localDirectory, string? filemask = null, bool remove = false, TransferOptions? options = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(remoteDirectory);
        ArgumentException.ThrowIfNullOrEmpty(localDirectory);
        localDirectory = Path.GetFullPath(localDirectory);
        return Transfer($"GetFilesToDirectory {remoteDirectory} {localDirectory} {filemask}", false,
            core => Paths.WithSlash(Resolve(core, remoteDirectory)) + EscapeFilter(filemask), _ => (localDirectory, ""), remove, options);
    }

    /// <param name="filemask">Which files and directories to take, with * and ?. Null takes all.</param>
    public TransferOperationResult PutFilesToDirectory(string localDirectory, string remoteDirectory, string? filemask = null, bool remove = false, TransferOptions? options = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(localDirectory);
        ArgumentException.ThrowIfNullOrEmpty(remoteDirectory);
        localDirectory = Path.GetFullPath(localDirectory);
        return Transfer($"PutFilesToDirectory {localDirectory} {remoteDirectory} {filemask}", true,
            _ => localDirectory.TrimEnd('\\') + "\\" + EscapeFilter(filemask), core => (Resolve(core, remoteDirectory), ""), remove, options);
    }

    private static string EscapeFilter(string? filemask) => string.IsNullOrEmpty(filemask) ? "*" : filemask.Replace("[", "[[]");

    /// <summary>Downloads one file. Unlike <see cref="GetFiles"/>, it takes the path as it is, and throws when something fails.</summary>
    public TransferEventArgs GetFileToDirectory(string remoteFilePath, string localDirectory, bool remove = false, TransferOptions? options = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(remoteFilePath);
        ArgumentException.ThrowIfNullOrEmpty(localDirectory);
        var target = Path.GetFullPath(localDirectory);
        var copy = (options ?? new()).ToCopyOptions(upload: false);
        return Run($"GetFileToDirectory {remoteFilePath} {localDirectory}", async (core, ct) =>
        {
            var item = await FindAsync(core, Resolve(core, remoteFilePath), ct).ConfigureAwait(false);
            if (item.IsDirectory) throw new FileSystemException($"'{item.FullPath}' is a directory.");
            return await TransferOneAsync(core, false, item, target, copy, remove, options, ct).ConfigureAwait(false);
        });
    }

    /// <summary>Uploads one file. Unlike <see cref="PutFiles"/>, it takes the path as it is, and throws when something fails.</summary>
    /// <exception cref="FileNotFoundException">There is no such local file.</exception>
    public TransferEventArgs PutFileToDirectory(string localFilePath, string remoteDirectory, bool remove = false, TransferOptions? options = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(localFilePath);
        ArgumentException.ThrowIfNullOrEmpty(remoteDirectory);
        CheckOpened();
        var path = Path.GetFullPath(localFilePath);
        if (Directory.Exists(path)) throw new ArgumentException($"'{path}' is a directory.", nameof(localFilePath));
        if (!File.Exists(path)) throw new FileNotFoundException($"The file '{path}' does not exist.", path);
        var copy = (options ?? new()).ToCopyOptions(upload: true);
        return Run($"PutFileToDirectory {localFilePath} {remoteDirectory}", async (core, ct) =>
        {
            var item = await Local.StatAsync(path, ct).ConfigureAwait(false) ?? throw new FileNotFoundException(null, path);
            return await TransferOneAsync(core, true, item, Resolve(core, remoteDirectory), copy, remove, options, ct).ConfigureAwait(false);
        });
    }

    private async Task<TransferEventArgs> TransferOneAsync(CoreSession core, bool upload, FileItem item, string target, CopyOptions copy, bool remove, TransferOptions? options, CancellationToken ct)
    {
        var result = new TransferOperationResult();
        var answers = new Answers(this, result);
        await answers.UntilAbortedAsync(() => TransferAsync(core, upload, [item], target, copy, remove, options, answers, result.Files.Add, ct)).ConfigureAwait(false);
        result.Check();
        return result.Files.Count > 0 ? result.Files[0] : throw new SessionRemoteException($"'{item.FullPath}' was not transferred, because the options leave it out.");
    }

    private TransferOperationResult Transfer(string what, bool upload, Func<CoreSession, string> source, Func<CoreSession, (string Directory, string NameMask)> target, bool remove, TransferOptions? options)
    {
        CheckOpened();
        var copy = (options ?? new()).ToCopyOptions(upload);
        var result = new TransferOperationResult();
        Run(what, (core, ct) => CollectAsync(result, async answers =>
        {
            var (directory, nameMask) = target(core);
            var items = await SelectAsync(upload ? Local : core.FileSystem, source(core), ct).ConfigureAwait(false);
            if (items.Count > 0) await TransferAsync(core, upload, items, directory, nameMask.Length > 0 ? copy with { NameMask = nameMask } : copy, remove, options, answers, result.Files.Add, ct).ConfigureAwait(false);
        }));
        return result;
    }

    private async Task TransferAsync(CoreSession core, bool upload, IReadOnlyList<FileItem> items, string target, CopyOptions copy, bool remove, TransferOptions? options,
        Answers answers, Action<TransferEventArgs> add, CancellationToken ct)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var (from, to) = upload ? ((IFileSystem)Local, core.FileSystem) : (core.FileSystem, Local);
        var root = (upload ? Path.GetDirectoryName(items[0].FullPath) : Paths.GetDirectory(items[0].FullPath)) ?? items[0].FullPath;
        var engine = CreateEngine(core, from, to, root, copy, remove, options, answers, add, stop);
        try { await WatchAsync(engine, upload, stop, () => engine.RunAsync(items, target, stop.Token)).ConfigureAwait(false); }
        catch (OperationCanceledException) when (stop.IsCancellationRequested && !ct.IsCancellationRequested) { throw new SessionRemoteException("The transfer was cancelled."); }
    }

    private TransferEngine CreateEngine(CoreSession core, IFileSystem from, IFileSystem to, string root, CopyOptions copy, bool remove, TransferOptions? options,
        Answers answers, Action<TransferEventArgs> add, CancellationTokenSource stop)
    {
        var upload = from.IsLocal;
        var settings = core.Context.Config.Settings;
        var mode = options?.OverwriteMode ?? OverwriteMode.Overwrite;
        var engine = new TransferEngine(from, to, root, copy, answers, confirmOverwrite: false)
        {
            Move = remove, Append = mode == OverwriteMode.Append, ForceResume = mode == OverwriteMode.Resume,
            OverwriteRecycleBin = upload ? core.OverwriteRecycleBin : null, RemoteCrLf = core.Data.EOLType == 1, FollowDirectoryLinks = core.Data.FollowDirectorySymlinks,
            AutoReconnect = settings.AutoReconnect && ReconnectTime > TimeSpan.Zero, ReconnectDelay = TimeSpan.FromSeconds(settings.ReconnectDelaySeconds),
            // There, zero does not give up.
            ReconnectFor = ReconnectTime == TimeSpan.MaxValue ? TimeSpan.Zero : ReconnectTime,
        };
        engine.Message += core.Log.Info;
        engine.FileTransferred += file =>
        {
            if (file.IsDirectory) return;
            var error = file.Error != null && answers.Failures > 0 ? answers.ErrorSince(0) : null;
            // Of a file that failed, only the directory is known where it should have gone.
            var destination = file.Error == null ? file.Target : to.Combine(file.Target, NameMask.Apply(from.GetName(file.Source), copy.NameMask));
            var transfer = new TransferEventArgs(file.Source, destination, upload ? ProgressSide.Local : ProgressSide.Remote)
            {
                Error = error, Length = file.Size,
                Touch = file.Modified is { } time ? new(destination, time.ToLocalTime()) : null,
                Chmod = file.Permissions is { } permissions ? new(destination, new(permissions)) : null,
                Removal = file.SourceRemoved ? new(file.Source) : null,
            };
            Note(transfer);
            add(transfer);
            if (FileTransferred is { } transferred) Call(() => transferred(this, transfer));
        };
        return engine;
    }

    private void Note(TransferEventArgs file)
    {
        if (_xml is not { } xml) return;
        xml.Write(file.Side == ProgressSide.Local ? "upload" : "download", file.Error?.Message, ("filename", file.FileName), ("destination", file.Destination), ("size", file.Length));
        if (file.Chmod is { } chmod) xml.Write("chmod", null, ("filename", chmod.FileName), ("permissions", chmod.FilePermissions));
        if (file.Touch is { } touch && file.Side == ProgressSide.Local) xml.Write("touch", null, ("filename", touch.FileName), ("modification", touch.LastWriteTime));
        if (file.Removal is { } removal && file.Side == ProgressSide.Remote) xml.Write("rm", null, ("filename", removal.FileName));
    }

    /// <summary>Tells how far a transfer is while it runs, and that it goes on.</summary>
    private async Task WatchAsync(TransferEngine engine, bool upload, CancellationTokenSource stop, Func<Task> run)
    {
        using var ended = new CancellationTokenSource();
        var watching = Task.Run(async () =>
        {
            var progress = engine.Progress;
            var (bytes, file, last) = (-1L, "", 0L);
            while (true)
            {
                if (bytes != progress.DoneBytes) { Sign(); bytes = progress.DoneBytes; }
                var current = progress.CurrentFile;
                if (FileTransferProgress is { } changed && progress.FileSize > 0 && current.Length > 0 && (current != file || Environment.TickCount64 - last >= 1000))
                {
                    // The name is set shortly before the directory.
                    if (current != file) await Task.Delay(20, ended.Token).ConfigureAwait(false);
                    (file, last) = (current, Environment.TickCount64);
                    var directory = progress.Source;
                    var e = new FileTransferProgressEventArgs
                    {
                        Side = upload ? ProgressSide.Local : ProgressSide.Remote, Directory = directory, FileName = upload ? Path.Combine(directory, current) : Paths.Combine(directory, current),
                        FileProgress = progress.FileFraction, OverallProgress = progress.TotalFraction, CPS = (int)Math.Min(int.MaxValue, progress.BytesPerSecond),
                    };
                    Call(() => changed(this, e));
                    if (e.Cancel) await stop.CancelAsync().ConfigureAwait(false);
                }
                await Task.Delay(50, ended.Token).ConfigureAwait(false);
            }
        });
        try { await run().ConfigureAwait(false); }
        finally
        {
            await ended.CancelAsync().ConfigureAwait(false);
            await watching.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    // Synchronization

    /// <param name="mode">Which side is changed.</param>
    /// <param name="removeFiles">Deletes what the other side does not have. Not for both sides.</param>
    /// <param name="mirror">Also replaces files that are newer than those of the other side. Not for both sides.</param>
    /// <param name="criteria">What makes files different. For both sides only their times.</param>
    public SynchronizationResult SynchronizeDirectories(SynchronizationMode mode, string localPath, string remotePath, bool removeFiles, bool mirror = false,
        SynchronizationCriteria criteria = SynchronizationCriteria.Time, TransferOptions? options = null)
    {
        var how = Check(mode, localPath, remotePath, removeFiles, mirror, criteria);
        var copy = (options ?? new()).ToCopyOptions(upload: true);
        var result = new SynchronizationResult();
        Run($"SynchronizeDirectories {mode} {localPath} {remotePath}", (core, ct) => CollectAsync(result, async answers =>
        {
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var synchronizer = new Synchronizer(Local, core.FileSystem, how, copy);
            synchronizer.Comparing += _ => Sign();
            var items = await synchronizer.CompareAsync(Path.GetFullPath(localPath), Resolve(core, remotePath), stop.Token).ConfigureAwait(false);
            var seen = answers.Failures;
            // Every file has an engine of its own. They are watched one after the other.
            var total = new TransferProgress();
            foreach (var item in items.Where(i => i.Checked))
            {
                if (!item.IsDelete)
                {
                    await TransferAsync(core, item.IsUpload, [item.IsUpload ? item.Local! : item.Remote!], item.IsUpload ? item.RemoteDirectory : item.LocalDirectory, ForItem(copy, item, how.ByTime), false,
                        options, answers, item.IsUpload ? result.Sent.Add : result.Received.Add, stop.Token).ConfigureAwait(false);
                    continue;
                }
                await synchronizer.ApplyAsync([item], answers, (_, _, _, _) => throw new InvalidOperationException(), core.DeleteRecycleBin, false, total, stop.Token).ConfigureAwait(false);
                if (item.Action == SyncAction.DeleteRemote) result.Removed.Add(NoteRemoval(item.Remote!, answers.ErrorSince(seen)));
                seen = answers.Failures;
                Sign();
            }
        }));
        return result;
    }

    /// <summary>The mask has chosen the file already. Of a directory it still chooses the content.</summary>
    /// <param name="keepTime">Otherwise the next comparison would find every file changed.</param>
    private static CopyOptions ForItem(CopyOptions copy, SyncItem item, bool keepTime) =>
        copy with { FileMask = item.IsDirectory ? copy.FileMask : "", NewerOnly = false, PreserveTime = keepTime || copy.PreserveTime };

    /// <summary>Finds what <see cref="SynchronizeDirectories"/> would do.</summary>
    /// <inheritdoc cref="SynchronizeDirectories"/>
    public ComparisonDifferenceCollection CompareDirectories(SynchronizationMode mode, string localPath, string remotePath, bool removeFiles, bool mirror = false,
        SynchronizationCriteria criteria = SynchronizationCriteria.Time, TransferOptions? options = null)
    {
        var how = Check(mode, localPath, remotePath, removeFiles, mirror, criteria);
        var copy = (options ?? new()).ToCopyOptions(upload: true);
        return Read($"CompareDirectories {mode} {localPath} {remotePath}", async (core, ct) =>
        {
            var synchronizer = new Synchronizer(Local, core.FileSystem, how, copy);
            synchronizer.Comparing += _ => Sign();
            var items = await synchronizer.CompareAsync(Path.GetFullPath(localPath), Resolve(core, remotePath), ct).ConfigureAwait(false);
            return new ComparisonDifferenceCollection([.. items.Where(i => i.Checked).Select(i => new ComparisonDifference(i))]);
        });
    }

    private SyncOptions Check(SynchronizationMode mode, string localPath, string remotePath, bool removeFiles, bool mirror, SynchronizationCriteria criteria)
    {
        CheckOpened();
        ArgumentException.ThrowIfNullOrEmpty(localPath);
        ArgumentException.ThrowIfNullOrEmpty(remotePath);
        SessionOptions.Defined(mode);
        if ((criteria & ~(SynchronizationCriteria.Either | SynchronizationCriteria.Checksum)) != 0) throw new ArgumentOutOfRangeException(nameof(criteria), criteria, "There is no such choice.");
        if (mode == SynchronizationMode.Both)
        {
            if (removeFiles) throw new ArgumentException("Files cannot be removed when both sides are synchronized.", nameof(removeFiles));
            if (mirror) throw new ArgumentException("Both sides cannot be mirrored.", nameof(mirror));
            if (criteria != SynchronizationCriteria.Time) throw new ArgumentException("When both sides are synchronized, only the time can be compared.", nameof(criteria));
        }
        return new()
        {
            Direction = mode switch { SynchronizationMode.Local => SyncDirection.Local, SynchronizationMode.Remote => SyncDirection.Remote, _ => SyncDirection.Both },
            Mode = mirror ? SyncMode.Mirror : SyncMode.Files, Delete = removeFiles, ByTime = criteria.HasFlag(SynchronizationCriteria.Time),
            BySize = criteria.HasFlag(SynchronizationCriteria.Size), ByChecksum = criteria.HasFlag(SynchronizationCriteria.Checksum),
        };
    }

    internal FileOperationEventArgs? Resolve(ComparisonDifference difference, TransferOptions? options)
    {
        var item = difference.Item;
        if (item.Action == SyncAction.DeleteLocal)
        {
            CheckOpened();
            // What happened to it since then does not matter, as long as it is gone.
            if (!item.IsDirectory) File.Delete(item.Local!.FullPath);
            else if (Directory.Exists(item.Local!.FullPath)) Directory.Delete(item.Local.FullPath, recursive: true);
            return null;
        }
        var copy = (options ?? new()).ToCopyOptions(item.IsUpload);
        return Run<FileOperationEventArgs?>($"Resolve {difference}", async (core, ct) =>
        {
            if (item.Action == SyncAction.DeleteRemote)
            {
                var removal = new RemovalOperationResult();
                await RemoveAsync(core, item.Remote!, new Answers(this, removal), removal.Files, ct).ConfigureAwait(false);
                removal.Check();
                return removal.Files[0];
            }
            var result = new TransferOperationResult();
            var answers = new Answers(this, result);
            await answers.UntilAbortedAsync(() => TransferAsync(core, item.IsUpload, [item.IsUpload ? item.Local! : item.Remote!], item.IsUpload ? item.RemoteDirectory : item.LocalDirectory,
                ForItem(copy, item, false), false, options, answers, result.Files.Add, ct)).ConfigureAwait(false);
            result.Check();
            return item.IsDirectory ? null : result.Files.FirstOrDefault();
        });
    }

    // Streams

    /// <summary>Downloads a file while the caller reads it. The session can do nothing else until the stream is closed.</summary>
    /// <remarks>Closing the stream early still waits for the rest of the file.</remarks>
    public Stream GetFile(string remoteFilePath, TransferOptions? options = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(remoteFilePath);
        _ = (options ?? new()).ToCopyOptions(upload: false);
        var (core, item) = Read($"GetFile {remoteFilePath}", async (core, ct) =>
        {
            var item = await FindAsync(core, Resolve(core, remoteFilePath), ct).ConfigureAwait(false);
            return item.IsDirectory ? throw new FileSystemException($"'{item.FullPath}' is a directory.") : (core, item);
        });
        Enter();
        var stream = new DownloadStream(this, core.FileSystem, item, options?.SpeedLimit ?? 0);
        _stream = stream;
        try { stream.Begin(); return stream; }
        catch { stream.Dispose(); throw; }
    }

    /// <summary>Uploads what the stream gives until its end. The stream stays open.</summary>
    /// <remarks>Of the options, only <see cref="TransferOptions.SpeedLimit"/> and <see cref="OverwriteMode.Append"/> count.</remarks>
    public void PutFile(Stream stream, string remoteFilePath, TransferOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentException.ThrowIfNullOrEmpty(remoteFilePath);
        _ = (options ?? new()).ToCopyOptions(upload: true);
        Run($"PutFile {remoteFilePath}", async (core, ct) =>
        {
            var path = Resolve(core, remoteFilePath);
            // Some protocols announce the size first.
            await using var copy = stream.CanSeek ? null : new FileStream(Path.Combine(Path.GetTempPath(), "ssftp-" + Guid.NewGuid().ToString("N")), FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 1 << 17, FileOptions.Asynchronous | FileOptions.DeleteOnClose);
            if (copy != null)
            {
                await stream.CopyToAsync(new SignedStream(copy, Sign), ct).ConfigureAwait(false);
                copy.Position = 0;
            }
            var source = copy ?? stream;
            var length = source.Length - source.Position;
            var offset = options?.OverwriteMode == OverwriteMode.Append ? (await core.FileSystem.StatAsync(path, ct).ConfigureAwait(false))?.Size ?? 0 : 0;
            var control = new TransferControl { SpeedLimit = (options?.SpeedLimit ?? 0) * 1024L };
            var done = 0L;
            try
            {
                await core.FileSystem.UploadAsync(new SignedStream(source, bytes =>
                {
                    Sign();
                    control.Account(bytes, ct);
                    done += bytes;
                }), path, offset, length, ct).ConfigureAwait(false);
            }
            catch (IOException e) { _xml?.Write("upload", e.Message, ("destination", path)); throw; }
            var transfer = new TransferEventArgs(remoteFilePath, path, ProgressSide.Local) { Length = done };
            _xml?.Write("upload", null, ("destination", path), ("size", done));
            if (FileTransferred is { } transferred) Call(() => transferred(this, transfer));
        });
    }

    // Fingerprints

    /// <summary>Asks a server for the fingerprint of its host key or certificate, without logging in.</summary>
    /// <param name="algorithm">"SHA-256"; also "MD5" for SSH, and "SHA-1" for TLS.</param>
    /// <remarks>Whoever trusts a fingerprint that comes from here trusts whoever answers.</remarks>
    public string ScanFingerprint(SessionOptions sessionOptions, string algorithm)
    {
        ArgumentNullException.ThrowIfNull(sessionOptions);
        ArgumentNullException.ThrowIfNull(algorithm);
        CheckClosed();
        var data = sessionOptions.ToAddress();
        if (!data.IsSsh && data.Ftps == TlsMode.None) throw new ArgumentException("The connection uses neither SSH nor TLS, so there is no fingerprint.", nameof(sessionOptions));
        var kind = algorithm.ToUpperInvariant().Replace("-", "");
        if (kind != "SHA256" && kind != (data.IsSsh ? "MD5" : "SHA1")) throw new ArgumentException($"There are no fingerprints with '{algorithm}' for this protocol.", nameof(algorithm));
        var result = "";
        Exclusively(() =>
        {
            CheckClosed();
            _patience = sessionOptions.Timeout;
            result = Wait(ct => data.IsSsh ? ScanHostKeyAsync(data, kind, ct) : ScanCertificateAsync(data, kind, ct));
        });
        return result;
    }

    private async Task<string> ScanHostKeyAsync(SessionData data, string kind, CancellationToken ct)
    {
        // The key comes before the login, and is turned down.
        if (data.UserName.Length == 0) data.UserName = "anonymous";
        var stranger = new Stranger();
        await using var core = new CoreSession(data, CreateConfiguration(), stranger);
        core.Log.LineAdded += _ => Sign();
        try { await core.FileSystem.ConnectAsync(ct).ConfigureAwait(false); }
        catch (FileSystemException) when (stranger.Question != null) { }
        if (stranger.Question is not { } question) throw new FileSystemException("The server did not show a host key.");
        if (kind == "SHA256") return question.Fingerprint;
        var md5 = question.Details.Replace("MD5:", "").Trim();
        return question.Fingerprint[..(question.Fingerprint.LastIndexOf(' ') + 1)] + md5;
    }

    private sealed class Stranger : IInteraction
    {
        public TrustQuestion? Question { get; private set; }
        public Task<string[]?> PromptAsync(string title, string instructions, IReadOnlyList<Prompt> prompts, CancellationToken ct) => Task.FromResult<string[]?>(null);
        public Task<TrustAnswer> ConfirmTrustAsync(TrustQuestion question, CancellationToken ct) { Question = question; return Task.FromResult(TrustAnswer.Reject); }
        public void Banner(string text) { }
    }

    private static async Task<string> ScanCertificateAsync(SessionData data, string kind, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(data.Timeout));
        try
        {
            using var client = new TcpClient();
            await client.ConnectAsync(data.HostName, data.PortNumber, limit.Token).ConfigureAwait(false);
            var stream = client.GetStream();
            if (data.Ftps != TlsMode.Implicit)
            {
                await ReplyAsync(stream, '2', limit.Token).ConfigureAwait(false);
                await stream.WriteAsync("AUTH TLS\r\n"u8.ToArray(), limit.Token).ConfigureAwait(false);
                await ReplyAsync(stream, '2', limit.Token).ConfigureAwait(false);
            }
            X509Certificate? certificate = null;
            // Nothing is sent over this connection, so it does not matter who is at the other end.
            await using var tls = new SslStream(stream, false, (_, shown, _, _) => { certificate = shown == null ? null : X509CertificateLoader.LoadCertificate(shown.GetRawCertData()); return true; });
            await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = data.HostName }, limit.Token).ConfigureAwait(false);
            if (certificate == null) throw new FileSystemException("The server did not show a certificate.");
            var bytes = certificate.GetRawCertData();
            return string.Join(':', (kind == "SHA1" ? SHA1.HashData(bytes) : SHA256.HashData(bytes)).Select(b => b.ToString("x2")));
        }
        catch (Exception e) when (e is SocketException or System.Security.Authentication.AuthenticationException || (e is OperationCanceledException && !ct.IsCancellationRequested))
        {
            throw new FileSystemException($"Cannot connect to {data.HostName}:{data.PortNumber}. {(e is OperationCanceledException ? "The server did not respond in time." : e.Message)}", e);
        }
    }

    /// <summary>Reads an answer of an FTP server, up to the line that has a space after its number.</summary>
    private static async Task ReplyAsync(Stream stream, char expected, CancellationToken ct)
    {
        var line = new StringBuilder();
        var one = new byte[1];
        for (var length = 0; length < 65536; length++)
        {
            if (await stream.ReadAsync(one, ct).ConfigureAwait(false) == 0) break;
            if (one[0] != '\n') { line.Append((char)one[0]); continue; }
            var text = line.ToString().TrimEnd('\r');
            line.Clear();
            if (text.Length < 4 || text[3] != ' ' || !text.AsSpan(0, 3).ContainsAnyInRange('0', '9')) continue;
            if (text[0] == expected) return;
            throw new FileSystemException($"The server does not offer TLS: {text}");
        }
        throw new FileSystemException("The server closed the connection.");
    }
}
