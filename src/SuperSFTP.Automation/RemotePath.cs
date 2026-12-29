using System.Runtime.InteropServices;
using SuperSFTP.Core.Files;
using Paths = SuperSFTP.Core.Files.RemotePath;

namespace SuperSFTP.Automation;

/// <summary>Works with paths on the server as text, and says which local path belongs to which remote one.</summary>
/// <remarks>Written after the public description at https://winscp.net/eng/docs/library_remotepath.</remarks>
[ComVisible(true), ProgId("SuperSFTP.RemotePath"), Guid("0B1D2E9E-6C35-4B0C-9C2D-5F0D8E4A7A05")]
public sealed class RemotePath
{
    /// <summary>Puts a slash between the paths. When the second begins with one, it is the result.</summary>
    public static string Combine(string path1, string path2)
    {
        ArgumentNullException.ThrowIfNull(path1);
        ArgumentNullException.ThrowIfNull(path2);
        if (path1.Length == 0 || path2.StartsWith('/')) return path2;
        return path2.Length == 0 ? path1 : AddDirectorySeparator(path1) + path2;
    }

    [Obsolete("Use Combine.")]
    public static string CombinePaths(string path1, string path2) => Combine(path1, path2);

    /// <summary>Adds a slash at the end when there is none.</summary>
    public static string AddDirectorySeparator(string path)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        return path.EndsWith('/') ? path : path + "/";
    }

    /// <summary>What stands before the last slash: null for the root, and empty when there is no slash.</summary>
    public static string? GetDirectoryName(string? path)
    {
        if (path == null) return null;
        if (path.Length == 0) throw new ArgumentException("The path is empty.", nameof(path));
        if (path.Trim('/').Length == 0) return null;
        var slash = path.LastIndexOf('/');
        return slash < 0 ? "" : path[..slash].TrimEnd('/') is { Length: > 0 } directory ? directory : "/";
    }

    /// <summary>What stands after the last slash.</summary>
    public static string? GetFileName(string? path) => path?[(path.LastIndexOf('/') + 1)..];

    /// <summary>Makes a mask that fits this file only, for <see cref="TransferOptions.FileMask"/> and for methods that take a path with a mask.</summary>
    public static string EscapeFileMask(string fileMask)
    {
        ArgumentNullException.ThrowIfNull(fileMask);
        var name = fileMask.LastIndexOf('/') + 1;
        return fileMask[..name] + FileMask.Escape(fileMask[name..]);
    }

    /// <summary>Makes a target path that gives exactly this name.</summary>
    public static string EscapeOperationMask(string operationMask)
    {
        ArgumentNullException.ThrowIfNull(operationMask);
        var name = operationMask.LastIndexOf('/') + 1;
        return operationMask[..name] + NameMask.Literal(operationMask[name..]);
    }

    /// <summary>The local path that lies below the local root as the remote path does below the remote root.</summary>
    /// <exception cref="InvalidOperationException">The path is not below the root.</exception>
    public static string TranslateRemotePathToLocal(string remotePath, string remoteRoot, string localRoot)
    {
        ArgumentNullException.ThrowIfNull(remotePath);
        ArgumentNullException.ThrowIfNull(remoteRoot);
        ArgumentNullException.ThrowIfNull(localRoot);
        if (!Paths.IsSameOrUnder(remotePath, remoteRoot)) throw new InvalidOperationException($"The path '{remotePath}' is not under the root path '{remoteRoot}'.");
        var rest = remotePath[Math.Min(remotePath.Length, remoteRoot.TrimEnd('/').Length)..].TrimStart('/');
        return localRoot.TrimEnd('\\') + "\\" + rest.Replace('/', '\\');
    }

    /// <summary>The remote path that lies below the remote root as the local path does below the local root.</summary>
    /// <exception cref="InvalidOperationException">The path is not below the root.</exception>
    public static string TranslateLocalPathToRemote(string localPath, string localRoot, string remoteRoot)
    {
        ArgumentNullException.ThrowIfNull(localPath);
        ArgumentNullException.ThrowIfNull(localRoot);
        ArgumentNullException.ThrowIfNull(remoteRoot);
        var root = localRoot.TrimEnd('\\');
        // Windows does not tell upper from lower case.
        if (!localPath.TrimEnd('\\').Equals(root, StringComparison.OrdinalIgnoreCase) && !localPath.StartsWith(root + "\\", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"The path '{localPath}' is not under the root path '{localRoot}'.");
        var rest = localPath[Math.Min(localPath.Length, root.Length)..].TrimStart('\\');
        return remoteRoot.TrimEnd('/') + "/" + rest.Replace('\\', '/');
    }
}
