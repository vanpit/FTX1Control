using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Text.RegularExpressions;
using ELEMDESC = System.Runtime.InteropServices.ComTypes.ELEMDESC;
using FUNCDESC = System.Runtime.InteropServices.ComTypes.FUNCDESC;
using IMPLTYPEFLAGS = System.Runtime.InteropServices.ComTypes.IMPLTYPEFLAGS;
using ITypeInfo = System.Runtime.InteropServices.ComTypes.ITypeInfo;
using ITypeLib = System.Runtime.InteropServices.ComTypes.ITypeLib;
using TYPEATTR = System.Runtime.InteropServices.ComTypes.TYPEATTR;
using TYPEDESC = System.Runtime.InteropServices.ComTypes.TYPEDESC;
using TYPEKIND = System.Runtime.InteropServices.ComTypes.TYPEKIND;
using TYPELIBATTR = System.Runtime.InteropServices.ComTypes.TYPELIBATTR;
using VARDESC = System.Runtime.InteropServices.ComTypes.VARDESC;
using VARKIND = System.Runtime.InteropServices.ComTypes.VARKIND;

internal static class Program
{
    [DllImport("oleaut32.dll", CharSet = CharSet.Unicode, PreserveSig = false)]
    private static extern void LoadTypeLibEx(string path, int registrationKind, out ITypeLib library);

    private static int Main(string[] args)
    {
        bool interop = args.Length == 3 && args[0] == "--interop";
        if (args.Length != 2 && !interop)
        {
            Console.Error.WriteLine("Usage: CompareTypeLibraries <first path> <second path>");
            Console.Error.WriteLine("   or: CompareTypeLibraries --dump <path>");
            Console.Error.WriteLine("   or: CompareTypeLibraries --interop <reference> <candidate>");
            return 2;
        }

        try
        {
            ITypeLib first = null;
            ITypeLib second = null;
            try
            {
                bool dump = args[0] == "--dump";
                LoadTypeLibEx(dump || interop ? args[1] : args[0], 2, out first);
                var left = Describe(first);
                if (dump)
                {
                    foreach (var line in left) Console.WriteLine(line);
                    return 0;
                }
                LoadTypeLibEx(interop ? args[2] : args[1], 2, out second);
                var right = Describe(second);
                if (interop)
                {
                    left = left.Select(NormalizeInteropLine).OrderBy(line => line, StringComparer.Ordinal).ToList();
                    right = right.Select(NormalizeInteropLine).OrderBy(line => line, StringComparer.Ordinal).ToList();
                }
                var different = false;
                var count = Math.Max(left.Count, right.Count);
                for (var i = 0; i < count; i++)
                {
                    var a = i < left.Count ? left[i] : "<missing>";
                    var b = i < right.Count ? right[i] : "<missing>";
                    if (a == b) continue;
                    different = true;
                    Console.WriteLine("First:  " + a);
                    Console.WriteLine("Second: " + b);
                }
                Console.WriteLine(different ? "Type-library metadata differs."
                    : interop ? "Compared metadata matches ignoring type order and VT_INT/VT_I4 enum constants."
                    : "Compared type-library metadata matches.");
                return different ? 1 : 0;
            }

            finally
            {
                if (second != null) Marshal.ReleaseComObject(second);
                if (first != null) Marshal.ReleaseComObject(first);
            }
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine(exception);
            return 1;
        }
    }

    private static string NormalizeInteropLine(string line)
    {
        line = Regex.Replace(line, @"^type\[\d+\]", "type");
        if (line.StartsWith("type RigParamX var[", StringComparison.Ordinal)
            || line.StartsWith("type RigStatusX var[", StringComparison.Ordinal))
            line = line.Replace("type=VT_INT ", "type=VT_I4 ");
        return line;
    }

    private static List<string> Describe(ITypeLib library)
    {
        var result = new List<string>();
        IntPtr attrPointer;
        library.GetLibAttr(out attrPointer);
        try
        {
            var attr = (TYPELIBATTR)Marshal.PtrToStructure(attrPointer, typeof(TYPELIBATTR));
            result.Add(String.Format("library {0} {1}.{2} lcid={3} syskind={4} flags={5}",
                attr.guid, attr.wMajorVerNum, attr.wMinorVerNum, attr.lcid, attr.syskind, attr.wLibFlags));
        }
        finally { library.ReleaseTLibAttr(attrPointer); }

        int count = library.GetTypeInfoCount();
        result.Add("type count " + count);
        for (var i = 0; i < count; i++)
        {
            ITypeInfo info;
            library.GetTypeInfo(i, out info);
            try { DescribeType(result, info, i); }
            finally { Marshal.ReleaseComObject(info); }
        }
        return result;
    }

