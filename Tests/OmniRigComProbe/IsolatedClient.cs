using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Threading;

[ComVisible(true)]
[ClassInterface(ClassInterfaceType.AutoDispatch)]
public sealed class TestEventSink
{
    private int _calls;
    private int _invalid;
    public int Calls { get { return Volatile.Read(ref _calls); } }
    public int Invalid { get { return Volatile.Read(ref _invalid); } }

    public void VisibleChange() { Interlocked.Increment(ref _calls); }
    public void RigTypeChange(int rig) { Record(rig == 1); }
    public void StatusChange(int rig) { Record(rig == 2); }
    public void ParamsChange(int rig, int parameters) { Record(rig == 1 && parameters == 42); }
    public void CustomReply(int rig, object command, object reply)
    {
        var sent = command as byte[];
        var received = reply as byte[];
        Record(rig == 2 && sent != null && received != null
            && sent.Length == 2 && sent[0] == 1 && sent[1] == 2
            && received.Length == 2 && received[0] == 3 && received[1] == 4);
    }

    private void Record(bool valid)
    {
        if (!valid) Interlocked.Increment(ref _invalid);
        Interlocked.Increment(ref _calls);
    }
}

internal static class Program
{
    [DllImport("ole32.dll")]
    private static extern int CoInitializeEx(IntPtr reserved, uint flags);
    [DllImport("ole32.dll")]
    private static extern void CoUninitialize();
    [DllImport("ole32.dll")]
    private static extern int CoCreateInstance(ref Guid clsid, IntPtr outer, uint context,
        ref Guid iid, out IntPtr instance);

    private static int Main(string[] args)
    {
        if (args.Length != 1 || (args[0] != "first" && args[0] != "second"
            && args[0] != "crash" && args[0] != "verify" && args[0] != "single"
            && args[0] != "events-first" && args[0] != "events-second"))
            return 2;
        int hr = CoInitializeEx(IntPtr.Zero, 0);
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
            if (args[0] == "events-first" || args[0] == "events-second")
                return TestEvents(rootObject, root, args[0] == "events-first");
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

    private static int TestEvents(object rootObject, dynamic root, bool first)
    {
    var container = (IConnectionPointContainer)rootObject;
    var eventId = new Guid("89883df8-d4bf-4c26-8488-04d79dd425c8");
    IConnectionPoint point;
    container.FindConnectionPoint(ref eventId, out point);
    var sink = new TestEventSink();
    int cookie;
    point.Advise(sink, out cookie);
    bool subscribed = true;
    try
        {
        Console.WriteLine("READY events architecture={0} pid={1}",
            IntPtr.Size == 4 ? "x86" : "x64", Process.GetCurrentProcess().Id);
        if (first)
            {
            Console.ReadLine();
            if (sink.Calls != 10 || sink.Invalid != 0)
                throw new InvalidOperationException("The first sink did not receive both event batches.");
            }
        else
            {
            root.FireEvents();
            if (sink.Calls != 5 || sink.Invalid != 0)
                throw new InvalidOperationException("The second sink did not receive a valid event batch.");
            point.Unadvise(cookie);
            subscribed = false;
            root.FireEvents();
            if (sink.Calls != 5)
                throw new InvalidOperationException("The second sink received events after Unadvise.");
        }
        if (subscribed)
        {
            point.Unadvise(cookie);
            subscribed = false;
            root.FireEvents();
            if (sink.Calls != 10)
                throw new InvalidOperationException("The first sink received events after Unadvise.");
        }
        Console.WriteLine("PASS");
        return 0;
    }
    finally
    {
        if (subscribed) point.Unadvise(cookie);
        Marshal.ReleaseComObject(point);
        GC.KeepAlive(sink);
    }
    }
}
