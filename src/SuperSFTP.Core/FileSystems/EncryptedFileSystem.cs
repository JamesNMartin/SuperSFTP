using SuperSFTP.Core.Config;
using SuperSFTP.Core.Files;

namespace SuperSFTP.Core.FileSystems;

/// <summary>
/// Encrypts what goes to another file system. Callers see plain names and contents. What was on the server without encryption
/// stays usable under its own name, and a file is encrypted when it is uploaded again.
/// </summary>
/// <param name="names">Shared by the connections of a session.</param>
/// <param name="plainLevels">How many levels from the root keep their names: 1 for S3, whose buckets have strict rules for names.</param>
public sealed class EncryptedFileSystem(IFileSystem inner, FileCipher cipher, EncryptedFileSystem.NameCache names, int plainLevels = 0) : IFileSystem
{
    /// <summary>For each path, the last part of its name on the server.</summary>
    public sealed class NameCache
    {
        private readonly Dictionary<string, string> _names = new(StringComparer.Ordinal);
        internal string? Find(string path) { lock (_names) return _names.GetValueOrDefault(path); }
        internal void Set(string path, string name) { lock (_names) _names[path] = name; }
        internal void Forget(string path) { lock (_names) foreach (var known in _names.Keys.Where(k => RemotePath.IsSameOrUnder(k, path)).ToList()) _names.Remove(known); }
    }

    public bool IsLocal => false;
    // The server has other bytes than the caller, so it can neither continue in the middle nor calculate a checksum nor give out links.
    public Capability Capabilities => inner.Capabilities & ~(Capability.ResumeDownload | Capability.ResumeUpload | Capability.Checksum | Capability.FileUrl);
    public bool IsConnected => inner.IsConnected;
    public string Description => inner.Description;

    public Task ConnectAsync(CancellationToken ct = default) => inner.ConnectAsync(ct);
    public string Combine(string directory, string name) => inner.Combine(directory, name);
    public string? GetParent(string path) => inner.GetParent(path);
    public string GetName(string path) => inner.GetName(path);
    public Task KeepAliveAsync(CancellationToken ct = default) => inner.KeepAliveAsync(ct);
    public IReadOnlyList<InfoLine> GetInfo() => [.. inner.GetInfo(), new InfoLine(L.T("File encryption"), "AES-256-GCM")];
    public string? GetPublicUrl(string path, TimeSpan validity) => null;
    public ValueTask DisposeAsync() => inner.DisposeAsync();

    // ---- Names ----

    private bool KeepsName(string path) => path.Count(c => c == '/') <= plainLevels;
    private string Encrypted(string path) => KeepsName(path) ? RemotePath.GetFileName(path) : cipher.EncryptName(RemotePath.GetFileName(path));
    private static string Join(string directory, string name) => RemotePath.WithSlash(directory) + name;

    /// <summary>The path on the server. What does not exist there gets an encrypted name.</summary>
    private async Task<string> ResolveAsync(string path, CancellationToken ct)
    {
        path = RemotePath.TrimEnd(RemotePath.Normalize(path));
        if (path is "/" or "" or ".") return path;
        var directory = await ResolveAsync(RemotePath.GetDirectory(path), ct).ConfigureAwait(false);
        if (names.Find(path) is not { } name)
        {
            await FindAsync(directory, path, ct).ConfigureAwait(false);
            name = names.Find(path) ?? Encrypted(path);
        }
        return Join(directory, name);
    }

    /// <summary>Looks for the encrypted name and then for the plain one, and remembers which it is.</summary>
    private async Task<FileItem?> FindAsync(string directory, string path, CancellationToken ct)
    {
        var encrypted = Encrypted(path);
        foreach (var name in new[] { names.Find(path) ?? encrypted, encrypted, RemotePath.GetFileName(path) }.Distinct())
        {
            if (await inner.StatAsync(Join(directory, name), ct).ConfigureAwait(false) is not { } item) continue;
            names.Set(path, name);
            return item with { Name = name };
        }
        names.Set(path, encrypted);
        return null;
    }

    private static bool IsPlain(string path, string onServer) => RemotePath.GetFileName(path) == RemotePath.GetFileName(onServer);

    /// <summary>The same entry as the caller sees it.</summary>
    private FileItem Reveal(FileItem item, string path)
    {
        var encrypted = !IsPlain(path, item.Name);
        return item with
        {
            Name = RemotePath.GetFileName(path) is { Length: > 0 } name ? name : item.Name, FullPath = path, Encrypted = encrypted,
            Size = encrypted && !item.IsDirectory ? FileCipher.PlainSize(item.Size) ?? item.Size : item.Size,
            LinkTarget = item.LinkTarget == null ? null : string.Join('/', item.LinkTarget.Split('/').Select(n => cipher.DecryptName(n) ?? n)),
            Hidden = encrypted ? RemotePath.GetFileName(path).StartsWith('.') : item.Hidden,
        };
    }

