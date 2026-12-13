using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Runtime.Versioning;

namespace FTX1Control.Models;

[SupportedOSPlatform("windows")]
internal sealed class OmniRigTypeInfoDispatch : SafeHandle
{
    private static readonly Guid DispatchId = new("00020400-0000-0000-C000-000000000046");

    [DllImport("oleaut32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int LoadTypeLibEx(string path, int registrationKind, out ITypeLib library);

    [DllImport("oleaut32.dll", ExactSpelling = true)]
    private static extern int CreateStdDispatch(IntPtr outer, IntPtr target, IntPtr typeInfo, out IntPtr dispatch);

    [DllImport("oleaut32.dll", ExactSpelling = true)]
    private static extern int QueryPathOfRegTypeLib(in Guid id, ushort major, ushort minor, int lcid,
        [MarshalAs(UnmanagedType.BStr)] out string path);

    private OmniRigTypeInfoDispatch(IntPtr dispatch) : base(IntPtr.Zero, true) => SetHandle(dispatch);

    public override bool IsInvalid => handle == IntPtr.Zero;

    internal static void VerifyActivationContextForTesting()
    {
        var id = new Guid("4FE359C5-A58F-459D-BE95-CA559FB4F270");
        Marshal.ThrowExceptionForHR(QueryPathOfRegTypeLib(in id, 1, 0, 0, out var path));
        var expected = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "OmniRig-independent.tlb"));
        if (!string.Equals(Path.GetFullPath(path), expected, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"Type-library activation resolved to '{path}', not '{expected}'.");
    }

    internal static OmniRigTypeInfoDispatch Create(object owner, Type interfaceType, string libraryPath)
    {
        libraryPath = Path.GetFullPath(libraryPath);
        if (!File.Exists(libraryPath))
            throw new FileNotFoundException("The independent OmniRig type library was not found.", libraryPath);

        // Standard dispatch invokes the managed COM vtable directly; the caller must supply the matching IDL-built TLB.
        Marshal.ThrowExceptionForHR(LoadTypeLibEx(libraryPath, 2, out var library));
        try
        {
            var iid = interfaceType.GUID;
            library.GetTypeInfoOfGuid(ref iid, out var info);
            try
            {
                var typeInfo = Marshal.GetIUnknownForObject(info);
                try
                {
                    var outer = Marshal.GetIUnknownForObject(owner);
                    try
                    {
                        var target = Marshal.GetComInterfaceForObject(owner, interfaceType, CustomQueryInterfaceMode.Ignore);
                        try
                        {
                            Marshal.ThrowExceptionForHR(CreateStdDispatch(outer, target, typeInfo, out var dispatch));
                            return new OmniRigTypeInfoDispatch(dispatch);
                        }
                        finally { Marshal.Release(target); }
                    }
                    finally { Marshal.Release(outer); }
                }
                finally { Marshal.Release(typeInfo); }
            }
            finally { Marshal.ReleaseComObject(info); }
        }
        finally { Marshal.ReleaseComObject(library); }
    }

    internal CustomQueryInterfaceResult GetInterface(ref Guid iid, out IntPtr pointer)
    {
        pointer = IntPtr.Zero;
        if (iid != DispatchId) return CustomQueryInterfaceResult.NotHandled;
        var acquired = false;
        try
        {
            DangerousAddRef(ref acquired);
            Marshal.ThrowExceptionForHR(Marshal.QueryInterface(handle, in iid, out pointer));
            return CustomQueryInterfaceResult.Handled;
        }
        finally { if (acquired) DangerousRelease(); }
    }

    protected override bool ReleaseHandle()
    {
        Marshal.Release(handle);
        return true;
    }
}
