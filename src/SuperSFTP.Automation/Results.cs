using System.Collections.ObjectModel;
using SuperSFTP.Core.Files;
using SuperSFTP.Core.Sync;

namespace SuperSFTP.Automation;

// Written after the public descriptions that https://winscp.net/eng/docs/library lists.

public class SessionException : Exception
{
    internal SessionException(string message, Exception? inner = null) : base(message, inner) { }
}

/// <summary>Something went wrong on this side, such as when the session was aborted.</summary>
public sealed class SessionLocalException : SessionException
{
    internal SessionLocalException(string message, Exception? inner = null) : base(message, inner) { }
}

/// <summary>The connection or an operation on the server failed.</summary>
public sealed class SessionRemoteException : SessionException
{
    internal SessionRemoteException(string message, Exception? inner = null) : base(message, inner) { }
}

// Collections. COM does not know generic types, so each kind has a class of its own.

public sealed class RemoteFileInfoCollection : ReadOnlyCollection<RemoteFileInfo> { internal RemoteFileInfoCollection(IList<RemoteFileInfo> items) : base(items) { } }
public sealed class TransferEventArgsCollection : ReadOnlyCollection<TransferEventArgs> { internal TransferEventArgsCollection(IList<TransferEventArgs> items) : base(items) { } }
public sealed class RemovalEventArgsCollection : ReadOnlyCollection<RemovalEventArgs> { internal RemovalEventArgsCollection(IList<RemovalEventArgs> items) : base(items) { } }
public sealed class SessionRemoteExceptionCollection : ReadOnlyCollection<SessionRemoteException> { internal SessionRemoteExceptionCollection(IList<SessionRemoteException> items) : base(items) { } }
public sealed class ComparisonDifferenceCollection : ReadOnlyCollection<ComparisonDifference> { internal ComparisonDifferenceCollection(IList<ComparisonDifference> items) : base(items) { } }
public sealed class StringCollection : ReadOnlyCollection<string> { internal StringCollection(IList<string> items) : base(items) { } }

// Files

public sealed class RemoteDirectoryInfo
{
    internal RemoteDirectoryInfo(IList<RemoteFileInfo> files) => Files = new(files);
    /// <summary>The parent directory first, then the others by name.</summary>
    public RemoteFileInfoCollection Files { get; }
}

public sealed class RemoteFileInfo
{
    internal RemoteFileInfo(FileItem item)
    {
        (Name, FullName, IsDirectory, Owner, Group) = (item.Name, item.FullPath, item.IsDirectory, item.Owner, item.Group);
        Length = item.IsDirectory ? 0 : item.Size;
        LastWriteTime = item.Modified?.ToLocalTime() ?? default;
        FilePermissions = item.Permissions is { } permissions ? new(permissions) : null;
        FileType = item.Kind switch { FileKind.Directory => 'd', FileKind.Link => 'l', FileKind.Special => 's', _ => '-' };
    }

    public string Name { get; }
    public string FullName { get; }
    /// <summary>As "ls" writes it: "d" for a directory, "l" for a link and "-" for a file.</summary>
    public char FileType { get; }
    public long Length { get; }
    /// <summary>For languages without numbers of 64 bits.</summary>
    /// <exception cref="OverflowException">The file is too large.</exception>
    public int Length32 => checked((int)Length);
    public DateTime LastWriteTime { get; }
    /// <summary>Null when the server does not say.</summary>
    public FilePermissions? FilePermissions { get; }
    public string Owner { get; }
    public string Group { get; }
    public bool IsDirectory { get; }
    public bool IsThisDirectory => Name == ".";
    public bool IsParentDirectory => Name == "..";
    public override string ToString() => Name;
}

// Events and what operations did

public class OperationEventArgs : EventArgs
{
    internal OperationEventArgs() { }
    /// <summary>Null when the operation succeeded.</summary>
    public SessionRemoteException? Error { get; internal init; }
}

public sealed class FailedEventArgs : OperationEventArgs { internal FailedEventArgs() { } public override string ToString() => Error?.Message ?? ""; }

public class FileOperationEventArgs : OperationEventArgs
{
    internal FileOperationEventArgs(string fileName) => FileName = fileName;
    /// <summary>The full path.</summary>
    public string FileName { get; }
    public override string ToString() => FileName;
}

