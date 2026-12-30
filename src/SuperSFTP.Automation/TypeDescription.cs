using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Security.Cryptography;
using System.Text;

namespace SuperSFTP.Automation;

/// <summary>
/// Describes the classes in the form of a type library. PowerShell needs that to see their members, and editors show it.
/// It is made in memory from <see cref="ComClass"/>, so there is no file that could be missing or out of date.
/// </summary>
internal static unsafe class TypeDescription
{
    private const int SystemWin64 = 3, KindDispatch = 4;
    private static readonly Lock Gate = new();
    private static readonly Dictionary<string, nint> Made = [];
    private static nint _library, _base;

    /// <summary>A pointer to ITypeInfo, which the caller has to release.</summary>
    public static nint Of(ComClass type)
    {
        lock (Gate)
        {
            if (!Made.TryGetValue(type.Name, out var info)) Made[type.Name] = info = Make(type);
            Marshal.AddRef(info);
            return info;
        }
    }

    // ICreateTypeLib and ICreateTypeInfo are called by the places of their methods, since nothing else here needs them.
    private static void** Methods(nint pointer) => *(void***)pointer;
    private static void Check(int result) => Marshal.ThrowExceptionForHR(result);

    private static void Begin()
    {
        if (_library != 0) return;
        // The file would only be written if it were saved.
        Check(Native.CreateTypeLib2(SystemWin64, "SuperSFTP.Automation.tlb", out var library));
        fixed (char* name = "SuperSFTP") Check(((delegate* unmanaged<nint, char*, int>)Methods(library)[4])(library, name));
        var id = IdOf("");
        Check(((delegate* unmanaged<nint, Guid*, int>)Methods(library)[6])(library, &id));
        Check(((delegate* unmanaged<nint, ushort, ushort, int>)Methods(library)[5])(library, 1, 0));
        _library = library;
        // The description of IDispatch, which all of them build on, is part of Windows.
        if (Native.LoadRegTypeLib(new Guid("00020430-0000-0000-C000-000000000046"), 2, 0, 0, out var standard) >= 0)
        {
            var dispatch = typeof(IDispatch).GUID;
            nint info;
            if (((delegate* unmanaged<nint, Guid*, nint*, int>)Methods(standard)[6])(standard, &dispatch, &info) >= 0) _base = info;
            Marshal.Release(standard);
        }
    }

    private static nint Make(ComClass type)
    {
        Begin();
        nint info;
        fixed (char* name = type.Name) Check(((delegate* unmanaged<nint, char*, int, nint*, int>)Methods(_library)[3])(_library, name, KindDispatch, &info));
        try
        {
            var methods = Methods(info);
            var id = IdOf(type.Name);
            Check(((delegate* unmanaged<nint, Guid*, int>)methods[3])(info, &id));
            const uint dispatchable = 0x1000;
            Check(((delegate* unmanaged<nint, uint, int>)methods[4])(info, dispatchable));
            if (_base != 0)
            {
                uint reference;
                if (((delegate* unmanaged<nint, nint, uint*, int>)methods[8])(info, _base, &reference) >= 0) _ = ((delegate* unmanaged<nint, uint, uint, int>)methods[10])(info, 0, reference);
            }
            var index = 0u;
            foreach (var member in type.Members)
            {
                AddFunction(info, index++, member, member.IsProperty ? INVOKEKIND.INVOKE_PROPERTYGET : INVOKEKIND.INVOKE_FUNC);
                if (member.Set != null) AddFunction(info, index++, member, INVOKEKIND.INVOKE_PROPERTYPUT);
            }
            Check(((delegate* unmanaged<nint, int>)methods[25])(info));
            var wanted = new Guid("00020401-0000-0000-C000-000000000046");
            Check(Marshal.QueryInterface(info, in wanted, out var result));
            return result;
        }
        finally { Marshal.Release(info); }
    }

    private static void AddFunction(nint info, uint index, ComMember member, INVOKEKIND kind)
    {
        var put = kind == INVOKEKIND.INVOKE_PROPERTYPUT;
        var count = put ? 1 : member.Parameters.Length;
        var parameters = stackalloc ELEMDESC[Math.Max(1, count)];
        var optional = 0;
        for (var i = 0; i < count; i++)
        {
            var left = !put && member.Parameters[i].HasDefaultValue;
            if (left) optional++;
            parameters[i] = default;
            // What can be left out has to be able to say so.
            parameters[i].tdesc.vt = (short)(left ? Variant.Any : Variant.TypeOf(put ? member.Type : member.Parameters[i].ParameterType));
            parameters[i].desc.paramdesc.wParamFlags = left ? PARAMFLAG.PARAMFLAG_FIN | PARAMFLAG.PARAMFLAG_FOPT : PARAMFLAG.PARAMFLAG_FIN;
        }
        var function = new FUNCDESC
        {
            memid = member.Id, funckind = FUNCKIND.FUNC_DISPATCH, invkind = kind, callconv = CALLCONV.CC_STDCALL,
            lprgelemdescParam = (nint)parameters, cParams = (short)count, cParamsOpt = (short)optional,
            wFuncFlags = (short)(member.Id == ComClass.EnumeratorId ? FUNCFLAGS.FUNCFLAG_FRESTRICTED : 0),
        };
        function.elemdescFunc.tdesc.vt = (short)(put ? Variant.Void : member.Id == ComClass.EnumeratorId ? Variant.Unknown : Variant.TypeOf(member.Type));
        var methods = Methods(info);
        Check(((delegate* unmanaged<nint, uint, FUNCDESC*, int>)methods[9])(info, index, &function));

        // The new value of a property has no name.
        string[] names = put ? [member.Name] : [member.Name, .. member.Parameters.Select(p => p.Name!)];
        var pointers = stackalloc nint[names.Length];
        for (var i = 0; i < names.Length; i++) pointers[i] = Marshal.StringToCoTaskMemUni(names[i]);
        try { Check(((delegate* unmanaged<nint, uint, nint*, uint, int>)methods[15])(info, index, pointers, (uint)names.Length)); }
        finally { for (var i = 0; i < names.Length; i++) Marshal.FreeCoTaskMem(pointers[i]); }
    }

    /// <summary>Always the same number for the same name.</summary>
    private static Guid IdOf(string name) => new(SHA256.HashData(Encoding.UTF8.GetBytes("SuperSFTP.Automation/" + name)).AsSpan(0, 16));
}
