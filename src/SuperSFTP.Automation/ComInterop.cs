using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;

namespace SuperSFTP.Automation;

// The interfaces of COM that the server offers or uses. Their numbers and the order of their methods are those of Windows.

[GeneratedComInterface, Guid("00020400-0000-0000-C000-000000000046")]
internal unsafe partial interface IDispatch
{
    [PreserveSig] int GetTypeInfoCount(uint* count);
    [PreserveSig] int GetTypeInfo(uint index, uint locale, nint* info);
    [PreserveSig] int GetIDsOfNames(Guid* reserved, char** names, uint count, uint locale, int* ids);
    [PreserveSig] int Invoke(int id, Guid* reserved, uint locale, ushort flags, DispatchParameters* parameters, Variant* result, ExceptionInfo* exception, uint* wrongArgument);
}

[GeneratedComInterface, Guid("00020404-0000-0000-C000-000000000046")]
internal unsafe partial interface IEnumVariant
{
    [PreserveSig] int Next(uint count, Variant* items, uint* fetched);
    [PreserveSig] int Skip(uint count);
    [PreserveSig] int Reset();
    [PreserveSig] int Clone(nint* copy);
}

[GeneratedComInterface, Guid("00000001-0000-0000-C000-000000000046")]
internal unsafe partial interface IClassFactory
{
    [PreserveSig] int CreateInstance(nint outer, Guid* id, nint* result);
    [PreserveSig] int LockServer(int locked);
}

/// <summary>The arguments stand in reverse order, and those with names come first.</summary>
[StructLayout(LayoutKind.Sequential)]
internal unsafe struct DispatchParameters
{
    public Variant* Arguments;
    public int* NamedIds;
    public uint Count, NamedCount;
}

[StructLayout(LayoutKind.Sequential)]
internal struct ExceptionInfo
{
    public ushort Code, Reserved;
    public nint Source, Description, HelpFile;
    public uint HelpContext;
    public nint Reserved2, FillIn;
    public int Result;
}

internal static class Result
{
    public const int Ok = 0, False = 1, Pointer = unchecked((int)0x80004003), NoInterface = unchecked((int)0x80004002), NoAggregation = unchecked((int)0x80040110),
        MemberNotFound = unchecked((int)0x80020003), ParameterNotFound = unchecked((int)0x80020004), TypeMismatch = unchecked((int)0x80020005), UnknownName = unchecked((int)0x80020006),
        Exception = unchecked((int)0x80020009), BadIndex = unchecked((int)0x8002000B), BadParameterCount = unchecked((int)0x8002000E), ParameterNotOptional = unchecked((int)0x8002000F);
}

/// <summary>Ends a call with a code instead of a message.</summary>
internal sealed class DispatchException(int result, int argument = 0) : Exception
{
    public int Result { get; } = result;
    /// <summary>Counted from the first.</summary>
    public int Argument { get; } = argument;
}

/// <summary>A value as COM passes it.</summary>
[StructLayout(LayoutKind.Sequential)]
internal unsafe struct Variant
{
    public const ushort Empty = 0, Null = 1, Int16 = 2, Int32 = 3, Single = 4, Double = 5, Currency = 6, Date = 7, Text = 8, Dispatch = 9, Error = 10, Boolean = 11, Any = 12,
        Unknown = 13, Decimal = 14, SByte = 16, Byte = 17, UInt16 = 18, UInt32 = 19, Int64 = 20, UInt64 = 21, Int = 22, UInt = 23, Void = 24, Array = 0x2000, ByReference = 0x4000;

    public ushort Type;
    private readonly ushort _reserved1, _reserved2, _reserved3;
    public long Data;
    private readonly nint _second;

    /// <summary>The value for .NET. An argument that was left out is <see cref="Missing"/>.</summary>
    public static object? Read(Variant* variant)
    {
        var type = variant->Type;
        var at = &variant->Data;
        if ((type & Array) != 0) throw new DispatchException(Result.TypeMismatch);
        if ((type & ByReference) != 0)
        {
            type &= unchecked((ushort)~ByReference);
            at = (long*)*at;
            if (at == null) throw new DispatchException(Result.TypeMismatch);
            if (type == Any) return Read((Variant*)at);
        }
        switch (type)
        {
            case Empty or Null: return null;
            case Int16: return *(short*)at;
            case Int32 or Int: return *(int*)at;
            case Single: return *(float*)at;
            case Double: return *(double*)at;
            case Currency: return *at / 10000m;
            case Date: return DateTime.FromOADate(*(double*)at);
            case Text: return *(nint*)at == 0 ? "" : Marshal.PtrToStringBSTR(*(nint*)at);
            case Boolean: return *(short*)at != 0;
            case SByte: return *(sbyte*)at;
            case Byte: return *(byte*)at;
            case UInt16: return *(ushort*)at;
            case UInt32 or UInt: return *(uint*)at;
            case Int64: return *at;
            case UInt64: return *(ulong*)at;
            case Dispatch or Unknown: return ComObject.Unwrap(*(nint*)at);
            case Error: return *(int*)at == Result.ParameterNotFound ? Missing.Value : throw new DispatchException(Result.TypeMismatch);
            case Decimal:
                // It takes the place of the whole variant, whose type stands in bytes that it does not use.
                var bits = (type == variant->Type ? (int*)variant : (int*)at);
                return new decimal([bits[2], bits[3], bits[1], bits[0] & ~0xFFFF]);
            default: throw new DispatchException(Result.TypeMismatch);
        }
    }

