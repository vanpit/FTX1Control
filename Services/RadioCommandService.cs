using System;
using System.Threading;
using System.Threading.Tasks;
using FTX1Control.Models;

namespace FTX1Control.Services;

internal sealed class RadioCommandService(CatOperationScheduler scheduler,
    OmniRigCommandArbiter? arbiter = null, Func<bool>? serverEnabled = null,
    CatDiagnosticsService? diagnostics = null)
{
    private CancellationTokenSource? _connection;
    internal RadioCommandService(CatOperationScheduler scheduler) : this(scheduler, null, null, null) { }

    internal bool ArbitrationActive => arbiter is not null && arbiter.ArbitrationEnabled
        && arbiter.Mode == OmniRigServerMode.Enhanced && (serverEnabled?.Invoke() ?? true);

    internal bool TryReserveFrequency(int vfo, int frequencyHz, char? mode, string source,
        out OmniRigCommandArbiter.FrequencyReservation? ticket, out string reason, bool includeRouting = false)
    {
        ticket = null;
        reason = "";
        if (!ArbitrationActive)
        {
            arbiter?.ClearFrequencyReservations();
            return true;
        }
        if (arbiter!.TryReserveFrequency(vfo, frequencyHz, mode, source, out ticket, out reason, includeRouting))
            return true;
        diagnostics?.Record("arbitration.rejected", source: source,
            frame: $"VFO{vfo} {frequencyHz}" + (includeRouting ? "; routing" : ""),
            reason: reason);
        return false;
    }

    internal bool TryReserveFrequencySequence(int vfo, int frequencyHz, int? secondVfo, int secondFrequencyHz,
        string operation, string source, out OmniRigCommandArbiter.FrequencyReservation? ticket)
    {
        ticket = null;
        if (!ArbitrationActive)
        {
            arbiter?.ClearFrequencyReservations();
            return true;
        }
        OmniRigCommandArbiter.FrequencyTarget? second = secondVfo is int other
            ? new(other, secondFrequencyHz, null) : null;
        if (arbiter!.TryReserveFrequencies(new(vfo, frequencyHz, null), second,
                operation, source, out ticket, out var reason, includeRouting: true))
            return true;
        diagnostics?.Record("arbitration.rejected", source: source,
            frame: second is { } target
                ? $"VFO{vfo} {frequencyHz}; VFO{target.Vfo} {target.FrequencyHz}; routing"
                : $"VFO{vfo} {frequencyHz}; routing", reason: reason);
        return false;
    }

    internal bool TryReserveRouting(string source, string operation,
        out OmniRigCommandArbiter.FrequencyReservation? ticket, out string reason)
    {
        ticket = null;
        reason = "";
        if (!ArbitrationActive)
        {
            arbiter?.ClearFrequencyReservations();
            return true;
        }
        if (arbiter!.TryReserveFrequencies(new(OmniRigCommandArbiter.RoutingResource, 0, null), null,
                operation, source, out ticket, out reason))
            return true;
        diagnostics?.Record("arbitration.rejected", source: source, frame: "routing", reason: reason);
        return false;
    }

    internal bool IsFrequencyCurrent(OmniRigCommandArbiter.FrequencyReservation? ticket)
    {
        if (ticket is null) return true;
        var reason = "arbitration disabled";
        if (ArbitrationActive && arbiter!.IsCurrent(ticket, out reason)) return true;
        diagnostics?.Record("arbitration.rejected", source: ticket.Source,
            frame: FrequencyFrame(ticket), reason: reason);
        return false;
    }

    internal bool TryStartFrequency(OmniRigCommandArbiter.FrequencyReservation? ticket)
    {
        if (ticket is null) return true;
        var reason = "arbitration disabled";
        if (ArbitrationActive && arbiter!.TryStart(ticket, out reason)) return true;
        diagnostics?.Record("arbitration.rejected", source: ticket.Source,
            frame: FrequencyFrame(ticket), reason: reason);
        return false;
    }

    private static string FrequencyFrame(OmniRigCommandArbiter.FrequencyReservation ticket)
    {
        if (ticket.Vfo == OmniRigCommandArbiter.RoutingResource) return "routing";
        var result = $"VFO{ticket.Vfo} {ticket.FrequencyHz}";
        if (ticket.Second is { } second) result += $"; VFO{second.Vfo} {second.FrequencyHz}";
        if (ticket.IncludesRouting) result += "; routing";
        return result;
    }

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
        Func<bool>? canExecute, string source)
    {
        var connection = Connection
            ?? throw new InvalidOperationException("Connect to the radio before sending CAT commands.");
        return scheduler.RunAsync(action, connection, cancellationToken, canExecute, source);
    }

    internal Task<bool> TryRunAsync(Action action, CancellationToken cancellationToken, string source)
    {
        var connection = Connection
            ?? throw new InvalidOperationException("Connect to the radio before sending CAT commands.");
        return scheduler.TryRunAsync(action, connection, cancellationToken, source);
    }
}
