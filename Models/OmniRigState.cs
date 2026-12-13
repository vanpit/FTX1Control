using System;

namespace FTX1Control.Models;

public enum RadioTransmitOrigin
{
    Unspecified,
    Receive,
    CatPtt,
    PhysicalPtt
}

public sealed record OmniRigRadioSnapshot(
    OmniRigRigStatus Status,
    bool IsConnected,
    int MainFrequencyHz,
    int SubFrequencyHz,
    bool IsSplit,
    OmniRigRigParam Vfo,
    OmniRigRigParam Mode,
    bool IsTransmitting,
    string StatusText,
    string RigType,
    bool IsSplitKnown = true,
    OmniRigRigParam MainMode = OmniRigRigParam.Unknown,
    OmniRigRigParam SubMode = OmniRigRigParam.Unknown,
    bool IsTransmitStateKnown = false,
    long TransmitRevision = 0,
    long RoutingRevision = 0,
    RadioTransmitOrigin? ConfirmedTransmitOrigin = null,
    bool IsMainFrequencyKnown = true,
    bool IsSubFrequencyKnown = true);

public enum OmniRigCommandSource
{
    Rig1,
    Rig2
}

internal sealed class OmniRigClientSession
{
    private readonly Action<Guid>? _released;

    internal OmniRigClientSession(Action<Guid>? released = null)
    {
        Id = Guid.NewGuid();
        _released = released;
    }

    internal Guid Id { get; }
    internal int? Priority { get; set; }

    ~OmniRigClientSession()
    {
        try { _released?.Invoke(Id); }
        catch (Exception exception) { System.Diagnostics.Trace.TraceError($"OmniRig client-session cleanup failed: {exception}"); }
    }

    internal static string Describe(string source, OmniRigClientSession? session) =>
        Describe(source, session?.Id);
    internal static string Describe(string source, Guid? id) =>
        id is null ? source : $"{source}:{id:N}";
}
public interface IOmniRigRadioBridge
{
    OmniRigRadioSnapshot GetSnapshot();
    bool SetFrequency(OmniRigCommandSource source, int vfo, int frequencyHz,
        OmniRigRadioSnapshot? expected = null, bool requireSameRouting = false);
    bool SetSplit(OmniRigCommandSource source, bool enabled, OmniRigRadioSnapshot? expected = null);
    bool SetTransmitVfo(OmniRigCommandSource source, int vfo, OmniRigRadioSnapshot? expected = null);
    bool SetMode(OmniRigCommandSource source, int vfo, OmniRigRigParam mode, OmniRigRadioSnapshot? expected = null);
    bool SetTransmit(OmniRigCommandSource source, bool enabled);
    bool SendCustomCommand(OmniRigCommandSource source, object command, int replyLength, object replyEnd, out object reply);
    bool SetSimplexMode(OmniRigCommandSource source, OmniRigRadioSnapshot expected, int vfo, int frequencyHz);
    bool SetSplitMode(OmniRigCommandSource source, OmniRigRadioSnapshot expected,
        int rxVfo, int rxFrequencyHz, int txVfo, int txFrequencyHz);
}
