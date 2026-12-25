using System.Collections;
using System.Runtime.InteropServices;
using SuperSFTP.Core.Files;

namespace SuperSFTP.Automation;

// The names and values are those of WinSCP's .NET assembly, so that programs written for it need little more than another namespace.

public enum Protocol { Sftp = 0, Scp = 1, Ftp = 2, Webdav = 3, S3 = 4 }
public enum FtpMode { Passive = 0, Active = 1 }
public enum FtpSecure { None = 0, Implicit = 1, Explicit = 3 }
public enum SshHostKeyPolicy { Check = 0, GiveUpSecurityAndAcceptAny = 1, AcceptNew = 2 }
public enum TransferMode { Binary = 0, Ascii = 1, Automatic = 2 }
public enum OverwriteMode { Overwrite = 0, Resume = 1, Append = 2 }
public enum TransferResumeSupportState { Default = 0, On = 1, Off = 2, Smart = 3 }
public enum SynchronizationMode { Local = 0, Remote = 1, Both = 2 }
[Flags] public enum SynchronizationCriteria { None = 0, Time = 1, Size = 2, Checksum = 4, Either = Time | Size }
public enum SynchronizationAction { UploadNew = 1, DownloadNew = 2, UploadUpdate = 3, DownloadUpdate = 4, DeleteRemote = 5, DeleteLocal = 6 }
[Flags] public enum EnumerationOptions { None = 0, AllDirectories = 1, MatchDirectories = 2, EnumerateDirectories = 4 }
public enum ProgressSide { Local = 0, Remote = 1 }
public enum ProgressOperation { Transfer = 0 }

/// <summary>A result list. COM clients can count it, index it and walk through it.</summary>
public class ReadOnlyCollection<T> : IReadOnlyList<T>
{
    internal List<T> Items { get; } = [];
    public T this[int index] => Items[index];
    public int Count => Items.Count;
    public IEnumerator<T> GetEnumerator() => Items.GetEnumerator();
    IEnumerator IEnumerable.GetEnumerator() => Items.GetEnumerator();
}

public sealed class TransferEventArgsCollection : ReadOnlyCollection<TransferEventArgs>;
public sealed class RemovalEventArgsCollection : ReadOnlyCollection<RemovalEventArgs>;
public sealed class SessionRemoteExceptionCollection : ReadOnlyCollection<SessionRemoteException>;
public sealed class RemoteFileInfoCollection : ReadOnlyCollection<RemoteFileInfo>;
public sealed class ComparisonDifferenceCollection : ReadOnlyCollection<ComparisonDifference>;
public sealed class StringCollection : ReadOnlyCollection<string>;

public class SessionException(string message, Exception? inner = null) : Exception(message, inner)
{
    public override string ToString() => InnerException == null ? Message : $"{Message} ---> {InnerException.Message}";
}
/// <summary>Something went wrong on this computer.</summary>
public sealed class SessionLocalException(string message, Exception? inner = null) : SessionException(message, inner);
/// <summary>The server, or the connection to it, reported an error.</summary>
public sealed class SessionRemoteException(string message, Exception? inner = null) : SessionException(message, inner);

[Guid("0B1D2E9E-6C35-4B0C-9C2D-5F0D8E4A7A03"), ProgId("SuperSFTP.FilePermissions")]
public sealed class FilePermissions
{
    private int _mode;
    public FilePermissions() { }
    public FilePermissions(int numeric) => Numeric = numeric;

    public int Numeric { get => _mode; set => _mode = value is >= 0 and <= 0xFFF ? value : throw new ArgumentOutOfRangeException(nameof(value)); }
    /// <summary>Such as rwxr-xr-x.</summary>
    public string Text { get => new Permissions(_mode).ToString(); set => _mode = Permissions.TryParse(value, out var p) ? p.Mode : throw new ArgumentException($"'{value}' is not a valid permission."); }
    public string Octal { get => new Permissions(_mode).Octal; set => _mode = value is { Length: 3 or 4 } && Permissions.TryParse(value, out var p) ? p.Mode : throw new ArgumentException($"'{value}' is not a valid permission in octal format."); }
    public bool OtherExecute { get => Has(0); set => Set(0, value); }
    public bool OtherWrite { get => Has(1); set => Set(1, value); }
    public bool OtherRead { get => Has(2); set => Set(2, value); }
    public bool GroupExecute { get => Has(3); set => Set(3, value); }
    public bool GroupWrite { get => Has(4); set => Set(4, value); }
    public bool GroupRead { get => Has(5); set => Set(5, value); }
    public bool UserExecute { get => Has(6); set => Set(6, value); }
    public bool UserWrite { get => Has(7); set => Set(7, value); }
    public bool UserRead { get => Has(8); set => Set(8, value); }
    public bool Sticky { get => Has(9); set => Set(9, value); }
    public bool SetGid { get => Has(10); set => Set(10, value); }
    public bool SetUid { get => Has(11); set => Set(11, value); }
    private bool Has(int bit) => (_mode & (1 << bit)) != 0;
    private void Set(int bit, bool on) => _mode = on ? _mode | (1 << bit) : _mode & ~(1 << bit);
    public override string ToString() => Text;
}

