using System;
using System.Reflection;
using System.Runtime.InteropServices;
using FTX1Control.Models;

namespace OmniRigChecks;

[ComVisible(true)]
[Guid("24DC8907-3983-4DFE-94EF-E48120974AF2")]
[InterfaceType(ComInterfaceType.InterfaceIsIDispatch)]
public interface ITestPrototypeRoot
{
    [DispId(1)] object Rig1 { get; }
    [DispId(2)] object Rig2 { get; }
    [DispId(3)] string LastCommandSecurity { get; }
    [DispId(4)] bool EnhancedArbitration { get; set; }
    [DispId(5)] object OmniRig { get; }
    [DispId(6)] void FireOriginalEvents();
    [DispId(7)] int TestMode { get; set; }
    [DispId(8)] object DisabledRig { get; }
}

[ComVisible(true)]
[ClassInterface(ClassInterfaceType.None)]
public sealed class TestPrototypeRoot : ITestPrototypeRoot
{
    private readonly OmniRigComServer _server;
    private readonly TestRadioBridge _bridge;
    private readonly OmniRigCommandArbiter _arbiter = new();
    private readonly OmniRigComRig _disabledRig;

    public TestPrototypeRoot(string? independentTypeLibrary)
    {
        _bridge = new TestRadioBridge(new OmniRigRadioSnapshot(OmniRigRigStatus.Online, true, 14_250_000, 14_100_000,
            true, OmniRigRigParam.VfoA, OmniRigRigParam.SsbUpper, false, "Online", "FTX-1",
            IsTransmitStateKnown: true));
        _server = new OmniRigComServer(_arbiter, _bridge,
            OmniRigRigProfile.FullTransceiver, OmniRigRigProfile.FullTransceiver);
        _disabledRig = new OmniRigComRig(2, _arbiter, _bridge, OmniRigRigProfile.Disabled);
        if (independentTypeLibrary is not null)
        {
            typeof(OmniRigComServer).GetMethod("EnableTypeInformationForTesting", BindingFlags.NonPublic | BindingFlags.Instance)!
                .Invoke(_server, new object[] { independentTypeLibrary });
            typeof(OmniRigComRig).GetMethod("EnableTypeInformationForTesting", BindingFlags.NonPublic | BindingFlags.Instance)!
                .Invoke(_disabledRig, new object[] { independentTypeLibrary });
        }
    }

    internal sealed class TestRadioBridge(OmniRigRadioSnapshot initialState) : IOmniRigRadioBridge
    {
        private readonly object _sync = new();
        private string _lastCommandSecurity = "not called";
        private OmniRigRadioSnapshot _snapshot = initialState;

        [DllImport("ole32.dll")]
        private static extern int CoGetCallContext(ref Guid iid, out IntPtr context);
        [DllImport("ole32.dll")]
        private static extern int CoQueryClientBlanket(out uint service, IntPtr authorization, IntPtr principal,
            out uint level, IntPtr impersonation, IntPtr privileges, IntPtr capabilities);

        internal string LastCommandSecurity
        {
            get { lock (_sync) return _lastCommandSecurity; }
        }

        public OmniRigRadioSnapshot GetSnapshot()
        {
            lock (_sync) return _snapshot;
        }

        internal void SetTestMode(OmniRigRigParam mode)
        {
            lock (_sync) _snapshot = _snapshot with { Mode = mode };
        }

        public bool SetFrequency(OmniRigCommandSource source, int vfo, int frequencyHz, OmniRigRadioSnapshot? expected = null)
        {
            if (frequencyHz < 0)
                return false;
            var iid = new Guid("0000013E-0000-0000-C000-000000000046");
            var contextResult = CoGetCallContext(ref iid, out var context);
            if (context != IntPtr.Zero) Marshal.Release(context);
            var blanketResult = CoQueryClientBlanket(out var service, IntPtr.Zero, IntPtr.Zero,
                out var level, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
            lock (_sync)
            {
                _lastCommandSecurity = $"{contextResult:X8}/{blanketResult:X8}/{service}/{level}";
                _snapshot = vfo switch
                {
                    0 => _snapshot with { MainFrequencyHz = frequencyHz },
                    1 => _snapshot with { SubFrequencyHz = frequencyHz },
                    _ => throw new ArgumentOutOfRangeException(nameof(vfo))
                };
            }
            return true;
        }

        public bool SetSplit(OmniRigCommandSource source, bool enabled) => throw new NotSupportedException();
        public bool SetTransmitVfo(OmniRigCommandSource source, int vfo, OmniRigRadioSnapshot? expected = null) => throw new NotSupportedException();
        public bool SetMode(OmniRigCommandSource source, int vfo, OmniRigRigParam mode, OmniRigRadioSnapshot? expected = null) => throw new NotSupportedException();
        public bool SetTransmit(OmniRigCommandSource source, bool enabled) => throw new NotSupportedException();
        public bool SetSimplexMode(OmniRigCommandSource source, OmniRigRadioSnapshot expected, int vfo, int frequencyHz) =>
            throw new NotSupportedException();
        public bool SetSplitMode(OmniRigCommandSource source, OmniRigRadioSnapshot expected,
            int rxVfo, int rxFrequencyHz, int txVfo, int txFrequencyHz) => throw new NotSupportedException();
        public bool SendCustomCommand(OmniRigCommandSource source, object command, int replyLength, object replyEnd, out object reply) =>
            throw new NotSupportedException();
    }

