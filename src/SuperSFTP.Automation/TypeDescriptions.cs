using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;

namespace SuperSFTP.Automation;

/// <summary>
/// Describes the classes to COM clients that want to know a member before they use it, such as PowerShell, which
/// otherwise takes properties for methods. The type library is made from the classes in memory; there is no file.
/// </summary>
internal static class TypeDescriptions
{
    private static readonly Lock Gate = new();
    private static readonly Dictionary<Type, nint> Made = [];
    private static ICreateTypeLib2? _library;
    private static ITypeInfo? _dispatch;

    /// <param name="members">The members in the order of their numbers, which begin with 1.</param>
    /// <returns>A pointer to an ITypeInfo that the caller has to release.</returns>
    public static nint Get(Type type, IReadOnlyList<MemberInfo> members)
    {
        lock (Gate)
        {
            if (!Made.TryGetValue(type, out var info)) Made[type] = info = Make(type, members);
            Marshal.AddRef(info);
            return info;
        }
    }

    private static nint Make(Type type, IReadOnlyList<MemberInfo> members)
    {
        if (_library == null)
        {
            // It would be written to this file only if somebody asked for it.
            Marshal.ThrowExceptionForHR(CreateTypeLib2(Environment.Is64BitProcess ? 3 : 1, Path.Combine(Path.GetTempPath(), "SuperSFTP.Automation.tlb"), out _library));
            var ole = new Guid("00020430-0000-0000-C000-000000000046");
            Marshal.ThrowExceptionForHR(LoadRegTypeLib(ref ole, 2, 0, 0, out var standard));
            var dispatch = new Guid("00020400-0000-0000-C000-000000000046");
            standard.GetTypeInfoOfGuid(ref dispatch, out _dispatch);
        }
        _library.CreateTypeInfo(type.Name, TYPEKIND.TKIND_DISPATCH, out var create);
        // PowerShell remembers descriptions by this number.
        var id = type.GUID;
        create.SetGuid(ref id);
        create.SetTypeFlags((uint)TYPEFLAGS.TYPEFLAG_FDISPATCHABLE);
        create.AddRefTypeInfo(_dispatch!, out var parent);
        create.AddImplType(0, parent);
        uint index = 0;
        for (var i = 0; i < members.Count; i++)
        {
            switch (members[i])
            {
                case MethodInfo m: Add(m.Name, i + 1, INVOKEKIND.INVOKE_FUNC, m.GetParameters(), m.ReturnType); break;
                case PropertyInfo p:
                    if (p.GetMethod is { IsPublic: true }) Add(p.Name, i + 1, INVOKEKIND.INVOKE_PROPERTYGET, p.GetIndexParameters(), p.PropertyType);
                    if (p.SetMethod is { IsPublic: true } set) Add(p.Name, i + 1, INVOKEKIND.INVOKE_PROPERTYPUT, set.GetParameters(), typeof(void));
                    break;
            }
        }
        create.LayOut();
        return Marshal.GetComInterfaceForObject<object, ITypeInfo>(create);

        void Add(string name, int member, INVOKEKIND kind, ParameterInfo[] parameters, Type returned)
        {
            var size = Marshal.SizeOf<ELEMDESC>();
            var list = Marshal.AllocHGlobal(Math.Max(1, size * parameters.Length));
            try
            {
                for (var i = 0; i < parameters.Length; i++)
                {
                    var element = Element(parameters[i].ParameterType);
                    element.desc.paramdesc.wParamFlags = parameters[i].HasDefaultValue ? PARAMFLAG.PARAMFLAG_FIN | PARAMFLAG.PARAMFLAG_FOPT : PARAMFLAG.PARAMFLAG_FIN;
                    Marshal.StructureToPtr(element, list + i * size, false);
                }
                var function = new FUNCDESC
                {
                    memid = member, funckind = FUNCKIND.FUNC_DISPATCH, invkind = kind, callconv = CALLCONV.CC_STDCALL, cParams = (short)parameters.Length, lprgelemdescParam = list, elemdescFunc = Element(returned),
                };
                create.AddFuncDesc(index, ref function);
                // The value of a property has no name.
                string[] names = [name, .. kind == INVOKEKIND.INVOKE_PROPERTYPUT ? [] : parameters.Select(p => p.Name!)];
                create.SetFuncAndParamNames(index++, names, (uint)names.Length);
            }
            finally { Marshal.FreeHGlobal(list); }
        }
    }

    private static ELEMDESC Element(Type type) => new()
    {
        tdesc = new()
        {
            vt = (short)(type == typeof(void) ? VarEnum.VT_VOID : type == typeof(string) ? VarEnum.VT_BSTR : type == typeof(bool) ? VarEnum.VT_BOOL : type == typeof(int) || type.IsEnum ? VarEnum.VT_I4
                : type == typeof(long) ? VarEnum.VT_I8 : type == typeof(double) ? VarEnum.VT_R8 : type == typeof(DateTime) ? VarEnum.VT_DATE : type == typeof(char) ? VarEnum.VT_UI2
                : type.IsClass && type.Assembly == typeof(TypeDescriptions).Assembly ? VarEnum.VT_DISPATCH : VarEnum.VT_VARIANT),
        },
    };

    [DllImport("oleaut32", CharSet = CharSet.Unicode)] private static extern int CreateTypeLib2(int system, string file, out ICreateTypeLib2 library);
    [DllImport("oleaut32")] private static extern int LoadRegTypeLib(ref Guid id, ushort major, ushort minor, uint culture, out ITypeLib library);

    // Only the first methods of these are called, so the others need no declaration.
    [ComImport, Guid("0002040F-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ICreateTypeLib2 { void CreateTypeInfo([MarshalAs(UnmanagedType.LPWStr)] string name, TYPEKIND kind, out ICreateTypeInfo info); }

    [ComImport, Guid("00020405-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ICreateTypeInfo
    {
        void SetGuid(ref Guid id);
        void SetTypeFlags(uint flags);
        void SetDocString([MarshalAs(UnmanagedType.LPWStr)] string text);
        void SetHelpContext(uint context);
        void SetVersion(ushort major, ushort minor);
        void AddRefTypeInfo(ITypeInfo info, out uint reference);
        void AddFuncDesc(uint index, ref FUNCDESC function);
        void AddImplType(uint index, uint reference);
        void SetImplTypeFlags(uint index, int flags);
        void SetAlignment(ushort alignment);
        void SetSchema([MarshalAs(UnmanagedType.LPWStr)] string schema);
        void AddVarDesc(uint index, nint variable);
        void SetFuncAndParamNames(uint index, [MarshalAs(UnmanagedType.LPArray, ArraySubType = UnmanagedType.LPWStr, SizeParamIndex = 2)] string[] names, uint count);
        void SetVarName(uint index, [MarshalAs(UnmanagedType.LPWStr)] string name);
        void SetTypeDescAlias(nint description);
        void DefineFuncAsDllEntry(uint index, [MarshalAs(UnmanagedType.LPWStr)] string dll, [MarshalAs(UnmanagedType.LPWStr)] string procedure);
        void SetFuncDocString(uint index, [MarshalAs(UnmanagedType.LPWStr)] string text);
        void SetVarDocString(uint index, [MarshalAs(UnmanagedType.LPWStr)] string text);
        void SetFuncHelpContext(uint index, uint context);
        void SetVarHelpContext(uint index, uint context);
        void SetMops(uint index, [MarshalAs(UnmanagedType.BStr)] string text);
        void SetTypeIdldesc(nint description);
        void LayOut();
    }
}
