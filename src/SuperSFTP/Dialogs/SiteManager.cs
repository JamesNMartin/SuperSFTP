using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SuperSFTP.Core;
using SuperSFTP.Core.Config;
using SuperSFTP.Main;
using SuperSFTP.Ui;

namespace SuperSFTP.Dialogs;

/// <summary>The login window: stored sites on the left, the session's settings on the right.</summary>
public sealed partial class SiteManager : DialogWindow
{
    private sealed class Entry(string text, string path, SessionData? site, Workspace? workspace, string kind) : ITreeEntry
    {
        public string Path => path;
        public SessionData? Site => site;
        public Workspace? Workspace => workspace;
        public string Kind => kind;
        public string Text => text;
        public string Glyph => kind switch { "new" => "\uE710", "folder" => "\uE8B7", "workspace" => "\uE737", _ => "\uE968" };
        public int Color => site?.Color ?? 0;
        public override string ToString() => text;
    }

    private readonly MainWindow _main;
    private readonly TreeView _tree = new() { SelectionMode = TreeViewSelectionMode.Single, CanDragItems = false, AllowDrop = false, ItemTemplate = (DataTemplate)Application.Current.Resources["TreeTemplate"] };
    private readonly TextBox _search = new() { PlaceholderText = L.T("Search sites"), IsSpellCheckEnabled = false };
    private readonly ContentControl _editor = new() { HorizontalContentAlignment = HorizontalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Stretch };
    private readonly Button _login;
    private SessionData _data = new();
    private string? _editing;       // stored name of the site shown
    private bool _editable = true;  // stored sites are read-only until "Edit"
    private bool _dirty, _filling;
    private Form _form = new();

    /// <summary>The sessions to open.</summary>
    public List<SessionData> Chosen { get; } = [];

    public SiteManager(MainWindow main) : base(main, "Login")
    {
        HelpTopic = "sites";
        _main = main;
        Size = (860, 580);
        Resizable = true;
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(_tree, L.T("Sites"));
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(_search, L.T("Search sites"));
        var left = new Grid { RowSpacing = 8 };
        left.RowDefinitions.Add(new() { Height = GridLength.Auto });
        left.RowDefinitions.Add(new() { Height = new GridLength(1, GridUnitType.Star) });
        left.Children.Add(_search);
        var frame = new Border { Child = _tree, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(8), Padding = new Thickness(0, 4, 0, 4) }.SetBrush("CardBackgroundFillColorDefaultBrush").SetBrush("CardStrokeColorDefaultBrush", border: true);
        Grid.SetRow(frame, 1);
        left.Children.Add(frame);
        var body = new Grid { ColumnSpacing = 16 };
        body.ColumnDefinitions.Add(new() { Width = new GridLength(4, GridUnitType.Star) });
        body.ColumnDefinitions.Add(new() { Width = new GridLength(6, GridUnitType.Star) });
        body.Children.Add(left);
        var card = new Border { Child = _editor, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(8), Padding = new Thickness(20, 16, 8, 16) }.SetBrush("CardBackgroundFillColorDefaultBrush").SetBrush("CardStrokeColorDefaultBrush", border: true);
        Grid.SetColumn(card, 1);
        body.Children.Add(card);
        Body = body;

        _search.TextChanged += (_, _) => Fill();
        _tree.SelectionChanged += async (_, _) => { if (!_filling) await main.GuardAsync(ShowSelectedAsync); };
        _tree.DoubleTapped += (_, _) => { if (Selected is { Kind: "site" or "workspace" }) Login(); };
        _tree.KeyDown += (_, e) => { if (e.Key == Windows.System.VirtualKey.Delete) { e.Handled = true; _ = main.GuardAsync(DeleteAsync); } };

        MenuFlyout tools = new(), manage = new();
        void Item(MenuFlyout menu, string text, Func<Task> action, string glyph) { var i = new MenuFlyoutItem { Text = L.T(text), Icon = CommandTools.Icon(glyph) }; i.Click += async (_, _) => await main.GuardAsync(action); menu.Items.Add(i); }
        Item(tools, "Import Sites…", async () => { if (await ImportDialog.ShowAsync(this)) Fill(); }, "\uE896");
        Item(tools, "Import Configuration…", async () =>
        {
            if (await Pick.FileAsync(this, ".json") is not { } f || !await Messages.ConfirmAsync(this, "Replace all sites and settings with those from the backup?")) return;
            App.Config.Import(f);
            main.ApplySettings();
            Fill();
        }, "\uE8B5");
        Item(tools, "Export/Backup Configuration…", async () => { if (await Pick.SaveAsync(this, "SuperSFTP", ".json") is { } f) { App.Config.Export(f, true); await Messages.InfoAsync(this, "The configuration was saved. Stored passwords in it can be decrypted only by your Windows account, or with your master password."); } }, "\uE74E");
        Item(tools, "Clean up…", () => CleanupDialog.ShowAsync(this, main), "\uE894");
        tools.Items.Add(new MenuFlyoutSeparator());
        Item(tools, "Preferences…", () => main.ShowPreferencesAsync(null, this), "\uE713");
        Item(manage, "New Site", () => { New(""); return Task.CompletedTask; }, "\uE710");
        Item(manage, "New Folder…", NewFolderAsync, "\uE8F4");
        Item(manage, "Clone to New Site", () => { if (Selected?.Site is { } s) { _data = s.Clone(); _data.Name = ""; _editing = null; _editable = true; BuildEditor(); } return Task.CompletedTask; }, "\uE8C8");
        Item(manage, "Edit", () => { _editable = true; BuildEditor(); return Task.CompletedTask; }, "\uE70F");
        Item(manage, "Rename…", RenameAsync, "\uE8AC");
        Item(manage, "Delete", DeleteAsync, "\uE74D");
        manage.Items.Add(new MenuFlyoutSeparator());
        Item(manage, "Set Defaults", async () =>
        {
            if (_form.Commit() is { } p) { await Messages.ErrorAsync(this, p); return; }
            if (!await Messages.ConfirmAsync(this, "Use the settings shown as defaults for new sites?")) return;
            App.Config.Settings.DefaultSession = _data.Clone();
            App.Config.Settings.DefaultSession.Name = "";
            App.Config.SaveSettings();
        }, "\uE734");
        Item(manage, "Reset Defaults", () => { App.Config.Settings.DefaultSession = null; App.Config.SaveSettings(); return Task.CompletedTask; }, "\uE777");
        Item(manage, "Generate URL/Code…", async () => { if (_form.Commit() is { } p) { await Messages.ErrorAsync(this, p); return; } var data = _data.Clone(); await new GenerateUrlDialog(main, data, new Session(data, App.Config, new UiInteraction(this)), null).ShowAsync(); }, "\uE943");
        AddMenu("Tools", tools);
        AddMenu("Manage", manage);
        _login = AddButton("Login", Login, isDefault: true);
        AddButton("Close", () => Finish(false));
        Validate = () => { Login(); return null; };
        Fill();
        New("");
        FocusFirst = _search;
        Root.Loaded += (_, _) => { if (App.Config.Sites.Count == 0) _host?.Focus(FocusState.Programmatic); };
    }

