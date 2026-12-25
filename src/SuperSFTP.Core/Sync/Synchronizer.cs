using SuperSFTP.Core.Files;
using SuperSFTP.Core.FileSystems;
using SuperSFTP.Core.Transfer;

namespace SuperSFTP.Core.Sync;

/// <summary>Which side is changed.</summary>
public enum SyncDirection { Remote, Local, Both }
public enum SyncMode { Files, Mirror, Timestamps }
public enum SyncAction { None, UploadNew, DownloadNew, UploadUpdate, DownloadUpdate, DeleteRemote, DeleteLocal }

public sealed record SyncOptions
{
    public SyncDirection Direction { get; init; }
    public SyncMode Mode { get; init; }
    public bool Delete { get; init; }
    public bool ExistingOnly { get; init; }
    public bool ByTime { get; init; } = true;
    public bool BySize { get; init; }
    public bool ByChecksum { get; init; }
    public bool Recurse { get; init; } = true;
    /// <summary>Limits the comparison to these names at the top level.</summary>
    public IReadOnlySet<string>? OnlyNames { get; init; }
}

public sealed class SyncItem
{
    public FileItem? Local { get; init; }
    public FileItem? Remote { get; init; }
    public required string LocalDirectory { get; init; }
    public required string RemoteDirectory { get; init; }
    public SyncAction Action { get; set; }
    public bool Checked { get; set; } = true;
    public bool IsDirectory => (Local ?? Remote)!.IsDirectory;
    public string Name => (Local ?? Remote)!.Name;
    public bool IsUpload => Action is SyncAction.UploadNew or SyncAction.UploadUpdate;
    public bool IsDownload => Action is SyncAction.DownloadNew or SyncAction.DownloadUpdate;
    public bool IsDelete => Action is SyncAction.DeleteLocal or SyncAction.DeleteRemote;
    public long Size => IsDirectory ? 0 : Action switch { SyncAction.UploadNew or SyncAction.UploadUpdate => Local!.Size, SyncAction.DownloadNew or SyncAction.DownloadUpdate => Remote!.Size, _ => 0 };

    /// <summary>Turns the action around: upload becomes download, or deletion where the other side has nothing.</summary>
    public void Reverse() => Action = Action switch
    {
        SyncAction.UploadNew => SyncAction.DeleteLocal, SyncAction.DeleteLocal => SyncAction.UploadNew,
        SyncAction.DownloadNew => SyncAction.DeleteRemote, SyncAction.DeleteRemote => SyncAction.DownloadNew,
        SyncAction.UploadUpdate => SyncAction.DownloadUpdate, SyncAction.DownloadUpdate => SyncAction.UploadUpdate, _ => Action,
    };
}

/// <summary>Compares a local with a remote folder and applies the differences. "Local" may be any file system.</summary>
public sealed class Synchronizer(IFileSystem local, IFileSystem remote, SyncOptions options, CopyOptions copy)
{
    public event Action<string>? Comparing;

    public async Task<List<SyncItem>> CompareAsync(string localDirectory, string remoteDirectory, CancellationToken ct = default)
    {
        var result = new List<SyncItem>();
        var localMask = new FileMask(copy.FileMask, localDirectory);
        var remoteMask = new FileMask(copy.FileMask, remoteDirectory);
        await CompareAsync(localDirectory, remoteDirectory, localMask, remoteMask, true, result, ct).ConfigureAwait(false);
        return result;
    }

    private bool Include(FileItem item, FileMask mask) => !(copy.ExcludeHidden && item.Hidden) && !(item.IsLink && item.IsDirectory) && item.Kind != FileKind.Special
        && !item.Name.EndsWith(".filepart", StringComparison.Ordinal) && mask.Matches(item);

