using SuperSFTP.Core.FileSystems;

namespace SuperSFTP.Core.Scripting;

/// <summary>Where a script writes and who answers its questions.</summary>
public interface IScriptHost : IInteraction
{
    void Print(string line);
    /// <summary>A line that the next progress line may replace. Null ends the progress display.</summary>
    void Progress(string? line);
    /// <summary>Index of the chosen option, or null when nobody can answer.</summary>
    Task<int?> ChooseAsync(string question, IReadOnlyList<string> options, CancellationToken ct);
    Stream OpenInput();
    Stream OpenOutput();
}

/// <summary>For unattended scripts: prints, and never answers.</summary>
public sealed class BatchHost(TextWriter output) : IScriptHost
{
    public void Print(string line) => output.WriteLine(line);
    public void Progress(string? line) { }
    public Task<int?> ChooseAsync(string question, IReadOnlyList<string> options, CancellationToken ct) => Task.FromResult<int?>(null);
    public Task<string[]?> PromptAsync(string title, string instructions, IReadOnlyList<Prompt> prompts, CancellationToken ct) => Task.FromResult<string[]?>(null);
    public Task<TrustAnswer> ConfirmTrustAsync(TrustQuestion question, CancellationToken ct)
    {
        output.WriteLine($"{(question.Changed ? "WARNING - POTENTIAL SECURITY BREACH! The key of the server has changed." : "The server's key is not known.")} {question.KeyKind} fingerprint: {question.Fingerprint}");
        output.WriteLine("Use the -hostkey or -certificate switch of the open command to accept it.");
        return Task.FromResult(TrustAnswer.Reject);
    }
    public void Banner(string text) => output.WriteLine(text.TrimEnd());
    public Stream OpenInput() => Console.OpenStandardInput();
    public Stream OpenOutput() => Console.OpenStandardOutput();
}
