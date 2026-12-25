using SuperSFTP.Core.Config;
using SuperSFTP.Core.Files;
using SuperSFTP.Core.FileSystems;

namespace SuperSFTP.Core.Transfer;

/// <summary>Recursive operations within one file system.</summary>
public static class FileOperations
{
    /// <summary>Deletes files and folders. Links are removed, never followed.</summary>
    public static async Task DeleteAsync(IFileSystem fs, IReadOnlyList<FileItem> items, string? recycleBin, bool localRecycle, ITransferInteraction interaction, TransferProgress progress, CancellationToken ct = default)
    {
        progress.Operation = "Deleting";
        progress.FilesTotal = items.Count;
        var skipAll = false;
        foreach (var item in items) await Delete(item, true).ConfigureAwait(false);

        async Task Delete(FileItem item, bool root)
        {
            ct.ThrowIfCancellationRequested();
            if (item.IsParent) return;
            progress.CurrentFile = item.FullPath;
            while (true)
            {
                try
                {
                    if (root && fs.IsLocal && localRecycle) await Task.Run(() => LocalRecycle(item), ct).ConfigureAwait(false);
                    else if (root && recycleBin != null && !RemotePath.IsSameOrUnder(item.FullPath, recycleBin)) await MoveToRecycleBinAsync(fs, item, recycleBin, ct).ConfigureAwait(false);
                    else
                    {
                        if (item.Kind == FileKind.Directory) foreach (var child in await fs.ListAsync(item.FullPath, ct).ConfigureAwait(false)) await Delete(child, false).ConfigureAwait(false);
                        try { await fs.DeleteAsync(item, ct).ConfigureAwait(false); }
                        catch (RemoteFileNotFoundException) when (item.Kind == FileKind.Directory) { } // S3 folders vanish with their last object
                    }
                    if (root) progress.FilesDone++;
                    return;
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    var answer = skipAll ? ErrorAnswer.Skip : await interaction.AskErrorAsync(L.F($"Error deleting '{item.FullPath}'.\n{e.Message}"), ct).ConfigureAwait(false);
                    if (answer == ErrorAnswer.Retry) continue;
                    if (answer == ErrorAnswer.Abort) throw new OperationCanceledException("Deleting was aborted.", e);
                    skipAll |= answer == ErrorAnswer.SkipAll;
                    progress.FilesSkipped++;
                    return;
                }
            }
        }
    }

    private static void LocalRecycle(FileItem item)
    {
        const Microsoft.VisualBasic.FileIO.UIOption ui = Microsoft.VisualBasic.FileIO.UIOption.OnlyErrorDialogs;
        const Microsoft.VisualBasic.FileIO.RecycleOption recycle = Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin;
        if (item.IsDirectory && !item.IsLink) Microsoft.VisualBasic.FileIO.FileSystem.DeleteDirectory(item.FullPath, ui, recycle);
        else if (item.IsLink) { if (item.IsDirectory) Directory.Delete(item.FullPath); else File.Delete(item.FullPath); }
        else Microsoft.VisualBasic.FileIO.FileSystem.DeleteFile(item.FullPath, ui, recycle);
    }

    internal static async Task MoveToRecycleBinAsync(IFileSystem fs, FileItem item, string bin, CancellationToken ct)
    {
        if (await fs.StatAsync(bin, ct).ConfigureAwait(false) == null) await fs.CreateDirectoryAsync(bin, ct).ConfigureAwait(false);
        var dot = item.Name.LastIndexOf('.');
        var stamp = $"-{DateTime.Now:yyyyMMdd-HHmmss}";
        await fs.RenameAsync(item.FullPath, fs.Combine(bin, dot > 0 ? item.Name[..dot] + stamp + item.Name[dot..] : item.Name + stamp), ct).ConfigureAwait(false);
    }

    /// <summary>Applies attributes, computing permissions per item so folders can get extra execute bits.</summary>
    public static async Task SetAttributesAsync(IFileSystem fs, IReadOnlyList<FileItem> items, Func<FileItem, AttributeChange> change, bool recursive, TransferProgress progress, CancellationToken ct = default)
    {
        progress.Operation = "Setting properties";
        foreach (var item in items)
        {
            ct.ThrowIfCancellationRequested();
            progress.CurrentFile = item.FullPath;
            // Children first: a folder may lose the permission needed to enter it.
            if (recursive && item.Kind == FileKind.Directory) await SetAttributesAsync(fs, await fs.ListAsync(item.FullPath, ct).ConfigureAwait(false), change, true, progress, ct).ConfigureAwait(false);
            await fs.SetAttributesAsync(item.FullPath, change(item), ct).ConfigureAwait(false);
            progress.FilesDone++;
        }
    }

    public sealed record SizeResult(long Bytes, int Files, int Directories, int Links);

    public static async Task<SizeResult> CalculateSizeAsync(IFileSystem fs, IReadOnlyList<FileItem> items, CancellationToken ct = default, Action<SizeResult>? onProgress = null)
    {
        long bytes = 0;
        int files = 0, folders = 0, links = 0;
        foreach (var item in items) await Visit(item).ConfigureAwait(false);
        return new(bytes, files, folders, links);

        async Task Visit(FileItem item)
        {
            ct.ThrowIfCancellationRequested();
            if (item.IsLink) { links++; return; }
            if (item.Kind != FileKind.Directory) { files++; bytes += item.Size; return; }
            folders++;
            onProgress?.Invoke(new(bytes, files, folders, links));
            try { foreach (var child in await fs.ListAsync(item.FullPath, ct).ConfigureAwait(false)) await Visit(child).ConfigureAwait(false); }
            catch (FileSystemException e) when (e is not ConnectionLostException) { } // unreadable folders count as empty
        }
    }

    /// <summary>Finds files by mask below a folder, reporting each as it is found.</summary>
    public static async Task FindAsync(IFileSystem fs, string directory, FileMask mask, bool followLinks, Action<FileItem> found, Action<string>? visiting = null, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        visiting?.Invoke(directory);
        IReadOnlyList<FileItem> items;
        try { items = await fs.ListAsync(directory, ct).ConfigureAwait(false); }
        catch (FileSystemException e) when (e is not ConnectionLostException) { return; }
        foreach (var item in items) if (mask.Matches(item)) found(item);
        foreach (var item in items.Where(i => i.IsDirectory && (followLinks || !i.IsLink))) await FindAsync(fs, item.FullPath, mask, followLinks, found, visiting, ct).ConfigureAwait(false);
    }
}
