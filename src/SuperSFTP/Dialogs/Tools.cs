using SuperSFTP.Core.Config;
using System.Collections.ObjectModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SuperSFTP.Core;
using SuperSFTP.Core.Files;
using SuperSFTP.Core.FileSystems;
using SuperSFTP.Core.Transfer;
using SuperSFTP.Main;
using SuperSFTP.Panels;
using SuperSFTP.Ui;

namespace SuperSFTP.Dialogs;

public sealed partial class FindWindow : DialogWindow
{
    public FindWindow(MainWindow owner, FilePanel panel) : base(owner, "Find")
    {
        HelpTopic = "panels";
        Modal = false;
        Size = (820, 560);
        Resizable = true;
        var fs = panel.Fs;
        var mask = new TextBox { Header = L.T("File mask:"), Text = "*.*", IsSpellCheckEnabled = false };
        var where = new TextBox { Header = L.T("Search in:"), Text = panel.Path, IsSpellCheckEnabled = false };
        var status = new TextBlock { FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis };
        var items = new ObservableCollection<FileItem>();
        var list = new ListView { ItemsSource = items, SelectionMode = ListViewSelectionMode.Extended, ItemContainerStyle = (Style)Application.Current.Resources["DenseItem"], ItemTemplate = (DataTemplate)Application.Current.Resources["RowHost"] };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(list, L.T("Results"));
        static Grid Row(string name, string directory, string size, string changed, bool title = false)
        {
            var g = new Grid { ColumnSpacing = 12, Height = 30, Padding = new Thickness(12, 0, 12, 0) };
            var i = 0;
            foreach (var (text, width) in new[] { (name, new GridLength(2, GridUnitType.Star)), (directory, new GridLength(3, GridUnitType.Star)), (size, new GridLength(90)), (changed, new GridLength(150)) })
            {
                g.ColumnDefinitions.Add(new() { Width = width });
                var t = new TextBlock { Text = text, FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center, TextAlignment = i == 2 ? TextAlignment.Right : TextAlignment.Left };
                if (title) t.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold;
                Grid.SetColumn(t, i++);
                g.Children.Add(t);
            }
            return g;
        }
        list.ContainerContentChanging += (_, e) =>
        {
            e.Handled = true;
            if (e.InRecycleQueue || e.Item is not FileItem i || e.ItemContainer.ContentTemplateRoot is not Border host) return;
            host.Child = Row(i.Name, fs.GetParent(i.FullPath) ?? "", i.IsDirectory ? "" : ColumnLayout.FormatSize(i.Size), i.Modified?.ToLocalTime().ToString("G", System.Globalization.CultureInfo.CurrentCulture) ?? "");
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(e.ItemContainer, i.FullPath);
        };
        var body = new Grid { RowSpacing = 8 };
        foreach (var (e, star) in new (FrameworkElement, bool)[] { (mask, false), (where, false), (MaskDialog.MaskHelp(), false), (Row(L.T("Name"), L.T("Directory"), L.T("Size"), L.T("Changed"), true), false), (list, true), (status, false) }) { body.RowDefinitions.Add(new() { Height = star ? new GridLength(1, GridUnitType.Star) : GridLength.Auto }); Grid.SetRow(e, body.RowDefinitions.Count - 1); body.Children.Add(e); }
        Body = body;
        FocusFirst = mask;
        CancellationTokenSource? cancel = null;
        Button start = null!;
        async Task Focus()
        {
            if (list.SelectedIndex < 0) return;
            var item = items[list.SelectedIndex];
            if (await panel.NavigateAsync(fs.GetParent(item.FullPath) ?? item.FullPath, focus: item.Name)) { owner.Activate(); panel.FocusList(); }
        }
        list.DoubleTapped += async (_, _) => await Focus();
        AddButton("Go to file", async () => await Focus(), left: true);
        AddButton("Copy paths", () => { var p = new Windows.ApplicationModel.DataTransfer.DataPackage(); p.SetText(string.Join("\r\n", (list.SelectedItems.Count > 0 ? list.SelectedItems.Cast<FileItem>() : items).Select(i => i.FullPath))); Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(p); }, left: true);
        AddButton("Delete", async () => await owner.GuardAsync(async () =>
        {
            var chosen = list.SelectedItems.Cast<FileItem>().ToList();
            if (chosen.Count == 0 || !await Messages.ConfirmAsync(this, L.F($"Permanently delete {chosen.Count} selected item(s)?"))) return;
            var progress = new TransferProgress();
            await owner.OperateAsync(progress, null, ct => FileOperations.DeleteAsync(fs, chosen, null, false, new UiInteraction(this), progress, ct), this);
            foreach (var c in chosen) items.Remove(c);
            panel.State?.Session?.ClearCache();
            await panel.RefreshAsync(quiet: true);
        }), left: true);
        start = AddButton("Start", async () =>
        {
            if (cancel != null) { cancel.Cancel(); return; }
            if (!FileMask.TryParse(mask.Text, out var m, out var error)) { await Messages.ErrorAsync(this, error!); return; }
            cancel = new();
            var ct = cancel.Token;
            start.Content = L.T("Stop");
            items.Clear();
            var root = where.Text.Trim();
            // Results arrive in batches; one event per file would flood the window.
            var pending = new System.Collections.Concurrent.ConcurrentQueue<FileItem>();
            var visiting = "";
            var timer = DispatcherQueue.CreateTimer();
            timer.Interval = TimeSpan.FromMilliseconds(150);
            void Flush() { while (pending.TryDequeue(out var i)) items.Add(i); status.Text = L.F($"{items.Count} found. {visiting}"); }
            timer.Tick += (_, _) => Flush();
            timer.Start();
            var outcome = "Finished.";
            try { await Task.Run(() => FileOperations.FindAsync(fs, root, m, false, i => { if (!i.IsParent) pending.Enqueue(i); }, d => visiting = d, ct)); }
            catch (OperationCanceledException) { outcome = "Stopped."; }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { outcome = e.Message; }
            timer.Stop();
            visiting = outcome;
            cancel = null;
            if (_closed) return;
            Flush();
            start.Content = L.T("Start");
        }, isDefault: true);
        AddButton("Close", () => Finish(false));
        Validate = () => "";
        Closed += (_, _) => { _closed = true; cancel?.Cancel(); };
        mask.KeyDown += (_, e) => { if (e.Key == Windows.System.VirtualKey.Enter) { e.Handled = true; ((Microsoft.UI.Xaml.Automation.Provider.IInvokeProvider)new Microsoft.UI.Xaml.Automation.Peers.ButtonAutomationPeer(start)).Invoke(); } };
    }
    private bool _closed;
}