    // Enter and double-click arrive here through Accept as well, so closing is allowed only with a choice or a cancel.
    protected override bool CanClose(bool accepted) => !accepted || Chosen.Count > 0;

    private TextBox? _host;
    private Entry? Selected => (_tree.SelectedNode?.Content) as Entry;

    // ---- Tree ----

    private void Fill(string? select = null)
    {
        _filling = true;
        var open = Nodes(_tree.RootNodes).Where(n => n.IsExpanded).Select(n => ((Entry)n.Content).Path).ToHashSet();
        _tree.RootNodes.Clear();
        _tree.RootNodes.Add(new() { Content = new Entry(L.T("New site"), "", null, null, "new") });
        var filter = _search.Text.Trim();
        TreeViewNode? selected = null;
        void Add(IList<TreeViewNode> into, string folder)
        {
            var prefix = folder.Length == 0 ? "" : folder + "/";
            var inside = App.Config.Sites.Where(s => s.Name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && (filter.Length == 0 || s.Name.Contains(filter, StringComparison.CurrentCultureIgnoreCase) || s.HostName.Contains(filter, StringComparison.OrdinalIgnoreCase))).ToList();
            foreach (var name in inside.Select(s => s.Name[prefix.Length..]).Concat(filter.Length > 0 ? [] : _emptyFolders.Where(f => f.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && f.Length > prefix.Length).Select(f => f[prefix.Length..] + "/")).Where(n => n.Contains('/')).Select(n => n[..n.IndexOf('/')]).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                var node = new TreeViewNode { Content = new Entry(name, prefix + name, null, null, "folder"), IsExpanded = filter.Length > 0 || open.Contains(prefix + name) || select?.StartsWith(prefix + name + "/", StringComparison.OrdinalIgnoreCase) == true };
                Add(node.Children, prefix + name);
                into.Add(node);
            }
            foreach (var s in inside.Where(s => !s.Name[prefix.Length..].Contains('/')))
            {
                var node = new TreeViewNode { Content = new Entry(s.SiteName, s.Name, s, null, "site") };
                if (s.Name == select) selected = node;
                into.Add(node);
            }
        }
        Add(_tree.RootNodes, "");
        foreach (var w in App.Config.Settings.Workspaces.Where(w => filter.Length == 0 || w.Name.Contains(filter, StringComparison.CurrentCultureIgnoreCase)))
            _tree.RootNodes.Add(new() { Content = new Entry(L.F($"{w.Name} (workspace)"), w.Name, null, w, "workspace") });
        _tree.SelectedNode = selected ?? (select == null && filter.Length == 0 ? _tree.RootNodes[0] : null);
        _filling = false;
    }
    private readonly List<string> _emptyFolders = [];

    private static IEnumerable<TreeViewNode> Nodes(IEnumerable<TreeViewNode> nodes) => nodes.SelectMany(n => Nodes(n.Children).Prepend(n));

    private async Task ShowSelectedAsync()
    {
        if (Selected is not { } entry) return;
        if (_dirty && _editing != null && await Messages.ConfirmAsync(this, L.F($"Save changes to site '{_editing}'?"), "Save", "Discard")) await SaveAsync(false);
        _dirty = false;
        if (entry.Kind == "new") New("");
        else if (entry.Site is { } site) { _data = site.Clone(); _editing = site.Name; _editable = false; BuildEditor(); }
        else
        {
            _login.IsEnabled = true;
            _editing = null;
            var count = entry.Workspace?.Sessions.Count ?? App.Config.Sites.Count(s => s.Name.StartsWith(entry.Path + "/", StringComparison.OrdinalIgnoreCase));
            _editor.Content = new TextBlock { TextWrapping = TextWrapping.Wrap, Text = entry.Workspace != null ? L.F($"Workspace '{entry.Path}' has {count} tab(s).\n\nLogin opens all of them:\n{string.Join('\n', entry.Workspace.Sessions.Select(s => "• " + (s.IsLocal ? $"{s.LocalDirectory} – {s.OtherLocalDirectory}" : s.DisplayName)))}") : L.F($"Folder '{entry.Path}' has {count} site(s).\n\nLogin opens all of them.") };
        }
    }

    private void New(string folder)
    {
        _data = App.Config.Settings.DefaultSession?.Clone() ?? new();
        _data.Name = folder;
        _editing = null;
        _editable = true;
        _dirty = false;
        BuildEditor();
    }

