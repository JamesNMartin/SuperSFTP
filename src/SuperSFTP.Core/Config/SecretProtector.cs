using System.Security.Cryptography;
using System.Text;

namespace SuperSFTP.Core.Config;

/// <summary>
/// Encrypts stored passwords: with Windows DPAPI (current user) by default, or with AES-256-GCM under a key
/// derived from a master password when one is set.
/// </summary>
public sealed class SecretProtector
{
    private const int Iterations = 600_000;
    private const string DpapiPrefix = "dpapi:", MasterPrefix = "aes:";
    private static readonly byte[] Entropy = "SuperSFTP"u8.ToArray();
    private byte[]? _masterKey;

    public bool IsUnlocked => _masterKey != null;

    /// <summary>Creates the verifier that is stored in place of the password itself.</summary>
    public string SetMasterPassword(string password)
    {
        var salt = RandomNumberGenerator.GetBytes(16);
        _masterKey = Derive(password, salt);
        return Convert.ToBase64String(salt) + ":" + Protect("SuperSFTP");
    }

    public bool Unlock(string password, string verifier)
    {
        var parts = verifier.Split(':', 2);
        var previous = _masterKey;
        _masterKey = Derive(password, Convert.FromBase64String(parts[0]));
        if (TryUnprotect(parts[1], out var text) && text == "SuperSFTP") return true;
        _masterKey = previous;
        return false;
    }

    public void ClearMasterPassword() => _masterKey = null;

    private static byte[] Derive(string password, byte[] salt) =>
        Rfc2898DeriveBytes.Pbkdf2(password, salt, Iterations, HashAlgorithmName.SHA256, 32);

    public string Protect(string secret)
    {
        if (secret.Length == 0) return "";
        var data = Encoding.UTF8.GetBytes(secret);
        if (_masterKey == null)
            return DpapiPrefix + Convert.ToBase64String(ProtectedData.Protect(data, Entropy, DataProtectionScope.CurrentUser));
        var nonce = RandomNumberGenerator.GetBytes(12);
        var cipher = new byte[data.Length];
        var tag = new byte[16];
        using var aes = new AesGcm(_masterKey, 16);
        aes.Encrypt(nonce, data, cipher, tag);
        return MasterPrefix + Convert.ToBase64String([.. nonce, .. tag, .. cipher]);
    }

    /// <summary>False when the value needs a master password that is not unlocked, or belongs to another user.</summary>
    public bool TryUnprotect(string value, out string secret)
    {
        secret = "";
        if (value.Length == 0) return true;
        try
        {
            if (value.StartsWith(DpapiPrefix, StringComparison.Ordinal))
            {
                secret = Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(value[DpapiPrefix.Length..]), Entropy, DataProtectionScope.CurrentUser));
                return true;
            }
            if (!value.StartsWith(MasterPrefix, StringComparison.Ordinal) || _masterKey == null) return false;
            var data = Convert.FromBase64String(value[MasterPrefix.Length..]).AsSpan();
            if (data.Length < 28) return false;
            var plain = new byte[data.Length - 28];
            using var aes = new AesGcm(_masterKey, 16);
            aes.Decrypt(data[..12], data[28..], data[12..28], plain);
            secret = Encoding.UTF8.GetString(plain);
            return true;
        }
        catch (Exception e) when (e is CryptographicException or FormatException or ArgumentException) { return false; }
    }
}
