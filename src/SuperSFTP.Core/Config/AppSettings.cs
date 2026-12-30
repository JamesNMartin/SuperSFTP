using SuperSFTP.Core.Transfer;

namespace SuperSFTP.Core.Config;

public enum DoubleClickAction { Open, Copy, Edit }
public enum SizeFormat { Bytes, Kilobytes, Short }
public enum QueueVisibility { Show, HideWhenEmpty, Hide }
public enum AppTheme { System, Light, Dark }
/// <summary>What the windows are made of, behind their content.</summary>
public enum WindowMaterial { Mica, MicaAlt, Acrylic }

public sealed class CustomCommand
{
    public string Name { get; set; } = "";
    public string Command { get; set; } = "";
    public bool Local { get; set; }
    public bool ApplyToDirectories { get; set; }
    public bool Recursive { get; set; }
    public bool ShowResults { get; set; }
    public bool CopyResults { get; set; }
    public string Shortcut { get; set; } = "";
}

public sealed class EditorPreference
{
    public string Mask { get; set; } = "*.*";
    /// <summary>Empty for the internal editor, otherwise a command line in which !.! is the file.</summary>
    public string ExternalCommand { get; set; } = "";
    public bool SystemDefault { get; set; }
    public string Describe() => SystemDefault ? L.T("System default application") : ExternalCommand.Length > 0 ? ExternalCommand : L.T("Internal editor");
}

public sealed class FileColorRule
{
    public string Mask { get; set; } = "";
    public int Color { get; set; } = 0xE81123;
}

public sealed class TransferPreset
{
    public string Name { get; set; } = "";
    public CopyOptions Options { get; set; } = new();
    /// <summary>When any is set, the preset is picked automatically for matching sessions.</summary>
    public string AutoHostMask { get; set; } = "";
    public string AutoUserMask { get; set; } = "";
    public string AutoRemoteDirectoryMask { get; set; } = "";
    public string AutoLocalDirectoryMask { get; set; } = "";
    public bool HasRule => (AutoHostMask + AutoUserMask + AutoRemoteDirectoryMask + AutoLocalDirectoryMask).Length > 0;
}

public sealed class ColumnSetting
{
    public string Id { get; set; } = "";
    public double Width { get; set; }
    public bool Visible { get; set; } = true;
}

public sealed class PanelSettings
{
    public List<ColumnSetting> Columns { get; set; } = [];
    public string SortColumn { get; set; } = "Name";
    public bool SortDescending { get; set; }
    public bool ShowTree { get; set; }
    public bool ShowStatusBar { get; set; } = true;
    public bool Thumbnails { get; set; }
    public string LastDirectory { get; set; } = "";
    /// <summary>Toolbar groups the user switched off: History, Navigation, File, Selection.</summary>
    public List<string> HiddenToolbars { get; set; } = [];
    public double TreeWidth { get; set; } = 200;
}

public sealed class Bookmark
{
    public string Path { get; set; } = "";
    public string Name { get; set; } = "";
    /// <summary>Site the remote bookmark belongs to; empty when shared by every session.</summary>
    public string Site { get; set; } = "";
    public bool Local { get; set; }
}

public sealed class LocationProfile
{
    public string Name { get; set; } = "";
    public string Local { get; set; } = "";
    public string Remote { get; set; } = "";
    public string Site { get; set; } = "";
}

public sealed class Workspace
{
    public string Name { get; set; } = "";
    public List<SessionData> Sessions { get; set; } = [];
    public int ActiveIndex { get; set; }
}

public sealed class AppSettings
{
    // Confirmations
    public bool ConfirmOverwriting { get; set; } = true;
    public bool ConfirmDeleting { get; set; } = true;
    public bool ConfirmTransferring { get; set; } = true;
    public bool ConfirmRecycling { get; set; } = true;
    public bool ConfirmClosingSession { get; set; } = true;
    public bool ConfirmExitOnCompletion { get; set; } = true;
    public bool ConfirmResume { get; set; } = true;
    public bool ConfirmSynchronizeSummary { get; set; } = true;
    public bool ContinueOnError { get; set; }
    public bool BeepOnFinish { get; set; }
    public int BeepOnFinishAfterSeconds { get; set; } = 30;
    public bool Notifications { get; set; } = true;

