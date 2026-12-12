using System;
using System.Diagnostics;
using System.Runtime.InteropServices;

internal static class Program
{
    [DllImport("ole32.dll")]
    private static extern int CoInitializeEx(IntPtr reserved, uint flags);
    [DllImport("ole32.dll")]
    private static extern void CoUninitialize();
    [DllImport("ole32.dll")]
    private static extern int CoCreateInstance(ref Guid clsid, IntPtr outer, uint context,
        ref Guid iid, out IntPtr instance);

    [STAThread]
    private static int Main(string[] args)
    {
        if (args.Length != 1 || (args[0] != "first" && args[0] != "second"
            && args[0] != "crash" && args[0] != "verify" && args[0] != "single"))
            return 2;
        int hr = CoInitializeEx(IntPtr.Zero, 2);
        if (hr < 0) return 1;

        object rootObject = null;
        object rigObject = null;
        try
        {
            Guid clsid = new Guid("f57ae5a4-c735-493e-8aa6-4b060cfec2ac");
            Guid iid = new Guid("00020400-0000-0000-C000-000000000046");
            IntPtr dispatch;
            hr = CoCreateInstance(ref clsid, IntPtr.Zero, 4, ref iid, out dispatch);
            if (hr < 0)
            {
                Console.Error.WriteLine("CoCreateInstance: 0x{0:X8}", unchecked((uint)hr));
                return 1;
            }
            try { rootObject = Marshal.GetObjectForIUnknown(dispatch); }
            finally { Marshal.Release(dispatch); }
            dynamic root = rootObject;
            rigObject = root.Rig;
            dynamic rig = rigObject;

            int expected = args[0] == "first" || args[0] == "single" ? 0
                : args[0] == "second" ? 123 : args[0] == "crash" ? 456 : 789;
            if ((int)rig.Value != expected)
                throw new InvalidOperationException("The shared rig did not have the expected value.");
            rig.Value = args[0] == "first" || args[0] == "single" ? 123
                : args[0] == "crash" ? 789 : 456;
            int context = rig.CallContextResult();
            Console.WriteLine("READY architecture={0} pid={1} rig={2} context=0x{3:X8} security={4}",
                IntPtr.Size == 4 ? "x86" : "x64", Process.GetCurrentProcess().Id,
                (string)rig.Identity, unchecked((uint)context), (string)rig.SecuritySummary());
            if (args[0] == "first" || args[0] == "crash")
            {
                Console.ReadLine();
                if (args[0] == "first" && (int)rig.Value != 456)
                    throw new InvalidOperationException("The second client's write was not visible.");
            }
            Console.WriteLine("PASS");
            return 0;
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine(exception);
            return 1;
        }
        finally
        {
            if (rigObject != null && Marshal.IsComObject(rigObject))
                Marshal.ReleaseComObject(rigObject);
            if (rootObject != null && Marshal.IsComObject(rootObject))
                Marshal.ReleaseComObject(rootObject);
            CoUninitialize();
        }
    }
}
