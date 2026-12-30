using System.Diagnostics;
using System.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SuperSFTP.Core;
using SuperSFTP.Core.Config;
using SuperSFTP.Core.Files;
using SuperSFTP.Core.FileSystems;
using SuperSFTP.Core.Transfer;
using SuperSFTP.Main;
using SuperSFTP.Panels;
using SuperSFTP.Ui;

namespace SuperSFTP.Dialogs;

/// <summary>A file being edited. Remote ones have a temporary copy that is uploaded on every save.</summary>
public sealed class EditedFile(MainWindow main, Session? session, FileItem item, string localPath, string? tempFolder)
{
    public string Name => item.Name;
    public string LocalPath => localPath;
    public string FullPath => item.FullPath;
    public bool IsRemote => session != null;
    public Session? Session => session;
    public string? TempFolder => tempFolder;
    private DateTime? _remoteTime = item.Modified;
    private long _remoteSize = item.Size;
    private readonly SemaphoreSlim _one = new(1);

    /// <summary>Downloads the file again. Returns false for local files.</summary>
    public async Task DownloadAsync(Window owner)
    {
        if (session == null) return;
        var current = await main.WithReconnectAsync(session, ct => session.FileSystem.StatAsync(item.FullPath, ct)) ?? throw new RemoteFileNotFoundException(item.FullPath);
        (_remoteTime, _remoteSize) = (current.Modified, current.Size);
        // The copy is byte for byte; the editor itself keeps line endings.
        var options = new CopyOptions { Mode = TransferMode.Binary, FileMask = "", NameMask = "*.*" };
        await main.TransferAsync(session, session.FileSystem, LocalFileSystem.Instance, [current], RemotePath.GetDirectory(item.FullPath), tempFolder!, options, confirm: false, owner: owner);
    }

    /// <summary>Uploads the temporary copy. False when the user kept the server's version.</summary>
    public async Task<bool> UploadAsync(Window owner)
    {
        if (session == null) return true;
        await _one.WaitAsync();
        try
        {
            if (App.Config.Settings.EditorCheckNotModified)
            {
                var now = await main.WithReconnectAsync(session, ct => session.FileSystem.StatAsync(item.FullPath, ct));
                if (now != null && (now.Modified != _remoteTime || now.Size != _remoteSize)
                    && !await Messages.ConfirmAsync(owner, L.F($"'{item.Name}' was changed on the server since it was opened. Overwrite those changes?"), "Overwrite", "Cancel")) return false;
            }
            var local = await LocalFileSystem.Instance.StatAsync(localPath) ?? throw new FileNotFoundException(L.F($"'{localPath}' no longer exists."));
            var options = new CopyOptions { Mode = TransferMode.Binary, FileMask = "", NameMask = NameMask.Literal(item.Name) };
            var directory = RemotePath.GetDirectory(item.FullPath);
            var failures = new List<string>();
            var engine = main.CreateEngine(session, LocalFileSystem.Instance, session.FileSystem, tempFolder!, options, new UiInteraction(owner), confirm: false);
            engine.FileTransferred += f => { if (f.Error != null) failures.Add(f.Error); };
            await main.OperateAsync(engine.Progress, engine.Control, ct => engine.RunAsync([local], directory, ct), owner);
            if (failures.Count > 0) return false;
            var saved = await Task.Run(() => session.FileSystem.StatAsync(item.FullPath));
            (_remoteTime, _remoteSize) = (saved?.Modified, saved?.Size ?? 0);
            session.Invalidate(directory);
            if (main.Current?.Session == session && main.Right.Path == directory) await main.Right.RefreshAsync(quiet: true);
            main.SetStatus(L.F($"Saved {item.FullPath}"));
            return true;
        }
        finally { _one.Release(); }
    }
}

/// <summary>Opens files in the internal or an external editor and uploads what changes.</summary>
public sealed class EditorManager
{
    private readonly MainWindow _main;
    private readonly List<EditorWindow> _windows = [];
    private readonly List<External> _external = [];
    private readonly List<string> _folders = [];
    private readonly Microsoft.UI.Dispatching.DispatcherQueueTimer _timer;

    private sealed class External(EditedFile file, DateTime time) { public EditedFile File => file; public DateTime Uploaded = time, Seen = time; public bool Busy; }

    public EditorManager(MainWindow main)
    {
        _main = main;
        _timer = main.DispatcherQueue.CreateTimer();
        _timer.Interval = TimeSpan.FromMilliseconds(700);
        _timer.Tick += async (_, _) => await PollAsync();
    }