    // Interface
    /// <summary>One panel, with the remote directory, instead of two.</summary>
    /// <summary>A code such as "de"; empty follows Windows.</summary>
    public string Language { get; set; } = "";
    public bool ExplorerInterface { get; set; }
    public AppTheme Theme { get; set; } = AppTheme.System;
    public WindowMaterial Material { get; set; } = WindowMaterial.Mica;
    public SizeFormat SizeFormat { get; set; } = SizeFormat.Kilobytes;
    public bool ShowHiddenFiles { get; set; } = true;
    public bool NaturalSort { get; set; } = true;
    public bool AlwaysSortDirectoriesByName { get; set; }
    public bool RenameWholeName { get; set; }
    public DoubleClickAction DoubleClick { get; set; } = DoubleClickAction.Edit;
    public bool ConfirmDoubleClickCopy { get; set; } = true;
    public string PanelFont { get; set; } = "";
    public double PanelFontSize { get; set; } = 13;
    /// <summary>Rows of 22 instead of 28 pixels.</summary>
    public bool CompactRows { get; set; }
    public bool FullPathInTitle { get; set; }
    public bool ShowInaccessibleDirectories { get; set; } = true;
    public bool AutoRefreshAfterOperation { get; set; } = true;
    public int RefreshRemotePanelSeconds { get; set; }
    public bool LocalDeleteToRecycleBin { get; set; } = true;
    public bool SwapPanels { get; set; }
    public bool ShowCommandLine { get; set; }
    public bool ShowFunctionKeys { get; set; }
    public bool ShowStatusBar { get; set; } = true;
    public bool CompareByTime { get; set; } = true;
    public bool CompareBySize { get; set; }
    public PanelSettings LeftPanel { get; set; } = new();
    public PanelSettings RightPanel { get; set; } = new();
    public PanelSettings RightLocalPanel { get; set; } = new();
    public double PanelSplit { get; set; } = 0.5;
    public int[] WindowBounds { get; set; } = [];
    public bool WindowMaximized { get; set; }
    public List<FileColorRule> FileColors { get; set; } = [];
    public bool NewTabIsRemote { get; set; } = true;
    public bool KeepOpenWhenLastTabCloses { get; set; } = true;
    /// <summary>Main toolbars the user switched off.</summary>
    public List<string> HiddenToolbars { get; set; } = ["Sort", "CustomCommands"];
    public bool ShowTabs { get; set; } = true;
    public bool MinimizeToTray { get; set; }

    // Transfer and queue
    public CopyOptions DefaultCopyOptions { get; set; } = new();
    public List<TransferPreset> Presets { get; set; } =
    [
        new() { Name = "Text", Options = new() { Mode = TransferMode.Ascii } },
        new() { Name = "Binary", Options = new() { Mode = TransferMode.Binary } },
        new() { Name = "New and updated files only", Options = new() { NewerOnly = true } },
        new() { Name = "Exclude directories", Options = new() { FileMask = "|*/" } },
    ];
    public string SelectedPreset { get; set; } = "";
    public int QueueTransferLimit { get; set; } = 2;
    /// <summary>One transfer may use several connections, within the limit.</summary>
    public bool QueueParallel { get; set; } = true;
    public bool QueueEnabled { get; set; } = true;
    public bool TransferInBackground { get; set; }
    public bool BackgroundWithoutConfirmation { get; set; } = true;
    public int KeepCompletedSeconds { get; set; } = 15;
    public QueueVisibility QueueVisibility { get; set; } = QueueVisibility.HideWhenEmpty;
    public double QueueHeight { get; set; } = 150;

    // Endurance
    public bool AutoReconnect { get; set; } = true;
    public int ReconnectDelaySeconds { get; set; } = 5;
    public int ReconnectForSeconds { get; set; } = 120;

    // Editor
    public List<EditorPreference> Editors { get; set; } = [new()];
    public string EditorFont { get; set; } = "Consolas";
    public double EditorFontSize { get; set; } = 13;
    public bool EditorWordWrap { get; set; }
    public int EditorTabSize { get; set; } = 8;
    public string EditorEncoding { get; set; } = "utf-8";
    public bool EditorCheckNotModified { get; set; } = true;
    public int EditorWarnAboveKilobytes { get; set; } = 1024;

