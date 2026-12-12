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
    Func<OmniRigRadioSnapshot> getSnapshot) : IOmniRigRadioBridge
{
    public OmniRigRadioSnapshot GetSnapshot() => getSnapshot();

    public bool SetFrequency(OmniRigCommandSource source, int vfo, int frequencyHz)
    {
        if (!ValidFrequency(vfo, frequencyHz))
            return false;
        return Execute(source, () =>
        {
            if (!IsKnownReceiving())
                return false;
            cat.SetFrequencyNoReadback(vfo, frequencyHz);
            return true;
        }, "SetFrequency");
    }

    public bool SetSplit(OmniRigCommandSource source, bool enabled) =>
        Execute(source, () => IsKnownReceiving() && cat.SetSplitState(enabled) == enabled, "SetSplit");

    public bool SetTransmitVfo(OmniRigCommandSource source, int vfo)
    {
        if (vfo is not (0 or 1))
        {
            Trace.TraceWarning("OmniRig transmit VFO request has an invalid VFO.");
            return false;
        }

        return Execute(source, () => IsKnownReceiving() && cat.SetTransmitVfo(vfo) == vfo, "SetTransmitVfo");
    }

    public bool SetMode(OmniRigCommandSource source, int vfo, OmniRigRigParam mode)
    {
        var code = mode switch
        {
            OmniRigRigParam.CwUpper => '1',
            OmniRigRigParam.CwLower => '2',
            OmniRigRigParam.SsbUpper => '3',
            OmniRigRigParam.SsbLower => '4',
            OmniRigRigParam.DigitalUpper => '5',
            OmniRigRigParam.DigitalLower => '6',
            OmniRigRigParam.Am => '7',
            OmniRigRigParam.Fm => '9',
            _ => '\0'
        };
        if (vfo is not (0 or 1) || code == '\0')
        {
            Trace.TraceWarning("OmniRig mode request has an invalid VFO or unsupported mode.");
            return false;
        }

        return Execute(source, () =>
        {
            if (!IsKnownReceiving())
                return false;
            cat.SetModeNoReadback(vfo, code);
            return true;
        }, "SetMode");
    }

    public bool SetTransmit(OmniRigCommandSource source, bool enabled)
    {
        Trace.TraceWarning("OmniRig transmit control is not supported.");
        return false;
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
        return Execute(source, () =>
        {
            if (!HasSameSafeRouting(expected))
                return false;
            if (cat.SetSplitState(false))
                return false;
            if (!IsSafeToContinue(expected))
                return false;
            cat.SetFrequencyNoReadback(vfo, frequencyHz);
            return true;
        }, "SetSimplexMode");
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
        return Execute(source, () =>
        {
            if (!HasSameSafeRouting(expected))
                return false;
            cat.SetFrequencyNoReadback(rxVfo, rxFrequencyHz);
            if (!HasSameSafeRouting(expected))
                return false;
            cat.SetFrequencyNoReadback(txVfo, txFrequencyHz);
            if (!HasSameSafeRouting(expected))
                return false;
            return cat.SetSplitState(true);
        }, "SetSplitMode");
    }

    private bool HasSameSafeRouting(OmniRigRadioSnapshot expected)
    {
        var current = getSnapshot();
        if (!current.IsConnected || current.Status != OmniRigRigStatus.Online)
            Trace.TraceWarning("OmniRig sequence rejected: radio is not online.");
        else if (!current.IsTransmitStateKnown)
            Trace.TraceWarning("OmniRig sequence rejected: transmit state is unknown.");
        else if (current.IsTransmitting)
            Trace.TraceWarning("OmniRig sequence rejected: transmit is active.");
        else if (!expected.IsSplitKnown || !current.IsSplitKnown || current.IsSplit != expected.IsSplit
            || current.Vfo != expected.Vfo || current.Vfo is not (OmniRigRigParam.VfoA or OmniRigRigParam.VfoB))
            Trace.TraceWarning("OmniRig sequence rejected: receive routing is unknown or changed.");
        else
            return true;
        return false;
    }

    private bool IsKnownReceiving()
    {
        var current = getSnapshot();
        if (!current.IsConnected || current.Status != OmniRigRigStatus.Online)
            Trace.TraceWarning("OmniRig command rejected: radio is not online.");
        else if (!current.IsTransmitStateKnown)
            Trace.TraceWarning("OmniRig command rejected: transmit state is unknown.");
        else if (current.IsTransmitting)
            Trace.TraceWarning("OmniRig command rejected: transmit is active.");
        else
            return true;
        return false;
    }

    private bool IsSafeToContinue(OmniRigRadioSnapshot expected)
    {
        var current = getSnapshot();
        if (!current.IsConnected || current.Status != OmniRigRigStatus.Online)
            Trace.TraceWarning("OmniRig sequence stopped: radio is not online.");
        else if (!current.IsTransmitStateKnown)
            Trace.TraceWarning("OmniRig sequence stopped: transmit state is unknown.");
        else if (current.IsTransmitting)
            Trace.TraceWarning("OmniRig sequence stopped: transmit is active.");
        else if (TransmitVfo(current) is not int vfo || vfo != TransmitVfo(expected))
            Trace.TraceWarning("OmniRig sequence stopped: transmit routing is unknown or changed.");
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

    private bool Execute(OmniRigCommandSource source, Func<bool> action, string operation)
    {
        var rig = source switch
        {
            OmniRigCommandSource.Rig1 => "Rig1",
            OmniRigCommandSource.Rig2 => "Rig2",
            _ => throw new ArgumentOutOfRangeException(nameof(source))
        };
        try
        {
            var result = Task.Run(() => commands.RunAsync(() => Task.FromResult(cat.RunSynchronized(action)),
                CancellationToken.None, null, $"OmniRig.{rig}.{operation}")).GetAwaiter().GetResult();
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