    private async Task CompareAsync(string localDirectory, string remoteDirectory, FileMask localMask, FileMask remoteMask, bool top, List<SyncItem> result, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        Comparing?.Invoke(remoteDirectory);
        var leftItems = (await local.ListAsync(localDirectory, ct).ConfigureAwait(false)).Where(i => Include(i, localMask));
        var rightItems = (await remote.ListAsync(remoteDirectory, ct).ConfigureAwait(false)).Where(i => Include(i, remoteMask));
        if (top && options.OnlyNames is { } only) { leftItems = leftItems.Where(i => only.Contains(i.Name)); rightItems = rightItems.Where(i => only.Contains(i.Name)); }
        var right = new Dictionary<string, FileItem>(StringComparer.OrdinalIgnoreCase);
        var extra = new List<FileItem>();
        // Windows cannot hold two names that differ in case only; report the second as remote-only.
        foreach (var r in rightItems) if (!right.TryAdd(local.IsLocal ? LocalFileSystem.ToValidName(r.Name) : r.Name, r)) extra.Add(r);

        void Add(SyncItem item, bool check = true) { item.Checked = check; if (item.Action != SyncAction.None) result.Add(item); }
        SyncItem Make(FileItem? l, FileItem? r, SyncAction action) => new() { Local = l, Remote = r, LocalDirectory = localDirectory, RemoteDirectory = remoteDirectory, Action = action };

        foreach (var l in leftItems.OrderBy(i => i.Name, StringComparer.OrdinalIgnoreCase))
        {
            if (right.Remove(l.Name, out var r))
            {
                if (l.IsDirectory != r.IsDirectory) continue; // a file against a folder: nothing safe to do
                if (l.IsDirectory) { if (options.Recurse) await CompareAsync(l.FullPath, r.FullPath, localMask, remoteMask, false, result, ct).ConfigureAwait(false); continue; }
                Add(Make(l, r, await CompareFilesAsync(l, r, ct).ConfigureAwait(false)));
            }
            else if (options.Mode != SyncMode.Timestamps)
            {
                if (options.Direction == SyncDirection.Local) Add(Make(l, null, SyncAction.DeleteLocal), options.Delete);
                else Add(Make(l, null, SyncAction.UploadNew), !options.ExistingOnly);
            }
        }
        if (options.Mode == SyncMode.Timestamps) return;
        foreach (var r in right.Values.Concat(extra).OrderBy(i => i.Name, StringComparer.OrdinalIgnoreCase))
        {
            if (options.Direction == SyncDirection.Remote) Add(Make(null, r, SyncAction.DeleteRemote), options.Delete);
            else Add(Make(null, r, SyncAction.DownloadNew), !options.ExistingOnly);
        }
    }

    private async Task<SyncAction> CompareFilesAsync(FileItem l, FileItem r, CancellationToken ct)
    {
        var sameSize = l.Size == r.Size;
        var time = options.ByTime && (options.Mode != SyncMode.Timestamps || !options.BySize || sameSize) ? TransferEngine.CompareTime(l, r) : 0;
        var up = options.Direction != SyncDirection.Local;
        var down = options.Direction != SyncDirection.Remote;
        if (time != 0)
        {
            if (options.Direction == SyncDirection.Both) return time > 0 ? SyncAction.UploadUpdate : SyncAction.DownloadUpdate;
            // Plain synchronization only replaces older files; mirroring and timestamps also go backwards.
            var forward = up ? time > 0 : time < 0;
            return forward || options.Mode != SyncMode.Files ? up ? SyncAction.UploadUpdate : SyncAction.DownloadUpdate : SyncAction.None;
        }
        if (options.Mode == SyncMode.Timestamps || options.Direction == SyncDirection.Both) return SyncAction.None;
        var differs = options.BySize && !sameSize;
        if (!differs && options.ByChecksum) differs = !sameSize || !await SameChecksumAsync(l, r, ct).ConfigureAwait(false);
        return !differs ? SyncAction.None : down ? SyncAction.DownloadUpdate : SyncAction.UploadUpdate;
    }

