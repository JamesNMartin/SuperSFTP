using System.Buffers.Binary;
using System.Globalization;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using Org.BouncyCastle.Crypto.Generators;
using Org.BouncyCastle.Crypto.Parameters;
using Renci.SshNet;
using Renci.SshNet.Common;
using Renci.SshNet.Security;

namespace SuperSFTP.Core.Config;

public enum KeyKind { Ed25519, Rsa3072, Rsa4096, NistP256, NistP384, NistP521 }

/// <summary>A key pair that can be made anew, read from any common format, and written as a PuTTY key file (version 3).</summary>
public sealed class SshKeyFile
{
    private const int MemoryKilobytes = 8192, Passes = 21;
    private const string CertificateSuffix = "-cert-v01@openssh.com";
    private readonly byte[] _public, _private;
    private byte[]? _certificate;
    public string Algorithm { get; }
    public string Comment { get; set; }

    private SshKeyFile(string algorithm, byte[] publicBlob, byte[] privateBlob, string comment) => (Algorithm, _public, _private, Comment) = (algorithm, publicBlob, privateBlob, comment);

    /// <summary>The line for authorized_keys on the server.</summary>
    public string PublicLine => $"{Algorithm} {Convert.ToBase64String(_public)} {Comment}".TrimEnd();
    public string Fingerprint => "SHA256:" + Convert.ToBase64String(SHA256.HashData(_public)).TrimEnd('=');

    /// <summary>The certificate that vouches for the key, as OpenSSH writes it; null when there is none.</summary>
    public string? CertificateLine => _certificate == null ? null : $"{Algorithm}{CertificateSuffix} {Convert.ToBase64String(_certificate)} {Comment}".TrimEnd();

    /// <summary>Adds the certificate of a "-cert.pub" file to the key. An empty name removes the one it has.</summary>
    public void SetCertificate(string file)
    {
        if (file.Length == 0) { _certificate = null; return; }
        var parts = (File.ReadLines(file).FirstOrDefault(l => l.Trim().Length > 0 && !l.StartsWith('#')) ?? "").Split(' ', 3);
        byte[] blob;
        try { blob = parts.Length > 1 && parts[0].EndsWith(CertificateSuffix, StringComparison.Ordinal) ? Convert.FromBase64String(parts[1]) : throw new FormatException(); }
        catch (FormatException) { throw new FormatException(L.F($"'{file}' does not contain an SSH certificate.")); }
        if (parts[0] != Algorithm + CertificateSuffix || !KeyOf(blob).AsSpan().SequenceEqual(_public)) throw new FormatException(L.F($"The certificate in '{file}' belongs to another key."));
        _certificate = blob;
    }

    /// <summary>The plain public key of an authorized_keys line that holds a certificate; other lines are returned as they are.</summary>
    internal static string WithoutCertificate(string line)
    {
        var parts = line.Split(' ', 3);
        if (parts.Length < 2 || !parts[0].EndsWith(CertificateSuffix, StringComparison.Ordinal)) return line;
        return $"{parts[0][..^CertificateSuffix.Length]} {Convert.ToBase64String(KeyOf(Convert.FromBase64String(parts[1])))} {parts.ElementAtOrDefault(2)}".TrimEnd();
    }

    /// <summary>A certificate holds its type, a random number and then the fields of the key.</summary>
    private static byte[] KeyOf(byte[] certificate)
    {
        var at = 0;
        byte[] Next()
        {
            if (certificate.Length - at < 4 || BinaryPrimitives.ReadInt32BigEndian(certificate.AsSpan(at)) is var length && (length < 0 || length > certificate.Length - at - 4)) throw new FormatException(L.T("The certificate is damaged."));
            var field = certificate[(at + 4)..(at + 4 + length)];
            at += 4 + length;
            return field;
        }
        var type = Encoding.ASCII.GetString(Next());
        if (!type.EndsWith(CertificateSuffix, StringComparison.Ordinal)) throw new FormatException(L.T("The certificate is damaged."));
        type = type[..^CertificateSuffix.Length];
        Next();
        return type == "ssh-ed25519" ? Join(Text(type), Field(Next())) : Join(Text(type), Field(Next()), Field(Next()));
    }

