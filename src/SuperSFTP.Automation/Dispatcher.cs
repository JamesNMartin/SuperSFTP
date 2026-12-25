using System.Collections;
using System.Collections.Concurrent;
using System.Globalization;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;

namespace SuperSFTP.Automation;

[GeneratedComInterface, Guid("00020400-0000-0000-C000-000000000046")]
internal unsafe partial interface IDispatch
{
    [PreserveSig] int GetTypeInfoCount(uint* count);
    [PreserveSig] int GetTypeInfo(uint index, uint culture, nint* info);
    [PreserveSig] int GetIDsOfNames(Guid* reserved, char** names, uint count, uint culture, int* ids);
    [PreserveSig] int Invoke(int id, Guid* reserved, uint culture, ushort flags, DispatchParameters* parameters, Variant* result, ExceptionInfo* exception, uint* argument);
}

[GeneratedComInterface, Guid("00020404-0000-0000-C000-000000000046")]
internal unsafe partial interface IEnumVariant
{
    [PreserveSig] int Next(uint count, Variant* items, uint* fetched);
    [PreserveSig] int Skip(uint count);
    [PreserveSig] int Reset();
    [PreserveSig] int Clone(nint* copy);
}

/// <summary>The VARIANT of COM; only what is needed to look inside.</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct Variant
{
    public ushort Type;
    private ushort _a, _b, _c;
    public nint Value;
    private nint _d;
}

[StructLayout(LayoutKind.Sequential)] internal unsafe struct DispatchParameters { public Variant* Arguments; public int* Named; public uint Count, NamedCount; }
[StructLayout(LayoutKind.Sequential)] internal struct ExceptionInfo { public ushort Code, Reserved; public nint Source, Description, HelpFile; public uint HelpContext; public nint Reserved2, Deferred; public int Result; }

/// <summary>
/// Shows an object to COM clients that find members by their names, as scripts do. .NET can do this too, but
/// it refers to a type library that has to be registered.
/// </summary>
[GeneratedComClass]
internal sealed unsafe partial class Dispatcher : IDispatch
{
    private const int UnknownName = unchecked((int)0x80020006), MemberNotFound = unchecked((int)0x80020003), NoNamed = unchecked((int)0x80020007), Mismatch = unchecked((int)0x80020005),
        BadCount = unchecked((int)0x8002000E), Failed = unchecked((int)0x80020009), BadIndex = unchecked((int)0x8002000B), NotOptional = unchecked((int)0x8002000F);
    private const int Default = 0, Enumerate = -4, PropertyValue = -3;
    private const ushort Method = 1, Get = 2, Put = 4, PutReference = 8;

    private static readonly StrategyBasedComWrappers Wrappers = new();
    private static readonly ConditionalWeakTable<object, Dispatcher> Known = [];
    private static int _count;
    /// <summary>How many objects clients still hold, as far as the garbage collector has found out.</summary>
    public static int Count => Volatile.Read(ref _count);

    private readonly object _target;
    private readonly Members _members;

    private Dispatcher(object target)
    {
        (_target, _members) = (target, Members.Of(target.GetType()));
        Interlocked.Increment(ref _count);
    }
    ~Dispatcher() => Interlocked.Decrement(ref _count);

    // ---- Between COM and .NET ----

    /// <summary>A pointer to IUnknown that the caller has to release.</summary>
    public static nint Wrap(object target) => Wrappers.GetOrCreateComInterfaceForObject(Known.GetValue(target, t => new(t)), CreateComInterfaceFlags.None);

    private static bool IsOurs(Type type) => type.IsClass && type.Assembly == typeof(Dispatcher).Assembly;

    /// <summary>What to hand to an object of a client, such as the handler of an event.</summary>
    public static object ForClient(object value)
    {
        var pointer = Wrap(value);
        try { return Marshal.GetObjectForIUnknown(pointer); }
        finally { Marshal.Release(pointer); }
    }

