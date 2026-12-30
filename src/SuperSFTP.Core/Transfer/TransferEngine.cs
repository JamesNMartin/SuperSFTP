using System.Collections.Concurrent;
using System.Runtime.ExceptionServices;
using SuperSFTP.Core.Config;
using SuperSFTP.Core.Files;
using SuperSFTP.Core.FileSystems;

namespace SuperSFTP.Core.Transfer;

public enum OverwriteAnswer { Yes, No, YesToAll, NoToAll, NewerOnly, Resume, Append, Rename, Cancel }
public enum ErrorAnswer { Retry, Skip, SkipAll, Abort }
public sealed record OverwriteQuestion(FileItem Source, FileItem Target, bool CanResume, bool CanAppend);
public sealed record OverwriteReply(OverwriteAnswer Answer, string? NewName = null);

public interface ITransferInteraction
{
    Task<OverwriteReply> AskOverwriteAsync(OverwriteQuestion question, CancellationToken ct);
    Task<bool> AskResumeAsync(FileItem source, FileItem partial, CancellationToken ct);
    Task<ErrorAnswer> AskErrorAsync(string message, CancellationToken ct);
}

public sealed record TransferredFile(string Source, string Target, long Size, bool IsDirectory, string? Error = null)
{
    /// <summary>What was set on the target after the transfer.</summary>
    public DateTime? Modified { get; init; }
    public Permissions? Permissions { get; init; }
    public bool SourceRemoved { get; init; }
}

/// <summary>What a stopped transfer had settled, so another engine can go on where it was.</summary>
/// <param name="Handled">Source paths that were transferred or skipped.</param>
/// <param name="Started">Source paths whose content was on its way.</param>
public sealed record TransferCheckpoint(IReadOnlySet<string> Handled, IReadOnlyDictionary<string, StartedFile> Started, bool Confirm, OverwriteAnswer? OverwriteAll, bool SkipAllErrors);
public sealed record StartedFile(string Name, bool Partial, bool Append, long AppendAt);

/// <summary>
/// Copies or moves files between two file systems of any kind. Folders are walked on the main connection. Files go
/// there too, and at the same time to spare connections when <see cref="OpenExtra"/> provides any.
/// </summary>
public sealed class TransferEngine
{
    private const string PartialSuffix = ".filepart";
    /// <summary>Below this, opening more connections for one file costs more than it brings.</summary>
    internal static long SplitThreshold { get; set; } = 32L << 20;

    /// <summary>A connection that one file at a time uses.</summary>
    private sealed record Lane(IFileSystem From, IFileSystem To, IFileSystem? Extra = null);

    private readonly IFileSystem _from, _to;
    private readonly Lane _main;
    private readonly Stack<Lane> _free = new();
    private readonly List<Task> _files = [];
    private Task? _opening;
    private bool _noMoreLanes;
    private readonly SemaphoreSlim _asking = new(1);
    private readonly ConcurrentDictionary<string, bool> _handled = [];
    private readonly ConcurrentDictionary<string, StartedFile> _started = [];
    private readonly CopyOptions _options;
    private readonly ITransferInteraction _interaction;
    private readonly FileMask _mask;
    private bool _confirm;
    private OverwriteAnswer? _overwriteAll;
    private bool _skipAllErrors;

