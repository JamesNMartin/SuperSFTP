using System.Runtime.InteropServices;
using SuperSFTP.Core.Files;

namespace SuperSFTP.Automation;

/// <summary>Works with remote paths as text. No session is needed.</summary>
public static class RemotePath
{
    /// <summary>Makes a mask that matches only this very path.</summary>
    public static string EscapeFileMask(string fileMask)
    {
        ArgumentNullException.ThrowIfNull(fileMask);
        var cut = fileMask.LastIndexOf('/') + 1;
        return fileMask[..cut] + fileMask[cut..].Replace("[", "[[]").Replace("*", "[*]").Replace("?", "[?]").Replace("<", "<<").Replace(">", ">>");
    }

    /// <summary>Makes an operation mask that gives this very name.</summary>
    public static string EscapeOperationMask(string operationMask)
    {
        ArgumentNullException.ThrowIfNull(operationMask);
        var cut = operationMask.LastIndexOf('/') + 1;
        return operationMask[..cut] + NameMask.Literal(operationMask[cut..]);
    }

    public static string Combine(string path1, string path2)
    {
        ArgumentNullException.ThrowIfNull(path1);
        ArgumentNullException.ThrowIfNull(path2);
        return path2.StartsWith('/') ? path2 : path1 + (path1.Length == 0 || path2.Length == 0 || path1.EndsWith('/') ? "" : "/") + path2;
    }

    public static string TranslateRemotePathToLocal(string remotePath, string remoteRoot, string localRoot) => Translate(remotePath, remoteRoot, '/', localRoot, '\\');
    public static string TranslateLocalPathToRemote(string localPath, string localRoot, string remoteRoot) => Translate(localPath, localRoot, '\\', remoteRoot, '/');

    private static string Translate(string path, string root, char separator, string otherRoot, char otherSeparator)
    {
        ArgumentNullException.ThrowIfNull(path);
        ArgumentNullException.ThrowIfNull(root);
        ArgumentNullException.ThrowIfNull(otherRoot);
        static string End(string p, char s) => p.Length > 0 && !p.EndsWith(s) ? p + s : p;
        (root, otherRoot) = (End(root, separator), End(otherRoot, otherSeparator));
        if (End(path, separator) == root) return otherRoot;
        if (!path.StartsWith(root, separator == '\\' ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)) throw new InvalidOperationException($"{path} does not start with {root}");
        return otherRoot + path[root.Length..].TrimStart(separator).Replace(separator, otherSeparator);
    }

    /// <summary>Null for the root, and empty for a name without a directory.</summary>
    public static string? GetDirectoryName(string? path)
    {
        if (path == null) return null;
        if (path.Length == 0) throw new ArgumentException("The path is empty.", nameof(path));
        var cut = path.LastIndexOf('/');
        return cut < 0 ? "" : cut > 0 ? path[..cut] : path.Length == 1 ? null : "/";
    }

    public static string? GetFileName(string? path) => path?[(path.LastIndexOf('/') + 1)..];

    public static string AddDirectorySeparator(string path) =>
        string.IsNullOrEmpty(path) ? throw new ArgumentException("The path is empty.", nameof(path)) : path.EndsWith('/') ? path : path + "/";
}

/// <summary>The same for scripts, which cannot call static methods.</summary>
[Guid("0B1D2E9E-6C35-4B0C-9C2D-5F0D8E4A7A05"), ProgId("SuperSFTP.RemotePath")]
public sealed class RemotePathObject
{
    public string EscapeFileMask(string fileMask) => RemotePath.EscapeFileMask(fileMask);
    public string EscapeOperationMask(string operationMask) => RemotePath.EscapeOperationMask(operationMask);
    public string Combine(string path1, string path2) => RemotePath.Combine(path1, path2);
    public string TranslateRemotePathToLocal(string remotePath, string remoteRoot, string localRoot) => RemotePath.TranslateRemotePathToLocal(remotePath, remoteRoot, localRoot);
    public string TranslateLocalPathToRemote(string localPath, string localRoot, string remoteRoot) => RemotePath.TranslateLocalPathToRemote(localPath, localRoot, remoteRoot);
    public string? GetDirectoryName(string? path) => RemotePath.GetDirectoryName(path);
    public string? GetFileName(string? path) => RemotePath.GetFileName(path);
    public string AddDirectorySeparator(string path) => RemotePath.AddDirectorySeparator(path);
}
