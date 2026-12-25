using SuperSFTP.Core.Config;
using SuperSFTP.Core.FileSystems;

namespace SuperSFTP.Core.Scripting;

/// <summary>The /keygen switch: converts a private key to PuTTY format, or changes its comment or passphrase.</summary>
public static class KeyTool
{
    /// <param name="ask">Asks for a secret; null when nobody can answer.</param>
    public static async Task<string> RunAsync(Arguments a, Func<string, Task<string?>>? ask)
    {
        async Task<string> Ask(string text) => ask == null ? throw new ScriptException($"{text.TrimEnd(':', ' ')} is needed, and nobody can be asked.") : await ask(text).ConfigureAwait(false) ?? throw new OperationCanceledException("Cancelled.");
        var input = a.Value("keygen") ?? a.Positional.FirstOrDefault();
        var output = a.Value("output");
        SshKeyFile key;
        var passphrase = a.Value("passphrase");
        if (a.Value("generate") is { } type || (type = a.Has("generate") ? "" : null) != null)
        {
            if (input != null) throw new ScriptException("Name the new key file with /output.");
            var kind = type.ToLowerInvariant() switch
            {
                "" or "ed25519" => KeyKind.Ed25519, "rsa" or "rsa3072" => KeyKind.Rsa3072, "rsa4096" => KeyKind.Rsa4096, "ecdsa" or "ecdsa256" => KeyKind.NistP256, "ecdsa384" => KeyKind.NistP384, "ecdsa521" => KeyKind.NistP521,
                _ => throw new ScriptException($"Unknown key type '{type}'. Use ed25519, rsa, rsa4096, ecdsa, ecdsa384 or ecdsa521."),
            };
            if (output == null) throw new ScriptException("Name the new key file with /output.");
            key = SshKeyFile.Generate(kind, $"{type.ToLowerInvariant() switch { "" => "ed25519", var t => t }}-key-{DateTime.Now:yyyyMMdd}");
        }
        else
        {
            if (input == null) throw new ScriptException("Usage: /keygen <key file> [/output=<file>] [/comment=<text>] [/certificate=<file>] [/changepassphrase[=<new>]] [/passphrase=<current>]\n       /keygen /generate[=<type>] /output=<file> [/comment=<text>] [/certificate=<file>] [/changepassphrase[=<new>]]");
            if (!File.Exists(input)) throw new ScriptException($"Key file '{input}' does not exist.");
            try { key = SshKeyFile.Load(input, passphrase); }
            catch (PassphraseException) when (passphrase == null) { key = SshKeyFile.Load(input, passphrase = await Ask($"Passphrase for key '{Path.GetFileName(input)}': ").ConfigureAwait(false)); }
            if (output == null && a.Value("comment") == null && !a.Has("changepassphrase") && !a.Has("certificate"))
            {
                var isPutty = File.ReadLines(input).FirstOrDefault()?.StartsWith("PuTTY-User-Key-File-", StringComparison.Ordinal) == true;
                return $"{(isPutty ? "PuTTY key file" : "Private key, not in PuTTY format")}\nComment:     {key.Comment}\nFingerprint: {key.Fingerprint}\nPublic key:  {key.PublicLine}{(key.CertificateLine is { } line ? $"\nCertificate: {line}" : "")}";
            }
            output ??= input;
        }
        var same = input != null && string.Equals(Path.GetFullPath(input), Path.GetFullPath(output), StringComparison.OrdinalIgnoreCase);
        if (!same && File.Exists(output)) throw new ScriptException($"'{output}' already exists. Delete it first, or choose another name.");
        if (a.Value("comment") is { } comment) key.Comment = comment;
        if (a.Has("certificate")) key.SetCertificate(a.Value("certificate") ?? "");
        var next = passphrase ?? "";
        if (a.Has("changepassphrase"))
        {
            if (a.Value("changepassphrase") is { } given) next = given;
            else
            {
                next = await Ask("New passphrase (empty for none): ").ConfigureAwait(false);
                if (next != await Ask("The same passphrase again: ").ConfigureAwait(false)) throw new ScriptException("The two passphrases differ.");
            }
        }
        key.Save(output, next);
        return $"The key was written to '{output}'{(next.Length == 0 ? ", without a passphrase" : "")}.\nFingerprint: {key.Fingerprint}\nPublic key:  {key.PublicLine}";
    }
}