public sealed class RemoteFileInfo
{
    internal RemoteFileInfo(FileItem item, string? name = null)
    {
        (Name, FullName, Length, Owner, Group) = (name ?? item.Name, item.FullPath, item.IsDirectory ? 0 : item.Size, item.Owner, item.Group);
        FileType = item.Kind switch { FileKind.Directory => 'D', FileKind.Link => 'L', _ => '-' };
        IsDirectory = item.IsDirectory;
        LastWriteTime = item.Modified?.ToLocalTime() ?? default;
        FilePermissions = item.Permissions is { } p ? new(p.Mode) : null;
    }

    public string Name { get; }
    public string FullName { get; }
    /// <summary>D for a directory, L for a link, - for a file.</summary>
    public char FileType { get; }
    public long Length { get; }
    /// <summary>For languages without 64-bit numbers.</summary>
    public int Length32 => checked((int)Length);
    /// <summary>Local time.</summary>
    public DateTime LastWriteTime { get; }
    public FilePermissions? FilePermissions { get; }
    public string Owner { get; }
    public string Group { get; }
    public bool IsDirectory { get; }
    public bool IsThisDirectory => IsDirectory && Name == ".";
    public bool IsParentDirectory => IsDirectory && Name == "..";
    public override string ToString() => Name;
}

public sealed class RemoteDirectoryInfo
{
    public RemoteFileInfoCollection Files { get; } = new();
}

// ---- What events and results say ----

public class OperationEventArgs : EventArgs
{
    /// <summary>Null when the operation succeeded.</summary>
    public SessionRemoteException? Error { get; internal set; }
}

public class FileOperationEventArgs : OperationEventArgs
{
    public string FileName { get; internal set; } = "";
    public override string ToString() => FileName;
}

public sealed class TransferEventArgs : FileOperationEventArgs
{
    /// <summary>The side that the file came from.</summary>
    public ProgressSide Side { get; internal set; }
    public string Destination { get; internal set; } = "";
    public long Length { get; internal set; }
    public int Length32 => checked((int)Length);
    /// <summary>The time that was set on the target; null when none was.</summary>
    public TouchEventArgs? Touch { get; internal set; }
    public ChmodEventArgs? Chmod { get; internal set; }
    /// <summary>The removal of the source file, when one was asked for.</summary>
    public RemovalEventArgs? Removal { get; internal set; }
}

public sealed class RemovalEventArgs : FileOperationEventArgs;
public sealed class TouchEventArgs : FileOperationEventArgs { public DateTime LastWriteTime { get; internal set; } }
public sealed class ChmodEventArgs : FileOperationEventArgs { public FilePermissions FilePermissions { get; internal set; } = new(); }

public sealed class FileTransferProgressEventArgs : EventArgs
{
    public ProgressOperation Operation => ProgressOperation.Transfer;
    public ProgressSide Side { get; internal init; }
    public string FileName { get; internal init; } = "";
    /// <summary>The target directory.</summary>
    public string Directory { get; internal init; } = "";
    /// <summary>0 to 1.</summary>
    public double OverallProgress { get; internal init; }
    public double FileProgress { get; internal init; }
    /// <summary>Bytes per second.</summary>
    public int CPS { get; internal init; }
    /// <summary>Set it to stop the operation.</summary>
    public bool Cancel { get; set; }
}

public sealed class FailedEventArgs : EventArgs
{
    public SessionRemoteException Error { get; internal init; } = null!;
    public override string ToString() => Error.Message;
}

public sealed class OutputDataReceivedEventArgs : EventArgs
{
    public string Data { get; internal init; } = "";
    public bool Error { get; internal init; }
    public override string ToString() => Data;
}

public sealed class QueryReceivedEventArgs : EventArgs
{
    internal bool? Answer { get; private set; }
    public string Message { get; internal init; } = "";
    /// <summary>Ends the operation. This also happens without an answer.</summary>
    public void Abort() => Answer = false;
    /// <summary>Goes on, without the file that caused the question.</summary>
    public void Continue() => Answer = true;
    public override string ToString() => Message;
}