    public async Task<string> GetHomeDirectoryAsync(CancellationToken ct = default)
    {
        var path = "/";
        foreach (var name in (await inner.GetHomeDirectoryAsync(ct).ConfigureAwait(false)).Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            path = Join(path, cipher.DecryptName(name) ?? name);
            names.Set(path, name);
        }
        return path;
    }

    public async Task<IReadOnlyList<FileItem>> ListAsync(string directory, CancellationToken ct = default)
    {
        directory = RemotePath.TrimEnd(RemotePath.Normalize(directory));
        var onServer = await ResolveAsync(directory, ct).ConfigureAwait(false);
        var items = await Named(directory, () => inner.ListAsync(onServer, ct)).ConfigureAwait(false);
        var result = new Dictionary<string, FileItem>(StringComparer.Ordinal);
        // If a file is there both ways, the encrypted one is the newer. It hides the other, as it does for all operations.
        foreach (var (item, name) in items.Select(i => (i, cipher.DecryptName(i.Name))).OrderBy(i => i.Item2 != null))
        {
            var path = Join(directory, name ?? item.Name);
            names.Set(path, item.Name);
            result[path] = Reveal(item, path);
        }
        return [.. result.Values];
    }

    public async Task<FileItem?> StatAsync(string path, CancellationToken ct = default)
    {
        path = RemotePath.TrimEnd(RemotePath.Normalize(path));
        if (path == "/") return await inner.StatAsync(path, ct).ConfigureAwait(false);
        var directory = await ResolveAsync(RemotePath.GetDirectory(path), ct).ConfigureAwait(false);
        return await FindAsync(directory, path, ct).ConfigureAwait(false) is { } item ? Reveal(item, path) : null;
    }

    /// <summary>Errors about missing files get the name that the caller knows.</summary>
    private async Task<T> Named<T>(string path, Func<Task<T>> action)
    {
        try { return await action().ConfigureAwait(false); }
        catch (RemoteFileNotFoundException e) { names.Forget(path); throw new RemoteFileNotFoundException(path, e); }
    }

    private async Task On(string path, Func<string, Task> action, CancellationToken ct)
    {
        var onServer = await ResolveAsync(path, ct).ConfigureAwait(false);
        await Named(path, async () => { await action(onServer).ConfigureAwait(false); return true; }).ConfigureAwait(false);
    }

    // ---- Operations ----

    public Task CreateDirectoryAsync(string path, CancellationToken ct = default) => On(path, p => inner.CreateDirectoryAsync(p, ct), ct);
    public Task SetAttributesAsync(string path, AttributeChange change, CancellationToken ct = default) => On(path, p => inner.SetAttributesAsync(p, change, ct), ct);
    public Task LockAsync(string path, bool locked, CancellationToken ct = default) => On(path, p => inner.LockAsync(p, locked, ct), ct);

    public async Task DeleteAsync(FileItem item, CancellationToken ct = default)
    {
        await On(item.FullPath, p => inner.DeleteAsync(item with { Name = RemotePath.GetFileName(p), FullPath = p }, ct), ct).ConfigureAwait(false);
        names.Forget(RemotePath.TrimEnd(item.FullPath));
    }

    /// <summary>The name tells whether the content is encrypted. What is moved or copied must therefore keep its kind of name.</summary>
    private async Task PlaceAsync(string from, string to, Func<string, string, Task> action, CancellationToken ct)
    {
        to = RemotePath.TrimEnd(RemotePath.Normalize(to));
        var source = await ResolveAsync(from, ct).ConfigureAwait(false);
        var before = await ResolveAsync(to, ct).ConfigureAwait(false);
        var target = Join(RemotePath.GetDirectory(before), IsPlain(from, source) ? RemotePath.GetFileName(to) : Encrypted(to));
        await Named(from, async () => { await action(source, target).ConfigureAwait(false); return true; }).ConfigureAwait(false);
        names.Forget(to);
        names.Set(to, RemotePath.GetFileName(target));
        await RemoveOtherAsync(before, target, ct).ConfigureAwait(false);
    }

    /// <summary>Removes the file that was replaced when it had the other kind of name.</summary>
    private async Task RemoveOtherAsync(string before, string now, CancellationToken ct)
    {
        if (before != now && await inner.StatAsync(before, ct).ConfigureAwait(false) is { Kind: not FileKind.Directory } old) await inner.DeleteAsync(old with { FullPath = before }, ct).ConfigureAwait(false);
    }

