using System.Runtime.InteropServices;

namespace SuperSFTP.Ui;

internal static partial class Native
{
    public const uint ShgfiIcon = 0x100, ShgfiTypeName = 0x400, ShgfiSmall = 0x1, ShgfiLarge = 0, ShgfiUseAttributes = 0x10;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct ShFileInfo
    {
        public nint Icon;
        public int IconIndex;
        public uint Attributes;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string DisplayName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 80)] public string TypeName;
    }

    [DllImport("shell32", CharSet = CharSet.Unicode)] public static extern nint SHGetFileInfo(string path, uint attributes, ref ShFileInfo info, uint size, uint flags);
    [DllImport("shell32", CharSet = CharSet.Unicode)] [return: MarshalAs(UnmanagedType.Bool)] public static extern bool SHObjectProperties(nint owner, uint type, string path, string? page);
    [LibraryImport("user32")] [return: MarshalAs(UnmanagedType.Bool)] public static partial bool DestroyIcon(nint icon);
    [LibraryImport("user32")] [return: MarshalAs(UnmanagedType.Bool)] public static partial bool DrawIconEx(nint dc, int x, int y, nint icon, int width, int height, uint step, nint brush, uint flags);
    [LibraryImport("gdi32")] public static partial nint CreateCompatibleDC(nint dc);
    [LibraryImport("gdi32")] [return: MarshalAs(UnmanagedType.Bool)] public static partial bool DeleteDC(nint dc);
    [LibraryImport("gdi32")] public static partial nint SelectObject(nint dc, nint obj);
    [LibraryImport("gdi32")] [return: MarshalAs(UnmanagedType.Bool)] public static partial bool DeleteObject(nint obj);

    [StructLayout(LayoutKind.Sequential)]
    public struct BitmapInfoHeader { public int Size, Width, Height; public short Planes, BitCount; public int Compression, SizeImage, XPels, YPels, Used, Important; }
    [LibraryImport("gdi32")] public static partial nint CreateDIBSection(nint dc, ref BitmapInfoHeader info, uint usage, out nint bits, nint section, uint offset);

    [LibraryImport("user32", EntryPoint = "SetWindowLongPtrW")] public static partial nint SetWindowLongPtr(nint window, int index, nint value);
    [LibraryImport("user32")] public static partial uint GetDpiForWindow(nint window);
    [LibraryImport("user32")] [return: MarshalAs(UnmanagedType.Bool)] public static partial bool MessageBeep(uint type);
    [LibraryImport("user32")] [return: MarshalAs(UnmanagedType.Bool)] public static partial bool SetForegroundWindow(nint window);
    [LibraryImport("user32")] public static partial nint GetForegroundWindow();
    [LibraryImport("powrprof")] [return: MarshalAs(UnmanagedType.U1)] public static partial bool SetSuspendState([MarshalAs(UnmanagedType.U1)] bool hibernate, [MarshalAs(UnmanagedType.U1)] bool force, [MarshalAs(UnmanagedType.U1)] bool disableWake);
    [LibraryImport("kernel32")] public static partial uint SetThreadExecutionState(uint flags);

    public delegate nint SubclassProc(nint window, uint message, nint wParam, nint lParam, nuint id, nint data);
    [DllImport("comctl32")] [return: MarshalAs(UnmanagedType.Bool)] public static extern bool SetWindowSubclass(nint window, SubclassProc proc, nuint id, nint data);
    [DllImport("comctl32")] public static extern nint DefSubclassProc(nint window, uint message, nint wParam, nint lParam);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct NotifyIconData
    {
        public int Size;
        public nint Window;
        public int Id;
        public uint Flags, CallbackMessage;
        public nint Icon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Tip;
        public uint State, StateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string Info;
        public uint Version;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string InfoTitle;
        public uint InfoFlags;
        public Guid Guid;
        public nint BalloonIcon;
    }
    [DllImport("shell32", CharSet = CharSet.Unicode)] [return: MarshalAs(UnmanagedType.Bool)] public static extern bool Shell_NotifyIcon(uint message, ref NotifyIconData data);
    [LibraryImport("user32", EntryPoint = "RegisterWindowMessageW", StringMarshalling = StringMarshalling.Utf16)] public static partial uint RegisterWindowMessage(string name);
    [LibraryImport("user32", EntryPoint = "LoadImageW", StringMarshalling = StringMarshalling.Utf16)] public static partial nint LoadImage(nint instance, string name, uint type, int width, int height, uint flags);
    [DllImport("user32")] [return: MarshalAs(UnmanagedType.Bool)] public static extern bool GetCursorPos(out Windows.Graphics.PointInt32 point);
    [LibraryImport("user32")] public static partial int GetSystemMetrics(int index);

    public const int GwlpHwndParent = -8;
}
