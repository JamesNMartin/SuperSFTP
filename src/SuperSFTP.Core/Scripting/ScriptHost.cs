using SuperSFTP.Core.FileSystems;

namespace SuperSFTP.Core.Scripting;

/// <summary>Where a script writes to, and who answers its questions.</summary>
public interface IScriptHost : IInteraction
{
    void Print(string line);
    /// <summary>Shows a line that the next one replaces, or removes it with null.</summary>
    void Progress(string? line);
    /// <summary>The number of the chosen option, or null when nobody can answer. The first capital letter of an option is its key.</summary>
    Task<int?> ChooseAsync(string question, IReadOnlyList<string> options, CancellationToken ct);
    /// <summary>For "put -".</summary>
    Stream OpenInput();
    /// <summary>For "get file -".</summary>
    Stream OpenOutput();
}

/// <summary>Writes to a text and answers nothing.</summary>
public sealed class BatchHost(TextWriter output) : IScriptHost
{
    private readonly Lock _gate = new();

    public void Print(string line) { lock (_gate) output.WriteLine(line); }
    public void Progress(string? line) { }
    public void Banner(string text) => Print(text.TrimEnd());
    public Task<int?> ChooseAsync(string question, IReadOnlyList<string> options, CancellationToken ct) => Task.FromResult<int?>(null);
    public Task<string[]?> PromptAsync(string title, string instructions, IReadOnlyList<Prompt> prompts, CancellationToken ct) => Task.FromResult<string[]?>(null);
    public Task<TrustAnswer> ConfirmTrustAsync(TrustQuestion question, CancellationToken ct) => Task.FromResult(TrustAnswer.Reject);
    public Stream OpenInput() => throw new ScriptException("There is no standard input here.");
    public Stream OpenOutput() => throw new ScriptException("There is no standard output here.");
}
