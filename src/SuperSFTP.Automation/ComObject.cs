using System.Collections;
using System.Collections.Concurrent;
using System.Globalization;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;

namespace SuperSFTP.Automation;

/// <summary>Lets languages that find members by name while they run, such as VBScript and PowerShell, use an object of the library.</summary>
[GeneratedComClass]
internal sealed unsafe partial class ComObject : IDispatch
{
    private static readonly StrategyBasedComWrappers Wrappers = new();
    /// <summary>An object keeps its wrapper as long as somebody holds that, and no longer, so that the wrappers can be counted.</summary>
    private static readonly ConditionalWeakTable<object, WeakReference<ComObject>> Known = [];
    private static int _alive, _closing;

    /// <summary>Whether programs hold objects, or sessions that they let go of are still being closed.</summary>
    public static bool InUse => Volatile.Read(ref _alive) > 0 || Volatile.Read(ref _closing) > 0;

    private readonly ComClass _class;
    public object Target { get; }

    private ComObject(object target)
    {
        (Target, _class) = (target, ComClass.Of(target.GetType()));
        Interlocked.Increment(ref _alive);
    }

    ~ComObject()
    {
        // Scripts often end without closing their session.
        if (Target is Session session)
        {
            Interlocked.Increment(ref _closing);
            ThreadPool.QueueUserWorkItem(_ => { try { session.Dispose(); } finally { Interlocked.Decrement(ref _closing); } });
        }
        Interlocked.Decrement(ref _alive);
    }

    /// <summary>A pointer to IDispatch, which the caller has to release.</summary>
    public static nint Wrap(object target)
    {
        ComObject? wrapper;
        lock (Known)
        {
            if (!Known.TryGetValue(target, out var known) || !known.TryGetTarget(out wrapper)) Known.AddOrUpdate(target, new(wrapper = new(target)));
        }
        return Pointer(wrapper, typeof(IDispatch).GUID);
    }

    public static nint Pointer(object managed, Guid id)
    {
        var unknown = Wrappers.GetOrCreateComInterfaceForObject(managed, CreateComInterfaceFlags.None);
        try
        {
            Marshal.ThrowExceptionForHR(Marshal.QueryInterface(unknown, in id, out var result));
            return result;
        }
        finally { Marshal.Release(unknown); }
    }

    /// <summary>Our own object behind a pointer, or an object of the other program.</summary>
    public static object? Unwrap(nint pointer)
    {
        if (pointer == 0) return null;
        return ComWrappers.TryGetObject(pointer, out var ours) ? ours is ComObject wrapper ? wrapper.Target : ours : Wrappers.GetOrCreateObjectForComInstance(pointer, CreateObjectFlags.None);
    }

    public int GetTypeInfoCount(uint* count)
    {
        if (count == null) return Result.Pointer;
        *count = 1;
        return Result.Ok;
    }

    public int GetTypeInfo(uint index, uint locale, nint* info)
    {
        if (info == null) return Result.Pointer;
        *info = 0;
        if (index != 0) return Result.BadIndex;
        try { *info = TypeDescription.Of(_class); return Result.Ok; }
        catch (Exception e) { return e.HResult; }
    }

    public int GetIDsOfNames(Guid* reserved, char** names, uint count, uint locale, int* ids)
    {
        if (names == null || ids == null) return Result.Pointer;
        if (count == 0) return Result.Ok;
        var member = _class.Find(new string(names[0]));
        ids[0] = member?.Id ?? -1;
        var result = member == null ? Result.UnknownName : Result.Ok;
        // The other names are those of parameters, whose numbers are their places.
        for (var i = 1; i < count; i++)
        {
            var name = new string(names[i]);
            ids[i] = member == null ? -1 : Array.FindIndex(member.Parameters, p => name.Equals(p.Name, StringComparison.OrdinalIgnoreCase));
            if (ids[i] < 0) result = Result.UnknownName;
        }
        return result;
    }

