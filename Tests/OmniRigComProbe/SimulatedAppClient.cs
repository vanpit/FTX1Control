using System;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Threading;
using OmniRigGenerated;

[ComVisible(true), ClassInterface(ClassInterfaceType.None), ComDefaultInterface(typeof(IOmniRigXEvents))]
public sealed class SimulatedSink : IOmniRigXEvents
{
    private readonly IRigX _rig;
    private int _frequencyEvents1;
    private int _frequencyEvents2;
    private int _statusEvents1;
    private int _statusEvents2;
    private Exception _callbackError;

    public SimulatedSink(IRigX rig) { _rig = rig; }
    public bool BothFrequencyEvents { get { return Volatile.Read(ref _frequencyEvents1) > 0 && Volatile.Read(ref _frequencyEvents2) > 0; } }
    public bool StatusEventsAtLeast(int count) { return Volatile.Read(ref _statusEvents1) >= count && Volatile.Read(ref _statusEvents2) >= count; }
    public Exception CallbackError { get { return Volatile.Read(ref _callbackError); } }
    public void VisibleChange() { }
    public void RigTypeChange(int rig) { }
    public void StatusChange(int rig)
    {
        if (rig == 1) Interlocked.Increment(ref _statusEvents1);
        else if (rig == 2) Interlocked.Increment(ref _statusEvents2);
    }
    public void ParamsChange(int rig, int parameters)
    {
        try
        {
            var frequency = _rig.FreqA;
            if (frequency > 0)
            {
                if (rig == 1) Interlocked.Increment(ref _frequencyEvents1);
                else if (rig == 2) Interlocked.Increment(ref _frequencyEvents2);
            }
        }
        catch (Exception exception) { Volatile.Write(ref _callbackError, exception); }
    }
    public void CustomReply(int rig, object command, object reply) { }
}

internal static class Program
{
    [DllImport("ole32.dll")]
    private static extern int CoCreateInstance(ref Guid clsid, IntPtr outer, uint context,
        ref Guid iid, out IntPtr instance);

    [MTAThread]
    private static int Main()
    {
        try
        {
            var clsid = new Guid("F1DAAF13-692C-4D09-A1BD-89B31C24C4E1");
            var iid = typeof(IOmniRigX).GUID;
            IntPtr pointer;
            Marshal.ThrowExceptionForHR(CoCreateInstance(ref clsid, IntPtr.Zero, 4, ref iid, out pointer));
            IOmniRigX root;
            try { root = (IOmniRigX)Marshal.GetObjectForIUnknown(pointer); }
            finally { Marshal.Release(pointer); }
            var rig1 = root.Rig1;
            var rig2 = root.Rig2;
            if (rig1.FreqA != 14074000 || rig2.FreqA != 14074000)
                throw new InvalidOperationException("The initial confirmed frequency is incorrect.");
            var container = (IConnectionPointContainer)root;
            var eventId = typeof(IOmniRigXEvents).GUID;
            IConnectionPoint point;
            container.FindConnectionPoint(ref eventId, out point);
            var sink = new SimulatedSink(rig1);
            int cookie;
            point.Advise(sink, out cookie);
            Console.WriteLine("READY simulated client {0}", IntPtr.Size == 4 ? "x86" : "x64");
            string line;
            while ((line = Console.ReadLine()) != null && line != "STOP")
            {
                if (line == "CHECK")
                {
                    if (!SpinWait.SpinUntil(() => sink.BothFrequencyEvents || sink.CallbackError != null, 10000))
                        throw new InvalidOperationException("Confirmed frequency events did not arrive.");
                    if (sink.CallbackError != null) throw sink.CallbackError;
                    if (rig1.FreqA != 14100000 || rig2.FreqA != 14100000)
                        throw new InvalidOperationException("Confirmed AI state did not reach both rigs.");
                    for (int i = 0; i < 1000; i++) { var first = rig1.FreqA; var second = rig2.FreqA; }
                    Console.WriteLine("PASS AI and reads");
                }
                else if (line == "WRITE")
                {
                    rig1.FreqA = 14150000;
                    if (rig1.FreqA != 14100000)
                        throw new InvalidOperationException("Unconfirmed CAT write was exposed as confirmed state.");
                    Console.WriteLine("PASS write pending");
                }
                else if (line == "CONFIRMED")
                {
                    if (!SpinWait.SpinUntil(() => rig1.FreqA == 14150000 && rig2.FreqA == 14150000, 10000))
                        throw new InvalidOperationException("CAT confirmation was not reflected in both rigs.");
                    Console.WriteLine("PASS write confirmed");
                }
                else if (line == "OFFLINE")
                {
                    if (!SpinWait.SpinUntil(() => sink.StatusEventsAtLeast(1), 10000)
                        || (int)rig1.Status != 3 || (int)rig2.Status != 3)
                        throw new InvalidOperationException("Disconnect status was not delivered to both rigs.");
                    Console.WriteLine("PASS disconnect");
                }
                else if (line == "ONLINE")
                {
                    if (!SpinWait.SpinUntil(() => sink.StatusEventsAtLeast(2), 10000)
                        || (int)rig1.Status != 4 || (int)rig2.Status != 4
                        || rig1.FreqA != 0 || rig2.FreqA != 0)
                        throw new InvalidOperationException("Reconnect retained stale confirmations or missed status.");
                    Console.WriteLine("PASS reconnect");
                }
                else throw new InvalidOperationException("Unexpected test command.");
            }
            point.Unadvise(cookie);
            GC.KeepAlive(sink);
            Console.WriteLine("PASS simulated client");
            return 0;
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine(exception);
            return 1;
        }
    }
}
