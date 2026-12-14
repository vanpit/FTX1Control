using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Threading;
using System.Threading.Tasks;
using DISPPARAMS = System.Runtime.InteropServices.ComTypes.DISPPARAMS;
using EXCEPINFO = System.Runtime.InteropServices.ComTypes.EXCEPINFO;
using CONNECTDATA = System.Runtime.InteropServices.ComTypes.CONNECTDATA;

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

[ComVisible(true)]
[Guid("2219175F-E561-47E7-AD17-73C4D8891AA1")]
[InterfaceType(ComInterfaceType.InterfaceIsIDispatch)]
public interface IOriginalEventSink
{
    [DispId(1)] void VisibleChange();
    [DispId(2)] void RigTypeChange(int rigNumber);
    [DispId(3)] void StatusChange(int rigNumber);
    [DispId(4)] void ParamsChange(int rigNumber, int parameters);
    [DispId(5)] void CustomReply(int rigNumber, object command, object reply);
}

[ComVisible(true)]
[ClassInterface(ClassInterfaceType.None)]
[ComDefaultInterface(typeof(IOriginalEventSink))]
public sealed class OriginalEventSink : IOriginalEventSink
{
    private int _calls;
    private int _invalid;
    public int Calls { get { return Volatile.Read(ref _calls); } }
    public int Invalid { get { return Volatile.Read(ref _invalid); } }
    public void VisibleChange() { Record(true); }
    public void RigTypeChange(int rigNumber) { Record(rigNumber == 1); }
    public void StatusChange(int rigNumber) { Record(rigNumber == 2); }
    public void ParamsChange(int rigNumber, int parameters) { Record(rigNumber == 1 && parameters == 42); }
    public void CustomReply(int rigNumber, object command, object reply)
    {
        var sent = command as byte[];
        var received = reply as byte[];
        Record(rigNumber == 2 && sent != null && received != null
            && sent.Length == 2 && sent[0] == 1 && sent[1] == 2
            && received.Length == 2 && received[0] == 3 && received[1] == 4);
    }
    private void Record(bool valid)
    {
        if (!valid) Interlocked.Increment(ref _invalid);
        Interlocked.Increment(ref _calls);
    }
}

[ComVisible(true)]
[ClassInterface(ClassInterfaceType.None)]
[ComDefaultInterface(typeof(IOriginalEventSink))]
public sealed class LiveEventSink : IOriginalEventSink
{
    private readonly Action _reenter;
    private readonly object _sync = new object();
    private int _first;
    private int _second;
    private int _calls;
    private int _errors;
    public LiveEventSink(Action reenter) { _reenter = reenter; }
    public int Calls { get { lock (_sync) return _calls; } }
    public int Errors { get { lock (_sync) return _errors; } }
    public int Mask(int rig) { lock (_sync) return rig == 1 ? _first : _second; }
    public void VisibleChange() { lock (_sync) _errors++; }
    public void RigTypeChange(int rig) { lock (_sync) _errors++; }
    public void StatusChange(int rig) { lock (_sync) _errors++; }
    public void CustomReply(int rig, object command, object reply) { lock (_sync) _errors++; }
    public void ParamsChange(int rig, int parameters)
    {
        try { _reenter(); }
        catch (COMException) { lock (_sync) _errors++; }
        lock (_sync)
        {
            if (rig == 1) _first |= parameters;
            else if (rig == 2) _second |= parameters;
            else _errors++;
            _calls++;
        }
    }
}

[ComVisible(true)]
[ClassInterface(ClassInterfaceType.None)]
[ComDefaultInterface(typeof(IOriginalEventSink))]
public sealed class StatusEventSink : IOriginalEventSink
{
    private readonly Func<int, int> _readStatus;
    private readonly object _sync = new object();
    private readonly int[,] _counts = new int[2, 2];
    private int _errors;
    public StatusEventSink(Func<int, int> readStatus) { _readStatus = readStatus; }
    public int Count(int rig, int status) { lock (_sync) return _counts[rig - 1, status - 3]; }
    public int Errors { get { lock (_sync) return _errors; } }
    public void VisibleChange() { lock (_sync) _errors++; }
    public void RigTypeChange(int rig) { lock (_sync) _errors++; }
    public void ParamsChange(int rig, int parameters) { lock (_sync) _errors++; }
    public void CustomReply(int rig, object command, object reply) { lock (_sync) _errors++; }
    public void StatusChange(int rig)
    {
        try
        {
            int status = _readStatus(rig);
            lock (_sync)
            {
                if (rig < 1 || rig > 2 || status < 3 || status > 4) _errors++;
                else _counts[rig - 1, status - 3]++;
            }
        }
        catch (COMException) { lock (_sync) _errors++; }
    }
}

