using System;
using System.Collections.Generic;

namespace FTX1Control.Models;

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
    long RoutingRevision = 0);

public enum OmniRigCommandSource
{
    Rig1,
    Rig2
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

public sealed class OmniRigCommandArbiter
{
    private readonly object _sync = new();
    private readonly Dictionary<string, OmniRigCommandReservation> _reservations = new(StringComparer.OrdinalIgnoreCase);

    public bool ArbitrationEnabled { get; set; }
    public OmniRigServerMode Mode { get; set; } = OmniRigServerMode.Compatibility;

    public bool TryReserve(string source, OmniRigRigParam parameter, int priority)
    {
        lock (_sync)
        {
            if (!ArbitrationEnabled || Mode != OmniRigServerMode.Enhanced)
                return true;

            var key = parameter.ToString();
            if (_reservations.TryGetValue(key, out var reservation)
                && !reservation.Source.Equals(source, StringComparison.OrdinalIgnoreCase)
                && reservation.ExpiresUtc > DateTimeOffset.UtcNow
                && reservation.Priority > priority)
            {
                return false;
            }

            _reservations[key] = new(source, priority, DateTimeOffset.UtcNow.AddMilliseconds(750));
            return true;
        }
    }

    public void CleanupExpired()
    {
        lock (_sync)
        {
            var now = DateTimeOffset.UtcNow;
            foreach (var key in new List<string>(_reservations.Keys))
            {
                if (_reservations[key].ExpiresUtc <= now)
                    _reservations.Remove(key);
            }
        }
    }

    private readonly record struct OmniRigCommandReservation(
        string Source,
        int Priority,
        DateTimeOffset ExpiresUtc);
}