    private async Task<bool> SameChecksumAsync(FileItem l, FileItem r, CancellationToken ct)
    {
        foreach (var algorithm in (string[])["sha-256", "sha-1", "md5"])
        {
            try { return await local.ChecksumAsync(l.FullPath, algorithm, ct).ConfigureAwait(false) == await remote.ChecksumAsync(r.FullPath, algorithm, ct).ConfigureAwait(false); }
            catch (FileSystemException) when (algorithm != "md5") { }
        }
        return false;
    }

    /// <summary>Applies the checked items. Deletions of a folder's content are covered by deleting the folder.</summary>
    public async Task ApplyAsync(IReadOnlyList<SyncItem> items, ITransferInteraction interaction, Func<IFileSystem, IFileSystem, string, CopyOptions, TransferEngine> createEngine,
        string? recycleBin, bool localRecycle, TransferProgress total, CancellationToken ct = default, Action<SyncItem>? done = null)
    {
        var work = items.Where(i => i.Checked && i.Action != SyncAction.None).ToList();
        total.FilesTotal = work.Count;
        foreach (var item in work)
        {
            ct.ThrowIfCancellationRequested();
            total.CurrentFile = item.Name;
            total.Source = item.IsDownload ? item.RemoteDirectory : item.LocalDirectory;
            total.Target = item.IsDownload ? item.LocalDirectory : item.RemoteDirectory;
            if (item.IsDelete)
            {
                var (fs, file) = item.Action == SyncAction.DeleteLocal ? (local, item.Local!) : (remote, item.Remote!);
                await FileOperations.DeleteAsync(fs, [file], recycleBin, localRecycle, interaction, new TransferProgress(), ct).ConfigureAwait(false);
            }
            else if (options.Mode == SyncMode.Timestamps)
            {
                var (source, fs, path) = item.IsUpload ? (item.Local!, remote, item.Remote!.FullPath) : (item.Remote!, local, item.Local!.FullPath);
                await fs.SetAttributesAsync(path, new() { Modified = source.Modified }, ct).ConfigureAwait(false);
            }
            else
            {
                var (from, to, source, target) = item.IsUpload ? (local, remote, item.Local!, item.RemoteDirectory) : (remote, local, item.Remote!, item.LocalDirectory);
                // Without preserved times the next comparison would see every file as changed.
                var fileOptions = copy with { FileMask = "", NameMask = "*.*", NewerOnly = false, PreserveTime = options.ByTime || copy.PreserveTime, CalculateSize = false };
                var engine = createEngine(from, to, item.IsUpload ? item.LocalDirectory : item.RemoteDirectory, item.IsDirectory ? fileOptions with { FileMask = copy.FileMask } : fileOptions);
                await engine.RunAsync([source], target, ct).ConfigureAwait(false);
                total.CountSkipped(engine.Progress.DoneBytes);
                if (engine.Errors.Count > 0) { total.FilesSkipped++; continue; }
            }
            total.FilesDone++;
            done?.Invoke(item);
        }
    }
}

/// <summary>Marks what differs between two already loaded listings, for "Compare Directories".</summary>
public static class DirectoryComparer
{
    public static (List<string> Left, List<string> Right) Compare(IEnumerable<FileItem> left, IEnumerable<FileItem> right, bool byTime, bool bySize)
    {
        var l = left.Where(i => !i.IsDirectory && !i.IsParent).DistinctBy(i => i.Name, StringComparer.OrdinalIgnoreCase).ToDictionary(i => i.Name, StringComparer.OrdinalIgnoreCase);
        var r = right.Where(i => !i.IsDirectory && !i.IsParent).DistinctBy(i => i.Name, StringComparer.OrdinalIgnoreCase).ToDictionary(i => i.Name, StringComparer.OrdinalIgnoreCase);
        List<string> Select(Dictionary<string, FileItem> a, Dictionary<string, FileItem> b) =>
            [.. a.Values.Where(i => !b.TryGetValue(i.Name, out var other) || (byTime && TransferEngine.CompareTime(i, other) > 0) || (bySize && i.Size != other.Size)).Select(i => i.Name)];
        return (Select(l, r), Select(r, l));
    }
}
