using SuperSFTP.Core.Config;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SuperSFTP.Core.Files;
using SuperSFTP.Core.FileSystems;
using SuperSFTP.Core.Transfer;
using SuperSFTP.Dialogs;

namespace SuperSFTP.Ui;

/// <summary>Brings questions of background work to the user, one at a time.</summary>
public sealed class UiInteraction(Window owner) : IInteraction, ITransferInteraction
{
    private readonly DispatcherQueue _queue = owner.DispatcherQueue;
    private readonly SemaphoreSlim _one = new(1);

    private async Task<T> OnUi<T>(Func<Task<T>> ask, CancellationToken ct)
    {
        await _one.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var result = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
            if (!_queue.TryEnqueue(async () => 
            {
                DialogWindow.Questions++;
                try { result.SetResult(await ask()); } catch (Exception e) { result.SetException(e); } finally { DialogWindow.Questions--; }
            })) throw new OperationCanceledException();
            return await result.Task.WaitAsync(ct).ConfigureAwait(false);
        }
        finally { _one.Release(); }
    }

    /// <summary>The window in front, so that a question never opens behind a progress window.</summary>
    private Window Top => ProgressWindow.Active is { } progress ? progress : owner;

    public Task<string[]?> PromptAsync(string title, string instructions, IReadOnlyList<Prompt> prompts, CancellationToken ct) => OnUi(() => Messages.PromptAsync(Top, title, instructions, prompts), ct);

    public Task<TrustAnswer> ConfirmTrustAsync(TrustQuestion q, CancellationToken ct) => OnUi(async () =>
    {
        var text = q.Changed
            ? L.F($"The key of {q.Host} does not match the one that was trusted before. Either the administrator changed it, or somebody is intercepting the connection.\n\nDo not continue unless you know why it changed.")
            : L.F($"The key of {q.Host} is not known yet, so there is no guarantee that this is the server you think it is. Compare the fingerprint with one from the server's administrator.");
        var (button, _) = await Messages.AskAsync(Top, q.Changed ? "Possible security breach" : "Connect to an unknown server?", text, q.Changed ? ["Update the trusted key", "Connect once", "Cancel"] : ["Accept", "Connect once", "Cancel"], q.Changed ? InfoBarSeverity.Error : null,
            details: $"{q.KeyKind}\n{q.Fingerprint}{(q.Details.Length > 0 ? "\n\n" + q.Details : "")}", defaultButton: q.Changed ? 2 : 0);
        return button switch { 0 => TrustAnswer.Always, 1 => TrustAnswer.Once, _ => TrustAnswer.Reject };
    }, ct);

    public void Banner(string text) { if (text.Trim().Length > 0) _queue.TryEnqueue(async () => await new TextWindow(Top, "Message from the server", text).ShowAsync()); }

    public Task<OverwriteReply> AskOverwriteAsync(OverwriteQuestion question, CancellationToken ct) => OnUi(async () => { var d = new OverwriteDialog(Top, question); await d.ShowAsync(); return d.Reply; }, ct);

    public Task<bool> AskResumeAsync(FileItem source, FileItem partial, CancellationToken ct) => !App.Config.Settings.ConfirmResume ? Task.FromResult(true) : OnUi(async () =>
        (await Messages.AskAsync(Top, "Confirm", L.F($"'{source.Name}' was transferred only partially ({Panels.ColumnLayout.ShortSize(partial.Size)} of {Panels.ColumnLayout.ShortSize(source.Size)}). Resume the transfer?"), ["Resume", "Start over"])).Button == 0, ct);

    public Task<ErrorAnswer> AskErrorAsync(string message, CancellationToken ct) => App.Config.Settings.ContinueOnError ? Task.FromResult(ErrorAnswer.Skip) : OnUi(async () =>
        (await Messages.AskAsync(Top, "Something went wrong", message, ["Retry", "Skip", "Skip all", "Abort"], InfoBarSeverity.Error)).Button switch { 0 => ErrorAnswer.Retry, 1 => ErrorAnswer.Skip, 2 => ErrorAnswer.SkipAll, _ => ErrorAnswer.Abort }, ct);
}
