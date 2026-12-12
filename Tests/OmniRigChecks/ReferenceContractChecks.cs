using System;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using FTX1Control.Models;

namespace OmniRigChecks;

internal static class ReferenceContractChecks
{
    [DllImport("oleaut32.dll", CharSet = CharSet.Unicode, PreserveSig = false)]
    private static extern void LoadTypeLibEx(string path, int registrationKind, out ITypeLib library);

    internal static void Check(string path, Action<string> fail)
    {
        LoadTypeLibEx(path, 2, out var library);
        try
        {
            CheckInterface(library, typeof(IOmniRigX), false, fail);
            CheckInterface(library, typeof(IRigX), false, fail);
            CheckInterface(library, typeof(IPortBits), false, fail);
            CheckInterface(library, typeof(IOmniRigXEvents), true, fail);
            CheckEnum(library, typeof(OmniRigRigParam), new Guid("80e6d479-0553-44e9-aa50-1878a12719fb"), fail);
            CheckEnum(library, typeof(OmniRigRigStatus), new Guid("47ee3d83-5cc0-4c3e-94fb-28ff8dc79c48"), fail);
        }
        finally { Marshal.ReleaseComObject(library); }
    }

    private static void CheckInterface(ITypeLib library, Type managedType, bool dispatchOnly, Action<string> fail)
    {
        var iid = managedType.GUID;
        library.GetTypeInfoOfGuid(ref iid, out var info);
        try
        {
            info.GetTypeAttr(out var attrPointer);
            try
            {
                var attr = Marshal.PtrToStructure<TYPEATTR>(attrPointer);
                var methods = managedType.GetMethods().OrderBy(method => method.MetadataToken).ToArray();
                var matched = 0;
                for (var index = 0; index < attr.cFuncs; index++)
                {
                    info.GetFuncDesc(index, out var functionPointer);
                    try
                    {
                        var function = Marshal.PtrToStructure<FUNCDESC>(functionPointer);
                        if (!dispatchOnly && function.oVft < 7 * IntPtr.Size) continue;

                        var names = new string[function.cParams + 1];
                        info.GetNames(function.memid, names, names.Length, out var count);
                        var name = count == 0 ? "" : names[0];
                        var methodName = function.invkind switch
                        {
                            INVOKEKIND.INVOKE_PROPERTYGET => "get_" + name,
                            INVOKEKIND.INVOKE_PROPERTYPUT => "set_" + name,
                            INVOKEKIND.INVOKE_FUNC => name,
                            _ => ""
                        };
                        var method = managedType.GetMethod(methodName);
                        if (method is null)
                        {
                            fail($"{managedType.Name}: missing {function.invkind} {name}.");
                            continue;
                        }
                        matched++;
                        var member = method.IsSpecialName
                            ? (MemberInfo?)managedType.GetProperty(name)
                            : method;
                        if (member?.GetCustomAttribute<DispIdAttribute>()?.Value != function.memid)
                            fail($"{managedType.Name}.{name}: DISPID differs from reference.");
                        if ((method.GetMethodImplementationFlags() & MethodImplAttributes.PreserveSig) != 0)
                            fail($"{managedType.Name}.{methodName}: PreserveSig changes the reference ABI.");
                        if (!dispatchOnly && Array.IndexOf(methods, method) + 7 != function.oVft / IntPtr.Size)
                            fail($"{managedType.Name}.{methodName}: declaration order differs from reference vtable.");
                        if (!MatchesType(info, function.elemdescFunc.tdesc, method.ReturnType,
                                method.ReturnParameter.GetCustomAttribute<MarshalAsAttribute>()))
                            fail($"{managedType.Name}.{methodName}: return type differs from reference.");

                        var parameters = method.GetParameters();
                        if (parameters.Length != function.cParams)
                        {
                            fail($"{managedType.Name}.{methodName}: parameter count differs from reference.");
                            continue;
                        }
                        var size = Marshal.SizeOf<ELEMDESC>();
                        for (var i = 0; i < parameters.Length; i++)
                        {
                            var descriptor = Marshal.PtrToStructure<ELEMDESC>(
                                IntPtr.Add(function.lprgelemdescParam, i * size));
                            var parameter = parameters[i];
                            if (descriptor.desc.paramdesc.wParamFlags != PARAMFLAG.PARAMFLAG_FIN
                                || parameter.IsOut || parameter.IsOptional || parameter.ParameterType.IsByRef
                                || !MatchesType(info, descriptor.tdesc, parameter.ParameterType,
                                    parameter.GetCustomAttribute<MarshalAsAttribute>()))
                                fail($"{managedType.Name}.{methodName}: parameter {i} differs from reference.");
                        }
                    }
                    finally { info.ReleaseFuncDesc(functionPointer); }
                }
                if (matched != methods.Length)
                    fail($"{managedType.Name}: managed and reference method counts differ.");
            }
            finally { info.ReleaseTypeAttr(attrPointer); }
        }
        finally { Marshal.ReleaseComObject(info); }
    }