    public TransferProgress Progress { get; } = new();
    /// <summary>Several engines of one operation can share it.</summary>
    public TransferControl Control { get; init; } = new();
    public bool Move { get; init; }
    public bool DeleteWithoutRecycling { get; init; }
    /// <summary>Remote folder that receives replaced files, when the site asks for it.</summary>
    public string? OverwriteRecycleBin { get; init; }
    public bool Append { get; init; }
    public bool ForceResume { get; init; }
    public bool FollowDirectoryLinks { get; init; }
    public bool RemoteCrLf { get; init; }
    public bool AutoReconnect { get; init; } = true;
    public TimeSpan ReconnectDelay { get; init; } = TimeSpan.FromSeconds(5);
    /// <summary>Zero retries forever.</summary>
    public TimeSpan ReconnectFor { get; init; } = TimeSpan.FromSeconds(120);
    /// <summary>Opens another connection to the server, or returns null when none is allowed now. Its owner gets it back through <see cref="CloseExtra"/>.</summary>
    public Func<CancellationToken, Task<IFileSystem?>>? OpenExtra { get; init; }
    public Func<IFileSystem, Task>? CloseExtra { get; init; }
    /// <summary>Whether somebody else waits for the extra connections. They are then given back after the current files.</summary>
    public Func<bool>? ExtraWanted { get; init; }
    /// <summary>Goes on with a transfer that another engine began with the same items and target.</summary>
    public TransferCheckpoint? Continue
    {
        get;
        init
        {
            field = value;
            if (value == null) return;
            (_confirm, _overwriteAll, _skipAllErrors) = (value.Confirm, value.OverwriteAll, value.SkipAllErrors);
        }
    }
    public TransferCheckpoint Checkpoint() => new(_handled.Keys.Concat(Continue?.Handled ?? new HashSet<string>()).ToHashSet(),
        _started.Concat(Continue?.Started.Where(s => !_handled.ContainsKey(s.Key) && !_started.ContainsKey(s.Key)) ?? []).ToDictionary(), _confirm, _overwriteAll, _skipAllErrors);

    public string TemporaryDirectory { get; init; } = Path.GetTempPath();
    public event Action<TransferredFile>? FileTransferred;
    public event Action<string>? Message;
    public List<string> Errors { get; } = [];

    public TransferEngine(IFileSystem from, IFileSystem to, string sourceRoot, CopyOptions options, ITransferInteraction interaction, bool confirmOverwrite = true)
    {
        (_from, _to, _options, _interaction, _confirm) = (from, to, options, interaction, confirmOverwrite);
        _main = new Lane(from, to);
        _mask = new FileMask(options.FileMask, sourceRoot);
        Control.SpeedLimit = options.SpeedLimit * 1024L;
        Progress.Operation = from.IsLocal == to.IsLocal ? "Copying" : to.IsLocal ? "Downloading" : "Uploading";
    }

    private bool CanRecurse(FileItem item) => item.IsDirectory && (!item.IsLink || FollowDirectoryLinks);

    /// <summary>Whether masks and filters let the item through.</summary>
    public bool IsIncluded(FileItem item) => !(item.IsLink && item.IsDirectory && !FollowDirectoryLinks) && !(_options.ExcludeHidden && item.Hidden) && _mask.Matches(item);

