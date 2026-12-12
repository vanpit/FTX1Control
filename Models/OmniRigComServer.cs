using System;
using System.Runtime.InteropServices;

namespace FTX1Control.Models;

[ComVisible(false)]
[Guid("0839E8C6-ED30-4950-8087-966F970F0CAE")]
[ProgId("OmniRig.OmniRigX")]
[ComSourceInterfaces(typeof(IOmniRigXEvents))]
[ClassInterface(ClassInterfaceType.None)]
public sealed class OmniRigComServer : IOmniRigX
{
    private readonly OmniRigStateCache _cache;
    private readonly OmniRigCommandArbiter _arbiter;
    private readonly IOmniRigRadioBridge? _bridge;
    private readonly OmniRigRigProfile _rig1Profile;
    private readonly OmniRigRigProfile _rig2Profile;
    private bool _dialogVisible;

    public OmniRigComServer()
        : this(new OmniRigStateCache(), new OmniRigCommandArbiter(),
            null, OmniRigRigProfile.FullTransceiver, OmniRigRigProfile.FullTransceiver)
    {
    }

    public OmniRigComServer(
        OmniRigStateCache cache,
        OmniRigCommandArbiter arbiter,
        IOmniRigRadioBridge? bridge,
        OmniRigRigProfile rig1Profile,
        OmniRigRigProfile rig2Profile)
    {
        _cache = cache;
        _arbiter = arbiter;
        _bridge = bridge;
        _rig1Profile = rig1Profile;
        _rig2Profile = rig2Profile;
    }

    public int InterfaceVersion => 0x0101;
    public int SoftwareVersion => 1;

    public IRigX Rig1 => new OmniRigComRig(
        1, _cache, _arbiter, _bridge, _rig1Profile);

    public IRigX Rig2 => new OmniRigComRig(
        2, _cache, _arbiter, _bridge, _rig2Profile);

    public bool DialogVisible
    {
        get => _dialogVisible;
        set => _dialogVisible = value;
    }
}

[ComVisible(true)]
[ClassInterface(ClassInterfaceType.None)]
public sealed class OmniRigComRig : IRigX
{
    private readonly int _rigNumber;
    private readonly OmniRigStateCache _cache;
    private readonly OmniRigCommandArbiter _arbiter;
    private readonly IOmniRigRadioBridge? _bridge;
    private readonly OmniRigRigProfile _profile;

    public OmniRigComRig(
        int rigNumber,
        OmniRigStateCache cache,
        OmniRigCommandArbiter arbiter,
        IOmniRigRadioBridge? bridge,
        OmniRigRigProfile profile)
    {
        _rigNumber = rigNumber;
        _cache = cache;
        _arbiter = arbiter;
        _bridge = bridge;
        _profile = profile;
    }

    public string RigType => _profile == OmniRigRigProfile.Disabled ? "Disabled" : "Yaesu FTX-1";
    public int ReadableParams => _profile == OmniRigRigProfile.Disabled ? 0 : GetMask(true);
    public int WriteableParams => _profile == OmniRigRigProfile.Disabled ? 0 : GetMask(false);
    public OmniRigRigStatus Status => GetSnapshot().Status;
    public string StatusStr => GetSnapshot().StatusText;

    public int Freq
    {
        get => GetRxFrequency();
        set => SetFrequency(0, value);
    }

    public int FreqA
    {
        get => GetSnapshot().MainFrequencyHz;
        set => SetFrequency(0, value);
    }

    public int FreqB
    {
        get => GetSnapshot().SubFrequencyHz;
        set => SetFrequency(1, value);
    }

    public int RitOffset
    {
        get => 0;
        set { }
    }

    public int Pitch
    {
        get => 0;
        set { }
    }

    public OmniRigRigParam Vfo
    {
        get => GetSnapshot().Vfo;
        set
        {
            if (TrySetParameter(OmniRigRigParam.VfoA, 50)
                && value is OmniRigRigParam.VfoA or OmniRigRigParam.VfoB)
            {
                var vfo = value == OmniRigRigParam.VfoB ? 1 : 0;
                _bridge?.SetTransmitVfo(vfo);
            }
        }
    }

    public OmniRigRigParam Split
    {
        get => GetSnapshot().IsSplit ? OmniRigRigParam.SplitOn : OmniRigRigParam.SplitOff;
        set
        {
            if (value is OmniRigRigParam.SplitOn or OmniRigRigParam.SplitOff
                && TrySetParameter(OmniRigRigParam.SplitOn, 50))
                _bridge?.SetSplit(value == OmniRigRigParam.SplitOn);
        }
    }

    public OmniRigRigParam Rit
    {
        get => OmniRigRigParam.RitOff;
        set { }
    }

    public OmniRigRigParam Xit
    {
        get => OmniRigRigParam.XitOff;
        set { }
    }

    public OmniRigRigParam Tx
    {
        get => GetSnapshot().IsTransmitting ? OmniRigRigParam.Tx : OmniRigRigParam.Rx;
        set
        {
            if (value is OmniRigRigParam.Tx or OmniRigRigParam.Rx
                && TrySetParameter(OmniRigRigParam.Tx, 100))
                _bridge?.SetTransmit(value == OmniRigRigParam.Tx);
        }
    }

    public OmniRigRigParam Mode
    {
        get => GetSnapshot().Mode;
        set
        {
            if (TrySetParameter(OmniRigRigParam.CwUpper, 50))
                _bridge?.SetMode(GetSnapshot().Vfo == OmniRigRigParam.VfoB ? 1 : 0, value);
        }
    }

