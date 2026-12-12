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
    string RigType);

public interface IOmniRigRadioBridge
{
    OmniRigRadioSnapshot GetSnapshot();
    bool SetFrequency(int vfo, int frequencyHz);
    bool SetSplit(bool enabled);
    bool SetTransmitVfo(int vfo);
    bool SetMode(int vfo, OmniRigRigParam mode);
    bool SetTransmit(bool enabled);
    bool SendCustomCommand(object command, int replyLength, object replyEnd, out object reply);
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

public sealed class OmniRigStateCache
{
    private readonly object _sync = new();
    private OmniRigRadioSnapshot _snapshot = new(
        OmniRigRigStatus.NotConfigured,
        false,
        0,
        0,
        false,
        OmniRigRigParam.VfoA,
        OmniRigRigParam.Unknown,
        false,
        "Not configured",
        "FTX-1");

    public OmniRigRadioSnapshot Snapshot
    {
        get { lock (_sync) return _snapshot; }
    }

    public void Update(OmniRigRadioSnapshot snapshot)
    {
        lock (_sync) _snapshot = snapshot;
    }

    public bool TryGetValid(out OmniRigRadioSnapshot snapshot)
    {
        lock (_sync)
        {
            snapshot = _snapshot;
            return snapshot.IsConnected;
        }
    }
}
