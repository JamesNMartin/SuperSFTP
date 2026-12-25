using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;
using Windows.ApplicationModel.DataTransfer;

namespace SuperSFTP.Ui;

/// <summary>
/// Files that other programs can take, from the clipboard or by dragging, and that are fetched only then.
/// A DataPackage cannot do this: while another program waits for its files, Windows holds up the thread that offered
/// them. That would be the thread of the windows, which the download needs for its progress and questions. So this
/// object lives outside of that thread, and tells Explorer that it may take the files in the background.
/// </summary>
[GeneratedComClass]
internal sealed unsafe partial class FileOffer : FileOffer.IDataObject, FileOffer.IAsyncCapability
{
    private const int Ok = 0, False = 1, NoSuchFormat = unchecked((int)0x80040064), NotSupported = unchecked((int)0x80040003), NotImplemented = unchecked((int)0x80004001), Unexpected = unchecked((int)0x8000FFFF);
    private const ushort HDrop = 15;
    private const uint OnHGlobal = 1, CopyEffect = 1;
    private static readonly StrategyBasedComWrappers Wrappers = new();
    private static readonly ushort PreferredEffect = (ushort)RegisterClipboardFormat("Preferred DropEffect");

    private readonly Lazy<Task<IReadOnlyList<string>>> _paths;
    /// <summary>What Windows itself keeps with a drag, such as its picture.</summary>
    private readonly Dictionary<(ushort Format, int Index), (FormatEtc Etc, StgMedium Medium)> _extra = [];
    private volatile bool _taking;
    private static nint _onClipboard;

    /// <param name="fetch">Runs once, on another thread, when the files are first asked for.</param>
    private FileOffer(Func<Task<IReadOnlyList<string>>> fetch) => _paths = new(() => Task.Run(fetch));

    // ---- Offering ----

    /// <summary>Puts files on the clipboard. The result tells later whether they are still what is on it.</summary>
    public static Task<Func<Task<bool>>> ToClipboardAsync(Func<Task<IReadOnlyList<string>>> fetch) => ClipboardThread.RunAsync<Func<Task<bool>>>(() =>
    {
        // No proxy here: Windows asks in a way that allows no calls to other threads. It asks this one, which has nothing else to do.
        var pointer = new FileOffer(fetch).Pointer();
        try { Marshal.ThrowExceptionForHR(OleSetClipboard(pointer)); }
        finally { Marshal.Release(pointer); }
        var owner = GetClipboardOwner();
        _onClipboard = pointer;
        return () => ClipboardThread.RunAsync(() => GetClipboardOwner() == owner && OleIsCurrentClipboard(pointer) == Ok);
    });

    /// <summary>Lets go of the clipboard when the program ends. The files could not be fetched any more.</summary>
    public static void Withdraw() => ClipboardThread.Stop();

    /// <summary>Puts files into a package for a drag.</summary>
    public static void Fill(DataPackage package, Func<Task<IReadOnlyList<string>>> fetch)
    {
        var pointer = new FileOffer(fetch).Proxy();
        try
        {
            var provider = ((WinRT.IWinRTObject)package).NativeObject.AsInterface<IDataObjectProvider>();
            Marshal.ThrowExceptionForHR(provider.SetDataObject(pointer));
        }
        finally { Marshal.Release(pointer); }
    }

    private nint Pointer()
    {
        var unknown = Wrappers.GetOrCreateComInterfaceForObject(this, CreateComInterfaceFlags.None);
        try { Marshal.ThrowExceptionForHR(Marshal.QueryInterface(unknown, typeof(IDataObject).GUID, out var pointer)); return pointer; }
        finally { Marshal.Release(unknown); }
    }

    /// <summary>A pointer whose calls, also those from other programs, arrive on background threads.</summary>
    private nint Proxy()
    {
        var iid = typeof(IDataObject).GUID;
        var (stream, error) = Task.Run(() =>
        {
            var unknown = Wrappers.GetOrCreateComInterfaceForObject(this, CreateComInterfaceFlags.None);
            try
            {
                var hr = CreateStreamOnHGlobal(0, true, out var s);
                // "Another process on this computer": within the process it would hand out the object itself.
                if (hr >= 0) hr = CoMarshalInterface(s, iid, unknown, 0, 0, 0);
                if (hr >= 0) hr = CoRewind(s);
                return (s, hr);
            }
            finally { Marshal.Release(unknown); }
        }).GetAwaiter().GetResult();
        try
        {
            Marshal.ThrowExceptionForHR(error);
            Marshal.ThrowExceptionForHR(CoUnmarshalInterface(stream, iid, out var pointer));
            return pointer;
        }
        finally { if (stream != 0) Marshal.Release(stream); }
    }

    private static int CoRewind(nint stream)
    {
        var seek = (delegate* unmanaged[Stdcall]<nint, long, uint, ulong*, int>)(*(void***)stream)[5];
        return seek(stream, 0, 0, null);
    }

    // ---- IDataObject ----

    private bool Has(in FormatEtc f)
    {
        if (f.Format is HDrop || f.Format == PreferredEffect) return (f.Medium & OnHGlobal) != 0;
        lock (_extra) return _extra.TryGetValue((f.Format, f.Index), out var e) && (e.Etc.Medium & f.Medium) != 0;
    }

