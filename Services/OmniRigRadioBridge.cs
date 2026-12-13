using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using FTX1Control.Models;

namespace FTX1Control.Services;

internal sealed class OmniRigRadioBridge(
    RadioCommandService commands,
    CatSerialConnection cat,
    Func<OmniRigRadioSnapshot> getSnapshot,
    Func<CancellationTokenSource, long, bool>? isConfirmedReceiving = null,
    OmniRigClientSession? session = null,
    OmniRigCatPttController? ptt = null) : IOmniRigRadioBridge
{
    private static readonly TimeSpan MaximumQueueAge = TimeSpan.FromMilliseconds(750);

    public OmniRigRadioSnapshot GetSnapshot() => getSnapshot();

    public bool SetFrequency(OmniRigCommandSource source, int vfo, int frequencyHz,
        OmniRigRadioSnapshot? expected = null, bool requireSameRouting = false)
    {
        if (!ValidFrequency(vfo, frequencyHz))
            return false;
        if (!commands.TryReserveFrequency(vfo, frequencyHz, null, source.ToString(), out var ticket, out _,
                includeRouting: requireSameRouting, session: session))
            return false;
        var succeeded = false;
        try
        {
            succeeded = Execute(source, () =>
            {
                if (expected is not null && requireSameRouting ? !HasSameSafeRouting(expected) : !IsKnownReceiving(expected))
                    return false;
                cat.SetFrequencyNoReadback(vfo, frequencyHz);
                return true;
            }, "SetFrequency", ticket);
            return succeeded;
        }
        finally { commands.CompleteFrequency(ticket, succeeded); }
    }

    public bool SetSplit(OmniRigCommandSource source, bool enabled, OmniRigRadioSnapshot? expected = null) =>
        ExecuteRouting(source, $"split:{enabled}", () => IsKnownReceiving(expected) && IsSameRoutingVersion(expected)
            && cat.SetSplitState(enabled) == enabled, "SetSplit");

    public bool SetTransmitVfo(OmniRigCommandSource source, int vfo, OmniRigRadioSnapshot? expected = null)
    {
        if (vfo is not (0 or 1))
        {
            Trace.TraceWarning("OmniRig transmit VFO request has an invalid VFO.");
            return false;
        }

        return ExecuteRouting(source, $"transmit-vfo:{vfo}", () => (expected is null ? IsKnownReceiving(null) : HasSameSafeRouting(expected))
            && cat.SetTransmitVfo(vfo) == vfo, "SetTransmitVfo");
    }

    public bool SetMode(OmniRigCommandSource source, int vfo, OmniRigRigParam mode, OmniRigRadioSnapshot? expected = null)
    {
        var code = OmniRigModeMap.ToCat(mode);
        if (vfo is not (0 or 1) || code == '\0')
        {
            Trace.TraceWarning("OmniRig mode request has an invalid VFO or unsupported mode.");
            return false;
        }

        if (!commands.TryReserveMode(vfo, code, source.ToString(), out var ticket, session))
            return false;
        var succeeded = false;
        try
        {
            succeeded = Execute(source, () =>
            {
                if (expected is null ? !IsKnownReceiving(null) : !HasSameSafeRouting(expected))
                    return false;
                cat.SetModeNoReadback(vfo, code);
                return true;
            }, "SetMode", ticket);
            return succeeded;
        }
        finally { commands.CompleteFrequency(ticket, succeeded); }
    }

    public bool SetTransmit(OmniRigCommandSource source, bool enabled)
    {
        if (session is null || ptt is null)
        {
            Trace.TraceWarning("OmniRig CAT PTT is unavailable without an active server session.");
            return false;
        }
        return ptt.SetTransmit(session.Id, OmniRigClientSession.Describe(source.ToString(), session), enabled);
    }

    public bool SetSimplexMode(OmniRigCommandSource source, OmniRigRadioSnapshot expected, int vfo, int frequencyHz)
    {
        if (!ValidFrequency(vfo, frequencyHz))
            return false;
        if (TransmitVfo(expected) != vfo)
        {
            Trace.TraceWarning("OmniRig simplex request does not match the confirmed transmit VFO.");
            return false;
        }
        if (!commands.TryReserveFrequencySequence(vfo, frequencyHz, null, 0,
                "simplex", source.ToString(), out var ticket, session))
            return false;
        var connection = commands.Connection;
        var succeeded = false;
        try
        {
            succeeded = Execute(source, () =>
            {
                if (!HasSameSafeRouting(expected))
                    return false;
                if (cat.SetSplitState(false))
                    return false;
                if (!IsSameConnection(ticket, connection) || !IsSafeToContinue(expected))
                    return false;
                cat.SetFrequencyNoReadback(vfo, frequencyHz);
                return true;
            }, "SetSimplexMode", ticket);
            return succeeded;
        }
        finally { commands.CompleteFrequency(ticket, succeeded); }
    }

    public bool SetSplitMode(OmniRigCommandSource source, OmniRigRadioSnapshot expected,
        int rxVfo, int rxFrequencyHz, int txVfo, int txFrequencyHz)
    {
        if (!ValidFrequency(rxVfo, rxFrequencyHz) || !ValidFrequency(txVfo, txFrequencyHz)
            || rxVfo == txVfo || TransmitVfo(expected) != txVfo)
        {
            Trace.TraceWarning("OmniRig split request has invalid frequencies or VFOs.");
            return false;
        }
        if (!commands.TryReserveFrequencySequence(rxVfo, rxFrequencyHz, txVfo, txFrequencyHz,
                "split", source.ToString(), out var ticket, session))
            return false;
        var connection = commands.Connection;
        var succeeded = false;
        try
        {
            succeeded = Execute(source, () =>
            {
                if (!HasSameSafeRouting(expected))
                    return false;
                cat.SetFrequencyNoReadback(rxVfo, rxFrequencyHz);
                if (!IsSameConnection(ticket, connection) || !HasSameSafeRouting(expected))
                    return false;
                cat.SetFrequencyNoReadback(txVfo, txFrequencyHz);
                if (!IsSameConnection(ticket, connection) || !HasSameSafeRouting(expected))
                    return false;
                return cat.SetSplitState(true);
            }, "SetSplitMode", ticket);
            return succeeded;
        }
        finally { commands.CompleteFrequency(ticket, succeeded); }
    }

    private bool HasSameSafeRouting(OmniRigRadioSnapshot expected)
    {
        if (!IsKnownReceiving(expected)) return false;
        var current = getSnapshot();
        if (!expected.IsSplitKnown || !current.IsSplitKnown || current.IsSplit != expected.IsSplit
            || current.RoutingRevision != expected.RoutingRevision
            || current.Vfo != expected.Vfo || current.Vfo is not (OmniRigRigParam.VfoA or OmniRigRigParam.VfoB))
            Reject("OmniRig sequence rejected: receive routing is unknown or changed.");
        else
            return true;
        return false;
    }

    private bool IsKnownReceiving(OmniRigRadioSnapshot? expected)
    {
        var current = getSnapshot();
        if (!current.IsConnected || current.Status != OmniRigRigStatus.Online)
            Reject("OmniRig command rejected: radio is not online.");
        else if (!current.IsTransmitStateKnown)
            Reject("OmniRig command rejected: transmit state is unknown.");
        else if (current.IsTransmitting)
            Reject("OmniRig command rejected: transmit is active.");
        else if (ptt?.IsActive == true)
            Reject("OmniRig command rejected: CAT PTT holds the shared transmitter resource.");
        else if (expected is not null && (!expected.IsConnected || expected.Status != OmniRigRigStatus.Online
            || !expected.IsTransmitStateKnown || expected.IsTransmitting
            || expected.TransmitRevision != current.TransmitRevision))
            Reject("OmniRig command rejected: transmit state changed or was unsafe when requested.");
        else
            return true;
        return false;
    }

    private bool IsSameRoutingVersion(OmniRigRadioSnapshot? expected)
    {
        if (expected is null || getSnapshot().RoutingRevision == expected.RoutingRevision)
            return true;
        Reject("OmniRig command rejected: routing changed while waiting.");
        return false;
    }

    private bool IsSafeToContinue(OmniRigRadioSnapshot expected)
    {
        if (!IsKnownReceiving(expected)) return false;
        var current = getSnapshot();
        if (TransmitVfo(current) is not int vfo || vfo != TransmitVfo(expected))
            Reject("OmniRig sequence stopped: transmit routing is unknown or changed.");
        else
            return true;
        return false;
    }

    private static int? TransmitVfo(OmniRigRadioSnapshot snapshot)
    {
        var receiveVfo = snapshot.Vfo switch
        {
            OmniRigRigParam.VfoA => 0,
            OmniRigRigParam.VfoB => 1,
            _ => -1
        };
        return !snapshot.IsSplitKnown || receiveVfo < 0 ? null
            : snapshot.IsSplit ? 1 - receiveVfo : receiveVfo;
    }

    private void Reject(string reason)
    {
        Trace.TraceWarning(reason);
        cat.Diagnostics.Record("omnirig.rejected", reason: reason);
    }

    private static bool ValidFrequency(int vfo, int frequencyHz)
    {
        if (vfo is 0 or 1 && frequencyHz is >= 0 and <= 999_999_999)
            return true;
        Trace.TraceWarning("OmniRig frequency request has an invalid VFO or frequency.");
        return false;
    }

    public bool SendCustomCommand(OmniRigCommandSource source, object command, int replyLength, object replyEnd, out object reply)
    {
        reply = new object();
        Trace.TraceWarning("OmniRig custom commands are not supported.");
        return false;
    }

    private bool ExecuteRouting(OmniRigCommandSource source, string reservationOperation,
        Func<bool> action, string operation)
    {
        if (!commands.TryReserveRouting(source.ToString(), reservationOperation, out var ticket, out _, session))
            return false;
        var succeeded = false;
        try
        {
            succeeded = Execute(source, action, operation, ticket);
            return succeeded;
        }
        finally { commands.CompleteFrequency(ticket, succeeded); }
    }

    private bool IsSameConnection(OmniRigCommandArbiter.FrequencyReservation? ticket,
        CancellationTokenSource? connection) =>
        ticket is null || (connection is not null && !connection.IsCancellationRequested
            && ReferenceEquals(connection, commands.Connection));

    private bool Execute(OmniRigCommandSource source, Func<bool> action, string operation,
        OmniRigCommandArbiter.FrequencyReservation? ticket = null)
    {
        var rig = source switch
        {
            OmniRigCommandSource.Rig1 => "Rig1",
            OmniRigCommandSource.Rig2 => "Rig2",
            _ => throw new ArgumentOutOfRangeException(nameof(source))
        };
        var submittedAt = Stopwatch.GetTimestamp();
        var connection = commands.Connection;
        var expectedTransmit = ticket is null ? null : getSnapshot();
        bool IsFresh()
        {
            if (!commands.IsFrequencyCurrent(ticket)) return false;
            if (!IsSameConnection(ticket, connection))
            {
                Reject("OmniRig command rejected: connection changed.");
                return false;
            }
            if (ticket is not null && connection is not null && expectedTransmit is not null
                && isConfirmedReceiving is not null
                && !isConfirmedReceiving(connection, expectedTransmit.TransmitRevision))
            {
                Reject("OmniRig command rejected: receive state is not confirmed for this connection.");
                return false;
            }
            if (expectedTransmit is not null && !IsKnownReceiving(expectedTransmit)) return false;
            if (Stopwatch.GetElapsedTime(submittedAt) <= MaximumQueueAge) return true;
            Reject($"OmniRig {rig} {operation} expired before execution.");
            return false;
        }
        try
        {
            var result = Task.Run(() => commands.RunAsync(
                () => Task.FromResult(cat.RunSynchronized(() =>
                    IsFresh() && commands.TryStartFrequency(ticket) && action())),
                CancellationToken.None, IsFresh,
                $"OmniRig.{OmniRigClientSession.Describe(rig, session)}.{operation}")).GetAwaiter().GetResult();
            if (!result)
                Trace.TraceWarning($"OmniRig {operation} was rejected or not confirmed.");
            return result;
        }
        catch (Exception exception) when (exception is OperationCanceledException
            or IOException or TimeoutException or InvalidOperationException
            or UnauthorizedAccessException or InvalidDataException)
        {
            Trace.TraceError($"OmniRig {operation} failed: {exception}");
            return false;
        }
    }
}