    // ---- Settings ----

    private static readonly (FileProtocol, string)[] Protocols = [(FileProtocol.Sftp, "SFTP"), (FileProtocol.Scp, "SCP"), (FileProtocol.Ftp, "FTP"), (FileProtocol.WebDav, "WebDAV"), (FileProtocol.S3, "Amazon S3")];

    private void BuildEditor()
    {
        var d = _data;
        if (d.FSProtocol == FileProtocol.SftpOnly) d.FSProtocol = FileProtocol.Sftp;
        var (s3, ssh) = (d.FSProtocol == FileProtocol.S3, d.IsSsh);
        var form = _form = new Form();
        ComboBox protocol = null!, encryption = null!;
        NumberBox port = null!;
        TextBox host = null!, user = null!;
        (TlsMode, string)[] modes = d.FSProtocol == FileProtocol.Ftp ? [(TlsMode.None, "No encryption"), (TlsMode.Implicit, "TLS/SSL Implicit encryption"), (TlsMode.ExplicitTls, "TLS/SSL Explicit encryption")] : [(TlsMode.None, "No encryption"), (TlsMode.Implicit, "TLS/SSL encryption")];
        form.Group(_editing == null ? "Session" : L.F($"Session – {_editing}"), f =>
        {
            void Kind(Form g) => g.Choice("File protocol:", Protocols, () => d.FSProtocol, v => d.FSProtocol = v, out protocol);
            if (ssh) Kind(f);
            else f.Row(g => { Kind(g); g.Choice("Encryption:", modes, () => d.Ftps == TlsMode.ExplicitSsl ? TlsMode.ExplicitTls : d.FSProtocol != FileProtocol.Ftp && d.Ftps != TlsMode.None ? TlsMode.Implicit : d.Ftps, v => d.Ftps = v, out encryption); }, 1, 1);
            f.Row(g => g.Text("Host name:", () => d.HostName, v => d.HostName = v.Trim(), out host).Number("Port number:", () => d.PortNumber, v => d.PortNumber = (int)v, 1, 65535, out port), 7, 4);
            f.Row(g => g.Text(s3 ? "Access key ID:" : "User name:", () => d.UserName, v => d.UserName = v.Trim(), out user).Secret(s3 ? "Secret access key:" : "Password:", () => d.Password, v => d.Password = v), 1, 1);
        });
        if (d.FSProtocol == FileProtocol.Ftp)
        {
            var anonymous = new CheckBox { Content = L.T("Anonymous login"), IsChecked = d.UserName.Equals("anonymous", StringComparison.OrdinalIgnoreCase) };
            anonymous.Checked += (_, _) => user.Text = "anonymous";
            anonymous.Unchecked += (_, _) => { if (user.Text == "anonymous") user.Text = ""; };
            form.Add(anonymous);
        }
        if (s3) form.Toggle("Credentials from the AWS CLI configuration or environment", () => d.S3CredentialsEnv, v => d.S3CredentialsEnv = v);
        _host = host;
        foreach (var c in new Control[] { protocol, port, host, user }) c.IsEnabled = _editable;
        if (encryption != null) encryption.IsEnabled = _editable;

        // Changing the protocol keeps what was typed and moves a standard port along.
        void Switch(Action change)
        {
            var before = d.DefaultPort;
            form.Commit();
            change();
            if (d.IsSsh) d.Ftps = TlsMode.None;
            if (d.PortNumber == before) d.PortNumber = d.DefaultPort;
            _dirty = true;
            BuildEditor();
        }
        protocol.SelectionChanged += (_, _) => { if (Protocols[protocol.SelectedIndex].Item1 is var p && p != d.FSProtocol) Switch(() => { d.PortNumber = d.PortNumber == d.DefaultPort ? 0 : d.PortNumber; d.FSProtocol = p; d.Ftps = p == FileProtocol.S3 ? TlsMode.Implicit : TlsMode.None; if (p == FileProtocol.S3 && d.HostName.Length == 0) d.HostName = "s3.amazonaws.com"; if (d.PortNumber == 0) d.PortNumber = d.DefaultPort; }); };
        if (encryption != null) encryption.SelectionChanged += (_, _) => { if (modes[encryption.SelectedIndex].Item1 is var m && m != d.Ftps) Switch(() => { var standard = d.PortNumber == d.DefaultPort; d.Ftps = m; if (standard) d.PortNumber = d.DefaultPort; }); };
        // A pasted URL fills in everything.
        host.TextChanged += (_, _) =>
        {
            if (!host.Text.Contains("://")) return;
            try { var parsed = SessionUrl.Parse(host.Text).Session; if (parsed.HostName.Length == 0) return; parsed.Name = d.Name; if (parsed.Password.Length == 0) parsed.Password = d.Password; _data = parsed; _dirty = true; BuildEditor(); }
            catch (FormatException) { }
        };
        form.Changed += () => { _dirty = true; _login.IsEnabled = host.Text.Trim().Length > 0; };

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Margin = new Thickness(0, 12, 0, 0) };
        void Tool(string text, Func<Task> action) { var b = new Button { Content = L.T(text) }; b.Click += async (_, _) => await _main.GuardAsync(action); buttons.Children.Add(b); }
        if (_editable) Tool("Save…", () => SaveAsync(true)); else Tool("Edit", () => { _editable = true; BuildEditor(); return Task.CompletedTask; });
        Tool("Advanced…", async () =>
        {
            if (form.Commit() is { } p) { await Messages.ErrorAsync(this, p); return; }
            var copy = d.Clone();
            if (!await new SiteAdvanced(this, copy).ShowAsync()) return;
            _data = copy;
            _dirty = _editable = true;
            BuildEditor();
        });
        form.Add(buttons);
        if (d.Note.Length > 0) form.Note(d.Note);
        _editor.Content = form.Scroll();
        _login.IsEnabled = d.HostName.Length > 0;
    }

    private async Task SaveAsync(bool ask)
    {
        if (_form.Commit() is { } problem) { await Messages.ErrorAsync(this, problem); return; }
        if (_data.HostName.Length == 0) { await Messages.ErrorAsync(this, "Enter a host name."); return; }
        var (name, keep) = (_editing ?? (Selected is { Kind: "folder" } f ? f.Path + "/" : "") + _data.DisplayName, _data.Password.Length == 0 || (_editing != null && App.Config.FindSite(_editing)?.Password.Length > 0));
        if (ask)
        {
            var dialog = new DialogWindow(this, "Save session as site") { Size = (460, 0) }.WithButtons("Save");
            var form = new Form().Text("Site name:", () => name, v => name = v.Trim().Trim('/'), out var box, "folder/name");
            if (_data.Password.Length > 0) form.Toggle("Save password (not recommended)", () => keep, v => keep = v);
            dialog.Body = form.View;
            dialog.FocusFirst = box;
            dialog.Validate = () => box.Text.Trim().Trim('/').Length == 0 ? "Enter a name for the site." : form.Commit();
            if (!await dialog.ShowAsync()) return;
        }
        if (!name.Equals(_editing, StringComparison.OrdinalIgnoreCase) && App.Config.FindSite(name) != null && !await Messages.ConfirmAsync(this, L.F($"Site '{name}' already exists. Overwrite it?"))) return;
        var data = _data.Clone();
        data.Name = name;
        if (!keep) data.Password = "";
        App.Config.SaveSite(data);
        _dirty = false;
        (_editing, _editable, _data.Name) = (name, false, name);
        _emptyFolders.RemoveAll(e => name.StartsWith(e + "/", StringComparison.OrdinalIgnoreCase));
        if (!ask) return;
        Fill(name);
        BuildEditor();
    }

    // ---- Managing ----

    private async Task NewFolderAsync()
    {
        if (await Messages.InputAsync(this, "New folder", "Folder name:", Selected is { Kind: "folder" } f ? f.Path + "/" : "") is not { } name) return;
        // Folders exist through the sites in them; an empty one is kept until the window closes.
        _emptyFolders.Add(name.Trim().Trim('/'));
        Fill();
    }

    private async Task RenameAsync()
    {
        if (Selected is not { Kind: "site" or "folder" or "workspace" } entry) return;
        if (await Messages.InputAsync(this, "Rename", "New name (use '/' for folders):", entry.Path) is not { } text) return;
        var name = text.Trim().Trim('/');
        if (name.Length == 0 || name == entry.Path) return;
        if (entry.Workspace != null) { entry.Workspace.Name = name; App.Config.SaveSettings(); Fill(); return; }
        if (entry.Site is { } site)
        {
            if (!name.Equals(site.Name, StringComparison.OrdinalIgnoreCase) && App.Config.FindSite(name) != null) { await Messages.ErrorAsync(this, L.F($"Site '{name}' already exists.")); return; }
            site.Name = name;
        }
        else
        {
            var moving = App.Config.Sites.Where(s => s.Name.StartsWith(entry.Path + "/", StringComparison.OrdinalIgnoreCase)).ToList();
            if (moving.Any(s => App.Config.FindSite(name + s.Name[entry.Path.Length..]) is { } other && !moving.Contains(other))) { await Messages.ErrorAsync(this, "The target folder already has a site with the same name."); return; }
            foreach (var s in moving) s.Name = name + s.Name[entry.Path.Length..];
        }
        App.Config.SaveSites();
        _dirty = false;
        Fill(entry.Site != null ? name : null);
        await ShowSelectedAsync();
    }

    private async Task DeleteAsync()
    {
        if (Selected is not { Kind: "site" or "folder" or "workspace" } entry) return;
        var inside = App.Config.Sites.Where(s => s == entry.Site || (entry.Kind == "folder" && s.Name.StartsWith(entry.Path + "/", StringComparison.OrdinalIgnoreCase))).ToList();
        if (!await Messages.ConfirmAsync(this, entry.Kind == "folder" ? L.F($"Delete folder '{entry.Path}' with {inside.Count} site(s)?") : entry.Kind == "site" ? L.F($"Delete site '{entry.Path}'?") : L.F($"Delete workspace '{entry.Path}'?"))) return;
        if (entry.Workspace != null) { App.Config.Settings.Workspaces.Remove(entry.Workspace); App.Config.SaveSettings(); }
        else { App.Config.Sites.RemoveAll(inside.Contains); _emptyFolders.RemoveAll(f => f == entry.Path); App.Config.SaveSites(); }
        _dirty = false;
        Fill();
        New("");
    }

    private void Login()
    {
        Chosen.Clear();
        if (_editing == null && Selected is { Workspace: { } w }) Chosen.AddRange(w.Sessions.Select(s => s.Clone()));
        else if (_editing == null && Selected is { Kind: "folder" } f && _editor.Content is TextBlock) Chosen.AddRange(App.Config.Sites.Where(s => s.Name.StartsWith(f.Path + "/", StringComparison.OrdinalIgnoreCase)).Select(s => s.Clone()));
        else
        {
            if (_form.Commit() is { } problem) { _ = Messages.ErrorAsync(this, problem); return; }
            if (!_data.CanConnect) { _host?.Focus(FocusState.Programmatic); return; }
            var data = _data.Clone();
            if (_editing == null) data.Name = "";
            Chosen.Add(data);
        }
        if (Chosen.Count > 0) Finish(true);
    }
}