    public async Task RunAsync(IReadOnlyList<FileItem> items, string targetDirectory, CancellationToken ct = default)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _stop = stop;
        try { await WalkAsync(items, targetDirectory, stop.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (_failure != null) { ExceptionDispatchInfo.Throw(_failure); }
        finally
        {
            // Whatever ended the walk ends the files that are still on their way.
            if (_files.Exists(f => !f.IsCompleted) || _opening is { IsCompleted: false }) await stop.CancelAsync().ConfigureAwait(false);
            await Task.WhenAll(_files.Append(_opening ?? Task.CompletedTask)).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            while (_free.TryPop(out var lane)) if (CloseExtra != null) await CloseExtra(lane.Extra!).ConfigureAwait(false);
        }
    }

    private CancellationTokenSource? _stop;
    private Exception? _failure;

    /// <summary>Opens a spare connection while the main one works, so that nothing waits for it.</summary>
    private void PrepareLane(CancellationToken ct)
    {
        if (OpenExtra == null || _noMoreLanes || _opening is { IsCompleted: false }) return;
        lock (_free) if (_free.Count > 0) return;
        _opening = Task.Run(async () =>
        {
            if (await OpenLaneAsync(ct).ConfigureAwait(false) is { } lane) lock (_free) _free.Push(lane);
        }, ct);
    }

    private async Task<Lane?> OpenLaneAsync(CancellationToken ct)
    {
        try
        {
            if (await OpenExtra!(ct).ConfigureAwait(false) is not { } extra) return null;
            return _from.IsLocal ? new Lane(_from, extra, extra) : new Lane(extra, _to, extra);
        }
        catch (Exception e) when (e is IOException && !ct.IsCancellationRequested)
        {
            // Servers limit connections. The transfer goes on with those it has.
            _noMoreLanes = true;
            Message?.Invoke($"No more connections: {e.Message}");
            return null;
        }
    }

    /// <summary>Copies the items, files at the same time as far as there are connections.</summary>
    private async Task CopyItemsAsync(IEnumerable<FileItem> items, string targetDirectory, Dictionary<string, FileItem> existing, bool isRoot, CancellationToken ct)
    {
        var batch = new List<Task>();
        foreach (var item in items)
        {
            ct.ThrowIfCancellationRequested();
            Lane? lane = null;
            if (OpenExtra != null && !item.IsDirectory && Progress.FilesTotal != 1)
            {
                PrepareLane(ct);
                lock (_free) _free.TryPop(out lane);
            }
            if (lane == null) { await CopyItemAsync(_main, item, targetDirectory, existing, isRoot, ct).ConfigureAwait(false); continue; }
            var task = Task.Run(async () =>
            {
                try { await CopyItemAsync(lane, item, targetDirectory, existing, isRoot, ct).ConfigureAwait(false); }
                catch (Exception e)
                {
                    if (!ct.IsCancellationRequested) Interlocked.CompareExchange(ref _failure, e, null);
                    await _stop!.CancelAsync().ConfigureAwait(false);
                    throw;
                }
                finally
                {
                    if (ExtraWanted?.Invoke() == true && CloseExtra != null) await CloseExtra(lane.Extra!).ConfigureAwait(false);
                    else lock (_free) _free.Push(lane);
                }
            }, CancellationToken.None);
            batch.Add(task);
            _files.RemoveAll(f => f.IsCompletedSuccessfully);
            _files.Add(task);
        }
        await Task.WhenAll(batch).ConfigureAwait(false);
    }

    private async Task WalkAsync(IReadOnlyList<FileItem> items, string targetDirectory, CancellationToken ct)
    {
        Progress.Target = targetDirectory;
        var single = items.Count == 1 && !items[0].IsDirectory;
        if (_options.CalculateSize && !(single && items[0].Size == 0))
        {
            foreach (var item in items) await MeasureAsync(item, ct).ConfigureAwait(false);
            Progress.TotalKnown = true;
        }
        var existing = await ListTargetAsync(targetDirectory, ct).ConfigureAwait(false);
        if (existing == null) { await CreateTargetAsync(targetDirectory, ct).ConfigureAwait(false); existing = []; }
        await CopyItemsAsync(items, targetDirectory, existing, isRoot: true, ct).ConfigureAwait(false);
    }

    private async Task CreateTargetAsync(string directory, CancellationToken ct)
    {
        if (_to.GetParent(directory) is { Length: > 0 } parent && await RetryAsync(_main, () => _to.StatAsync(parent, ct), ct).ConfigureAwait(false) == null) await CreateTargetAsync(parent, ct).ConfigureAwait(false);
        await RetryAsync(_main, async () => { await _to.CreateDirectoryAsync(directory, ct).ConfigureAwait(false); return true; }, ct).ConfigureAwait(false);
    }

    private async Task MeasureAsync(FileItem item, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!IsIncluded(item)) return;
        if (!item.IsDirectory) { Progress.TotalBytes += item.Size; Progress.FilesTotal++; return; }
        if (!CanRecurse(item)) return;
        Progress.CurrentFile = item.Name;
        try { foreach (var child in await RetryAsync(_main, () => _from.ListAsync(item.FullPath, ct), ct).ConfigureAwait(false)) await MeasureAsync(child, ct).ConfigureAwait(false); }
        catch (Exception e) when (e is IOException and not ConnectionLostException or UnauthorizedAccessException) { } // reported when the folder is copied
    }

