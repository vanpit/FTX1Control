using System;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;

[ComImport, Guid("501A2858-3331-467A-837A-989FDEDACC7D"), InterfaceType(ComInterfaceType.InterfaceIsDual)]
internal interface IRoot
{
    [DispId(1)] int InterfaceVersion { get; }
    [DispId(2)] int SoftwareVersion { get; }
    [DispId(3)] IRig Rig1 { get; }
    [DispId(4)] IRig Rig2 { get; }
    [DispId(5)] bool DialogVisible { get; set; }
}

[ComImport, Guid("D30A7E51-5862-45B7-BFFA-6415917DA0CF"), InterfaceType(ComInterfaceType.InterfaceIsDual)]
internal interface IRig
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

[ComVisible(true), Guid("2219175F-E561-47E7-AD17-73C4D8891AA1")]
[InterfaceType(ComInterfaceType.InterfaceIsIDispatch)]
public interface IEvents
{
    [DispId(1)] void VisibleChange();
    [DispId(2)] void RigTypeChange(int rig);
    [DispId(3)] void StatusChange(int rig);
    [DispId(4)] void ParamsChange(int rig, int parameters);
    [DispId(5)] void CustomReply(int rig, object command, object reply);
}

[ComVisible(true), ClassInterface(ClassInterfaceType.None), ComDefaultInterface(typeof(IEvents))]
public sealed class Sink : IEvents
{
    public void VisibleChange() { }
    public void RigTypeChange(int rig) { }
    public void StatusChange(int rig) { }
    public void ParamsChange(int rig, int parameters) { }
    public void CustomReply(int rig, object command, object reply) { }
}

internal static class Program
{
    [DllImport("ole32.dll")]
    private static extern int CoCreateInstance(ref Guid clsid, IntPtr outer, uint context,
        ref Guid iid, out IntPtr instance);

    [STAThread]
    private static int Main(string[] args)
    {
        try
        {
            var clsid = new Guid("F1DAAF13-692C-4D09-A1BD-89B31C24C4E1");
            var expectUnregistered = false;
            for (var index = 0; index < args.Length; index++)
            {
                if (args[index] == "--expect-unregistered") expectUnregistered = true;
                else if (args[index] == "--class-id" && index + 1 < args.Length)
                    clsid = Guid.Parse(args[++index]);
                else throw new ArgumentException("Unexpected arguments.");
            }
            var iid = typeof(IRoot).GUID;
            IntPtr pointer;
            var result = CoCreateInstance(ref clsid, IntPtr.Zero, 4, ref iid, out pointer);
            if (expectUnregistered)
            {
                if (pointer != IntPtr.Zero) Marshal.Release(pointer);
                if (result != unchecked((int)0x80040154))
                    throw new InvalidOperationException(string.Format("Test CLSID already active: 0x{0:X8}", result));
                Console.WriteLine("PASS unregistered {0}", IntPtr.Size == 4 ? "x86" : "x64");
                return 0;
            }
            Marshal.ThrowExceptionForHR(result);
            IRoot root;
            try { root = (IRoot)Marshal.GetObjectForIUnknown(pointer); }
            finally { Marshal.Release(pointer); }
            Marshal.ThrowExceptionForHR(CoCreateInstance(ref clsid, IntPtr.Zero, 4, ref iid, out pointer));
            IRoot other;
            try { other = (IRoot)Marshal.GetObjectForIUnknown(pointer); }
            finally { Marshal.Release(pointer); }
            var firstIdentity = Marshal.GetIUnknownForObject(root);
            var secondIdentity = Marshal.GetIUnknownForObject(other);
            try
            {
                if (firstIdentity == secondIdentity)
                    throw new InvalidOperationException("Activations returned the same parent.");
            }
            finally { Marshal.Release(firstIdentity); Marshal.Release(secondIdentity); }

            var rig1 = root.Rig1;
            var rig2 = root.Rig2;
            if (root.InterfaceVersion != 0x0101 || rig1.Status != 3 || rig2.Status != 3
                || rig1.FreqA != 0 || rig2.FreqA != 0 || other.Rig1.FreqA != 0)
                throw new InvalidOperationException("The disconnected radio state is incorrect.");
            dynamic late = rig1;
            if ((int)late.FreqA != 0) throw new InvalidOperationException("Late binding returned an incorrect frequency.");
            try
            {
                rig1.FreqA = 14250000;
                throw new InvalidOperationException("A disconnected radio accepted a frequency write.");
            }
            catch (COMException) { }

            var container = (IConnectionPointContainer)root;
            var events = typeof(IEvents).GUID;
            IConnectionPoint point;
            container.FindConnectionPoint(ref events, out point);
            int cookie;
            var sink = new Sink();
            point.Advise(sink, out cookie);
            var otherContainer = (IConnectionPointContainer)other;
            IConnectionPoint otherPoint;
            otherContainer.FindConnectionPoint(ref events, out otherPoint);
            int otherCookie;
            var otherSink = new Sink();
            otherPoint.Advise(otherSink, out otherCookie);
            Console.WriteLine("READY app host {0}", IntPtr.Size == 4 ? "x86" : "x64");
            if (Console.ReadLine() == "shutdown")
            {
                try
                {
                    var version = root.InterfaceVersion;
                    throw new InvalidOperationException("Server still accepted a call after shutdown: " + version);
                }
                catch (COMException) { }
            }
            else
            {
                point.Unadvise(cookie);
                otherPoint.Unadvise(otherCookie);
            }
            Console.WriteLine("PASS app host {0}", IntPtr.Size == 4 ? "x86" : "x64");
            GC.KeepAlive(sink);
            GC.KeepAlive(otherSink);
            return 0;
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine(exception);
            return 1;
        }
    }
}