/// <summary>Everything about a site that does not fit the login window.</summary>
public sealed partial class SiteAdvanced : DialogWindow
{
    public SiteAdvanced(Window owner, SessionData d) : base(owner, "Advanced site settings")
    {
        HelpTopic = "sites";
        Size = (1000, 720);
        BodyMargin = new Thickness(0);
        Resizable = true;
        var pages = new PagedForm();
        (AutoSwitch, string)[] auto = [(AutoSwitch.Auto, "Auto"), (AutoSwitch.On, "On"), (AutoSwitch.Off, "Off")];
        var (ftp, dav, s3) = (d.FSProtocol == FileProtocol.Ftp, d.FSProtocol == FileProtocol.WebDav, d.FSProtocol == FileProtocol.S3);

        pages.Add("Environment", "\uE713", f =>
        {
            f.Group("Server environment", g =>
            {
                g.Choice("End-of-line characters:", [(0, "LF"), (1, "CR/LF")], () => d.EOLType, v => d.EOLType = v);
                // The setting is stored as WinSCP's "not UTF-8", so on and off are swapped here.
                if (!s3 && !dav) g.Choice("UTF-8 encoding for file names:", [(AutoSwitch.Auto, "Auto"), (AutoSwitch.Off, "On"), (AutoSwitch.On, "Off")], () => d.Utf, v => d.Utf = v);
                g.Number("Time zone offset (hours):", () => d.TimeDifference, v => d.TimeDifference = v, -25, 25);
            });
            f.Text("Note:", () => d.Note, v => d.Note = v, multiline: true);
            f.Choice("Color:", [(0, "None"), (0xE5534B, "Red"), (0xF0883E, "Orange"), (0xE8B93C, "Yellow"), (0x5DBB46, "Green"), (0x2BB5C4, "Cyan"), (0x3FA9F5, "Blue"), (0x9D7CD8, "Violet")], () => d.Color, v => d.Color = v);
        });
        pages.Add("Directories", "\uE8B7", f => f
            .Text("Remote directory:", () => d.RemoteDirectory, v => d.RemoteDirectory = v.Trim())
            .PathBox("Local directory:", () => d.LocalDirectory, v => d.LocalDirectory = v, this, true)
            .Toggle("Synchronize browsing", () => d.SynchronizeBrowsing, v => d.SynchronizeBrowsing = v)
            .Toggle("Cache visited remote directories", () => d.CacheDirectories, v => d.CacheDirectories = v)
            .Toggle("Resolve symbolic links", () => d.ResolveSymlinks, v => d.ResolveSymlinks = v)
            .Toggle("Follow symbolic links to directories", () => d.FollowDirectorySymlinks, v => d.FollowDirectorySymlinks = v));
        pages.Add("Recycle bin", "\uE74D", f => f
            .Toggle("Preserve deleted remote files to recycle bin", () => d.DeleteToRecycleBin, v => d.DeleteToRecycleBin = v)
            .Toggle("Preserve overwritten remote files to recycle bin (SFTP)", () => d.OverwrittenToRecycleBin, v => d.OverwrittenToRecycleBin = v)
            .Text("Remote recycle bin:", () => d.RecycleBinPath, v => d.RecycleBinPath = v.Trim(), out _, "/home/user/.trash")
            .OnCommit(() => { if ((d.DeleteToRecycleBin || d.OverwrittenToRecycleBin) && d.RecycleBinPath.Length == 0) throw new FormatException("Enter the path of the remote recycle bin."); }));
        pages.Add("Encryption", "\uE8D7", f => f
            .Note("Encrypts file names and contents with AES-256 before they leave this computer. Without the key they cannot be read by anyone, you included. Keep a copy of it. WinSCP reads the same format.")
            .Text("Encryption key (64 hex digits):", () => d.EncryptKey, v => d.EncryptKey = v.Trim(), out var key)
            .Action("Generate key", () => key.Text = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32)))
            .Check(() => key.Text.Trim() is { Length: > 0 } k && !(k.Length == 64 && k.All(char.IsAsciiHexDigit)) ? "The encryption key must have 64 hexadecimal digits." : null));
        if (d.IsSsh) pages.Add("SFTP / Shell", "\uE756", f => f
            .Text("SFTP server:", () => d.SftpServer, v => d.SftpServer = v.Trim(), out _, "Default")
            .Toggle("Rename over existing files (posix-rename)", () => d.UsePosixRename, v => d.UsePosixRename = v)
            .Group("SCP", g => g
                .Text("Shell:", () => d.Shell, v => d.Shell = v.Trim(), out _, "Default")
                .Text("Listing command:", () => d.ListingCommand, v => d.ListingCommand = v.Trim())
                .Toggle("Clear aliases", () => d.ClearAliases, v => d.ClearAliases = v)
                .Toggle("Clear national variables", () => d.UnsetNationalVars, v => d.UnsetNationalVars = v)
                .Toggle("Ignore ls warnings", () => d.IgnoreLsWarnings, v => d.IgnoreLsWarnings = v)
                .Choice("Try to get full timestamps:", auto, () => d.SCPLsFullTime, v => d.SCPLsFullTime = v)));
        if (ftp) pages.Add("FTP", "\uE8AB", f => f
            .Toggle("Passive mode", () => d.FtpPasvMode, v => d.FtpPasvMode = v)
            .Choice("Force IP address for passive mode:", auto, () => d.FtpForcePasvIp2, v => d.FtpForcePasvIp2 = v)
            .Choice("Use MLSD for directory listing:", auto, () => d.FtpUseMlsd, v => d.FtpUseMlsd = v)
            .Choice("Support for listing hidden files:", auto, () => d.FtpListAll, v => d.FtpListAll = v)
            .Choice("Send host name (HOST):", auto, () => d.FtpHost, v => d.FtpHost = v)
            .Text("Account:", () => d.FtpAccount, v => d.FtpAccount = v)
            .Text("Post login commands:", () => d.PostLoginCommands, v => d.PostLoginCommands = v, multiline: true));
        if (s3) pages.Add("S3", "\uE753", f => f
            .Text("Default region:", () => d.S3DefaultRegion, v => d.S3DefaultRegion = v.Trim(), out _, "us-east-1")
            .Choice("URL style:", [(0, "Virtual host"), (1, "Path")], () => d.S3UrlStyle, v => d.S3UrlStyle = v)
            .Toggle("Requester pays", () => d.S3RequesterPays, v => d.S3RequesterPays = v)
            .Text("AWS CLI profile:", () => d.S3Profile, v => d.S3Profile = v.Trim())
            .Secret("Security token:", () => d.S3SessionToken, v => d.S3SessionToken = v)
            .Text("Role ARN:", () => d.S3RoleArn, v => d.S3RoleArn = v.Trim())
            .Text("Role session name:", () => d.S3RoleSessionName, v => d.S3RoleSessionName = v.Trim()));
        if (dav) pages.Add("WebDAV", "\uE774", f => f
            .Toggle("Tolerate non-encoded special characters in file names", () => d.WebDavLiberalEscaping, v => d.WebDavLiberalEscaping = v)
            .Toggle("Allow redirects to other hosts", () => d.WebDavCrossDomainRedirects, v => d.WebDavCrossDomainRedirects = v)
            .Note("Your user name and password are sent to the server that a redirect leads to."));
        pages.Add("Connection", "\uE839", f =>
        {
            f.Number("Server response timeout (seconds):", () => d.Timeout, v => d.Timeout = (int)v, 5, 6000);
            if (ftp) f.Choice("Keepalives:", [(0, "Off"), (2, "Executing dummy protocol commands")], () => d.FtpPingType == 0 ? 0 : 2, v => d.FtpPingType = v).Number("Seconds between keepalives:", () => d.FtpPingInterval, v => d.FtpPingInterval = (int)v, 1, 3600);
            else if (d.IsSsh) f.Choice("Keepalives:", [(PingKind.Off, "Off"), (PingKind.NullPacket, "Sending of null SSH packets"), (PingKind.DummyCommand, "Executing dummy protocol commands")], () => d.PingType, v => d.PingType = v).Number("Seconds between keepalives:", () => d.PingInterval, v => d.PingInterval = (int)v, 1, 3600);
            f.Choice("Internet protocol version:", [(IpFamily.Auto, "Auto"), (IpFamily.IPv4, "IPv4"), (IpFamily.IPv6, "IPv6")], () => d.AddressFamily, v => d.AddressFamily = v);
        });
        pages.Add("Proxy", "\uE705", f =>
        {
            f.Choice("Proxy type:", [(ProxyKind.None, "None"), (ProxyKind.Socks4, "SOCKS4"), (ProxyKind.Socks5, "SOCKS5"), (ProxyKind.Http, "HTTP"), (ProxyKind.Telnet, "Telnet"), (ProxyKind.Command, "Local command")], () => d.ProxyMethod, v => d.ProxyMethod = v, out var kind)
                .Text("Proxy host name:", () => d.ProxyHost, v => d.ProxyHost = v.Trim(), out var host)
                .Number("Port number:", () => d.ProxyPort, v => d.ProxyPort = (int)v, 1, 65535, out var port)
                .Text("User name:", () => d.ProxyUsername, v => d.ProxyUsername = v, out var user)
                .Secret("Password:", () => d.ProxyPassword, v => d.ProxyPassword = v, out var password)
                .Text("Telnet command:", () => d.ProxyTelnetCommand, v => d.ProxyTelnetCommand = v, out var telnet)
                .Text("Local proxy command:", () => d.ProxyLocalCommand, v => d.ProxyLocalCommand = v, out var command)
                .Toggle("Consider proxying local host connections", () => d.ProxyLocalhost, v => d.ProxyLocalhost = v)
                .When(() => kind.SelectedIndex is > 0 and < 5, host, port, user, password).When(() => kind.SelectedIndex == 4, telnet).When(() => kind.SelectedIndex == 5, command)
                .Check(() => kind.SelectedIndex is > 0 and < 5 && host.Text.Trim().Length == 0 ? "Enter the proxy host name." : null);
        });
        if (d.IsSsh)
        {
            pages.Add("Tunnel", "\uE71B", f => f
                .Toggle("Connect through SSH tunnel (jump host)", () => d.Tunnel, v => d.Tunnel = v, out var on)
                .Text("Host name:", () => d.TunnelHostName, v => d.TunnelHostName = v.Trim(), out var host)
                .Number("Port number:", () => d.TunnelPortNumber, v => d.TunnelPortNumber = (int)v, 1, 65535, out var port)
                .Text("User name:", () => d.TunnelUserName, v => d.TunnelUserName = v.Trim(), out var user)
                .Secret("Password:", () => d.TunnelPassword, v => d.TunnelPassword = v, out var password)
                .Number("Local tunnel port (0 = autoselect):", () => d.TunnelLocalPortNumber, v => d.TunnelLocalPortNumber = (int)v, 0, 65535, out var local)
                .PathBox("Private key file:", () => d.TunnelPublicKeyFile, v => d.TunnelPublicKeyFile = v, this, false, out var key, ".ppk", ".pem", ".key")
                .Secret("Key passphrase:", () => d.TunnelPassphrase, v => d.TunnelPassphrase = v, out var passphrase)
                .When(() => on.IsChecked == true, host, port, user, password, local, key, passphrase)
                .Check(() => on.IsChecked == true && host.Text.Trim().Length == 0 ? "Enter the host name of the tunnel." : null));
            pages.Add("SSH", "\uE72E", f => f
                .Toggle("Enable compression", () => d.Compression, v => d.Compression = v)
                .Text("Encryption ciphers, in order:", () => d.Cipher, v => d.Cipher = v.Trim())
                .Text("Key exchange algorithms, in order:", () => d.KEX, v => d.KEX = v.Trim(), out _, "Default")
                .Note("Names after WARN are used only when nothing better is offered."));
            pages.Add("Authentication", "\uE779", f =>
            {
                TextBox key = null!;
                f
                .Toggle("Attempt authentication using agent (Pageant or OpenSSH)", () => d.TryAgent, v => d.TryAgent = v)
                .Toggle("Attempt 'keyboard-interactive' authentication", () => d.AuthKI, v => d.AuthKI = v)
                .Toggle("Respond with a password to the first prompt", () => d.AuthKIPassword, v => d.AuthKIPassword = v)
                .Toggle("Allow agent forwarding", () => d.AgentFwd, v => d.AgentFwd = v)
                .Toggle("Attempt Kerberos (GSSAPI) authentication", () => d.AuthGSSAPI, v => d.AuthGSSAPI = v, out var kerberos)
                .Toggle("Allow Kerberos credential delegation", () => d.GSSAPIFwdTGT, v => d.GSSAPIFwdTGT = v, out var delegation)
                .When(() => kerberos.IsChecked == true, delegation)
                .PathBox("Private key file:", () => d.PublicKeyFile, v => d.PublicKeyFile = v, this, false, out key, ".ppk", ".pem", ".key")
                .Action("Generate or convert a key…", async () => { var dialog = new KeyDialog(this, key.Text.Trim()); if (await dialog.ShowAsync()) key.Text = dialog.File; })
                .Secret("Key passphrase:", () => d.Passphrase, v => d.Passphrase = v)
                .PathBox("Certificate to use with the key:", () => d.DetachedCertificate, v => d.DetachedCertificate = v, this, false, ".pub")
                .Text("Accepted host keys:", () => d.SshHostKey, v => d.SshHostKey = v.Trim(), "One fingerprint per line. Empty asks at the first connection.", true);
            });
            (Workaround, string)[] states = [(Workaround.Auto, "Auto"), (Workaround.Off, "Off"), (Workaround.On, "On")];
            pages.Add("Compatibility", "\uE90F", f => f
                .Note("For servers that fail to connect. Leave these on Auto unless something does not work.")
                .Choice("Only knows the early form of group exchange:", states, () => d.BugOldGex2, v => d.BugOldGex2 = v)
                .Choice("Cannot read long lists of algorithms:", states, () => d.BugFilterKexinit, v => d.BugFilterKexinit = v)
                .Choice("Drops what it receives before its greeting:", states, () => d.BugDropStart, v => d.BugDropStart = v)
                .Choice("Chokes on ignore messages:", states, () => d.BugIgnore2, v => d.BugIgnore2 = v)
                .Note("For old servers, it can also help to put 3des before WARN in the list of ciphers, on the page SSH."));
        }
        else pages.Add("TLS/SSL", "\uEB95", f => f
            .Choice("Minimum version:", [(10, "TLS 1.0"), (11, "TLS 1.1"), (12, "TLS 1.2"), (13, "TLS 1.3")], () => Math.Max(10, d.MinTlsVersion), v => d.MinTlsVersion = v)
            .Choice("Maximum version:", [(12, "TLS 1.2"), (13, "TLS 1.3")], () => d.MaxTlsVersion, v => d.MaxTlsVersion = v)
            .PathBox("Client certificate file:", () => d.TlsCertificateFile, v => d.TlsCertificateFile = v, this, false, ".pfx", ".p12", ".pem")
            .Secret("Certificate passphrase:", () => d.Passphrase, v => d.Passphrase = v)
            .Text("Accepted certificate fingerprint:", () => d.SshHostKey, v => d.SshHostKey = v.Trim()));
        Body = pages.View;
        WithButtons();
        Validate = pages.Commit;
    }
}

