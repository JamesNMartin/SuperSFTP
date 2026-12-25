using System.Reflection;
using Renci.SshNet;
using Renci.SshNet.Sftp;

namespace SuperSFTP.Core.FileSystems;

/// <summary>
/// Sends SFTP requests with the path exactly as given. SftpClient resolves every path on the server first, links
/// included, so its DeleteFile("link") deletes the file the link points to, and RenameFile renames that file.
/// </summary>
/// <remarks>Uses SSH.NET internals. The package version is pinned, and a changed signature fails on connect, not later.</remarks>
internal sealed class RawSftp
{
    public Action<string> Remove { get; }
    public Action<string, string> Rename { get; }
    public Action<string, string> PosixRename { get; }
    /// <summary>Arguments: target, link. OpenSSH swapped them relative to the specification, and everyone follows OpenSSH.</summary>
    public Action<string, string> SymLink { get; }
    /// <summary>Follows links.</summary>
    public Func<string, SftpFileAttributes> Stat { get; }

    public RawSftp(SftpClient client)
    {
        var session = typeof(SftpClient).GetField("_sftpSession", BindingFlags.NonPublic | BindingFlags.Instance)?.GetValue(client)
            ?? throw new NotSupportedException("This version of SSH.NET is not supported.");
        var type = typeof(SftpClient).Assembly.GetType("Renci.SshNet.Sftp.ISftpSession") ?? throw new NotSupportedException("This version of SSH.NET is not supported.");
        T Bind<T>(string name) where T : Delegate =>
            type.GetMethod(name, [.. typeof(T).GetMethod("Invoke")!.GetParameters().Select(p => p.ParameterType)])?.CreateDelegate<T>(session)
            ?? throw new NotSupportedException($"This version of SSH.NET has no {name}.");
        Remove = Bind<Action<string>>("RequestRemove");
        Rename = Bind<Action<string, string>>("RequestRename");
        PosixRename = Bind<Action<string, string>>("RequestPosixRename");
        SymLink = Bind<Action<string, string>>("RequestSymLink");
        Stat = Bind<Func<string, SftpFileAttributes>>("RequestStat");
    }
}
