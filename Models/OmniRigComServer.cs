using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using FTX1Control.Services;

namespace FTX1Control.Models;

[ComVisible(true)]
[Guid("0839E8C6-ED30-4950-8087-966F970F0CAE")]
[ProgId("OmniRig.OmniRigX")]
[ComSourceInterfaces(typeof(IOmniRigXEvents))]
[ComDefaultInterface(typeof(IOmniRigX))]
[ClassInterface(ClassInterfaceType.None)]
public sealed class OmniRigComServer : IOmniRigX, IConnectionPointContainer, ICustomQueryInterface
{
    private readonly OmniRigComRig _rig1;
    private readonly OmniRigComRig _rig2;
    private readonly OmniRigEventConnectionPoint _events;
    private readonly Action<string, string?, string?>? _recordDiagnostic;
    private readonly Action<int?>? _observeCall;
    private OmniRigTypeInfoDispatch? _typeInfoDispatch;
    private bool _dialogVisible;

    public OmniRigComServer()
        : this(new OmniRigCommandArbiter(),
            null, OmniRigRigProfile.FullTransceiver, OmniRigRigProfile.FullTransceiver)
    {
    }

    public OmniRigComServer(
        OmniRigCommandArbiter arbiter,
        IOmniRigRadioBridge? bridge,
        OmniRigRigProfile rig1Profile,
        OmniRigRigProfile rig2Profile)
        : this(arbiter, bridge, rig1Profile, rig2Profile, new OmniRigClientSession(), null)
    {
    }

    internal OmniRigComServer(
        OmniRigCommandArbiter arbiter,
        IOmniRigRadioBridge? bridge,
        OmniRigRigProfile rig1Profile,
        OmniRigRigProfile rig2Profile,
        OmniRigClientSession session,
        Func<bool>? hasActiveArbitration,
        CatDiagnosticsService? diagnostics = null,
        Func<OmniRigClientPermission, int, IOmniRigRadioBridge>? bridgeForCall = null,
        Action<int?>? observeCall = null, Func<int, int, int>? filterWritable = null)
    {
        Session = session ?? throw new ArgumentNullException(nameof(session));
        _observeCall = observeCall;
        _recordDiagnostic = (eventName, frame, reason) =>
            diagnostics?.Record(eventName, source: OmniRigClientSession.Describe("COM", session), frame: frame, reason: reason);
        _rig1 = new OmniRigComRig(1, arbiter, bridge, rig1Profile, hasActiveArbitration,
            (eventName, frame, reason) => diagnostics?.Record(eventName,
                source: OmniRigClientSession.Describe("Rig1", session), frame: frame, reason: reason), session.Id,
            bridgeForCall, observeCall, filterWritable);
        _rig2 = new OmniRigComRig(2, arbiter, bridge, rig2Profile, hasActiveArbitration,
            (eventName, frame, reason) => diagnostics?.Record(eventName,
                source: OmniRigClientSession.Describe("Rig2", session), frame: frame, reason: reason), session.Id,
            bridgeForCall, observeCall, filterWritable);
        _events = new OmniRigEventConnectionPoint(this, (eventName, frame, reason) =>
            diagnostics?.Record(eventName, source: OmniRigClientSession.Describe("Events", session),
                frame: frame, reason: reason));
        diagnostics?.Record("omnirig.com.session.created",
            source: OmniRigClientSession.Describe("COM", session),
            frame: $"Rig1={rig1Profile};Rig2={rig2Profile}");
    }

    internal OmniRigClientSession Session { get; }

    public int InterfaceVersion { get { ObserveCaller(); return 0x0101; } }
    public int SoftwareVersion { get { ObserveCaller(); return 1; } }

    public IRigX Rig1
    {
        get
        {
            _observeCall?.Invoke(1);
            if (OperatingSystem.IsWindows())
                OmniRigRpcCallProbe.Record(OmniRigRpcCallProbe.Capture("Rig1", Session.Id));
            return _rig1;
        }
    }

    public IRigX Rig2 { get { _observeCall?.Invoke(2); return _rig2; } }