    public bool HasUnsaved => _windows.Any(w => w.IsDirty) || _external.Any(e => e.Busy || File.Exists(e.File.LocalPath) && File.GetLastWriteTimeUtc(e.File.LocalPath) != e.Uploaded);

    public string NewTempFolder()
    {
        var root = Environment.ExpandEnvironmentVariables(App.Config.Settings.TemporaryDirectory);
        var folder = Path.Combine(root.Length > 0 ? root : Path.GetTempPath(), "SuperSFTP", Guid.NewGuid().ToString("N")[..12]);
        Directory.CreateDirectory(folder);
        lock (_folders) _folders.Add(folder);
        return folder;
    }

    /// <summary>Whether a temporary folder is in use by this window.</summary>
    public bool Owns(string folder) { lock (_folders) return _folders.Contains(folder, StringComparer.OrdinalIgnoreCase); }

    public async Task OpenAsync(FilePanel panel, FileItem item, EditorPreference preference)
    {
        if (item.IsDirectory) throw new FileSystemException(L.F($"'{item.Name}' is a directory."));
        var session = panel.State!.Session;
        if (_windows.Find(w => w.File.FullPath == item.FullPath && w.File.Session == session) is { } open) { open.Activate(); return; }
        var isInternal = !preference.SystemDefault && preference.ExternalCommand.Length == 0;
        var limit = App.Config.Settings.EditorWarnAboveKilobytes;
        if (isInternal && limit > 0 && item.Size > limit * 1024L && !await Messages.ConfirmAsync(_main, L.F($"'{item.Name}' has {ColumnLayout.ShortSize(item.Size)}. Large files are slow in the internal editor. Open it anyway?"))) return;

        EditedFile file;
        if (session == null) file = new(_main, null, item, item.FullPath, null);
        else
        {
            if (_external.Find(e => e.File.FullPath == item.FullPath && e.File.Session == session) is { } running && !isInternal) { Start(running.File, preference); return; }
            var folder = NewTempFolder();
            file = new(_main, session, item, Path.Combine(folder, LocalFileSystem.ToValidName(item.Name)), folder);
            await file.DownloadAsync(_main);
            if (!File.Exists(file.LocalPath)) return; // skipped by the user after an error
        }
        if (isInternal)
        {
            var window = new EditorWindow(_main, file);
            await window.LoadAsync();
            _windows.Add(window);
            window.Closed += (_, _) => _windows.Remove(window);
            window.Open();
            return;
        }
        if (session != null) { _external.Add(new(file, File.GetLastWriteTimeUtc(file.LocalPath))); _timer.Start(); }
        Start(file, preference);
    }

    private static void Start(EditedFile file, EditorPreference preference)
    {
        if (preference.SystemDefault)
        {
            // Files without an association get the "Open with" dialog instead of an error.
            try { Launch.Open(file.LocalPath); }
            catch (System.ComponentModel.Win32Exception e) when (e.NativeErrorCode == 1155) { Process.Start(new ProcessStartInfo(Launch.SystemFile("rundll32.exe"), $"shell32.dll,OpenAs_RunDLL {file.LocalPath}"))?.Dispose(); }
            return;
        }
        var command = Environment.ExpandEnvironmentVariables(preference.ExternalCommand).Trim();
        if (!command.Contains("!.!")) command += " !.!";
        var quoted = command.StartsWith('"') && command.IndexOf('"', 1) > 0;
        var end = quoted ? command.IndexOf('"', 1) + 1 : command.IndexOf(' ');
        var (program, rest) = (command[..end].Trim('"'), command[end..].Trim());
        Process.Start(new ProcessStartInfo(program, rest.Replace("\"!.!\"", "!.!").Replace("!.!", $"\"{file.LocalPath}\"")) { UseShellExecute = true })?.Dispose();
    }

    /// <summary>Uploads a file once its editor has finished writing it.</summary>
    private async Task PollAsync()
    {
        foreach (var e in _external.ToList())
        {
            if (e.Busy || !File.Exists(e.File.LocalPath)) continue;
            var time = File.GetLastWriteTimeUtc(e.File.LocalPath);
            if (time == e.Uploaded) continue;
            if (time != e.Seen) { e.Seen = time; continue; }
            try { using var probe = new FileStream(e.File.LocalPath, FileMode.Open, FileAccess.Read, FileShare.Read); }
            catch (IOException) { continue; }
            e.Busy = true;
            try { await _main.GuardAsync(async () => await e.File.UploadAsync(_main)); }
            finally { e.Busy = false; e.Uploaded = time; }
        }
    }