    public object Rig1 => _server.Rig1;
    public object Rig2 => _server.Rig2;
    public object DisabledRig => _disabledRig;
    public object OmniRig => _server;
    public string LastCommandSecurity => _bridge.LastCommandSecurity;
    public int TestMode
    {
        get => (int)_bridge.GetSnapshot().Mode;
        set => _bridge.SetTestMode((OmniRigRigParam)value);
    }
    public void FireOriginalEvents()
    {
        void Notify(string name, params object[] arguments) =>
            InvokeNotification(name, arguments);
        Notify("NotifyVisibleChange");
        Notify("NotifyRigTypeChange", 1);
        Notify("NotifyStatusChange", 2);
        Notify("NotifyParamsChange", 1, 42);
        Notify("NotifyCustomReply", 2, new byte[] { 1, 2 }, new byte[] { 3, 4 });
    }

    private void InvokeNotification(string name, object[] arguments)
    {
        try
        {
            typeof(OmniRigComServer).GetMethod(name, BindingFlags.NonPublic | BindingFlags.Instance)!
                .Invoke(_server, arguments);
        }
        catch (TargetInvocationException exception) when (exception.InnerException is not null)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(exception.InnerException).Throw();
            throw;
        }
    }
    public bool EnhancedArbitration
    {
        get => _arbiter.ArbitrationEnabled && _arbiter.Mode == OmniRigServerMode.Enhanced;
        set
        {
            _arbiter.Mode = value ? OmniRigServerMode.Enhanced : OmniRigServerMode.Compatibility;
            _arbiter.ArbitrationEnabled = value;
        }
    }
}

[ComVisible(true)]
[Guid("00000001-0000-0000-C000-000000000046")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface ITestPrototypeFactory
{
    [PreserveSig] int CreateInstance(IntPtr outer, ref Guid iid, out IntPtr instance);
    [PreserveSig] int LockServer(int locked);
}

[ComVisible(true)]
[ClassInterface(ClassInterfaceType.None)]
public sealed class TestPrototypeFactory : ITestPrototypeFactory
{
    private readonly TestPrototypeRoot _root;

    public TestPrototypeFactory(string? independentTypeLibrary) => _root = new(independentTypeLibrary);

    public int CreateInstance(IntPtr outer, ref Guid iid, out IntPtr instance)
    {
        instance = IntPtr.Zero;
        if (outer != IntPtr.Zero) return unchecked((int)0x80040110);
        var dispatch = Marshal.GetIDispatchForObject(_root);
        try { return Marshal.QueryInterface(dispatch, in iid, out instance); }
        finally { Marshal.Release(dispatch); }
    }

    public int LockServer(int locked) => 0;
}

internal static class IsolatedPrototypeHost
{
    [DllImport("ole32.dll")]
    private static extern int CoInitializeEx(IntPtr reserved, uint flags);
    [DllImport("ole32.dll")]
    private static extern void CoUninitialize();
    [DllImport("ole32.dll")]
    private static extern int CoRegisterClassObject(ref Guid clsid, IntPtr factory, uint context, uint flags, out uint cookie);
    [DllImport("ole32.dll")]
    private static extern int CoRevokeClassObject(uint cookie);

    internal static int Run(string? independentTypeLibrary)
    {
        var result = CoInitializeEx(IntPtr.Zero, 0);
        if (result < 0)
        {
            Console.Error.WriteLine($"CoInitializeEx: 0x{result:X8}");
            return 1;
        }

        var factory = new TestPrototypeFactory(independentTypeLibrary);
        var pointer = Marshal.GetIUnknownForObject(factory);
        uint cookie = 0;
        var exitCode = 0;
        try
        {
            var clsid = new Guid("f57ae5a4-c735-493e-8aa6-4b060cfec2ac");
            result = CoRegisterClassObject(ref clsid, pointer, 4, 1, out cookie);
            if (result < 0)
            {
                Console.Error.WriteLine($"CoRegisterClassObject: 0x{result:X8}");
                exitCode = 1;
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
                result = CoRevokeClassObject(cookie);
                if (result < 0)
                {
                    Console.Error.WriteLine($"CoRevokeClassObject: 0x{result:X8}");
                    exitCode = 1;
                }
            }
            Marshal.Release(pointer);
            GC.KeepAlive(factory);
            CoUninitialize();
        }
        return exitCode;
    }
}