/// <summary>Runs single commands on the server, also where there is no shell, such as over FTP. The terminal has a panel of its own.</summary>
public sealed partial class ConsoleWindow : DialogWindow
{
    public ConsoleWindow(MainWindow owner, Session session, string directory, string? first = null) : base(owner, L.F($"Console – {session.Data.DisplayName}"))
    {
        HelpTopic = "commands";
        Modal = false;
        Size = (820, 560);
        Resizable = true;
        var output = new TextBox { IsReadOnly = true, AcceptsReturn = true, FontFamily = new("Consolas"), FontSize = 13, TextWrapping = TextWrapping.NoWrap, IsSpellCheckEnabled = false };
        ScrollViewer.SetVerticalScrollBarVisibility(output, ScrollBarVisibility.Auto);
        ScrollViewer.SetHorizontalScrollBarVisibility(output, ScrollBarVisibility.Auto);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(output, L.T("Output"));
        var input = new AutoSuggestBox { Header = L.T("Enter command:"), PlaceholderText = L.T("The command must not need input") };
        var where = new TextBlock { FontSize = 12, Opacity = 0.75 };
        var body = new Grid { RowSpacing = 8 };
        foreach (var (e, star) in new (FrameworkElement, bool)[] { (input, false), (where, false), (output, true) }) { body.RowDefinitions.Add(new() { Height = star ? new GridLength(1, GridUnitType.Star) : GridLength.Auto }); Grid.SetRow(e, body.RowDefinitions.Count - 1); body.Children.Add(e); }
        Body = body;
        void Where() => where.Text = L.F($"Current directory: {directory}");
        Where();
        var history = App.Config.Settings.CommandHistory;
        input.GotFocus += (_, _) => input.ItemsSource = history;
        CancellationTokenSource? cancel = null;
        Button execute = null!;
        async Task RunAsync(string command)
        {
            command = command.Trim();
            if (command.Length == 0 || cancel != null) return;
            history.Remove(command);
            history.Insert(0, command);
            input.Text = "";
            output.Text += $"{directory}$ {command}\n";
            cancel = new();
            execute.Content = L.T("Abort");
            try
            {
                // Each command runs in a shell of its own, so the directory is carried over here.
                const string mark = "SSFTP-CWD:";
                var ssh = session.Data.IsSsh;
                var line = ssh ? $"{command}\nSSFTP_RC=$?; printf '\\n{mark}%s' \"$PWD\"; exit $SSFTP_RC" : command;
                var ct = cancel.Token;
                var result = await Task.Run(() => session.FileSystem.ExecuteAsync(line, directory, ct));
                var text = result.Output;
                if (ssh && text.LastIndexOf(mark, StringComparison.Ordinal) is >= 0 and var at) { directory = text[(at + mark.Length)..].Trim(); text = text[..at].TrimEnd('\n'); Where(); }
                output.Text += string.Join('\n', new[] { text, result.Error.TrimEnd('\n') }.Where(t => t.Length > 0));
                if (!output.Text.EndsWith('\r') && !output.Text.EndsWith('\n')) output.Text += "\n";
                if (result.ExitCode != 0) output.Text += $"[exit code {result.ExitCode}]\n";
                session.ClearCache();
            }
            catch (Exception e) when (e is IOException or OperationCanceledException) { output.Text += e.Message + "\n"; }
            cancel = null;
            execute.Content = L.T("Execute");
            output.Select(output.Text.Length, 0);
            input.Focus(FocusState.Programmatic);
        }
        input.QuerySubmitted += async (_, e) => await RunAsync(e.QueryText);
        execute = AddButton("Execute", () => { if (cancel != null) cancel.Cancel(); else _ = RunAsync(input.Text); }, isDefault: true);
        AddButton("Clear", () => output.Text = "", left: true);
        AddButton("Close", () => Finish(false));
        FocusFirst = input;
        Closed += (_, _) => { cancel?.Cancel(); _ = owner.GuardAsync(owner.RefreshPanelsAsync); };
        if (first != null) Root.Loaded += async (_, _) => await RunAsync(first);
    }
}

