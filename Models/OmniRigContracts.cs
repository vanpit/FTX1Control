using System;
using System.Runtime.InteropServices;

[assembly: Guid("4FE359C5-A58F-459D-BE95-CA559FB4F270")]
[assembly: TypeLibVersion(1, 0)]

namespace FTX1Control.Models;

public enum OmniRigRigParam : int
{
    Unknown = 0x00000001,
    Freq = 0x00000002,
    FreqA = 0x00000004,
    FreqB = 0x00000008,
    Pitch = 0x00000010,
    RitOffset = 0x00000020,
    Rit0 = 0x00000040,
    VfoAa = 0x00000080,
    VfoAb = 0x00000100,
    VfoBa = 0x00000200,
    VfoBb = 0x00000400,
    VfoA = 0x00000800,
    VfoB = 0x00001000,
    VfoEqual = 0x00002000,
    VfoSwap = 0x00004000,
    SplitOn = 0x00008000,
    SplitOff = 0x00010000,
    RitOn = 0x00020000,
    RitOff = 0x00040000,
    XitOn = 0x00080000,
    XitOff = 0x00100000,
    Rx = 0x00200000,
    Tx = 0x00400000,
    CwUpper = 0x00800000,
    CwLower = 0x01000000,
    SsbUpper = 0x02000000,
    SsbLower = 0x04000000,
    DigitalUpper = 0x08000000,
    DigitalLower = 0x10000000,
    Am = 0x20000000,
    Fm = 0x40000000
}

public enum OmniRigRigStatus : int
{
    NotConfigured = 0,
    Disabled = 1,
    PortBusy = 2,
    NotResponding = 3,
    Online = 4
}

public enum OmniRigRigProfile
{
    FullTransceiver,
    MainReceiver,
    SubReceiver,
    Disabled
}

public enum OmniRigServerMode
{
    Compatibility,
    Enhanced
}

[ComImport]
[Guid("00000001-0000-0000-C000-000000000046")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IClassFactory
{
    void CreateInstance([MarshalAs(UnmanagedType.Interface)] object? aggregation,
        ref Guid interfaceId,
        [MarshalAs(UnmanagedType.Interface)] out object instance);
    void LockServer([MarshalAs(UnmanagedType.Bool)] bool lockServer);
}

[ComVisible(true)]
[Guid("501A2858-3331-467A-837A-989FDEDACC7D")]
[InterfaceType(ComInterfaceType.InterfaceIsDual)]
public interface IOmniRigX
{
    [DispId(1)]
    int InterfaceVersion { get; }

    [DispId(2)]
    int SoftwareVersion { get; }

    [DispId(3)]
    IRigX Rig1 { get; }

    [DispId(4)]
    IRigX Rig2 { get; }

    [DispId(5)]
    bool DialogVisible { get; set; }
}

[ComVisible(true)]
[Guid("D30A7E51-5862-45B7-BFFA-6415917DA0CF")]
[InterfaceType(ComInterfaceType.InterfaceIsDual)]
public interface IRigX
{
    [DispId(1)] string RigType { get; }
    [DispId(2)] int ReadableParams { get; }
    [DispId(3)] int WriteableParams { get; }
    [DispId(4)] bool IsParamReadable(OmniRigRigParam param);
    [DispId(5)] bool IsParamWriteable(OmniRigRigParam param);
    [DispId(6)] OmniRigRigStatus Status { get; }
    [DispId(7)] string StatusStr { get; }
    [DispId(8)] int Freq { get; set; }
    [DispId(9)] int FreqA { get; set; }
    [DispId(10)] int FreqB { get; set; }
    [DispId(11)] int RitOffset { get; set; }
    [DispId(12)] int Pitch { get; set; }
    [DispId(13)] OmniRigRigParam Vfo { get; set; }
    [DispId(14)] OmniRigRigParam Split { get; set; }
    [DispId(15)] OmniRigRigParam Rit { get; set; }
    [DispId(16)] OmniRigRigParam Xit { get; set; }
    [DispId(17)] OmniRigRigParam Tx { get; set; }
    [DispId(18)] OmniRigRigParam Mode { get; set; }
    [DispId(19)] void ClearRit();
    [DispId(20)] void SetSimplexMode(int freq);
    [DispId(21)] void SetSplitMode(int rxFreq, int txFreq);
    [DispId(22)] int FrequencyOfTone(int tone);
    [DispId(23)] void SendCustomCommand(object command, int replyLength, object replyEnd);
    [DispId(24)] int GetRxFrequency();
    [DispId(25)] int GetTxFrequency();
    [DispId(26)] IPortBits PortBits { get; }
}

[ComVisible(true)]
[Guid("3DEE2CC8-1EA3-46E7-B8B4-3E7321F2446A")]
[InterfaceType(ComInterfaceType.InterfaceIsDual)]
public interface IPortBits
{
    [DispId(1)] bool Lock();
    [DispId(2)] bool Rts { get; set; }
    [DispId(3)] bool Dtr { get; set; }
    [DispId(4)] bool Cts { get; }
    [DispId(5)] bool Dsr { get; }
    [DispId(6)] void Unlock();
}

[ComVisible(true)]
[Guid("2219175F-E561-47E7-AD17-73C4D8891AA1")]
[InterfaceType(ComInterfaceType.InterfaceIsIDispatch)]
public interface IOmniRigXEvents
{
    [DispId(1)] void VisibleChange();
    [DispId(2)] void RigTypeChange(int rigNumber);
    [DispId(3)] void StatusChange(int rigNumber);
    [DispId(4)] void ParamsChange(int rigNumber, int parameters);
    [DispId(5)] void CustomReply(int rigNumber, object command, object reply);
}
