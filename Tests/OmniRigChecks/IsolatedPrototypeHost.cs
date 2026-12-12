using System;
using System.Reflection;
using System.Runtime.InteropServices;
using FTX1Control.Models;
using FTX1Control.Services;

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
    [DispId(9)] int ParentFactoryLocks { get; }
}

[ComVisible(true)]
[ClassInterface(ClassInterfaceType.None)]
public sealed class TestPrototypeRoot : ITestPrototypeRoot
{
    private readonly OmniRigComServer _server;
    private readonly TestRadioBridge _bridge;
    private readonly OmniRigCommandArbiter _arbiter = new();
    private readonly OmniRigComRig _disabledRig;
    private readonly string? _independentTypeLibrary;
    internal Func<int>? ReadParentFactoryLocks { private get; set; }

    public TestPrototypeRoot(string? independentTypeLibrary)
    {
        _independentTypeLibrary = independentTypeLibrary;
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

    internal object CreateParent()
    {
        var parent = new OmniRigComServer(_arbiter, _bridge,
            OmniRigRigProfile.FullTransceiver, OmniRigRigProfile.FullTransceiver);
        if (_independentTypeLibrary is not null)
            parent.EnableTypeInformationForTesting(_independentTypeLibrary);
        return parent;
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

        public bool SetFrequency(OmniRigCommandSource source, int vfo, int frequencyHz, OmniRigRadioSnapshot? expected = null, bool requireSameRouting = false)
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

        public bool SetSplit(OmniRigCommandSource source, bool enabled, OmniRigRadioSnapshot? expected = null) => throw new NotSupportedException();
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
    public int ParentFactoryLocks => ReadParentFactoryLocks?.Invoke()
        ?? throw new InvalidOperationException("Parent factory has not been installed.");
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

internal static class IsolatedPrototypeHost
{
    [DllImport("ole32.dll")]
    private static extern int CoInitializeEx(IntPtr reserved, uint flags);
    [DllImport("ole32.dll")]
    private static extern void CoUninitialize();
    internal static int Run(string? independentTypeLibrary)
    {
        var result = CoInitializeEx(IntPtr.Zero, 0);
        if (result < 0)
        {
            Console.Error.WriteLine($"CoInitializeEx: 0x{result:X8}");
            return 1;
        }

        var exitCode = 0;
        try
        {
            var root = new TestPrototypeRoot(independentTypeLibrary);
            var factory = new OmniRigClassFactory(() => root);
            var parentFactory = new OmniRigClassFactory(root.CreateParent);
            root.ReadParentFactoryLocks = () => parentFactory.ServerLocks;
            using var registration = new OmniRigClassObjectRegistration(
                new Guid("f57ae5a4-c735-493e-8aa6-4b060cfec2ac"), factory);
            using var parentRegistration = new OmniRigClassObjectRegistration(
                new Guid("a698e08f-cc85-4295-a53b-ea67e08e5714"),
                parentFactory);
            Console.WriteLine("READY");
            Console.ReadLine();
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine($"COM host: {exception}");
            exitCode = 1;
        }
        finally
        {
            CoUninitialize();
        }
        return exitCode;
    }
}
