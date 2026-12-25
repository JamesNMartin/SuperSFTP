using SuperSFTP.Core;
using SuperSFTP.Core.Config;
using SuperSFTP.Panels;

namespace SuperSFTP.Main;

/// <summary>A tab: a remote session next to a local folder, or two local folders.</summary>
public sealed class SessionTab(Session? session, PanelState left, PanelState right)
{
    public Session? Session { get; } = session;
    public PanelState Left { get; } = left;
    public PanelState Right { get; } = right;
    public string? CustomName { get; set; }
    public int Color { get; set; } = session?.Data.Color ?? 0;
    public bool SynchronizeBrowsing { get; set; } = session?.Data.SynchronizeBrowsing ?? false;

    public string Title => CustomName ?? (Session == null
        ? $"{Name(Left.Path)} – {Name(Right.Path)}"
        : Session.Data.DisplayName);

    private static string Name(string path) => Path.GetFileName(Path.TrimEndingDirectorySeparator(path)) is { Length: > 0 } n ? n : path;

    /// <summary>The session as it is now, for workspaces and "Save as Site".</summary>
    public SessionData Snapshot()
    {
        var data = Session?.Data.Clone() ?? new SessionData();
        data.LocalDirectory = Left.Path;
        if (Session == null) data.OtherLocalDirectory = Right.Path; else data.RemoteDirectory = Right.Path;
        data.SynchronizeBrowsing = SynchronizeBrowsing;
        data.Color = Color;
        return data;
    }
}