    private static object? Read(Variant* v)
    {
        while (v->Type == (0x4000 | (ushort)VarEnum.VT_VARIANT)) v = (Variant*)v->Value;
        if (v->Type == (ushort)VarEnum.VT_ERROR) return Type.Missing;
        var kind = (VarEnum)(v->Type & 0xFFF);
        if (kind is VarEnum.VT_DISPATCH or VarEnum.VT_UNKNOWN && (v->Type & 0x2000) == 0)
        {
            var pointer = (v->Type & 0x4000) != 0 ? *(nint*)v->Value : v->Value;
            if (pointer == 0) return null;
            // One of our own that comes back.
            if (ComWrappers.TryGetObject(pointer, out var known) && known is Dispatcher dispatcher) return dispatcher._target;
        }
        return Marshal.GetObjectForNativeVariant((nint)v);
    }

    private static void Write(object? value, Type type, Variant* to)
    {
        if (to == null) return;
        *to = default;
        switch (value)
        {
            // Nothing, so that scripts can ask for it.
            case null when IsOurs(type): to->Type = (ushort)VarEnum.VT_DISPATCH; break;
            case null: break;
            case Enum: Marshal.GetNativeVariantForObject(Convert.ToInt32(value, CultureInfo.InvariantCulture), (nint)to); break;
            case char c: Marshal.GetNativeVariantForObject((ushort)c, (nint)to); break;
            case DateTime { Year: < 100 }: break; // before what COM knows: none
            case var _ when IsOurs(value.GetType()):
                var unknown = Wrap(value);
                try { Marshal.ThrowExceptionForHR(Marshal.QueryInterface(unknown, typeof(IDispatch).GUID, out var dispatch)); (to->Type, to->Value) = ((ushort)VarEnum.VT_DISPATCH, dispatch); }
                finally { Marshal.Release(unknown); }
                break;
            default: Marshal.GetNativeVariantForObject(value, (nint)to); break;
        }
    }

    private static object? Coerce(object? value, Type type)
    {
        type = Nullable.GetUnderlyingType(type) ?? type;
        if (value is null or DBNull) return type.IsValueType ? throw new InvalidCastException() : null;
        if (type.IsInstanceOfType(value)) return value;
        if (type.IsEnum) return value is string name ? Enum.Parse(type, name, true) : Enum.ToObject(type, Convert.ToInt32(value, CultureInfo.InvariantCulture));
        return Convert.ChangeType(value, type, CultureInfo.InvariantCulture);
    }

    // ---- Members ----

    /// <summary>The members of a class by name and number. Those with [ComVisible(false)] have parameters that scripts cannot give.</summary>
    private sealed class Members
    {
        private static readonly ConcurrentDictionary<Type, Members> All = new();
        public static Members Of(Type type) => All.GetOrAdd(type, t => new(t));

        private readonly Dictionary<string, int> _ids = new(StringComparer.OrdinalIgnoreCase);
        private readonly List<MemberInfo> _list = [];

        private Members(Type type)
        {
            foreach (var member in type.GetMembers(BindingFlags.Public | BindingFlags.Instance | BindingFlags.FlattenHierarchy))
            {
                if (member is not (PropertyInfo or MethodInfo { IsSpecialName: false }) || member.GetCustomAttribute<ComVisibleAttribute>() is { Value: false }) continue;
                if (member.DeclaringType == typeof(object) && member.Name != nameof(ToString)) continue;
                // Those of a derived class come first and hide the others.
                if (!_ids.TryAdd(member.Name, _list.Count + 1)) continue;
                _list.Add(member);
            }
        }

        public IReadOnlyList<MemberInfo> List => _list;
        public int? Find(string name) => _ids.TryGetValue(name, out var id) ? id : null;
        public MemberInfo? this[int id] => id == Default ? this[Find("Item") ?? Find(nameof(ToString)) ?? -1] : id > 0 && id <= _list.Count ? _list[id - 1] : null;
    }

    public int GetTypeInfoCount(uint* count) { *count = 1; return 0; }

    public int GetTypeInfo(uint index, uint culture, nint* info)
    {
        *info = 0;
        if (index != 0) return BadIndex;
        try { *info = TypeDescriptions.Get(_target.GetType(), _members.List); return 0; }
        catch (Exception e) { return Marshal.GetHRForException(e); }
    }

    public int GetIDsOfNames(Guid* reserved, char** names, uint count, uint culture, int* ids)
    {
        for (var i = 0; i < count; i++) ids[i] = -1;
        if (count == 0 || _members.Find(new string(names[0])) is not { } id) return UnknownName;
        ids[0] = id;
        // More names are those of parameters, which have to be given in their order.
        return count == 1 ? 0 : UnknownName;
    }