    public bool IsParamReadable(OmniRigRigParam param) =>
        _profile != OmniRigRigProfile.Disabled && (GetMask(true) & (int)param) != 0;

    public bool IsParamWriteable(OmniRigRigParam param) =>
        _profile != OmniRigRigProfile.Disabled && (GetMask(false) & (int)param) != 0;

    public void ClearRit() { }

    public void SetSimplexMode(int freq)
    {
        if (TrySetParameter(OmniRigRigParam.Freq, 50))
        {
            var snapshot = GetSnapshot();
            var vfo = snapshot.Vfo == OmniRigRigParam.VfoB ? 1 : 0;
            _bridge?.SetSplit(false);
            _bridge?.SetFrequency(vfo, freq);
        }
    }

    public void SetSplitMode(int rxFreq, int txFreq)
    {
        if (!TrySetParameter(OmniRigRigParam.SplitOn, 50))
            return;
        var snapshot = GetSnapshot();
        var rxVfo = snapshot.Vfo == OmniRigRigParam.VfoB ? 1 : 0;
        var txVfo = 1 - rxVfo;
        _bridge?.SetFrequency(rxVfo, rxFreq);
        _bridge?.SetFrequency(txVfo, txFreq);
        _bridge?.SetSplit(true);
    }

    public int FrequencyOfTone(int tone) => GetRxFrequency() + tone;

    public void SendCustomCommand(object command, int replyLength, object replyEnd)
    {
        if (!TrySetParameter(OmniRigRigParam.Unknown, 100))
            return;
        _bridge?.SendCustomCommand(command, replyLength, replyEnd, out _);
    }

    public int GetRxFrequency()
    {
        var snapshot = GetSnapshot();
        return snapshot.Vfo == OmniRigRigParam.VfoB
            ? snapshot.SubFrequencyHz
            : snapshot.MainFrequencyHz;
    }

    public int GetTxFrequency()
    {
        var snapshot = GetSnapshot();
        return snapshot.IsSplit
            ? (snapshot.Vfo == OmniRigRigParam.VfoB ? snapshot.MainFrequencyHz : snapshot.SubFrequencyHz)
            : GetRxFrequency();
    }

    public IPortBits PortBits => new OmniRigComPortBits();

    private OmniRigRadioSnapshot GetSnapshot() => _cache.Snapshot;

    private void SetFrequency(int vfo, int frequencyHz)
    {
        if (TrySetParameter(OmniRigRigParam.Freq, 50))
            _bridge?.SetFrequency(vfo, frequencyHz);
    }

    private bool TrySetParameter(OmniRigRigParam parameter, int priority)
    {
        if (_profile == OmniRigRigProfile.Disabled)
            return false;
        if (_profile == OmniRigRigProfile.MainReceiver && parameter == OmniRigRigParam.FreqB)
            return false;
        if (_profile == OmniRigRigProfile.SubReceiver && parameter == OmniRigRigParam.FreqA)
            return false;
        return _arbiter.TryReserve($"Rig{_rigNumber}", parameter, priority);
    }

    private int GetMask(bool readable)
    {
        var freqMask = readable
            ? (int)OmniRigRigParam.Freq | (int)OmniRigRigParam.FreqA | (int)OmniRigRigParam.FreqB
            : (int)OmniRigRigParam.Freq | (int)OmniRigRigParam.FreqA | (int)OmniRigRigParam.FreqB;
        var common = (int)OmniRigRigParam.VfoA | (int)OmniRigRigParam.VfoB
            | (int)OmniRigRigParam.VfoEqual | (int)OmniRigRigParam.VfoSwap
            | (int)OmniRigRigParam.SplitOn | (int)OmniRigRigParam.SplitOff
            | (int)OmniRigRigParam.Rx | (int)OmniRigRigParam.Tx
            | (int)OmniRigRigParam.CwUpper | (int)OmniRigRigParam.CwLower
            | (int)OmniRigRigParam.SsbUpper | (int)OmniRigRigParam.SsbLower
            | (int)OmniRigRigParam.DigitalUpper | (int)OmniRigRigParam.DigitalLower
            | (int)OmniRigRigParam.Am | (int)OmniRigRigParam.Fm;
        if (_profile == OmniRigRigProfile.MainReceiver)
            return freqMask & ~((int)OmniRigRigParam.FreqB) | (int)OmniRigRigParam.Rx;
        if (_profile == OmniRigRigProfile.SubReceiver)
            return freqMask & ~((int)OmniRigRigParam.FreqA) | (int)OmniRigRigParam.Rx;
        return freqMask | common;
    }
}

[ComVisible(true)]
[ClassInterface(ClassInterfaceType.None)]
public sealed class OmniRigComPortBits : IPortBits
{
    private static readonly object Sync = new();
    private static bool _rts;
    private static bool _dtr;
    private static bool _locked;
    private static DateTimeOffset _lockExpires;

    public bool Lock()
    {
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
        get => _rts;
        set { lock (Sync) _rts = value; }
    }

    public bool Dtr
    {
        get => _dtr;
        set { lock (Sync) _dtr = value; }
    }

    public bool Cts => false;
    public bool Dsr => false;

    public void Unlock()
    {
        lock (Sync)
        {
            _locked = false;
            _lockExpires = default;
        }
    }
}
