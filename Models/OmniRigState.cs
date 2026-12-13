using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;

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

internal sealed record OmniRigCommandCaller(Guid Id, int Priority, CancellationToken Lifetime = default);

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
    private readonly Dictionary<RadioResource, FrequencyReservation> _frequencies = new();
    private bool _arbitrationEnabled;
    private int _rig1Priority = 30;
    private int _rig2Priority = 20;
    private Guid? _catTransmitOwner;
    private Action<string, string, string>? _reservationDiagnostic;

    internal readonly record struct FrequencyTarget(int Vfo, int FrequencyHz, char? Mode);
    internal enum ResourceKind { Frequency, Mode, Routing }
    internal readonly record struct RadioResource(ResourceKind Kind, int Vfo)
    {
        internal static RadioResource Routing => new(ResourceKind.Routing, 0);
    }
    internal readonly record struct ResourceTarget(RadioResource Resource, int? Value = null);

    internal sealed record FrequencyReservation(ResourceTarget[] Targets,
        string Operation, string Source, Guid? SessionId, int Priority, long SubmittedAt,
        CancellationToken CallerLifetime = default)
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

    internal void SetReservationDiagnostic(Action<string, string, string>? diagnostic)
    {
        lock (_sync) _reservationDiagnostic = diagnostic;
    }

    private void RecordReservation(string action, FrequencyReservation ticket, string reason) =>
        _reservationDiagnostic?.Invoke(action,
            OmniRigClientSession.Describe(ticket.Source, ticket.SessionId),
            $"{ticket.Operation}; priority={ticket.Priority}; {reason}");

    internal void SetSessionPriority(OmniRigClientSession session, int? priority)
    {
        ArgumentNullException.ThrowIfNull(session);
        lock (_sync)
        {
            if (session.Priority == priority) return;
            session.Priority = priority;
            ClearFrequencyReservationsLocked();
        }
    }

    internal bool TryReserveFrequency(int vfo, int frequencyHz, char? mode, string source,
        out FrequencyReservation? ticket, out string reason, bool includeRouting = false,
        OmniRigClientSession? session = null, OmniRigCommandCaller? caller = null) =>
        TryReserveFrequencies(new(vfo, frequencyHz, mode), null, "frequency", source, out ticket, out reason, includeRouting, session, caller);

    internal bool TryReserveFrequencies(FrequencyTarget first, FrequencyTarget? second, string operation,
        string source, out FrequencyReservation? ticket, out string reason, bool includeRouting = false,
        OmniRigClientSession? session = null, OmniRigCommandCaller? caller = null)
    {
        if (second is { } other && first.Vfo == other.Vfo)
            throw new ArgumentException("Frequency resources must be distinct.", nameof(second));
        var targets = new List<ResourceTarget>();
        void Add(FrequencyTarget target)
        {
            targets.Add(new(new(ResourceKind.Frequency, target.Vfo), target.FrequencyHz));
            if (target.Mode is char mode) targets.Add(new(new(ResourceKind.Mode, target.Vfo), mode));
        }
        Add(first);
        if (second is { } target) Add(target);
        if (includeRouting) targets.Add(new(RadioResource.Routing));
        return TryReserveResources(targets, operation, source, out ticket, out reason, session, caller);
    }

    internal bool TryReserveResources(IReadOnlyList<ResourceTarget> targets, string operation,
        string source, out FrequencyReservation? ticket, out string reason, OmniRigClientSession? session = null,
        OmniRigCommandCaller? caller = null)
    {
        lock (_sync)
        {
            if (_catTransmitOwner is not null)
            {
                ticket = null;
                reason = "CAT PTT owns the shared transmitter resource";
                return false;
            }
            if (!_arbitrationEnabled)
            {
                ticket = null;
                reason = "arbitration disabled";
                return false;
            }

            var priority = source switch
            {
                "Gui" => 50,
                "Encoder" => 40,
                "LocalApi" => 35,
                "Rig1" => _rig1Priority,
                "Rig2" => _rig2Priority,
                "SsbDetector" => 10,
                _ => throw new ArgumentOutOfRangeException(nameof(source))
            };
            if (session is not null)
            {
                if (source is not ("Rig1" or "Rig2"))
                    throw new ArgumentException("Only OmniRig rig sources can have a COM session.", nameof(source));
                priority = session.Priority ?? priority;
            }
            if (caller is not null)
            {
                if (source is not ("Rig1" or "Rig2") || caller.Id == Guid.Empty || caller.Priority is < 0 or > 100)
                    throw new ArgumentException("The OmniRig caller identity or priority is invalid.", nameof(caller));
                if (caller.Lifetime.IsCancellationRequested)
                {
                    ticket = null;
                    reason = "client process has exited";
                    return false;
                }
                priority = caller.Priority;
            }
            var ownerId = caller?.Id ?? session?.Id;
            if (targets.Count == 0 || targets.Select(target => target.Resource).Distinct().Count() != targets.Count)
                throw new ArgumentException("Resources must be nonempty and distinct.", nameof(targets));
            var replaced = new List<FrequencyReservation>();
            foreach (var requested in targets)
            {
                if (!_frequencies.TryGetValue(requested.Resource, out var current)) continue;
                if (current.Running)
                {
                    ticket = null;
                    reason = $"conflict with running {OmniRigClientSession.Describe(current.Source, current.SessionId)}";
                    return false;
                }
                if (current.CallerLifetime.IsCancellationRequested)
                {
                    RecordReservation("expired", current, "client lifetime ended");
                    RemoveFrequencyReservationLocked(current);
                    continue;
                }
                if (Stopwatch.GetElapsedTime(current.Completed ? current.CompletedAt : current.SubmittedAt)
                    > TimeSpan.FromMilliseconds(750))
                {
                    RecordReservation("expired", current, "reservation lease elapsed");
                    RemoveFrequencyReservationLocked(current);
                    continue;
                }
                var sameSource = current.SessionId == ownerId
                    && (caller is not null || current.Source == source);
                if (!sameSource && current.Priority > priority)
                {
                    ticket = null;
                    reason = $"conflict with {OmniRigClientSession.Describe(current.Source, current.SessionId)} priority {current.Priority}";
                    return false;
                }
                if (!current.Completed && sameSource && current.Operation == operation
                    && current.Targets.SequenceEqual(targets))
                {
                    ticket = null;
                    reason = "duplicate target";
                    return false;
                }
                if (!replaced.Exists(item => ReferenceEquals(item, current))) replaced.Add(current);
            }
            foreach (var current in replaced)
            {
                RecordReservation("preempted", current,
                    $"replaced by {OmniRigClientSession.Describe(source, ownerId)} priority={priority}");
                RemoveFrequencyReservationLocked(current);
            }
            ticket = new(targets.ToArray(), operation, source, ownerId, priority, Stopwatch.GetTimestamp(),
                caller?.Lifetime ?? default);
            foreach (var requested in targets) _frequencies[requested.Resource] = ticket;
            RecordReservation("granted", ticket, "resource reservation accepted");
            reason = "";
            return true;
        }
    }

    internal bool TryAcquireCatTransmit(Guid owner, string source, out string reason)
    {
        lock (_sync)
        {
            if (_catTransmitOwner == owner)
            {
                reason = "";
                return true;
            }
            if (_catTransmitOwner is not null)
            {
                reason = "shared CAT PTT is owned by another COM session";
                return false;
            }
            if (_arbitrationEnabled)
            {
                var running = _frequencies.Values.FirstOrDefault(ticket => ticket.Running);
                if (running is not null)
                {
                    reason = $"conflict with running {OmniRigClientSession.Describe(running.Source, running.SessionId)}";
                    return false;
                }
                ClearFrequencyReservationsLocked();
            }
            _catTransmitOwner = owner;
            reason = "";
            return true;
        }
    }

    internal void ReleaseCatTransmit(Guid? owner = null)
    {
        lock (_sync)
        {
            if (owner is null || _catTransmitOwner == owner)
                _catTransmitOwner = null;
        }
    }

    internal bool HasCatTransmitLease
    {
        get { lock (_sync) return _catTransmitOwner is not null; }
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
        if (!_arbitrationEnabled)
            reason = "arbitration disabled";
        else if (ticket.Running || ticket.Completed)
            reason = "ticket is not queued";
        else if (ticket.CallerLifetime.IsCancellationRequested)
        {
            RecordReservation("expired", ticket, "client lifetime ended");
            RemoveFrequencyReservationLocked(ticket);
            reason = "client process has exited";
        }
        else if (Stopwatch.GetElapsedTime(ticket.SubmittedAt) > TimeSpan.FromMilliseconds(750))
        {
            RecordReservation("expired", ticket, "reservation lease elapsed before execution");
            RemoveFrequencyReservationLocked(ticket);
            reason = "expired";
        }
        else
        {
            foreach (var target in ticket.Targets)
                if (!_frequencies.TryGetValue(target.Resource, out var current) || !ReferenceEquals(current, ticket))
                {
                    RemoveFrequencyReservationLocked(ticket);
                    reason = "preempted or superseded";
                    return false;
                }
            reason = "";
            return true;
        }
        return false;
    }

    internal void Complete(FrequencyReservation ticket, bool succeeded)
    {
        lock (_sync)
        {
            if (succeeded && ticket.RetainLease
                && _frequencies.TryGetValue(ticket.Targets[0].Resource, out var current) && ReferenceEquals(current, ticket))
            {
                ticket.Running = false;
                ticket.Completed = true;
                ticket.CompletedAt = Stopwatch.GetTimestamp();
            }
            else RemoveFrequencyReservationLocked(ticket);
        }
    }

    private void RemoveFrequencyReservationLocked(FrequencyReservation ticket)
    {
        foreach (var target in ticket.Targets)
            if (_frequencies.TryGetValue(target.Resource, out var current) && ReferenceEquals(current, ticket))
                _frequencies.Remove(target.Resource);
    }

    internal void ClearFrequencyReservations()
    {
        lock (_sync) ClearFrequencyReservationsLocked();
    }

    internal void ReleaseCallerReservations(Guid callerId)
    {
        lock (_sync)
        {
            foreach (var ticket in _frequencies.Values.Where(ticket => ticket.SessionId == callerId).Distinct().ToArray())
            {
                RecordReservation("released", ticket, "client process or policy lifetime ended");
                if (ticket.Running) ticket.RetainLease = false;
                else RemoveFrequencyReservationLocked(ticket);
            }
        }
    }

    internal (Guid Owner, string Resource, bool Running)[] GetCallerReservations()
    {
        lock (_sync)
        {
            var result = new List<(Guid, string, bool)>();
            foreach (var pair in _frequencies)
            {
                var ticket = pair.Value;
                if (ticket.SessionId is not Guid owner || ticket.CallerLifetime.IsCancellationRequested)
                    continue;
                if (!ticket.Running && Stopwatch.GetElapsedTime(ticket.Completed ? ticket.CompletedAt : ticket.SubmittedAt)
                    > TimeSpan.FromMilliseconds(750))
                    continue;
                result.Add((owner, pair.Key.Kind == ResourceKind.Routing
                    ? "Routing" : $"{pair.Key.Kind} VFO{pair.Key.Vfo}", ticket.Running));
            }
            if (_catTransmitOwner is Guid pttOwner)
                result.Add((pttOwner, "PTT", true));
            return result.ToArray();
        }
    }

    private void ClearFrequencyReservationsLocked()
    {
        foreach (var pair in new List<KeyValuePair<RadioResource, FrequencyReservation>>(_frequencies))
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

    public bool TryReserve(string source, OmniRigRigParam parameter, int priority)
    {
        lock (_sync)
        {
            if (!ArbitrationEnabled)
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
