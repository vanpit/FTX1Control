using System;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Threading;
using OmniRigGenerated;

[ComVisible(true), ClassInterface(ClassInterfaceType.None), ComDefaultInterface(typeof(IOmniRigXEvents))]
public sealed class ReceiverSink : IOmniRigXEvents
{
    private readonly object _sync = new object();
    private int _first;
    private int _second;
    public void VisibleChange() { }
    public void RigTypeChange(int rig) { }
    public void StatusChange(int rig) { }
    public void ParamsChange(int rig, int parameters)
    {
        lock (_sync)
        {
            if (rig == 1) _first |= parameters;
            else if (rig == 2) _second |= parameters;
        }
    }
    public void Reset() { lock (_sync) { _first = 0; _second = 0; } }
    public bool Contains(int first, int second)
    {
        lock (_sync) return (_first & first) == first && (_second & second) == second;
    }
    public void AssertMasks(int first, int second)
    {
        lock (_sync)
            if (_first != first || _second != second)
                throw new InvalidOperationException(string.Format("Unexpected profile masks {0:X8}/{1:X8}.", _first, _second));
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
            var main = root.Rig1;
            var sub = root.Rig2;
            var pointContainer = (IConnectionPointContainer)root;
            var eventId = typeof(IOmniRigXEvents).GUID;
            IConnectionPoint point;
            pointContainer.FindConnectionPoint(ref eventId, out point);
            var sink = new ReceiverSink();
            int cookie;
            point.Advise(sink, out cookie);
            Console.WriteLine("READY profiles {0}", IntPtr.Size == 4 ? "x86" : "x64");
            string line;
            while ((line = Console.ReadLine()) != null && line != "STOP")
            {
                if (line == "INITIAL")
                {
                    if (main.Freq != 14074000 || sub.Freq != 7100000
                        || main.Mode != RigParamX.PM_SSB_U || sub.Mode != RigParamX.PM_CW_L
                        || main.GetRxFrequency() != 14074000 || sub.GetRxFrequency() != 7100000)
                        throw new InvalidOperationException("Receiver profile state did not match its assigned side.");
                    if (!main.IsParamWriteable(RigParamX.PM_FREQA) || main.IsParamWriteable(RigParamX.PM_FREQB)
                        || !sub.IsParamWriteable(RigParamX.PM_FREQB) || sub.IsParamWriteable(RigParamX.PM_FREQA))
                        throw new InvalidOperationException("Receiver profile masks did not match their assigned side.");
                    if ((main.WriteableParams & ((int)RigParamX.PM_TX | (int)RigParamX.PM_RX)) != 0
                        || (sub.WriteableParams & ((int)RigParamX.PM_TX | (int)RigParamX.PM_RX)) != 0)
                        throw new InvalidOperationException("A receiver-only profile advertised writable PTT.");
                    Console.WriteLine("PASS profiles initial");
                }
                else if (line == "INVALID")
                {
                    main.FreqB = 7101000;
                    sub.FreqA = 14075000;
                    Console.WriteLine("PASS profiles constrained");
                }
                else if (line == "WRITE")
                {
                    main.Freq = 14200000;
                    sub.Freq = 7200000;
                    if (main.Freq != 14074000 || sub.Freq != 7100000)
                        throw new InvalidOperationException("Unconfirmed profile write changed confirmed state.");
                    Console.WriteLine("PASS profiles pending");
                }
                else if (line == "RESET")
                {
                    sink.Reset();
                    Console.WriteLine("PASS profiles reset");
                }
                else if (line.StartsWith("MASK ", StringComparison.Ordinal))
                {
                    var parts = line.Split(' ');
                    var first = int.Parse(parts[1]);
                    var second = int.Parse(parts[2]);
                    if ((first != 0 || second != 0) && !SpinWait.SpinUntil(() => sink.Contains(first, second), 10000))
                        throw new InvalidOperationException("Expected profile events did not arrive.");
                    Thread.Sleep(300);
                    sink.AssertMasks(first, second);
                    Console.WriteLine("PASS profiles masks");
                }
                else if (line == "CONFIRMED")
                {
                    if (main.Freq != 14200000 || sub.Freq != 7200000
                        || main.GetRxFrequency() != 14200000 || sub.GetRxFrequency() != 7200000)
                        throw new InvalidOperationException("Profile confirmations are incorrect.");
                    Console.WriteLine("PASS profiles confirmed");
                }
                else throw new InvalidOperationException("Unexpected profile test command.");
            }
            point.Unadvise(cookie);
            GC.KeepAlive(sink);
            Console.WriteLine("PASS profiles client");
            return 0;
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine(exception);
            return 1;
        }
    }
}
