using System;
using System.Collections.Concurrent;
using System.Diagnostics;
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
    private readonly object _maskLock = new object();
    private int _mask1;
    private int _mask2;
    private Exception _callbackError;

    public SimulatedSink(IRigX rig) { _rig = rig; }
    public bool BothFrequencyEvents { get { return Volatile.Read(ref _frequencyEvents1) > 0 && Volatile.Read(ref _frequencyEvents2) > 0; } }
    public bool StatusEventsAtLeast(int count) { return Volatile.Read(ref _statusEvents1) >= count && Volatile.Read(ref _statusEvents2) >= count; }
    public Exception CallbackError { get { return Volatile.Read(ref _callbackError); } }
    public void ResetMasks() { lock (_maskLock) { _mask1 = 0; _mask2 = 0; } }
    public bool HasMasks(int expected)
    {
        lock (_maskLock) return (_mask1 & expected) == expected && (_mask2 & expected) == expected;
    }
    public void AssertMasks(int expected)
    {
        lock (_maskLock)
            if (_mask1 != expected || _mask2 != expected)
                throw new InvalidOperationException(string.Format(
                    "Unexpected ParamsChange masks: rig1=0x{0:X8}, rig2=0x{1:X8}, expected=0x{2:X8}.",
                    _mask1, _mask2, expected));
    }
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
            lock (_maskLock)
            {
                if (rig == 1) _mask1 |= parameters;
                else if (rig == 2) _mask2 |= parameters;
                else throw new InvalidOperationException(string.Format(
                    "Unexpected ParamsChange arguments: rig={0}, mask=0x{1:X8}.", rig, parameters));
            }
            if (frequency > 0 && (parameters & (int)RigParamX.PM_FREQA) != 0)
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

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeMessage
    {
        public IntPtr Window;
        public uint Message;
        public UIntPtr WParam;
        public IntPtr LParam;
        public uint Time;
        public NativePoint Point;
        public uint Private;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool PeekMessage(out NativeMessage message, IntPtr window,
        uint minimum, uint maximum, uint remove);

    [DllImport("user32.dll")]
    private static extern bool TranslateMessage(ref NativeMessage message);

    [DllImport("user32.dll")]
    private static extern IntPtr DispatchMessage(ref NativeMessage message);

    private static void PumpMessages()
    {
        NativeMessage message;
        while (PeekMessage(out message, IntPtr.Zero, 0, 0, 1))
        {
            TranslateMessage(ref message);
            DispatchMessage(ref message);
        }
    }

    private static bool WaitUntil(Func<bool> condition, int milliseconds)
    {
        var timer = Stopwatch.StartNew();
        while (timer.ElapsedMilliseconds < milliseconds)
        {
            PumpMessages();
            if (condition()) return true;
            Thread.Sleep(10);
        }
        PumpMessages();
        return condition();
    }

    [STAThread]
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
            var input = new BlockingCollection<string>();
            var inputReader = new Thread(() =>
            {
                string command;
                while ((command = Console.ReadLine()) != null) input.Add(command);
                input.CompleteAdding();
            }) { IsBackground = true, Name = "COM probe console reader" };
            inputReader.Start();
            string line;
            while (true)
            {
                PumpMessages();
                if (!input.TryTake(out line, 10))
                {
                    if (input.IsCompleted) break;
                    continue;
                }
                if (line == "STOP") break;
                if (line == "CHECK")
                {
                    if (!WaitUntil(() => sink.BothFrequencyEvents || sink.CallbackError != null, 10000))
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
                else if (line == "PTTREADONLY")
                {
                    var txMask = (int)RigParamX.PM_TX | (int)RigParamX.PM_RX;
                    if ((rig1.WriteableParams & txMask) != 0 || (rig2.WriteableParams & txMask) != 0)
                        throw new InvalidOperationException("Unsupported PTT was advertised as writable.");
                    foreach (var rig in new[] { rig1, rig2 })
                    {
                        foreach (var value in new[] { RigParamX.PM_TX, RigParamX.PM_RX })
                        {
                            var rejected = false;
                            try { rig.Tx = value; }
                            catch (COMException exception)
                            {
                                if (exception.ErrorCode != unchecked((int)0x80004005)) throw;
                                rejected = true;
                            }
                            if (!rejected) throw new InvalidOperationException("Unsupported PTT was not rejected.");
                        }
                    }
                    if (rig1.Tx != RigParamX.PM_RX || rig2.Tx != RigParamX.PM_RX)
                        throw new InvalidOperationException("An unsupported PTT write changed the confirmed TX state.");
                    Console.WriteLine("PASS PTT unsupported");
                }
                else if (line.StartsWith("FREQUENCY ", StringComparison.Ordinal))
                {
                    var expected = int.Parse(line.Substring(10));
                    if (!WaitUntil(() => rig1.FreqA == expected && rig2.FreqA == expected, 10000))
                        throw new InvalidOperationException("The confirmed frequency did not reach both rigs.");
                    Console.WriteLine("PASS frequency");
                }
                else if (line.StartsWith("ROUTE ", StringComparison.Ordinal))
                {
                    var parts = line.Split(' ');
                    if (parts.Length != 5) throw new InvalidOperationException("Invalid route expectation.");
                    var vfo = (RigParamX)int.Parse(parts[1]);
                    var split = (RigParamX)int.Parse(parts[2]);
                    var rx = int.Parse(parts[3]);
                    var tx = int.Parse(parts[4]);
                    foreach (var rig in new[] { rig1, rig2 })
                    {
                        if (rig.Vfo != vfo || rig.Split != split || rig.Freq != rx
                            || rig.GetRxFrequency() != rx || rig.GetTxFrequency() != tx)
                            throw new InvalidOperationException("The rig's simulated RX/TX routing is incorrect.");
                    }
                    Console.WriteLine("PASS routing");
                }
                else if (line.StartsWith("ARB ", StringComparison.Ordinal))
                {
                    var parts = line.Split(' ');
                    if (parts.Length != 4) throw new InvalidOperationException("Invalid arbitration command.");
                    if (parts[1] != "1" && parts[1] != "2")
                        throw new InvalidOperationException("Invalid rig number.");
                    var rig = parts[1] == "1" ? rig1 : rig2;
                    var rejected = false;
                    try { rig.FreqA = int.Parse(parts[2]); }
                    catch (COMException exception)
                    {
                        if (exception.ErrorCode != unchecked((int)0x80004005)) throw;
                        rejected = true;
                    }
                    if (rejected != (parts[3] == "reject"))
                        throw new InvalidOperationException("Unexpected arbitration result.");
                    Console.WriteLine(rejected ? "PASS arbitration rejected" : "PASS arbitration accepted");
                }
                else if (line == "RESETMASK")
                {
                    sink.ResetMasks();
                    Console.WriteLine("PASS reset masks");
                }
                else if (line.StartsWith("MASK ", StringComparison.Ordinal))
                {
                    var expected = int.Parse(line.Substring(5));
                    if (expected != 0 && !WaitUntil(() => sink.HasMasks(expected) || sink.CallbackError != null, 10000))
                        throw new InvalidOperationException("Expected ParamsChange masks did not arrive.");
                    Thread.Sleep(300);
                    if (sink.CallbackError != null) throw sink.CallbackError;
                    sink.AssertMasks(expected);
                    Console.WriteLine("PASS masks");
                }
                else if (line == "CONFIRMED")
                {
                    if (!WaitUntil(() => rig1.FreqA == 14150000 && rig2.FreqA == 14150000, 10000))
                        throw new InvalidOperationException("CAT confirmation was not reflected in both rigs.");
                    Console.WriteLine("PASS write confirmed");
                }
                else if (line == "OFFLINE")
                {
                    if (!WaitUntil(() => sink.StatusEventsAtLeast(1), 10000)
                        || (int)rig1.Status != 3 || (int)rig2.Status != 3)
                        throw new InvalidOperationException("Disconnect status was not delivered to both rigs.");
                    Console.WriteLine("PASS disconnect");
                }
                else if (line == "ONLINE")
                {
                    if (!WaitUntil(() => sink.StatusEventsAtLeast(2), 10000)
                        || (int)rig1.Status != 4 || (int)rig2.Status != 4
                        || rig1.FreqA != 0 || rig2.FreqA != 0)
                        throw new InvalidOperationException("Reconnect retained stale confirmations or missed status.");
                    Console.WriteLine("PASS reconnect");
                }
                else if (line == "NORMALONLINE")
                {
                    if (!WaitUntil(() => sink.StatusEventsAtLeast(2), 10000)
                        || (int)rig1.Status != 4 || (int)rig2.Status != 4
                        || rig1.FreqA != 14150000 || rig2.FreqA != 14150000)
                        throw new InvalidOperationException("The normal reconnect did not restore confirmed state.");
                    Console.WriteLine("PASS normal reconnect");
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