    internal void ObserveCaller() => _observeCall?.Invoke(null);

    public bool DialogVisible
    {
        get { ObserveCaller(); return _dialogVisible; }
        set { ObserveCaller(); _dialogVisible = value; }
    }

    internal void EnableTypeInformationForTesting(string libraryPath)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        if (_typeInfoDispatch is not null) throw new InvalidOperationException("Type information is already enabled.");
        _rig1.EnableTypeInformationForTesting(libraryPath);
        _rig2.EnableTypeInformationForTesting(libraryPath);
        _typeInfoDispatch = OmniRigTypeInfoDispatch.Create(this, typeof(IOmniRigX), libraryPath);
    }

    public CustomQueryInterfaceResult GetInterface(ref Guid iid, out IntPtr pointer)
    {
        if (OperatingSystem.IsWindows() && _typeInfoDispatch is not null)
            return _typeInfoDispatch.GetInterface(ref iid, out pointer);
        pointer = IntPtr.Zero;
        return CustomQueryInterfaceResult.NotHandled;
    }

    public void EnumConnectionPoints(out IEnumConnectionPoints points) =>
        points = CreateConnectionPointEnumerator();

    private IEnumConnectionPoints CreateConnectionPointEnumerator()
    {
        ObserveCaller();
        return new OmniRigConnectionPointEnumerator(new IConnectionPoint[] { _events });
    }

    public void FindConnectionPoint(ref Guid iid, out IConnectionPoint point)
    {
        ObserveCaller();
        if (iid != typeof(IOmniRigXEvents).GUID)
        {
            _recordDiagnostic?.Invoke("omnirig.com.find_connection_point.failed", iid.ToString("B"),
                "HRESULT=0x80040200");
            throw new COMException("The connection point is not supported.", unchecked((int)0x80040200));
        }
        point = _events;
        _recordDiagnostic?.Invoke("omnirig.com.find_connection_point", iid.ToString("B"), "HRESULT=0x00000000");
    }

    internal void NotifyVisibleChange() => _events.VisibleChange();
    internal void NotifyRigTypeChange(int rigNumber) => _events.RigTypeChange(rigNumber);
    internal void NotifyStatusChange(int rigNumber) => _events.StatusChange(rigNumber);
    internal void NotifyStatusChangeForCookie(int rigNumber, int cookie) =>
        _events.StatusChange(rigNumber, cookie);
    internal void NotifyParamsChange(int rigNumber, int parameters) => _events.ParamsChange(rigNumber, parameters);
    internal int EventCookie => _events.ActiveCookie;
    internal void NotifyParamsChangeForCookie(int rigNumber, int parameters, int cookie) =>
        _events.ParamsChange(rigNumber, parameters, cookie);
    internal void NotifyCustomReply(int rigNumber, object command, object reply) =>
        _events.CustomReply(rigNumber, command, reply);
}

[ComVisible(true)]
[ClassInterface(ClassInterfaceType.None)]
public sealed class OmniRigComRig : IRigX, ICustomQueryInterface
{
    private readonly int _rigNumber;
    private readonly OmniRigCommandSource _source;
    private readonly OmniRigCommandArbiter _arbiter;
    private readonly IOmniRigRadioBridge? _bridge;
    private readonly OmniRigRigProfile _profile;
    private readonly Func<bool>? _hasActiveArbitration;
    private readonly Action<string, string?, string?>? _recordDiagnostic;
    private readonly Guid? _probeSession;
    private readonly Func<OmniRigClientPermission, int, IOmniRigRadioBridge>? _bridgeForCall;
    private readonly Action<int?>? _observeCall;
    private readonly Func<int, int, int>? _filterWritable;
    private readonly OmniRigComPortBits _portBits;
    private OmniRigTypeInfoDispatch? _typeInfoDispatch;
    private static readonly OmniRigRadioSnapshot NotConfigured = new(
        OmniRigRigStatus.NotConfigured, false, 0, 0, false, OmniRigRigParam.Unknown,
        OmniRigRigParam.Unknown, false, "Not configured", "FTX-1", false);
    private static readonly OmniRigRadioSnapshot Disabled = NotConfigured with
    {
        Status = OmniRigRigStatus.Disabled,
        StatusText = "Disabled",
        RigType = "Disabled"
    };

