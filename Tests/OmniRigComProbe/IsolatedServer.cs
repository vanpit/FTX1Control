using System;
using System.Runtime.InteropServices;
using System.Threading;

[ComVisible(true)]
[Guid("00000001-0000-0000-C000-000000000046")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface ITestClassFactory
{
    [PreserveSig]
    int CreateInstance(IntPtr outer, ref Guid iid, out IntPtr instance);
    [PreserveSig]
    int LockServer(int locked);
}

[ComVisible(true)]
[ClassInterface(ClassInterfaceType.None)]
public sealed class TestClassFactory : ITestClassFactory
{
    private readonly TestRoot _root = new TestRoot();

    public int CreateInstance(IntPtr outer, ref Guid iid, out IntPtr instance)
    {
        instance = IntPtr.Zero;
        if (outer != IntPtr.Zero)
            return unchecked((int)0x80040110);
        IntPtr dispatch = Marshal.GetIDispatchForObject(_root);
        try { return Marshal.QueryInterface(dispatch, ref iid, out instance); }
        finally { Marshal.Release(dispatch); }
    }

    public int LockServer(int locked) { return 0; }
}

[ComVisible(true)]
[ClassInterface(ClassInterfaceType.AutoDispatch)]
public sealed class TestRoot
{
    private readonly TestRig _rig = new TestRig();
    public object Rig { get { return _rig; } }
}

[ComVisible(true)]
[ClassInterface(ClassInterfaceType.AutoDispatch)]
public sealed class TestRig
{
    private int _value;
    private readonly string _identity = Guid.NewGuid().ToString();

    public string Identity { get { return _identity; } }
    public int Value
    {
        get { return Interlocked.CompareExchange(ref _value, 0, 0); }
        set { Interlocked.Exchange(ref _value, value); }
    }

    public int CallContextResult()
    {
        Guid iid = new Guid("0000013E-0000-0000-C000-000000000046");
        IntPtr context;
        int hr = Native.CoGetCallContext(ref iid, out context);
        if (context != IntPtr.Zero) Marshal.Release(context);
        return hr;
    }

    public string SecuritySummary()
    {
        uint service;
        uint level;
        int hr = Native.CoQueryClientBlanket(out service, IntPtr.Zero, IntPtr.Zero,
            out level, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
        return String.Format("{0:X8}/{1}/{2}", unchecked((uint)hr), service, level);
    }
}

internal static class Native
{
    [DllImport("ole32.dll")]
    internal static extern int CoInitializeEx(IntPtr reserved, uint flags);
    [DllImport("ole32.dll")]
    internal static extern void CoUninitialize();
    [DllImport("ole32.dll")]
    internal static extern int CoRegisterClassObject(ref Guid clsid, IntPtr factory,
        uint context, uint flags, out uint cookie);
    [DllImport("ole32.dll")]
    internal static extern int CoRevokeClassObject(uint cookie);
    [DllImport("ole32.dll")]
    internal static extern int CoGetCallContext(ref Guid iid, out IntPtr context);
    [DllImport("ole32.dll")]
    internal static extern int CoQueryClientBlanket(out uint service, IntPtr authorization,
        IntPtr principal, out uint level, IntPtr impersonation, IntPtr privileges, IntPtr capabilities);
}

internal static class Program
{
    private static int Main()
    {
        int hr = Native.CoInitializeEx(IntPtr.Zero, 0);
        if (hr < 0)
        {
            Console.Error.WriteLine("CoInitializeEx: 0x{0:X8}", unchecked((uint)hr));
            return 1;
        }

        var factory = new TestClassFactory();
        IntPtr pointer = Marshal.GetIUnknownForObject(factory);
        uint cookie = 0;
        int result = 0;
        try
        {
            Guid clsid = new Guid("f57ae5a4-c735-493e-8aa6-4b060cfec2ac");
            hr = Native.CoRegisterClassObject(ref clsid, pointer, 4, 1, out cookie);
            if (hr < 0)
            {
                Console.Error.WriteLine("CoRegisterClassObject: 0x{0:X8}", unchecked((uint)hr));
                result = 1;
            }
            else
            {
                Console.WriteLine("READY");
                Console.ReadLine();
            }
        }
        finally
        {
            if (cookie != 0)
            {
                hr = Native.CoRevokeClassObject(cookie);
                if (hr < 0)
                {
                    Console.Error.WriteLine("CoRevokeClassObject: 0x{0:X8}", unchecked((uint)hr));
                    result = 1;
                }
            }
            Marshal.Release(pointer);
            GC.KeepAlive(factory);
            Native.CoUninitialize();
        }
        return result;
    }
}