    public static bool HoldsCertificate(string file) =>
        File.ReadLines(file).FirstOrDefault() is { } first && first.StartsWith("PuTTY-User-Key-File-", StringComparison.Ordinal) && first.TrimEnd().EndsWith(CertificateSuffix, StringComparison.Ordinal);

    /// <summary>The key in the form that SSH.NET logs in with. It cannot read PuTTY files with a certificate itself.</summary>
    internal PrivateKeyFile ToLoginKey()
    {
        using var key = new MemoryStream(Encoding.UTF8.GetBytes(Write("", withCertificate: false)));
        if (CertificateLine is not { } line) return new PrivateKeyFile(key);
        using var certificate = new MemoryStream(Encoding.UTF8.GetBytes(line));
        return new PrivateKeyFile(key, null, certificate);
    }

    /// <summary>Reads a PuTTY key file (version 2 or 3) whose public part is a certificate.</summary>
    private static SshKeyFile LoadWithCertificate(string file, string? passphrase)
    {
        var lines = File.ReadAllLines(file);
        string Value(string name) => lines.FirstOrDefault(l => l.StartsWith(name + ": ", StringComparison.Ordinal))?[(name.Length + 2)..] ?? "";
        byte[] Data(string name)
        {
            var start = Array.FindIndex(lines, l => l.StartsWith(name + ": ", StringComparison.Ordinal));
            return start < 0 ? throw new FormatException(L.F($"'{file}' is damaged.")) : Convert.FromBase64String(string.Concat(lines.Skip(start + 1).Take(int.Parse(Value(name), CultureInfo.InvariantCulture))));
        }
        var version = lines[0]["PuTTY-User-Key-File-".Length];
        if (version is not ('2' or '3')) throw new FormatException(L.F($"'{file}' is damaged."));
        var (algorithm, encryption, comment) = (lines[0][(lines[0].IndexOf(' ') + 1)..].TrimEnd(), Value("Encryption"), Value("Comment"));
        var (certificate, content) = (Data("Public-Lines"), Data("Private-Lines"));
        var secret = Encoding.UTF8.GetBytes(passphrase ?? "");
        var macKey = version == '2' ? SHA1.HashData([.. "putty-private-key-file-mac-key"u8, .. encryption == "none" ? [] : secret]) : [];
        if (encryption != "none")
        {
            if (string.IsNullOrEmpty(passphrase)) throw new PassphraseException(L.F($"'{file}' is protected by a passphrase."), null);
            byte[] cipherKey, iv;
            if (version == '2') (cipherKey, iv) = ([.. SHA1.HashData([0, 0, 0, 0, .. secret]), .. SHA1.HashData([0, 0, 0, 1, .. secret]).AsSpan(0, 12)], new byte[16]);
            else
            {
                int Number(string name) => int.Parse(Value(name), CultureInfo.InvariantCulture);
                var type = Value("Key-Derivation") switch { "Argon2i" => Argon2Parameters.Argon2i, "Argon2d" => Argon2Parameters.Argon2d, _ => Argon2Parameters.Argon2id };
                (cipherKey, iv, macKey) = Derive(passphrase, Convert.FromHexString(Value("Argon2-Salt")), type, Number("Argon2-Memory"), Number("Argon2-Passes"), Number("Argon2-Parallelism"));
            }
            using var aes = Aes.Create();
            aes.Key = cipherKey;
            content = aes.DecryptCbc(content, iv, PaddingMode.None);
        }
        var signed = Join(Text(algorithm), Text(encryption), Text(comment), Field(certificate), Field(content));
        var mac = version == '2' ? HMACSHA1.HashData(macKey, signed) : HMACSHA256.HashData(macKey, signed);
        if (!CryptographicOperations.FixedTimeEquals(mac, Convert.FromHexString(Value("Private-MAC").Trim())))
            throw encryption == "none" ? new FormatException(L.F($"'{file}' is damaged.")) : new PassphraseException(L.F($"'{file}' cannot be read with this passphrase. {""}").TrimEnd(), null);
        // The padding after the last number is ignored by every reader.
        return new(algorithm[..^CertificateSuffix.Length], KeyOf(certificate), content, comment) { _certificate = certificate };
    }

