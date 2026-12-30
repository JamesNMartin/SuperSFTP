using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;

namespace SuperSFTP.Automation;

/// <summary>The program that Windows starts when a script asks for an object of the library, and that ends when nobody holds one any more.</summary>
internal static class ComServer
{
    private const uint MultiThreaded = 0, LocalServer = 4, MultipleUse = 1, Suspended = 4;
    /// <summary>How long to wait for the first object, and for another after the last.</summary>
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(30), Linger = TimeSpan.FromSeconds(5);

    public static int Run(string[] args)
    {
        // This is how Windows starts it. There is nothing to see for anybody else.
        if (!args.Any(a => a.TrimStart('-', '/').Equals("Embedding", StringComparison.OrdinalIgnoreCase))) return 1;
        _ = Native.CoInitializeEx(0, MultiThreaded);
        var cookies = new List<uint>();
        foreach (var type in typeof(ComServer).Assembly.GetExportedTypes().Where(t => t.GetCustomAttribute<ProgIdAttribute>() != null))
        {
            var factory = ComObject.Pointer(new ClassFactory(type), typeof(IClassFactory).GUID);
            Marshal.ThrowExceptionForHR(Native.CoRegisterClassObject(type.GUID, factory, LocalServer, MultipleUse | Suspended, out var cookie));
            Marshal.Release(factory);
            cookies.Add(cookie);
        }
        Marshal.ThrowExceptionForHR(Native.CoResumeClassObjects());

        var end = Environment.TickCount64 + (long)Patience.TotalMilliseconds;
        while (true)
        {
            Thread.Sleep(1000);
            if (IsBusy()) { end = Environment.TickCount64 + (long)Linger.TotalMilliseconds; continue; }
            if (Environment.TickCount64 < end) continue;
            // Whoever comes from here on gets a new server, except for those who were just faster.
            _ = Native.CoSuspendClassObjects();
            if (!IsBusy()) break;
            _ = Native.CoResumeClassObjects();
        }
        foreach (var cookie in cookies) _ = Native.CoRevokeClassObject(cookie);
        return 0;
    }

    private static bool IsBusy()
    {
        if (ClassFactory.IsLocked) return true;
        if (!ComObject.InUse) return false;
        // Objects that nobody holds count until the garbage collector has found them.
        GC.Collect();
        GC.WaitForPendingFinalizers();
        return ComObject.InUse;
    }
}

[GeneratedComClass]
internal sealed unsafe partial class ClassFactory(Type type) : IClassFactory
{
    private static int _locks;
    public static bool IsLocked => Volatile.Read(ref _locks) > 0;

    public int CreateInstance(nint outer, Guid* id, nint* result)
    {
        if (result == null || id == null) return Result.Pointer;
        *result = 0;
        if (outer != 0) return Result.NoAggregation;
        try
        {
            var created = ComObject.Wrap(Activator.CreateInstance(type)!);
            try { return Marshal.QueryInterface(created, in *id, out *result); }
            finally { Marshal.Release(created); }
        }
        catch (Exception e) { return e.HResult; }
    }

    public int LockServer(int locked)
    {
        if (locked != 0) Interlocked.Increment(ref _locks); else Interlocked.Decrement(ref _locks);
        return Result.Ok;
    }
}
