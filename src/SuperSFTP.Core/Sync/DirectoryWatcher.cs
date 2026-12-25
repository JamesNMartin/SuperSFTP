using System.Collections.Concurrent;

namespace SuperSFTP.Core.Sync;

/// <summary>"Keep remote directory up to date": runs a synchronization of each local folder that changes.</summary>
public sealed class DirectoryWatcher : IDisposable
{
    private readonly FileSystemWatcher _watcher;
    private readonly ConcurrentDictionary<string, byte> _changed = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _signal = new(0);
    private readonly string _root;

    public DirectoryWatcher(string directory, bool recurse)
    {
        _root = Path.GetFullPath(directory);
        _watcher = new FileSystemWatcher(_root)
        {
            IncludeSubdirectories = recurse, InternalBufferSize = 64 * 1024,
            NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size,
        };
        _watcher.Changed += (_, e) => { if (!Directory.Exists(e.FullPath)) Mark(e.FullPath); };
        _watcher.Created += (_, e) => Mark(e.FullPath);
        _watcher.Deleted += (_, e) => Mark(e.FullPath);
        _watcher.Renamed += (_, e) => { Mark(e.OldFullPath); Mark(e.FullPath); };
        // The buffer overflowed and events are lost: check everything.
        _watcher.Error += (_, _) => { _changed["*"] = 0; _signal.Release(); };
    }

    private void Mark(string path) { _changed[Path.GetDirectoryName(path) ?? _root] = 0; _signal.Release(); }

    /// <param name="synchronize">Called with a relative folder ("" for the root) and whether to include everything below it.</param>
    public async Task RunAsync(Func<string, bool, CancellationToken, Task> synchronize, Action<Exception> onError, CancellationToken ct)
    {
        _watcher.EnableRaisingEvents = true;
        var failures = new Dictionary<string, int>();
        while (true)
        {
            await _signal.WaitAsync(ct).ConfigureAwait(false);
            // Editors save in several steps; let a burst settle first.
            await Task.Delay(500, ct).ConfigureAwait(false);
            while (_signal.Wait(0, CancellationToken.None)) { }
            var folders = _changed.Keys.ToList();
            foreach (var f in folders) _changed.TryRemove(f, out _);
            if (folders.Contains("*")) folders = ["*"];
            foreach (var folder in folders)
            {
                try
                {
                    if (folder != "*" && !Directory.Exists(folder)) continue; // the parent's change covers it
                    await synchronize(folder == "*" ? "" : Path.GetRelativePath(_root, folder) is "." ? "" : Path.GetRelativePath(_root, folder), folder == "*", ct).ConfigureAwait(false);
                    failures.Remove(folder);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    onError(e);
                    if (e is FileSystems.ConnectionLostException) throw;
                    failures[folder] = failures.GetValueOrDefault(folder) + 1;
                    if (failures[folder] > 3) { failures.Remove(folder); continue; }
                    // Most often the file is still being written. Try once more after the next pause.
                    _changed[folder] = 0;
                    await Task.Delay(1500, ct).ConfigureAwait(false);
                    _signal.Release();
                }
            }
        }
    }

    public void Dispose() { _watcher.Dispose(); _signal.Dispose(); }
}
