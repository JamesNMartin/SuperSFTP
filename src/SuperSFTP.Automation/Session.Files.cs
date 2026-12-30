using SuperSFTP.Core.Files;
using SuperSFTP.Core.FileSystems;
using SuperSFTP.Core.Sync;
using SuperSFTP.Core.Transfer;
using CoreSession = SuperSFTP.Core.Session;
using Paths = SuperSFTP.Core.Files.RemotePath;

namespace SuperSFTP.Automation;

// Files and directories on the server, and commands
public sealed partial class Session
{
    /// <exception cref="SessionRemoteException">There is no such directory, or the server does not show it.</exception>
    public RemoteDirectoryInfo ListDirectory(string path)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        var files = Read($"ListDirectory {path}", async (core, ct) =>
        {
            var directory = Resolve(core, path);
            var items = await ListAsync(core, directory, ct).ConfigureAwait(false);
            if (directory != "/") items.Insert(0, new() { Name = "..", FullPath = Paths.GetDirectory(directory), Kind = FileKind.Directory });
            _xml?.WriteFiles(directory, items);
            return items;
        });
        return new([.. files.Select(f => new RemoteFileInfo(f))]);
    }

    private static async Task<List<FileItem>> ListAsync(CoreSession core, string directory, CancellationToken ct) =>
        [.. (await core.FileSystem.ListAsync(directory, ct).ConfigureAwait(false)).Where(f => f.Name is not ("." or "..")).OrderBy(f => f.Name, StringComparer.Ordinal)];

    /// <summary>Finds files one directory after the other, while the caller goes through the result.</summary>
    /// <param name="mask">With * and ? for any characters or one. Null finds all files.</param>
    /// <remarks>Directories below that cannot be read are left out, but raise <see cref="Failed"/>.</remarks>
    public IEnumerable<RemoteFileInfo> EnumerateRemoteFiles(string path, string? mask, EnumerationOptions options)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        const EnumerationOptions all = EnumerationOptions.AllDirectories | EnumerationOptions.MatchDirectories | EnumerationOptions.EnumerateDirectories;
        if ((options & ~all) != 0) throw new ArgumentException("There is no such option.", nameof(options));
        if (options.HasFlag(EnumerationOptions.EnumerateDirectories) && options.HasFlag(EnumerationOptions.MatchDirectories))
            throw new ArgumentException("MatchDirectories and EnumerateDirectories cannot be used together.", nameof(options));
        if (options.HasFlag(EnumerationOptions.EnumerateDirectories) && !options.HasFlag(EnumerationOptions.AllDirectories))
            throw new ArgumentException("EnumerateDirectories needs AllDirectories.", nameof(options));
        CheckOpened();
        return Enumerate(path, NameFilter(mask), options, true);
    }

    private IEnumerable<RemoteFileInfo> Enumerate(string path, Func<string, bool> matches, EnumerationOptions options, bool top)
    {
        List<FileItem> items;
        try { items = Read($"EnumerateRemoteFiles {path}", (core, ct) => ListAsync(core, Resolve(core, path), ct)); }
        // Read has raised Failed.
        catch (SessionRemoteException) when (!top) { yield break; }
        foreach (var item in items)
        {
            if (options.HasFlag(EnumerationOptions.EnumerateDirectories) && item.IsDirectory) yield return new(item);
            else if ((!item.IsDirectory || options.HasFlag(EnumerationOptions.MatchDirectories)) && matches(item.Name)) yield return new(item);
        }
        if (!options.HasFlag(EnumerationOptions.AllDirectories)) yield break;
        // A link can lead back to where it is.
        foreach (var item in items.Where(i => i.Kind == FileKind.Directory))
            foreach (var file in Enumerate(item.FullPath, matches, options, false)) yield return file;
    }

    /// <exception cref="SessionRemoteException">There is no such file.</exception>
    public RemoteFileInfo GetFileInfo(string path)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        return Read($"GetFileInfo {path}", async (core, ct) =>
        {
            var item = await FindAsync(core, Resolve(core, path), ct).ConfigureAwait(false);
            _xml?.WriteFile(item);
            return new RemoteFileInfo(item);
        });
    }

    public bool TryGetFileInfo(string path, out RemoteFileInfo? fileInfo)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        fileInfo = Read($"TryGetFileInfo {path}", async (core, ct) => await core.FileSystem.StatAsync(Resolve(core, path), ct).ConfigureAwait(false) is { } item ? new RemoteFileInfo(item) : null);
        return fileInfo != null;
    }

    /// <summary>Whether there is a file or a directory with this path.</summary>
    public bool FileExists(string path) => TryGetFileInfo(path, out _);

    public void CreateDirectory(string path)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        Run($"CreateDirectory {path}", async (core, ct) =>
        {
            var full = Resolve(core, path);
            await LoggedAsync("mkdir", () => core.FileSystem.CreateDirectoryAsync(full, ct), ("filename", full)).ConfigureAwait(false);
        });
    }

    /// <param name="targetPath">The new path, or a directory with a slash at the end.</param>
    public void MoveFile(string sourcePath, string targetPath) => MoveOrCopy("mv", sourcePath, targetPath, (fs, item, target, ct) => fs.RenameAsync(item.FullPath, target, ct));

    /// <summary>Copies a file on the server, without transferring it.</summary>
    /// <param name="targetPath">The path of the copy, or a directory with a slash at the end.</param>
    public void DuplicateFile(string sourcePath, string targetPath) => MoveOrCopy("cp", sourcePath, targetPath, (fs, item, target, ct) => fs.CopyAsync(item, target, ct));

    private void MoveOrCopy(string operation, string sourcePath, string targetPath, Func<IFileSystem, FileItem, string, CancellationToken, Task> action)
    {
        ArgumentException.ThrowIfNullOrEmpty(sourcePath);
        ArgumentException.ThrowIfNullOrEmpty(targetPath);
        Run($"{operation} {sourcePath} {targetPath}", async (core, ct) =>
        {
            var source = await FindAsync(core, Resolve(core, sourcePath), ct).ConfigureAwait(false);
            var target = Resolve(core, targetPath.EndsWith('/') ? targetPath + source.Name : targetPath);
            await LoggedAsync(operation, () => action(core.FileSystem, source, target, ct), ("filename", source.FullPath), ("destination", target)).ConfigureAwait(false);
        });
    }

    /// <exception cref="SessionRemoteException">There is no such file, it is a directory, or it cannot be deleted.</exception>
    public RemovalEventArgs RemoveFile(string path)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        return Run($"RemoveFile {path}", async (core, ct) =>
        {
            var item = await FindAsync(core, Resolve(core, path), ct).ConfigureAwait(false);
            if (item.Kind == FileKind.Directory) throw new FileSystemException($"'{item.FullPath}' is a directory.");
            var result = new RemovalOperationResult();
            await RemoveAsync(core, item, new Answers(this, result), result.Files, ct).ConfigureAwait(false);
            result.Check();
            return result.Files[0];
        });
    }

    /// <param name="path">A directory and, after a slash, a name that can have * and ?. Directories that it fits are deleted with everything in them.</param>
    public RemovalOperationResult RemoveFiles(string path)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        var result = new RemovalOperationResult();
        Run($"RemoveFiles {path}", (core, ct) => CollectAsync(result, async answers =>
        {
            foreach (var item in await SelectAsync(core.FileSystem, Resolve(core, path, keepMask: true), ct).ConfigureAwait(false)) await RemoveAsync(core, item, answers, result.Files, ct).ConfigureAwait(false);
        }));
        return result;
    }

    private async Task RemoveAsync(CoreSession core, FileItem item, Answers answers, List<RemovalEventArgs> removals, CancellationToken ct)
    {
        var before = answers.Failures;
        await answers.UntilAbortedAsync(() => FileOperations.DeleteAsync(core.FileSystem, [item], core.DeleteRecycleBin, false, answers, new TransferProgress(), ct)).ConfigureAwait(false);
        removals.Add(NoteRemoval(item, answers.ErrorSince(before)));
        answers.ThrowIfAborted();
    }

    private RemovalEventArgs NoteRemoval(FileItem item, SessionRemoteException? error)
    {
        _xml?.Write("rm", error?.Message, ("filename", item.FullPath));
        return new(item.FullPath) { Error = error };
    }

    /// <param name="algorithm">Such as "sha-256" or "md5".</param>
    public byte[] CalculateFileChecksum(string algorithm, string path)
    {
        ArgumentException.ThrowIfNullOrEmpty(algorithm);
        ArgumentException.ThrowIfNullOrEmpty(path);
        return Read($"CalculateFileChecksum {algorithm} {path}", async (core, ct) =>
        {
            var full = Resolve(core, path);
            var checksum = await core.FileSystem.ChecksumAsync(full, algorithm, ct).ConfigureAwait(false);
            _xml?.Write("checksum", null, ("filename", full), ("algorithm", algorithm), ("checksum", checksum));
            try { return Convert.FromHexString(checksum); }
            catch (FormatException e) { throw new FileSystemException($"The server gave '{checksum}' as the checksum.", e); }
        });
    }

    /// <summary>Runs a command of the server's shell, or a command of FTP.</summary>
    /// <remarks>An exit code other than 0 is a failure in the result. The command must not ask for anything.</remarks>
    public CommandExecutionResult ExecuteCommand(string command)
    {
        ArgumentException.ThrowIfNullOrEmpty(command);
        return Run($"ExecuteCommand {command}", async (core, ct) =>
        {
            var (exitCode, output, errors) = await core.FileSystem.ExecuteAsync(command, null, ct).ConfigureAwait(false);
            var result = new CommandExecutionResult(exitCode, output, errors);
            if (exitCode != 0) Fail(result.Errors, new(errors.Trim() is { Length: > 0 } text ? text : $"The command ended with the exit code {exitCode}."));
            _xml?.Write("call", result.IsSuccess ? null : result.Failures[0].Message, ("command", command), ("output", output), ("erroroutput", errors));
            return result;
        });
    }

    // Helpers

    /// <summary>Makes a path absolute that begins at the home directory.</summary>
    private static string Resolve(CoreSession core, string path, bool keepMask = false)
    {
        if (!keepMask) return core.ResolvePath(path, core.HomeDirectory);
        var name = path.LastIndexOf('/') + 1;
        return Paths.WithSlash(core.ResolvePath(path[..name], core.HomeDirectory)) + path[name..];
    }

    private static async Task<FileItem> FindAsync(CoreSession core, string path, CancellationToken ct) =>
        await core.FileSystem.StatAsync(path, ct).ConfigureAwait(false) ?? throw new RemoteFileNotFoundException(path);

    private async Task LoggedAsync(string operation, Func<Task> action, params (string, object?)[] values)
    {
        try { await action().ConfigureAwait(false); }
        catch (IOException e) { _xml?.Write(operation, e.Message, values); throw; }
        _xml?.Write(operation, null, values);
    }

    private void Fail(List<SessionRemoteException> failures, SessionRemoteException error)
    {
        failures.Add(error);
        if (Failed is { } failed) Call(() => failed(this, new() { Error = error }));
    }

    /// <summary>Collects errors in the result instead of throwing them, except when the session is aborted.</summary>
    private async Task CollectAsync(OperationResultBase result, Func<Answers, Task> action)
    {
        var answers = new Answers(this, result);
        try { await answers.UntilAbortedAsync(() => action(answers)).ConfigureAwait(false); }
        catch (SessionRemoteException e) when (!_aborted) { Fail(result.Errors, e); }
        catch (Exception e) when (!_aborted && e is IOException or UnauthorizedAccessException) { Fail(result.Errors, new(e.Message, e)); }
    }

    /// <summary>The files that a path stands for whose last part can have * and ?.</summary>
    /// <exception cref="RemoteFileNotFoundException">A path without those stands for nothing.</exception>
    private static async Task<List<FileItem>> SelectAsync(IFileSystem fs, string path, CancellationToken ct)
    {
        var cut = (fs.IsLocal ? path.LastIndexOfAny(['\\', '/']) : path.LastIndexOf('/')) + 1;
        var (directory, name) = (path[..cut], path[cut..]);
        // With a slash at the end it is the directory itself.
        if (name.Length == 0) return directory.Trim('/').Length > 0 ? [await StatAsync(fs, directory).ConfigureAwait(false)] : throw new FileSystemException("The root directory cannot be used here.");
        if (!name.AsSpan().ContainsAny('*', '?') && await fs.StatAsync(path, ct).ConfigureAwait(false) is { } exact) return [exact];
        if (Unescape(name) is { } plain) return [await StatAsync(fs, directory + plain).ConfigureAwait(false)];
        if (!fs.IsLocal) directory = Paths.TrimEnd(directory);
        var matches = NameFilter(name, escaped: true);
        return [.. (await fs.ListAsync(directory.Length > 0 ? directory : ".", ct).ConfigureAwait(false)).Where(f => f.Name is not ("." or "..") && matches(f.Name)).OrderBy(f => f.Name, StringComparer.Ordinal)];

        async Task<FileItem> StatAsync(IFileSystem fs, string path)
        {
            path = fs.IsLocal ? Path.TrimEndingDirectorySeparator(path) : Paths.TrimEnd(path);
            return await fs.StatAsync(path, ct).ConfigureAwait(false) ?? throw new RemoteFileNotFoundException(path);
        }
    }

    /// <summary>The one name that a mask from <see cref="RemotePath.EscapeFileMask"/> stands for, or null when it stands for several.</summary>
    internal static string? Unescape(string mask)
    {
        var name = new System.Text.StringBuilder();
        for (var i = 0; i < mask.Length; i++)
        {
            if (mask[i] is '*' or '?') return null;
            if (mask[i] == '[' && i + 2 < mask.Length && mask[i + 2] == ']') { name.Append(mask[i + 1]); i += 2; continue; }
            if ("|;,<>".Contains(mask[i]) && i + 1 < mask.Length && mask[i + 1] == mask[i]) i++;
            name.Append(mask[i]);
        }
        return name.ToString();
    }

    /// <param name="escaped">Whether sets in brackets and doubled characters count, as in file masks. Otherwise only * and ? are special.</param>
    internal static Func<string, bool> NameFilter(string? mask, bool escaped = false)
    {
        if (string.IsNullOrEmpty(mask) || mask is "*" or "*.*") return _ => true;
        var text = new System.Text.StringBuilder();
        for (var i = 0; i < mask.Length; i++)
        {
            var c = mask[i];
            if ("|;,<>".Contains(c))
            {
                if (escaped && i + 1 < mask.Length && mask[i + 1] == c) i++;
                text.Append(c, 2);
            }
            else if (c == '[' && !escaped) text.Append("[[]");
            else text.Append(c);
        }
        var filter = new FileMask(text.ToString());
        return name => filter.Matches(name, directory: false);
    }

    /// <summary>Answers what the program would ask the user during an operation, and collects the errors.</summary>
    private sealed class Answers(Session session, OperationResultBase result) : ITransferInteraction
    {
        private bool _stopped;
        public int Failures => result.Errors.Count;
        public SessionRemoteException? ErrorSince(int before) => result.Errors.Count > before ? result.Errors[^1] : null;

        public Task<OverwriteReply> AskOverwriteAsync(OverwriteQuestion question, CancellationToken ct) => Task.FromResult(new OverwriteReply(OverwriteAnswer.Yes));
        public Task<bool> AskResumeAsync(FileItem source, FileItem partial, CancellationToken ct) => Task.FromResult(true);

        public Task<ErrorAnswer> AskErrorAsync(string message, CancellationToken ct)
        {
            session.Fail(result.Errors, new(message));
            if (session.QueryReceived is not { } received) return Task.FromResult(ErrorAnswer.Skip);
            var question = new QueryReceivedEventArgs(message);
            session.Call(() => received(session, question));
            _stopped = !question.GoesOn;
            return Task.FromResult(_stopped ? ErrorAnswer.Abort : ErrorAnswer.Skip);
        }

        /// <summary>The errors are in the result already when a handler has stopped the operation.</summary>
        public async Task UntilAbortedAsync(Func<Task> action)
        {
            try { await action().ConfigureAwait(false); }
            catch (OperationCanceledException) when (_stopped && !session._aborted) { }
        }

        /// <summary>Ends the rest of the operation, for <see cref="UntilAbortedAsync"/> to catch.</summary>
        public void ThrowIfAborted() { if (_stopped) throw new OperationCanceledException(); }
    }
}