    public OmniRigComRig(
        int rigNumber,
        OmniRigCommandArbiter arbiter,
        IOmniRigRadioBridge? bridge,
        OmniRigRigProfile profile)
        : this(rigNumber, arbiter, bridge, profile, null)
    {
    }

    internal OmniRigComRig(
        int rigNumber,
        OmniRigCommandArbiter arbiter,
        IOmniRigRadioBridge? bridge,
        OmniRigRigProfile profile,
        Func<bool>? hasActiveArbitration,
        Action<string, string?, string?>? recordDiagnostic = null,
        Guid? probeSession = null,
        Func<OmniRigClientPermission, int, IOmniRigRadioBridge>? bridgeForCall = null,
        Action<int?>? observeCall = null, Func<int, int, int>? filterWritable = null)
    {
        _rigNumber = rigNumber;
        _source = rigNumber switch
        {
            1 => OmniRigCommandSource.Rig1,
            2 => OmniRigCommandSource.Rig2,
            _ => throw new ArgumentOutOfRangeException(nameof(rigNumber))
        };
        _arbiter = arbiter;
        _bridge = bridge;
        _profile = profile;
        _hasActiveArbitration = hasActiveArbitration;
        _recordDiagnostic = recordDiagnostic;
        _probeSession = probeSession;
        _bridgeForCall = bridgeForCall;
        _observeCall = observeCall;
        _filterWritable = filterWritable;
        _portBits = new OmniRigComPortBits(() => _observeCall?.Invoke(_rigNumber));
    }

