using System;
using System.Runtime.InteropServices;
using Microsoft.Win32;

internal static class Program
{
    // This CLSID is reserved for the isolated test server, never the installed OmniRig.
    private static readonly Guid[] TestClasses =
    {
        new Guid("f57ae5a4-c735-493e-8aa6-4b060cfec2ac"),
        new Guid("a698e08f-cc85-4295-a53b-ea67e08e5714")
    };
    private static readonly Guid IUnknown = new Guid("00000000-0000-0000-C000-000000000046");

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
        if (args.Length != 1 || args[0] != "--expect-unregistered")
        {
            Console.Error.WriteLine("Only --expect-unregistered is supported; no COM server is started by this test.");
            return 2;
        }

        foreach (var testClass in TestClasses)
        foreach (RegistryHive hive in new[] { RegistryHive.CurrentUser, RegistryHive.LocalMachine })
        foreach (RegistryView view in new[] { RegistryView.Registry32, RegistryView.Registry64 })
        {
            using (var root = RegistryKey.OpenBaseKey(hive, view))
            using (var key = root.OpenSubKey(@"Software\Classes\CLSID\" + testClass.ToString("B")))
            {
                if (key != null)
                {
                    Console.Error.WriteLine("The isolated test CLSID {0} is registered; refusing activation.", testClass);
                    return 2;
                }
            }
        }

        var init = CoInitializeEx(IntPtr.Zero, 2);
        if (init < 0)
        {
            Console.Error.WriteLine("CoInitializeEx failed: 0x{0:X8}", unchecked((uint)init));
            return 1;
        }
        try
        {
            foreach (var testClass in TestClasses)
            {
                var clsid = testClass;
                var iid = IUnknown;
                IntPtr instance;
                int hr = CoCreateInstance(ref clsid, IntPtr.Zero, 4, ref iid, out instance);
                if (instance != IntPtr.Zero)
                    Marshal.Release(instance);
                Console.WriteLine("architecture={0}; CLSID={1}; CLSCTX_LOCAL_SERVER; HRESULT=0x{2:X8}",
                    IntPtr.Size == 4 ? "x86" : "x64", clsid, unchecked((uint)hr));
                if (hr != unchecked((int)0x80040154)) return 1;
            }
            return 0;
        }
        finally
        {
            CoUninitialize();
        }
    }
}
