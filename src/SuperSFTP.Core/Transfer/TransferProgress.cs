using System.Diagnostics;

namespace SuperSFTP.Core.Transfer;

/// <summary>Live state of an operation. Written by the worker and polled by the UI.</summary>
public sealed class TransferProgress
{
    private readonly Queue<(long Time, long Bytes)> _samples = new();
    private readonly Lock _gate = new();
    private readonly long _start = Stopwatch.GetTimestamp();
    private long _doneBytes;
    private int _filesDone, _filesSkipped;
    private FileCounter? _file;

    public string Operation { get; set; } = "";
    public string CurrentFile { get; set; } = "";
    public string Source { get; set; } = "";
    public string Target { get; set; } = "";
    public long TotalBytes { get; set; }
    public bool TotalKnown { get; set; }
    public int FilesTotal { get; set; }
    public int FilesDone { get => _filesDone; set => _filesDone = value; }
    public int FilesSkipped { get => _filesSkipped; set => _filesSkipped = value; }
    public long FileSize { get; set; }
    public long DoneBytes => Interlocked.Read(ref _doneBytes);
    /// <summary>Includes the part skipped by resuming.</summary>
    public long FileDone => _file?.Done ?? 0;
    public TimeSpan Elapsed => Stopwatch.GetElapsedTime(_start);

    internal void AddDone() => Interlocked.Increment(ref _filesDone);
    internal void AddSkipped() => Interlocked.Increment(ref _filesSkipped);

    /// <summary>Counts bytes that need no transfer.</summary>
    internal void CountSkipped(long bytes) => Interlocked.Add(ref _doneBytes, bytes);

    /// <summary>Shows the file as the current one. Several can be on their way; the last to begin is shown.</summary>
    internal FileCounter BeginFile(string name, long size) { CurrentFile = name; FileSize = size; return _file = new FileCounter(this); }

    /// <summary>One file's share of the total.</summary>
    internal sealed class FileCounter(TransferProgress progress)
    {
        private long _done;
        public long Done => Interlocked.Read(ref _done);

        public void Skip(long bytes) { Interlocked.Add(ref _done, bytes); progress.CountSkipped(bytes); }

        /// <summary>Takes back what a failed attempt had counted, before the file is retried.</summary>
        public void Rewind() => progress.CountSkipped(-Interlocked.Exchange(ref _done, 0));

        public void Add(int bytes)
        {
            Interlocked.Add(ref _done, bytes);
            progress.CountSkipped(bytes);
            progress.Sample(bytes);
        }
    }

    private void Sample(int bytes)
    {
        var now = Stopwatch.GetTimestamp();
        lock (_gate)
        {
            _samples.Enqueue((now, bytes));
            while (_samples.Count > 1 && Stopwatch.GetElapsedTime(_samples.Peek().Time, now).TotalSeconds > 5) _samples.Dequeue();
        }
    }

    /// <summary>Average over the last few seconds.</summary>
    public double BytesPerSecond
    {
        get
        {
            lock (_gate)
            {
                while (_samples.Count > 0 && Stopwatch.GetElapsedTime(_samples.Peek().Time).TotalSeconds > 5) _samples.Dequeue();
                if (_samples.Count == 0) return 0;
                var seconds = Math.Max(0.25, Stopwatch.GetElapsedTime(_samples.Peek().Time).TotalSeconds);
                return _samples.Sum(s => s.Bytes) / seconds;
            }
        }
    }

    public double FileFraction => FileSize > 0 ? Math.Clamp((double)FileDone / FileSize, 0, 1) : 0;
    public double TotalFraction => TotalBytes > 0 ? Math.Clamp((double)DoneBytes / TotalBytes, 0, 1) : FilesTotal > 0 ? (double)FilesDone / FilesTotal : 0;
    public TimeSpan? Remaining => TotalKnown && BytesPerSecond > 1 ? TimeSpan.FromSeconds(Math.Max(0, TotalBytes - DoneBytes) / BytesPerSecond) : null;
}
