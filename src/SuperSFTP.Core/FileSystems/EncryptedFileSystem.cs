using System.Security.Cryptography;
using System.Text;
using SuperSFTP.Core.Files;

namespace SuperSFTP.Core.FileSystems;

/// <summary>
/// Client-side encryption compatible with WinSCP: AES-256-CTR content behind a 32-byte header, and names of the
/// form base64(salt + encrypted name) + ".aesctr.enc". Files that are not encrypted pass through unchanged.
/// </summary>
/// <remarks>The format has no authentication: it hides content from the server but does not detect tampering.</remarks>
public sealed class EncryptedFileSystem(IFileSystem inner, string hexKey, Dictionary<string, Dictionary<string, string>>? sharedNames = null) : IFileSystem
{
    private const string Extension = ".aesctr.enc";
    private static readonly byte[] Magic = "aesctr.........."u8.ToArray();
    public const int Overhead = 32;

    private readonly byte[] _key = ParseKey(hexKey);
    // Encrypted names contain a random salt, so the listing is the only way back from a plain name.
    // All connections of a session share what they know, or one would not find what another has just created.
    private readonly Dictionary<string, Dictionary<string, string>> _names = sharedNames ?? [];

    public static byte[] ParseKey(string hex) => hex.Length == 64 && hex.All(char.IsAsciiHexDigit) ? Convert.FromHexString(hex)
        : throw new FileSystemException("The encryption key must be 64 hexadecimal digits (AES-256).");
    public static string GenerateKey() => Convert.ToHexString(RandomNumberGenerator.GetBytes(32));

    public bool IsLocal => false;
    public Capability Capabilities => inner.Capabilities & ~(Capability.ResumeDownload | Capability.ResumeUpload | Capability.Checksum);
    public bool IsConnected => inner.IsConnected;
    public string Description => inner.Description + " (encrypted)";
    public Task ConnectAsync(CancellationToken ct = default) => inner.ConnectAsync(ct);
    public Task<string> GetHomeDirectoryAsync(CancellationToken ct = default) => inner.GetHomeDirectoryAsync(ct);
    public string Combine(string directory, string name) => inner.Combine(directory, name);
    public string? GetParent(string path) => inner.GetParent(path);
    public string GetName(string path) => inner.GetName(path);

    public static string EncryptName(string name, byte[] key)
    {
        var salt = RandomNumberGenerator.GetBytes(16);
        var data = Encoding.UTF8.GetBytes(name);
        new CtrTransform(key, salt).Apply(data);
        return Convert.ToBase64String([.. salt, .. data]).Replace('/', '_').TrimEnd('=') + Extension;
    }

    public static bool TryDecryptName(string name, byte[] key, out string plain)
    {
        plain = name;
        if (!name.EndsWith(Extension, StringComparison.Ordinal) || name.Length <= Extension.Length + 22) return false;
        var base64 = name[..^Extension.Length].Replace('_', '/');
        try
        {
            var data = Convert.FromBase64String(base64.PadRight((base64.Length + 3) / 4 * 4, '='));
            var text = data[16..];
            new CtrTransform(key, data[..16]).Apply(text);
            plain = new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(text);
            return plain.Length > 0 && !plain.Contains('/') && !plain.Contains('\0');
        }
        catch (Exception e) when (e is FormatException or ArgumentException) { return false; } // another key, or a foreign file
    }

    public async Task<IReadOnlyList<FileItem>> ListAsync(string directory, CancellationToken ct = default)
    {
        var realDirectory = await ToRealAsync(directory, false, ct).ConfigureAwait(false);
        HashSet<string> before;
        lock (_names) before = _names.TryGetValue(directory.TrimEnd('/'), out var known) ? [.. known.Keys] : [];
        var names = new Dictionary<string, string>();
        var result = new List<FileItem>();
        foreach (var item in await inner.ListAsync(realDirectory, ct).ConfigureAwait(false))
        {
            if (TryDecryptName(item.Name, _key, out var plain))
            {
                names[plain] = item.Name;
                result.Add(item with { Name = plain, FullPath = Combine(directory, plain), Encrypted = true, Size = item.IsDirectory ? 0 : Math.Max(0, item.Size - Overhead) });
            }
            else result.Add(item with { FullPath = Combine(directory, item.Name) });
        }
        lock (_names)
        {
            // Another connection may have created files since the server made this listing.
            if (_names.TryGetValue(directory.TrimEnd('/'), out var now)) foreach (var (plain, real) in now) if (!before.Contains(plain)) names.TryAdd(plain, real);
            _names[directory.TrimEnd('/')] = names;
        }
        return result;
    }

