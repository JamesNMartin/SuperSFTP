namespace SuperSFTP.Automation;

// Scripts that use the library through COM know these by their numbers. They must stay.

public enum Protocol { Sftp = 0, Scp = 1, Ftp = 2, Webdav = 3, S3 = 4 }

public enum FtpMode { Passive = 0, Active = 1 }

public enum FtpSecure { None = 0, Implicit = 1, Explicit = 2 }

/// <summary>What to do about the host key of an SSH server when no fingerprint is given.</summary>
public enum SshHostKeyPolicy
{
    /// <summary>Connect only when the key has the fingerprint that is given, or was trusted before in the configuration.</summary>
    Check = 0,
    GiveUpSecurityAndAcceptAny = 1,
    /// <summary>Trust a server that is met for the first time, but none whose key has changed.</summary>
    AcceptNew = 2,
}

public enum TransferMode { Binary = 0, Ascii = 1, Automatic = 2 }

public enum OverwriteMode { Overwrite = 0, Resume = 1, Append = 2 }

public enum TransferResumeSupportState { Default = 0, On = 1, Off = 2, Smart = 3 }

/// <summary>Which side is changed.</summary>
public enum SynchronizationMode { Local = 0, Remote = 1, Both = 2 }

[Flags]
public enum SynchronizationCriteria { None = 0, Time = 1, Size = 2, Either = Time | Size, Checksum = 4 }

public enum SynchronizationAction { UploadNew = 0, DownloadNew = 1, UploadUpdate = 2, DownloadUpdate = 3, DeleteRemote = 4, DeleteLocal = 5 }

[Flags]
public enum EnumerationOptions
{
    None = 0,
    /// <summary>Also looks into the directories below.</summary>
    AllDirectories = 1,
    /// <summary>Also returns directories that fit the mask.</summary>
    MatchDirectories = 2,
    /// <summary>Also returns all directories that it looks into.</summary>
    EnumerateDirectories = 4,
}

public enum ProgressOperation { Transfer = 0 }

/// <summary>Where a file comes from.</summary>
public enum ProgressSide { Local = 0, Remote = 1 }
