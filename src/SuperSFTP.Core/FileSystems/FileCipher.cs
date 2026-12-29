using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using SuperSFTP.Core.Config;

namespace SuperSFTP.Core.FileSystems;

/// <summary>
/// Encrypts the names and contents of files with a key of 256 bits. docs/encrypted-files.md describes the format, so that other
/// programs can read it.
/// </summary>
public sealed class FileCipher
{
    /// <summary>What the names of encrypted files and directories end with on the server.</summary>
    public const string Extension = ".ssftp";
    internal const int BlockSize = 1 << 16, TagSize = 16, SaltSize = 32, HeaderSize = 8 + SaltSize;
    private const int IvSize = 16;
    /// <summary>The last byte is the version of the format.</summary>
    private static ReadOnlySpan<byte> Magic => "SSFTPEN\x01"u8;

    private readonly byte[] _contentKey, _nameKey, _nameIvKey;

    public FileCipher(string hexKey)
    {
        hexKey = hexKey.Trim();
        if (hexKey.Length != 64 || !hexKey.All(char.IsAsciiHexDigit)) throw new FileSystemException(L.T("The encryption key must be 64 hexadecimal digits (AES-256)."));
        var key = Convert.FromHexString(hexKey);
        _contentKey = Derive(key, "SuperSFTP content");
        _nameKey = Derive(key, "SuperSFTP name");
        _nameIvKey = Derive(key, "SuperSFTP name iv");
    }

    private static byte[] Derive(byte[] key, string purpose) => HKDF.Expand(HashAlgorithmName.SHA256, key, 32, Encoding.ASCII.GetBytes(purpose));

    // ---- Names ----

    /// <summary>
    /// The same name always gives the same result, so that a file can be found without reading the directory. The IV depends on
    /// the name and is also what shows, when decrypting, that the key is the right one.
    /// </summary>
    public string EncryptName(string name)
    {
        var plain = Encoding.UTF8.GetBytes(name);
        var iv = NameIv(plain);
        using var aes = Aes.Create();
        aes.Key = _nameKey;
        return Convert.ToBase64String([.. iv, .. aes.EncryptCbc(plain, iv)]).TrimEnd('=').Replace('+', '-').Replace('/', '_') + Extension;
    }

    /// <summary>Null for names that are not encrypted, or with another key.</summary>
    public string? DecryptName(string name)
    {
        if (!name.EndsWith(Extension, StringComparison.Ordinal)) return null;
        var text = name[..^Extension.Length].Replace('-', '+').Replace('_', '/');
        try
        {
            var data = Convert.FromBase64String(text.PadRight((text.Length + 3) / 4 * 4, '='));
            if (data.Length < IvSize * 2) return null;
            using var aes = Aes.Create();
            aes.Key = _nameKey;
            var plain = aes.DecryptCbc(data.AsSpan(IvSize), data.AsSpan(0, IvSize));
            return CryptographicOperations.FixedTimeEquals(NameIv(plain), data.AsSpan(0, IvSize)) ? Encoding.UTF8.GetString(plain) : null;
        }
        catch (Exception e) when (e is FormatException or CryptographicException) { return null; }
    }

    private byte[] NameIv(byte[] plain) => HMACSHA256.HashData(_nameIvKey, plain)[..IvSize];

    // ---- Contents: a header, then blocks that each have a tag ----

    /// <summary>An empty file has one block, too, so that its end cannot be forged.</summary>
    public static long EncryptedSize(long size) => HeaderSize + size + Math.Max(1, (size + BlockSize - 1) / BlockSize) * TagSize;

    /// <summary>Null when no encrypted file has this size.</summary>
    public static long? PlainSize(long size)
    {
        var body = size - HeaderSize;
        if (body < TagSize) return null;
        var plain = body - (body + BlockSize + TagSize - 1) / (BlockSize + TagSize) * TagSize;
        return plain >= 0 && EncryptedSize(plain) == size ? plain : null;
    }

    /// <summary>A stream to read the encrypted content from.</summary>
    public Stream Encrypt(Stream plain) => new Encryptor(this, plain);

    /// <summary>A stream to write encrypted content to. <see cref="Decryptor.Complete"/> has to follow, which finds missing ends.</summary>
    internal Decryptor Decrypt(Stream plain) => new(this, plain);

    /// <summary>Every file has a key of its own. Blocks can therefore simply be counted, and none can be moved to another file.</summary>
    private AesGcm ForFile(ReadOnlySpan<byte> salt)
    {
        Span<byte> key = stackalloc byte[32];
        HKDF.DeriveKey(HashAlgorithmName.SHA256, _contentKey, key, salt, Magic);
        return new AesGcm(key, TagSize);
    }

    /// <summary>The number of the block, and whether it is the last one, so that a file that was cut off is found out.</summary>
    private static void Number(Span<byte> nonce, long block, bool last)
    {
        nonce.Clear();
        BinaryPrimitives.WriteInt64BigEndian(nonce[3..], block);
        nonce[11] = last ? (byte)1 : (byte)0;
    }

    private abstract class OneWay : Stream
    {
        public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }

