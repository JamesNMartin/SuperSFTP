using System.Collections.Concurrent;

namespace SuperSFTP.Core.FileSystems;

/// <summary>Keeps the recent lines of a session in memory and optionally appends them to a file.</summary>
public sealed class SessionLog : IDisposable
{
    private const int Capacity = 5000;
    private readonly ConcurrentQueue<string> _lines = new();
    private StreamWriter? _file;
    private string _path = "";
    /// <summary>Bytes after which a new file is started; 0 is unlimited.</summary>
    public long MaxSize { get; init; }
    /// <summary>Old files that are kept; 0 keeps all.</summary>
    public int MaxCount { get; init; }
    private readonly Lock _gate = new();

    public event Action<string>? LineAdded;
    public IEnumerable<string> Lines => _lines;

    public void OpenFile(string path, bool append)
    {
        path = Path.GetFullPath(Environment.ExpandEnvironmentVariables(path));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        lock (_gate)
        {
            _file?.Dispose();
            _path = path;
            _file = new StreamWriter(new FileStream(path, append ? FileMode.Append : FileMode.Create, FileAccess.Write, FileShare.ReadWrite)) { AutoFlush = true };
        }
    }

    public void Info(string text) => Add('.', text);
    public void Command(string text) => Add('>', text);
    public void Reply(string text) => Add('<', text);
    public void Error(string text) => Add('*', text);

    private void Add(char kind, string text)
    {
        foreach (var part in text.Split('\n'))
        {
            var line = $"{kind} {DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} {part.TrimEnd('\r')}";
            _lines.Enqueue(line);
            while (_lines.Count > Capacity) _lines.TryDequeue(out _);
            lock (_gate)
            {
                if (MaxSize > 0 && _file?.BaseStream.Length >= MaxSize) Rotate();
                _file?.WriteLine(line);
            }
            LineAdded?.Invoke(line);
        }
    }

    /// <summary>Renames the full file to name.1, name.2 … (the highest is the newest) and starts an empty one.</summary>
    private void Rotate()
    {
        try
        {
            var old = Directory.EnumerateFiles(Path.GetDirectoryName(_path)!, Path.GetFileName(_path) + ".*").Where(f => f.Length > _path.Length).Select(f => (File: f, Number: int.TryParse(f[(_path.Length + 1)..], out var n) ? n : 0)).Where(f => f.Number > 0).OrderByDescending(f => f.Number).ToList();
            _file!.Dispose();
            _file = null;
            File.Move(_path, $"{_path}.{(old.Count == 0 ? 1 : old[0].Number + 1)}");
            if (MaxCount > 0) foreach (var (file, _) in old.Skip(MaxCount - 1)) File.Delete(file);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } // another program reads it: the log goes on in the same file
        try { _file ??= new StreamWriter(new FileStream(_path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite)) { AutoFlush = true }; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    public void Dispose() { lock (_gate) { _file?.Dispose(); _file = null; } }
}