    public int Invoke(int id, Guid* reserved, uint locale, ushort flags, DispatchParameters* parameters, Variant* result, ExceptionInfo* exception, uint* wrongArgument)
    {
        if (parameters == null) return Result.Pointer;
        if (result != null) *result = default;
        try
        {
            var (value, type) = _class.Call(Target, id, (Access)flags, parameters);
            if (result != null) Variant.Write(result, value, type);
            return Result.Ok;
        }
        catch (DispatchException e)
        {
            if (wrongArgument != null) *wrongArgument = (uint)Math.Max(0, (int)parameters->Count - 1 - e.Argument);
            return e.Result;
        }
        catch (Exception e)
        {
            if (exception != null)
                *exception = new() { Source = Marshal.StringToBSTR("SuperSFTP.Automation"), Description = Marshal.StringToBSTR(e.Message), Result = e.HResult < 0 ? e.HResult : Result.Exception };
            return Result.Exception;
        }
    }
}

[Flags]
internal enum Access : ushort { Method = 1, Get = 2, Put = 4, PutReference = 8 }

/// <summary>Goes through a collection for "For Each".</summary>
[GeneratedComClass]
internal sealed unsafe partial class ComEnumerator(IList items, int position = 0) : IEnumVariant
{
    private int _position = position;

    public int Next(uint count, Variant* result, uint* fetched)
    {
        if (result == null) return Result.Pointer;
        var given = 0u;
        try { while (given < count && _position < items.Count) Variant.Write(result + given++, items[_position++], typeof(object)); }
        catch (Exception e) { return e.HResult; }
        finally { if (fetched != null) *fetched = given; }
        return given == count ? Result.Ok : Result.False;
    }

    public int Skip(uint count)
    {
        var enough = count <= items.Count - _position;
        _position = enough ? _position + (int)count : items.Count;
        return enough ? Result.Ok : Result.False;
    }

    public int Reset() { _position = 0; return Result.Ok; }

    public int Clone(nint* copy)
    {
        if (copy == null) return Result.Pointer;
        *copy = ComObject.Pointer(new ComEnumerator(items, _position), typeof(IEnumVariant).GUID);
        return Result.Ok;
    }
}

/// <summary>A method or property as COM sees it.</summary>
internal sealed record ComMember(int Id, string Name, Type Type, ParameterInfo[] Parameters, Func<object, object?[], object?>? Get, Action<object, object?>? Set, bool IsProperty);

/// <summary>What of a class of the library can be used through COM.</summary>
internal sealed unsafe class ComClass
{
    /// <summary>Numbers with a meaning in COM: what stands for the object itself, the new value of a property, and the enumerator.</summary>
    public const int DefaultId = 0, PutId = -3, EnumeratorId = -4;
    private const BindingFlags Own = BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.FlattenHierarchy;
    private static readonly ConcurrentDictionary<Type, ComClass> Classes = [];

    public static ComClass Of(Type type) => Classes.GetOrAdd(type, t => new(t));

    public string Name { get; }
    public IReadOnlyList<ComMember> Members { get; }
    private readonly Dictionary<string, ComMember> _byName = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<int, ComMember> _byId = [];