    // Integration
    public List<CustomCommand> CustomCommands { get; set; } =
    [
        new() { Name = "Execute", Command = "\"./!\"" },
        new() { Name = "Touch", Command = "touch \"!\"", ApplyToDirectories = true, Recursive = true },
        new() { Name = "Tar/GZip...", Command = "tar -cz -f \"!?&Archive name:?archive.tgz!\" !&", ApplyToDirectories = true },
        new() { Name = "UnTar/GZip...", Command = "tar -xz --directory=\"!?&Extract to directory:?.!\" -f \"!\"" },
        new() { Name = "Grep...", Command = "grep \"!?&Search for pattern:?!\" !&", ShowResults = true },
        new() { Name = "Print", Command = "notepad.exe /p \"!\"", Local = true },
    ];
    /// <summary>The program of "Open in PuTTY/Terminal".</summary>
    public string TerminalPath { get; set; } = "";
    /// <summary>Empty for the font that comes with Windows Terminal.</summary>
    public string TerminalFont { get; set; } = "";
    public double TerminalFontSize { get; set; } = 14;
    /// <summary>Lines that can be scrolled back to.</summary>
    public int TerminalHistory { get; set; } = 10_000;
    public double TerminalHeight { get; set; } = 280;
    /// <summary>Whether the terminal was on screen last, so that the next start shows it again.</summary>
    public bool TerminalOpen { get; set; }
    /// <summary>The command line of terminals on this computer; empty for PowerShell.</summary>
    public string LocalShell { get; set; } = "";
    public string TemporaryDirectory { get; set; } = "";
    public bool CleanupTemporaryFiles { get; set; } = true;

    // Logging
    public bool LogToFile { get; set; }
    public string LogPath { get; set; } = "%TEMP%\\!S.log";
    public bool LogAppend { get; set; } = true;
    /// <summary>KB; a new file is started when the log grows beyond it. 0 is unlimited.</summary>
    public int LogMaxSize { get; set; }
    /// <summary>Older files that are kept when <see cref="LogMaxSize"/> is reached; 0 keeps all.</summary>
    public int LogMaxCount { get; set; }
    public int LogLevel { get; set; }
    public bool LogSensitive { get; set; }

    // Security
    public string MasterPasswordVerifier { get; set; } = "";
    public bool RememberPasswordForSession { get; set; } = true;

    // Network
    public string ExternalIpAddress { get; set; } = "";
    public string ActivePortRange { get; set; } = "";

    // Updates
    /// <summary>0 never checks.</summary>
    public int UpdateCheckDays { get; set; } = 7;
    public DateTime LastUpdateCheck { get; set; }
    public string SkippedUpdate { get; set; } = "";

    // Collections
    public List<Bookmark> Bookmarks { get; set; } = [];
    public List<LocationProfile> LocationProfiles { get; set; } = [];
    public bool UseLocationProfiles { get; set; }
    public List<Workspace> Workspaces { get; set; } = [];
    public bool AutoSaveWorkspace { get; set; }
    public bool WorkspaceSavePasswords { get; set; }
    public List<string> CommandHistory { get; set; } = [];
    public SessionData? DefaultSession { get; set; }

    // Synchronization
    public SynchronizeDefaults Synchronize { get; set; } = new();
}

public sealed class SynchronizeDefaults
{
    public Sync.SyncDirection Direction { get; set; } = Sync.SyncDirection.Remote;
    public Sync.SyncMode Mode { get; set; } = Sync.SyncMode.Files;
    public bool Delete { get; set; }
    public bool ExistingOnly { get; set; }
    public bool ByTime { get; set; } = true;
    public bool BySize { get; set; }
    public bool ByChecksum { get; set; }
    public bool Preview { get; set; } = true;
    public bool SelectedOnly { get; set; }
    public bool KeepDelete { get; set; }
    public bool KeepRecurse { get; set; } = true;
    public bool KeepSynchronizeFirst { get; set; }
}