/// <summary>Background transfers below the panels.</summary>
public sealed partial class QueueView : UserControl
{
    private readonly MainWindow _main;
    private readonly ObservableCollection<QueueRow> _rows = [];
    private readonly ListView _list;
    private readonly TextBlock _title = new() { Text = L.T("Queue (0)  "), Style = (Style)Application.Current.Resources["BodyStrongTextBlockStyle"], Margin = new Thickness(8, 6, 12, 0) };

    public QueueView(MainWindow main)
    {
        _main = main;
        _list = new ListView { ItemsSource = _rows, SelectionMode = ListViewSelectionMode.Single, ItemContainerStyle = (Style)Application.Current.Resources["DenseItem"] };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(_list, L.T("Transfer queue"));
        _list.SelectionChanged += (_, _) => _main.Tools.Update();
        _list.DoubleTapped += (_, _) => { if (Selected is { State: QueueState.NeedsAnswer } i) _ = _main.Queue.AnswerAsync(i); };
        _list.RightTapped += (_, e) =>
        {
            if ((e.OriginalSource as FrameworkElement)?.DataContext is QueueRow row) _list.SelectedItem = row;
            _main.Tools.Menu(null, ["QueueAnswer", "QueueError", "-", "QueueExecute", "QueuePause", "QueueResume", "QueueCancel", "QueueSpeed", "-", "QueueUp", "QueueDown", "-", "QueuePauseAll", "QueueResumeAll", "QueueCancelAll", "QueueClean"]).ShowAt(_list, e.GetPosition(_list));
        };
        var tools = new ToolStrip();
        tools.Add(_title, _main.Tools.Button("QueueProcess"));
        tools.Separator().Add(_main.Tools.Button("QueueAnswer"), _main.Tools.Button("QueueError")).Separator().Add(_main.Tools.Button("QueueExecute"), _main.Tools.Button("QueuePause"), _main.Tools.Button("QueueResume"), _main.Tools.Button("QueueCancel")).Separator().Add(_main.Tools.Button("QueueUp"), _main.Tools.Button("QueueDown")).Separator().Add(_main.Tools.Button("QueueClean"));
        var grid = new Grid { Height = Math.Clamp(App.Config.Settings.QueueHeight, 80, 600), Margin = new Thickness(8, 0, 8, 8), CornerRadius = new CornerRadius(8), BorderThickness = new Thickness(1) };
        grid.SetBrush("CardBackgroundFillColorDefaultBrush").SetBrush("CardStrokeColorDefaultBrush", border: true);
        grid.RowDefinitions.Add(new() { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new() { Height = new GridLength(1, GridUnitType.Star) });
        var top = new Border { Child = tools, Padding = new Thickness(8, 4, 8, 4) };
        grid.Children.Add(top);
        Grid.SetRow(_list, 1);
        grid.Children.Add(_list);
        Content = grid;
        _main.Queue.InteractionFactory = _ => new UiInteraction(_main);
        _main.Queue.ConnectionInteractionFactory = _ => new UiInteraction(_main);
        _main.Queue.Changed += () => DispatcherQueue.TryEnqueue(Update);
        _main.Queue.ItemFinished += i => DispatcherQueue.TryEnqueue(async () => await _main.OnQueueItemFinishedAsync(i));
        _main.Queue.Emptied += () => DispatcherQueue.TryEnqueue(async () => await _main.OnQueueEmptyAsync());
    }

    public QueueItem? Selected => (_list.SelectedItem as QueueRow)?.Item;
    public void FocusList() => _list.Focus(FocusState.Programmatic);

    public void ApplyVisibility() => Visibility = App.Config.Settings.QueueVisibility switch { Core.Config.QueueVisibility.Show => true, Core.Config.QueueVisibility.Hide => false, _ => _main.Queue.Items.Count > 0 } ? Visibility.Visible : Visibility.Collapsed;

    private void Update()
    {
        var items = _main.Queue.Items;
        for (var i = _rows.Count - 1; i >= 0; i--) if (!items.Contains(_rows[i].Item)) _rows.RemoveAt(i);
        for (var i = 0; i < items.Count; i++)
        {
            var at = -1;
            for (var j = 0; j < _rows.Count; j++) if (_rows[j].Item == items[i]) { at = j; break; }
            if (at < 0) _rows.Insert(i, new QueueRow(items[i])); else if (at != i) _rows.Move(at, i);
        }
        ApplyVisibility();
        Refresh();
        _main.Tools.Update();
    }

    public void Refresh()
    {
        if (Visibility != Visibility.Visible) return;
        foreach (var r in _rows) r.Refresh();
        _title.Text = L.F($"Queue ({_rows.Count(r => !r.Item.IsFinished)})  ");
    }

    private sealed partial class QueueRow : Grid
    {
        public QueueItem Item { get; }
        private readonly TextBlock[] _cells = new TextBlock[5];
        private readonly ProgressBar _bar = new() { Maximum = 1, VerticalAlignment = VerticalAlignment.Center };

        public QueueRow(QueueItem item)
        {
            Item = item;
            DataContext = this;
            ColumnSpacing = 10;
            Height = 32;
            Padding = new Thickness(12, 0, 12, 0);
            double[] widths = [24, 0, 0, 170, 90, 130];
            for (var i = 0; i < 6; i++) ColumnDefinitions.Add(new() { Width = widths[i] == 0 ? new GridLength(1, GridUnitType.Star) : new GridLength(widths[i]) });
            Children.Add(CommandTools.Icon(item.Upload ? "\uE898" : "\uE896", 0, 14));
            for (var i = 0; i < 5; i++) { _cells[i] = new TextBlock { FontSize = 12, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis }; if (i == 4) continue; SetColumn(_cells[i], i + 1); Children.Add(_cells[i]); }
            SetColumn(_bar, 5);
            Children.Add(_bar);
            Refresh();
        }

        public void Refresh()
        {
            var p = Item.Progress;
            var name = p is { CurrentFile.Length: > 0 } && Item.State == QueueState.Running ? p.CurrentFile : Item.Description;
            _cells[0].Text = Item.Move ? L.F($"Move {name}") : name;
            _cells[1].Text = Item.TargetDirectory;
            _cells[2].Text = Item.State switch
            {
                QueueState.Pending => L.T("Waiting…"), QueueState.Connecting => L.T("Connecting…"), QueueState.Paused => L.T("Suspended"), QueueState.NeedsAnswer => L.T("Answer needed: double-click"), QueueState.Done => L.T("Completed"), QueueState.Cancelled => L.T("Cancelled"),
                QueueState.Failed => L.F($"Failed: {Item.Error}"), _ => p == null ? "" : p.TotalKnown ? L.F($"{ColumnLayout.ShortSize(p.DoneBytes)} of {ColumnLayout.ShortSize(p.TotalBytes)}") : ColumnLayout.ShortSize(p.DoneBytes),
            };
            _cells[3].Text = Item.State == QueueState.Running && p != null ? ColumnLayout.ShortSize(p.BytesPerSecond) + "/s" : "";
            _bar.Value = Item.State == QueueState.Done ? 1 : p?.TotalFraction ?? 0;
            _bar.IsIndeterminate = Item.State == QueueState.Connecting;
            _bar.ShowError = Item.State == QueueState.Failed;
            _bar.ShowPaused = Item.State is QueueState.Paused or QueueState.NeedsAnswer;
        }
    }
}
