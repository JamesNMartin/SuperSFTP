using System.Text;
using SuperSFTP.Core.Config;
using SuperSFTP.Core.Files;
using SuperSFTP.Core.FileSystems;

namespace SuperSFTP.Core.Scripting;

/// <summary>What the command line can do with sites and servers besides running scripts.</summary>
public static class SiteTools
{
    /// <summary>Changes settings of all stored sites whose name fits a mask. The arguments are the mask and then name=value.</summary>
    /// <returns>Lines for the user, the last one with the numbers.</returns>
    /// <exception cref="ScriptException">Something is not valid. Nothing was changed then.</exception>
    public static IReadOnlyList<string> BatchSettings(ConfigStore config, IReadOnlyList<string> arguments)
    {
        if (arguments.Count < 2) throw new ScriptException("Specify a mask for the sites and at least one name=value.");
        var settings = arguments.Skip(1).Select(ProgramArguments.SplitSetting).ToList();
        var trial = new SessionData();
        foreach (var (name, value) in settings) if (!trial.TrySetRaw(name, value)) throw new ScriptException($"Unknown or invalid raw setting '{name}={value}'.");

        // A mask without a slash is for the name alone, one with a slash includes the folders.
        var masks = arguments[0].Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(m => (Whole: m.Contains('/'), Mask: new Wildcard(m.TrimStart('/')))).ToList();
        var matching = config.Sites.Where(s => masks.Exists(m => m.Mask.Matches(m.Whole ? s.Name : s.SiteName))).ToList();
        var lines = new List<string>();
        foreach (var site in matching)
        {
            var before = site.GetRawSettings(includeSecrets: true).ToList();
            foreach (var (name, value) in settings) site.TrySetRaw(name, value);
            if (!before.SequenceEqual(site.GetRawSettings(includeSecrets: true))) lines.Add($"Changed: {site.Name}");
        }
        var changed = lines.Count;
        if (changed > 0) config.SaveSites();
        lines.Add($"{matching.Count} site(s) matched, {changed} changed.");
        return lines;
    }

    /// <summary>Notes the key that a server shows, and goes no further.</summary>
    private sealed class Scanner : IInteraction
    {
        public TrustQuestion? Seen { get; private set; }
        public Task<TrustAnswer> ConfirmTrustAsync(TrustQuestion question, CancellationToken ct) { Seen ??= question; return Task.FromResult(TrustAnswer.Reject); }
        public Task<string[]?> PromptAsync(string title, string instructions, IReadOnlyList<Prompt> prompts, CancellationToken ct) => Task.FromResult<string[]?>(null);
        public void Banner(string text) { }
    }

    /// <summary>The fingerprint of a server's host key or certificate, without logging in.</summary>
    public static async Task<string> FingerprintScanAsync(SessionData site, CancellationToken ct = default)
    {
        if (!site.CanConnect) throw new ScriptException("Specify the server, such as sftp://example.com.");
        // What was accepted before must not hide the question. A password is not needed and is not sent.
        var data = site.Clone();
        (data.SshHostKey, data.Password, data.TryAgent, data.PublicKeyFile) = ("", "", false, "");
        // The key comes before the login, but without a name the login would not begin.
        if (data.UserName.Length == 0) data.UserName = "anonymous";
        var scanner = new Scanner();
        await using var session = new Session(data, new ConfigStore { InMemory = true }, scanner);
        try { await session.ConnectAsync(ct).ConfigureAwait(false); }
        catch (Exception e) when (e is IOException && !ct.IsCancellationRequested && (scanner.Seen != null || session.Context.ServerFingerprint.Length > 0)) { }
        // A certificate that Windows trusts raises no question.
        var print = scanner.Seen?.Fingerprint ?? session.Context.ServerFingerprint;
        // In this form, the switch -hostkey takes it.
        return print.Length > 0 ? print.Replace("SHA256:", "") : throw new ScriptException("The server showed neither a host key nor a certificate.");
    }

    /// <summary>Adds a public key to those that may log in on the server.</summary>
    /// <returns>False when it was there already.</returns>
    public static async Task<bool> InstallPublicKeyAsync(IFileSystem fs, string line, CancellationToken ct = default)
    {
        static string KeyOf(string text) => text.Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault(p => p.StartsWith("AAAA", StringComparison.Ordinal)) ?? "";
        line = line.Trim();
        if (KeyOf(line).Length == 0 || line.Contains('\n')) throw new ScriptException("This is not a public key.");

        var folder = fs.Combine(await fs.GetHomeDirectoryAsync(ct).ConfigureAwait(false), ".ssh");
        var file = fs.Combine(folder, "authorized_keys");
        // OpenSSH ignores the file when others may write to it.
        var protects = fs.Capabilities.HasFlag(Capability.Permissions);
        if (await fs.StatAsync(folder, ct).ConfigureAwait(false) == null)
        {
            await fs.CreateDirectoryAsync(folder, ct).ConfigureAwait(false);
            if (protects) await fs.SetAttributesAsync(folder, new() { Permissions = new(0b111_000_000) }, ct).ConfigureAwait(false);
        }
        var existing = await fs.StatAsync(file, ct).ConfigureAwait(false);
        using var content = new MemoryStream();
        if (existing != null)
        {
            await fs.DownloadAsync(file, content, 0, ct).ConfigureAwait(false);
            var text = Encoding.UTF8.GetString(content.ToArray());
            if (text.Split('\n').Any(l => !l.TrimStart().StartsWith('#') && l.Split(' ', '\t').Contains(KeyOf(line)))) return false;
        }

        var added = Encoding.UTF8.GetBytes((content.Length > 0 && content.ToArray()[^1] != '\n' ? "\n" : "") + line + "\n");
        if (existing != null && content.Length > 0 && fs.Capabilities.HasFlag(Capability.ResumeUpload))
        {
            // Only the end is written, so that the other keys survive a broken connection.
            using var end = new MemoryStream(added);
            await fs.UploadAsync(end, file, content.Length, added.Length, ct).ConfigureAwait(false);
        }
        else
        {
            using var whole = new MemoryStream([.. content.ToArray(), .. added]);
            await fs.UploadAsync(whole, file, 0, whole.Length, ct).ConfigureAwait(false);
        }
        if (existing == null && protects) await fs.SetAttributesAsync(file, new() { Permissions = new(0b110_000_000) }, ct).ConfigureAwait(false);
        return true;
    }
}