    private async Task<Dictionary<string, FileItem>?> ListTargetAsync(string directory, CancellationToken ct)
    {
        try
        {
            var items = await RetryAsync(_main, () => _to.ListAsync(directory, ct), ct).ConfigureAwait(false);
            var map = new Dictionary<string, FileItem>(_to.IsLocal ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
            foreach (var item in items) map[item.Name] = item;
            return map;
        }
        catch (RemoteFileNotFoundException) { return null; }
    }

    /// <summary>Retries after reconnecting when a connection breaks.</summary>
    private async Task<T> RetryAsync<T>(Lane lane, Func<Task<T>> action, CancellationToken ct)
    {
        var deadline = DateTime.UtcNow + ReconnectFor;
        while (true)
        {
            try { return await action().ConfigureAwait(false); }
            catch (ConnectionLostException e) when (AutoReconnect && (ReconnectFor == TimeSpan.Zero || DateTime.UtcNow < deadline))
            {
                Message?.Invoke($"{e.Message} Reconnecting ...");
                await ReconnectAsync(lane, deadline, ct).ConfigureAwait(false);
            }
        }
    }

    private async Task ReconnectAsync(Lane lane, DateTime deadline, CancellationToken ct)
    {
        while (true)
        {
            await Task.Delay(ReconnectDelay, ct).ConfigureAwait(false);
            try
            {
                foreach (var fs in (IFileSystem[])[lane.From, lane.To]) if (!fs.IsLocal) await fs.ConnectAsync(ct).ConfigureAwait(false);
                Message?.Invoke("Reconnected.");
                return;
            }
            catch (ConnectionLostException) when (ReconnectFor == TimeSpan.Zero || DateTime.UtcNow < deadline) { }
        }
    }

    private string TargetName(FileItem item, bool isRoot)
    {
        var name = item.Name;
        if (_from.IsLocal && !_to.IsLocal && _options.ReplaceInvalidCharacters) name = LocalFileSystem.FromValidName(name);
        if (isRoot) name = NameMask.Apply(name, _options.NameMask);
        name = _options.NameCase switch
        {
            NameCase.Upper => name.ToUpperInvariant(), NameCase.Lower => name.ToLowerInvariant(),
            NameCase.FirstUpper when name.Length > 0 => char.ToUpperInvariant(name[0]) + name[1..].ToLowerInvariant(), _ => name,
        };
        // Server names are untrusted: whatever they contain must stay a plain name inside the target folder.
        if (_to.IsLocal && (_options.ReplaceInvalidCharacters || name.IndexOfAny(['/', '\\', ':']) >= 0)) name = LocalFileSystem.ToValidName(name);
        // Windows leaves dots and spaces at the end out, so ".. " would be the folder above.
        if (name is "" or "." or ".." || (_to.IsLocal && name.Trim('.', ' ').Length == 0) || (!_to.IsLocal && name.Contains('/'))) throw new FileSystemException(L.F($"'{item.Name}' is not a valid target name."));
        return name;
    }

    private async Task CopyItemAsync(Lane lane, FileItem item, string targetDirectory, Dictionary<string, FileItem> existing, bool isRoot, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!IsIncluded(item)) return;
        if (!item.IsDirectory && Continue?.Handled.Contains(item.FullPath) == true)
        {
            // A moved source is gone, so one that is still here was skipped.
            Progress.CountSkipped(item.Size);
            if (Move) Progress.AddSkipped(); else Progress.AddDone();
            return;
        }
        while (true)
        {
            var counter = item.IsDirectory ? null : Progress.BeginFile(item.Name, item.Size);
            try
            {
                if (item.IsDirectory) { if (CanRecurse(item)) await CopyDirectoryAsync(item, targetDirectory, existing, isRoot, ct).ConfigureAwait(false); }
                else await CopyFileAsync(lane, counter!, item, targetDirectory, existing, isRoot, ct).ConfigureAwait(false);
                return;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException && !ct.IsCancellationRequested)
            {
                counter?.Rewind();
                await _asking.WaitAsync(ct).ConfigureAwait(false);
                ErrorAnswer answer;
                try
                {
                    answer = _skipAllErrors ? ErrorAnswer.Skip : await _interaction.AskErrorAsync(L.F($"{L.T(Progress.Operation)} '{item.Name}' failed.\n{e.Message}"), ct).ConfigureAwait(false);
                    if (answer == ErrorAnswer.SkipAll) _skipAllErrors = true;
                }
                finally { _asking.Release(); }
                if (answer == ErrorAnswer.Retry) continue;
                lock (Errors) Errors.Add($"{item.FullPath}: {e.Message}");
                FileTransferred?.Invoke(new(item.FullPath, targetDirectory, item.Size, item.IsDirectory, e.Message));
                if (answer == ErrorAnswer.Abort) throw new OperationCanceledException("The operation was aborted.", e);
                Progress.AddSkipped();
                if (!item.IsDirectory) Settle(item);
                return;
            }
        }
    }

