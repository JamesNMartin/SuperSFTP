using SuperSFTP.Core;
using SuperSFTP.Core.FileSystems;

namespace SuperSFTP.Panels;

/// <summary>What one side of a tab shows. Tabs share the two panel controls and swap these.</summary>
public sealed class PanelState(Session? session, string path)
{
    public Session? Session { get; } = session;
    public IFileSystem Fs => Session?.FileSystem ?? LocalFileSystem.Instance;
    public bool IsLocal => Session == null;
    public string Path { get; set; } = path;
    public List<string> Back { get; } = [];
    public List<string> Forward { get; } = [];
    public string Filter { get; set; } = "";
    public string? FocusedName { get; set; }
    public HashSet<string> SavedSelection { get; set; } = [];
    public Dictionary<string, long> DirectorySizes { get; } = [];
}