    public void CloseAll()
    {
        _timer.Stop();
        foreach (var w in _windows.ToList()) w.CloseWithProgram();
        if (!App.Config.Settings.CleanupTemporaryFiles) return;
        // Only folders made by this run, and only when no program still has their files open.
        foreach (var folder in _folders)
            try { if (Directory.Exists(folder)) Directory.Delete(folder, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }
}

/// <summary>The internal text editor. Encoding, byte order mark and line endings stay as they were.</summary>
public sealed partial class EditorWindow : DialogWindow
{
    private static readonly (string Name, string Text)[] Encodings = [("utf-8", "UTF-8"), ("utf-8-bom", "UTF-8 with BOM"), ("utf-16", "UTF-16"), ("ansi", "Windows ANSI"), ("iso-8859-1", "ISO 8859-1")];
    private readonly MainWindow _main;
    private readonly TextBox _text;
    private readonly TextBlock _position = new() { FontSize = 12, VerticalAlignment = VerticalAlignment.Center };
    private readonly ComboBox _encoding = new() { Width = 170, Margin = new Thickness(4, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
    private readonly Grid _find = new() { ColumnSpacing = 8, Visibility = Visibility.Collapsed, Margin = new Thickness(12, 4, 12, 8) };
    private readonly TextBox _findText = new() { PlaceholderText = L.T("Find"), IsSpellCheckEnabled = false }, _replaceText = new() { PlaceholderText = L.T("Replace with"), IsSpellCheckEnabled = false };
    private readonly CheckBox _matchCase = new() { Content = L.T("Match case"), MinWidth = 0 }, _wholeWord = new() { Content = L.T("Whole word"), MinWidth = 0 };
    private readonly Button _save;
    private string _saved = "", _lineEnding = "\r\n";
    private bool _force, _loading, _saving;

    public EditedFile File { get; }
    public bool IsDirty => _text.Text != _saved;

    public EditorWindow(MainWindow main, EditedFile file) : base(null, file.FullPath)
    {
        HelpTopic = "editing";
        _main = main;
        File = file;
        Modal = false;
        BodyMargin = new Thickness(0);
        Resizable = true;
        Size = (900, 640);
        var s = App.Config.Settings;
        _text = new TextBox { AcceptsReturn = true, FontFamily = new(s.EditorFont), FontSize = s.EditorFontSize, TextWrapping = s.EditorWordWrap ? TextWrapping.Wrap : TextWrapping.NoWrap, IsSpellCheckEnabled = false, IsTextPredictionEnabled = false, CornerRadius = new CornerRadius(0), BorderThickness = new Thickness(0, 1, 0, 1), Padding = new Thickness(12, 8, 12, 8) };
        ScrollViewer.SetVerticalScrollBarVisibility(_text, ScrollBarVisibility.Auto);
        ScrollViewer.SetHorizontalScrollBarVisibility(_text, ScrollBarVisibility.Auto);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(_text, file.Name);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(_encoding, L.T("Encoding"));
        foreach (var e in Encodings) _encoding.Items.Add(e.Text);
        _encoding.SelectionChanged += async (_, _) => { if (!_loading) await ReopenAsync(); };

        var tools = new ToolStrip { Margin = new Thickness(8, 4, 8, 4) };
        Button Tool(string glyph, string tip, Action action) { var b = new Button { Style = (Style)Application.Current.Resources["ToolButton"], Content = CommandTools.Icon(glyph) }; tip = L.T(tip);
            ToolTipService.SetToolTip(b, tip); Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(b, tip); b.Click += (_, _) => action(); tools.Add(b); return b; }
        _save = Tool("\uE74E", "Save (Ctrl+S)", () => _ = SaveAsync());
        Tool("\uE792", "Save a copy as…", () => _ = _main.GuardAsync(SaveCopyAsync));
        Tool("\uE72C", "Reload (Ctrl+R)", () => _ = ReloadAsync());
        tools.Separator();
        Tool("\uE7A7", "Undo (Ctrl+Z)", () => _text.Undo());
        Tool("\uE7A6", "Redo (Ctrl+Y)", () => _text.Redo());
        tools.Separator();
        Tool("\uE721", "Find and replace (Ctrl+F)", ShowFind);
        Tool("\uE8AD", "Go to line (Ctrl+G)", () => _ = GoToLineAsync());
        var wrap = new Microsoft.UI.Xaml.Controls.Primitives.ToggleButton { Style = (Style)Application.Current.Resources["ToolToggle"], Content = CommandTools.Icon("\uE751"), IsChecked = s.EditorWordWrap };
        ToolTipService.SetToolTip(wrap, L.T("Word wrap"));
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(wrap, L.T("Word wrap"));
        wrap.Click += (_, _) => { s.EditorWordWrap = wrap.IsChecked == true; _text.TextWrapping = s.EditorWordWrap ? TextWrapping.Wrap : TextWrapping.NoWrap; };
        tools.Add(wrap).Separator().Add(_encoding);

        foreach (var w in new[] { new GridLength(2, GridUnitType.Star), new GridLength(2, GridUnitType.Star), GridLength.Auto, GridLength.Auto, GridLength.Auto, GridLength.Auto, GridLength.Auto }) _find.ColumnDefinitions.Add(new() { Width = w });
        void Put(FrameworkElement e, int c) { Grid.SetColumn(e, c); _find.Children.Add(e); }
        Button Do(string text, Action a) { var b = new Button { Content = L.T(text) }; b.Click += (_, _) => a(); return b; }
        Put(_findText, 0); Put(_replaceText, 1); Put(_matchCase, 2); Put(_wholeWord, 3);
        Put(Do("Find next", () => Find(true)), 4); Put(Do("Replace", Replace), 5); Put(Do("Replace all", ReplaceAll), 6);
        _findText.KeyDown += (_, e) => { if (e.Key == Windows.System.VirtualKey.Enter) { e.Handled = true; Find(true); } };

        var status = new Border { Child = _position, Padding = new Thickness(16, 6, 16, 8) };
        var body = new Grid();
        foreach (var (e, star) in new (FrameworkElement, bool)[] { (tools, false), (_find, false), (_text, true), (status, false) }) { body.RowDefinitions.Add(new() { Height = star ? new GridLength(1, GridUnitType.Star) : GridLength.Auto }); Grid.SetRow(e, body.RowDefinitions.Count - 1); body.Children.Add(e); }
        Body = body;
        FocusFirst = _text;
        _text.TextChanged += (_, _) => Update();
        _text.SelectionChanged += (_, _) => Update();
        // Tab writes a tab here; everywhere else it moves the focus.
        _text.PreviewKeyDown += (_, e) => { if (e.Key == Windows.System.VirtualKey.Tab && !IsDown(Windows.System.VirtualKey.Control) && !IsDown(Windows.System.VirtualKey.Shift)) { e.Handled = true; _text.SelectedText = "\t"; _text.Select(_text.SelectionStart + _text.SelectionLength, 0); } };
        Root.PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Windows.System.VirtualKey.F3) { e.Handled = true; Find(!IsDown(Windows.System.VirtualKey.Shift)); return; }
            if (e.Key == Windows.System.VirtualKey.Escape && _find.Visibility == Visibility.Visible) { e.Handled = true; _find.Visibility = Visibility.Collapsed; _text.Focus(FocusState.Programmatic); return; }
            if (!IsDown(Windows.System.VirtualKey.Control) || IsDown(Windows.System.VirtualKey.Menu)) return;
            Action? action = e.Key switch { Windows.System.VirtualKey.S => () => _ = SaveAsync(), Windows.System.VirtualKey.F or Windows.System.VirtualKey.H => ShowFind, Windows.System.VirtualKey.G => () => _ = GoToLineAsync(), Windows.System.VirtualKey.R => () => _ = ReloadAsync(), _ => null };
            if (action != null) { e.Handled = true; action(); }
        };
    }

    private static bool IsDown(Windows.System.VirtualKey key) => Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(key).HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);

    // Escape and the close button both end here.
    protected override bool CanClose(bool accepted) { if (_force) return true; _ = AskCloseAsync(); return false; }

    private void AllowSave(bool allow) { _save.IsEnabled = allow; ((UIElement)_save.Content).Opacity = allow ? 1 : 0.4; }

    private bool _asking;
    private async Task AskCloseAsync()
    {
        if (_asking || _saving) return;
        _asking = true;
        try
        {
            if (IsDirty)
            {
                var (button, _) = await Messages.AskAsync(this, "Confirm", L.F($"Save changes to '{File.Name}'?"), ["Save", "Do not save", "Cancel"]);
                if (button == 2 || (button == 0 && !await SaveAsync())) return;
            }
            ForceClose();
        }
        finally { _asking = false; }
    }

    private void ForceClose() { _force = true; Close(); }
    public void CloseWithProgram() { _force = true; CloseNow(); }

    // ---- Loading and saving ----

    public static (string Text, int Encoding, string LineEnding) Decode(byte[] bytes, string standard)
    {
        var encoding = bytes.AsSpan().StartsWith((byte[])[0xEF, 0xBB, 0xBF]) ? 1 : bytes.AsSpan().StartsWith((byte[])[0xFF, 0xFE]) ? 2 : -1;
        if (encoding < 0)
        {
            encoding = Math.Max(0, Array.FindIndex(Encodings, e => e.Name == standard));
            // Text that is not valid UTF-8 would be damaged when saved as such.
            if (encoding == 0) try { new UTF8Encoding(false, true).GetCharCount(bytes); } catch (DecoderFallbackException) { encoding = 3; }
        }
        var text = Convert(encoding).GetString(bytes);
        if (text.StartsWith('\uFEFF')) text = text[1..];
        return (text, encoding, Ending(text));
    }

    private static string Ending(string text)
    {
        var crlf = 0; var lf = 0; var cr = 0;
        for (var i = 0; i < text.Length; i++)
            if (text[i] == '\r') { if (i + 1 < text.Length && text[i + 1] == '\n') { crlf++; i++; } else cr++; }
            else if (text[i] == '\n') lf++;
        return crlf + lf + cr == 0 ? "" : crlf >= lf && crlf >= cr ? "\r\n" : lf >= cr ? "\n" : "\r";
    }

    private static Encoding Convert(int index)
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        return index switch { 0 => new UTF8Encoding(false), 1 => new UTF8Encoding(true), 2 => new UnicodeEncoding(false, true), 3 => Encoding.GetEncoding(System.Globalization.CultureInfo.CurrentCulture.TextInfo.ANSICodePage is > 0 and var page ? page : 1252), _ => Encoding.Latin1 };
    }

