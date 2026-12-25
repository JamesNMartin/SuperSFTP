using System.Diagnostics;

namespace SuperSFTP.Core.Transfer;

/// <summary>Pause, cancel and speed limit shared by all streams of one operation.</summary>
public sealed class TransferControl
{
    private readonly ManualResetEventSlim _running = new(true);
    private readonly Lock _gate = new();
    private long _windowStart = Stopwatch.GetTimestamp();
    private long _windowBytes;

    /// <summary>Bytes per second; 0 is unlimited. May change while running.</summary>
    public long SpeedLimit { get; set; }
    public bool IsPaused => !_running.IsSet;
    public void Pause() => _running.Reset();
    public void Resume() => _running.Set();

    /// <summary>Largest chunk that still keeps the rate smooth.</summary>
    public int MaxChunk => SpeedLimit > 0 ? (int)Math.Clamp(SpeedLimit / 5, 512, 1 << 16) : int.MaxValue;

    public void Account(int bytes, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        _running.Wait(ct);
        var limit = SpeedLimit;
        if (limit <= 0) return;
        double wait;
        lock (_gate)
        {
            var elapsed = Stopwatch.GetElapsedTime(_windowStart).TotalSeconds;
            if (elapsed > 2 && _windowBytes < limit * elapsed) { _windowStart = Stopwatch.GetTimestamp(); _windowBytes = 0; elapsed = 0; }
            _windowBytes += bytes;
            wait = (double)_windowBytes / limit - elapsed;
        }
        if (wait > 0.005 && ct.WaitHandle.WaitOne(TimeSpan.FromSeconds(Math.Min(wait, 5)))) ct.ThrowIfCancellationRequested();
    }
}

/// <summary>Counts, throttles, pauses and cancels whatever passes through, in either direction.</summary>
internal sealed class MeteredStream(Stream inner, TransferControl control, Action<int> onBytes, CancellationToken ct) : Stream
{
    public override int Read(byte[] buffer, int offset, int count)
    {
        var read = inner.Read(buffer, offset, Math.Min(count, control.MaxChunk));
        Count(read);
        return read;
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default)
    {
        var read = await inner.ReadAsync(buffer[..Math.Min(buffer.Length, control.MaxChunk)], token).ConfigureAwait(false);
        await CountAsync(read).ConfigureAwait(false);
        return read;
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken token) => ReadAsync(buffer.AsMemory(offset, count), token).AsTask();

    public override void Write(byte[] buffer, int offset, int count)
    {
        while (count > 0)
        {
            var n = Math.Min(count, control.MaxChunk);
            inner.Write(buffer, offset, n);
            Count(n);
            offset += n;
            count -= n;
        }
    }

    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken token = default)
    {
        while (buffer.Length > 0)
        {
            var n = Math.Min(buffer.Length, control.MaxChunk);
            await inner.WriteAsync(buffer[..n], token).ConfigureAwait(false);
            await CountAsync(n).ConfigureAwait(false);
            buffer = buffer[n..];
        }
    }

    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken token) => WriteAsync(buffer.AsMemory(offset, count), token).AsTask();

    private void Count(int bytes) { if (bytes > 0) onBytes(bytes); control.Account(bytes, ct); }

    private Task CountAsync(int bytes)
    {
        // Leave the thread pool alone unless there is something to wait for.
        if (control.SpeedLimit <= 0 && !control.IsPaused) { Count(bytes); return Task.CompletedTask; }
        return Task.Run(() => Count(bytes), CancellationToken.None);
    }

    public override bool CanRead => inner.CanRead;
    public override bool CanWrite => inner.CanWrite;
    public override bool CanSeek => false;
    public override long Length => inner.Length;
    public override long Position { get => inner.Position; set => throw new NotSupportedException(); }
    public override void Flush() => inner.Flush();
    public override Task FlushAsync(CancellationToken token) => inner.FlushAsync(token);
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
}

/// <summary>Text-mode conversion between line ends, for a stream that is read (upload) or written (download).</summary>
public static class TextConversion
{
    private static ReadOnlySpan<byte> Bom => [0xEF, 0xBB, 0xBF];

    /// <summary>Converts a whole file into a temporary one, whose exact length is then known before the upload starts.</summary>
    public static async Task ConvertAsync(Stream source, Stream destination, bool toCrLf, bool removeBom, bool removeCtrlZ, CancellationToken ct)
    {
        var input = new byte[1 << 16];
        var output = new byte[(1 << 17) + 2];
        var first = true;
        var pendingCr = false;
        var pendingCtrlZ = false;
        int read;
        while ((read = await source.ReadAtLeastAsync(input, input.Length, throwOnEndOfStream: false, ct).ConfigureAwait(false)) > 0)
        {
            var start = first && removeBom && input.AsSpan(0, read).StartsWith(Bom) ? 3 : 0;
            first = false;
            var n = 0;
            if (pendingCtrlZ) { output[n++] = 0x1A; pendingCtrlZ = false; }
            if (removeCtrlZ && read < input.Length && read > start && input[read - 1] == 0x1A) read--;
            else if (removeCtrlZ && read == input.Length && input[read - 1] == 0x1A) { read--; pendingCtrlZ = true; }
            for (var i = start; i < read; i++)
            {
                var b = input[i];
                if (pendingCr)
                {
                    pendingCr = false;
                    if (b != '\n') output[n++] = (byte)'\r';
                }
                if (b == '\r') { pendingCr = true; continue; }
                if (b == '\n' && toCrLf) output[n++] = (byte)'\r';
                output[n++] = b;
            }
            await destination.WriteAsync(output.AsMemory(0, n), ct).ConfigureAwait(false);
        }
        if (pendingCr) await destination.WriteAsync("\r"u8.ToArray(), ct).ConfigureAwait(false);
    }
}