    public int QueryGetData(FormatEtc* f) => Has(*f) ? Ok : NoSuchFormat;

    public int GetData(FormatEtc* f, StgMedium* medium)
    {
        *medium = default;
        if (!Has(*f)) return NoSuchFormat;
        try
        {
            if (f->Format == HDrop)
            {
                var paths = _paths.Value.GetAwaiter().GetResult();
                if (paths.Count == 0) return Unexpected;
                *medium = new() { Kind = OnHGlobal, Handle = DropList(paths) };
                return Ok;
            }
            if (f->Format == PreferredEffect) { var effect = CopyEffect; *medium = new() { Kind = OnHGlobal, Handle = Global(new ReadOnlySpan<byte>(&effect, 4)) }; return Ok; }
            lock (_extra) { var kept = _extra[(f->Format, f->Index)].Medium; return CopyStgMedium(&kept, medium); }
        }
        catch (Exception e) { return e is OperationCanceledException ? unchecked((int)0x800704C7) : Unexpected; } // cancelled by the user
    }

    /// <summary>DROPFILES: a header of 20 bytes, and names that end with zeros.</summary>
    private static nint DropList(IReadOnlyList<string> paths)
    {
        Span<int> head = [20, 0, 0, 0, 1];
        return Global([.. MemoryMarshal.AsBytes(head), .. MemoryMarshal.AsBytes((string.Join('\0', paths) + "\0\0").AsSpan())]);
    }

    private static nint Global(ReadOnlySpan<byte> bytes)
    {
        var handle = GlobalAlloc(0x42, (nuint)bytes.Length); // movable, zeroed
        bytes.CopyTo(new Span<byte>((void*)GlobalLock(handle), bytes.Length));
        GlobalUnlock(handle);
        return handle;
    }

    public int SetData(FormatEtc* f, StgMedium* medium, int release)
    {
        StgMedium kept;
        if (release != 0) kept = *medium;
        else if (CopyStgMedium(medium, &kept) is < 0 and var hr) return hr;
        lock (_extra)
        {
            if (_extra.Remove((f->Format, f->Index), out var old)) ReleaseStgMedium(&old.Medium);
            _extra[(f->Format, f->Index)] = (*f with { Device = 0 }, kept);
        }
        return Ok;
    }

    public int EnumFormatEtc(uint direction, nint* formats)
    {
        *formats = 0;
        if (direction != 1) return NotImplemented;
        List<FormatEtc> all = [new() { Format = HDrop, Aspect = 1, Index = -1, Medium = OnHGlobal }, new() { Format = PreferredEffect, Aspect = 1, Index = -1, Medium = OnHGlobal }];
        lock (_extra) all.AddRange(_extra.Values.Select(e => e.Etc));
        fixed (FormatEtc* first = CollectionsMarshal.AsSpan(all)) return SHCreateStdEnumFmtEtc((uint)all.Count, first, formats);
    }

    public int GetDataHere(FormatEtc* f, StgMedium* medium) => NotImplemented;
    public int GetCanonicalFormatEtc(FormatEtc* from, FormatEtc* to) { *to = *from; to->Device = 0; return 0x00040130; } // the same format
    public int DAdvise(FormatEtc* f, uint flags, nint sink, uint* connection) { *connection = 0; return NotSupported; }
    public int DUnadvise(uint connection) => NotSupported;
    public int EnumDAdvise(nint* found) { *found = 0; return NotSupported; }

    // ---- Taking the files in the background ----

    public int SetAsyncMode(int on) => Ok;
    public int GetAsyncMode(int* on) { *on = 1; return Ok; }
    public int StartOperation(nint context) { _taking = true; return Ok; }
    public int InOperation(int* taking) { *taking = _taking ? 1 : 0; return Ok; }
    public int EndOperation(int result, nint context, uint effects) { _taking = false; return Ok; }

    ~FileOffer() { foreach (var (_, m) in _extra.Values) { var medium = m; ReleaseStgMedium(&medium); } }

    // ---- A thread for the clipboard ----

    private static class ClipboardThread
    {
        private const uint Wake = 0x8001, Quit = 0x12;
        private static readonly ConcurrentQueue<Action> Work = new();
        private static readonly Lock Gate = new();
        private static uint _id;
        private static Thread? _thread;

        public static Task<T> RunAsync<T>(Func<T> action)
        {
            var done = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
            Work.Enqueue(() => { try { done.SetResult(action()); } catch (Exception e) { done.SetException(e); } });
            lock (Gate)
            {
                if (_thread == null)
                {
                    using var ready = new ManualResetEventSlim();
                    _thread = new Thread(() => Loop(ready)) { IsBackground = true, Name = "Clipboard" };
                    _thread.SetApartmentState(ApartmentState.STA);
                    _thread.Start();
                    ready.Wait();
                }
                PostThreadMessage(_id, Wake, 0, 0);
            }
            return done.Task;
        }

        public static void Stop()
        {
            lock (Gate) { if (_thread == null) return; PostThreadMessage(_id, Quit, 0, 0); _thread.Join(1000); _thread = null; }
        }