    private static (byte[] Cipher, byte[] Iv, byte[] Mac) Derive(string passphrase, byte[] salt, int type, int memory, int passes, int parallelism)
    {
        var argon = new Argon2BytesGenerator();
        argon.Init(new Argon2Parameters.Builder(type).WithVersion(Argon2Parameters.Version13).WithSalt(salt).WithMemoryAsKB(memory).WithIterations(passes).WithParallelism(parallelism).Build());
        var derived = new byte[80];
        argon.GenerateBytes(Encoding.UTF8.GetBytes(passphrase), derived);
        return (derived[..32], derived[32..48], derived[48..]);
    }

    public static SshKeyFile Generate(KeyKind kind, string comment)
    {
        switch (kind)
        {
            case KeyKind.Ed25519: return From(new ED25519Key(RandomNumberGenerator.GetBytes(32)), comment);
            case KeyKind.Rsa3072 or KeyKind.Rsa4096:
            {
                using var rsa = RSA.Create(kind == KeyKind.Rsa3072 ? 3072 : 4096);
                var p = rsa.ExportParameters(true);
                static BigInteger N(byte[]? bytes) => new(bytes!, isUnsigned: true, isBigEndian: true);
                return Rsa(N(p.Modulus), N(p.Exponent), N(p.D), N(p.P), N(p.Q), N(p.InverseQ), comment);
            }
            default:
            {
                using var ec = ECDsa.Create(kind switch { KeyKind.NistP256 => ECCurve.NamedCurves.nistP256, KeyKind.NistP384 => ECCurve.NamedCurves.nistP384, _ => ECCurve.NamedCurves.nistP521 });
                return Ec(ec, comment);
            }
        }
    }

    /// <summary>Reads PuTTY, OpenSSH, PEM, PKCS#8 and ssh.com keys. A null passphrase means that none is known.</summary>
    /// <exception cref="PassphraseException">The passphrase is missing or wrong.</exception>
    public static SshKeyFile Load(string file, string? passphrase)
    {
        if (HoldsCertificate(file))
        {
            try { return LoadWithCertificate(file, passphrase); }
            catch (Exception e) when (e is CryptographicException or ArgumentException or OverflowException) { throw new FormatException(L.F($"'{file}' is damaged."), e); }
        }
        try
        {
            using var key = passphrase == null ? new PrivateKeyFile(file) : new PrivateKeyFile(file, passphrase);
            var comment = key.Key.Comment ?? "";
            // Not every format's comment survives reading.
            if (comment.Length == 0 && File.ReadLines(file).Take(4).FirstOrDefault(l => l.StartsWith("Comment: ", StringComparison.Ordinal)) is { } line) comment = line[9..];
            return From(key.Key, comment);
        }
        catch (SshPassPhraseNullOrEmptyException e) { throw new PassphraseException(L.F($"'{file}' is protected by a passphrase."), e); }
        catch (Exception e) when (passphrase != null && e is SshException or CryptographicException or InvalidOperationException or ArgumentException) { throw new PassphraseException(L.F($"'{file}' cannot be read with this passphrase. {e.Message}"), e); }
        catch (Exception e) when (e is SshException or CryptographicException or InvalidOperationException or ArgumentException or NotSupportedException) { throw new FormatException(L.F($"'{file}' is not a private key that can be read. {e.Message}"), e); }
    }

    private static SshKeyFile From(Key key, string comment)
    {
        switch (key)
        {
            case ED25519Key ed: return new("ssh-ed25519", Join(Text("ssh-ed25519"), Field(ed.PublicKey)), Field(ed.PrivateKey[..32]), comment);
            case RsaKey rsa: return Rsa(rsa.Modulus, rsa.Exponent, rsa.D, rsa.P, rsa.Q, rsa.InverseQ, comment);
            case EcdsaKey { Ecdsa: { } ec }: return Ec(ec, comment);
            default: throw new FormatException(L.F($"Keys of type {key} cannot be converted."));
        }
    }