/// <summary>Several forms with a list of page names on the left.</summary>
public sealed class PagedForm
{
    private readonly List<(string Name, Form Form, NavigationViewItem Item, ScrollViewer View)> _pages = [];
    public NavigationView View { get; } = new() { PaneDisplayMode = NavigationViewPaneDisplayMode.Left, IsSettingsVisible = false, IsBackButtonVisible = NavigationViewBackButtonVisible.Collapsed, IsPaneToggleButtonVisible = false, OpenPaneLength = 260, AlwaysShowHeader = true };

    public event Action<string>? Turned;

    public PagedForm()
    {
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(View, L.T("Pages"));
        View.SelectionChanged += (_, e) => { var page = _pages.Find(p => ReferenceEquals(p.Item, e.SelectedItem)); if (page.View == null) return; View.Header = L.T(page.Name); View.Content = page.View; Turned?.Invoke(page.Name); };
    }

    public void Add(string name, string glyph, Action<Form> build)
    {
        var form = new Form(cards: true);
        build(form);
        var item = new NavigationViewItem { Content = L.T(name), Icon = new FontIcon { Glyph = glyph } };
        var scroll = form.Scroll();
        scroll.Padding = new Thickness(0);
        form.View.Padding = new Thickness(56, 4, 40, 24);
        _pages.Add((name, form, item, scroll));
        View.MenuItems.Add(item);
        View.SelectedItem ??= item;
    }

