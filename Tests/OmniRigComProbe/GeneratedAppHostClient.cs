using System;
using System.Runtime.InteropServices;
using OmniRigGenerated;

internal static class Program
{
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetTypeInfoCount(IntPtr instance, out uint count);

    [DllImport("ole32.dll")]
    private static extern int CoCreateInstance(ref Guid clsid, IntPtr outer, uint context,
        ref Guid iid, out IntPtr instance);

    [STAThread]
    private static int Main(string[] args)
    {
        try
        {
            if (args.Length > 1 || (args.Length == 1 && args[0] != "--require-type-info"))
                throw new ArgumentException("Unexpected arguments.");
            var clsid = new Guid("F1DAAF13-692C-4D09-A1BD-89B31C24C4E1");
            var iid = typeof(IOmniRigX).GUID;
            IntPtr pointer;
            Marshal.ThrowExceptionForHR(CoCreateInstance(ref clsid, IntPtr.Zero, 4, ref iid, out pointer));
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
            var unknown = Marshal.GetIUnknownForObject(rig1);
            try
            {
                var rigId = typeof(IRigX).GUID;
                IntPtr typedRig;
                Marshal.ThrowExceptionForHR(Marshal.QueryInterface(unknown, ref rigId, out typedRig));
                try
                {
                    var vtable = Marshal.ReadIntPtr(typedRig);
                    var getCount = (GetTypeInfoCount)Marshal.GetDelegateForFunctionPointer(
                        Marshal.ReadIntPtr(vtable, 3 * IntPtr.Size), typeof(GetTypeInfoCount));
                    uint count;
                    var result = getCount(typedRig, out count);
                    Console.WriteLine("TYPED_TYPEINFO generated {0}: HRESULT=0x{1:X8}, count={2}",
                        IntPtr.Size == 4 ? "x86" : "x64", result, count);
                    if (result == unchecked((int)0x80131165))
                    {
                        Console.WriteLine("KNOWN FAILURE: typed GetTypeInfoCount is unavailable.");
                        if (args.Length == 1) return 2;
                    }
                    else
                    {
                        Marshal.ThrowExceptionForHR(result);
                        if (count != 1) throw new InvalidOperationException("Unexpected typed type-info count.");
                    }
                }
                finally { Marshal.Release(typedRig); }
            }
            finally { Marshal.Release(unknown); }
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