public class OperationResultBase
{
    public SessionRemoteExceptionCollection Failures { get; } = new();
    public bool IsSuccess => Failures.Count == 0;
    /// <summary>Throws the first failure, if there was one.</summary>
    public void Check() { if (Failures.Count > 0) throw Failures[0]; }
}

public sealed class TransferOperationResult : OperationResultBase { public TransferEventArgsCollection Transfers { get; } = new(); }
public sealed class RemovalOperationResult : OperationResultBase { public RemovalEventArgsCollection Removals { get; } = new(); }

public sealed class SynchronizationResult : OperationResultBase
{
    public TransferEventArgsCollection Uploads { get; } = new();
    public TransferEventArgsCollection Downloads { get; } = new();
    public RemovalEventArgsCollection Removals { get; } = new();
}

public sealed class CommandExecutionResult : OperationResultBase
{
    public string Output { get; internal set; } = "";
    public string ErrorOutput { get; internal set; } = "";
    public int ExitCode { get; internal set; }
}

public sealed class ComparisonFileInfo
{
    public string FileName { get; internal init; } = "";
    public DateTime LastWriteTime { get; internal init; }
    public long Length { get; internal init; }
    public int Length32 => checked((int)Length);
}

/// <summary>One thing that a synchronization would do.</summary>
public sealed class ComparisonDifference
{
    private readonly string _localRoot, _remoteRoot;
    internal ComparisonDifference(string localRoot, string remoteRoot) => (_localRoot, _remoteRoot) = (localRoot, remoteRoot);

    public SynchronizationAction Action { get; internal set; }
    public bool IsDirectory { get; internal init; }
    public ComparisonFileInfo? Local { get; internal init; }
    public ComparisonFileInfo? Remote { get; internal init; }

    private string LocalFolder => RemotePath.TranslateRemotePathToLocal(RemotePath.GetDirectoryName(Remote!.FileName)!, _remoteRoot, _localRoot);
    private string RemoteFolder => RemotePath.TranslateLocalPathToRemote(Path.GetDirectoryName(Local!.FileName)!, _localRoot, _remoteRoot);
    private string LocalText => Local!.FileName + (IsDirectory ? "\\" : "");
    private string RemoteText => Remote!.FileName + (IsDirectory ? "/" : "");

    public override string ToString() => Action switch
    {
        SynchronizationAction.UploadNew => $"{LocalText} ==> {RemotePath.Combine(RemoteFolder, "*")}",
        SynchronizationAction.DownloadNew => $"{Path.Combine(LocalFolder, "*")} <== {RemoteText}",
        SynchronizationAction.UploadUpdate => $"{LocalText} ==> {RemoteText}",
        SynchronizationAction.DownloadUpdate => $"{LocalText} <== {RemoteText}",
        SynchronizationAction.DeleteRemote => $"× {RemoteText}",
        _ => $"× {LocalText}",
    };

    /// <summary>Does it. Returns null for a directory.</summary>
    public FileOperationEventArgs? Resolve(Session session, TransferOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        switch (Action)
        {
            case SynchronizationAction.UploadNew or SynchronizationAction.UploadUpdate:
                if (!IsDirectory) return session.PutFileToDirectory(Local!.FileName, RemoteFolder, false, options);
                session.PutEntryToDirectory(Local!.FileName, RemoteFolder, false, options);
                return null;
            case SynchronizationAction.DownloadNew or SynchronizationAction.DownloadUpdate:
                if (!IsDirectory) return session.GetFileToDirectory(Remote!.FileName, LocalFolder, false, options);
                session.GetEntryToDirectory(Remote!.FileName, LocalFolder, false, options, false);
                return null;
            case SynchronizationAction.DeleteRemote:
                if (!IsDirectory) return session.RemoveFile(Remote!.FileName);
                session.RemoveEntry(Remote!.FileName);
                return null;
            default:
                if (!IsDirectory) File.Delete(Local!.FileName);
                else Directory.Delete(Local!.FileName, true);
                return IsDirectory ? null : new RemovalEventArgs { FileName = Local.FileName };
        }
    }

    /// <summary>Turns the action around: what would be uploaded is removed or downloaded instead, and so on.</summary>
    public void Reverse() => Action = Action switch
    {
        SynchronizationAction.UploadNew => SynchronizationAction.DeleteLocal,
        SynchronizationAction.DownloadNew => SynchronizationAction.DeleteRemote,
        SynchronizationAction.UploadUpdate => SynchronizationAction.DownloadUpdate,
        SynchronizationAction.DownloadUpdate => SynchronizationAction.UploadUpdate,
        SynchronizationAction.DeleteRemote => SynchronizationAction.DownloadNew,
        _ => SynchronizationAction.UploadNew,
    };
}
