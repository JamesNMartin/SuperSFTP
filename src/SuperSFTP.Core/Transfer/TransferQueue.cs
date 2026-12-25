using System.Collections.Concurrent;
using SuperSFTP.Core.Config;
using SuperSFTP.Core.Files;
using SuperSFTP.Core.FileSystems;

namespace SuperSFTP.Core.Transfer;

public enum QueueState { Pending, Connecting, Running, Paused, NeedsAnswer, Done, Failed, Cancelled }

public sealed class QueueItem
{
    private readonly CancellationTokenSource _cancel = new();
    internal TransferEngine? Engine;
    internal Func<Task>? Answer;

    public required Session Session { get; init; }
    public required bool Upload { get; init; }
    public required bool Move { get; init; }
    public required IReadOnlyList<FileItem> Items { get; init; }
    public required string SourceDirectory { get; init; }
    public required string TargetDirectory { get; init; }
    public required CopyOptions Options { get; init; }
    public bool ConfirmOverwrite { get; init; } = true;
    /// <summary>Where the same transfer was before it moved to the queue.</summary>
    public TransferCheckpoint? Continue { get; init; }

    public QueueState State { get; internal set; }
    public string? Error { get; internal set; }
    public string? Question { get; internal set; }
    public DateTime? Finished { get; internal set; }
    public TransferProgress? Progress => Engine?.Progress;
    internal CancellationToken Token => _cancel.Token;
    public bool IsFinished => State is QueueState.Done or QueueState.Failed or QueueState.Cancelled;
    public bool IsActive => !IsFinished && State != QueueState.Pending;
    /// <summary>KB/s; 0 is unlimited.</summary>
    public int SpeedLimit { get => Options.SpeedLimit; set { Options.SpeedLimit = value; if (Engine != null) Engine.Control.SpeedLimit = value * 1024L; } }

    public string Description => Items.Count == 1 ? Items[0].Name : L.F($"{Items.Count} files and folders");

    internal void Cancel() { _cancel.Cancel(); Engine?.Control.Resume(); }
}

/// <summary>Runs transfers in the background, each on its own connection, a limited number at a time.</summary>
public sealed class TransferQueue(ConfigStore config) : IAsyncDisposable
{
    private readonly List<QueueItem> _items = [];
    private readonly Lock _gate = new();
    private readonly ConcurrentDictionary<Session, ConcurrentBag<IFileSystem>> _idle = [];
    private int _extra;
    internal int ExtraConnections => Volatile.Read(ref _extra);

    /// <summary>Asks the user a question on behalf of an item; set by the UI. Answers wait until the user opens them.</summary>
    public Func<QueueItem, ITransferInteraction>? InteractionFactory { get; set; }
    public Func<QueueItem, IInteraction>? ConnectionInteractionFactory { get; set; }

    public event Action? Changed;
    public event Action<QueueItem>? ItemFinished;
    public event Action? Emptied;

    public bool Enabled { get; private set; } = config.Settings.QueueEnabled;
    public IReadOnlyList<QueueItem> Items { get { lock (_gate) return [.. _items]; } }
    public int PendingCount { get { lock (_gate) return _items.Count(i => !i.IsFinished); } }

    public void SetEnabled(bool enabled) { Enabled = enabled; Pump(); Changed?.Invoke(); }

    public void Add(QueueItem item)
    {
        lock (_gate) _items.Add(item);
        Pump();
        Changed?.Invoke();
    }

    private void Pump()
    {
        lock (_gate)
        {
            if (!Enabled) return;
            foreach (var item in _items.Where(i => i.State == QueueState.Pending).ToList())
            {
                if (_items.Count(i => i.IsActive) + _extra >= Math.Max(1, config.Settings.QueueTransferLimit)) break;
                Start(item);
            }
        }
    }

    private void Start(QueueItem item) { item.State = QueueState.Connecting; _ = Task.Run(() => RunAsync(item)); }

    public void ExecuteNow(QueueItem item) { lock (_gate) if (item.State == QueueState.Pending) Start(item); Changed?.Invoke(); }

    public void Cancel(QueueItem item)
    {
        lock (_gate)
        {
            if (item.IsFinished) _items.Remove(item);
            else if (item.State == QueueState.Pending) { item.State = QueueState.Cancelled; _items.Remove(item); }
        }
        item.Cancel();
        Changed?.Invoke();
    }