    private ComClass(Type type)
    {
        Name = type.Name;
        var members = new List<ComMember>();
        var next = 1;
        static bool Fits(Type t) => t != typeof(TimeSpan) && t != typeof(System.Security.SecureString) && !typeof(Stream).IsAssignableFrom(t) && !t.IsByRef && !t.IsGenericType && !typeof(Delegate).IsAssignableFrom(t);
        bool Ours(MemberInfo m) => m.DeclaringType!.Assembly == typeof(ComClass).Assembly;

        if (typeof(IList).IsAssignableFrom(type))
        {
            var element = type.GetProperty("Item", [typeof(int)])!;
            members.Add(new(DefaultId, "Item", element.PropertyType, element.GetIndexParameters(), (o, a) => ((IList)o)[(int)a[0]!], null, true));
            members.Add(new(next++, "Count", typeof(int), [], (o, _) => ((ICollection)o).Count, null, true));
            members.Add(new(EnumeratorId, "_NewEnum", typeof(object), [], (o, _) => new ComEnumerator((IList)o), null, true));
        }
        if (typeof(Exception).IsAssignableFrom(type)) members.Add(new(next++, nameof(Exception.Message), typeof(string), [], (o, _) => ((Exception)o).Message, null, true));
        foreach (var property in type.GetProperties(Own).Where(p => Ours(p) && Fits(p.PropertyType) && p.GetIndexParameters().Length == 0).OrderBy(p => p.Name, StringComparer.Ordinal))
            members.Add(new(next++, property.Name, property.PropertyType, [], (o, _) => property.GetValue(o, BindingFlags.DoNotWrapExceptions, null, null, null),
                property.SetMethod?.IsPublic == true ? (o, v) => property.SetValue(o, v, BindingFlags.DoNotWrapExceptions, null, null, null) : null, true));
        foreach (var method in type.GetMethods(Own).Where(m => Ours(m) && !m.IsSpecialName && !m.IsGenericMethod && Fits(m.ReturnType) && m.GetParameters().All(p => Fits(p.ParameterType)) && m.Name != nameof(ToString)).OrderBy(m => m.Name, StringComparer.Ordinal))
            members.Add(new(next++, method.Name, method.ReturnType, method.GetParameters(), (o, a) => method.Invoke(o, BindingFlags.DoNotWrapExceptions, null, a, null), null, false));
        if (type == typeof(Session))
            foreach (var method in typeof(SessionForCom).GetMethods(BindingFlags.Public | BindingFlags.Static))
                members.Add(new(next++, method.Name, method.ReturnType, method.GetParameters()[1..], (o, a) => method.Invoke(null, BindingFlags.DoNotWrapExceptions, null, [o, .. a], null), null, false));
        members.Add(new(next, nameof(ToString), typeof(string), [], (o, _) => o.ToString(), null, false));

        Members = members;
        foreach (var member in members) { _byName.Add(member.Name, member); _byId.Add(member.Id, member); }
    }

    public ComMember? Find(string name) => _byName.GetValueOrDefault(name);

    public (object? Value, Type Type) Call(object target, int id, Access access, DispatchParameters* given)
    {
        // An object where a language needs a value.
        if (!_byId.TryGetValue(id, out var member)) return id == DefaultId && access.HasFlag(Access.Get) && given->Count == 0 ? (target.ToString(), typeof(string)) : throw new DispatchException(Result.MemberNotFound);
        if ((access & (Access.Put | Access.PutReference)) != 0)
        {
            if (member.Set == null) throw new DispatchException(Result.MemberNotFound);
            if (given->Count != 1) throw new DispatchException(Result.BadParameterCount);
            member.Set(target, Convert(Variant.Read(given->Arguments), member.Type, 0));
            return (null, typeof(void));
        }
        // "result.Transfers(0)" means the item of the collection.
        if (member.IsProperty && member.Parameters.Length == 0 && given->Count > 0 && typeof(IList).IsAssignableFrom(member.Type)) return Of(member.Type).Call(member.Get!(target, [])!, DefaultId, access, given);
        return (member.Get!(target, Arguments(member.Parameters, given)), member.Type);
    }

    private static object?[] Arguments(ParameterInfo[] parameters, DispatchParameters* given)
    {
        if (given->Count > parameters.Length) throw new DispatchException(Result.BadParameterCount);
        var values = new object?[parameters.Length];
        Array.Fill(values, Missing.Value);
        for (var i = 0; i < given->Count; i++)
        {
            var place = i < given->NamedCount ? given->NamedIds[i] : (int)given->Count - 1 - i;
            if (place < 0 || place >= values.Length) throw new DispatchException(Result.ParameterNotFound, (int)given->Count - 1 - i);
            values[place] = Variant.Read(given->Arguments + i);
        }
        for (var i = 0; i < values.Length; i++)
            values[i] = values[i] != Missing.Value ? Convert(values[i], parameters[i].ParameterType, i) : parameters[i].HasDefaultValue ? parameters[i].DefaultValue : throw new DispatchException(Result.ParameterNotOptional, i);
        return values;
    }

