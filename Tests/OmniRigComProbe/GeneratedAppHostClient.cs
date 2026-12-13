using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using OmniRigGenerated;
using TYPEATTR = System.Runtime.InteropServices.ComTypes.TYPEATTR;

[ComVisible(true), ClassInterface(ClassInterfaceType.None), ComDefaultInterface(typeof(IOmniRigXEvents))]
public sealed class GeneratedSink : IOmniRigXEvents
{
    public void VisibleChange() { }
    public void RigTypeChange(int rig) { }
    public void StatusChange(int rig) { }
    public void ParamsChange(int rig, int parameters) { }
    public void CustomReply(int rig, object command, object reply) { }
}

internal static class Program
{
    [StructLayout(LayoutKind.Sequential)]
    private struct KeyedData
    {
        public int Size;
        public int Version;
        public IntPtr Data;
        public int Length;
        public IntPtr GlobalData;
        public int GlobalLength;
        public IntPtr Section;
        public int SectionLength;
        public IntPtr Context;
        public int RosterIndex;
    }

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetTypeInfoCount(IntPtr instance, out uint count);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetTypeInfo(IntPtr instance, uint index, int lcid, out IntPtr info);

    [DllImport("ole32.dll")]
    private static extern int CoCreateInstance(ref Guid clsid, IntPtr outer, uint context,
        ref Guid iid, out IntPtr instance);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool FindActCtxSectionGuid(int flags, IntPtr extension, int section,
        ref Guid id, ref KeyedData data);

    [DllImport("oleaut32.dll")]
    private static extern int QueryPathOfRegTypeLib(ref Guid id, ushort major, ushort minor, int lcid,
        [MarshalAs(UnmanagedType.BStr)] out string path);

    private static void CheckTypeInfo(object value, Type contract)
    {
        var unknown = Marshal.GetIUnknownForObject(value);
        try
        {
            var interfaceId = contract.GUID;
            IntPtr typed;
            Marshal.ThrowExceptionForHR(Marshal.QueryInterface(unknown, ref interfaceId, out typed));
            try
            {
                var vtable = Marshal.ReadIntPtr(typed);
                var getCount = (GetTypeInfoCount)Marshal.GetDelegateForFunctionPointer(
                    Marshal.ReadIntPtr(vtable, 3 * IntPtr.Size), typeof(GetTypeInfoCount));
                uint count;
                var result = getCount(typed, out count);
                Console.WriteLine("TYPED_TYPEINFO {0} {1}: HRESULT=0x{2:X8}, count={3}",
                    contract.Name, IntPtr.Size == 4 ? "x86" : "x64", result, count);
                Marshal.ThrowExceptionForHR(result);
                if (count != 1) throw new InvalidOperationException("Unexpected typed type-info count.");
                var getInfo = (GetTypeInfo)Marshal.GetDelegateForFunctionPointer(
                    Marshal.ReadIntPtr(vtable, 4 * IntPtr.Size), typeof(GetTypeInfo));
                IntPtr infoPointer;
                Marshal.ThrowExceptionForHR(getInfo(typed, 0, 0, out infoPointer));
                ITypeInfo info;
                try { info = (ITypeInfo)Marshal.GetObjectForIUnknown(infoPointer); }
                finally { Marshal.Release(infoPointer); }
                try
                {
                    IntPtr attributes;
                    info.GetTypeAttr(out attributes);
                    try
                    {
                        var type = (TYPEATTR)Marshal.PtrToStructure(attributes, typeof(TYPEATTR));
                        if (type.guid != interfaceId)
                            throw new InvalidOperationException("Typed GetTypeInfo returned the wrong interface.");
                    }
                    finally { info.ReleaseTypeAttr(attributes); }
                }
                finally { Marshal.ReleaseComObject(info); }
            }
            finally { Marshal.Release(typed); }
        }
        finally { Marshal.Release(unknown); }
    }

    [STAThread]
    private static int Main(string[] args)
    {
        try
        {
            var clsid = new Guid("F1DAAF13-692C-4D09-A1BD-89B31C24C4E1");
            var expectInvalidProxy = false;
            for (var index = 0; index < args.Length; index++)
            {
                if (args[index] == "--class-id" && index + 1 < args.Length)
                    clsid = Guid.Parse(args[++index]);
                else if (args[index] == "--expect-invalid-proxy") expectInvalidProxy = true;
                else if (args[index] != "--require-type-info") throw new ArgumentException("Unexpected arguments.");
            }
            var libraryId = new Guid("4FE359C5-A58F-459D-BE95-CA559FB4F270");
            string libraryPath;
            Marshal.ThrowExceptionForHR(QueryPathOfRegTypeLib(ref libraryId, 1, 0, 0, out libraryPath));
            var expectedPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "OmniRig-independent.tlb");
            if (!string.Equals(Path.GetFullPath(libraryPath), Path.GetFullPath(expectedPath), StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("The generated client did not resolve its private type library.");
            foreach (var id in new[] { typeof(IOmniRigX).GUID, typeof(IRigX).GUID, typeof(IPortBits).GUID,
                         new Guid("2219175F-E561-47E7-AD17-73C4D8891AA1") })
            {
                var interfaceId = id;
                var data = new KeyedData { Size = Marshal.SizeOf(typeof(KeyedData)) };
                if (!FindActCtxSectionGuid(0, IntPtr.Zero, 5, ref interfaceId, ref data))
                    throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error(),
                        "A private interface proxy is missing from the activation context.");
            }
            var iid = typeof(IOmniRigX).GUID;
            IntPtr pointer;
            var activation = CoCreateInstance(ref clsid, IntPtr.Zero, 4, ref iid, out pointer);
            if (expectInvalidProxy)
            {
                if (pointer != IntPtr.Zero) Marshal.Release(pointer);
                if (activation != unchecked((int)0x80040154))
                    throw new InvalidOperationException(string.Format("Unexpected invalid-proxy HRESULT 0x{0:X8}.", activation));
                Console.WriteLine("PASS invalid private proxy rejected: HRESULT=0x{0:X8}", activation);
                return 0;
            }
            Marshal.ThrowExceptionForHR(activation);
            IOmniRigX root;
            try { root = (IOmniRigX)Marshal.GetObjectForIUnknown(pointer); }
            finally { Marshal.Release(pointer); }
            var rig1 = root.Rig1;
            var rig2 = root.Rig2;
            if (root.InterfaceVersion != 0x0101 || rig1.Status != RigStatusX.ST_NOTRESPONDING
                || rig2.Status != RigStatusX.ST_NOTRESPONDING || rig1.FreqA != 0 || rig2.FreqA != 0)
                throw new InvalidOperationException("The generated client read incorrect disconnected state.");
            try
            {
                rig1.FreqA = 14250000;
                throw new InvalidOperationException("A disconnected radio accepted a frequency write.");
            }
            catch (COMException) { }
            var container = (IConnectionPointContainer)root;
            var eventId = typeof(IOmniRigXEvents).GUID;
            IConnectionPoint connection;
            container.FindConnectionPoint(ref eventId, out connection);
            var sink = new GeneratedSink();
            int cookie;
            connection.Advise(sink, out cookie);
            connection.Unadvise(cookie);
            GC.KeepAlive(sink);
            CheckTypeInfo(root, typeof(IOmniRigX));
            CheckTypeInfo(rig1, typeof(IRigX));
            CheckTypeInfo(rig1.PortBits, typeof(IPortBits));
            Console.WriteLine("PASS generated client properties {0}", IntPtr.Size == 4 ? "x86" : "x64");
            return 0;
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine(exception);
            return 1;
        }
    }
}
