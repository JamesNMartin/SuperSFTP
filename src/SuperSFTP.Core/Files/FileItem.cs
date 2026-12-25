namespace SuperSFTP.Core.Files;

public enum FileKind { File, Directory, Link, Special }

/// <summary>One entry in a directory, local or remote.</summary>
public sealed record FileItem
{
    public required string Name { get; init; }
    /// <summary>Absolute path in the syntax of the file system it came from.</summary>
    public required string FullPath { get; init; }
    public FileKind Kind { get; init; }
    public long Size { get; init; }
    /// <summary>UTC; null when the server did not report one.</summary>
    public DateTime? Modified { get; init; }
    /// <summary>False when the listing only had a date or minutes, so comparisons must be coarser.</summary>
    public TimeSpan ModifiedPrecision { get; init; } = TimeSpan.FromSeconds(1);
    public Permissions? Permissions { get; init; }
    public string Owner { get; init; } = "";
    public string Group { get; init; } = "";
    public string? LinkTarget { get; init; }
    /// <summary>For links: whether the target is a directory.</summary>
    public bool LinkToDirectory { get; init; }
    public bool Hidden { get; init; }
    public FileAttributes LocalAttributes { get; init; }
    public string? ETag { get; init; }
    public bool Encrypted { get; init; }

    public bool IsParent => Name == "..";
    public bool IsDirectory => Kind == FileKind.Directory || (Kind == FileKind.Link && LinkToDirectory);
    public bool IsLink => Kind == FileKind.Link;
    public string Extension => IsDirectory ? "" : Path.GetExtension(Name).TrimStart('.');
}