public sealed class RemovalEventArgs : FileOperationEventArgs { internal RemovalEventArgs(string fileName) : base(fileName) { } }

public sealed class ChmodEventArgs : FileOperationEventArgs
{
    internal ChmodEventArgs(string fileName, FilePermissions permissions) : base(fileName) => FilePermissions = permissions;
    public FilePermissions FilePermissions { get; }
}

public sealed class TouchEventArgs : FileOperationEventArgs
{
    internal TouchEventArgs(string fileName, DateTime time) : base(fileName) => LastWriteTime = time;
    public DateTime LastWriteTime { get; }
}

public sealed class TransferEventArgs : FileOperationEventArgs
{
    internal TransferEventArgs(string fileName, string destination, ProgressSide side) : base(fileName) => (Destination, Side) = (destination, side);
    /// <summary>The full path of the new file.</summary>
    public string Destination { get; }
    public ProgressSide Side { get; }
    public long Length { get; internal init; }
    /// <inheritdoc cref="RemoteFileInfo.Length32"/>
    public int Length32 => checked((int)Length);
    /// <summary>The time that the new file got, or null when that was not asked for.</summary>
    public TouchEventArgs? Touch { get; internal init; }
    /// <summary>The permissions that the new file got, or null when that was not asked for.</summary>
    public ChmodEventArgs? Chmod { get; internal init; }
    /// <summary>The removal of the source, or null when that was not asked for.</summary>
    public RemovalEventArgs? Removal { get; internal init; }
}

public sealed class FileTransferProgressEventArgs : EventArgs
{
    internal FileTransferProgressEventArgs() { }
    public ProgressOperation Operation => ProgressOperation.Transfer;
    public ProgressSide Side { get; internal init; }
    /// <summary>The full path of the source.</summary>
    public string FileName { get; internal init; } = "";
    /// <summary>The directory of the source.</summary>
    public string Directory { get; internal init; } = "";
    /// <summary>From 0 to 1.</summary>
    public double FileProgress { get; internal init; }
    /// <summary>From 0 to 1, for all files of the operation.</summary>
    public double OverallProgress { get; internal init; }
    /// <summary>Bytes per second.</summary>
    public int CPS { get; internal init; }
    /// <summary>Set it to stop the operation.</summary>
    public bool Cancel { get; set; }
}

public sealed class OutputDataReceivedEventArgs : EventArgs
{
    internal OutputDataReceivedEventArgs(string data, bool error) => (Data, Error) = (data, error);
    public string Data { get; }
    public bool Error { get; }
    public override string ToString() => Data;
}

/// <summary>Asks what to do about an error. When the handler does not say, the operation ends.</summary>
public sealed class QueryReceivedEventArgs : EventArgs
{
    internal QueryReceivedEventArgs(string message) => Message = message;
    internal bool GoesOn { get; private set; }
    public string Message { get; }
    /// <summary>Leaves out what failed and goes on with the rest.</summary>
    public void Continue() => GoesOn = true;
    /// <summary>Ends the operation.</summary>
    public void Abort() => GoesOn = false;
}

public delegate void FileTransferredEventHandler(object sender, TransferEventArgs e);
public delegate void FileTransferProgressEventHandler(object sender, FileTransferProgressEventArgs e);
public delegate void FailedEventHandler(object sender, FailedEventArgs e);
public delegate void OutputDataReceivedEventHandler(object sender, OutputDataReceivedEventArgs e);
public delegate void QueryReceivedEventHandler(object sender, QueryReceivedEventArgs e);

public class OperationResultBase
{
    internal List<SessionRemoteException> Errors { get; } = [];
    internal OperationResultBase() => Failures = new(Errors);
    public SessionRemoteExceptionCollection Failures { get; }
    public bool IsSuccess => Failures.Count == 0;
    /// <summary>Throws the first of the <see cref="Failures"/>, if there is any.</summary>
    public void Check() { if (!IsSuccess) throw Failures[0]; }
}

public sealed class TransferOperationResult : OperationResultBase
{
    internal List<TransferEventArgs> Files { get; } = [];
    internal TransferOperationResult() => Transfers = new(Files);
    /// <summary>Also those that failed, with their errors.</summary>
    public TransferEventArgsCollection Transfers { get; }
}

