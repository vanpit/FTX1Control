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

    public bool SetFrequency(int vfo, int frequencyHz)
    {
        if (vfo is not (0 or 1) || frequencyHz is < 0 or > 999_999_999)
        {
            Trace.TraceWarning("OmniRig frequency request has an invalid VFO or frequency.");
            return false;
        }

        return Execute(() =>
        {
            cat.SetFrequencyNoReadback(vfo, frequencyHz);
            return true;
        }, "SetFrequency");
    }

    public bool SetSplit(bool enabled) =>
        Execute(() => cat.SetSplitState(enabled) == enabled, "SetSplit");

    public bool SetTransmitVfo(int vfo)
    {
        if (vfo is not (0 or 1))
        {
            Trace.TraceWarning("OmniRig transmit VFO request has an invalid VFO.");
            return false;
        }

        return Execute(() => cat.SetTransmitVfo(vfo) == vfo, "SetTransmitVfo");
    }

    public bool SetMode(int vfo, OmniRigRigParam mode)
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

        return Execute(() =>
        {
            cat.SetModeNoReadback(vfo, code);
            return true;
        }, "SetMode");
    }

    public bool SetTransmit(bool enabled)
    {
        Trace.TraceWarning("OmniRig transmit control is not supported.");
        return false;
    }

    public bool SendCustomCommand(object command, int replyLength, object replyEnd, out object reply)
    {
        reply = new object();
        Trace.TraceWarning("OmniRig custom commands are not supported.");
        return false;
    }

    private bool Execute(Func<bool> action, string operation)
    {
        try
        {
            var result = Task.Run(() => commands.RunAsync(() => Task.FromResult(action()),
                CancellationToken.None, null, $"OmniRig.{operation}")).GetAwaiter().GetResult();
            if (!result)
                Trace.TraceWarning($"OmniRig {operation} was not confirmed by the radio.");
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
