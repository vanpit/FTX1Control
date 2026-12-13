using System;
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
    internal RadioCommandService(CatOperationScheduler scheduler) : this(scheduler, null, null, null) { }

    internal bool ArbitrationActive => arbiter is not null && arbiter.ArbitrationEnabled
        && arbiter.Mode == OmniRigServerMode.Enhanced && (serverEnabled?.Invoke() ?? true);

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
        OmniRigClientSession? session = null)
    {
        ticket = null;
        reason = "";
        if (HasCatPttLease)
        {
            reason = "CAT PTT owns the shared transmitter resource";
            diagnostics?.Record("arbitration.rejected", source: OmniRigClientSession.Describe(source, session),
                frame: $"VFO{vfo} {frequencyHz}", reason: reason);
            return false;
        }
        if (!ArbitrationActive)
        {
            if (IsBlockedSession(session, source, out reason)) return false;
            arbiter?.ClearFrequencyReservations();
            return true;
        }
        if (arbiter!.TryReserveFrequency(vfo, frequencyHz, mode, source, out ticket, out reason, includeRouting, session))
            return true;
        diagnostics?.Record("arbitration.rejected", source: OmniRigClientSession.Describe(source, session),
            frame: $"VFO{vfo} {frequencyHz}" + (includeRouting ? "; routing" : ""),
            reason: reason);
        return false;
    }

    internal bool TryReserveFrequencySequence(int vfo, int frequencyHz, int? secondVfo, int secondFrequencyHz,
        string operation, string source, out OmniRigCommandArbiter.FrequencyReservation? ticket,
        OmniRigClientSession? session = null)
    {
        ticket = null;
        if (HasCatPttLease)
        {
            diagnostics?.Record("arbitration.rejected", source: OmniRigClientSession.Describe(source, session),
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
                operation, source, out ticket, out var reason, includeRouting: true, session: session))
            return true;
        diagnostics?.Record("arbitration.rejected", source: OmniRigClientSession.Describe(source, session),
            frame: second is { } target
                ? $"VFO{vfo} {frequencyHz}; VFO{target.Vfo} {target.FrequencyHz}; routing"
                : $"VFO{vfo} {frequencyHz}; routing", reason: reason);
        return false;
    }

    internal bool TryReserveRouting(string source, string operation,
        out OmniRigCommandArbiter.FrequencyReservation? ticket, out string reason,
        OmniRigClientSession? session = null)
    {
        ticket = null;
        reason = "";
        if (HasCatPttLease)
        {
            reason = "CAT PTT owns the shared transmitter resource";
            diagnostics?.Record("arbitration.rejected", source: OmniRigClientSession.Describe(source, session),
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
                operation, source, out ticket, out reason, session))
            return true;
        diagnostics?.Record("arbitration.rejected", source: OmniRigClientSession.Describe(source, session),
            frame: "routing", reason: reason);
        return false;
    }

    internal bool TryReserveMode(int vfo, char mode, string source,
        out OmniRigCommandArbiter.FrequencyReservation? ticket, OmniRigClientSession? session = null) =>
        TryReserveResources(new[]
        {
            new OmniRigCommandArbiter.ResourceTarget(new(OmniRigCommandArbiter.ResourceKind.Mode, vfo), mode),
            new OmniRigCommandArbiter.ResourceTarget(OmniRigCommandArbiter.RadioResource.Routing)
        }, $"mode:{vfo}:{mode}", source, out ticket, out _, session);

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
        OmniRigClientSession? session = null)
    {
        ticket = null;
        reason = "";
        if (HasCatPttLease)
        {
            reason = "CAT PTT owns the shared transmitter resource";
            diagnostics?.Record("arbitration.rejected", source: OmniRigClientSession.Describe(source, session),
                frame: string.Join("; ", targets.Select(FormatTarget)), reason: reason);
            return false;
        }
        if (!ArbitrationActive)
        {
            if (IsBlockedSession(session, source, out reason)) return false;
            arbiter?.ClearFrequencyReservations();
            return true;
        }
        if (arbiter!.TryReserveResources(targets, operation, source, out ticket, out reason, session)) return true;
        diagnostics?.Record("arbitration.rejected", source: OmniRigClientSession.Describe(source, session),
            frame: string.Join("; ", targets.Select(FormatTarget)), reason: reason);
        return false;
    }

    private bool IsBlockedSession(OmniRigClientSession? session, string source, out string reason)
    {
        reason = "";
        if (session is null || arbiter is null || !arbiter.ArbitrationEnabled
            || arbiter.Mode != OmniRigServerMode.Enhanced) return false;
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

    internal void EndConnection() => Interlocked.Exchange(ref _connection, null)?.Dispose();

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
