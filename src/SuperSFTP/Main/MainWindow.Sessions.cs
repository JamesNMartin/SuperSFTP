using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using SuperSFTP.Core;
using SuperSFTP.Core.Config;
using SuperSFTP.Core.Files;
using SuperSFTP.Core.FileSystems;
using SuperSFTP.Core.Scripting;
using SuperSFTP.Dialogs;
using SuperSFTP.Panels;
using SuperSFTP.Ui;

namespace SuperSFTP.Main;

public enum OnceDone { Idle, Disconnect, Sleep, ShutDown }

public sealed partial class MainWindow
{
    private readonly Dictionary<Session, DateTime> _connectedAt = [];
    private OnceDone _onceQueueEmpty;

    private UIElement NewTabButton()
    {
        var button = new SplitButton { Content = L.T("New tab"), Margin = new Thickness(4, 0, 8, 4), VerticalAlignment = VerticalAlignment.Center, IsTabStop = false };
        button.Click += (_, _) => _ = RunAsync("NewTab", ActivePanel);
        var menu = new MenuFlyout();
        menu.Opening += (_, _) =>
        {
            menu.Items.Clear();
            foreach (var id in new[] { "NewRemoteTab", "NewLocalTab", "NewTabRemote", "-" }) menu.Items.Add(Tools.Item(id));
            FillSites(menu.Items, "");
        };
        button.Flyout = menu;
        return button;
    }

    // ---- Tabs ----

    private void DressTab(TabViewItem item, SessionTab tab)
    {
        var text = tab.Title + (tab.Session is { IsConnected: false } ? " (disconnected)" : "");
        if (item.Header as string != text) item.Header = text;
        var glyph = tab.Session == null ? "\uE8B7" : "\uE968";
        item.IconSource = new FontIconSource { Glyph = glyph, Foreground = tab.Color != 0 ? new SolidColorBrush(Colors.FromRgb(tab.Color)) : IconTint.BrushFor(glyph) };
        if (tab.Color != 0) item.Background = new SolidColorBrush(Colors.FromRgb(tab.Color)) { Opacity = 0.35 }; else item.ClearValue(Control.BackgroundProperty);
        ToolTipService.SetToolTip(item, tab.Session == null ? $"{tab.Left.Path}\n{tab.Right.Path}" : SessionUrl.Format(tab.Session.Data));
    }

    private async Task AddTabAsync(SessionTab tab)
    {
        Tabs.Add(tab);
        var item = new TabViewItem { Tag = tab };
        DressTab(item, tab);
        var menu = new MenuFlyout();
        menu.Opening += (_, _) =>
        {
            menu.Items.Clear();
            async void For(string id) { await SwitchAsync(tab); await RunAsync(id, ActivePanel); }
            foreach (var id in new[] { "CloseTab", "DuplicateTab", "RenameTab", "-", "Disconnect", "ReconnectSession", "SaveSession", "SessionInfo", "SessionUrl" })
            {
                if (id == "-") { menu.Items.Add(new MenuFlyoutSeparator()); continue; }
                var entry = new MenuFlyoutItem { Text = Tools.All[id].Text, IsEnabled = tab != Current || Tools.All[id].Enabled?.Invoke(ActivePanel) != false };
                entry.Click += (_, _) => For(id);
                menu.Items.Add(entry);
            }
            menu.Items.Insert(3, ColorMenu(() => tab));
        };
        item.ContextFlyout = menu;
        _switching = true;
        _tabs.TabItems.Add(item);
        _switching = false;
        await SwitchAsync(tab);
    }

    private async Task SwitchAsync(SessionTab tab)
    {
        if (tab == Current) return;
        Current = tab;
        _switching = true;
        _tabs.SelectedItem = _tabs.TabItems.OfType<TabViewItem>().First(i => i.Tag == tab);
        _switching = false;
        ArrangePanels();
        await Task.WhenAll(Left.UseAsync(tab.Left), Right.UseAsync(tab.Right));
        if (Current != tab) return;
        Activate(ActivePanel);
        UpdateTitle();
        ActivePanel.FocusList();
        _terminals.Follow();
        _terminals.Restore();
    }

