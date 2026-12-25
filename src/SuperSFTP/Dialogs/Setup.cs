using System.Runtime.InteropServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SuperSFTP.Core;
using SuperSFTP.Core.Config;
using SuperSFTP.Core.Scripting;
using SuperSFTP.Ui;

namespace SuperSFTP.Dialogs;

/// <summary>Installs the program, or updates it. The setup program unpacks everything and starts this.</summary>
public sealed partial class SetupWindow : DialogWindow
{
    private readonly Form _form = new(cards: true);
    private readonly ProgressBar _progress = new() { Maximum = 1, Visibility = Visibility.Collapsed, Margin = new Thickness(0, 12, 0, 0) };
    private readonly Installation _installation = new();
    private InstallOptions _options;
    private bool _working, _done;

    public SetupWindow() : base(null, "Install SuperSFTP")
    {
        Size = (620, 0);
        var earlier = _installation.Current;
        _options = earlier ?? new(Installation.DefaultFolder);
        var version = UpdateChecker.Current;
        _form.Note(earlier == null ? L.F($"Version {version}. It is installed for you only, so no administrator is needed.") : L.F($"This updates the installed program to version {version}. Your sites and settings stay."))
            .PathBox("Folder:", () => _options.Folder, v => _options = _options with { Folder = v }, this, folder: true, out var folder)
            .Toggle("Shortcut in the Start menu", () => _options.StartMenu, v => _options = _options with { StartMenu = v })
            .Toggle("Shortcut on the desktop", () => _options.Desktop, v => _options = _options with { Desktop = v })
            .Toggle("Upload command in Explorer's \"Send to\" menu", () => _options.SendTo, v => _options = _options with { SendTo = v })
            .Toggle("Open SFTP, FTP and other links", () => _options.Protocols, v => _options = _options with { Protocols = v })
            .Toggle("Add the folder to the search path, for use in scripts", () => _options.SearchPath, v => _options = _options with { SearchPath = v });
        // The working copy is replaced in place; another folder would need a new installation.
        folder.IsEnabled = earlier == null;
        Body = new StackPanel { Children = { _form.View, _progress } };
        WithButtons(earlier == null ? "Install" : "Update");
    }

    protected override bool CanClose(bool accepted)
    {
        if (_done) return true;
        if (_working) return false;
        if (accepted) _ = InstallAsync();
        return !accepted;
    }

    private async Task InstallAsync()
    {
        if (_form.Commit() is { } problem) { await Messages.ErrorAsync(this, problem); return; }
        Working(true);
        try
        {
            var progress = new Progress<double>(v => _progress.Value = v);
            await Task.Run(() => _installation.Install(AppContext.BaseDirectory, _options, UpdateChecker.Current.ToString(), progress));
            _progress.Value = 1;
            var (button, _) = await Messages.AskAsync(this, "SuperSFTP is installed", L.F($"The program is in {_options.Folder}."), ["Open SuperSFTP", "Close"]);
            if (button == 0) Launch.Open(Path.Combine(_options.Folder, Installation.Program));
            _done = true;
            Finish(true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or COMException or System.Security.SecurityException) { await Messages.ErrorAsync(this, e.Message); }
        finally { Working(false); }
    }

    private void Working(bool on)
    {
        _working = on;
        _progress.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        _form.View.Opacity = on ? 0.5 : 1;
        _form.View.IsHitTestVisible = !on;
    }

    /// <summary>For /silent. Returns the exit code.</summary>
    public static int InstallSilently(Arguments args)
    {
        var installation = new Installation();
        var options = installation.Current ?? new(Installation.DefaultFolder);
        if (args.Value("folder") is { } folder) options = options with { Folder = Path.GetFullPath(folder) };
        if (args.Has("desktop")) options = options with { Desktop = true };
        if (args.Has("searchpath")) options = options with { SearchPath = true };
        installation.Install(AppContext.BaseDirectory, options, UpdateChecker.Current.ToString());
        return 0;
    }
}

public sealed partial class UninstallWindow : DialogWindow
{
    private readonly Form _form = new(cards: true);
    private bool _settings, _done, _working;

    public UninstallWindow() : base(null, "Uninstall SuperSFTP")
    {
        Size = (560, 0);
        _form.Note("This removes the program and its shortcuts.")
            .Toggle("Also delete my settings, sites and stored passwords", () => false, v => _settings = v)
            .Note(L.F($"They are in {ConfigStore.DefaultDirectory}. Deleting them cannot be undone."));
        Body = _form.View;
        WithButtons("Uninstall");
    }

    protected override bool CanClose(bool accepted)
    {
        if (_done) return true;
        if (_working) return false;
        if (accepted) _ = UninstallAsync();
        return !accepted;
    }

    private async Task UninstallAsync()
    {
        _working = true;
        try
        {
            _form.Commit();
            await Task.Run(() => new Installation().Uninstall());
            if (_settings && Directory.Exists(ConfigStore.DefaultDirectory)) Directory.Delete(ConfigStore.DefaultDirectory, true);
            await Messages.InfoAsync(this, "SuperSFTP was uninstalled.");
            _done = true;
            Finish(true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception or System.Security.SecurityException) { await Messages.ErrorAsync(this, e.Message); }
        finally { _working = false; }
    }
}
