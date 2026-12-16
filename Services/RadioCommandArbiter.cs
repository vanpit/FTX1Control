using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;

namespace FTX1Control.Services;

internal sealed record RadioCommandClient(
    string Protocol,
    Guid Id,
    string Name,
    int? Priority,
    CancellationToken Lifetime = default)
{
    internal string Describe() => $"{Protocol}:{Name} client={Id:N}";
}

public class RadioCommandArbiter
{
    private readonly object _sync = new();
    private readonly Dictionary<RadioResource, FrequencyReservation> _frequencies = new();
    private bool _arbitrationEnabled;
    private int _firstPriority = 30;
    private int _secondPriority = 20;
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
        string Operation, string Source, RadioCommandClient? Client, int Priority, long SubmittedAt)
    {
        internal bool Running { get; set; }
        internal bool Completed { get; set; }
        internal long CompletedAt { get; set; }
        internal bool RetainLease { get; set; } = true;
    }

    internal void SetDefaultPriorities(int firstPriority, int secondPriority)
    {
        lock (_sync)
        {
            if (_firstPriority == firstPriority && _secondPriority == secondPriority) return;
            _firstPriority = firstPriority;
            _secondPriority = secondPriority;
            ClearFrequencyReservationsLocked();
        }
    }

    internal void SetReservationDiagnostic(Action<string, string, string>? diagnostic)
    {
        lock (_sync) _reservationDiagnostic = diagnostic;
    }

    private void RecordReservation(string action, FrequencyReservation ticket, string reason) =>
        _reservationDiagnostic?.Invoke(action,
            ticket.Client?.Describe() ?? ticket.Source,
            $"{ticket.Operation}; priority={ticket.Priority}; {reason}");

    internal bool TryReserveFrequency(int vfo, int frequencyHz, char? mode, string source,
        out FrequencyReservation? ticket, out string reason, bool includeRouting = false,
        RadioCommandClient? client = null) =>
        TryReserveFrequencies(new(vfo, frequencyHz, mode), null, "frequency", source,
            out ticket, out reason, includeRouting, client);

    internal bool TryReserveFrequencies(FrequencyTarget first, FrequencyTarget? second, string operation,
        string source, out FrequencyReservation? ticket, out string reason, bool includeRouting = false,
        RadioCommandClient? client = null)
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
        return TryReserveResources(targets, operation, source, out ticket, out reason, client);
    }

    internal bool TryReserveResources(IReadOnlyList<ResourceTarget> targets, string operation,
        string source, out FrequencyReservation? ticket, out string reason,
        RadioCommandClient? client = null)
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
                "Rig1" => _firstPriority,
                "Rig2" => _secondPriority,
                "SsbDetector" => 10,
                _ => throw new ArgumentOutOfRangeException(nameof(source))
            };
            if (client is not null)
            {
                if (client.Id == Guid.Empty || client.Priority is < 0 or > 100)
                    throw new ArgumentException("The radio-command client identity or priority is invalid.", nameof(client));
                if (client.Lifetime.IsCancellationRequested)
                {
                    ticket = null;
                    reason = "client lifetime has ended";
                    return false;
                }
                priority = client.Priority ?? priority;
            }
            if (targets.Count == 0 || targets.Select(target => target.Resource).Distinct().Count() != targets.Count)
                throw new ArgumentException("Resources must be nonempty and distinct.", nameof(targets));

            var replaced = new List<FrequencyReservation>();
            foreach (var requested in targets)
            {
                if (!_frequencies.TryGetValue(requested.Resource, out var current)) continue;
                if (current.Running)
                {
                    ticket = null;
                    reason = $"conflict with running {DescribeSource(current)}";
                    return false;
                }
                if (current.Client?.Lifetime.IsCancellationRequested == true)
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
                var sameSource = current.Client?.Id == client?.Id
                    && (client is not null || current.Source == source);
                if (!sameSource && current.Priority > priority)
                {
                    ticket = null;
                    reason = $"conflict with {DescribeSource(current)} priority {current.Priority}";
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
                    $"replaced by {client?.Describe() ?? source} priority={priority}");
                RemoveFrequencyReservationLocked(current);
            }
            ticket = new(targets.ToArray(), operation, source, client, priority, Stopwatch.GetTimestamp());
            foreach (var requested in targets) _frequencies[requested.Resource] = ticket;
            RecordReservation("granted", ticket, "resource reservation accepted");
            reason = "";
            return true;
        }
    }

    private static string DescribeSource(FrequencyReservation reservation) =>
        reservation.Client?.Describe() ?? reservation.Source;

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
                reason = "shared CAT PTT is owned by another radio client";
                return false;
            }
            if (_arbitrationEnabled)
            {
                var running = _frequencies.Values.FirstOrDefault(ticket => ticket.Running);
                if (running is not null)
                {
                    reason = $"conflict with running {DescribeSource(running)}";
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
        lock (_sync) return IsQueuedLocked(ticket, out reason);
    }

    internal bool IsRunning(FrequencyReservation ticket)
    {
        lock (_sync)
            return _arbitrationEnabled && ticket.Running && !ticket.Completed
                && ticket.Client?.Lifetime.IsCancellationRequested != true
                && ticket.Targets.All(target => _frequencies.TryGetValue(target.Resource, out var current)
                    && ReferenceEquals(current, ticket));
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
        else if (ticket.Client?.Lifetime.IsCancellationRequested == true)
        {
            RecordReservation("expired", ticket, "client lifetime ended");
            RemoveFrequencyReservationLocked(ticket);
            reason = "client lifetime has ended";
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

    internal void ReleaseClientReservations(Guid clientId)
    {
        lock (_sync)
        {
            foreach (var ticket in _frequencies.Values
                .Where(ticket => ticket.Client?.Id == clientId).Distinct().ToArray())
            {
                RecordReservation("released", ticket, "client or policy lifetime ended");
                if (ticket.Running) ticket.RetainLease = false;
                else RemoveFrequencyReservationLocked(ticket);
            }
        }
    }

    internal (Guid Owner, string Protocol, string Client, string Resource, bool Running)[] GetClientReservations()
    {
        lock (_sync)
        {
            var result = new List<(Guid, string, string, string, bool)>();
            foreach (var pair in _frequencies)
            {
                var ticket = pair.Value;
                if (ticket.Client is not { } client || client.Lifetime.IsCancellationRequested)
                    continue;
                if (!ticket.Running && Stopwatch.GetElapsedTime(ticket.Completed ? ticket.CompletedAt : ticket.SubmittedAt)
                    > TimeSpan.FromMilliseconds(750))
                    continue;
                result.Add((client.Id, client.Protocol, client.Name,
                    pair.Key.Kind == ResourceKind.Routing
                        ? "Routing" : $"{pair.Key.Kind} VFO{pair.Key.Vfo}", ticket.Running));
            }
            if (_catTransmitOwner is Guid pttOwner)
                result.Add((pttOwner, "", "", "PTT", true));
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
            }
        }
    }
}
