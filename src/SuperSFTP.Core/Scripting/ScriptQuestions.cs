using SuperSFTP.Core.Files;
using SuperSFTP.Core.FileSystems;
using SuperSFTP.Core.Transfer;

namespace SuperSFTP.Core.Scripting;

public sealed partial class ScriptEngine
{
    /// <summary>Passes questions on to the user, or answers them as "option batch" says.</summary>
    private sealed class Questions(ScriptEngine engine) : IInteraction, ITransferInteraction
    {
        private bool Unattended => engine.Batch != BatchMode.Off;

        public void Banner(string text) => engine._host.Banner(text);

        public Task<string[]?> PromptAsync(string title, string instructions, IReadOnlyList<Prompt> prompts, CancellationToken ct)
        {
            if (!Unattended) return engine._host.PromptAsync(title, instructions, prompts, ct);
            // Without this, a wrong password in a script would only look like a cancelled login.
            engine._host.Print($"The login needs an answer that nobody can give in batch mode, or the given one was refused: {string.Join(", ", prompts.Select(p => p.Label.Trim().TrimEnd(':')))}");
            return Task.FromResult<string[]?>(null);
        }

        public Task<TrustAnswer> ConfirmTrustAsync(TrustQuestion question, CancellationToken ct)
        {
            if (!Unattended) return engine._host.ConfirmTrustAsync(question, ct);
            engine._host.Print($"The key of {question.Host} {(question.Changed ? "differs from the one that was accepted before" : "is not known")}.\n{question.KeyKind} fingerprint: {question.Fingerprint}\nIf it is the right one, accept it with the switch -hostkey or -certificate of the \"open\" command.");
            return Task.FromResult(TrustAnswer.Reject);
        }

        public async Task<OverwriteReply> AskOverwriteAsync(OverwriteQuestion question, CancellationToken ct)
        {
            if (!engine.Confirm) return new(OverwriteAnswer.Yes);
            if (Unattended) return new(OverwriteAnswer.No);
            List<(string Text, OverwriteAnswer Answer)> options = [("Yes", OverwriteAnswer.Yes), ("No", OverwriteAnswer.No), ("yes to All", OverwriteAnswer.YesToAll), ("no to all (Skip)", OverwriteAnswer.NoToAll), ("nEwer only", OverwriteAnswer.NewerOnly)];
            if (question.CanResume) options.Add(("Resume", OverwriteAnswer.Resume));
            if (question.CanAppend) options.Add(("aPpend", OverwriteAnswer.Append));
            options.Add(("Cancel", OverwriteAnswer.Cancel));
            static string Describe(FileItem item) => FormattableString.Invariant($"{item.Size} bytes, {item.Modified?.ToLocalTime():yyyy-MM-dd HH:mm:ss}");
            var text = $"'{question.Target.FullPath}' exists. Overwrite it?\n  New:      {Describe(question.Source)}\n  Existing: {Describe(question.Target)}";
            var choice = await engine._host.ChooseAsync(text, [.. options.Select(o => o.Text)], ct).ConfigureAwait(false);
            return new(choice is { } index ? options[index].Answer : OverwriteAnswer.No);
        }

        public async Task<bool> AskResumeAsync(FileItem source, FileItem partial, CancellationToken ct) =>
            Unattended || !engine.Confirm || await engine._host.ChooseAsync($"'{source.Name}' was transferred in part. Go on where it stopped?", ["Yes", "No"], ct).ConfigureAwait(false) is null or 0;

        public async Task<ErrorAnswer> AskErrorAsync(string message, CancellationToken ct)
        {
            if (engine.Batch == BatchMode.Continue)
            {
                engine.AnyError = true;
                engine._host.Print(message);
                return ErrorAnswer.Skip;
            }
            if (Unattended) return ErrorAnswer.Abort;
            var choice = await engine._host.ChooseAsync(message, ["Retry", "Skip", "skip aLl", "Abort"], ct).ConfigureAwait(false);
            var answer = choice switch { 0 => ErrorAnswer.Retry, 1 => ErrorAnswer.Skip, 2 => ErrorAnswer.SkipAll, _ => ErrorAnswer.Abort };
            if (answer != ErrorAnswer.Retry) engine.AnyError = true;
            return answer;
        }
    }
}