    /// <summary>Maps a plain path to the name on the server, encrypting a new last segment when asked to.</summary>
    private async Task<string> ToRealAsync(string path, bool create, CancellationToken ct)
    {
        var real = "/";
        var plain = "";
        var segments = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        for (var i = 0; i < segments.Length; i++)
        {
            var parent = plain;
            plain += "/" + segments[i];
            Dictionary<string, string>? names;
            lock (_names) names = _names.GetValueOrDefault(parent);
            if (names == null)
            {
                names = [];
                try { foreach (var item in await inner.ListAsync(real, ct).ConfigureAwait(false)) if (TryDecryptName(item.Name, _key, out var p)) names[p] = item.Name; }
                catch (FileSystemException) { }
                lock (_names) _names.TryAdd(parent, names);
            }
            var last = i == segments.Length - 1;
            lock (_names)
            {
                names = _names.TryGetValue(parent, out var now) ? now : _names[parent] = names;
                if (!names.TryGetValue(segments[i], out var name)) name = create && last ? names[segments[i]] = EncryptName(segments[i], _key) : segments[i];
                real = inner.Combine(real, name);
            }
        }
        return real;
    }

    private void Forget(string path) { lock (_names) if (_names.TryGetValue(RemotePath.GetDirectory(path).TrimEnd('/'), out var names)) names.Remove(RemotePath.GetFileName(path)); }

    public async Task<FileItem?> StatAsync(string path, CancellationToken ct = default)
    {
        var real = await ToRealAsync(path, false, ct).ConfigureAwait(false);
        var item = await inner.StatAsync(real, ct).ConfigureAwait(false);
        if (item == null) return null;
        var encrypted = inner.GetName(real) != GetName(path);
        return item with { Name = GetName(path), FullPath = path, Encrypted = encrypted, Size = encrypted && !item.IsDirectory ? Math.Max(0, item.Size - Overhead) : item.Size };
    }

    public async Task CreateDirectoryAsync(string path, CancellationToken ct = default) => await inner.CreateDirectoryAsync(await ToRealAsync(path, true, ct).ConfigureAwait(false), ct).ConfigureAwait(false);
    public async Task DeleteAsync(FileItem item, CancellationToken ct = default)
    {
        await inner.DeleteAsync(item with { FullPath = await ToRealAsync(item.FullPath, false, ct).ConfigureAwait(false) }, ct).ConfigureAwait(false);
        Forget(item.FullPath);
    }
    public async Task RenameAsync(string from, string to, CancellationToken ct = default)
    {
        await inner.RenameAsync(await ToRealAsync(from, false, ct).ConfigureAwait(false), await ToRealAsync(to, true, ct).ConfigureAwait(false), ct).ConfigureAwait(false);
        Forget(from);
    }
    public async Task CopyAsync(FileItem source, string to, CancellationToken ct = default) =>
        await inner.CopyAsync(source with { FullPath = await ToRealAsync(source.FullPath, false, ct).ConfigureAwait(false) }, await ToRealAsync(to, true, ct).ConfigureAwait(false), ct).ConfigureAwait(false);
    public async Task CreateLinkAsync(string linkPath, string target, bool symbolic, CancellationToken ct = default) => await inner.CreateLinkAsync(await ToRealAsync(linkPath, true, ct).ConfigureAwait(false), target, symbolic, ct).ConfigureAwait(false);
    public async Task SetAttributesAsync(string path, AttributeChange change, CancellationToken ct = default) => await inner.SetAttributesAsync(await ToRealAsync(path, false, ct).ConfigureAwait(false), change, ct).ConfigureAwait(false);

    public async Task DownloadAsync(string path, Stream destination, long offset, CancellationToken ct = default)
    {
        if (offset > 0) throw new FileSystemException("Encrypted transfers cannot be resumed.");
        var real = await ToRealAsync(path, false, ct).ConfigureAwait(false);
        if (inner.GetName(real) == GetName(path)) { await inner.DownloadAsync(real, destination, 0, ct).ConfigureAwait(false); return; }
        await using var decrypting = new DecryptingStream(destination, _key);
        await inner.DownloadAsync(real, decrypting, 0, ct).ConfigureAwait(false);
        decrypting.EnsureComplete();
    }

    public async Task UploadAsync(Stream source, string path, long offset, long length, CancellationToken ct = default)
    {
        if (offset > 0) throw new FileSystemException("Encrypted transfers cannot be resumed.");
        var real = await ToRealAsync(path, true, ct).ConfigureAwait(false);
        await using var encrypting = new EncryptingStream(source, _key);
        await inner.UploadAsync(encrypting, real, 0, length + Overhead, ct).ConfigureAwait(false);
    }