    public async Task LoadAsync(int? encoding = null)
    {
        var bytes = await System.IO.File.ReadAllBytesAsync(File.LocalPath);
        var (text, found, ending) = Decode(bytes, App.Config.Settings.EditorEncoding);
        if (encoding is { } chosen && chosen != found) { text = Convert(chosen).GetString(bytes).TrimStart('\uFEFF'); found = chosen; }
        _loading = true;
        _encoding.SelectedIndex = found;
        _lineEnding = ending.Length > 0 ? ending : File.IsRemote ? "\n" : "\r\n";
        _text.Text = text.ReplaceLineEndings("\r");
        // The control may normalize what it was given, so compare with what it holds.
        _saved = _text.Text;
        _loading = false;
        Update();
    }

    private async Task ReopenAsync()
    {
        // Changed text keeps its characters and is saved in the new encoding; unchanged text is read again in it.
        if (IsDirty) { Update(); return; }
        await _main.GuardAsync(() => LoadAsync(_encoding.SelectedIndex));
    }

    private async Task ReloadAsync()
    {
        if (IsDirty && !await Messages.ConfirmAsync(this, "Reload the file and lose your changes?")) return;
        await _main.GuardAsync(async () => { await File.DownloadAsync(this); await LoadAsync(); });
    }

    private byte[] Encode()
    {
        var encoding = Convert(_encoding.SelectedIndex);
        return [.. encoding.GetPreamble(), .. encoding.GetBytes(_text.Text.ReplaceLineEndings(_lineEnding))];
    }