    private async Task CopyDirectoryAsync(FileItem item, string targetDirectory, Dictionary<string, FileItem> existing, bool isRoot, CancellationToken ct)
    {
        var name = TargetName(item, isRoot);
        var target = _to.Combine(targetDirectory, name);
        Progress.Source = item.FullPath;
        var children = await RetryAsync(_main, () => _from.ListAsync(item.FullPath, ct), ct).ConfigureAwait(false);
        if (_options.ExcludeEmptyDirectories && !children.Any(IsIncluded)) return;
        Dictionary<string, FileItem>? inside = null;
        if (existing.TryGetValue(name, out var found))
        {
            if (!found.IsDirectory) throw new FileSystemException(L.F($"Cannot create folder '{target}': a file with that name exists."));
            inside = await ListTargetAsync(target, ct).ConfigureAwait(false);
        }
        if (inside == null)
        {
            await RetryAsync(_main, async () => { await _to.CreateDirectoryAsync(target, ct).ConfigureAwait(false); return true; }, ct).ConfigureAwait(false);
            existing[name] = item with { FullPath = target, Name = name };
            inside = new(_to.IsLocal ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        }
        var skipped = Progress.FilesSkipped;
        await CopyItemsAsync(children, target, inside, isRoot: false, ct).ConfigureAwait(false);
        Progress.Source = item.FullPath;

        await ApplyAttributesAsync(_to, item, target, directory: true, ct).ConfigureAwait(false);
        FileTransferred?.Invoke(new(item.FullPath, target, 0, true));
        // Skipped or filtered files are still there, so the folder must stay.
        if (Move && skipped == Progress.FilesSkipped && children.All(IsIncluded)) await _from.DeleteAsync(item, ct).ConfigureAwait(false);
    }

    private async Task CopyFileAsync(Lane lane, TransferProgress.FileCounter counter, FileItem item, string targetDirectory, Dictionary<string, FileItem> existing, bool isRoot, CancellationToken ct)
    {
        if (item.Kind == FileKind.Special) throw new FileSystemException("Devices, pipes and sockets cannot be transferred.");
        var name = TargetName(item, isRoot);
        Progress.Source = _from.GetParent(item.FullPath) ?? "";
        Progress.Target = targetDirectory;
        long offset = 0;
        var append = Append;
        FileItem? target;
        lock (existing) target = existing.GetValueOrDefault(name);
        var started = Continue?.Started.GetValueOrDefault(item.FullPath);
        if (target is { IsDirectory: true }) throw new FileSystemException(L.F($"Cannot overwrite folder '{target.FullPath}' with a file."));
        if (_from == _to && target != null && target.FullPath == item.FullPath) throw new FileSystemException("The source and the target are the same file.");

        var text = _options.UsesText(item.Name);
        var canResume = !text && item.Size > 0 && _from.Capabilities.HasFlag(Capability.ResumeDownload) && _to.Capabilities.HasFlag(Capability.ResumeUpload);
        var partialName = name + PartialSuffix;
        var usePartial = !append && !text && _to.Capabilities.HasFlag(Capability.AtomicUpload) && !(_from.IsLocal && _to.IsLocal)
            && (_options.Resume == ResumeSupport.On || (_options.Resume == ResumeSupport.Smart && item.Size > _options.ResumeThreshold));

        if (started != null)
        {
            // The questions about this file were answered before it was interrupted.
            (name, append, usePartial) = (started.Name, started.Append, started.Partial);
            partialName = name + PartialSuffix;
        }
        else if (target != null && !append)
        {
            if (_options.NewerOnly && !IsNewer(item, target)) { Skip(item, counter); return; }
            if (ForceResume && canResume && target.Size < item.Size) { offset = target.Size; usePartial = false; }
            else if (ForceResume && canResume) { Skip(item, counter); return; }
            else if (_confirm && !(usePartial && Has(existing, partialName)))
            {
                OverwriteAnswer? answer;
                string? newName = null;
                await _asking.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    // Another file may have been answered for all meanwhile.
                    answer = _confirm ? _overwriteAll : OverwriteAnswer.Yes;
                    if (answer == null)
                    {
                    var reply = await _interaction.AskOverwriteAsync(new(item, target, canResume && target.Size < item.Size, _to.Capabilities.HasFlag(Capability.ResumeUpload) && !text), ct).ConfigureAwait(false);
                    (answer, newName) = (reply.Answer, reply.NewName);
                    if (answer is OverwriteAnswer.YesToAll) _confirm = false;
                    if (answer is OverwriteAnswer.NoToAll or OverwriteAnswer.NewerOnly) _overwriteAll = answer;
                    }
                }
                finally { _asking.Release(); }
                switch (answer)
                {
                    case OverwriteAnswer.Cancel: throw new OperationCanceledException("The operation was cancelled.");
                    case OverwriteAnswer.No or OverwriteAnswer.NoToAll: Skip(item, counter); return;
                    case OverwriteAnswer.NewerOnly when !IsNewer(item, target): Skip(item, counter); return;
                    case OverwriteAnswer.Resume: offset = target.Size; usePartial = false; break;
                    case OverwriteAnswer.Append: append = true; usePartial = false; break;
                    case OverwriteAnswer.Rename when newName != null:
                        name = newName;
                        lock (existing) target = existing.GetValueOrDefault(newName);
                        partialName = name + PartialSuffix;
                        break;
                }
            }
        }

        FileItem? partial = null;
        if (usePartial) lock (existing) partial = existing.GetValueOrDefault(partialName);
        if (started == null && partial != null && canResume && partial.Size <= item.Size && (ForceResume || !_confirm || await AskResumeAsync(item, partial, ct).ConfigureAwait(false))) offset = partial.Size;

        var finalPath = _to.Combine(targetDirectory, name);
        var path = usePartial ? _to.Combine(targetDirectory, partialName) : finalPath;
        // After a break continue from what actually arrived, or start over when that is impossible.
        async Task FindOffsetAsync()
        {
            offset = canResume && !append ? Math.Min((await lane.To.StatAsync(path, ct).ConfigureAwait(false))?.Size ?? 0, item.Size) : 0;
            counter.Rewind();
            counter.Skip(offset);
        }
        if (started != null) await FindOffsetAsync().ConfigureAwait(false);
        else counter.Skip(offset);
        var baseOffset = started?.AppendAt ?? (append && target != null ? target.Size : 0);
        _started[item.FullPath] = new(name, usePartial, append, baseOffset);

        await RetryAsync(lane, async () =>
        {
            await TransferContentAsync(lane, counter, item, path, text, offset, baseOffset, usePartial, ct).ConfigureAwait(false);
            return true;
        }, ct, FindOffsetAsync).ConfigureAwait(false);

        if (OverwriteRecycleBin != null && target != null && usePartial) await FileOperations.MoveToRecycleBinAsync(lane.To, target, OverwriteRecycleBin, ct).ConfigureAwait(false);
        if (usePartial) await lane.To.RenameAsync(path, finalPath, ct).ConfigureAwait(false);
        var set = await ApplyAttributesAsync(lane.To, item, finalPath, directory: false, ct).ConfigureAwait(false);
        lock (existing)
        {
            existing.Remove(partialName);
            existing[name] = item with { Name = name, FullPath = finalPath };
        }
        if (Move) await lane.From.DeleteAsync(item, ct).ConfigureAwait(false);
        else if (_options.ClearArchive && _from.IsLocal && (item.LocalAttributes & FileAttributes.Archive) != 0)
            await lane.From.SetAttributesAsync(item.FullPath, new() { LocalAttributes = item.LocalAttributes & ~FileAttributes.Archive }, ct).ConfigureAwait(false);
        Progress.AddDone();
        Settle(item);
        FileTransferred?.Invoke(new(item.FullPath, finalPath, item.Size, false) { Modified = set.Modified, Permissions = set.Permissions, SourceRemoved = Move });
    }

