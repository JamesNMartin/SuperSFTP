using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SuperSFTP.Core.Config;
using SuperSFTP.Ui;
using Windows.ApplicationModel.DataTransfer;

namespace SuperSFTP.Dialogs;

/// <summary>Makes a new SSH key, or turns an existing one into a PuTTY key file.</summary>
public sealed partial class KeyDialog : DialogWindow
{
    public string File { get; private set; } = "";

    public KeyDialog(Window owner, string existing) : base(owner, "SSH key")
    {
        HelpTopic = "sshkeys";
        (_parent, Size) = (owner, (600, 0));
        var (convert, kind, source, current, comment, passphrase, again) = (existing.Length > 0, KeyKind.Ed25519, existing, "", "", "", "");
        var folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".ssh");
        File = Path.Combine(folder, "id_ed25519.ppk");
        var form = new Form().Radio("", [(false, "New key"), (true, "Existing key")], () => convert, v => convert = v, out var mode)
            .Choice("Type:", [(KeyKind.Ed25519, "Ed25519 (recommended)"), (KeyKind.Rsa4096, "RSA, 4096 bits"), (KeyKind.Rsa3072, "RSA, 3072 bits"), (KeyKind.NistP256, "ECDSA, nistp256"), (KeyKind.NistP384, "ECDSA, nistp384"), (KeyKind.NistP521, "ECDSA, nistp521")], () => kind, v => kind = v, out var type)
            .PathBox("Convert or change this key:", () => source, v => source = v, this, false, out var input, ".ppk", ".pem", ".key")
            .Secret("Its passphrase, if it has one:", () => "", v => current = v, out var old)
            .Text("Comment:", () => "", v => comment = v.Trim(), out _, "Empty keeps the comment, or uses your name and computer for a new key")
            .Row(r => r.Secret("New passphrase:", () => "", v => passphrase = v).Secret("Again:", () => "", v => again = v), 1, 1)
            .Text("Save as PuTTY key file:", () => File, v => File = v.Trim(), out var output)
            .Note("Without a passphrase, anyone who gets the file can use the key.");
        form.When(() => mode.SelectedIndex == 0, type).When(() => mode.SelectedIndex == 1, input, old);
        // A name that the user has typed stays.
        var suggested = File;
        void Suggest()
        {
            if (output.Text != suggested) return;
            var name = mode.SelectedIndex == 0 ? "id_" + (type.SelectedIndex switch { 0 => "ed25519", 1 or 2 => "rsa", _ => "ecdsa" }) : "";
            suggested = name.Length > 0 ? Path.Combine(folder, name + ".ppk") : input.Text.Trim() is { Length: > 0 } i ? Path.ChangeExtension(i, ".ppk") : "";
            output.Text = suggested;
        }
        form.Changed += Suggest;
        Suggest();
        Body = form.View;
        WithButtons("Save");
        Validate = () =>
        {
            if (form.Commit() is { } problem) return problem;
            if (passphrase != again) return "The two passphrases differ.";
            if (File.Length == 0) return "Enter the name of the key file.";
            if (convert && !System.IO.File.Exists(source)) return "Choose the existing key.";
            if (System.IO.File.Exists(File) && !(convert && string.Equals(Path.GetFullPath(source), Path.GetFullPath(File), StringComparison.OrdinalIgnoreCase))) return "This file already exists. Choose another name.";
            try
            {
                var key = convert ? SshKeyFile.Load(source, current.Length > 0 ? current : null) : SshKeyFile.Generate(kind, $"{Environment.UserName}@{Environment.MachineName}");
                if (comment.Length > 0) key.Comment = comment;
                Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(File))!);
                key.Save(File, passphrase);
                _line = key.PublicLine;
                return null;
            }
            catch (Exception e) when (e is IOException or FormatException or UnauthorizedAccessException or NotSupportedException or ArgumentException) { return e.Message; }
        };
    }

    private readonly Window _parent;
    private string _line = "";

    /// <summary>Saves the key, and then shows what the server needs.</summary>
    public new async Task<bool> ShowAsync()
    {
        if (!await base.ShowAsync()) return false;
        var (button, _) = await Messages.AskAsync(_parent, "The key was saved", L.F($"{File}\n\nAdd this line to ~/.ssh/authorized_keys on the server, or use Install Public Key into Server."), ["Copy public key", "Close"], details: _line);
        if (button == 0) { var package = new DataPackage(); package.SetText(_line); Clipboard.SetContent(package); }
        return true;
    }
}
