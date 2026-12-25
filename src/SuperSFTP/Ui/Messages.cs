using SuperSFTP.Core.Config;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace SuperSFTP.Ui;

public static class Messages
{
    /// <summary>Shows a question and returns the index of the button; the last one is also Escape.</summary>
    public static async Task<(int Button, bool Checked)> AskAsync(Window? owner, string title, string text, IReadOnlyList<string> buttons, InfoBarSeverity? severity = null, string? checkbox = null, string? details = null, int defaultButton = 0)
    {
        var result = buttons.Count - 1;
        (text, buttons) = (L.T(text), [.. buttons.Select(L.T)]);
        // A plain "Confirm" says nothing; the question itself makes the better heading.
        if (title == "Confirm") { var end = text.IndexOf("\n\n", StringComparison.Ordinal); if (end > 0) (title, text) = (text[..end], text[(end + 2)..]); else if (text.Length <= 110) (title, text) = (text, ""); }
        var dialog = new DialogWindow(owner, title) { Size = (Math.Max(string.IsNullOrEmpty(details) ? 480 : 600, 48 + buttons.Count * (buttons.Max(b => b.Length) * 7.5 + 36)), 0) };
        var body = new StackPanel { Spacing = 12 };
        if (severity is { } level) body.Children.Add(new InfoBar { IsOpen = true, IsClosable = false, Severity = level, Message = text });
        else if (text.Length > 0) body.Children.Add(new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true });
        if (!string.IsNullOrEmpty(details)) body.Children.Add(new Border { CornerRadius = new CornerRadius(4), BorderThickness = new Thickness(1), Padding = new Thickness(12), Child = new ScrollViewer { MaxHeight = 220, Content = new TextBlock { Text = details, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true, FontFamily = new("Cascadia Mono, Consolas"), FontSize = 12 } } }.SetBrush("CardBackgroundFillColorDefaultBrush").SetBrush("CardStrokeColorDefaultBrush", border: true));
        CheckBox? check = null;
        if (checkbox != null) body.Children.Add(check = new CheckBox { Content = L.T(checkbox) });
        dialog.Body = body;
        for (var i = 0; i < buttons.Count; i++)
        {
            var index = i;
            dialog.AddButton(buttons[i], () => { result = index; dialog.Finish(true); }, isDefault: i == defaultButton);
        }
        await dialog.ShowAsync();
        return (result, check?.IsChecked == true);
    }

    public static Task ErrorAsync(Window? owner, string text, string? details = null) => AskAsync(owner, "Something went wrong", text, ["OK"], InfoBarSeverity.Error, details: details);
    public static Task InfoAsync(Window? owner, string text) => AskAsync(owner, "SuperSFTP", text, ["OK"]);
    public static async Task<bool> ConfirmAsync(Window? owner, string text, string yes = "Yes", string no = "No") => (await AskAsync(owner, "Confirm", text, [yes, no])).Button == 0;

    public static async Task<string?> InputAsync(Window? owner, string title, string label, string value = "", bool allowEmpty = false, string accept = "OK")
    {
        var dialog = new DialogWindow(owner, title) { Size = (460, 0) }.WithButtons(accept);
        var box = new TextBox { Header = L.T(label), Text = value, IsSpellCheckEnabled = false };
        dialog.Body = box;
        dialog.FocusFirst = box;
        dialog.Validate = () => allowEmpty || box.Text.Trim().Length > 0 ? null : "Enter a value.";
        return await dialog.ShowAsync() ? box.Text : null;
    }

    public static async Task<string[]?> PromptAsync(Window? owner, string title, string text, IReadOnlyList<Core.FileSystems.Prompt> prompts)
    {
        var dialog = new DialogWindow(owner, title) { Size = (440, 0) }.WithButtons();
        var body = new StackPanel { Spacing = 10 };
        if (text.Length > 0) body.Children.Add(new TextBlock { Text = L.T(text), TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true });
        var read = new List<Func<string>>();
        foreach (var p in prompts)
        {
            Control editor;
            if (p.Echo) { var t = new TextBox { Header = L.T(p.Label), Text = p.Default, IsSpellCheckEnabled = false }; editor = t; read.Add(() => t.Text); }
            else { var t = new PasswordBox { Header = L.T(p.Label) }; editor = t; read.Add(() => t.Password); }
            dialog.FocusFirst ??= editor;
            body.Children.Add(editor);
        }
        dialog.Body = body;
        return await dialog.ShowAsync() ? [.. read.Select(r => r())] : null;
    }
}