    private static bool Has(Dictionary<string, FileItem> existing, string name) { lock (existing) return existing.ContainsKey(name); }

    private void Settle(FileItem item) { _handled[item.FullPath] = true; _started.TryRemove(item.FullPath, out _); }

    private async Task<bool> AskResumeAsync(FileItem item, FileItem partial, CancellationToken ct)
    {
        await _asking.WaitAsync(ct).ConfigureAwait(false);
        try { return await _interaction.AskResumeAsync(item, partial, ct).ConfigureAwait(false); }
        finally { _asking.Release(); }
    }

    private async Task RetryAsync(Lane lane, Func<Task<bool>> action, CancellationToken ct, Func<Task> afterReconnect)
    {
        var first = true;
        await RetryAsync(lane, async () =>
        {
            if (!first) await afterReconnect().ConfigureAwait(false);
            first = false;
            return await action().ConfigureAwait(false);
        }, ct).ConfigureAwait(false);
    }

    private void Skip(FileItem item, TransferProgress.FileCounter counter) { counter.Skip(item.Size); Progress.AddSkipped(); Settle(item); }

    /// <summary>Compares at the coarser precision of the two, so listings without seconds do not look newer.</summary>
    internal static int CompareTime(FileItem a, FileItem b)
    {
        if (a.Modified is not { } x || b.Modified is not { } y) return 0;
        var precision = Math.Max(Math.Max(a.ModifiedPrecision.Ticks, b.ModifiedPrecision.Ticks), TimeSpan.TicksPerSecond);
        var (p, q) = (x.Ticks / precision, y.Ticks / precision);
        // FAT and some servers store even seconds only.
        return precision == TimeSpan.TicksPerSecond && Math.Abs(p - q) <= 1 ? 0 : p.CompareTo(q);
    }

