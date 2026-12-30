using System.IO.Pipelines;
using SuperSFTP.Core.Files;
using SuperSFTP.Core.FileSystems;
using SuperSFTP.Core.Transfer;

namespace SuperSFTP.Automation;

/// <summary>Reads or writes another stream, and tells about every piece.</summary>
internal sealed class SignedStream(Stream inner, Action<int> onBytes) : Stream
{
    public SignedStream(Stream inner, Action onBytes) : this(inner, _ => onBytes()) { }

    public override bool CanRead => inner.CanRead;
    public override bool CanSeek => false;
    public override bool CanWrite => inner.CanWrite;
    public override long Length => inner.Length;
    public override long Position { get => inner.Position; set => throw new NotSupportedException(); }

    public override int Read(byte[] buffer, int offset, int count) { var read = inner.Read(buffer, offset, count); onBytes(read); return read; }
    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default) { var read = await inner.ReadAsync(buffer, ct).ConfigureAwait(false); onBytes(read); return read; }
    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) => ReadAsync(buffer.AsMemory(offset, count), ct).AsTask();
    public override void Write(byte[] buffer, int offset, int count) { onBytes(count); inner.Write(buffer, offset, count); }
    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default) { onBytes(buffer.Length); await inner.WriteAsync(buffer, ct).ConfigureAwait(false); }
    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken ct) => WriteAsync(buffer.AsMemory(offset, count), ct).AsTask();
    public override void Flush() => inner.Flush();
    public override Task FlushAsync(CancellationToken ct) => inner.FlushAsync(ct);
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
}

public sealed partial class Session
{
    /// <summary>A download that waits for its reader. It keeps the session to itself until it is closed.</summary>
    private sealed class DownloadStream(Session session, IFileSystem fs, FileItem item, int speedLimit) : Stream
    {
        private readonly Pipe _pipe = new(new PipeOptions(pauseWriterThreshold: 1 << 20, resumeWriterThreshold: 1 << 19, useSynchronizationContext: false));
        private readonly CancellationTokenSource _stop = new();
        private Task _download = Task.CompletedTask;
        private Stream _reader = Null;
        private long _read, _lastEvent;
        private bool _ended, _closed;

        /// <summary>Returns when the first bytes are there, so that a file that cannot be read fails here.</summary>
        public void Begin()
        {
            var control = new TransferControl { SpeedLimit = speedLimit * 1024L };
            _reader = _pipe.Reader.AsStream();
            _download = Task.Run(async () =>
            {
                try
                {
                    var target = new SignedStream(_pipe.Writer.AsStream(leaveOpen: true), bytes => { session.Sign(); control.Account(bytes, _stop.Token); });
                    await fs.DownloadAsync(item.FullPath, target, 0, _stop.Token).ConfigureAwait(false);
                    await _pipe.Writer.CompleteAsync().ConfigureAwait(false);
                }
                catch (Exception e) { await _pipe.Writer.CompleteAsync(e).ConfigureAwait(false); }
            });
            session.Sign();
            Guard(ct =>
            {
                var first = _pipe.Reader.ReadAsync(ct).AsTask().GetAwaiter().GetResult();
                _pipe.Reader.AdvanceTo(first.Buffer.Start);
                return 0;
            });
        }

        /// <summary>For when the session ends: the rest of the file does not matter then.</summary>
        public void Cancel() => _stop.Cancel();

        private int Guard(Func<CancellationToken, int> read)
        {
            while (true)
            {
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
                limit.CancelAfter(1000);
                try { return read(limit.Token); }
                catch (OperationCanceledException) when (!_stop.IsCancellationRequested)
                {
                    if (!session.IsSilent) continue;
                    session._aborted = true;
                    _stop.Cancel();
                    session.Discard();
                    throw new TimeoutException("The server did not respond in time.");
                }
                catch (Exception) when (session._aborted || _stop.IsCancellationRequested) { _ended = true; throw Aborted(); }
                catch (Exception e) when (Translate(e) is { } error)
                {
                    _ended = true;
                    session._xml?.Write("download", error.Message, ("filename", item.FullPath));
                    session.CallFailed(error);
                    throw error;
                }
            }
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            ArgumentNullException.ThrowIfNull(buffer);
            ArgumentOutOfRangeException.ThrowIfNegative(offset);
            ArgumentOutOfRangeException.ThrowIfNegative(count);
            ObjectDisposedException.ThrowIf(_closed, this);
            if (count == 0 || _ended) return 0;
            // The time that the reader took is not the server's.
            session.Sign();
            var read = Guard(ct => _reader.ReadAsync(buffer.AsMemory(offset, count), ct).AsTask().GetAwaiter().GetResult());
            _read += read;
            if (read == 0) { End(); return 0; }
            if (session.FileTransferProgress is { } changed && Environment.TickCount64 - _lastEvent >= 1000)
            {
                _lastEvent = Environment.TickCount64;
                var done = item.Size > 0 ? Math.Min(1, (double)_read / item.Size) : 0;
                var e = new FileTransferProgressEventArgs { Side = ProgressSide.Remote, FileName = item.FullPath, Directory = RemotePath.GetDirectoryName(item.FullPath) ?? "/", FileProgress = done, OverallProgress = done };
                session.Invoke(() => changed(session, e));
            }
            return read;
        }

        private void End()
        {
            _ended = true;
            var transfer = new TransferEventArgs(item.FullPath, item.FullPath, ProgressSide.Remote) { Length = _read };
            session._xml?.Write("download", null, ("filename", item.FullPath), ("size", _read));
            if (session.FileTransferred is { } transferred) session.Invoke(() => transferred(session, transfer));
        }

        protected override void Dispose(bool disposing)
        {
            if (!disposing || _closed) return;
            try
            {
                var rest = new byte[1 << 16];
                while (!_ended && !_stop.IsCancellationRequested && Read(rest, 0, rest.Length) > 0) { }
            }
            // The caller has not asked for what fails now.
            catch (Exception e) when (e is SessionException or TimeoutException) { }
            finally
            {
                _closed = true;
                _reader.Dispose();
                Task.WaitAny([_download], TimeSpan.FromSeconds(10));
                session._stream = null;
                session._gate.Release();
            }
            base.Dispose(disposing);
        }

        public override bool CanRead => !_closed;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