    public int Invoke(int id, Guid* reserved, uint culture, ushort flags, DispatchParameters* parameters, Variant* result, ExceptionInfo* exception, uint* argument)
    {
        try
        {
            if (result != null) *result = default;
            var put = (flags & (Put | PutReference)) != 0;
            if (parameters->NamedCount > 0 && !(put && parameters->NamedCount == 1 && parameters->Named[0] == PropertyValue)) return NoNamed;
            if (id == Enumerate)
            {
                if (_target is not IEnumerable list) return MemberNotFound;
                if (result != null) (result->Type, result->Value) = ((ushort)VarEnum.VT_UNKNOWN, Wrappers.GetOrCreateComInterfaceForObject(new Enumerator(list), CreateComInterfaceFlags.None));
                return 0;
            }
            // They arrive in reverse order.
            var arguments = new object?[parameters->Count];
            for (var i = 0; i < arguments.Length; i++) arguments[i] = Read(parameters->Arguments + (arguments.Length - 1 - i));
            return Call(_target, _members, id, put, arguments, result);
        }
        catch (Exception e)
        {
            if (e is TargetInvocationException { InnerException: { } inner }) e = inner;
            else if (e is InvalidCastException or FormatException or OverflowException) return Mismatch;
            if (exception != null)
                *exception = new() { Source = Marshal.StringToBSTR("SuperSFTP"), Description = Marshal.StringToBSTR(e.Message), Result = e.HResult < 0 ? e.HResult : unchecked((int)0x80004005) };
            return Failed;
        }
    }

    private static int Call(object target, Members members, int id, bool put, object?[] arguments, Variant* result)
    {
        switch (members[id])
        {
            case PropertyInfo p when put:
                if (p.SetMethod is not { IsPublic: true }) return MemberNotFound;
                if (arguments.Length != 1) return BadCount;
                p.SetMethod.Invoke(target, [Coerce(arguments[0], p.PropertyType)]);
                return 0;
            case MethodInfo when put: return MemberNotFound;
            case PropertyInfo { GetMethod: { } get } p:
                // "result.Transfers(0)" means the item 0 of the list.
                if (arguments.Length > 0 && p.GetIndexParameters().Length == 0)
                    return get.Invoke(target, null) is { } inner && IsOurs(inner.GetType()) ? Call(inner, Members.Of(inner.GetType()), Default, false, arguments, result) : BadCount;
                return Run(get);
            case MethodInfo m: return Run(m);
            default: return MemberNotFound;
        }

        int Run(MethodInfo method)
        {
            var parameters = method.GetParameters();
            if (arguments.Length > parameters.Length) return BadCount;
            var values = new object?[parameters.Length];
            for (var i = 0; i < values.Length; i++)
            {
                if (i < arguments.Length && arguments[i] != Type.Missing) values[i] = Coerce(arguments[i], parameters[i].ParameterType);
                else if (parameters[i].HasDefaultValue) values[i] = parameters[i].ParameterType.IsEnum ? Enum.ToObject(parameters[i].ParameterType, parameters[i].DefaultValue!) : parameters[i].DefaultValue;
                else return NotOptional;
            }
            Write(method.Invoke(target, values), method.ReturnType, result);
            return 0;
        }
    }

    /// <summary>For Each.</summary>
    [GeneratedComClass]
    private sealed unsafe partial class Enumerator(IEnumerable list) : IEnumVariant
    {
        private readonly Lock _lock = new();
        private IEnumerator _items = list.GetEnumerator();
        private int _position;

        public int Next(uint count, Variant* items, uint* fetched)
        {
            uint n = 0;
            lock (_lock) for (; n < count && _items.MoveNext(); n++, _position++) Write(_items.Current, typeof(object), items + n);
            if (fetched != null) *fetched = n;
            return n == count ? 0 : 1;
        }

        public int Skip(uint count) { lock (_lock) for (; count > 0; count--, _position++) if (!_items.MoveNext()) return 1; return 0; }
        public int Reset() { lock (_lock) (_items, _position) = (list.GetEnumerator(), 0); return 0; }

        public int Clone(nint* copy)
        {
            var clone = new Enumerator(list);
            lock (_lock) clone.Skip((uint)_position);
            *copy = Wrappers.GetOrCreateComInterfaceForObject(clone, CreateComInterfaceFlags.None);
            return 0;
        }
    }
}