    internal void EnableTypeInformationForTesting(string libraryPath)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        if (_typeInfoDispatch is not null) throw new InvalidOperationException("Type information is already enabled.");
        _portBits.EnableTypeInformationForTesting(libraryPath);
        _typeInfoDispatch = OmniRigTypeInfoDispatch.Create(this, typeof(IRigX), libraryPath);
    }

    public CustomQueryInterfaceResult GetInterface(ref Guid iid, out IntPtr pointer)
    {
        if (OperatingSystem.IsWindows() && _typeInfoDispatch is not null)
            return _typeInfoDispatch.GetInterface(ref iid, out pointer);
        pointer = IntPtr.Zero;
        return CustomQueryInterfaceResult.NotHandled;
    }

    public string RigType => RecordRead("RigType", _profile == OmniRigRigProfile.Disabled ? "Disabled"
        : _bridge is null ? "NONE" : "Yaesu FTX-1");
    public int ReadableParams => RecordRead("ReadableParams", _profile == OmniRigRigProfile.Disabled ? 0 : GetMask(true));
    public int WriteableParams => RecordRead("WriteableParams", _profile == OmniRigRigProfile.Disabled ? 0 : GetWritableMask());
    public OmniRigRigStatus Status => RecordRead("Status", GetSnapshot().Status);
    public string StatusStr => RecordRead("StatusStr", GetSnapshot().StatusText);

    public int Freq
    {
        get => RecordRead("Freq", GetReceiveFrequency(GetSnapshot()));
        set
        {
            var snapshot = GetSnapshot();
            SetFrequency(RequireReceiveVfo(snapshot), value,
                snapshot, _profile == OmniRigRigProfile.FullTransceiver);
        }
    }

    public int FreqA
    {
        get
        {
            if (OperatingSystem.IsWindows())
                OmniRigRpcCallProbe.Record(OmniRigRpcCallProbe.Capture("FreqA.get", _probeSession));
            return RecordRead("FreqA", GetSnapshot().MainFrequencyHz);
        }
        set
        {
            if (OperatingSystem.IsWindows())
                OmniRigRpcCallProbe.Record(OmniRigRpcCallProbe.Capture("FreqA.put", _probeSession));
            SetFrequency(0, value, GetSnapshot());
        }
    }

    public int FreqB
    {
        get => RecordRead("FreqB", GetSnapshot().SubFrequencyHz);
        set => SetFrequency(1, value, GetSnapshot());
    }

    public int RitOffset
    {
        get { _observeCall?.Invoke(_rigNumber); return 0; }
        set { _observeCall?.Invoke(_rigNumber); }
    }

    public int Pitch
    {
        get { _observeCall?.Invoke(_rigNumber); return 0; }
        set { _observeCall?.Invoke(_rigNumber); }
    }

    public OmniRigRigParam Vfo
    {
        get => GetSnapshot().Vfo;
        set
        {
            if (value is OmniRigRigParam.VfoA or OmniRigRigParam.VfoB
                && TrySetParameter(OmniRigRigParam.VfoA))
            {
                var snapshot = GetSnapshot();
                if (!snapshot.IsSplitKnown)
                    throw new COMException("The radio SPLIT state is unknown.", unchecked((int)0x80004005));
                var receiveVfo = value == OmniRigRigParam.VfoB ? 1 : 0;
                var vfo = snapshot.IsSplit ? 1 - receiveVfo : receiveVfo;
                EnsureAccepted(GetCommandBridge(OmniRigClientPermission.Routing).SetTransmitVfo(_source, vfo, snapshot), "VFO");
            }
        }
    }

    public OmniRigRigParam Split
    {
        get
        {
            var snapshot = GetSnapshot();
            return !snapshot.IsSplitKnown ? OmniRigRigParam.Unknown
                : snapshot.IsSplit ? OmniRigRigParam.SplitOn : OmniRigRigParam.SplitOff;
        }
        set
        {
            if (value is OmniRigRigParam.SplitOn or OmniRigRigParam.SplitOff
                && TrySetParameter(OmniRigRigParam.SplitOn))
                EnsureAccepted(GetCommandBridge(OmniRigClientPermission.Routing).SetSplit(_source, value == OmniRigRigParam.SplitOn, GetSnapshot()), "split");
        }
    }

    public OmniRigRigParam Rit
    {
        get { _observeCall?.Invoke(_rigNumber); return OmniRigRigParam.Unknown; }
        set { _observeCall?.Invoke(_rigNumber); Trace.TraceWarning("OmniRig RIT control is not supported."); }
    }

    public OmniRigRigParam Xit
    {
        get { _observeCall?.Invoke(_rigNumber); return OmniRigRigParam.Unknown; }
        set { _observeCall?.Invoke(_rigNumber); Trace.TraceWarning("OmniRig XIT control is not supported."); }
    }

    public OmniRigRigParam Tx
    {
        get
        {
            var snapshot = GetSnapshot();
            return !snapshot.IsTransmitStateKnown ? OmniRigRigParam.Unknown
                : snapshot.IsTransmitting ? OmniRigRigParam.Tx : OmniRigRigParam.Rx;
        }
        set
        {
            if (value is OmniRigRigParam.Tx or OmniRigRigParam.Rx
                && TrySetParameter(OmniRigRigParam.Tx))
                EnsureAccepted(GetCommandBridge(value == OmniRigRigParam.Tx ? OmniRigClientPermission.Ptt : OmniRigClientPermission.None)
                    .SetTransmit(_source, value == OmniRigRigParam.Tx), "transmit");
        }
    }

    public OmniRigRigParam Mode
    {
        get => RecordRead("Mode", GetMode(GetSnapshot()));
        set
        {
            if (TrySetParameter(OmniRigRigParam.CwUpper))
            {
                var snapshot = GetSnapshot();
                EnsureAccepted(GetCommandBridge(OmniRigClientPermission.Mode).SetMode(_source, RequireReceiveVfo(snapshot), value, snapshot), "mode");
            }
        }
    }

    public bool IsParamReadable(OmniRigRigParam param)
    {
        _observeCall?.Invoke(_rigNumber);
        return _profile != OmniRigRigProfile.Disabled && (GetMask(true) & (int)param) != 0;
    }

    public bool IsParamWriteable(OmniRigRigParam param)
    {
        _observeCall?.Invoke(_rigNumber);
        return _profile != OmniRigRigProfile.Disabled && (GetWritableMask() & (int)param) != 0;
    }

    public void ClearRit() { _observeCall?.Invoke(_rigNumber); Trace.TraceWarning("OmniRig RIT control is not supported."); }

    public void SetSimplexMode(int freq)
    {
        if (TrySetParameter(OmniRigRigParam.Freq))
        {
            var snapshot = GetSnapshot();
            var vfo = RequireReceiveVfo(snapshot);
            var bridge = GetCommandBridge(OmniRigClientPermission.Frequency
                | (_profile == OmniRigRigProfile.FullTransceiver ? OmniRigClientPermission.Routing : OmniRigClientPermission.None));
            if (_profile == OmniRigRigProfile.FullTransceiver)
            {
                if (!snapshot.IsSplitKnown)
                    throw new COMException("The radio SPLIT state is unknown.", unchecked((int)0x80004005));
                if (snapshot.IsSplit) vfo = 1 - vfo;
                EnsureAccepted(bridge.SetSimplexMode(_source, snapshot, vfo, freq), "simplex");
            }
            else
                EnsureAccepted(bridge.SetFrequency(_source, vfo, freq, snapshot), "simplex frequency");
        }
    }

    public void SetSplitMode(int rxFreq, int txFreq)
    {
        if (!TrySetParameter(OmniRigRigParam.SplitOn))
            return;
        var snapshot = GetSnapshot();
        if (!snapshot.IsSplitKnown)
            throw new COMException("The radio SPLIT state is unknown.", unchecked((int)0x80004005));
        var rxVfo = RequireReceiveVfo(snapshot);
        if (!snapshot.IsSplit) rxVfo = 1 - rxVfo;
        var txVfo = 1 - rxVfo;
        var bridge = GetCommandBridge(OmniRigClientPermission.Frequency | OmniRigClientPermission.Routing);
        EnsureAccepted(bridge.SetSplitMode(_source, snapshot, rxVfo, rxFreq, txVfo, txFreq), "split mode");
    }

    public int FrequencyOfTone(int tone)
    {
        var snapshot = GetSnapshot();
        var frequency = GetReceiveFrequency(snapshot);
        if (frequency == 0)
            throw new COMException("The radio receive frequency is unknown.", unchecked((int)0x80004005));
        var mode = GetMode(snapshot);
        if (mode is OmniRigRigParam.CwUpper or OmniRigRigParam.CwLower)
            throw new COMException("The radio CW pitch is not available.", unchecked((int)0x80004001));
        if (mode == OmniRigRigParam.Unknown)
            throw new COMException("The radio receive mode is unknown.", unchecked((int)0x80004005));
        return mode == OmniRigRigParam.SsbLower
            ? checked(frequency - tone)
            : checked(frequency + tone);
    }

    public void SendCustomCommand(object command, int replyLength, object replyEnd)
    {
        _observeCall?.Invoke(_rigNumber);
        if (!TrySetParameter(OmniRigRigParam.Unknown))
            return;
        EnsureAccepted(GetCommandBridge(OmniRigClientPermission.Frequency | OmniRigClientPermission.Mode
            | OmniRigClientPermission.Routing | OmniRigClientPermission.Ptt)
            .SendCustomCommand(_source, command, replyLength, replyEnd, out _), "custom command");
    }

    public int GetRxFrequency()
    {
        return RecordRead("GetRxFrequency", GetReceiveFrequency(GetSnapshot()));
    }

    private int GetReceiveFrequency(OmniRigRadioSnapshot snapshot) =>
        GetReceiveVfo(snapshot) switch
        {
            0 => snapshot.MainFrequencyHz,
            1 => snapshot.SubFrequencyHz,
            _ => 0
        };

    public int GetTxFrequency()
    {
        var snapshot = GetSnapshot();
        if (!snapshot.IsSplitKnown || snapshot.Vfo is not (OmniRigRigParam.VfoA or OmniRigRigParam.VfoB))
            return RecordRead("GetTxFrequency", 0);
        return RecordRead("GetTxFrequency", snapshot.IsSplit
            ? (snapshot.Vfo == OmniRigRigParam.VfoB ? snapshot.MainFrequencyHz : snapshot.SubFrequencyHz)
            : (snapshot.Vfo == OmniRigRigParam.VfoB ? snapshot.SubFrequencyHz : snapshot.MainFrequencyHz));
    }

    private T RecordRead<T>(string property, T value)
    {
        if (property is "RigType" or "ReadableParams" or "WriteableParams")
            _observeCall?.Invoke(_rigNumber);
        var formatted = value is int mask && property is "ReadableParams" or "WriteableParams"
            ? $"{mask} (0x{mask:X8})" : value?.ToString();
        _recordDiagnostic?.Invoke("omnirig.com.read", $"{property}={formatted}",
            $"Profile={_profile};HRESULT=0x00000000");
        return value;
    }

    public IPortBits PortBits { get { _observeCall?.Invoke(_rigNumber); return _portBits; } }

    private OmniRigRadioSnapshot GetSnapshot()
    {
        _observeCall?.Invoke(_rigNumber);
        return _profile == OmniRigRigProfile.Disabled ? Disabled : _bridge?.GetSnapshot() ?? NotConfigured;
    }

    private int? GetReceiveVfo(OmniRigRadioSnapshot snapshot) => _profile switch
    {
        OmniRigRigProfile.MainReceiver => 0,
        OmniRigRigProfile.SubReceiver => 1,
        _ => snapshot.Vfo switch
        {
            OmniRigRigParam.VfoA => 0,
            OmniRigRigParam.VfoB => 1,
            _ => null
        }
    };

    private int RequireReceiveVfo(OmniRigRadioSnapshot snapshot) =>
        GetReceiveVfo(snapshot)
        ?? throw new COMException("The radio receive VFO is unknown.", unchecked((int)0x80004005));

    private void SetFrequency(int vfo, int frequencyHz, OmniRigRadioSnapshot expected, bool requireSameRouting = false)
    {
        if ((_profile == OmniRigRigProfile.MainReceiver && vfo == 1)
            || (_profile == OmniRigRigProfile.SubReceiver && vfo == 0))
        {
            Trace.TraceWarning("The selected OmniRig receiver profile does not permit this VFO.");
            return;
        }
        if (TrySetParameter(OmniRigRigParam.Freq))
            EnsureAccepted(GetCommandBridge(OmniRigClientPermission.Frequency)
                .SetFrequency(_source, vfo, frequencyHz, expected, requireSameRouting), "frequency");
    }

    private IOmniRigRadioBridge GetCommandBridge(OmniRigClientPermission permission) =>
        _bridgeForCall?.Invoke(permission, _rigNumber)
        ?? _bridge ?? throw new COMException("The OmniRig radio bridge is not configured.", unchecked((int)0x80004005));

    private OmniRigRigParam GetMode(OmniRigRadioSnapshot snapshot) => _profile switch
    {
        OmniRigRigProfile.MainReceiver => snapshot.MainMode,
        OmniRigRigProfile.SubReceiver => snapshot.SubMode,
        _ => snapshot.Mode
    };

    private static void EnsureAccepted(bool accepted, string operation)
    {
        if (!accepted)
            throw new COMException($"The OmniRig {operation} request was not accepted.", unchecked((int)0x80004005));
    }

    private bool TrySetParameter(OmniRigRigParam parameter)
    {
        _observeCall?.Invoke(_rigNumber);
        if (_profile == OmniRigRigProfile.Disabled)
        {
            Trace.TraceWarning("The selected OmniRig rig is disabled.");
            return false;
        }
        if (_profile is OmniRigRigProfile.MainReceiver or OmniRigRigProfile.SubReceiver
            && parameter != OmniRigRigParam.Freq)
        {
            Trace.TraceWarning("The selected OmniRig receiver profile does not permit this command.");
            return false;
        }
        if (_arbiter.ArbitrationEnabled && !(_hasActiveArbitration?.Invoke() ?? false))
            throw new COMException($"Rig {_rigNumber} cannot execute commands until arbitration is fully integrated.",
                unchecked((int)0x80004001));
        return true;
    }

    private int GetMask(bool readable)
    {
        if (_bridge is null)
            return 0;
        var freqMask = (int)OmniRigRigParam.Freq | (int)OmniRigRigParam.FreqA | (int)OmniRigRigParam.FreqB;
        var modes = (int)OmniRigRigParam.CwUpper | (int)OmniRigRigParam.CwLower
            | (int)OmniRigRigParam.SsbUpper | (int)OmniRigRigParam.SsbLower
            | (int)OmniRigRigParam.DigitalUpper | (int)OmniRigRigParam.DigitalLower
            | (int)OmniRigRigParam.Am | (int)OmniRigRigParam.Fm;
        var common = (int)OmniRigRigParam.VfoA | (int)OmniRigRigParam.VfoB
            | (int)OmniRigRigParam.SplitOn | (int)OmniRigRigParam.SplitOff | modes;
        if (_profile == OmniRigRigProfile.MainReceiver)
            return freqMask & ~((int)OmniRigRigParam.FreqB) | (readable ? (int)OmniRigRigParam.Rx | modes : 0);
        if (_profile == OmniRigRigProfile.SubReceiver)
            return freqMask & ~((int)OmniRigRigParam.FreqA) | (readable ? (int)OmniRigRigParam.Rx | modes : 0);
        return freqMask | common
            | (readable ? (int)(OmniRigRigParam.Rx | OmniRigRigParam.Tx) : (int)OmniRigRigParam.Tx);
    }

    private int GetWritableMask()
    {
        var mask = GetMask(false);
        return _filterWritable?.Invoke(_rigNumber, mask) ?? mask;
    }
}

