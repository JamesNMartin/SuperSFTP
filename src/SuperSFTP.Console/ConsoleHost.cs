using System.Text;
using SuperSFTP.Core.FileSystems;
using SuperSFTP.Core.Scripting;

namespace SuperSFTP.ConsoleApp;

/// <summary>Ctrl+C cancels the running command; pressed again within a second, or while idle, it ends the program.</summary>
internal sealed class Interrupt : IDisposable
{
    private CancellationTokenSource _source = new();
    public CancellationToken Token => _source.Token;
    public bool WasInterrupted { get; private set; }

    public Interrupt() => Console.CancelKeyPress += OnCancel;

    private void OnCancel(object? sender, ConsoleCancelEventArgs e)
    {
        if (_source.IsCancellationRequested) return; // a second press terminates
        e.Cancel = true;
        WasInterrupted = true;
        _source.Cancel();
    }

    public void Reset() { if (!_source.IsCancellationRequested) return; _source.Dispose(); _source = new(); }
    public void Dispose() { Console.CancelKeyPress -= OnCancel; _source.Dispose(); }
}

internal sealed class ConsoleHost(TextWriter output, bool interactive) : IScriptHost
{
    private readonly Lock _gate = new();
    private int _progressLength;

    public void Print(string line) { lock (_gate) { ClearProgress(); output.WriteLine(line); } }

    public void Progress(string? line)
    {
        if (Console.IsOutputRedirected) return;
        lock (_gate)
        {
            ClearProgress();
            if (line == null) return;
            line = line.Length >= Console.WindowWidth ? line[..(Console.WindowWidth - 1)] : line;
            output.Write(line);
            _progressLength = line.Length;
        }
    }

    private void ClearProgress()
    {
        if (_progressLength > 0) output.Write("\r" + new string(' ', _progressLength) + "\r");
        _progressLength = 0;
    }

    public Task<int?> ChooseAsync(string question, IReadOnlyList<string> options, CancellationToken ct)
    {
        if (!interactive) return Task.FromResult<int?>(null);
        Progress(null);
        // The capital letter of an option is its key.
        var keys = options.Select(o => o.First(char.IsUpper)).ToList();
        Print(question);
        output.Write(string.Join(", ", options.Select((o, i) => $"({keys[i]}) {o}")) + ": ");
        while (true)
        {
            var key = Console.ReadKey(intercept: true);
            var index = keys.IndexOf(char.ToUpperInvariant(key.KeyChar));
            if (index < 0) continue;
            output.WriteLine(options[index]);
            return Task.FromResult<int?>(index);
        }
    }

    public Task<string[]?> PromptAsync(string title, string instructions, IReadOnlyList<Prompt> prompts, CancellationToken ct)
    {
        if (!interactive) return Task.FromResult<string[]?>(null);
        Progress(null);
        if (instructions.Length > 0) output.WriteLine(instructions);
        var answers = new string[prompts.Count];
        for (var i = 0; i < prompts.Count; i++)
        {
            output.Write(prompts[i].Label.TrimEnd() + " ");
            var answer = prompts[i].Echo ? Console.ReadLine() : ReadSecret();
            if (answer == null) return Task.FromResult<string[]?>(null);
            answers[i] = answer;
        }
        return Task.FromResult<string[]?>(answers);
    }

    private string? ReadSecret()
    {
        var text = new StringBuilder();
        while (true)
        {
            var key = Console.ReadKey(intercept: true);
            if (key.Key == ConsoleKey.Enter) { output.WriteLine(); return text.ToString(); }
            if (key.Key == ConsoleKey.Escape) { output.WriteLine(); return null; }
            if (key.Key == ConsoleKey.Backspace) { if (text.Length > 0) text.Length--; }
            else if (key.KeyChar != '\0') text.Append(key.KeyChar);
        }
    }

    public async Task<TrustAnswer> ConfirmTrustAsync(TrustQuestion q, CancellationToken ct)
    {
        Print(q.Changed
            ? $"WARNING - POTENTIAL SECURITY BREACH!\nThe key of {q.Host} differs from the one that was trusted before. Someone may be intercepting the connection."
            : $"The identity of {q.Host} is not known yet. Check the fingerprint with the server's administrator.");
        Print($"{q.KeyKind} fingerprint: {q.Fingerprint}{(q.Details.Length > 0 ? "\n" + q.Details : "")}");
        if (!interactive) { Print("Use the -hostkey or -certificate switch of the open command to accept it."); return TrustAnswer.Reject; }
        return await ChooseAsync("Continue connecting?", ["Yes, and remember it", "Once", "No"], ct) switch { 0 => TrustAnswer.Always, 1 => TrustAnswer.Once, _ => TrustAnswer.Reject };
    }

    public void Banner(string text) => Print(text.TrimEnd());
    public Stream OpenInput() => Console.OpenStandardInput();
    public Stream OpenOutput() => Console.OpenStandardOutput();
}