    private static bool IsNewer(FileItem source, FileItem target) => CompareTime(source, target) > 0;

    private async Task TransferContentAsync(Lane lane, TransferProgress.FileCounter counter, FileItem item, string path, bool text, long offset, long append, bool partial, CancellationToken ct)
    {
        MeteredStream Meter(Stream s) => new(s, Control, counter.Add, ct);
        if (_to.IsLocal && !text)
        {
            if (partial && offset == 0 && item.Size >= SplitThreshold && OpenExtra != null && lane.From is IRangeSource && await DownloadInPartsAsync(lane, item, path, Meter, ct).ConfigureAwait(false)) return;
            var isNew = !File.Exists(path);
            try
            {
                await using var file = new FileStream(path, offset > 0 || append > 0 ? FileMode.Open : FileMode.Create, FileAccess.Write, FileShare.Read, 1 << 17, FileOptions.Asynchronous);
                file.Position = Math.Max(offset, append);
                await lane.From.DownloadAsync(item.FullPath, Meter(file), offset, ct).ConfigureAwait(false);
            }
            // A file that cannot be read, such as for lack of permissions, must not leave an empty one behind.
            catch when (isNew && new FileInfo(path) is { Exists: true, Length: 0 }) { File.Delete(path); throw; }
            return;
        }
        if (_from.IsLocal && !text)
        {
            await using var file = OpenSource(item.FullPath);
            file.Position = offset;
            await lane.To.UploadAsync(Meter(file), path, Math.Max(offset, append), file.Length - offset, ct).ConfigureAwait(false);
            return;
        }

        // Text conversion changes the length, and one FTP connection cannot read and write at once: go through a file.
        Directory.CreateDirectory(TemporaryDirectory);
        var tempPath = Path.Combine(TemporaryDirectory, "ssftp-" + Guid.NewGuid().ToString("N"));
        await using var temp = new FileStream(tempPath, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 1 << 17, FileOptions.Asynchronous | FileOptions.DeleteOnClose);
        if (_from.IsLocal)
        {
            await using var source = OpenSource(item.FullPath);
            await source.CopyToAsync(temp, ct).ConfigureAwait(false);
        }
        else await lane.From.DownloadAsync(item.FullPath, Meter(temp), offset, ct).ConfigureAwait(false);
        temp.Position = 0;
        FileStream content = temp;
        try
        {
            if (text)
            {
                content = new FileStream(tempPath + "t", FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 1 << 17, FileOptions.Asynchronous | FileOptions.DeleteOnClose);
                await TextConversion.ConvertAsync(temp, content, _to.IsLocal || RemoteCrLf, _options.RemoveBom && !_to.IsLocal, _options.RemoveCtrlZ && !_to.IsLocal, ct).ConfigureAwait(false);
                content.Position = 0;
            }
            var destination = Math.Max(offset, append);
            await lane.To.UploadAsync(_from.IsLocal ? Meter(content) : content, path, destination, content.Length, ct).ConfigureAwait(false);
        }
        finally { if (content != temp) await content.DisposeAsync().ConfigureAwait(false); }
    }