    public async Task<bool> SaveAsync()
    {
        if (_saving) return false;
        _saving = true;
        AllowSave(false);
        var ok = false;
        try
        {
            await _main.GuardAsync(async () =>
            {
                var (text, bytes) = (_text.Text, Encode());
                if (_encoding.SelectedIndex >= 3 && Convert(_encoding.SelectedIndex).GetString(bytes) != text.ReplaceLineEndings(_lineEnding)
                    && !await Messages.ConfirmAsync(this, "Some characters do not exist in the selected encoding and would be lost. Save anyway?")) return;
                await System.IO.File.WriteAllBytesAsync(File.LocalPath, bytes);
                if (!await File.UploadAsync(this)) return;
                _saved = text;
                ok = true;
            });
        }
        finally { _saving = false; Update(); }
        return ok;
    }

    private async Task SaveCopyAsync() { if (await Pick.SaveAsync(this, File.Name, Path.GetExtension(File.Name) is { Length: > 1 } e ? e : ".txt") is { } path) await System.IO.File.WriteAllBytesAsync(path, Encode()); }

    private void Update()
    {
        var dirty = IsDirty;
        Title = (dirty ? "● " : "") + File.FullPath + (File.IsRemote ? $" – {File.Session!.Data.DisplayName}" : "");
        AllowSave(dirty && !_saving);
        var text = _text.Text;
        var at = Math.Min(_text.SelectionStart, text.Length);
        var before = text.AsSpan(0, at);
        var line = before.Count('\r') + 1;
        var column = at - before.LastIndexOf('\r');
        _position.Text = L.F($"Line: {line}/{text.AsSpan().Count('\r') + 1}     Column: {column}     Character: {(at < text.Length ? $"{(int)text[at]} (0x{(int)text[at]:X2})" : "–")}     Line endings: {(_lineEnding == "\n" ? L.T("Unix (LF)") : _lineEnding == "\r" ? L.T("Mac (CR)") : L.T("Windows (CRLF)"))}{(dirty ? L.T("     Modified") : "")}");
    }