    public async Task RenameAsync(string from, string to, CancellationToken ct = default)
    {
        await PlaceAsync(from, to, (source, target) => inner.RenameAsync(source, target, ct), ct).ConfigureAwait(false);
        names.Forget(RemotePath.TrimEnd(from));
    }

    public Task CopyAsync(FileItem source, string to, CancellationToken ct = default) =>
        PlaceAsync(source.FullPath, to, (from, target) => inner.CopyAsync(source with { Name = RemotePath.GetFileName(from), FullPath = from }, target, ct), ct);

    public async Task CreateLinkAsync(string linkPath, string target, bool symbolic, CancellationToken ct = default)
    {
        linkPath = RemotePath.TrimEnd(RemotePath.Normalize(linkPath));
        // Translates the target part by part, so that a relative one stays relative.
        var at = RemotePath.IsAbsolute(target) ? "/" : RemotePath.GetDirectory(linkPath);
        var parts = target.Split('/');
        var plain = false;
        for (var i = 0; i < parts.Length; i++)
        {
            if (parts[i] is "" or ".") continue;
            at = RemotePath.Combine(at, parts[i]);
            if (parts[i] == "..") continue;
            var name = RemotePath.GetFileName(await ResolveAsync(at, ct).ConfigureAwait(false));
            plain = name == parts[i];
            parts[i] = name;
        }
        var link = await ResolveAsync(linkPath, ct).ConfigureAwait(false);
        if (plain) link = Join(RemotePath.GetDirectory(link), RemotePath.GetFileName(linkPath));
        await inner.CreateLinkAsync(link, string.Join('/', parts), symbolic, ct).ConfigureAwait(false);
        names.Set(linkPath, RemotePath.GetFileName(link));
    }

    public Task DownloadAsync(string path, Stream destination, long offset, CancellationToken ct = default) => On(path, async p =>
    {
        if (IsPlain(path, p)) { await inner.DownloadAsync(p, destination, offset, ct).ConfigureAwait(false); return; }
        if (offset > 0) throw new FileSystemException(L.T("Encrypted transfers cannot be resumed."));
        await using var decryptor = cipher.Decrypt(destination);
        await inner.DownloadAsync(p, decryptor, 0, ct).ConfigureAwait(false);
        await decryptor.Complete(ct).ConfigureAwait(false);
    }, ct);

    public async Task UploadAsync(Stream source, string path, long offset, long length, CancellationToken ct = default)
    {
        if (offset > 0) throw new FileSystemException(L.T("Encrypted transfers cannot be resumed."));
        path = RemotePath.TrimEnd(RemotePath.Normalize(path));
        var before = await ResolveAsync(path, ct).ConfigureAwait(false);
        var target = Join(RemotePath.GetDirectory(before), Encrypted(path));
        await using (var encryptor = cipher.Encrypt(source))
            await Named(path, async () => { await inner.UploadAsync(encryptor, target, 0, FileCipher.EncryptedSize(length), ct).ConfigureAwait(false); return true; }).ConfigureAwait(false);
        names.Set(path, RemotePath.GetFileName(target));
        await RemoveOtherAsync(before, target, ct).ConfigureAwait(false);
    }

    /// <summary>The command itself runs as it is, so it sees the names on the server.</summary>
    public async Task<CommandResult> ExecuteAsync(string command, string? workingDirectory, CancellationToken ct = default) =>
        await inner.ExecuteAsync(command, workingDirectory == null ? null : await ResolveAsync(workingDirectory, ct).ConfigureAwait(false), ct).ConfigureAwait(false);

    public async Task<IShell> OpenShellAsync(string? directory, int columns, int rows, CancellationToken ct = default) =>
        await inner.OpenShellAsync(directory == null ? null : await ResolveAsync(directory, ct).ConfigureAwait(false), columns, rows, ct).ConfigureAwait(false);

    public async Task<string> ChecksumAsync(string path, string algorithm, CancellationToken ct = default)
    {
        var onServer = await ResolveAsync(path, ct).ConfigureAwait(false);
        if (!IsPlain(path, onServer)) throw new FileSystemException(L.T("The server cannot calculate checksums of encrypted files."));
        return await Named(path, () => inner.ChecksumAsync(onServer, algorithm, ct)).ConfigureAwait(false);
    }

    public async Task<SpaceInfo?> GetSpaceAsync(string path, CancellationToken ct = default) => await inner.GetSpaceAsync(await ResolveAsync(path, ct).ConfigureAwait(false), ct).ConfigureAwait(false);
}
