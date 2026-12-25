namespace SuperSFTP.Core.Files;

/// <summary>Unix-style path helpers. Remote paths always use forward slashes, whatever the server runs.</summary>
public static class RemotePath
{
    public static bool IsAbsolute(string path) => path.StartsWith('/');

    public static string Combine(string directory, string name)
    {
        if (IsAbsolute(name)) return Normalize(name);
        return directory.Length == 0 ? name : Normalize(directory.EndsWith('/') ? directory + name : directory + "/" + name);
    }

    /// <summary>Collapses "//", "." and ".." without touching the server.</summary>
    public static string Normalize(string path)
    {
        if (path.Length == 0) return path;
        var absolute = IsAbsolute(path);
        var parts = new List<string>();
        foreach (var part in path.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (part == ".") continue;
            if (part == ".." && parts.Count > 0 && parts[^1] != "..") parts.RemoveAt(parts.Count - 1);
            else if (part != ".." || !absolute) parts.Add(part);
        }
        var joined = string.Join('/', parts);
        return absolute ? "/" + joined : joined.Length == 0 ? "." : joined;
    }

    public static string TrimEnd(string path) => path.Length > 1 ? path.TrimEnd('/') is { Length: > 0 } t ? t : "/" : path;
    public static string WithSlash(string path) => path.EndsWith('/') ? path : path + "/";

    public static string GetFileName(string path)
    {
        path = TrimEnd(path);
        var i = path.LastIndexOf('/');
        return i < 0 ? path : path[(i + 1)..];
    }

    public static string GetDirectory(string path)
    {
        path = TrimEnd(path);
        var i = path.LastIndexOf('/');
        return i < 0 ? "" : i == 0 ? "/" : path[..i];
    }

    public static bool IsSameOrUnder(string path, string root)
    {
        path = TrimEnd(path);
        root = TrimEnd(root);
        return path == root || root == "/" || path.StartsWith(root + "/", StringComparison.Ordinal);
    }

    /// <summary>Quotes a string so a POSIX shell sees it literally.</summary>
    public static string ShellQuote(string value) => "'" + value.Replace("'", "'\\''") + "'";
}