    /// <summary>
    /// Downloads parts of one large file at the same time. The first part goes to the partial file and the others to files
    /// of their own, which are appended at the end. So the partial file never has gaps, and can always be resumed.
    /// </summary>
    private async Task<bool> DownloadInPartsAsync(Lane lane, FileItem item, string path, Func<Stream, MeteredStream> meter, CancellationToken ct)
    {
        var lanes = new List<Lane> { lane };
        if (_opening != null) await _opening.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        while (lanes.Count < 8)
        {
            Lane? next;
            lock (_free) _free.TryPop(out next);
            if (next == null && !_noMoreLanes) next = await OpenLaneAsync(ct).ConfigureAwait(false);
            if (next == null) break;
            lanes.Add(next);
        }
        if (lanes.Count == 1) return false;
        Message?.Invoke($"Downloading '{item.Name}' over {lanes.Count} connections.");
        var size = item.Size / lanes.Count + 1;
        string PartPath(int i) => i == 0 ? path : $"{path}{i + 1}";
        long Length(int i) => Math.Clamp(item.Size - i * size, 0, size);
        FileStream Open(int i, FileMode mode) => new(PartPath(i), mode, mode == FileMode.Open ? FileAccess.Read : FileAccess.Write, FileShare.Read, 1 << 17, FileOptions.Asynchronous);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        try
        {
            var parts = lanes.Select(async (l, i) =>
            {
                try
                {
                    await using var file = Open(i, FileMode.Create);
                    await ((IRangeSource)l.From).DownloadRangeAsync(item.FullPath, meter(file), i * size, Length(i), stop.Token).ConfigureAwait(false);
                }
                catch { await stop.CancelAsync().ConfigureAwait(false); throw; }
            }).ToList();
            try { await Task.WhenAll(parts).ConfigureAwait(false); }
            catch (Exception) when (!ct.IsCancellationRequested && parts.Find(p => p.Exception?.InnerException is not (null or OperationCanceledException)) is { } broken) { ExceptionDispatchInfo.Throw(broken.Exception!.InnerException!); }
            return true;
        }
        finally
        {
            lock (_free) foreach (var l in lanes.Skip(1)) _free.Push(l);
            // Keep whatever follows without a gap, also after a failure.
            await using var whole = Open(0, FileMode.Append);
            for (var i = 1; i < lanes.Count; i++)
            {
                if (!File.Exists(PartPath(i))) continue;
                if (whole.Length == i * size) await using (var part = Open(i, FileMode.Open)) await part.CopyToAsync(whole, 1 << 20, CancellationToken.None).ConfigureAwait(false);
                File.Delete(PartPath(i));
            }
        }
    }

    private static FileStream OpenSource(string path) => new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 17, FileOptions.Asynchronous | FileOptions.SequentialScan);

    private async Task<AttributeChange> ApplyAttributesAsync(IFileSystem to, FileItem item, string path, bool directory, CancellationToken ct)
    {
        var change = new AttributeChange();
        if (item.Modified is { } time && _to.Capabilities.HasFlag(Capability.SetModified) && (directory ? _options.PreserveDirectoryTime : _options.PreserveTime)) change = change with { Modified = time };
        if (_options.PreservePermissions && _to.Capabilities.HasFlag(Capability.Permissions))
        {
            var mode = _from.IsLocal || item.Permissions == null ? Permissions.Parse(_options.Permissions) : item.Permissions.Value;
            if (directory && _options.AddExecuteToDirectories) mode = mode.WithExecuteForReadable();
            change = change with { Permissions = mode };
        }
        if (_options.PreserveReadOnly)
        {
            if (_to.IsLocal && item.Permissions is { } p && (p.Mode & 0x92) == 0) change = change with { LocalAttributes = FileAttributes.ReadOnly };
            else if (!_to.IsLocal && _from.IsLocal && (item.LocalAttributes & FileAttributes.ReadOnly) != 0 && _to.Capabilities.HasFlag(Capability.Permissions))
                change = change with { Permissions = new Permissions((change.Permissions?.Mode ?? 0x1A4) & ~0x92) };
        }
        if (change == new AttributeChange()) return change;
        try { await to.SetAttributesAsync(path, change, ct).ConfigureAwait(false); return change; }
        catch (FileSystemException) when (_options.IgnorePermissionErrors) { return new(); }
    }
}