    public void Show(string? name) { if (_pages.Find(p => p.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) is { Item: { } item }) View.SelectedItem = item; }

    /// <summary>Stores all pages; on a problem, turns to its page.</summary>
    public string? Commit()
    {
        for (var i = 0; i < _pages.Count; i++)
        {
            string? problem;
            try { problem = _pages[i].Form.Commit(); }
            catch (FormatException e) { problem = e.Message; }
            if (problem != null) { View.SelectedItem = _pages[i].Item; return problem; }
        }
        return null;
    }
}

public static class ImportDialog
{
    public static async Task<bool> ShowAsync(Window owner)
    {
        var dialog = new DialogWindow(owner, "Import sites") { Size = (560, 600) };
        var found = new List<SessionData>();
        var list = new ListView { SelectionMode = ListViewSelectionMode.Multiple };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(list, L.T("Sites found"));
        var note = new TextBlock { TextWrapping = TextWrapping.Wrap, FontSize = 12, Opacity = 0.8 };
        var folder = new TextBox { Header = L.T("Import into folder (optional):") };
        (string Name, Func<Task<List<SessionData>>> Read)[] sources =
        [
            ("WinSCP", () => Task.FromResult(Importers.FromWinScpRegistry())),
            ("WinSCP.ini file…", async () => await Pick.FileAsync(dialog, ".ini") is { } f ? Importers.FromWinScpIni(f) : []),
            ("PuTTY", () => Task.FromResult(Importers.FromPutty())),
            ("FileZilla", async () => (File.Exists(Importers.FileZillaDefaultFile) ? Importers.FileZillaDefaultFile : await Pick.FileAsync(dialog, ".xml")) is { } f ? Importers.FromFileZilla(f) : []),
            ("OpenSSH configuration", async () => (File.Exists(Importers.OpenSshDefaultFile) ? Importers.OpenSshDefaultFile : await Pick.FileAsync(dialog)) is { } f ? Importers.FromOpenSshConfig(f) : []),
        ];
        var source = new ComboBox { Header = L.T("Import from:"), HorizontalAlignment = HorizontalAlignment.Stretch };
        foreach (var s in sources) source.Items.Add(L.T(s.Name));
        source.SelectionChanged += async (_, _) =>
        {
            list.Items.Clear();
            found.Clear();
            try { found = await sources[source.SelectedIndex].Read(); note.Text = found.Count == 0 ? L.T("No sites were found there.") : L.F($"{found.Count} site(s) found."); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or FormatException or System.Xml.XmlException) { note.Text = e.Message; }
            // Without its key, a site would send files that are not encrypted.
            if (found.Count > 0 && source.SelectedIndex <= 1) note.Text += " " + L.T("WinSCP's saved passwords and encryption keys are not imported. Enter them in the settings of each site.");
            foreach (var s in found) list.Items.Add($"{s.Name}   ({(s.UserName.Length > 0 ? s.UserName + "@" : "")}{s.HostName})");
            list.SelectAll();
        };
        var body = new Grid { RowSpacing = 10 };
        foreach (var (e, star) in new (FrameworkElement, bool)[] { (source, false), (note, false), (list, true), (folder, false) }) { body.RowDefinitions.Add(new() { Height = star ? new GridLength(1, GridUnitType.Star) : GridLength.Auto }); Grid.SetRow(e, body.RowDefinitions.Count - 1); body.Children.Add(e); }
        dialog.Body = body;
        dialog.WithButtons("Import");
        dialog.Validate = () => list.SelectedItems.Count == 0 ? "Select the sites to import." : null;
        dialog.Root.Loaded += (_, _) => source.SelectedIndex = 0;
        if (!await dialog.ShowAsync()) return false;
        var chosen = list.SelectedItems.Select(i => found[list.Items.IndexOf(i)]).ToList();
        var prefix = folder.Text.Trim().Trim('/') is { Length: > 0 } p ? p + "/" : "";
        foreach (var s in chosen) s.Name = prefix + s.Name;
        var existing = chosen.Count(s => App.Config.FindSite(s.Name) != null);
        if (existing > 0 && !await Messages.ConfirmAsync(owner, L.F($"{existing} site(s) with the same name exist already. Replace them?"), "Replace", "Cancel")) return false;
        App.Config.Sites.RemoveAll(s => chosen.Any(c => c.Name.Equals(s.Name, StringComparison.OrdinalIgnoreCase)));
        App.Config.Sites.AddRange(chosen.DistinctBy(s => s.Name, StringComparer.OrdinalIgnoreCase));
        App.Config.SaveSites();
        await Messages.InfoAsync(owner, L.F($"{chosen.Count} site(s) were imported."));
        return true;
    }
}

