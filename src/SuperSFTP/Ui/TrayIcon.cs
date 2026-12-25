using System.Runtime.InteropServices;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using SuperSFTP.Main;

namespace SuperSFTP.Ui;

/// <summary>The icon in the notification area while the main window is hidden.</summary>
/// <remarks>Windows offers this only through its old API. The menu is an ordinary flyout, held by an invisible window at the pointer.</remarks>
public sealed partial class TrayIcon : IDisposable
{
    private const uint Message = 0x8000 + 77, LeftUp = 0x202, DoubleClick = 0x203, ContextMenu = 0x7B, KeySelect = 0x401;
    private readonly MainWindow _main;
    private readonly Func<IEnumerable<MenuFlyoutItemBase>> _menu;
    private readonly Native.SubclassProc _proc; // Windows holds no reference that the garbage collector sees
    private readonly uint _taskbarCreated = Native.RegisterWindowMessage("TaskbarCreated");
    private Native.NotifyIconData _data;
    private bool _shown;

    public TrayIcon(MainWindow main, Func<IEnumerable<MenuFlyoutItemBase>> menu)
    {
        (_main, _menu, _proc) = (main, menu, OnMessage);
        Native.SetWindowSubclass(main.Handle, _proc, 77, 0);
        var size = Native.GetSystemMetrics(49); // small icon
        _data = new() { Size = Marshal.SizeOf<Native.NotifyIconData>(), Window = main.Handle, Id = 1, Flags = 1 | 2 | 4 | 0x80, CallbackMessage = Message, Icon = Native.LoadImage(0, Path.Combine(AppContext.BaseDirectory, "Assets", "app.ico"), 1, size, size, 0x10), Tip = "", Info = "", InfoTitle = "", Version = 4 };
    }

    public void Show(string tip)
    {
        _data.Tip = tip.Length > 127 ? tip[..127] : tip;
        // Without an icon the hidden window could not be brought back.
        if (!_shown && !Native.Shell_NotifyIcon(0, ref _data)) { _main.Restore(); return; }
        Native.Shell_NotifyIcon(4, ref _data);
        _shown = true;
    }

    public void Hide() { if (_shown) Native.Shell_NotifyIcon(2, ref _data); _shown = false; }

    private nint OnMessage(nint window, uint message, nint wParam, nint lParam, nuint id, nint data)
    {
        if (message == Message)
        {
            switch ((uint)lParam & 0xFFFF)
            {
                case LeftUp or DoubleClick or KeySelect: _main.DispatcherQueue.TryEnqueue(_main.Restore); break;
                case ContextMenu: _main.DispatcherQueue.TryEnqueue(ShowMenu); break;
            }
            return 0;
        }
        // Explorer has restarted and forgotten all icons.
        if (message == _taskbarCreated && _shown) { _shown = false; Show(_data.Tip); }
        return Native.DefSubclassProc(window, message, wParam, lParam);
    }

    private void ShowMenu()
    {
        Native.GetCursorPos(out var at);
        var root = new Grid { RequestedTheme = Theme.Current };
        var host = new Window { Content = root };
        var presenter = OverlappedPresenter.CreateForContextMenu();
        presenter.SetBorderAndTitleBar(false, false);
        presenter.IsAlwaysOnTop = true;
        host.AppWindow.SetPresenter(presenter);
        host.AppWindow.IsShownInSwitchers = false;
        host.AppWindow.MoveAndResize(new(at.X, at.Y, 1, 1));
        var flyout = new MenuFlyout { ShouldConstrainToRootBounds = false };
        foreach (var item in _menu()) flyout.Items.Add(item);
        var closed = false;
        void Close() { if (closed) return; closed = true; host.Close(); }
        flyout.Closed += (_, _) => _main.DispatcherQueue.TryEnqueue(Close);
        host.Activated += (_, e) => { if (e.WindowActivationState == WindowActivationState.Deactivated) flyout.Hide(); };
        root.Loaded += (_, _) => flyout.ShowAt(root, new FlyoutShowOptions { Placement = FlyoutPlacementMode.TopEdgeAlignedLeft });
        host.Activate();
        Native.SetForegroundWindow(WinRT.Interop.WindowNative.GetWindowHandle(host));
    }

    public void Dispose() { Hide(); if (_data.Icon != 0) Native.DestroyIcon(_data.Icon); _data.Icon = 0; }
}
