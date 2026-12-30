using SuperSFTP.Core.Config;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using SuperSFTP.Core.Files;

namespace SuperSFTP.Core.FileSystems;

/// <summary>The Windows file system behind the same interface as the servers.</summary>
public sealed class LocalFileSystem : IFileSystem
{
    public static LocalFileSystem Instance { get; } = new();
    public bool IsLocal => true;
    public bool IsConnected => true;
    public string Description => "Local";
    public Capability Capabilities => Capability.SetModified | Capability.Rename | Capability.ServerCopy | Capability.SymbolicLinks | Capability.HardLinks
        | Capability.Commands | Capability.Checksum | Capability.SpaceInfo | Capability.ResumeDownload | Capability.ResumeUpload | Capability.AtomicUpload | Capability.Concurrent;

    public Task ConnectAsync(CancellationToken ct = default) => Task.CompletedTask;
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    public Task KeepAliveAsync(CancellationToken ct = default) => Task.CompletedTask;
    public Task<string> GetHomeDirectoryAsync(CancellationToken ct = default) =>
        Task.FromResult(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments) is { Length: > 0 } d ? d : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
    public string Combine(string directory, string name) => Path.GetFullPath(Path.Combine(directory, name));
    public string? GetParent(string path) => Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)));
    public string GetName(string path) => Path.GetFileName(Path.TrimEndingDirectorySeparator(path)) is { Length: > 0 } n ? n : path;

    public Task<IReadOnlyList<FileItem>> ListAsync(string directory, CancellationToken ct = default) => Task.Run<IReadOnlyList<FileItem>>(() =>
    {
        var info = new DirectoryInfo(directory);
        if (!info.Exists) throw new RemoteFileNotFoundException(directory);
        var result = new List<FileItem>();
        try
        {
            foreach (var entry in info.EnumerateFileSystemInfos("*", new EnumerationOptions { AttributesToSkip = 0, IgnoreInaccessible = false }))
            {
                ct.ThrowIfCancellationRequested();
                result.Add(ToItem(entry));
            }
        }
        catch (UnauthorizedAccessException e) { throw new FileSystemException(L.F($"Access to '{directory}' is denied."), e); }
        return result;
    }, ct);

    private static FileItem ToItem(FileSystemInfo entry)
    {
        var directory = entry.Attributes.HasFlag(FileAttributes.Directory);
        var link = entry.LinkTarget;
        return new FileItem
        {
            Name = entry.Name, FullPath = entry.FullName,
            Kind = link != null ? FileKind.Link : directory ? FileKind.Directory : FileKind.File,
            LinkTarget = link, LinkToDirectory = directory,
            Size = entry is FileInfo f ? f.Length : 0, Modified = entry.LastWriteTimeUtc, ModifiedPrecision = TimeSpan.FromTicks(1),
            LocalAttributes = entry.Attributes, Hidden = (entry.Attributes & (FileAttributes.Hidden | FileAttributes.System)) != 0,
        };
    }

    public Task<FileItem?> StatAsync(string path, CancellationToken ct = default) => Task.Run(() =>
        Directory.Exists(path) ? ToItem(new DirectoryInfo(path)) with { Name = GetName(path) } : File.Exists(path) ? ToItem(new FileInfo(path)) : null, ct);

    public Task CreateDirectoryAsync(string path, CancellationToken ct = default) => Task.Run(() => Directory.CreateDirectory(path), ct);

    public Task DeleteAsync(FileItem item, CancellationToken ct = default) => Task.Run(() =>
    {
        if ((item.LocalAttributes & FileAttributes.ReadOnly) != 0) File.SetAttributes(item.FullPath, item.LocalAttributes & ~FileAttributes.ReadOnly);
        if (item.IsDirectory) Directory.Delete(item.FullPath, recursive: false); else File.Delete(item.FullPath);
    }, ct);

    public Task RenameAsync(string from, string to, CancellationToken ct = default) => Task.Run(() =>
    {
        if (Directory.Exists(from)) Directory.Move(from, to); else File.Move(from, to, overwrite: true);
    }, ct);

    public Task CopyAsync(FileItem source, string to, CancellationToken ct = default) => Task.Run(() =>
    {
        if (!source.IsDirectory) { File.Copy(source.FullPath, to, overwrite: true); return; }
        Directory.CreateDirectory(to);
        foreach (var folder in Directory.EnumerateDirectories(source.FullPath, "*", SearchOption.AllDirectories))
            Directory.CreateDirectory(Path.Combine(to, Path.GetRelativePath(source.FullPath, folder)));
        foreach (var file in Directory.EnumerateFiles(source.FullPath, "*", SearchOption.AllDirectories))
        {
            ct.ThrowIfCancellationRequested();
            File.Copy(file, Path.Combine(to, Path.GetRelativePath(source.FullPath, file)), overwrite: true);
        }
    }, ct);

    public Task CreateLinkAsync(string linkPath, string target, bool symbolic, CancellationToken ct = default) => Task.Run(() =>
    {
        if (linkPath.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase)) { CreateShortcut(linkPath, target); return; }
        if (!symbolic) throw new FileSystemException("Use a symbolic link or a shortcut (.lnk) on this computer.");
        if (Directory.Exists(Path.Combine(Path.GetDirectoryName(linkPath)!, target))) Directory.CreateSymbolicLink(linkPath, target);
        else File.CreateSymbolicLink(linkPath, target);
    }, ct);

    private static void CreateShortcut(string path, string target)
    {
        dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell")!)!;
        dynamic shortcut = shell.CreateShortcut(path);
        shortcut.TargetPath = target;
        shortcut.Save();
    }

    public Task SetAttributesAsync(string path, AttributeChange change, CancellationToken ct = default) => Task.Run(() =>
    {
        if (change.Modified is { } m) { if (Directory.Exists(path)) Directory.SetLastWriteTimeUtc(path, m); else File.SetLastWriteTimeUtc(path, m); }
        if (change.LocalAttributes is { } a) File.SetAttributes(path, a);
    }, ct);

    public async Task DownloadAsync(string path, Stream destination, long offset, CancellationToken ct = default)
    {
        await using var source = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 17, FileOptions.Asynchronous | FileOptions.SequentialScan);
        source.Position = offset;
        await source.CopyToAsync(destination, 1 << 17, ct).ConfigureAwait(false);
    }

    public async Task UploadAsync(Stream source, string path, long offset, long length, CancellationToken ct = default)
    {
        await using var destination = new FileStream(path, offset == 0 ? FileMode.Create : FileMode.Open, FileAccess.Write, FileShare.Read, 1 << 17, FileOptions.Asynchronous);
        destination.Position = offset;
        await source.CopyToAsync(destination, 1 << 17, ct).ConfigureAwait(false);
    }

    public async Task<CommandResult> ExecuteAsync(string command, string? workingDirectory, CancellationToken ct = default)
    {
        using var process = new Process
        {
            StartInfo = new ProcessStartInfo(Environment.GetEnvironmentVariable("ComSpec") ?? "cmd.exe")
            {
                Arguments = $"/e:on /v:off /s /c \"{command}\"", WorkingDirectory = workingDirectory ?? "", UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true,
            },
        };
        process.Start();
        var output = process.StandardOutput.ReadToEndAsync(ct);
        var error = process.StandardError.ReadToEndAsync(ct);
        try { await process.WaitForExitAsync(ct).ConfigureAwait(false); }
        catch (OperationCanceledException) { process.Kill(entireProcessTree: true); throw; }
        return new(process.ExitCode, await output.ConfigureAwait(false), await error.ConfigureAwait(false));
    }

    public Task<string> ChecksumAsync(string path, string algorithm, CancellationToken ct = default) => HashFileAsync(path, algorithm, ct);

    public static async Task<string> HashFileAsync(string path, string algorithm, CancellationToken ct = default)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 1 << 17, FileOptions.Asynchronous | FileOptions.SequentialScan);
        var name = algorithm.ToLowerInvariant().Replace("-", "") switch
        {
            "md5" => HashAlgorithmName.MD5, "sha1" => HashAlgorithmName.SHA1, "sha256" => HashAlgorithmName.SHA256,
            "sha384" => HashAlgorithmName.SHA384, "sha512" => HashAlgorithmName.SHA512,
            _ => throw new FileSystemException(L.F($"Checksum algorithm '{algorithm}' is not supported.")),
        };
        using var hash = IncrementalHash.CreateHash(name);
        var buffer = new byte[1 << 17];
        int read;
        while ((read = await stream.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0) hash.AppendData(buffer, 0, read);
        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    public Task<SpaceInfo?> GetSpaceAsync(string path, CancellationToken ct = default) => Task.Run(() =>
    {
        var root = Path.GetPathRoot(path);
        if (string.IsNullOrEmpty(root) || root.StartsWith(@"\\", StringComparison.Ordinal)) return null;
        var drive = new DriveInfo(root);
        return drive.IsReady ? new SpaceInfo(drive.TotalSize, drive.TotalFreeSpace, drive.AvailableFreeSpace) : null;
    }, ct);

    public IReadOnlyList<InfoLine> GetInfo() => [new("Computer", Environment.MachineName), new("Operating system", Environment.OSVersion.VersionString)];
    public string? GetPublicUrl(string path, TimeSpan validity) => new Uri(path).AbsoluteUri;
    public Task LockAsync(string path, bool locked, CancellationToken ct = default) => throw new FileSystemException("Local files cannot be locked.");

    /// <summary>Replaces characters Windows does not allow, in the reversible %XX form.</summary>
    public static string ToValidName(string name)
    {
        var sb = new StringBuilder(name.Length);
        for (var i = 0; i < name.Length; i++)
        {
            var c = name[i];
            if (c < 32 || "<>:\"/\\|?*".Contains(c) || (i == name.Length - 1 && c is ' ' or '.')) sb.Append('%').Append(((int)c).ToString("X2"));
            else sb.Append(c);
        }
        var result = sb.ToString();
        var stem = result.Split('.')[0];
        string[] reserved = ["CON", "PRN", "AUX", "NUL"];
        if (reserved.Contains(stem, StringComparer.OrdinalIgnoreCase) || (stem.Length == 4 && char.IsAsciiDigit(stem[3]) && stem[3] != '0'
            && (stem.StartsWith("COM", StringComparison.OrdinalIgnoreCase) || stem.StartsWith("LPT", StringComparison.OrdinalIgnoreCase))))
            result = stem + "%00" + result[stem.Length..];
        return result;
    }

    /// <summary>Undoes <see cref="ToValidName"/> for uploads.</summary>
    public static string FromValidName(string name)
    {
        if (!name.Contains('%')) return name;
        var sb = new StringBuilder(name.Length);
        for (var i = 0; i < name.Length; i++)
        {
            if (name[i] == '%' && i + 2 < name.Length && byte.TryParse(name.AsSpan(i + 1, 2), System.Globalization.NumberStyles.HexNumber, null, out var b)
                && (b < 32 || "<>:\"\\|?*".Contains((char)b) || (i + 3 == name.Length && (char)b is ' ' or '.')))
            {
                if (b != 0) sb.Append((char)b);
                i += 2;
            }
            else sb.Append(name[i]);
        }
        return sb.ToString();
    }
}