    private static SshKeyFile Rsa(BigInteger n, BigInteger e, BigInteger d, BigInteger p, BigInteger q, BigInteger inverseQ, string comment) =>
        new("ssh-rsa", Join(Text("ssh-rsa"), Number(e), Number(n)), Join(Number(d), Number(p), Number(q), Number(inverseQ)), comment);

    private static SshKeyFile Ec(ECDsa key, string comment)
    {
        var p = key.ExportParameters(true);
        var curve = $"nistp{key.KeySize}";
        return new("ecdsa-sha2-" + curve, Join(Text("ecdsa-sha2-" + curve), Text(curve), Field([4, .. p.Q.X!, .. p.Q.Y!])), Number(new BigInteger(p.D!, isUnsigned: true, isBigEndian: true)), comment);
    }

    /// <summary>Writes a PuTTY key file. An empty passphrase leaves it unprotected.</summary>
    public void Save(string file, string passphrase)
    {
        // A key must never be lost halfway through writing.
        var part = file + ".new";
        File.WriteAllText(part, Write(passphrase, withCertificate: true), new UTF8Encoding(false));
        File.Move(part, file, overwrite: true);
    }

    private string Write(string passphrase, bool withCertificate)
    {
        var (algorithm, shown) = withCertificate && _certificate != null ? (Algorithm + CertificateSuffix, _certificate) : (Algorithm, _public);
        var comment = Comment.ReplaceLineEndings(" ");
        var protect = passphrase.Length > 0;
        var encryption = protect ? "aes256-cbc" : "none";
        var content = _private;
        byte[] macKey = [], cipherKey = [], iv = [], salt = [];
        if (protect)
        {
            content = [.. _private, .. SHA1.HashData(_private).AsSpan(0, (16 - _private.Length % 16) % 16)];
            salt = RandomNumberGenerator.GetBytes(16);
            (cipherKey, iv, macKey) = Derive(passphrase, salt, Argon2Parameters.Argon2id, MemoryKilobytes, Passes, 1);
        }
        var mac = HMACSHA256.HashData(macKey, Join(Text(algorithm), Text(encryption), Text(comment), Field(shown), Field(content)));
        if (protect)
        {
            using var aes = Aes.Create();
            aes.Key = cipherKey;
            content = aes.EncryptCbc(content, iv, PaddingMode.None);
        }
        var text = new StringBuilder($"PuTTY-User-Key-File-3: {algorithm}\nEncryption: {encryption}\nComment: {comment}\n");
        Lines(text, "Public-Lines", shown);
        if (protect) text.Append($"Key-Derivation: Argon2id\nArgon2-Memory: {MemoryKilobytes}\nArgon2-Passes: {Passes}\nArgon2-Parallelism: 1\nArgon2-Salt: {Convert.ToHexStringLower(salt)}\n");
        Lines(text, "Private-Lines", content);
        text.Append($"Private-MAC: {Convert.ToHexStringLower(mac)}\n");
        return text.ToString();
    }

    private static void Lines(StringBuilder text, string name, byte[] data)
    {
        var lines = Convert.ToBase64String(data).Chunk(64).Select(c => new string(c)).ToList();
        text.Append($"{name}: {lines.Count}\n");
        foreach (var line in lines) text.Append(line).Append('\n');
    }

    private static byte[] Join(params byte[][] parts) => [.. parts.SelectMany(p => p)];
    private static byte[] Text(string text) => Field(Encoding.UTF8.GetBytes(text));
    private static byte[] Number(BigInteger value) => Field(value.ToByteArray(isBigEndian: true));
    private static byte[] Field(byte[] data)
    {
        var result = new byte[data.Length + 4];
        BinaryPrimitives.WriteInt32BigEndian(result, data.Length);
        data.CopyTo(result, 4);
        return result;
    }
}

public sealed class PassphraseException(string message, Exception? inner) : IOException(message, inner);