    // ---- Finding ----

    private void ShowFind()
    {
        _find.Visibility = Visibility.Visible;
        if (_text.SelectedText is { Length: > 0 and < 200 } s && !s.Contains('\r')) _findText.Text = s;
        _findText.Focus(FocusState.Programmatic);
        _findText.SelectAll();
    }

    private StringComparison Comparison => _matchCase.IsChecked == true ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;

    private bool IsMatch(string text, int at, int length)
    {
        if (_wholeWord.IsChecked != true) return true;
        static bool Word(char c) => char.IsLetterOrDigit(c) || c == '_';
        return (at == 0 || !Word(text[at - 1])) && (at + length >= text.Length || !Word(text[at + length]));
    }

    private void Find(bool forward)
    {
        var (text, what) = (_text.Text, _findText.Text);
        if (what.Length == 0) { ShowFind(); return; }
        int Seek(int from)
        {
            while (true)
            {
                var i = forward ? from > text.Length ? -1 : text.IndexOf(what, from, Comparison) : from < 0 ? -1 : text[..Math.Min(text.Length, from + what.Length)].LastIndexOf(what, Comparison);
                if (i < 0 || IsMatch(text, i, what.Length)) return i;
                from = forward ? i + 1 : i - 1;
            }
        }
        var at = Seek(forward ? _text.SelectionStart + _text.SelectionLength : _text.SelectionStart - 1);
        if (at < 0) at = Seek(forward ? 0 : text.Length); // wraps around
        if (at < 0) { _position.Text = L.F($"'{what}' was not found."); return; }
        _text.Focus(FocusState.Programmatic);
        _text.Select(at, what.Length);
    }

    private void Replace()
    {
        if (_text.SelectedText.Equals(_findText.Text, Comparison) && _text.SelectionLength > 0) { _text.SelectedText = _replaceText.Text; _text.Select(_text.SelectionStart + _text.SelectionLength, 0); }
        Find(true);
    }

    private void ReplaceAll()
    {
        var (text, what) = (_text.Text, _findText.Text);
        if (what.Length == 0) return;
        var result = new StringBuilder();
        int from = 0, count = 0, i = 0;
        while ((i = text.IndexOf(what, i, Comparison)) >= 0)
        {
            if (!IsMatch(text, i, what.Length)) { i++; continue; }
            result.Append(text, from, i - from).Append(_replaceText.Text);
            from = i += what.Length;
            count++;
        }
        if (count > 0) { _text.SelectAll(); _text.SelectedText = result.Append(text, from, text.Length - from).ToString(); } // through the selection, so that Undo works
        _position.Text = L.F($"{count} replaced.");
    }

    private async Task GoToLineAsync()
    {
        if (await Messages.InputAsync(this, "Go to line", "Line number:") is not { } t || !int.TryParse(t, out var line) || line < 1) return;
        var at = 0;
        for (var i = 1; i < line; i++) { var next = _text.Text.IndexOf('\r', at); if (next < 0) break; at = next + 1; }
        _text.Focus(FocusState.Programmatic);
        _text.Select(at, 0);
    }
}