    /// <param name="declared">What the member returns, which decides what null becomes.</param>
    public static void Write(Variant* variant, object? value, Type declared)
    {
        *variant = default;
        switch (value)
        {
            case null when declared == typeof(void): break;
            case null: variant->Type = declared == typeof(string) ? Text : Dispatch; break;
            case string text: (variant->Type, variant->Data) = (Text, Marshal.StringToBSTR(text)); break;
            case char one: (variant->Type, variant->Data) = (Text, Marshal.StringToBSTR(one.ToString())); break;
            case bool on: (variant->Type, *(short*)&variant->Data) = (Boolean, (short)(on ? -1 : 0)); break;
            case int number: (variant->Type, *(int*)&variant->Data) = (Int32, number); break;
            case Enum choice: (variant->Type, *(int*)&variant->Data) = (Int32, Convert.ToInt32(choice)); break;
            case long number: (variant->Type, variant->Data) = (Int64, number); break;
            case double real: (variant->Type, *(double*)&variant->Data) = (Double, real); break;
            case DateTime time: (variant->Type, *(double*)&variant->Data) = (Date, time.ToOADate()); break;
            case byte[] bytes: (variant->Type, variant->Data) = (Array | Byte, NewArray(bytes)); break;
            case ComEnumerator items: (variant->Type, variant->Data) = (Unknown, ComObject.Pointer(items, typeof(IEnumVariant).GUID)); break;
            default: (variant->Type, variant->Data) = (Dispatch, ComObject.Wrap(value)); break;
        }
    }

    private static nint NewArray(byte[] bytes)
    {
        var array = Native.SafeArrayCreateVector(Byte, 0, (uint)bytes.Length);
        if (array == 0) throw new OutOfMemoryException();
        Marshal.ThrowExceptionForHR(Native.SafeArrayAccessData(array, out var data));
        Marshal.Copy(bytes, 0, data, bytes.Length);
        Marshal.ThrowExceptionForHR(Native.SafeArrayUnaccessData(array));
        return array;
    }

    /// <summary>What a member of this type is called in descriptions. Choices can be given as text, too, so they are anything.</summary>
    public static ushort TypeOf(Type type) =>
        type == typeof(void) ? Void : type == typeof(string) || type == typeof(char) ? Text : type == typeof(bool) ? Boolean : type == typeof(int) ? Int32 : type == typeof(long) ? Int64
        : type == typeof(double) ? Double : type == typeof(DateTime) ? Date : type.IsEnum || type == typeof(byte[]) || type == typeof(object) ? Any : Dispatch;
}

internal static partial class Native
{
    [LibraryImport("ole32")] public static partial int CoInitializeEx(nint reserved, uint kind);
    [LibraryImport("ole32")] public static partial int CoRegisterClassObject(in Guid id, nint factory, uint context, uint flags, out uint cookie);
    [LibraryImport("ole32")] public static partial int CoRevokeClassObject(uint cookie);
    [LibraryImport("ole32")] public static partial int CoResumeClassObjects();
    [LibraryImport("ole32")] public static partial int CoSuspendClassObjects();
    [LibraryImport("oleaut32")] public static unsafe partial int VariantClear(Variant* variant);
    [LibraryImport("oleaut32")] public static partial nint SafeArrayCreateVector(ushort type, int first, uint count);
    [LibraryImport("oleaut32")] public static partial int SafeArrayAccessData(nint array, out nint data);
    [LibraryImport("oleaut32")] public static partial int SafeArrayUnaccessData(nint array);
    [LibraryImport("oleaut32", StringMarshalling = StringMarshalling.Utf16)] public static partial int CreateTypeLib2(int system, string file, out nint library);
    [LibraryImport("oleaut32")] public static partial int LoadRegTypeLib(in Guid id, ushort major, ushort minor, uint locale, out nint library);
}
