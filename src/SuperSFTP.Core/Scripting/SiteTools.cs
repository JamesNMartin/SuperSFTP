using SuperSFTP.Core.Config;
using SuperSFTP.Core.Files;
using SuperSFTP.Core.FileSystems;

namespace SuperSFTP.Core.Scripting;

/// <summary>Work of the console program that needs no script: /batchsettings, /fingerprintscan and /copyid.</summary>
public static class SiteTools
{
    /// <summary>Changes settings of all sites whose name matches a mask.</summary>
    public static IEnumerable<string> BatchSettings(ConfigStore config, IReadOnlyList<string> arguments)
    {
        if (arguments.Count == 0) throw new ScriptException("Specify a mask for the names of the sites.");
        if (arguments.Count == 1) throw new ScriptException("Specify the settings to change, as name=value.");
        if (!FileMask.TryParse(arguments[0], out var mask, out var problem)) throw new ScriptException(problem!);
        var values = arguments.Skip(1).Select(a => a.IndexOf('=') is > 0 and var eq ? (Name: a[..eq], Value: a[(eq + 1)..]) : throw new ScriptException($"Unknown or invalid raw setting '{a}'.")).ToList();
        // Everything is tried before anything is changed.
        var trial = new SessionData();
        foreach (var (name, value) in values) if (!trial.TrySetRaw(name, value)) throw new ScriptException($"Unknown or invalid raw setting '{name}={value}'.");
        if (config.NeedsMasterPassword) throw new ScriptException("The master password is needed to change sites.");

        var (matches, changes) = (0, 0);
        var lines = new List<string>();
        // As in WinSCP, "*" matches in any folder.
        foreach (var site in config.Sites.Where(s => mask!.Matches(s.Name, false)))
        {
            matches++;
            var before = site.GetRawSettings(includeSecrets: true).ToList();
            foreach (var (name, value) in values) site.TrySetRaw(name, value);
            var changed = !before.SequenceEqual(site.GetRawSettings(includeSecrets: true));
            if (changed) changes++;
            lines.Add($"{site.Name} - {(changed ? "changed" : "not changed")}");
        }
        if (changes > 0) config.SaveSites();
        return [.. lines, $"{matches} site(s) matched, {changes} changed."];
    }

    /// <summary>Asks a server for its key or certificate. Does not log in.</summary>
    public static async Task<string> FingerprintScanAsync(SessionData data, CancellationToken ct = default)
    {
        if (!data.CanConnect || (!data.IsSsh && data.Ftps == TlsMode.None)) throw new ScriptException("Specify a session with SSH or TLS/SSL.");
        data = data.Clone();
        data.SshHostKey = "";
        // The name is asked for before the server shows its key, but nobody logs in.
        if (data.UserName.Length == 0) data.UserName = "anonymous";
        var listener = new Listener();
        // An empty configuration, or a key that is already trusted would raise no question.
        await using var session = new Session(data, new ConfigStore { InMemory = true }, listener);
        try { await session.ConnectAsync(ct).ConfigureAwait(false); }
        catch (Exception e) when (listener.Question != null && !ct.IsCancellationRequested && e is (IOException or OperationCanceledException)) { }
        // A certificate that Windows trusts is not asked about.
        var found = listener.Question?.Fingerprint ?? session.Context.ServerFingerprint;
        if (found.Length == 0) throw new ScriptException("The server showed no key or certificate.");
        return $"SHA-256: {(found.Replace("SHA256:", ""))}{(listener.Question is { Details.Length: > 0 } q ? "\n" + q.Details : "")}";
    }

    private sealed class Listener : IInteraction
    {
        public TrustQuestion? Question { get; private set; }
        public Task<string[]?> PromptAsync(string title, string instructions, IReadOnlyList<Prompt> prompts, CancellationToken ct) => Task.FromResult<string[]?>(null);
        public Task<TrustAnswer> ConfirmTrustAsync(TrustQuestion question, CancellationToken ct) { Question = question; return Task.FromResult(TrustAnswer.Reject); }
        public void Banner(string text) { }
    }

    /// <summary>Lets the owner of a key log in. False when the server had the key already.</summary>
    public static async Task<bool> InstallPublicKeyAsync(IFileSystem server, string line, CancellationToken ct = default)
    {
        var q = RemotePath.ShellQuote(line);
        var result = await server.ExecuteAsync(
            $"umask 077; mkdir -p ~/.ssh && touch ~/.ssh/authorized_keys && if grep -qxF {q} ~/.ssh/authorized_keys; then echo present; else [ -z \"$(tail -c1 ~/.ssh/authorized_keys)\" ] || echo >> ~/.ssh/authorized_keys; printf '%s\\n' {q} >> ~/.ssh/authorized_keys; fi", null, ct).ConfigureAwait(false);
        if (result.ExitCode != 0) throw new FileSystemException(L.F($"The key could not be installed. {result.Error}").Trim());
        return !result.Output.Contains("present");
    }
}
