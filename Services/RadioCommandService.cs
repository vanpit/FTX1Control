using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FTX1Control.Models;

namespace FTX1Control.Services;

internal sealed class RadioCommandService(CatOperationScheduler scheduler,
    OmniRigCommandArbiter? arbiter = null, Func<bool>? serverEnabled = null,
    CatDiagnosticsService? diagnostics = null)
{
    private CancellationTokenSource? _connection;
    private readonly object _catPttSync = new();
    private Guid? _catPttOwner;
    private readonly object _confirmationSync = new();
    private readonly Dictionary<(string Parameter, int Value), PendingWrite> _pendingWrites = new();
    private readonly Dictionary<string, WriteRequest> _latestWrites = new();
    private readonly HashSet<string> _uncertainFrequencies = new();
    private readonly Dictionary<string, int> _lastFrequencyWrites = new();
    private readonly Dictionary<int, HashSet<object>> _frequencyRequests = new();
    private static readonly TimeSpan ConfirmationTimeout = TimeSpan.FromSeconds(1);
    private sealed record PendingWrite(CancellationTokenSource Connection, long SentAt);
    internal sealed record WriteRequest(string Parameter, int Value);

    internal WriteRequest TrackWrite(string parameter, int value)
    {
        lock (_confirmationSync)
        {
            var request = new WriteRequest(parameter, value);
            _latestWrites[parameter] = request;
            return request;
        }
    }

    internal bool IsWriteSuperseded(WriteRequest request, string source)
    {
        lock (_confirmationSync)
        {
            if (_latestWrites.TryGetValue(request.Parameter, out var latest) && ReferenceEquals(latest, request))
                return false;
        }
        diagnostics?.Record("omnirig.superseded", source: source,
            frame: $"{request.Parameter}={request.Value}", reason: "A newer request replaced this queued write.");
        return true;
    }

    internal bool IsConfirmedWriteRedundant(string parameter, int value, int? confirmed, string source)
    {
        lock (_confirmationSync)
        {
            foreach (var entry in _pendingWrites.Where(entry => !ReferenceEquals(entry.Value.Connection, Connection)
                || Stopwatch.GetElapsedTime(entry.Value.SentAt) >= ConfirmationTimeout).ToArray())
            {
                _pendingWrites.Remove(entry.Key);
                diagnostics?.Record("omnirig.confirmation.expired", source: source,
                    frame: $"{entry.Key.Parameter}={entry.Key.Value}", reason: "A retry is permitted.");
            }
            var key = (parameter, value);
            var frequencyPending = parameter.StartsWith("frequency:", StringComparison.Ordinal)
                && (_pendingWrites.Keys.Any(entry => entry.Parameter == parameter)
                    || (int.TryParse(parameter.AsSpan("frequency:".Length), out var vfo)
                        && _frequencyRequests.TryGetValue(vfo, out var requests) && requests.Count != 0));
            var queuedFrequency = parameter.StartsWith("frequency:", StringComparison.Ordinal)
                && int.TryParse(parameter.AsSpan("frequency:".Length), out var pendingVfo)
                && _frequencyRequests.TryGetValue(pendingVfo, out var pendingRequests) && pendingRequests.Count != 0;
            // OmniRig clients may echo the last published value while a newer write awaits AI.
            if (confirmed == value && !queuedFrequency
                && (!_uncertainFrequencies.Contains(parameter) || frequencyPending))
            {
                _pendingWrites.Remove(key);
                diagnostics?.Record("omnirig.duplicate", source: source, frame: $"{parameter}={value}",
                    reason: "already confirmed");
                return true;
            }
            if (!_pendingWrites.ContainsKey(key) || frequencyPending && queuedFrequency)
                return false;
            diagnostics?.Record("omnirig.duplicate", source: source, frame: $"{parameter}={value}",
                reason: "awaiting CAT/AI confirmation");
            return true;
        }
    }

    internal bool IsFrequencyConfirmed(int vfo, int frequencyHz, int? confirmed, string source, object? request = null)
    {
        var parameter = $"frequency:{vfo}";
        lock (_confirmationSync)
        {
            if (_uncertainFrequencies.Contains(parameter)
                || _pendingWrites.Keys.Any(entry => entry.Parameter == parameter)
                || (_frequencyRequests.TryGetValue(vfo, out var requests)
                    && requests.Any(item => !ReferenceEquals(item, request))))
                return false;
            if (confirmed != frequencyHz) return false;
            diagnostics?.Record("frequency.duplicate", source: source, frame: $"{parameter}={frequencyHz}",
                reason: "Already confirmed by the current radio connection.");
            return true;
        }
    }

    internal void TrackFrequencyRequest(int vfo, object request)
    {
        lock (_confirmationSync)
        {
            if (!_frequencyRequests.TryGetValue(vfo, out var requests))
                _frequencyRequests[vfo] = requests = new HashSet<object>();
            requests.Add(request);
        }
    }

    internal void CompleteFrequencyRequest(int vfo, object request)
    {
        lock (_confirmationSync)
            if (_frequencyRequests.TryGetValue(vfo, out var requests))
            {
                requests.Remove(request);
                if (requests.Count == 0) _frequencyRequests.Remove(vfo);
            }
    }

    internal void NoteFrequencyWrite(int vfo, int frequencyHz)
    {
        var connection = Connection;
        if (connection is null) return;
        var parameter = $"frequency:{vfo}";
        lock (_confirmationSync)
        {
            _uncertainFrequencies.Add(parameter);
            _lastFrequencyWrites[parameter] = frequencyHz;
            _pendingWrites[(parameter, frequencyHz)] = new PendingWrite(connection, Stopwatch.GetTimestamp());
        }
    }

    internal void InvalidateFrequencies()
    {
        lock (_confirmationSync)
        {
            foreach (var key in _pendingWrites.Keys.Where(key => key.Parameter.StartsWith("frequency:", StringComparison.Ordinal)).ToArray())
                _pendingWrites.Remove(key);
            _lastFrequencyWrites.Clear();
            _uncertainFrequencies.Add("frequency:0");
            _uncertainFrequencies.Add("frequency:1");
        }
    }

    internal void NoteFrequencyWriteFailed(int vfo, int frequencyHz)
    {
        lock (_confirmationSync)
            _pendingWrites.Remove(($"frequency:{vfo}", frequencyHz));
    }

    internal bool WriteConfirmedParameter(string parameter, int value, int? confirmed,
        string source, Func<bool> write)
    {
        if (IsConfirmedWriteRedundant(parameter, value, confirmed, source)) return true;
        var pending = new PendingWrite(Connection
            ?? throw new InvalidOperationException("The radio is disconnected."), Stopwatch.GetTimestamp());
        var key = (parameter, value);
        lock (_confirmationSync) _pendingWrites[key] = pending;
        var sent = false;
        try { return sent = write(); }
        finally
        {
            if (!sent)
            {
                lock (_confirmationSync)
                    if (_pendingWrites.TryGetValue(key, out var current) && ReferenceEquals(current, pending))
                        _pendingWrites.Remove(key);
                diagnostics?.Record("omnirig.confirmation.failed", source: source,
                    frame: $"{parameter}={value}", reason: "Write failed; a retry is permitted.");
            }
        }
    }

    internal void ConfirmParameter(object connection, string parameter, int value)
    {
        lock (_confirmationSync)
        {
            if (!ReferenceEquals(connection, Connection)) return;
            if (_pendingWrites.TryGetValue((parameter, value), out var pending)
                && ReferenceEquals(pending.Connection, connection))
                _pendingWrites.Remove((parameter, value));
            if (parameter.StartsWith("frequency:", StringComparison.Ordinal)
                && (!_lastFrequencyWrites.TryGetValue(parameter, out var last) || last == value))
            {
                foreach (var key in _pendingWrites.Keys.Where(key => key.Parameter == parameter).ToArray())
                    _pendingWrites.Remove(key);
                _lastFrequencyWrites.Remove(parameter);
                _uncertainFrequencies.Remove(parameter);
            }
        }
    }
    internal RadioCommandService(CatOperationScheduler scheduler) : this(scheduler, null, null, null) { }

    internal bool ArbitrationActive => arbiter is not null && arbiter.ArbitrationEnabled
        && (serverEnabled?.Invoke() ?? true);

    internal bool TryAcquireCatPtt(Guid owner, string source, out string reason)
    {
        lock (_catPttSync)
        {
            if (_catPttOwner == owner)
            {
                reason = "";
                return true;
            }
            if (_catPttOwner is not null)
            {
                reason = "shared CAT PTT is owned by another COM session";
                return false;
            }
            if (ArbitrationActive && !arbiter!.TryAcquireCatTransmit(owner, source, out reason))
                return false;
            _catPttOwner = owner;
            reason = "";
            return true;
        }
    }

    internal bool HasCatPttOwner(Guid owner)
    {
        lock (_catPttSync) return _catPttOwner == owner;
    }

    internal bool HasCatPttLease
    {
        get { lock (_catPttSync) return _catPttOwner is not null; }
    }

    internal void ReleaseCatPtt(Guid? owner = null)
    {
        lock (_catPttSync)
        {
            if (owner is null || _catPttOwner == owner)
            {
                _catPttOwner = null;
                arbiter?.ReleaseCatTransmit(owner);
            }
        }
    }

    internal bool TryReserveFrequency(int vfo, int frequencyHz, char? mode, string source,
        out OmniRigCommandArbiter.FrequencyReservation? ticket, out string reason, bool includeRouting = false,
        OmniRigClientSession? session = null, OmniRigCommandCaller? caller = null)
    {
        ticket = null;
        reason = "";
        if (HasCatPttLease)
        {
            reason = "CAT PTT owns the shared transmitter resource";
            diagnostics?.Record("arbitration.rejected", source: OmniRigClientSession.Describe(source, caller?.Id ?? session?.Id),
                frame: $"VFO{vfo} {frequencyHz}", reason: reason);
            return false;
        }
        if (!ArbitrationActive)
        {
            if (IsBlockedSession(session, source, out reason)) return false;
            arbiter?.ClearFrequencyReservations();
            return true;
        }
        if (arbiter!.TryReserveFrequency(vfo, frequencyHz, mode, source, out ticket, out reason, includeRouting, session, caller))
            return true;
        diagnostics?.Record("arbitration.rejected", source: OmniRigClientSession.Describe(source, caller?.Id ?? session?.Id),
            frame: $"VFO{vfo} {frequencyHz}" + (includeRouting ? "; routing" : ""),
            reason: reason);
        return false;
    }

    internal bool TryReserveFrequencySequence(int vfo, int frequencyHz, int? secondVfo, int secondFrequencyHz,
        string operation, string source, out OmniRigCommandArbiter.FrequencyReservation? ticket,
        OmniRigClientSession? session = null, OmniRigCommandCaller? caller = null)
    {
        ticket = null;
        if (HasCatPttLease)
        {
            diagnostics?.Record("arbitration.rejected", source: OmniRigClientSession.Describe(source, caller?.Id ?? session?.Id),
                frame: "frequency sequence", reason: "CAT PTT owns the shared transmitter resource");
            return false;
        }
        if (!ArbitrationActive)
        {
            if (IsBlockedSession(session, source, out _)) return false;
            arbiter?.ClearFrequencyReservations();
            return true;
        }
        OmniRigCommandArbiter.FrequencyTarget? second = secondVfo is int other
            ? new(other, secondFrequencyHz, null) : null;
        if (arbiter!.TryReserveFrequencies(new(vfo, frequencyHz, null), second,
                operation, source, out ticket, out var reason, includeRouting: true, session: session, caller: caller))
            return true;
        diagnostics?.Record("arbitration.rejected", source: OmniRigClientSession.Describe(source, caller?.Id ?? session?.Id),
            frame: second is { } target
                ? $"VFO{vfo} {frequencyHz}; VFO{target.Vfo} {target.FrequencyHz}; routing"
                : $"VFO{vfo} {frequencyHz}; routing", reason: reason);
        return false;
    }

    internal bool TryReserveRouting(string source, string operation,
        out OmniRigCommandArbiter.FrequencyReservation? ticket, out string reason,
        OmniRigClientSession? session = null, OmniRigCommandCaller? caller = null)
    {
        ticket = null;
        reason = "";
        if (HasCatPttLease)
        {
            reason = "CAT PTT owns the shared transmitter resource";
            diagnostics?.Record("arbitration.rejected", source: OmniRigClientSession.Describe(source, caller?.Id ?? session?.Id),
                frame: "routing", reason: reason);
            return false;
        }
        if (!ArbitrationActive)
        {
            if (IsBlockedSession(session, source, out reason)) return false;
            arbiter?.ClearFrequencyReservations();
            return true;
        }
        if (arbiter!.TryReserveResources(
                new[] { new OmniRigCommandArbiter.ResourceTarget(OmniRigCommandArbiter.RadioResource.Routing) },
                operation, source, out ticket, out reason, session, caller))
            return true;
        diagnostics?.Record("arbitration.rejected", source: OmniRigClientSession.Describe(source, caller?.Id ?? session?.Id),
            frame: "routing", reason: reason);
        return false;
    }

    internal bool TryReserveMode(int vfo, char mode, string source,
        out OmniRigCommandArbiter.FrequencyReservation? ticket, OmniRigClientSession? session = null,
        OmniRigCommandCaller? caller = null) =>
        TryReserveResources(new[]
        {
            new OmniRigCommandArbiter.ResourceTarget(new(OmniRigCommandArbiter.ResourceKind.Mode, vfo), mode),
            new OmniRigCommandArbiter.ResourceTarget(OmniRigCommandArbiter.RadioResource.Routing)
        }, $"mode:{vfo}:{mode}", source, out ticket, out _, session, caller);

    internal bool TryReserveSwap(string source, out OmniRigCommandArbiter.FrequencyReservation? ticket, out string reason) =>
        TryReserveResources(new[]
        {
            new OmniRigCommandArbiter.ResourceTarget(new(OmniRigCommandArbiter.ResourceKind.Frequency, 0)),
            new OmniRigCommandArbiter.ResourceTarget(new(OmniRigCommandArbiter.ResourceKind.Frequency, 1)),
            new OmniRigCommandArbiter.ResourceTarget(new(OmniRigCommandArbiter.ResourceKind.Mode, 0)),
            new OmniRigCommandArbiter.ResourceTarget(new(OmniRigCommandArbiter.ResourceKind.Mode, 1)),
            new OmniRigCommandArbiter.ResourceTarget(OmniRigCommandArbiter.RadioResource.Routing)
        }, "swap-main-sub", source, out ticket, out reason);

    private bool TryReserveResources(OmniRigCommandArbiter.ResourceTarget[] targets, string operation, string source,
        out OmniRigCommandArbiter.FrequencyReservation? ticket, out string reason,
        OmniRigClientSession? session = null, OmniRigCommandCaller? caller = null)
    {
        ticket = null;
        reason = "";
        if (HasCatPttLease)
        {
            reason = "CAT PTT owns the shared transmitter resource";
            diagnostics?.Record("arbitration.rejected", source: OmniRigClientSession.Describe(source, caller?.Id ?? session?.Id),
                frame: string.Join("; ", targets.Select(FormatTarget)), reason: reason);
            return false;
        }
        if (!ArbitrationActive)
        {
            if (IsBlockedSession(session, source, out reason)) return false;
            arbiter?.ClearFrequencyReservations();
            return true;
        }
        if (arbiter!.TryReserveResources(targets, operation, source, out ticket, out reason, session, caller)) return true;
        diagnostics?.Record("arbitration.rejected", source: OmniRigClientSession.Describe(source, caller?.Id ?? session?.Id),
            frame: string.Join("; ", targets.Select(FormatTarget)), reason: reason);
        return false;
    }

    private bool IsBlockedSession(OmniRigClientSession? session, string source, out string reason)
    {
        reason = "";
        if (session is null || arbiter is null || !arbiter.ArbitrationEnabled || ArbitrationActive) return false;
        reason = "COM arbitration is unavailable";
        diagnostics?.Record("arbitration.rejected", source: OmniRigClientSession.Describe(source, session),
            reason: reason);
        return true;
    }

    internal bool IsFrequencyCurrent(OmniRigCommandArbiter.FrequencyReservation? ticket)
    {
        if (ticket is null) return true;
        var reason = "arbitration disabled";
        if (ArbitrationActive && arbiter!.IsCurrent(ticket, out reason)) return true;
        diagnostics?.Record("arbitration.rejected", source: OmniRigClientSession.Describe(ticket.Source, ticket.SessionId),
            frame: FrequencyFrame(ticket), reason: reason);
        return false;
    }

    internal bool TryStartFrequency(OmniRigCommandArbiter.FrequencyReservation? ticket)
    {
        if (ticket is null) return true;
        var reason = "arbitration disabled";
        if (ArbitrationActive && arbiter!.TryStart(ticket, out reason)) return true;
        diagnostics?.Record("arbitration.rejected", source: OmniRigClientSession.Describe(ticket.Source, ticket.SessionId),
            frame: FrequencyFrame(ticket), reason: reason);
        return false;
    }

    private static string FrequencyFrame(OmniRigCommandArbiter.FrequencyReservation ticket)
    {
        return string.Join("; ", ticket.Targets.Select(FormatTarget));
    }

    private static string FormatTarget(OmniRigCommandArbiter.ResourceTarget target) =>
        target.Resource.Kind == OmniRigCommandArbiter.ResourceKind.Routing
            ? "routing" : $"{target.Resource.Kind} VFO{target.Resource.Vfo} {target.Value}";

    internal void CompleteFrequency(OmniRigCommandArbiter.FrequencyReservation? ticket, bool succeeded)
    {
        if (ticket is not null) arbiter?.Complete(ticket, succeeded);
    }

    internal void InvalidateFrequencyReservations() => arbiter?.ClearFrequencyReservations();

    internal CancellationTokenSource? Connection
    {
        get => Volatile.Read(ref _connection);
        set => Volatile.Write(ref _connection, value);
    }

    internal CancellationTokenSource BeginConnection()
    {
        var connection = new CancellationTokenSource();
        if (Interlocked.CompareExchange(ref _connection, connection, null) is not null)
        {
            connection.Dispose();
            throw new InvalidOperationException("A radio command connection is already active.");
        }
        return connection;
    }

    internal void CancelConnection() => Connection?.Cancel();

    internal void EndConnection()
    {
        Interlocked.Exchange(ref _connection, null)?.Dispose();
        lock (_confirmationSync)
        {
            _pendingWrites.Clear();
            _latestWrites.Clear();
            _uncertainFrequencies.Clear();
            _lastFrequencyWrites.Clear();
            _frequencyRequests.Clear();
        }
    }

    internal Task<T> RunAsync<T>(Func<Task<T>> action, CancellationToken cancellationToken,
        Func<bool>? canExecute, string source, bool priority = false)
    {
        var connection = Connection
            ?? throw new InvalidOperationException("Connect to the radio before sending CAT commands.");
        return scheduler.RunAsync(action, connection, cancellationToken, canExecute, source, priority);
    }

    internal Task<bool> TryRunAsync(Action action, CancellationToken cancellationToken, string source)
    {
        var connection = Connection
            ?? throw new InvalidOperationException("Connect to the radio before sending CAT commands.");
        return scheduler.TryRunAsync(action, connection, cancellationToken, source);
    }
}
