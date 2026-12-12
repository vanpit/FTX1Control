using System;
using System.Collections.Generic;
using System.Diagnostics;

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
    private readonly Dictionary<int, FrequencyReservation> _frequencies = new();
    private bool _arbitrationEnabled;
    private OmniRigServerMode _mode = OmniRigServerMode.Compatibility;
    private int _rig1Priority = 30;
    private int _rig2Priority = 20;

    internal sealed record FrequencyReservation(int Vfo, int FrequencyHz, char? Mode, string Source,
        int Priority, long SubmittedAt)
    {
        internal bool Running { get; set; }
        internal bool Completed { get; set; }
        internal long CompletedAt { get; set; }
        internal bool RetainLease { get; set; } = true;
    }

    internal void SetRigPriorities(int rig1Priority, int rig2Priority)
    {
        lock (_sync)
        {
            if (_rig1Priority == rig1Priority && _rig2Priority == rig2Priority) return;
            _rig1Priority = rig1Priority;
            _rig2Priority = rig2Priority;
            ClearFrequencyReservationsLocked();
        }
    }

    internal bool TryReserveFrequency(int vfo, int frequencyHz, char? mode, string source,
        out FrequencyReservation? ticket, out string reason)
    {
        lock (_sync)
        {
            if (!_arbitrationEnabled || _mode != OmniRigServerMode.Enhanced)
            {
                ticket = null;
                reason = "arbitration disabled";
                return false;
            }
            var priority = source switch
            {
                "Gui" => 50,
                "Encoder" => 40,
                "Rig1" => _rig1Priority,
                "Rig2" => _rig2Priority,
                "SsbDetector" => 10,
                _ => throw new ArgumentOutOfRangeException(nameof(source))
            };
            if (_frequencies.TryGetValue(vfo, out var current))
            {
                if (current.Running)
                {
                    ticket = null;
                    reason = $"conflict with running {current.Source}";
                    return false;
                }
                if (Stopwatch.GetElapsedTime(current.Completed ? current.CompletedAt : current.SubmittedAt)
                    <= TimeSpan.FromMilliseconds(750))
                {
                    if (current.Source != source && current.Priority > priority)
                    {
                        ticket = null;
                        reason = $"conflict with {current.Source} priority {current.Priority}";
                        return false;
                    }
                    if (!current.Completed && current.Source == source
                        && current.FrequencyHz == frequencyHz && current.Mode == mode)
                    {
                        ticket = null;
                        reason = "duplicate target";
                        return false;
                    }
                }
            }
            ticket = new(vfo, frequencyHz, mode, source, priority, Stopwatch.GetTimestamp());
            _frequencies[vfo] = ticket;
            reason = "";
            return true;
        }
    }

    internal bool IsCurrent(FrequencyReservation ticket, out string reason)
    {
        lock (_sync)
        {
            return IsQueuedLocked(ticket, out reason);
        }
    }

    internal bool TryStart(FrequencyReservation ticket, out string reason)
    {
        lock (_sync)
        {
            if (!IsQueuedLocked(ticket, out reason)) return false;
            ticket.Running = true;
            return true;
        }
    }

    private bool IsQueuedLocked(FrequencyReservation ticket, out string reason)
    {
        if (!_arbitrationEnabled || _mode != OmniRigServerMode.Enhanced)
            reason = "arbitration disabled";
        else if (!_frequencies.TryGetValue(ticket.Vfo, out var current) || !ReferenceEquals(current, ticket))
            reason = "preempted or superseded";
        else if (ticket.Running || ticket.Completed)
            reason = "ticket is not queued";
        else if (Stopwatch.GetElapsedTime(ticket.SubmittedAt) > TimeSpan.FromMilliseconds(750))
            reason = "expired";
        else
        {
            reason = "";
            return true;
        }
        return false;
    }

    internal void Complete(FrequencyReservation ticket, bool succeeded)
    {
        lock (_sync)
            if (_frequencies.TryGetValue(ticket.Vfo, out var current) && ReferenceEquals(current, ticket))
            {
                if (succeeded && current.RetainLease)
                {
                    current.Running = false;
                    current.Completed = true;
                    current.CompletedAt = Stopwatch.GetTimestamp();
                }
                else _frequencies.Remove(ticket.Vfo);
            }
    }

    internal void ClearFrequencyReservations()
    {
        lock (_sync) ClearFrequencyReservationsLocked();
    }

    private void ClearFrequencyReservationsLocked()
    {
        foreach (var pair in new List<KeyValuePair<int, FrequencyReservation>>(_frequencies))
        {
            if (pair.Value.Running) pair.Value.RetainLease = false;
            else _frequencies.Remove(pair.Key);
        }
    }

    public bool ArbitrationEnabled
    {
        get { lock (_sync) return _arbitrationEnabled; }
        set
        {
            lock (_sync)
            {
                if (_arbitrationEnabled == value) return;
                _arbitrationEnabled = value;
                ClearFrequencyReservationsLocked();
                _reservations.Clear();
            }
        }
    }

    public OmniRigServerMode Mode
    {
        get { lock (_sync) return _mode; }
        set
        {
            lock (_sync)
            {
                if (_mode == value) return;
                _mode = value;
                ClearFrequencyReservationsLocked();
                _reservations.Clear();
            }
        }
    }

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