    public void Pause(QueueItem item) { if (item.State == QueueState.Running) { item.Engine?.Control.Pause(); item.State = QueueState.Paused; Changed?.Invoke(); } }
    public void Resume(QueueItem item) { if (item.State == QueueState.Paused) { item.State = QueueState.Running; item.Engine?.Control.Resume(); Changed?.Invoke(); } }
    public void PauseAll() { foreach (var i in Items) Pause(i); }
    public void ResumeAll() { foreach (var i in Items) Resume(i); }
    public void CancelAll() { foreach (var i in Items) Cancel(i); }
    public void RemoveFinished() { lock (_gate) _items.RemoveAll(i => i.IsFinished); Changed?.Invoke(); }

    public void Move(QueueItem item, int delta)
    {
        lock (_gate)
        {
            var from = _items.IndexOf(item);
            var to = from + delta;
            if (item.State != QueueState.Pending || to < 0 || to >= _items.Count || _items[to].State != QueueState.Pending) return;
            _items.RemoveAt(from);
            _items.Insert(to, item);
        }
        Changed?.Invoke();
    }

    /// <summary>Opens the question an item is waiting on.</summary>
    public Task AnswerAsync(QueueItem item) => item.Answer?.Invoke() ?? Task.CompletedTask;

    /// <summary>Drops finished items after the configured time.</summary>
    public void Expire()
    {
        var keep = config.Settings.KeepCompletedSeconds;
        if (keep < 0) return;
        int removed;
        lock (_gate) removed = _items.RemoveAll(i => i.State is QueueState.Done or QueueState.Cancelled && i.Finished < DateTime.UtcNow.AddSeconds(-keep));
        if (removed > 0) Changed?.Invoke();
    }

    private async Task<IFileSystem> OpenAsync(QueueItem item, CancellationToken ct)
    {
        if (_idle.TryGetValue(item.Session, out var bag)) while (bag.TryTake(out var idle)) { if (idle.IsConnected) return idle; await idle.DisposeAsync().ConfigureAwait(false); }
        return await item.Session.OpenAnotherAsync(ConnectionInteractionFactory?.Invoke(item), ct).ConfigureAwait(false);
    }

    private async Task GiveBackAsync(QueueItem item, IFileSystem remote, bool healthy)
    {
        if (healthy && remote.IsConnected && item.Session.IsConnected) _idle.GetOrAdd(item.Session, _ => []).Add(remote);
        else await remote.DisposeAsync().ConfigureAwait(false);
    }

    /// <summary>Lets a transfer use connections that no other transfer needs.</summary>
    private async Task<IFileSystem?> OpenExtraAsync(QueueItem item, CancellationToken ct)
    {
        lock (_gate)
        {
            if (_items.Exists(i => i.State == QueueState.Pending) || _items.Count(i => i.IsActive) + _extra >= Math.Max(1, config.Settings.QueueTransferLimit)) return null;
            _extra++;
        }
        try { return await OpenAsync(item, ct).ConfigureAwait(false); }
        catch { lock (_gate) _extra--; throw; }
    }

    private async Task CloseExtraAsync(QueueItem item, IFileSystem extra)
    {
        await GiveBackAsync(item, extra, !item.Token.IsCancellationRequested).ConfigureAwait(false);
        lock (_gate) _extra--;
        Pump();
    }

