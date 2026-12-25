using System.Reflection;
using System.Runtime.InteropServices;
using Microsoft.Win32;
using SuperSFTP.Core.Config;

namespace SuperSFTP.Automation;

/// <summary>
/// Offers the classes to scripts and other programs through COM. Windows starts this program for them, so that they
/// need no .NET of their own, and it does not matter whether they have 32 or 64 bits.
/// </summary>
internal static class ComServer
{
    private static readonly (Type Type, Func<object> Create)[] Classes =
    [
        (typeof(Session), () => new Session()), (typeof(SessionOptions), () => new SessionOptions()), (typeof(TransferOptions), () => new TransferOptions()),
        (typeof(FilePermissions), () => new FilePermissions()), (typeof(RemotePathObject), () => new RemotePathObject()),
    ];

    [MTAThread]
    private static int Main(string[] args)
    {
        var command = args.FirstOrDefault()?.TrimStart('-', '/').ToLowerInvariant();
        try
        {
            switch (command)
            {
                case "embedding" or "automation": Serve(); return 0;
                case "register": new Installation().RegisterAutomation(Environment.ProcessPath!); return 0;
                case "unregister": new Installation().UnregisterAutomation(Environment.ProcessPath!); return 0;
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException or COMException) { Show(e.Message, 0x10); return 1; }
        Show("""
            This program lets scripts and other programs use SuperSFTP. Windows starts it when it is needed.

            SuperSFTP.Automation.exe /register
            SuperSFTP.Automation.exe /unregister
            """, 0x40);
        return 2;
    }

    // There is no window to put the text in, and whoever starts the program by hand should see something.
    private static void Show(string text, uint icon) => MessageBox(0, text, "SuperSFTP", icon);

    private static void Serve()
    {
        Session.ForHandlers = Dispatcher.ForClient;
        var cookies = new List<uint>();
        foreach (var (type, create) in Classes)
        {
            var id = type.GUID;
            Marshal.ThrowExceptionForHR(CoRegisterClassObject(ref id, new Factory(create), 4 /* local server */, 1 | 4 /* many clients, suspended */, out var cookie));
            cookies.Add(cookie);
        }
        Marshal.ThrowExceptionForHR(CoResumeClassObjects());
        // COM does not tell when the last client is gone. The collector does: a client's reference keeps an object alive.
        for (var quiet = 0; ;)
        {
            Thread.Sleep(2000);
            GC.Collect();
            GC.WaitForPendingFinalizers();
            quiet = Dispatcher.Count == 0 && !Factory.Locked && Environment.TickCount64 - Factory.LastUse > 10_000 ? quiet + 1 : 0;
            if (quiet < 2) continue;
            // From here on Windows starts a new server for new clients. One may just have come in.
            Marshal.ThrowExceptionForHR(CoSuspendClassObjects());
            if (Dispatcher.Count == 0 && !Factory.Locked) break;
            Marshal.ThrowExceptionForHR(CoResumeClassObjects());
        }
        foreach (var cookie in cookies) _ = CoRevokeClassObject(cookie);
    }

    [ComImport, Guid("00000001-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IClassFactory
    {
        [PreserveSig] int CreateInstance(nint outer, ref Guid iid, out nint result);
        [PreserveSig] int LockServer([MarshalAs(UnmanagedType.Bool)] bool on);
    }

    [ComVisible(true), ClassInterface(ClassInterfaceType.None)]
    private sealed class Factory(Func<object> create) : IClassFactory
    {
        private static long _lastUse = Environment.TickCount64;
        public static long LastUse => Interlocked.Read(ref _lastUse);

        public int CreateInstance(nint outer, ref Guid iid, out nint result)
        {
            result = 0;
            if (outer != 0) return unchecked((int)0x80040110); // CLASS_E_NOAGGREGATION
            Interlocked.Exchange(ref _lastUse, Environment.TickCount64);
            try
            {
                var unknown = Dispatcher.Wrap(create());
                try { return Marshal.QueryInterface(unknown, in iid, out result); }
                finally { Marshal.Release(unknown); }
            }
            catch (Exception e) { return Marshal.GetHRForException(e); }
        }

        private static int _locks;
        public static bool Locked => Volatile.Read(ref _locks) > 0;
        public int LockServer(bool on) { if (on) Interlocked.Increment(ref _locks); else Interlocked.Decrement(ref _locks); return 0; }
    }

    [DllImport("ole32")] private static extern int CoRegisterClassObject(ref Guid clsid, [MarshalAs(UnmanagedType.Interface)] IClassFactory factory, uint context, uint flags, out uint cookie);
    [DllImport("ole32")] private static extern int CoRevokeClassObject(uint cookie);
    [DllImport("ole32")] private static extern int CoResumeClassObjects();
    [DllImport("ole32")] private static extern int CoSuspendClassObjects();
    [DllImport("user32", EntryPoint = "MessageBoxW", CharSet = CharSet.Unicode)] private static extern int MessageBox(nint window, string text, string caption, uint type);
}