[ComVisible(true)]
[ClassInterface(ClassInterfaceType.None)]
public sealed class OmniRigComPortBits : IPortBits, ICustomQueryInterface
{
    private readonly Action? _observeCall;
    private OmniRigTypeInfoDispatch? _typeInfoDispatch;
    private static readonly object Sync = new();
    private static bool _rts;
    private static bool _dtr;
    private static bool _locked;
    private static DateTimeOffset _lockExpires;

    public OmniRigComPortBits() { }
    internal OmniRigComPortBits(Action observeCall) => _observeCall = observeCall;

    internal void EnableTypeInformationForTesting(string libraryPath)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        if (_typeInfoDispatch is not null) throw new InvalidOperationException("Type information is already enabled.");
        _typeInfoDispatch = OmniRigTypeInfoDispatch.Create(this, typeof(IPortBits), libraryPath);
    }

    public CustomQueryInterfaceResult GetInterface(ref Guid iid, out IntPtr pointer)
    {
        if (OperatingSystem.IsWindows() && _typeInfoDispatch is not null)
            return _typeInfoDispatch.GetInterface(ref iid, out pointer);
        pointer = IntPtr.Zero;
        return CustomQueryInterfaceResult.NotHandled;
    }

    public bool Lock()
    {
        _observeCall?.Invoke();
        lock (Sync)
        {
            if (_locked && _lockExpires > DateTimeOffset.UtcNow)
                return false;
            _locked = true;
            _lockExpires = DateTimeOffset.UtcNow.AddMinutes(5);
            return true;
        }
    }

    public bool Rts
    {
        get { _observeCall?.Invoke(); return _rts; }
        set { _observeCall?.Invoke(); lock (Sync) _rts = value; }
    }

    public bool Dtr
    {
        get { _observeCall?.Invoke(); return _dtr; }
        set { _observeCall?.Invoke(); lock (Sync) _dtr = value; }
    }

    public bool Cts { get { _observeCall?.Invoke(); return false; } }
    public bool Dsr { get { _observeCall?.Invoke(); return false; } }

    public void Unlock()
    {
        _observeCall?.Invoke();
        lock (Sync)
        {
            _locked = false;
            _lockExpires = default;
        }
    }
}