    private sealed class Encryptor : OneWay
    {
        private readonly Stream _source;
        private readonly AesGcm _aes;
        /// <summary>One byte more than a block, which tells whether another block follows.</summary>
        private readonly byte[] _plain = new byte[BlockSize + 1], _ready = new byte[BlockSize + TagSize];
        private int _kept, _start, _end;
        private long _block;
        private bool _finished;

        public Encryptor(FileCipher cipher, Stream source)
        {
            _source = source;
            var salt = RandomNumberGenerator.GetBytes(SaltSize);
            _aes = cipher.ForFile(salt);
            Magic.CopyTo(_ready);
            salt.CopyTo(_ready, Magic.Length);
            _end = HeaderSize;
        }

        public override bool CanRead => true;
        public override bool CanWrite => false;
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            if (buffer.Length == 0) return 0;
            if (_start == _end && !_finished) Seal(_source.ReadAtLeast(_plain.AsSpan(_kept), _plain.Length - _kept, throwOnEndOfStream: false));
            return Take(buffer);
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) => ReadAsync(buffer.AsMemory(offset, count), ct).AsTask();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            if (buffer.Length == 0) return 0;
            if (_start == _end && !_finished) Seal(await _source.ReadAtLeastAsync(_plain.AsMemory(_kept), _plain.Length - _kept, throwOnEndOfStream: false, ct).ConfigureAwait(false));
            return Take(buffer.Span);
        }

        private void Seal(int read)
        {
            var available = _kept + read;
            _finished = available <= BlockSize;
            var size = Math.Min(available, BlockSize);
            Span<byte> nonce = stackalloc byte[12];
            Number(nonce, _block++, _finished);
            _aes.Encrypt(nonce, _plain.AsSpan(0, size), _ready.AsSpan(0, size), _ready.AsSpan(size, TagSize));
            (_start, _end, _kept) = (0, size + TagSize, available - size);
            if (_kept > 0) _plain[0] = _plain[BlockSize];
        }

        private int Take(Span<byte> buffer)
        {
            var count = Math.Min(buffer.Length, _end - _start);
            _ready.AsSpan(_start, count).CopyTo(buffer);
            _start += count;
            return count;
        }

        protected override void Dispose(bool disposing) { if (disposing) _aes.Dispose(); base.Dispose(disposing); }
    }

    /// <summary>Passes on only what has a valid tag.</summary>
    internal sealed class Decryptor : Stream
    {
        private readonly FileCipher _cipher;
        private readonly Stream _target;
        private AesGcm? _aes;
        private readonly byte[] _data = new byte[BlockSize + TagSize], _plain = new byte[BlockSize];
        private int _count;
        private long _block;

        internal Decryptor(FileCipher cipher, Stream target) => (_cipher, _target) = (cipher, target);

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => _target.Flush();
        public override Task FlushAsync(CancellationToken ct) => _target.FlushAsync(ct);
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            while (buffer.Length > 0)
            {
                if (Full) _target.Write(_plain, 0, Open(last: false));
                buffer = buffer[Fill(buffer)..];
            }
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken ct) => WriteAsync(buffer.AsMemory(offset, count), ct).AsTask();

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default)
        {
            while (buffer.Length > 0)
            {
                if (Full) await _target.WriteAsync(_plain.AsMemory(0, Open(last: false)), ct).ConfigureAwait(false);
                buffer = buffer[Fill(buffer.Span)..];
            }
        }

        /// <summary>Checks and writes the last block.</summary>
        public async Task Complete(CancellationToken ct) => await _target.WriteAsync(_plain.AsMemory(0, Open(last: true)), ct).ConfigureAwait(false);

        /// <summary>Only when more follows is it known that a full block is not the last one.</summary>
        private bool Full => _aes != null && _count == _data.Length;

        private int Fill(ReadOnlySpan<byte> buffer)
        {
            var count = Math.Min(buffer.Length, (_aes == null ? HeaderSize : _data.Length) - _count);
            buffer[..count].CopyTo(_data.AsSpan(_count));
            _count += count;
            if (_aes == null && _count == HeaderSize)
            {
                if (!_data.AsSpan(0, Magic.Length).SequenceEqual(Magic)) throw new FileSystemException(L.T("The file is not encrypted in a known format."));
                _aes = _cipher.ForFile(_data.AsSpan(Magic.Length, SaltSize));
                _count = 0;
            }
            return count;
        }

        private int Open(bool last)
        {
            var size = _count - TagSize;
            if (_aes == null || size < 0) throw Damaged();
            Span<byte> nonce = stackalloc byte[12];
            Number(nonce, _block++, last);
            try { _aes.Decrypt(nonce, _data.AsSpan(0, size), _data.AsSpan(size, TagSize), _plain.AsSpan(0, size)); }
            catch (AuthenticationTagMismatchException) { throw Damaged(); }
            _count = 0;
            return size;
        }

        private static FileSystemException Damaged() => new(L.T("The encrypted file is damaged or incomplete, or it was encrypted with another key."));

        protected override void Dispose(bool disposing) { if (disposing) _aes?.Dispose(); base.Dispose(disposing); }
    }
}