public static class CleanupDialog
{
    public static async Task ShowAsync(Window owner, MainWindow main)
    {
        var temp = Path.Combine(Path.GetTempPath(), "SuperSFTP");
        var (folders, sites, keys, history) = (true, false, false, false);
        var dialog = new DialogWindow(owner, "Clean up application data") { Size = (480, 0) }.WithButtons("Clean up");
        var form = new Form().Note("Removes data that SuperSFTP keeps on this computer. This cannot be undone.")
            .Toggle(L.F($"Temporary files left behind in {temp}"), () => folders, v => folders = v)
            .Toggle("Command history, bookmarks and location profiles", () => history, v => history = v)
            .Toggle("Trusted host keys and certificates", () => keys, v => keys = v)
            .Toggle("Stored sites and workspaces, with their passwords", () => sites, v => sites = v);
        dialog.Body = form.View;
        dialog.Validate = form.Commit;
        if (!await dialog.ShowAsync() || !await Messages.ConfirmAsync(owner, "Remove the selected data?")) return;
        if (folders && Directory.Exists(temp))
            foreach (var f in Directory.GetDirectories(temp).Where(f => !main.Editors.Owns(f)))
                try { Directory.Delete(f, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        var s = App.Config.Settings;
        if (history) { s.CommandHistory.Clear(); s.Bookmarks.Clear(); s.LocationProfiles.Clear(); }
        if (keys) App.Config.ForgetTrusted();
        if (sites) { s.Workspaces.Clear(); App.Config.Sites.Clear(); App.Config.SaveSites(); }
        App.Config.SaveSettings();
        main.ApplySettings();
    }
}