    private static void CheckEnum(ITypeLib library, Type managedType, Guid iid, Action<string> fail)
    {
        library.GetTypeInfoOfGuid(ref iid, out var info);
        try
        {
            info.GetTypeAttr(out var attrPointer);
            try
            {
                var attr = Marshal.PtrToStructure<TYPEATTR>(attrPointer);
                var names = Enum.GetNames(managedType).ToDictionary(name => name.ToUpperInvariant());
                if (attr.typekind != TYPEKIND.TKIND_ENUM || attr.cVars != names.Count
                    || Enum.GetUnderlyingType(managedType) != typeof(int))
                    fail($"{managedType.Name}: enum shape differs from reference.");
                for (var index = 0; index < attr.cVars; index++)
                {
                    info.GetVarDesc(index, out var variablePointer);
                    try
                    {
                        var variable = Marshal.PtrToStructure<VARDESC>(variablePointer);
                        info.GetDocumentation(variable.memid, out var referenceName, out _, out _, out _);
                        var normalized = referenceName.Substring(3).Replace("_", "");
                        normalized = normalized switch
                        {
                            "CWU" => "CWUPPER", "CWL" => "CWLOWER",
                            "SSBU" => "SSBUPPER", "SSBL" => "SSBLOWER",
                            "DIGU" => "DIGITALUPPER", "DIGL" => "DIGITALLOWER",
                            _ => normalized
                        };
                        if (variable.varkind != VARKIND.VAR_CONST
                            || !names.TryGetValue(normalized, out var managedName)
                            || Convert.ToInt32(Marshal.GetObjectForNativeVariant(variable.desc.lpvarValue))
                                != Convert.ToInt32(Enum.Parse(managedType, managedName)))
                            fail($"{managedType.Name}.{referenceName}: enum value differs from reference.");
                    }
                    finally { info.ReleaseVarDesc(variablePointer); }
                }
            }
            finally { info.ReleaseTypeAttr(attrPointer); }
        }
        finally { Marshal.ReleaseComObject(info); }
    }

    private static bool MatchesType(ITypeInfo info, TYPEDESC descriptor, Type managedType, MarshalAsAttribute? marshal)
    {
        var variant = (VarEnum)descriptor.vt;
        if (variant == VarEnum.VT_PTR)
        {
            if (!managedType.IsInterface || marshal is not null && marshal.Value != UnmanagedType.Interface)
                return false;
            return MatchesType(info, Marshal.PtrToStructure<TYPEDESC>(descriptor.lpValue), managedType, null);
        }
        if (variant == VarEnum.VT_USERDEFINED)
        {
            info.GetRefTypeInfo(unchecked((int)descriptor.lpValue.ToInt64()), out var referenced);
            try
            {
                referenced.GetDocumentation(-1, out var name, out _, out _, out _);
                if (managedType == typeof(OmniRigRigParam)) return marshal is null && name == "RigParamX";
                if (managedType == typeof(OmniRigRigStatus)) return marshal is null && name == "RigStatusX";
                referenced.GetTypeAttr(out var pointer);
                try { return managedType.IsInterface && Marshal.PtrToStructure<TYPEATTR>(pointer).guid == managedType.GUID; }
                finally { referenced.ReleaseTypeAttr(pointer); }
            }
            finally { Marshal.ReleaseComObject(referenced); }
        }
        return variant switch
        {
            VarEnum.VT_VOID or VarEnum.VT_HRESULT => managedType == typeof(void),
            VarEnum.VT_I4 => managedType == typeof(int) && (marshal is null || marshal.Value == UnmanagedType.I4),
            VarEnum.VT_BOOL => managedType == typeof(bool) && (marshal is null || marshal.Value == UnmanagedType.VariantBool),
            VarEnum.VT_BSTR => managedType == typeof(string) && (marshal is null || marshal.Value == UnmanagedType.BStr),
            VarEnum.VT_VARIANT => managedType == typeof(object) && (marshal is null || marshal.Value == UnmanagedType.Struct),
            _ => false
        };
    }
}
