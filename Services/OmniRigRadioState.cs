using FTX1Control.Models;

namespace FTX1Control.Services;

internal sealed class OmniRigRadioState(RadioTuningState state, CatSerialConnection cat)
{
    internal OmniRigRadioSnapshot GetSnapshot()
    {
        var radio = state.Snapshot;
        var receiveVfo = radio.ConfirmedReceiveVfo;
        var activeVfo = receiveVfo switch
        {
            0 => OmniRigRigParam.VfoA,
            1 => OmniRigRigParam.VfoB,
            _ => OmniRigRigParam.Unknown
        };
        var mainMode = MapMode(radio.ConfirmedMainModeCode);
        var subMode = MapMode(radio.ConfirmedSubModeCode);
        var mode = receiveVfo switch
        {
            0 => mainMode,
            1 => subMode,
            _ => OmniRigRigParam.Unknown
        };
        var status = radio.IsConnected && cat.IsPortOpen
            ? OmniRigRigStatus.Online
            : OmniRigRigStatus.NotResponding;
        return new OmniRigRadioSnapshot(
            status,
            radio.IsConnected,
            radio.ConfirmedMainFrequencyHz ?? 0,
            radio.ConfirmedSubFrequencyHz ?? 0,
            radio.ConfirmedSplit ?? false,
            activeVfo,
            mode,
            radio.ConfirmedIsTransmitting ?? false,
            status == OmniRigRigStatus.Online ? "Online" : "Not responding",
            "Yaesu FTX-1",
            radio.ConfirmedSplit.HasValue,
            mainMode,
            subMode,
            radio.ConfirmedIsTransmitting.HasValue);
    }

    private static OmniRigRigParam MapMode(char? code) => code switch
    {
        '1' or 'A' => OmniRigRigParam.CwUpper,
        '2' or 'B' => OmniRigRigParam.CwLower,
        '3' or 'C' => OmniRigRigParam.SsbUpper,
        '4' or 'D' => OmniRigRigParam.SsbLower,
        '5' or 'E' => OmniRigRigParam.DigitalUpper,
        '6' or 'F' => OmniRigRigParam.DigitalLower,
        '7' => OmniRigRigParam.Am,
        '8' or '9' or 'H' or 'I' => OmniRigRigParam.Fm,
        _ => OmniRigRigParam.Unknown
    };
}