[ComImport]
[Guid("00020400-0000-0000-C000-000000000046")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface INativeDispatch
{
    [PreserveSig] int GetTypeInfoCount(out uint count);
    [PreserveSig] int GetTypeInfo(uint index, uint lcid, out IntPtr info);
    [PreserveSig] int GetIDsOfNames(ref Guid iid, IntPtr names, uint count, uint lcid, IntPtr ids);
    [PreserveSig] int Invoke(int id, ref Guid iid, uint lcid, ushort flags, ref DISPPARAMS parameters,
        [MarshalAs(UnmanagedType.Struct)] out object result, ref EXCEPINFO exception, out uint argumentError);
}

[ComImport]
[Guid("D30A7E51-5862-45B7-BFFA-6415917DA0CF")]
[InterfaceType(ComInterfaceType.InterfaceIsDual)]
internal interface IEarlyBoundRig
{
    [DispId(1)] string RigType { get; }
    [DispId(2)] int ReadableParams { get; }
    [DispId(3)] int WriteableParams { get; }
    [DispId(4)] bool IsParamReadable(int parameter);
    [DispId(5)] bool IsParamWriteable(int parameter);
    [DispId(6)] int Status { get; }
    [DispId(7)] string StatusStr { get; }
    [DispId(8)] int Freq { get; set; }
    [DispId(9)] int FreqA { get; set; }
}

[ComImport]
[Guid("501A2858-3331-467A-837A-989FDEDACC7D")]
[InterfaceType(ComInterfaceType.InterfaceIsDual)]
internal interface IEarlyBoundOmniRig
{
    [DispId(1)] int InterfaceVersion { get; }
    [DispId(2)] int SoftwareVersion { get; }
    [DispId(3)] IEarlyBoundRig Rig1 { get; }
    [DispId(4)] IEarlyBoundRig Rig2 { get; }
    [DispId(5)] bool DialogVisible { get; set; }
}

[ComImport]
[Guid("00000001-0000-0000-C000-000000000046")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface INativeClassFactory
{
    [PreserveSig] int CreateInstance(IntPtr outer, ref Guid iid, out IntPtr instance);
    [PreserveSig] int LockServer(int locked);
}

internal static class Program
{
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetFrequency(IntPtr instance, out int frequency);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int SetFrequency(IntPtr instance, int frequency);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetTypeInfoCount(IntPtr instance, out uint count);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetInterfacePointer(IntPtr instance, out IntPtr value);

    [DllImport("ole32.dll")]
    private static extern int CoInitializeEx(IntPtr reserved, uint flags);
    [DllImport("ole32.dll")]
    private static extern void CoUninitialize();
    [DllImport("ole32.dll")]
    private static extern int CoCreateInstance(ref Guid clsid, IntPtr outer, uint context,
        ref Guid iid, out IntPtr instance);
    [DllImport("ole32.dll")]
    private static extern int CoGetClassObject(ref Guid clsid, uint context, IntPtr serverInfo,
        ref Guid iid, out IntPtr factory);
    [DllImport("oleaut32.dll")]
    private static extern int VariantClear(IntPtr variant);

    private static int Main(string[] args)
    {
        if (args.Length != 1 || (args[0] != "first" && args[0] != "second"
            && args[0] != "crash" && args[0] != "verify" && args[0] != "single"
            && args[0] != "events-first" && args[0] != "events-second"
            && args[0] != "prototype-first" && args[0] != "prototype-second"
            && args[0] != "prototype-abandon" && args[0] != "prototype-recover"
            && args[0] != "factory-parents"
            && args[0] != "cat-bridge" && args[0] != "cat-status" && args[0] != "cat-first" && args[0] != "cat-second"
            && args[0] != "cat-stale-routing"
            && args[0] != "cat-status-first" && args[0] != "cat-status-second"
            && args[0] != "cat-events-first" && args[0] != "cat-events-second"))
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
            if (args[0] == "prototype-first" || args[0] == "prototype-second")
                return TestPrototype(rootObject, args[0] == "prototype-first");
            if (args[0] == "prototype-abandon" || args[0] == "prototype-recover")
                return TestAbandonedPrototypeSink(rootObject, args[0] == "prototype-abandon");
            if (args[0] == "factory-parents")
                return TestFactoryParents(rootObject);
            if (args[0] == "cat-bridge")
                return TestCatBridge(rootObject);
            if (args[0] == "cat-status")
                return TestCatStatus(rootObject);
            if (args[0] == "cat-stale-routing")
                return TestStaleCatRouting(rootObject);
            if (args[0] == "cat-status-first" || args[0] == "cat-status-second")
                return TestConcurrentCatStatus(rootObject, args[0] == "cat-status-first");
            if (args[0] == "cat-first" || args[0] == "cat-second")
                return TestConcurrentCatClients(rootObject, args[0] == "cat-first");
            if (args[0] == "cat-events-first" || args[0] == "cat-events-second")
                return TestConcurrentCatEvents(rootObject, args[0] == "cat-events-first");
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

    private static int TestFactoryParents(object root)
    {
        Guid clsid = new Guid("a698e08f-cc85-4295-a53b-ea67e08e5714");
        Guid iid = new Guid("501A2858-3331-467A-837A-989FDEDACC7D");
        IntPtr firstPointer = IntPtr.Zero, secondPointer = IntPtr.Zero;
        IntPtr factoryPointer = IntPtr.Zero;
        object first = null, second = null, factoryObject = null;
        IEarlyBoundRig firstRig = null, secondRig = null;
        IConnectionPoint firstPoint = null, secondPoint = null;
        int firstCookie = 0, secondCookie = 0;
        try
        {
            int initialLocks = (int)DispatchGet(root, "ParentFactoryLocks");
            Guid factoryId = new Guid("00000001-0000-0000-C000-000000000046");
            Marshal.ThrowExceptionForHR(CoGetClassObject(ref clsid, 4, IntPtr.Zero, ref factoryId, out factoryPointer));
            factoryObject = Marshal.GetObjectForIUnknown(factoryPointer);
            var factory = (INativeClassFactory)factoryObject;
            int beforeLocks = (int)DispatchGet(root, "ParentFactoryLocks");
            int lockResult = factory.LockServer(1);
            int afterLock = (int)DispatchGet(root, "ParentFactoryLocks");
            int unlockResult = factory.LockServer(0);
            int afterUnlock = (int)DispatchGet(root, "ParentFactoryLocks");
            Marshal.ReleaseComObject(factoryObject);
            factoryObject = null;
            Marshal.Release(factoryPointer);
            factoryPointer = IntPtr.Zero;
            int afterRelease = (int)DispatchGet(root, "ParentFactoryLocks");
            for (int attempt = 0; afterRelease != initialLocks && attempt < 100; attempt++)
            {
                System.Threading.Thread.Sleep(50);
                afterRelease = (int)DispatchGet(root, "ParentFactoryLocks");
            }
            Console.WriteLine("Factory lock probe: results 0x{0:X8}, 0x{1:X8}; counts {2}, {3}, {4}, {5}, {6}.",
                unchecked((uint)lockResult), unchecked((uint)unlockResult), initialLocks, beforeLocks, afterLock,
                afterUnlock, afterRelease);
            if (lockResult != 0 || unlockResult != 0)
                throw new InvalidOperationException("Remote LockServer failed.");
            if (afterRelease != initialLocks)
                throw new InvalidOperationException("The released factory proxy retained a server lock.");
            Marshal.ThrowExceptionForHR(CoCreateInstance(ref clsid, IntPtr.Zero, 4, ref iid, out firstPointer));
            Marshal.ThrowExceptionForHR(CoCreateInstance(ref clsid, IntPtr.Zero, 4, ref iid, out secondPointer));
            if (firstPointer == secondPointer)
                throw new InvalidOperationException("The class factory reused a parent object.");
            first = Marshal.GetObjectForIUnknown(firstPointer);
            second = Marshal.GetObjectForIUnknown(secondPointer);
            firstRig = ((IEarlyBoundOmniRig)first).Rig1;
            secondRig = ((IEarlyBoundOmniRig)second).Rig2;
            firstRig.FreqA = 14299000;
            if (secondRig.FreqA != 14299000)
                throw new InvalidOperationException("Factory parents did not share the radio state.");
            var eventId = new Guid("2219175F-E561-47E7-AD17-73C4D8891AA1");
            ((IConnectionPointContainer)first).FindConnectionPoint(ref eventId, out firstPoint);
            ((IConnectionPointContainer)second).FindConnectionPoint(ref eventId, out secondPoint);
            var firstSink = new OriginalEventSink();
            var secondSink = new OriginalEventSink();
            firstPoint.Advise(firstSink, out firstCookie);
            secondPoint.Advise(secondSink, out secondCookie);
            Console.WriteLine("PASS factory parents architecture={0}", IntPtr.Size == 4 ? "x86" : "x64");
            return 0;
        }
        finally
        {
            if (firstCookie != 0 && firstPoint != null) firstPoint.Unadvise(firstCookie);
            if (secondCookie != 0 && secondPoint != null) secondPoint.Unadvise(secondCookie);
            if (firstPoint != null && Marshal.IsComObject(firstPoint)) Marshal.ReleaseComObject(firstPoint);
            if (secondPoint != null && Marshal.IsComObject(secondPoint)) Marshal.ReleaseComObject(secondPoint);
            if (firstRig != null && Marshal.IsComObject(firstRig)) Marshal.ReleaseComObject(firstRig);
            if (secondRig != null && Marshal.IsComObject(secondRig)) Marshal.ReleaseComObject(secondRig);
            if (first != null && Marshal.IsComObject(first)) Marshal.ReleaseComObject(first);
            if (second != null && Marshal.IsComObject(second)) Marshal.ReleaseComObject(second);
            if (factoryObject != null && Marshal.IsComObject(factoryObject)) Marshal.ReleaseComObject(factoryObject);
            if (firstPointer != IntPtr.Zero) Marshal.Release(firstPointer);
            if (secondPointer != IntPtr.Zero) Marshal.Release(secondPointer);
            if (factoryPointer != IntPtr.Zero) Marshal.Release(factoryPointer);
        }
    }

    private static int TestCatBridge(object root)
    {
        object rig1 = DispatchGet(root, "Rig1");
        object rig2 = DispatchGet(root, "Rig2");
        object mainRig = DispatchGet(root, "MainRig");
        object subRig = DispatchGet(root, "SubRig");
        object parent = DispatchGet(root, "OmniRig");
        IConnectionPoint point = null;
        int cookie = 0;
        try
        {
            DispatchSet(root, "Frame", "RI00000000;FT0;ST0;FA014074000;FB007100000;MD02;MD17;");
            if ((int)DispatchGet(mainRig, "Freq") != 14074000 || (int)DispatchGet(subRig, "Freq") != 7100000
                || (int)DispatchGet(mainRig, "Mode") != 0x02000000 || (int)DispatchGet(subRig, "Mode") != 0x01000000)
                throw new InvalidOperationException("MAIN and SUB profiles did not expose their own CAT state.");
            int before = (int)DispatchGet(root, "WriteCount");
            DispatchSet(mainRig, "FreqB", 7101000);
            if ((int)DispatchGet(root, "WriteCount") != before)
                throw new InvalidOperationException("MAIN profile wrote the SUB frequency.");
            DispatchSet(root, "Frame", "FT1;ST1;");
            if ((int)DispatchGet(mainRig, "Freq") != 14074000 || (int)DispatchGet(subRig, "Freq") != 7100000
                || (int)DispatchGet(rig1, "Freq") != 14074000)
                throw new InvalidOperationException("Profiles did not retain their receive sides during SPLIT.");
            DispatchSet(root, "Frame", "FT0;ST0;");
            var container = (IConnectionPointContainer)parent;
            var eventId = new Guid("2219175F-E561-47E7-AD17-73C4D8891AA1");
            container.FindConnectionPoint(ref eventId, out point);
            var sink = new LiveEventSink(() => DispatchGet(rig1, "FreqA"));
            point.Advise(sink, out cookie);
            for (int i = 0; i < 200; i++)
                if ((int)DispatchGet(rig1, "FreqA") != 14074000 || (int)DispatchGet(rig2, "FreqB") != 7100000)
                    throw new InvalidOperationException("COM did not read shared confirmed CAT state.");
            if ((int)DispatchGet(root, "WriteCount") != before)
                throw new InvalidOperationException("COM reads generated CAT traffic.");
            DispatchSet(rig1, "FreqA", 14075000);
            if ((int)DispatchGet(root, "WriteCount") != before + 1
                || (string)DispatchGet(root, "LastWrite") != "FA014075000;"
                || (int)DispatchGet(rig2, "FreqA") != 14074000)
                throw new InvalidOperationException("COM write was not sent once or was prematurely confirmed.");
            Thread.Sleep(100);
            if (sink.Calls != 0) throw new InvalidOperationException("An unconfirmed write generated an event.");
            DispatchSet(root, "Frame", "FA014075000;TX1;");
            const int frequencyMask = 0x00000002 | 0x00000004;
            if (!SpinWait.SpinUntil(() => (sink.Mask(1) & frequencyMask) == frequencyMask
                    && (sink.Mask(2) & frequencyMask) == frequencyMask, TimeSpan.FromSeconds(5))
                || sink.Errors != 0)
                throw new InvalidOperationException("Confirmed CAT frequency events or reentrant reads failed.");
            Thread.Sleep(100);
            int callsBeforeDuplicate = sink.Calls;
            DispatchSet(root, "Frame", "FA014075000;TX1;");
            Thread.Sleep(100);
            if (sink.Calls != callsBeforeDuplicate)
                throw new InvalidOperationException("Repeated unchanged CAT frames generated events.");
            if ((int)DispatchGet(rig1, "FreqA") != 14075000 || (int)DispatchGet(rig2, "FreqA") != 14075000)
                throw new InvalidOperationException("CAT Auto Information did not synchronize both COM rigs.");
            try
            {
                DispatchSet(rig2, "FreqB", 7101000);
                throw new InvalidOperationException("COM tuning was accepted while TX was confirmed.");
            }
            catch (COMException) { }
            if ((int)DispatchGet(root, "WriteCount") != before + 1)
                throw new InvalidOperationException("A rejected TX-time command reached CAT.");
            DispatchSet(root, "Frame", "RX;");
            DispatchSet(rig2, "FreqB", 7101000);
            if ((int)DispatchGet(root, "WriteCount") != before + 2
                || (string)DispatchGet(root, "LastWrite") != "FB007101000;"
                || (int)DispatchGet(rig1, "FreqB") != 7100000)
                throw new InvalidOperationException("RIG2 did not send one unconfirmed CAT command.");
            DispatchSet(root, "Frame", "FB007101000;");
            if ((int)DispatchGet(rig1, "FreqB") != 7101000 || (int)DispatchGet(rig2, "FreqB") != 7101000)
                throw new InvalidOperationException("RIG2 confirmation was not shared.");
            point.Unadvise(cookie);
            cookie = 0;
            Thread.Sleep(100);
            int callsAfterUnadvise = sink.Calls;
            DispatchSet(root, "Frame", "FA014079000;");
            Thread.Sleep(100);
            if (sink.Calls != callsAfterUnadvise)
                throw new InvalidOperationException("Events continued after Unadvise.");
            DispatchSet(root, "Connected", false);
            if ((int)DispatchGet(rig1, "FreqA") != 0 || (int)DispatchGet(rig2, "Status") != 3)
                throw new InvalidOperationException("Disconnect retained a confirmed frequency or online status.");
            try
            {
                DispatchSet(rig1, "FreqA", 14076000);
                throw new InvalidOperationException("A disconnected radio accepted a COM command.");
            }
            catch (COMException) { }
            DispatchSet(root, "Connected", true);
            if ((int)DispatchGet(rig1, "FreqA") != 0)
                throw new InvalidOperationException("Reconnect reused a stale confirmation.");
            DispatchSet(root, "Frame", "RI00000000;FT0;ST0;FA014080000;FB007110000;MD02;MD17;");
            if ((int)DispatchGet(rig1, "FreqA") != 14080000 || (int)DispatchGet(rig2, "FreqB") != 7110000)
                throw new InvalidOperationException("COM did not observe the reconnected CAT session.");
            Console.WriteLine("PASS CAT bridge architecture={0}", IntPtr.Size == 4 ? "x86" : "x64");
            return 0;
        }
        finally
        {
            if (cookie != 0 && point != null) point.Unadvise(cookie);
            if (point != null && Marshal.IsComObject(point)) Marshal.ReleaseComObject(point);
            if (Marshal.IsComObject(parent)) Marshal.ReleaseComObject(parent);
            if (Marshal.IsComObject(subRig)) Marshal.ReleaseComObject(subRig);
            if (Marshal.IsComObject(mainRig)) Marshal.ReleaseComObject(mainRig);
            if (Marshal.IsComObject(rig2)) Marshal.ReleaseComObject(rig2);
            if (Marshal.IsComObject(rig1)) Marshal.ReleaseComObject(rig1);
        }
    }

    private static int TestCatStatus(object root)
    {
        object parent = DispatchGet(root, "NewOmniRig");
        object rig1 = DispatchGet(parent, "Rig1");
        object rig2 = DispatchGet(parent, "Rig2");
        IConnectionPoint point = null;
        int cookie = 0;
        try
        {
            var container = (IConnectionPointContainer)parent;
            var iid = new Guid("2219175F-E561-47E7-AD17-73C4D8891AA1");
            container.FindConnectionPoint(ref iid, out point);
            var sink = new StatusEventSink(rig => (int)DispatchGet(rig == 1 ? rig1 : rig2, "Status"));
            point.Advise(sink, out cookie);
            DispatchSet(root, "Connected", false);
            if (!SpinWait.SpinUntil(() => sink.Count(1, 3) == 1 && sink.Count(2, 3) == 1,
                    TimeSpan.FromSeconds(5)) || sink.Errors != 0)
                throw new InvalidOperationException("Disconnect status events or reentrant reads failed.");
            DispatchSet(root, "Connected", true);
            if (!SpinWait.SpinUntil(() => sink.Count(1, 4) == 1 && sink.Count(2, 4) == 1,
                    TimeSpan.FromSeconds(5)) || sink.Errors != 0)
                throw new InvalidOperationException("Reconnect status events or reentrant reads failed.");
            point.Unadvise(cookie);
            cookie = 0;
            DispatchSet(root, "Connected", false);
            DispatchSet(root, "Connected", true);
            Thread.Sleep(100);
            if (sink.Count(1, 3) != 1 || sink.Count(2, 3) != 1 || sink.Errors != 0)
                throw new InvalidOperationException("Status events continued after Unadvise.");
            Console.WriteLine("PASS CAT status architecture={0}", IntPtr.Size == 4 ? "x86" : "x64");
            return 0;
        }
        finally
        {
            if (cookie != 0 && point != null) point.Unadvise(cookie);
            if (point != null && Marshal.IsComObject(point)) Marshal.ReleaseComObject(point);
            if (Marshal.IsComObject(rig2)) Marshal.ReleaseComObject(rig2);
            if (Marshal.IsComObject(rig1)) Marshal.ReleaseComObject(rig1);
            if (Marshal.IsComObject(parent)) Marshal.ReleaseComObject(parent);
        }
    }

    private static int TestConcurrentCatStatus(object root, bool first)
    {
        object parent = DispatchGet(root, "NewOmniRig");
        object rig1 = DispatchGet(parent, "Rig1");
        object rig2 = DispatchGet(parent, "Rig2");
        IConnectionPoint point = null;
        int cookie = 0;
        try
        {
            var container = (IConnectionPointContainer)parent;
            var iid = new Guid("2219175F-E561-47E7-AD17-73C4D8891AA1");
            container.FindConnectionPoint(ref iid, out point);
            var sink = new StatusEventSink(rig => (int)DispatchGet(rig == 1 ? rig1 : rig2, "Status"));
            point.Advise(sink, out cookie);
            if (first)
            {
                Console.WriteLine("READY CAT status observer");
                Console.ReadLine();
            }
            else DispatchSet(root, "Connected", false);
            if (!SpinWait.SpinUntil(() => sink.Count(1, 3) == 1 && sink.Count(2, 3) == 1,
                    TimeSpan.FromSeconds(5)) || sink.Errors != 0)
                throw new InvalidOperationException("Concurrent subscriber missed disconnect status.");
            Console.WriteLine(first ? "PASS CAT status observer offline" : "READY CAT status offline");
            Console.ReadLine();
            if (!first) DispatchSet(root, "Connected", true);
            if (!SpinWait.SpinUntil(() => sink.Count(1, 4) == 1 && sink.Count(2, 4) == 1,
                    TimeSpan.FromSeconds(5)) || sink.Errors != 0)
                throw new InvalidOperationException("Concurrent subscriber missed reconnect status.");
            Console.WriteLine(first ? "PASS CAT status observer" : "PASS CAT status actor");
            return 0;
        }
        finally
        {
            if (cookie != 0 && point != null) point.Unadvise(cookie);
            if (point != null && Marshal.IsComObject(point)) Marshal.ReleaseComObject(point);
            if (Marshal.IsComObject(rig2)) Marshal.ReleaseComObject(rig2);
            if (Marshal.IsComObject(rig1)) Marshal.ReleaseComObject(rig1);
            if (Marshal.IsComObject(parent)) Marshal.ReleaseComObject(parent);
        }
    }

    private static int TestStaleCatRouting(object root)
    {
        object rig = DispatchGet(root, "Rig1");
        try
        {
            DispatchSet(root, "Frame", "RI00000000;FT0;ST0;FA014074000;FB007100000;MD02;MD17;");
            foreach (string property in new[] { "Freq", "FreqRestored", "Mode", "Vfo", "FreqA" })
            {
                DispatchSet(root, "Frame", "FT0;ST0;");
                int before = (int)DispatchGet(root, "WriteCount");
                DispatchSet(root, "HoldCommands", true);
                Task<bool> command = null;
                try
                {
                    int value = property == "Mode" ? 0x04000000 : property == "Vfo" ? 0x00001000 : 14077000;
                    command = Task.Run(() =>
                    {
                        try { DispatchSet(rig, property == "FreqRestored" ? "Freq" : property, value); return true; }
                        catch (COMException) { return false; }
                    });
                    if (!SpinWait.SpinUntil(() => (int)DispatchGet(root, "QueuedCommands") == 1, TimeSpan.FromSeconds(5)))
                        throw new InvalidOperationException("The COM command did not reach the shared CAT queue.");
                    DispatchSet(root, "Frame", property == "FreqRestored" || property == "Vfo"
                        ? "FT1;FT0;" : "FT1;");
                }
                finally { DispatchSet(root, "HoldCommands", false); }
                if (!command.Wait(TimeSpan.FromSeconds(5)))
                    throw new InvalidOperationException("The queued COM command did not complete.");
                bool fixedVfo = property == "FreqA";
                int after = (int)DispatchGet(root, "WriteCount");
                if (command.Result != fixedVfo || after != before + (fixedVfo ? 1 : 0))
                    throw new InvalidOperationException(string.Format(
                        "A stale route was accepted or an explicit VFO was rejected: property={0}, accepted={1}, writes={2}->{3}, last={4}.",
                        property, command.Result, before, after, DispatchGet(root, "LastWrite")));
                if (fixedVfo) DispatchSet(root, "Frame", "FA014077000;");
            }
            foreach (bool transmitAtRequest in new[] { false, true })
            {
                DispatchSet(root, "Frame", transmitAtRequest ? "TX1;" : "RX;");
                int before = (int)DispatchGet(root, "WriteCount");
                DispatchSet(root, "HoldCommands", true);
                Task<bool> command = null;
                try
                {
                    command = Task.Run(() =>
                    {
                        try { DispatchSet(rig, "FreqA", 14078000); return true; }
                        catch (COMException) { return false; }
                    });
                    if (!SpinWait.SpinUntil(() => (int)DispatchGet(root, "QueuedCommands") == 1, TimeSpan.FromSeconds(5)))
                        throw new InvalidOperationException("The TX safety command did not reach the CAT queue.");
                    DispatchSet(root, "Frame", transmitAtRequest ? "RX;" : "TX1;RX;");
                }
                finally { DispatchSet(root, "HoldCommands", false); }
                if (!command.Wait(TimeSpan.FromSeconds(5)) || command.Result
                    || (int)DispatchGet(root, "WriteCount") != before)
                    throw new InvalidOperationException("A queued command survived a transmit transition.");
            }
            int beforeExpiry = (int)DispatchGet(root, "WriteCount");
            DispatchSet(root, "HoldCommands", true);
            Task<bool> expired = null;
            try
            {
                expired = Task.Run(() =>
                {
                    try { DispatchSet(rig, "FreqA", 14079000); return true; }
                    catch (COMException) { return false; }
                });
                if (!SpinWait.SpinUntil(() => (int)DispatchGet(root, "QueuedCommands") == 1, TimeSpan.FromSeconds(5)))
                    throw new InvalidOperationException("The expiring command did not reach the CAT queue.");
                Thread.Sleep(900);
            }
            finally { DispatchSet(root, "HoldCommands", false); }
            if (!expired.Wait(TimeSpan.FromSeconds(5)) || expired.Result
                || (int)DispatchGet(root, "WriteCount") != beforeExpiry)
                throw new InvalidOperationException("An expired COM command reached CAT.");
            Console.WriteLine("PASS CAT stale routing architecture={0}", IntPtr.Size == 4 ? "x86" : "x64");
            return 0;
        }
        finally
        {
            if (Marshal.IsComObject(rig)) Marshal.ReleaseComObject(rig);
        }
    }

    private static int TestConcurrentCatClients(object root, bool first)
    {
        object rig1 = DispatchGet(root, "Rig1");
        object rig2 = DispatchGet(root, "Rig2");
        try
        {
            if (first)
            {
                DispatchSet(root, "Frame", "RI00000000;FT0;ST0;FA014074000;FB007100000;MD02;MD17;");
                DispatchSet(rig1, "FreqA", 14076000);
                DispatchSet(root, "Frame", "FA014076000;");
                Console.WriteLine("READY CAT client");
                Console.ReadLine();
                if ((int)DispatchGet(rig1, "FreqB") != 7102000)
                    throw new InvalidOperationException("The second client's CAT confirmation was not shared.");
            }
            else
            {
                if ((int)DispatchGet(rig2, "FreqA") != 14076000)
                    throw new InvalidOperationException("The first client's CAT confirmation was not shared.");
                DispatchSet(rig2, "FreqB", 7102000);
                DispatchSet(root, "Frame", "FB007102000;");
            }
            Console.WriteLine("PASS CAT concurrent client");
            return 0;
        }
        finally
        {
            if (Marshal.IsComObject(rig2)) Marshal.ReleaseComObject(rig2);
            if (Marshal.IsComObject(rig1)) Marshal.ReleaseComObject(rig1);
        }
    }

    private static int TestConcurrentCatEvents(object root, bool first)
    {
        object parent = DispatchGet(root, "NewOmniRig");
        object rig = DispatchGet(parent, "Rig1");
        IConnectionPoint point = null;
        int cookie = 0;
        try
        {
            var container = (IConnectionPointContainer)parent;
            var iid = new Guid("2219175F-E561-47E7-AD17-73C4D8891AA1");
            container.FindConnectionPoint(ref iid, out point);
            var sink = new LiveEventSink(() => DispatchGet(rig, "FreqA"));
            point.Advise(sink, out cookie);
            if (first)
            {
                Console.WriteLine("READY CAT events");
                Console.ReadLine();
            }
            else DispatchSet(root, "Frame", "FA014222000;");
            const int mask = 0x00000002 | 0x00000004;
            if (!SpinWait.SpinUntil(() => (sink.Mask(1) & mask) == mask
                    && (sink.Mask(2) & mask) == mask, TimeSpan.FromSeconds(5))
                || sink.Errors != 0 || (int)DispatchGet(rig, "FreqA") != 14222000)
                throw new InvalidOperationException("Concurrent COM subscribers did not receive CAT changes.");
            Console.WriteLine("PASS CAT concurrent events");
            return 0;
        }
        finally
        {
            if (cookie != 0 && point != null) point.Unadvise(cookie);
            if (point != null && Marshal.IsComObject(point)) Marshal.ReleaseComObject(point);
            if (Marshal.IsComObject(rig)) Marshal.ReleaseComObject(rig);
            if (Marshal.IsComObject(parent)) Marshal.ReleaseComObject(parent);
        }
    }

    private static int DispatchId(INativeDispatch dispatch, string name)
    {
        var iid = Guid.Empty;
        var namePointer = Marshal.StringToCoTaskMemUni(name);
        var nameArray = Marshal.AllocCoTaskMem(IntPtr.Size);
        var idPointer = Marshal.AllocCoTaskMem(sizeof(int));
        try
        {
            Marshal.WriteIntPtr(nameArray, namePointer);
            Marshal.ThrowExceptionForHR(dispatch.GetIDsOfNames(ref iid, nameArray, 1, 0, idPointer));
            return Marshal.ReadInt32(idPointer);
        }
        finally
        {
            Marshal.FreeCoTaskMem(idPointer);
            Marshal.FreeCoTaskMem(nameArray);
            Marshal.FreeCoTaskMem(namePointer);
        }
    }

    private static object DispatchGet(object instance, string name)
    {
        var dispatch = (INativeDispatch)instance;
        var iid = Guid.Empty;
        var id = DispatchId(dispatch, name);
        var parameters = new DISPPARAMS();
        var exception = new EXCEPINFO();
        object result;
        uint argumentError;
        int hr = dispatch.Invoke(id, ref iid, 0, 2, ref parameters, out result, ref exception, out argumentError);
        Marshal.ThrowExceptionForHR(hr);
        return result;
    }

    private static void DispatchCall(object instance, string name)
    {
        var dispatch = (INativeDispatch)instance;
        var iid = Guid.Empty;
        var id = DispatchId(dispatch, name);
        var parameters = new DISPPARAMS();
        var exception = new EXCEPINFO();
        object result;
        uint argumentError;
        int hr = dispatch.Invoke(id, ref iid, 0, 1, ref parameters,
            out result, ref exception, out argumentError);
        if (hr < 0 && !string.IsNullOrEmpty(exception.bstrDescription))
            throw new COMException(exception.bstrDescription, exception.scode != 0 ? exception.scode : hr);
        Marshal.ThrowExceptionForHR(hr);
    }

    private static void DispatchSet(object instance, string name, object value)
    {
        var dispatch = (INativeDispatch)instance;
        var iid = Guid.Empty;
        var id = DispatchId(dispatch, name);
        var variant = Marshal.AllocCoTaskMem(IntPtr.Size == 8 ? 24 : 16);
        var namedArgument = Marshal.AllocCoTaskMem(sizeof(int));
        bool initialized = false;
        try
        {
            Marshal.GetNativeVariantForObject(value, variant);
            initialized = true;
            Marshal.WriteInt32(namedArgument, -3);
            var parameters = new DISPPARAMS
            {
                rgvarg = variant,
                rgdispidNamedArgs = namedArgument,
                cArgs = 1,
                cNamedArgs = 1
            };
            var exception = new EXCEPINFO();
            object result;
            uint argumentError;
            Marshal.ThrowExceptionForHR(dispatch.Invoke(id, ref iid, 0, 4, ref parameters,
                out result, ref exception, out argumentError));
        }
        finally
        {
            try { if (initialized) Marshal.ThrowExceptionForHR(VariantClear(variant)); }
            finally
            {
                Marshal.FreeCoTaskMem(namedArgument);
                Marshal.FreeCoTaskMem(variant);
            }
        }
    }

    private static int TestAbandonedPrototypeSink(object root, bool abandon)
    {
        var parent = DispatchGet(root, "OmniRig");
        try
        {
            var container = (IConnectionPointContainer)parent;
            var eventId = new Guid("2219175F-E561-47E7-AD17-73C4D8891AA1");
            IConnectionPoint point;
            container.FindConnectionPoint(ref eventId, out point);
            try
            {
                if (!abandon)
                {
                    DispatchCall(root, "FireOriginalEvents");
                    IEnumConnections connections;
                    point.EnumConnections(out connections);
                    try
                    {
                        if (connections.Next(1, new CONNECTDATA[1], IntPtr.Zero) != 1)
                            throw new InvalidOperationException("The disconnected sink remained registered.");
                    }
                    finally { Marshal.ReleaseComObject(connections); }
                }

                var sink = new OriginalEventSink();
                int cookie;
                point.Advise(sink, out cookie);
                if (abandon)
                {
                    Console.WriteLine("READY abandoned-event-client architecture={0} pid={1}",
                        IntPtr.Size == 4 ? "x86" : "x64", Process.GetCurrentProcess().Id);
                    Console.ReadLine();
                    GC.KeepAlive(sink);
                    Environment.Exit(0);
                }
                try
                {
                    DispatchCall(root, "FireOriginalEvents");
                    if (sink.Calls != 5 || sink.Invalid != 0)
                        throw new InvalidOperationException("Replacement sink did not receive events.");
                }
                finally { point.Unadvise(cookie); }
                Console.WriteLine("PASS abandoned-event-recovery");
                return 0;
            }
            finally { Marshal.ReleaseComObject(point); }
        }
        finally { Marshal.ReleaseComObject(parent); }
    }

    private static int TestPrototype(object root, bool firstClient)
    {
        object rig1 = DispatchGet(root, "Rig1");
        object rig1Again = DispatchGet(root, "Rig1");
        object rig2 = DispatchGet(root, "Rig2");
        try
        {
            if ((int)DispatchGet(rig1, "Rit") != 1 || (int)DispatchGet(rig1, "Xit") != 1)
                throw new InvalidOperationException("Unsupported clarifier state was reported as confirmed.");
            object disabled = DispatchGet(root, "DisabledRig");
            try
            {
                if ((int)DispatchGet(disabled, "Status") != 1
                    || (int)DispatchGet(disabled, "ReadableParams") != 0
                    || (int)DispatchGet(disabled, "WriteableParams") != 0
                    || (int)DispatchGet(disabled, "FreqA") != 0
                    || (int)DispatchGet(disabled, "Mode") != 1)
                    throw new InvalidOperationException("The disabled rig exposed live radio state.");
                DispatchSet(disabled, "FreqA", 14300000);
                if ((int)DispatchGet(rig1, "FreqA") != 14250000)
                    throw new InvalidOperationException("The disabled rig changed the simulated radio.");
            }
            finally { Marshal.ReleaseComObject(disabled); }
            object parent = DispatchGet(root, "OmniRig");
            string parentResult;
            try
            {
                var container = (IConnectionPointContainer)parent;
                var eventId = new Guid("2219175F-E561-47E7-AD17-73C4D8891AA1");
                IConnectionPoint eventPoint;
                container.FindConnectionPoint(ref eventId, out eventPoint);
                try
                {
                    IEnumConnectionPoints pointEnumeration;
                    container.EnumConnectionPoints(out pointEnumeration);
                    try
                    {
                        var points = new IConnectionPoint[1];
                        if (pointEnumeration.Next(1, points, IntPtr.Zero) != 0 || points[0] == null)
                            throw new InvalidOperationException("Event connection point was not enumerated.");
                        Marshal.ReleaseComObject(points[0]);
                        if (pointEnumeration.Next(1, points, IntPtr.Zero) != 1)
                            throw new InvalidOperationException("Connection point enumerator did not end.");
                    }
                    finally { Marshal.ReleaseComObject(pointEnumeration); }

                    ExpectComError(delegate
                    {
                        var missingId = Guid.NewGuid();
                        IConnectionPoint ignored;
                        container.FindConnectionPoint(ref missingId, out ignored);
                    }, unchecked((int)0x80040200));
                    ExpectInvalidAdvise(delegate
                    {
                        int ignored;
                        eventPoint.Advise(new TestEventSink(), out ignored);
                    });
                    var sink = new OriginalEventSink();
                    int cookie;
                    eventPoint.Advise(sink, out cookie);
                    try
                    {
                        ExpectComError(delegate
                        {
                            int ignored;
                            eventPoint.Advise(sink, out ignored);
                        }, unchecked((int)0x80040201));
                        ExpectComError(delegate { eventPoint.Unadvise(cookie + 1); },
                            unchecked((int)0x80040200));
                        IEnumConnections connections;
                        eventPoint.EnumConnections(out connections);
                        try
                        {
                            var data = new CONNECTDATA[1];
                            if (connections.Next(1, data, IntPtr.Zero) != 0 || data[0].dwCookie != cookie)
                                throw new InvalidOperationException("Event subscription was not enumerated.");
                            if (connections.Next(1, data, IntPtr.Zero) != 1)
                                throw new InvalidOperationException("Connection enumerator did not end.");
                        }
                        finally { Marshal.ReleaseComObject(connections); }
                        DispatchCall(root, "FireOriginalEvents");
                        if (sink.Calls != 5 || sink.Invalid != 0)
                            throw new InvalidOperationException("Original event callbacks did not marshal correctly.");
                    }
                    finally { eventPoint.Unadvise(cookie); }
                    IEnumConnections emptyConnections;
                    eventPoint.EnumConnections(out emptyConnections);
                    try
                    {
                        if (emptyConnections.Next(1, new CONNECTDATA[1], IntPtr.Zero) != 1)
                            throw new InvalidOperationException("Unadvised subscription remains enumerated.");
                    }
                    finally { Marshal.ReleaseComObject(emptyConnections); }
                    DispatchCall(root, "FireOriginalEvents");
                    if (sink.Calls != 5)
                        throw new InvalidOperationException("Original event callbacks continued after Unadvise.");
                }

                finally { Marshal.ReleaseComObject(eventPoint); }
                var parentUnknown = Marshal.GetIUnknownForObject(parent);
                try
                {
                    var dispatchId = new Guid("00020400-0000-0000-C000-000000000046");
                    IntPtr parentDispatch;
                    int dispatchResult = Marshal.QueryInterface(parentUnknown, ref dispatchId, out parentDispatch);
                    if (parentDispatch != IntPtr.Zero) Marshal.Release(parentDispatch);
                    if (dispatchResult != 0 || (int)DispatchGet(parent, "InterfaceVersion") != 0x0101)
                        throw new InvalidOperationException("Prototype parent does not support direct IDispatch binding.");
                    DispatchSet(parent, "DialogVisible", true);
                    if (!(bool)DispatchGet(parent, "DialogVisible"))
                        throw new InvalidOperationException("Prototype parent IDispatch property write failed.");
                    DispatchSet(parent, "DialogVisible", false);
                    var parentId = new Guid("501A2858-3331-467A-837A-989FDEDACC7D");
                    IntPtr parentInterface;
                    int interfaceResult = Marshal.QueryInterface(parentUnknown, ref parentId, out parentInterface);
                    try
                    {
                        if (interfaceResult == 0)
                        {
                            var vtable = Marshal.ReadIntPtr(parentInterface);
                            var versionGetter = (GetFrequency)Marshal.GetDelegateForFunctionPointer(
                                Marshal.ReadIntPtr(vtable, 7 * IntPtr.Size), typeof(GetFrequency));
                            int version;
                            Marshal.ThrowExceptionForHR(versionGetter(parentInterface, out version));
                            if (version != 0x0101)
                                throw new InvalidOperationException("Prototype parent interface version differs.");
                            var rigGetter = (GetInterfacePointer)Marshal.GetDelegateForFunctionPointer(
                                Marshal.ReadIntPtr(vtable, 9 * IntPtr.Size), typeof(GetInterfacePointer));
                            IntPtr parentRig;
                            Marshal.ThrowExceptionForHR(rigGetter(parentInterface, out parentRig));
                            try
                            {
                                var unknownId = new Guid("00000000-0000-0000-C000-000000000046");
                                IntPtr viaParent;
                                Marshal.ThrowExceptionForHR(Marshal.QueryInterface(parentRig, ref unknownId, out viaParent));
                                var viaTestRoot = Marshal.GetIUnknownForObject(rig1);
                                try
                                {
                                    if (viaParent != viaTestRoot)
                                        throw new InvalidOperationException("Prototype parent returned a different Rig1 identity.");
                                }
                                finally
                                {
                                    Marshal.Release(viaTestRoot);
                                    Marshal.Release(viaParent);
                                }
                            }
                            finally { Marshal.Release(parentRig); }
                            var typedParent = (IEarlyBoundOmniRig)parent;
                            if (typedParent.InterfaceVersion != 0x0101)
                                throw new InvalidOperationException("Typed OmniRig parent version differs.");
                            var typedRig = typedParent.Rig1;
                            try
                            {
                                if (typedRig.FreqA != 14250000)
                                    throw new InvalidOperationException("Typed OmniRig parent returned the wrong Rig1.");
                            }
                            finally { Marshal.ReleaseComObject(typedRig); }
                            var typedRig2 = typedParent.Rig2;
                            try
                            {
                                var viaParent = Marshal.GetIUnknownForObject(typedRig2);
                                var viaTestRoot = Marshal.GetIUnknownForObject(rig2);
                                try
                                {
                                    if (typedRig2.FreqA != 14250000 || viaParent != viaTestRoot)
                                        throw new InvalidOperationException("Typed OmniRig parent returned the wrong Rig2.");
                                }
                                finally
                                {
                                    Marshal.Release(viaTestRoot);
                                    Marshal.Release(viaParent);
                                }
                            }
                            finally { Marshal.ReleaseComObject(typedRig2); }
                            typedParent.DialogVisible = true;
                            if (!typedParent.DialogVisible)
                                throw new InvalidOperationException("Typed OmniRig dialog visibility write failed.");
                            typedParent.DialogVisible = false;
                        }
                        parentResult = string.Format("PARENT dispatch=0x{0:X8} interface=0x{1:X8}",
                            dispatchResult, interfaceResult);
                    }
                    finally { if (parentInterface != IntPtr.Zero) Marshal.Release(parentInterface); }
                }
                finally { Marshal.Release(parentUnknown); }
            }
            finally { Marshal.ReleaseComObject(parent); }
            if ((int)DispatchGet(rig1, "Freq") != 14250000 || (int)DispatchGet(rig2, "FreqB") != 14100000
                || (string)DispatchGet(rig1, "RigType") != "Yaesu FTX-1")
                throw new InvalidOperationException("Prototype rig properties did not marshal correctly.");
            DispatchSet(rig1, "FreqA", 14260000);
            if ((int)DispatchGet(rig2, "FreqA") != 14260000)
                throw new InvalidOperationException("Prototype rig write did not reach the simulated radio state.");
            DispatchSet(rig1, "FreqA", 14250000);
            try
            {
                DispatchSet(rig1, "FreqA", -1);
                throw new InvalidOperationException("Rejected IDispatch frequency write succeeded.");
            }
            catch (COMException exception)
            {
                if (exception.ErrorCode != unchecked((int)0x80004005)
                    && exception.ErrorCode != unchecked((int)0x80020009)) throw;
            }
            if ((int)DispatchGet(rig1, "FreqA") != 14250000)
                throw new InvalidOperationException("Rejected IDispatch frequency write changed the radio state.");
            DispatchSet(root, "EnhancedArbitration", true);
            try
            {
                try
                {
                    DispatchSet(rig1, "FreqA", 14260000);
                    throw new InvalidOperationException("Unidentified client arbitration accepted a command.");
                }
                catch (COMException exception)
                {
                    if (exception.ErrorCode != unchecked((int)0x80004001)
                        && exception.ErrorCode != unchecked((int)0x80020009)) throw;
                }
                if ((int)DispatchGet(rig1, "FreqA") != 14250000)
                    throw new InvalidOperationException("Unidentified client changed the radio state.");
            }
            finally
            {
                DispatchSet(root, "EnhancedArbitration", false);
            }
            var firstIdentity = Marshal.GetIUnknownForObject(rig1);
            var repeatedIdentity = Marshal.GetIUnknownForObject(rig1Again);
            var secondIdentity = Marshal.GetIUnknownForObject(rig2);
            try
            {
                if (firstIdentity != repeatedIdentity || firstIdentity == secondIdentity)
                    throw new InvalidOperationException("Prototype rig COM identities are not stable and distinct.");
            }
            finally
            {
                Marshal.Release(secondIdentity);
                Marshal.Release(repeatedIdentity);
                Marshal.Release(firstIdentity);
            }
            object port = DispatchGet(rig1, "PortBits");
            object portAgain = DispatchGet(rig1, "PortBits");
            try
            {
                var portIdentity = Marshal.GetIUnknownForObject(port);
                var repeatedPortIdentity = Marshal.GetIUnknownForObject(portAgain);
                try
                {
                    if (portIdentity != repeatedPortIdentity)
                        throw new InvalidOperationException("Prototype port COM identity is not stable.");
                }
                finally
                {
                    Marshal.Release(repeatedPortIdentity);
                    Marshal.Release(portIdentity);
                }
            }
            finally
            {
                Marshal.ReleaseComObject(portAgain);
                Marshal.ReleaseComObject(port);
            }
            Console.WriteLine("READY prototype architecture={0} pid={1} commandSecurity={2}",
                IntPtr.Size == 4 ? "x86" : "x64", Process.GetCurrentProcess().Id,
                (string)DispatchGet(root, "LastCommandSecurity"));
            Console.WriteLine(parentResult);
            var nativeDispatch = (INativeDispatch)rig1;
            uint typeInfoCount;
            int countResult = nativeDispatch.GetTypeInfoCount(out typeInfoCount);
            if (countResult != 0 && countResult != unchecked((int)0x80131165))
                Marshal.ThrowExceptionForHR(countResult);
            if (countResult == 0 && typeInfoCount > 1)
                throw new InvalidOperationException("Unexpected number of IDispatch type descriptions.");
            IntPtr typeInfo;
            int typeInfoResult = nativeDispatch.GetTypeInfo(0, 0, out typeInfo);
            if (typeInfo != IntPtr.Zero)
            {
                try
                {
                    var info = (ITypeInfo)Marshal.GetObjectForIUnknown(typeInfo);
                    try
                    {
                        IntPtr attributes;
                        info.GetTypeAttr(out attributes);
                        try
                        {
                            var typeAttributes = (System.Runtime.InteropServices.ComTypes.TYPEATTR)
                                Marshal.PtrToStructure(attributes, typeof(System.Runtime.InteropServices.ComTypes.TYPEATTR));
                            if (typeAttributes.guid != new Guid("D30A7E51-5862-45B7-BFFA-6415917DA0CF"))
                                throw new InvalidOperationException("Type information describes a different interface.");
                        }
                        finally { info.ReleaseTypeAttr(attributes); }
                    }
                    finally { Marshal.ReleaseComObject(info); }
                }
                finally { Marshal.Release(typeInfo); }
            }
            if (typeInfoResult != 0 && typeInfoResult != unchecked((int)0x80131165))
                Marshal.ThrowExceptionForHR(typeInfoResult);
            Console.WriteLine("TYPEINFO countHRESULT=0x{0:X8} count={1} infoHRESULT=0x{2:X8}",
                countResult, typeInfoCount, typeInfoResult);
            IntPtr unknown = Marshal.GetIUnknownForObject(rig1);
            try
            {
                var rigId = new Guid("D30A7E51-5862-45B7-BFFA-6415917DA0CF");
                IntPtr nativeRig;
                int queryResult = Marshal.QueryInterface(unknown, ref rigId, out nativeRig);
                try
                {
                    if (queryResult == 0)
                    {
                        var vtable = Marshal.ReadIntPtr(nativeRig);
                        var frequencyGetter = (GetFrequency)Marshal.GetDelegateForFunctionPointer(
                            Marshal.ReadIntPtr(vtable, 14 * IntPtr.Size), typeof(GetFrequency));
                        int frequency;
                        Marshal.ThrowExceptionForHR(frequencyGetter(nativeRig, out frequency));
                        if (frequency != 14250000)
                            throw new InvalidOperationException("Native IRigX frequency differs.");
                        var frequencyAGetter = (GetFrequency)Marshal.GetDelegateForFunctionPointer(
                            Marshal.ReadIntPtr(vtable, 16 * IntPtr.Size), typeof(GetFrequency));
                        var frequencyASetter = (SetFrequency)Marshal.GetDelegateForFunctionPointer(
                            Marshal.ReadIntPtr(vtable, 17 * IntPtr.Size), typeof(SetFrequency));
                        Marshal.ThrowExceptionForHR(frequencyASetter(nativeRig, 14270000));
                        try
                        {
                            int writtenFrequency;
                            Marshal.ThrowExceptionForHR(frequencyAGetter(nativeRig, out writtenFrequency));
                            if (writtenFrequency != 14270000 || (int)DispatchGet(rig2, "FreqA") != 14270000)
                                throw new InvalidOperationException("Native IRigX frequency write did not reach the simulated radio.");
                        }
                        finally
                        {
                            Marshal.ThrowExceptionForHR(frequencyASetter(nativeRig, 14250000));
                        }
                        Console.WriteLine("EARLY_BINDING QI=0x00000000 frequency={0} write=14270000", frequency);

                        var typedRig = (IEarlyBoundRig)rig1;
                        if (typedRig.Freq != 14250000)
                            throw new InvalidOperationException("Typed IRigX frequency differs.");
                        typedRig.FreqA = 14280000;
                        try
                        {
                            if (typedRig.FreqA != 14280000 || (int)DispatchGet(rig2, "FreqA") != 14280000)
                                throw new InvalidOperationException("Typed IRigX frequency write did not reach the simulated radio.");
                        }
                        finally
                        {
                            typedRig.FreqA = 14250000;
                        }
                        try
                        {
                            typedRig.FreqA = -1;
                            throw new InvalidOperationException("Rejected typed IRigX frequency write succeeded.");
                        }
                        catch (COMException exception)
                        {
                            if (exception.ErrorCode != unchecked((int)0x80004005)) throw;
                        }
                        if (typedRig.FreqA != 14250000)
                            throw new InvalidOperationException("Rejected typed IRigX write changed the radio state.");
                        Console.WriteLine("EARLY_BOUND_TYPED frequency=14250000 write=14280000");
                        var typedTypeInfoCount = (GetTypeInfoCount)Marshal.GetDelegateForFunctionPointer(
                            Marshal.ReadIntPtr(vtable, 3 * IntPtr.Size), typeof(GetTypeInfoCount));
                        uint typedCount;
                        var typedCountResult = typedTypeInfoCount(nativeRig, out typedCount);
                        Console.WriteLine("TYPED_TYPEINFO countHRESULT=0x{0:X8} count={1}",
                            typedCountResult, typedCount);
                    }
                    else
                    {
                        Console.WriteLine("EARLY_BINDING QI=0x{0:X8}", queryResult);
                        Console.WriteLine("EARLY_BOUND_TYPED unavailable QI=0x{0:X8}", queryResult);
                        Console.WriteLine("TYPED_TYPEINFO unavailable QI=0x{0:X8}", queryResult);
                    }
                }
                finally
                {
                    if (nativeRig != IntPtr.Zero) Marshal.Release(nativeRig);
                }
            }
            finally
            {
                Marshal.Release(unknown);
            }
            try
            {
                dynamic first = rig1;
                if ((int)first.Freq != 14250000)
                    throw new InvalidOperationException("Dynamic prototype frequency differs.");
                if ((int)first.GetRxFrequency() != 14250000 || (int)first.FrequencyOfTone(100) != 14250100)
                    throw new InvalidOperationException("Dynamic prototype method results differ.");
                DispatchSet(root, "TestMode", 0x04000000);
                try
                {
                    if ((int)first.FrequencyOfTone(100) != 14249900)
                        throw new InvalidOperationException("Lower-sideband tone direction differs.");
                    DispatchSet(root, "TestMode", 0x00800000);
                    try
                    {
                        int unused = (int)first.FrequencyOfTone(100);
                        throw new InvalidOperationException("A CW tone was returned without a known pitch.");
                    }
                    catch (NotImplementedException exception)
                    {
                        if (exception.HResult != unchecked((int)0x80004001)) throw;
                    }
                }
                finally { DispatchSet(root, "TestMode", 0x02000000); }
                first.FreqA = 14290000;
                try
                {
                    if ((int)first.FreqA != 14290000 || (int)DispatchGet(rig2, "FreqA") != 14290000)
                        throw new InvalidOperationException("Dynamic prototype write did not reach the simulated radio.");
                }
                finally { first.FreqA = 14250000; }
                Console.WriteLine("DYNAMIC_OK");
            }
            catch (COMException exception)
            {
                if (exception.ErrorCode != unchecked((int)0x80131165)) throw;
                Console.WriteLine("DYNAMIC_TYPEINFO_UNAVAILABLE HRESULT=0x80131165");
            }
            object dynamicParentObject = DispatchGet(root, "OmniRig");
            object dynamicPortObject = DispatchGet(rig1, "PortBits");
            try
            {
                dynamic dynamicParent = dynamicParentObject;
                dynamic dynamicPort = dynamicPortObject;
                if ((int)dynamicParent.InterfaceVersion != 0x101 || (bool)dynamicPort.Cts)
                    throw new InvalidOperationException("Dynamic parent or port values differ.");
                dynamicPort.Rts = true;
                try
                {
                    if (!(bool)dynamicPort.Rts)
                        throw new InvalidOperationException("Dynamic port write was not retained.");
                }
                finally { dynamicPort.Rts = false; }
                Console.WriteLine("DYNAMIC_PARENT_PORT_OK");
            }
            catch (COMException exception)
            {
                if (exception.ErrorCode != unchecked((int)0x80131165)) throw;
                Console.WriteLine("DYNAMIC_PARENT_PORT_UNAVAILABLE HRESULT=0x80131165");
            }
            finally
            {
                Marshal.ReleaseComObject(dynamicPortObject);
                Marshal.ReleaseComObject(dynamicParentObject);
            }
            if (firstClient)
            {
                Console.ReadLine();
                if ((int)DispatchGet(rig1, "FreqA") != 14250000)
                    throw new InvalidOperationException("Prototype state changed unexpectedly after the second client.");
            }
            Console.WriteLine("PASS");
            return 0;
        }
        finally
        {
            Marshal.ReleaseComObject(rig2);
            Marshal.ReleaseComObject(rig1Again);
            Marshal.ReleaseComObject(rig1);
        }
    }

    private static void ExpectInvalidAdvise(Action operation)
    {
        try { operation(); }
        catch (InvalidCastException exception)
        {
            if (exception.HResult == unchecked((int)0x80004002)) return;
            throw;
        }
        catch (COMException exception)
        {
            if (exception.ErrorCode == unchecked((int)0x80040202)) return;
            throw;
        }
        throw new InvalidOperationException("An incompatible COM event sink was accepted.");
    }

    private static void ExpectComError(Action operation, int expected)
    {
        try { operation(); }
        catch (COMException exception)
        {
            if (exception.ErrorCode == expected) return;
            throw;
        }
        throw new InvalidOperationException("Expected COM error 0x" + expected.ToString("X8") + ".");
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