    public Task<CommandResult> ExecuteAsync(string command, string? workingDirectory, CancellationToken ct = default) => inner.ExecuteAsync(command, workingDirectory, ct);
    public Task<IShell> OpenShellAsync(string? directory, int columns, int rows, CancellationToken ct = default) => inner.OpenShellAsync(directory, columns, rows, ct);
    public Task<string> ChecksumAsync(string path, string algorithm, CancellationToken ct = default) => throw new FileSystemException("The server cannot calculate checksums of encrypted files.");
    public Task<SpaceInfo?> GetSpaceAsync(string path, CancellationToken ct = default) => inner.GetSpaceAsync(path, ct);
    public Task KeepAliveAsync(CancellationToken ct = default) => inner.KeepAliveAsync(ct);
    public IReadOnlyList<InfoLine> GetInfo() => [.. inner.GetInfo(), new("File encryption", "AES-256-CTR")];
    public string? GetPublicUrl(string path, TimeSpan validity) => null;
    public async Task LockAsync(string path, bool locked, CancellationToken ct = default) => await inner.LockAsync(await ToRealAsync(path, false, ct).ConfigureAwait(false), locked, ct).ConfigureAwait(false);
    public ValueTask DisposeAsync() => inner.DisposeAsync();

    /// <summary>AES in counter mode with a big-endian 128-bit counter that starts at the salt.</summary>
    private sealed class CtrTransform
    {
        private readonly Aes _aes = Aes.Create();
        private readonly byte[] _counter;
        private readonly byte[] _pad = new byte[4096];
        private int _used;

        public CtrTransform(byte[] key, byte[] salt) { _aes.Key = key; _counter = [.. salt]; _used = _pad.Length; }

        public void Apply(Span<byte> data)
        {
            while (data.Length > 0)
            {
                if (_used == _pad.Length) Refill();
                var n = Math.Min(data.Length, _pad.Length - _used);
                for (var i = 0; i < n; i++) data[i] ^= _pad[_used + i];
                _used += n;
                data = data[n..];
            }
        }

        private void Refill()
        {
            Span<byte> blocks = stackalloc byte[_pad.Length];
            for (var i = 0; i < blocks.Length; i += 16)
            {
                _counter.CopyTo(blocks[i..]);
                for (var j = 15; j >= 0 && ++_counter[j] == 0; j--) { }
            }
            _aes.EncryptEcb(blocks, _pad, PaddingMode.None);
            _used = 0;
        }
    }

    private sealed class EncryptingStream : Stream
    {
        private readonly Stream _source;
        private readonly CtrTransform _transform;
        private readonly byte[] _header;
        private int _headerSent;
        public EncryptingStream(Stream source, byte[] key)
        {
            var salt = RandomNumberGenerator.GetBytes(16);
            (_source, _transform, _header) = (source, new CtrTransform(key, salt), [.. Magic, .. salt]);
        }
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            if (_headerSent < Overhead) return TakeHeader(buffer.Span);
            var read = await _source.ReadAsync(buffer, ct).ConfigureAwait(false);
            _transform.Apply(buffer.Span[..read]);
            return read;
        }
        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_headerSent < Overhead) return TakeHeader(buffer.AsSpan(offset, count));
            var read = _source.Read(buffer, offset, count);
            _transform.Apply(buffer.AsSpan(offset, read));
            return read;
        }
        private int TakeHeader(Span<byte> target)
        {
            var n = Math.Min(target.Length, Overhead - _headerSent);
            _header.AsSpan(_headerSent, n).CopyTo(target);
            _headerSent += n;
            return n;
        }
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class DecryptingStream(Stream destination, byte[] key) : Stream
    {
        private readonly byte[] _header = new byte[Overhead];
        private int _headerRead;
        private CtrTransform? _transform;

        public void EnsureComplete() { if (_transform == null) throw new FileSystemException("The file is not encrypted in a known format."); }

        private byte[] Process(ReadOnlySpan<byte> data)
        {
            if (_transform == null)
            {
                var n = Math.Min(data.Length, Overhead - _headerRead);
                data[..n].CopyTo(_header.AsSpan(_headerRead));
                _headerRead += n;
                data = data[n..];
                if (_headerRead < Overhead) return [];
                if (!_header.AsSpan(0, 16).SequenceEqual(Magic)) throw new FileSystemException("The file is not encrypted in a known format.");
                _transform = new CtrTransform(key, _header[16..]);
            }
            var plain = data.ToArray();
            _transform.Apply(plain);
            return plain;
        }
        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default) => await destination.WriteAsync(Process(buffer.Span), ct).ConfigureAwait(false);
        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken ct) => WriteAsync(buffer.AsMemory(offset, count), ct).AsTask();
        public override void Write(byte[] buffer, int offset, int count) => destination.Write(Process(buffer.AsSpan(offset, count)));
        public override void Flush() => destination.Flush();
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }
}