    private async Task RunAsync(QueueItem item)
    {
        IFileSystem? remote = null;
        var ct = item.Token;
        try
        {
            Changed?.Invoke();
            remote = await OpenAsync(item, ct).ConfigureAwait(false);
            var settings = config.Settings;
            var interaction = InteractionFactory?.Invoke(item) ?? new AutomaticAnswers(OverwriteAnswer.Yes, ErrorAnswer.Skip);
            var (from, to) = item.Upload ? ((IFileSystem)LocalFileSystem.Instance, remote) : (remote, LocalFileSystem.Instance);
            var engine = item.Engine = new TransferEngine(from, to, item.SourceDirectory, item.Options, new Waiting(this, item, interaction), item.ConfirmOverwrite)
            {
                Move = item.Move, OverwriteRecycleBin = item.Upload ? item.Session.OverwriteRecycleBin : null, RemoteCrLf = item.Session.Data.EOLType == 1,
                FollowDirectoryLinks = item.Session.Data.FollowDirectorySymlinks, AutoReconnect = settings.AutoReconnect,
                OpenExtra = settings.QueueParallel ? token => OpenExtraAsync(item, token) : null, CloseExtra = extra => CloseExtraAsync(item, extra), ExtraWanted = () => { lock (_gate) return _items.Exists(i => i.State == QueueState.Pending); }, Continue = item.Continue,
                ReconnectDelay = TimeSpan.FromSeconds(settings.ReconnectDelaySeconds), ReconnectFor = TimeSpan.FromSeconds(settings.ReconnectForSeconds),
            };
            item.State = QueueState.Running;
            Changed?.Invoke();
            await engine.RunAsync(item.Items, item.TargetDirectory, ct).ConfigureAwait(false);
            item.State = engine.Errors.Count == 0 ? QueueState.Done : QueueState.Failed;
            item.Error = engine.Errors.Count == 0 ? null : string.Join('\n', engine.Errors);
        }
        catch (OperationCanceledException) { item.State = QueueState.Cancelled; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or FormatException) { item.State = QueueState.Failed; item.Error = e.Message; }
        catch (Exception e)
        {
            // A worker has nobody above it to report to, so the item itself must carry the failure.
            item.State = QueueState.Failed;
            item.Error = $"{e.GetType().Name}: {e.Message}";
            item.Session.Log.Error(e.ToString());
        }
        finally
        {
            item.Finished = DateTime.UtcNow;
            if (remote != null) await GiveBackAsync(item, remote, item.State == QueueState.Done).ConfigureAwait(false);
            Pump();
            ItemFinished?.Invoke(item);
            Changed?.Invoke();
            if (PendingCount == 0) Emptied?.Invoke();
        }
    }

    /// <summary>Cancels a closing session's items and closes its spare connections.</summary>
    public async Task ReleaseAsync(Session session)
    {
        foreach (var item in Items.Where(i => i.Session == session && !i.IsFinished)) Cancel(item);
        if (_idle.TryRemove(session, out var bag)) foreach (var fs in bag) await fs.DisposeAsync().ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        CancelAll();
        foreach (var session in _idle.Keys) await ReleaseAsync(session).ConfigureAwait(false);
    }

    /// <summary>Marks the item as waiting, and holds the worker until the user asks to see the question.</summary>
    private sealed class Waiting(TransferQueue queue, QueueItem item, ITransferInteraction inner) : ITransferInteraction
    {
        private async Task<T> Ask<T>(string text, Func<Task<T>> ask, CancellationToken ct)
        {
            if (inner is AutomaticAnswers) return await ask().ConfigureAwait(false);
            var result = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
            item.Question = text;
            item.Answer = async () =>
            {
                try { result.TrySetResult(await ask().ConfigureAwait(false)); }
                catch (OperationCanceledException) { result.TrySetCanceled(ct); }
            };
            item.State = QueueState.NeedsAnswer;
            queue.Changed?.Invoke();
            try { return await result.Task.WaitAsync(ct).ConfigureAwait(false); }
            finally { (item.Question, item.Answer, item.State) = (null, null, QueueState.Running); queue.Changed?.Invoke(); }
        }

        public Task<OverwriteReply> AskOverwriteAsync(OverwriteQuestion q, CancellationToken ct) => Ask(L.F($"Overwrite '{q.Target.Name}'?"), () => inner.AskOverwriteAsync(q, ct), ct);
        public Task<bool> AskResumeAsync(FileItem source, FileItem partial, CancellationToken ct) => Ask(L.F($"Resume '{source.Name}'?"), () => inner.AskResumeAsync(source, partial, ct), ct);
        public Task<ErrorAnswer> AskErrorAsync(string message, CancellationToken ct) => Ask(message, () => inner.AskErrorAsync(message, ct), ct);
    }
}

/// <summary>Gives the same answer every time.</summary>
public sealed class AutomaticAnswers(OverwriteAnswer overwrite, ErrorAnswer error, bool resume = true) : ITransferInteraction
{
    public Task<OverwriteReply> AskOverwriteAsync(OverwriteQuestion question, CancellationToken ct) => Task.FromResult(new OverwriteReply(overwrite));
    public Task<bool> AskResumeAsync(FileItem source, FileItem partial, CancellationToken ct) => Task.FromResult(resume);
    public Task<ErrorAnswer> AskErrorAsync(string message, CancellationToken ct) => Task.FromResult(error);
}