    private void CycleTab(int step) { if (Tabs.Count > 1 && Current != null) _ = SwitchAsync(Tabs[(Tabs.IndexOf(Current) + step + Tabs.Count) % Tabs.Count]); }

    private static string StartFolder(string saved) => Directory.Exists(saved) ? saved : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) is var home && Directory.Exists(Path.Combine(home, "Documents")) ? Path.Combine(home, "Documents") : home;

    private async Task NewTabAsync(bool remote)
    {
        if (remote) { await ShowSiteManagerAsync(); return; }
        await OpenLocalTabAsync(Current?.Left.Path ?? "", Current is { Session: null } ? Current.Right.Path : Settings.RightLocalPanel.LastDirectory);
    }

    public Task OpenLocalTabAsync(string left, string right) => AddTabAsync(new SessionTab(null, new PanelState(null, StartFolder(left.Length > 0 ? left : Settings.LeftPanel.LastDirectory)), new PanelState(null, StartFolder(right))));

    public async Task ShowSiteManagerAsync()
    {
        var manager = new SiteManager(this);
        if (!await manager.ShowAsync()) return;
        foreach (var session in manager.Chosen) await OpenSessionAsync(session);
    }

    private async Task CloseTabAsync(SessionTab tab)
    {
        if (tab.Session is { IsConnected: true } session)
        {
            var pending = Queue.Items.Count(i => i.Session == session && !i.IsFinished);
            if (pending > 0 && !await Messages.ConfirmAsync(this, L.F($"{pending} background transfer(s) of this session have not finished. Cancel them and close it?"))) return;
            if (pending == 0 && Settings.ConfirmClosingSession)
            {
                var (button, never) = await Messages.AskAsync(this, "Confirm", L.F($"Terminate session '{tab.Title}'?"), ["OK", "Cancel"], checkbox: "Never ask again");
                if (button != 0) return;
                if (never) { Settings.ConfirmClosingSession = false; App.Config.SaveSettings(); }
            }
        }
        var index = Tabs.IndexOf(tab);
        Tabs.Remove(tab);
        _switching = true;
        _tabs.TabItems.Remove(_tabs.TabItems.OfType<TabViewItem>().First(i => i.Tag == tab));
        _switching = false;
        _terminals.CloseFor(tab);
        if (tab.Session != null)
        {
            _connectedAt.Remove(tab.Session);
            await Queue.ReleaseAsync(tab.Session);
            await tab.Session.DisposeAsync();
        }
        if (Tabs.Count == 0)
        {
            Current = null;
            if (!Settings.KeepOpenWhenLastTabCloses) { await RunAsync("Quit", ActivePanel); return; }
            await OpenLocalTabAsync(tab.Left.Path, tab.Session == null ? tab.Right.Path : "");
        }
        else if (tab == Current) await SwitchAsync(Tabs[Math.Min(index, Tabs.Count - 1)]);
    }

    private async Task DuplicateTabAsync()
    {
        var data = Current!.Snapshot();
        if (Current.Session == null) await OpenLocalTabAsync(Current.Left.Path, Current.Right.Path); else await OpenSessionAsync(data);
    }

    // ---- Connecting ----

    public async Task<bool> OpenSessionAsync(SessionData data)
    {
        if (data.IsLocal) { await OpenLocalTabAsync(data.LocalDirectory, data.OtherLocalDirectory); return true; }
        var session = new Session(data, App.Config, new UiInteraction(this));
        if (_logPath != null) session.Log.OpenFile(Session.ExpandLogPath(_logPath, data), append: Tabs.Count > 0);
        if (!await ConnectAsync(session)) { await session.DisposeAsync(); return false; }
        var remote = data.RemoteDirectory.Length > 0 ? session.ResolvePath(data.RemoteDirectory, session.HomeDirectory) : session.HomeDirectory;
        if (remote != session.HomeDirectory)
        {
            // A start folder that has gone must not cost the session.
            try { await session.ListAsync(remote, false); }
            catch (IOException e) { SetStatus($"{remote}: {e.Message}"); remote = session.HomeDirectory; }
        }
        var local = data.LocalDirectory.Length > 0 && Directory.Exists(data.LocalDirectory) ? data.LocalDirectory : Current?.Left.Path ?? StartFolder(Settings.LeftPanel.LastDirectory);
        Activate(Right); // first, so that loading gives it the focus
        await AddTabAsync(new SessionTab(session, new PanelState(null, local), new PanelState(session, RemotePath.TrimEnd(remote))));
        Activate(Right);
        Right.FocusList();
        return true;
    }

    /// <summary>Connects while a window shows the log and can cancel.</summary>
    private async Task<bool> ConnectAsync(Session session)
    {
        while (true)
        {
            using var cancel = new CancellationTokenSource();
            var window = new ConnectWindow(this, session, cancel);
            Exception? error = null;
            window.Open();
            try { await Task.Run(() => session.ConnectAsync(cancel.Token)); }
            catch (Exception e) when (e is IOException or OperationCanceledException or UnauthorizedAccessException or InvalidOperationException) { error = e; }
            window.Finish(true);
            if (error == null) { _connectedAt[session] = DateTime.UtcNow; return true; }
            if (error is OperationCanceledException) return false;
            var log = string.Join('\n', session.Log.Lines.TakeLast(40));
            if ((await Messages.AskAsync(this, "Connection failed", error.Message, ["Reconnect", "Close"], Microsoft.UI.Xaml.Controls.InfoBarSeverity.Error, details: log)).Button != 0) return false;
        }
    }

    /// <summary>For a terminal, which can outlive the connection of its session.</summary>
    public async Task<bool> EnsureConnectedAsync(Session session)
    {
        if (session.IsConnected) return true;
        var connected = await ConnectAsync(session);
        UpdateTitle();
        Tools.Update();
        return connected;
    }

    private async Task ReconnectAsync(Session session) { if (!session.IsConnected) await ConnectAsync(session); UpdateTitle(); }

    private async Task DisconnectAsync()
    {
        var tab = Current!;
        await Queue.ReleaseAsync(tab.Session!);
        await tab.Session!.FileSystem.DisposeAsync();
        _connectedAt.Remove(tab.Session);
        await Right.UseAsync(tab.Right);
        UpdateTitle();
    }

    /// <summary>Runs a remote call, and offers to restore the session when it broke meanwhile.</summary>
    public async Task<T> WithReconnectAsync<T>(Session session, Func<CancellationToken, Task<T>> action)
    {
        while (true)
        {
            try { return await Task.Run(() => action(CancellationToken.None)); }
            catch (ConnectionLostException e)
            {
                if (Settings.AutoReconnect && await TryQuietReconnectAsync(session)) continue;
                if ((await Messages.AskAsync(this, "Connection lost", L.F($"The connection to {session.Data.DisplayName} was lost.\n{e.Message}"), ["Reconnect", "Close"], Microsoft.UI.Xaml.Controls.InfoBarSeverity.Error)).Button != 0) throw new OperationCanceledException("The session is disconnected.", e);
                if (!await ConnectAsync(session)) throw new OperationCanceledException("The session is disconnected.", e);
            }
        }
    }

    private static async Task<bool> TryQuietReconnectAsync(Session session)
    {
        try { await Task.Run(() => session.ConnectAsync()); return true; }
        catch (Exception e) when (e is IOException or OperationCanceledException or UnauthorizedAccessException) { return false; }
    }

    /// <summary>With "Synchronize Browsing" on, repeats a folder change in the other panel.</summary>
    public async Task FollowAsync(FilePanel panel, string previous)
    {
        if (Current is not { SynchronizeBrowsing: true }) return;
        var other = panel.Other;
        string? relative = null;
        if (panel.Fs.GetParent(panel.Path) == previous) relative = panel.Fs.GetName(panel.Path);
        var target = relative != null ? other.Fs.Combine(other.Path, relative)
            : panel.Fs.GetParent(previous) == panel.Path && panel.Fs.GetName(previous) == other.Fs.GetName(other.Path) ? other.Fs.GetParent(other.Path) : null;
        if (target == null) { Current.SynchronizeBrowsing = false; SetStatus("Synchronized browsing was switched off, because the other panel has no matching directory."); return; }
        if (await other.Fs.StatAsync(target) == null)
        {
            var (button, _) = await Messages.AskAsync(this, "Synchronize browsing", L.F($"Directory '{target}' does not exist in the other panel. Create it?"), ["Create", "Stop synchronizing", "Cancel"]);
            if (button == 1) Current.SynchronizeBrowsing = false;
            if (button != 0) return;
            await other.Fs.CreateDirectoryAsync(target);
            Current.Session?.Invalidate(other.Path);
        }
        await other.NavigateAsync(target, follow: false);
    }

    // ---- Sites and workspaces ----

    private async Task SaveSessionAsync()
    {
        var data = Current!.Snapshot();
        var dialog = new DialogWindow(this, "Save session as site") { Size = (460, 0) }.WithButtons("Save");
        var savePassword = false;
        var name = data.Name.Length > 0 ? data.Name : data.DisplayName;
        var form = new Form().Text("Site name:", () => name, v => name = v.Trim().Trim('/'), out var box, "folder/name").Toggle("Save password (not recommended)", () => savePassword, v => savePassword = v);
        dialog.Body = form.View;
        dialog.FocusFirst = box;
        dialog.Validate = () => box.Text.Trim().Trim('/').Length == 0 ? "Enter a name for the site." : form.Commit();
        if (!await dialog.ShowAsync()) return;
        if (App.Config.FindSite(name) != null && !await Messages.ConfirmAsync(this, L.F($"Site '{name}' already exists. Overwrite it?"))) return;
        data.Name = name;
        if (!savePassword) data.Password = ""; else if (data.Password.Length == 0) data.Password = Current.Session!.Context.AcceptedPassword ?? "";
        App.Config.SaveSite(data);
    }

    private void StoreWorkspace(string name, bool passwords)
    {
        var workspace = new Workspace { Name = name, ActiveIndex = Math.Max(0, Current == null ? 0 : Tabs.IndexOf(Current)), Sessions = [.. Tabs.Select(t => t.Snapshot())] };
        if (!passwords) foreach (var s in workspace.Sessions) if (App.Config.FindSite(s.Name) == null) s.Password = "";
        Settings.Workspaces.RemoveAll(w => w.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        Settings.Workspaces.Add(workspace);
        App.Config.SaveSettings();
        BuildMenu();
    }

    private async Task<bool> SaveWorkspaceAsync()
    {
        var (name, passwords, auto) = ("My Workspace", Settings.WorkspaceSavePasswords, Settings.AutoSaveWorkspace);
        var dialog = new DialogWindow(this, "Save workspace") { Size = (460, 0) }.WithButtons("Save");
        var form = new Form().Text("Workspace name:", () => name, v => name = v.Trim(), out var box).Toggle("Save passwords (not recommended)", () => passwords, v => passwords = v).Toggle("Save the workspace on exit and reopen it on start", () => auto, v => auto = v);
        dialog.Body = form.View;
        dialog.FocusFirst = box;
        dialog.Validate = () => box.Text.Trim().Length == 0 ? "Enter a name." : form.Commit();
        if (!await dialog.ShowAsync()) return false;
        (Settings.WorkspaceSavePasswords, Settings.AutoSaveWorkspace) = (passwords, auto);
        StoreWorkspace(name, passwords);
        return true;
    }

    public async Task OpenWorkspaceAsync(Workspace workspace)
    {
        var first = Tabs.Count;
        foreach (var s in workspace.Sessions) await OpenSessionAsync(s.Clone());
        if (first + workspace.ActiveIndex < Tabs.Count) await SwitchAsync(Tabs[first + workspace.ActiveIndex]);
    }

    // ---- Server tools ----

    private async Task ChangePasswordAsync()
    {
        var session = Current!.Session!;
        var answers = await Messages.PromptAsync(this, "Change password", L.F($"New password for {session.Data.UserName}@{session.Data.HostName}"), [new("Current password:", false), new("New password:", false), new("Confirm new password:", false)]);
        if (answers == null) return;
        if (answers[1].Length == 0 || answers[1] != answers[2]) throw new FormatException("The new password is empty, or the two entries differ.");
        // The passwords go through standard input of passwd, so they never appear in the server's process list.
        var result = await Task.Run(() => session.FileSystem.ExecuteAsync($"passwd <<'SSFTP_END'\n{answers[0]}\n{answers[1]}\n{answers[1]}\nSSFTP_END", null));
        if (result.ExitCode != 0) throw new FileSystemException(L.F($"The server refused to change the password. {result.Error}{result.Output}").Trim());
        session.Context.AcceptedPassword = answers[1];
        if (App.Config.FindSite(session.Data.Name) is { Password.Length: > 0 } site && await Messages.ConfirmAsync(this, L.F($"The password was changed. Update it in site '{site.Name}' too?"))) { site.Password = answers[1]; App.Config.SaveSites(); }
        else await Messages.InfoAsync(this, "The password was changed.");
    }

    private async Task InstallKeyAsync()
    {
        var session = Current!.Session!;
        var file = await Pick.FileAsync(this, ".pub", ".ppk", ".pem", ".key");
        if (file == null) return;
        var line = await Task.Run(() => PublicKeyReader.ReadAuthorizedKeyLine(file));
        if (!await Messages.ConfirmAsync(this, L.F($"Add this public key to ~/.ssh/authorized_keys on {session.Data.HostName}?\n\n{line}"), "Install", "Cancel")) return;
        var added = await Task.Run(() => SiteTools.InstallPublicKeyAsync(session.FileSystem, line));
        await Messages.InfoAsync(this, added ? "The public key was installed. Sessions with its private key can now log in." : "The key was already installed.");
    }

    public async Task ShowPreferencesAsync(string? page, Microsoft.UI.Xaml.Window? owner = null)
    {
        var window = new PreferencesWindow(this, owner ?? this, page);
        if (!await window.ShowAsync()) return;
        App.Config.SaveSettings();
        ApplySettings();
        BuildMenu();
        await Left.RefreshAsync(quiet: true);
        if (Right.IsLocal || Current?.Session?.IsConnected == true) await Right.RefreshAsync(quiet: true);
    }

    /// <summary>What to do when a long operation or the queue has finished.</summary>
    public async Task FinishAsync(OnceDone action)
    {
        switch (action)
        {
            case OnceDone.Disconnect when Current?.Session is { IsConnected: true }: await DisconnectAsync(); break;
            case OnceDone.Sleep: Native.SetSuspendState(false, false, false); break;
            case OnceDone.ShutDown:
            {
                // Leave a chance to stop it.
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(Launch.SystemFile("shutdown.exe"), "/s /t 60") { CreateNoWindow = true })?.Dispose();
                if ((await Messages.AskAsync(this, "Shutting down", "All transfers are finished. The computer shuts down in one minute.", ["Cancel shutdown", "Continue"])).Button == 0)
                    System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(Launch.SystemFile("shutdown.exe"), "/a") { CreateNoWindow = true })?.Dispose();
                break;
            }
        }
    }
}

public sealed partial class MainWindow
{
    public async Task OnQueueItemFinishedAsync(Core.Transfer.QueueItem item)
    {
        if (item.State is Core.Transfer.QueueState.Failed) Notify("Background transfer failed", item.Error ?? item.Description);
        if (item.Upload) item.Session.Invalidate(item.TargetDirectory);
        else if (item.Move) item.Session.Invalidate(item.SourceDirectory);
        if (Current?.Session == item.Session && !IsBusy) await RefreshPanelsAsync();
    }

    public async Task OnQueueEmptyAsync()
    {
        Notify("Transfer queue finished", "All background transfers are done.");
        var action = _onceQueueEmpty;
        _onceQueueEmpty = OnceDone.Idle;
        await GuardAsync(() => FinishAsync(action));
    }
}