        private static void Loop(ManualResetEventSlim ready)
        {
            _ = OleInitialize(0);
            PeekMessage(out _, 0, 0, 0, 0); // makes the queue
            _id = GetCurrentThreadId();
            ready.Set();
            while (GetMessage(out var message, 0, 0, 0) > 0)
            {
                if (message.Window == 0 && message.Id == Wake) while (Work.TryDequeue(out var work)) work();
                else DispatchMessage(message);
            }
            if (OleIsCurrentClipboard(_onClipboard) == Ok) _ = OleSetClipboard(0);
            OleUninitialize();
        }
    }

    // ---- Interop ----

    [StructLayout(LayoutKind.Sequential)] public struct FormatEtc { public ushort Format; public nint Device; public uint Aspect; public int Index; public uint Medium; }
    [StructLayout(LayoutKind.Sequential)] public struct StgMedium { public uint Kind; public nint Handle, Owner; }
    [StructLayout(LayoutKind.Sequential)] private struct Message { public nint Window; public uint Id; public nint WParam, LParam; public uint Time; public int X, Y, Private; }

    [GeneratedComInterface, Guid("0000010e-0000-0000-C000-000000000046")]
    internal partial interface IDataObject
    {
        [PreserveSig] int GetData(FormatEtc* f, StgMedium* medium);
        [PreserveSig] int GetDataHere(FormatEtc* f, StgMedium* medium);
        [PreserveSig] int QueryGetData(FormatEtc* f);
        [PreserveSig] int GetCanonicalFormatEtc(FormatEtc* from, FormatEtc* to);
        [PreserveSig] int SetData(FormatEtc* f, StgMedium* medium, int release);
        [PreserveSig] int EnumFormatEtc(uint direction, nint* formats);
        [PreserveSig] int DAdvise(FormatEtc* f, uint flags, nint sink, uint* connection);
        [PreserveSig] int DUnadvise(uint connection);
        [PreserveSig] int EnumDAdvise(nint* found);
    }

    [GeneratedComInterface, Guid("3D8B0590-F691-11d2-8EA9-006097DF5BD4")]
    internal partial interface IAsyncCapability
    {
        [PreserveSig] int SetAsyncMode(int on);
        [PreserveSig] int GetAsyncMode(int* on);
        [PreserveSig] int StartOperation(nint context);
        [PreserveSig] int InOperation(int* taking);
        [PreserveSig] int EndOperation(int result, nint context, uint effects);
    }

    [ComImport, Guid("3D25F6D6-4B2A-433c-9184-7C33AD35D001"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDataObjectProvider
    {
        [PreserveSig] int GetDataObject(out nint data);
        [PreserveSig] int SetDataObject(nint data);
    }

    [LibraryImport("ole32")] private static partial int OleInitialize(nint reserved);
    [LibraryImport("ole32")] private static partial void OleUninitialize();
    [LibraryImport("ole32")] private static partial int OleSetClipboard(nint data);
    [LibraryImport("ole32")] private static partial int OleIsCurrentClipboard(nint data);
    [LibraryImport("ole32")] private static partial int CreateStreamOnHGlobal(nint memory, [MarshalAs(UnmanagedType.Bool)] bool delete, out nint stream);
    [LibraryImport("ole32")] private static partial int CoMarshalInterface(nint stream, in Guid iid, nint unknown, uint destination, nint context, uint flags);
    [LibraryImport("ole32")] private static partial int CoUnmarshalInterface(nint stream, in Guid iid, out nint pointer);
    [LibraryImport("ole32")] private static partial void ReleaseStgMedium(StgMedium* medium);
    [LibraryImport("urlmon")] private static partial int CopyStgMedium(StgMedium* from, StgMedium* to);
    [LibraryImport("shell32")] private static partial int SHCreateStdEnumFmtEtc(uint count, FormatEtc* formats, nint* result);
    [LibraryImport("user32", EntryPoint = "RegisterClipboardFormatW", StringMarshalling = StringMarshalling.Utf16)] private static partial uint RegisterClipboardFormat(string name);
    [LibraryImport("user32", EntryPoint = "GetMessageW")] private static partial int GetMessage(out Message message, nint window, uint first, uint last);
    [LibraryImport("user32", EntryPoint = "PeekMessageW")] private static partial int PeekMessage(out Message message, nint window, uint first, uint last, uint remove);
    [LibraryImport("user32", EntryPoint = "DispatchMessageW")] private static partial nint DispatchMessage(in Message message);
    [LibraryImport("user32", EntryPoint = "PostThreadMessageW")] private static partial int PostThreadMessage(uint thread, uint message, nint w, nint l);
    [LibraryImport("user32")] private static partial nint GetClipboardOwner();
    [LibraryImport("kernel32")] private static partial uint GetCurrentThreadId();
    [LibraryImport("kernel32")] private static partial nint GlobalAlloc(uint flags, nuint size);
    [LibraryImport("kernel32")] private static partial nint GlobalLock(nint handle);
    [LibraryImport("kernel32")] private static partial int GlobalUnlock(nint handle);
}
