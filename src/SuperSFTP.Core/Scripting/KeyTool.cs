using SuperSFTP.Core.Config;

namespace SuperSFTP.Core.Scripting;

/// <summary>The switch <c>/keygen</c>: makes, converts and changes private keys.</summary>
public static class KeyTool
{
    private static readonly Dictionary<string, KeyKind> Kinds = new(StringComparer.OrdinalIgnoreCase)
    {
        [""] = KeyKind.Ed25519, ["ed25519"] = KeyKind.Ed25519, ["rsa"] = KeyKind.Rsa3072, ["rsa3072"] = KeyKind.Rsa3072, ["rsa4096"] = KeyKind.Rsa4096,
        ["ecdsa"] = KeyKind.NistP256, ["nistp256"] = KeyKind.NistP256, ["nistp384"] = KeyKind.NistP384, ["nistp521"] = KeyKind.NistP521,
    };

    /// <param name="ask">Asks for a secret, with this label; null when nobody can answer.</param>
    /// <returns>What was done, for the user.</returns>
    public static async Task<string> RunAsync(Arguments a, Func<string, Task<string?>>? ask)
    {
        async Task<string> Ask(string label, string otherwise) => (ask == null ? null : await ask(label).ConfigureAwait(false)) ?? throw new ScriptException(otherwise);
        string? Secret(string name) => a.Value(name) is { } text && a.Has("passwordsfromfiles") ? ReadSecret(text) : a.Value(name);
        async Task<string> NewPassphrase()
        {
            if (Secret("changepassphrase") is { } given) return given;
            var first = await Ask("New passphrase, or nothing for none:", "Give the new passphrase with /changepassphrase=<text>.").ConfigureAwait(false);
            if (first != await Ask("The new passphrase again:", "The passphrase was not repeated.").ConfigureAwait(false)) throw new ScriptException("The passphrases are not the same.");
            return first;
        }

        var output = a.Value("output");
        if (a.Has("generate"))
        {
            if (!Kinds.TryGetValue(a.Value("generate") ?? "", out var kind)) throw new ScriptException($"Unknown type of key '{a.Value("generate")}'. Known are {string.Join(", ", Kinds.Keys.Where(k => k.Length > 0))}.");
            if (string.IsNullOrEmpty(output)) throw new ScriptException("Specify the file for the key with /output.");
            RefuseToReplace(output);
            var made = SshKeyFile.Generate(kind, a.Value("comment") ?? $"{kind.ToString().ToLowerInvariant()}-{DateTime.Now:yyyyMMdd}");
            made.Save(output, a.Has("changepassphrase") ? await NewPassphrase().ConfigureAwait(false) : Secret("passphrase") ?? "");
            return $"The key was saved to '{output}'.\n{Describe(made)}";
        }

        var file = a.Value("keygen") ?? a.Positional.FirstOrDefault() ?? throw new ScriptException("Specify the private key file after /keygen, or /generate for a new key.");
        if (!File.Exists(file)) throw new ScriptException($"The file '{file}' does not exist.");
        var passphrase = Secret("passphrase");
        SshKeyFile key;
        try { key = SshKeyFile.Load(file, passphrase); }
        catch (PassphraseException) when (passphrase == null)
        {
            passphrase = await Ask($"Passphrase of '{Path.GetFileName(file)}':", $"'{file}' is protected. Give its passphrase with /passphrase=<text>.").ConfigureAwait(false);
            key = LoadWith(file, passphrase);
        }
        catch (PassphraseException e) { throw new ScriptException(e.Message, e); }

        var isPutty = File.ReadLines(file).FirstOrDefault()?.StartsWith("PuTTY-User-Key-File-", StringComparison.Ordinal) == true;
        var changes = a.Has("changepassphrase") || a.Has("comment") || a.Has("certificate");
        if (string.IsNullOrEmpty(output))
        {
            if (!changes) return $"{(isPutty ? "PuTTY key file" : "Private key in another format than PuTTY's")}: {file}\n{Describe(key)}";
            if (!isPutty) throw new ScriptException("This key is not in PuTTY's format. Specify the file for the converted key with /output.");
            output = file;
        }
        else if (!Path.GetFullPath(output).Equals(Path.GetFullPath(file), StringComparison.OrdinalIgnoreCase)) RefuseToReplace(output);

        if (a.Value("comment") is { } comment) key.Comment = comment;
        if (a.Value("certificate") is { } certificate)
        {
            if (certificate.Length > 0 && !File.Exists(certificate)) throw new ScriptException($"The file '{certificate}' does not exist.");
            key.SetCertificate(certificate);
        }
        key.Save(output, a.Has("changepassphrase") ? await NewPassphrase().ConfigureAwait(false) : passphrase ?? "");
        return $"The key was saved to '{output}'.\n{Describe(key)}";
    }

    private static SshKeyFile LoadWith(string file, string passphrase)
    {
        try { return SshKeyFile.Load(file, passphrase); }
        catch (PassphraseException e) { throw new ScriptException(e.Message, e); }
    }

    /// <summary>A key that is written over is lost for good.</summary>
    private static void RefuseToReplace(string file)
    {
        if (File.Exists(file)) throw new ScriptException($"The file '{file}' exists already. Choose another name, so that no key gets lost.");
    }

    private static string Describe(SshKeyFile key) => $"Fingerprint: {key.Fingerprint}\nPublic key: {key.PublicLine}{(key.CertificateLine == null ? "" : "\nWith a certificate")}";

    /// <summary>The first line of a file that holds a password.</summary>
    internal static string ReadSecret(string file)
    {
        try { return File.ReadLines(file).FirstOrDefault() ?? ""; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { throw new ScriptException($"The password cannot be read from '{file}'. {e.Message}", e); }
    }
}
