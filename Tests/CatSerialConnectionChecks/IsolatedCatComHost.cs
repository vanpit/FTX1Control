using System;
using System.IO.Ports;
using System.Linq;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Threading;
using FTX1Control.Models;
using FTX1Control.Services;

[ComVisible(true)]
[Guid("FA5EA7C7-BC11-4EE5-A0D2-4F85FC064982")]
[InterfaceType(ComInterfaceType.InterfaceIsIDispatch)]
public interface ITestCatRoot
{
    [DispId(1)] object Rig1 { get; }
    [DispId(2)] object Rig2 { get; }
    [DispId(3)] string Frame { set; }
    [DispId(4)] int WriteCount { get; }
    [DispId(5)] string LastWrite { get; }
    [DispId(6)] object MainRig { get; }
    [DispId(7)] object SubRig { get; }
    [DispId(8)] bool Connected { get; set; }
    [DispId(9)] object OmniRig { get; }
    [DispId(10)] object NewOmniRig { get; }
    [DispId(11)] bool HoldCommands { set; }
    [DispId(12)] int QueuedCommands { get; }
}

[ComVisible(true)]
[ClassInterface(ClassInterfaceType.None)]
public sealed class TestCatRoot : ITestCatRoot, IDisposable
{
    private readonly CatSerialConnection _cat;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly RadioSession _session;
    private readonly RadioTuningState _state = new();
    private SerialPort _port = null!;
    private readonly OmniRigComServer _server;
    private readonly OmniRigComRig _mainRig;
    private readonly OmniRigComRig _subRig;
    private bool _commandsHeld;

    public TestCatRoot()
    {
        _cat = new CatSerialConnection(new CatDiagnosticsService(defaultLogsFolder: TestDiagnosticsRoot.Path));
        _session = new RadioSession(_state, _cat, _gate, (_, _) => { });
        Connected = true;
        Frame = "RI00000000;FT0;ST0;FA014074000;FB007100000;MD02;MD17;";
        var arbiter = new OmniRigCommandArbiter();
        var bridge = _session.CreateOmniRigBridge();
        _server = _session.CreateOmniRigServer(arbiter,
            OmniRigRigProfile.FullTransceiver, OmniRigRigProfile.FullTransceiver);
        _mainRig = new OmniRigComRig(1, arbiter, bridge, OmniRigRigProfile.MainReceiver);
        _subRig = new OmniRigComRig(2, arbiter, bridge, OmniRigRigProfile.SubReceiver);
    }

    public object Rig1 => _server.Rig1;
    public object Rig2 => _server.Rig2;
    public object OmniRig => _server;
    public object NewOmniRig => _session.CreateOmniRigServer(new OmniRigCommandArbiter(),
        OmniRigRigProfile.FullTransceiver, OmniRigRigProfile.FullTransceiver);
    public bool HoldCommands
    {
        set
        {
            if (value == _commandsHeld) return;
            if (value) _gate.Wait();
            else _gate.Release();
            _commandsHeld = value;
        }
    }
    public int QueuedCommands => _session.Scheduler.WaiterCount;
    public string Frame { set => _port.Inject(value).GetAwaiter().GetResult(); }
    public int WriteCount => _port.Writes.Length;
    public string LastWrite => _port.Writes.LastOrDefault() ?? string.Empty;
    public object MainRig => _mainRig;
    public object SubRig => _subRig;
    public bool Connected
    {
        get => _state.IsConnected;
        set
        {
            if (value == _state.IsConnected) return;
            if (value)
            {
                _session.Begin();
                _cat.Connect("COM1", 4800);
                _port = SerialPort.Last;
                _session.SetConnected(true);
            }
            else
            {
                _session.Cancel();
                _session.End();
                _session.SetConnected(false);
                _cat.Disconnect("user initiated");
            }
        }
    }

    public void Dispose()
    {
        HoldCommands = false;
        Connected = false;
        _cat.Dispose();
        _gate.Dispose();
    }
}

[ComVisible(true)]
[Guid("00000001-0000-0000-C000-000000000046")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface ITestCatFactory
{
    [PreserveSig] int CreateInstance(IntPtr outer, ref Guid iid, out IntPtr instance);
    [PreserveSig] int LockServer(int locked);
}

[ComVisible(true)]
[ClassInterface(ClassInterfaceType.None)]
[SupportedOSPlatform("windows")]
public sealed class TestCatFactory(TestCatRoot root) : ITestCatFactory
{
    public int CreateInstance(IntPtr outer, ref Guid iid, out IntPtr instance)
    {
        instance = IntPtr.Zero;
        if (outer != IntPtr.Zero) return unchecked((int)0x80040110);
        var dispatch = Marshal.GetIDispatchForObject(root);
        try { return Marshal.QueryInterface(dispatch, in iid, out instance); }
        finally { Marshal.Release(dispatch); }
    }

    public int LockServer(int locked) => 0;
}

[SupportedOSPlatform("windows")]
internal static class IsolatedCatComHost
{
    [DllImport("ole32.dll")]
    private static extern int CoInitializeEx(IntPtr reserved, uint flags);
    [DllImport("ole32.dll")]
    private static extern void CoUninitialize();
    [DllImport("ole32.dll")]
    private static extern int CoRegisterClassObject(ref Guid clsid, IntPtr factory, uint context, uint flags, out uint cookie);
    [DllImport("ole32.dll")]
    private static extern int CoRevokeClassObject(uint cookie);

    internal static int Run()
    {
        var result = CoInitializeEx(IntPtr.Zero, 0);
        if (result < 0) return result;
        try
        {
            using var root = new TestCatRoot();
            var factory = new TestCatFactory(root);
            var pointer = Marshal.GetIUnknownForObject(factory);
            uint cookie = 0;
            var revokeResult = 0;
            try
            {
                var clsid = new Guid("f57ae5a4-c735-493e-8aa6-4b060cfec2ac");
                Marshal.ThrowExceptionForHR(CoRegisterClassObject(ref clsid, pointer, 4, 1, out cookie));
                Console.WriteLine("READY");
                Console.ReadLine();
            }
            finally
            {
                if (cookie != 0) revokeResult = CoRevokeClassObject(cookie);
                Marshal.Release(pointer);
                GC.KeepAlive(factory);
            }
            Marshal.ThrowExceptionForHR(revokeResult);
            return 0;
        }
        finally
        {
            CoUninitialize();
        }
    }
}