public sealed class RemovalOperationResult : OperationResultBase
{
    internal List<RemovalEventArgs> Files { get; } = [];
    internal RemovalOperationResult() => Removals = new(Files);
    public RemovalEventArgsCollection Removals { get; }
}

public sealed class SynchronizationResult : OperationResultBase
{
    internal List<TransferEventArgs> Sent { get; } = [];
    internal List<TransferEventArgs> Received { get; } = [];
    internal List<RemovalEventArgs> Removed { get; } = [];
    internal SynchronizationResult() => (Uploads, Downloads, Removals) = (new(Sent), new(Received), new(Removed));
    public TransferEventArgsCollection Uploads { get; }
    public TransferEventArgsCollection Downloads { get; }
    /// <summary>What was deleted on the server.</summary>
    public RemovalEventArgsCollection Removals { get; }
}

public sealed class CommandExecutionResult : OperationResultBase
{
    internal CommandExecutionResult(int exitCode, string output, string errorOutput) => (ExitCode, Output, ErrorOutput) = (exitCode, output, errorOutput);
    public int ExitCode { get; }
    public string Output { get; }
    public string ErrorOutput { get; }
}

// Synchronization

public sealed class ComparisonFileInfo
{
    internal ComparisonFileInfo(FileItem item) => (FileName, Length, LastWriteTime) = (item.FullPath, item.IsDirectory ? 0 : item.Size, item.Modified?.ToLocalTime() ?? default);
    /// <summary>The full path.</summary>
    public string FileName { get; }
    public DateTime LastWriteTime { get; }
    public long Length { get; }
    /// <inheritdoc cref="RemoteFileInfo.Length32"/>
    public int Length32 => checked((int)Length);
    public override string ToString() => FileName;
}

/// <summary>One thing that differs between a local and a remote directory, and what would make it the same.</summary>
public sealed class ComparisonDifference
{
    internal ComparisonDifference(SyncItem item)
    {
        Item = item;
        Local = item.Local is { } local ? new(local) : null;
        Remote = item.Remote is { } remote ? new(remote) : null;
    }

    internal SyncItem Item { get; }

    public SynchronizationAction Action => Item.Action switch
    {
        SyncAction.UploadNew => SynchronizationAction.UploadNew, SyncAction.UploadUpdate => SynchronizationAction.UploadUpdate,
        SyncAction.DownloadNew => SynchronizationAction.DownloadNew, SyncAction.DownloadUpdate => SynchronizationAction.DownloadUpdate,
        SyncAction.DeleteLocal => SynchronizationAction.DeleteLocal, _ => SynchronizationAction.DeleteRemote,
    };
    public bool IsDirectory => Item.IsDirectory;
    /// <summary>Null when there is no such file on this computer.</summary>
    public ComparisonFileInfo? Local { get; }
    /// <summary>Null when there is no such file on the server.</summary>
    public ComparisonFileInfo? Remote { get; }

    /// <summary>Makes an upload of a download, or a deletion where the other side has nothing, and the other way round.</summary>
    public void Reverse() => Item.Reverse();

    /// <summary>Transfers or deletes the file. Returns the transfer or the removal of a remote file, and null for anything else.</summary>
    public FileOperationEventArgs? Resolve(Session session, TransferOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        return session.Resolve(this, options);
    }

    /// <summary>The source, an arrow, and the directory that it goes to; or a cross and what would be deleted.</summary>
    public override string ToString()
    {
        var slash = IsDirectory ? Item.IsUpload || Action == SynchronizationAction.DeleteLocal ? "\\" : "/" : "";
        return Action switch
        {
            SynchronizationAction.UploadNew or SynchronizationAction.UploadUpdate => $"{Local}{slash} ==> {Item.RemoteDirectory.TrimEnd('/')}/*",
            SynchronizationAction.DownloadNew or SynchronizationAction.DownloadUpdate => $"{Item.LocalDirectory.TrimEnd('\\')}\\* <== {Remote}{slash}",
            SynchronizationAction.DeleteLocal => $"× {Local}{slash}",
            _ => $"× {Remote}{slash}",
        };
    }
}