    private static void DescribeType(List<string> result, ITypeInfo info, int index)
    {
        string name, description, helpFile;
        int helpContext;
        info.GetDocumentation(-1, out name, out description, out helpContext, out helpFile);
        IntPtr pointer;
        info.GetTypeAttr(out pointer);
        try
        {
            var attr = (TYPEATTR)Marshal.PtrToStructure(pointer, typeof(TYPEATTR));
            var prefix = "type[" + index + "] " + name;
            result.Add(String.Format("{0} guid={1} kind={2} flags={3} version={4}.{5} size={6} alignment={7} vtable={8} funcs={9} vars={10} impl={11} alias={12}",
                prefix, attr.guid, attr.typekind, attr.wTypeFlags, attr.wMajorVerNum, attr.wMinorVerNum,
                attr.cbSizeInstance, attr.cbAlignment, attr.cbSizeVft, attr.cFuncs, attr.cVars, attr.cImplTypes,
                attr.typekind == TYPEKIND.TKIND_ALIAS ? DescribeTypeDesc(info, attr.tdescAlias) : "<not alias>"));

            for (var i = 0; i < attr.cFuncs; i++)
                DescribeFunction(result, info, prefix, i);
            for (var i = 0; i < attr.cVars; i++)
                DescribeVariable(result, info, prefix, i);
            for (var i = 0; i < attr.cImplTypes; i++)
            {
                int reference;
                IMPLTYPEFLAGS flags;
                info.GetRefTypeOfImplType(i, out reference);
                info.GetImplTypeFlags(i, out flags);
                result.Add(prefix + " impl[" + i + "] " + DescribeReference(info, reference) + " flags=" + flags);
            }
        }
        finally { info.ReleaseTypeAttr(pointer); }
    }

    private static void DescribeFunction(List<string> result, ITypeInfo info, string prefix, int index)
    {
        IntPtr pointer;
        info.GetFuncDesc(index, out pointer);
        try
        {
            var function = (FUNCDESC)Marshal.PtrToStructure(pointer, typeof(FUNCDESC));
            var names = new string[function.cParams + 1];
            int nameCount;
            info.GetNames(function.memid, names, names.Length, out nameCount);
            var line = String.Format("{0} func[{1}] name={2} id={3} kind={4} invoke={5} call={6} flags={7} vtable={8} params={9} optional={10} result={11}",
                prefix, index, nameCount > 0 ? names[0] : "", function.memid, function.funckind,
                function.invkind, function.callconv, function.wFuncFlags, function.oVft,
                function.cParams, function.cParamsOpt, DescribeElement(info, function.elemdescFunc));
            result.Add(line);
            int size = Marshal.SizeOf(typeof(ELEMDESC));
            for (var i = 0; i < function.cParams; i++)
            {
                var element = (ELEMDESC)Marshal.PtrToStructure(
                    IntPtr.Add(function.lprgelemdescParam, i * size), typeof(ELEMDESC));
                result.Add(prefix + " func[" + index + "] param[" + i + "] "
                    + (i + 1 < nameCount ? names[i + 1] : "") + " " + DescribeElement(info, element));
            }
        }
        finally { info.ReleaseFuncDesc(pointer); }
    }

    private static void DescribeVariable(List<string> result, ITypeInfo info, string prefix, int index)
    {
        IntPtr pointer;
        info.GetVarDesc(index, out pointer);
        try
        {
            var variable = (VARDESC)Marshal.PtrToStructure(pointer, typeof(VARDESC));
            string name, description, helpFile;
            int helpContext;
            info.GetDocumentation(variable.memid, out name, out description, out helpContext, out helpFile);
            var value = variable.varkind == VARKIND.VAR_CONST
                ? Convert.ToString(Marshal.GetObjectForNativeVariant(variable.desc.lpvarValue),
                    System.Globalization.CultureInfo.InvariantCulture)
                : "<not constant>";
            result.Add(String.Format("{0} var[{1}] name={2} id={3} kind={4} flags={5} type={6} value={7}",
                prefix, index, name, variable.memid, variable.varkind, variable.wVarFlags,
                DescribeElement(info, variable.elemdescVar), value));
        }
        finally { info.ReleaseVarDesc(pointer); }
    }

    private static string DescribeElement(ITypeInfo info, ELEMDESC element)
    {
        return DescribeTypeDesc(info, element.tdesc) + " flags=" + element.desc.paramdesc.wParamFlags;
    }

    private static string DescribeTypeDesc(ITypeInfo info, TYPEDESC type)
    {
        var variant = (VarEnum)type.vt;
        if (variant == VarEnum.VT_PTR || variant == VarEnum.VT_SAFEARRAY)
        {
            var nested = (TYPEDESC)Marshal.PtrToStructure(type.lpValue, typeof(TYPEDESC));
            return variant + "(" + DescribeTypeDesc(info, nested) + ")";
        }
        if (variant == VarEnum.VT_USERDEFINED)
            return variant + "(" + DescribeReference(info, unchecked((int)type.lpValue.ToInt64())) + ")";
        if (variant == VarEnum.VT_CARRAY)
            throw new NotSupportedException("C-style array descriptors are not supported by this comparison.");
        return variant.ToString();
    }

    private static string DescribeReference(ITypeInfo info, int reference)
    {
        ITypeInfo referenced;
        info.GetRefTypeInfo(reference, out referenced);
        try
        {
            string name, description, helpFile;
            int helpContext;
            referenced.GetDocumentation(-1, out name, out description, out helpContext, out helpFile);
            IntPtr pointer;
            referenced.GetTypeAttr(out pointer);
            try
            {
                var attr = (TYPEATTR)Marshal.PtrToStructure(pointer, typeof(TYPEATTR));
                return name + ":" + attr.guid;
            }
            finally { referenced.ReleaseTypeAttr(pointer); }
        }
        finally { Marshal.ReleaseComObject(referenced); }
    }
}