    private static object? Convert(object? value, Type type, int place)
    {
        if (value == Missing.Value) throw new DispatchException(Result.ParameterNotOptional, place);
        if (value == null) return type.IsValueType ? throw new DispatchException(Result.TypeMismatch, place) : null;
        if (type.IsInstanceOfType(value)) return value;
        try
        {
            if (type.IsEnum) return value is string text ? Enum.Parse(type, text, ignoreCase: true) : Enum.ToObject(type, System.Convert.ToInt32(value, CultureInfo.InvariantCulture));
            if (value is IConvertible && (type.IsPrimitive || type == typeof(string) || type == typeof(DateTime))) return System.Convert.ChangeType(value, type, CultureInfo.InvariantCulture);
        }
        catch (Exception e) when (e is FormatException or InvalidCastException or OverflowException) { }
        throw new DispatchException(Result.TypeMismatch, place);
    }
}

/// <summary>What sessions have in the place of members that COM cannot use.</summary>
internal static unsafe class SessionForCom
{
    private static readonly ConditionalWeakTable<Session, Dictionary<string, Action>> Removers = [];

    /// <summary>Takes the place of <see cref="Session.EnumerateRemoteFiles"/>.</summary>
    public static RemoteFileInfoCollection FindRemoteFiles(Session session, string path, string? mask = null, EnumerationOptions options = EnumerationOptions.None) => new([.. session.EnumerateRemoteFiles(path, mask, options)]);

    /// <summary>Sets the function that is called for an event, with the session and the event as arguments. Nothing takes it away.</summary>
    public static void SetEventHandler(Session session, string name, object? handler)
    {
        var function = handler == null ? null : handler as IDispatch ?? throw new ArgumentException("The handler is not a function.", nameof(handler));
        void Call(object sender, object e) => Invoke(function!, sender, e);
        var removers = Removers.GetValue(session, _ => new(StringComparer.OrdinalIgnoreCase));
        lock (removers)
        {
            Action add, remove;
            switch (name?.ToUpperInvariant())
            {
                case "FILETRANSFERRED": FileTransferredEventHandler transferred = Call; (add, remove) = (() => session.FileTransferred += transferred, () => session.FileTransferred -= transferred); break;
                case "FILETRANSFERPROGRESS": FileTransferProgressEventHandler progress = Call; (add, remove) = (() => session.FileTransferProgress += progress, () => session.FileTransferProgress -= progress); break;
                case "FAILED": FailedEventHandler failed = Call; (add, remove) = (() => session.Failed += failed, () => session.Failed -= failed); break;
                case "OUTPUTDATARECEIVED": OutputDataReceivedEventHandler output = Call; (add, remove) = (() => session.OutputDataReceived += output, () => session.OutputDataReceived -= output); break;
                case "QUERYRECEIVED": QueryReceivedEventHandler query = Call; (add, remove) = (() => session.QueryReceived += query, () => session.QueryReceived -= query); break;
                default: throw new ArgumentException($"There is no event '{name}'.", nameof(name));
            }
            if (removers.Remove(name!, out var before)) before();
            if (function == null) return;
            add();
            removers[name!] = remove;
        }
    }

    private static void Invoke(IDispatch function, object sender, object e)
    {
        var arguments = stackalloc Variant[2];
        (arguments[0], arguments[1]) = (default, default);
        var error = default(ExceptionInfo);
        try
        {
            Variant.Write(arguments + 1, sender, typeof(object));
            Variant.Write(arguments, e, typeof(object));
            var parameters = new DispatchParameters { Arguments = arguments, Count = 2 };
            var none = Guid.Empty;
            const uint userLocale = 0x400;
            uint wrong;
            var result = function.Invoke(ComClass.DefaultId, &none, userLocale, (ushort)Access.Method, &parameters, null, &error, &wrong);
            if (result < 0) throw new SessionLocalException($"The handler of an event failed. {(error.Description != 0 ? Marshal.PtrToStringBSTR(error.Description) : Marshal.GetPInvokeErrorMessage(result))}");
        }
        finally
        {
            Native.VariantClear(arguments);
            Native.VariantClear(arguments + 1);
            Marshal.FreeBSTR(error.Source);
            Marshal.FreeBSTR(error.Description);
            Marshal.FreeBSTR(error.HelpFile);
        }
    }
}
