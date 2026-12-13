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
        var mainMode = OmniRigModeMap.FromCat(radio.ConfirmedMainModeCode);
        var subMode = OmniRigModeMap.FromCat(radio.ConfirmedSubModeCode);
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
            radio.ConfirmedIsTransmitting.HasValue,
            radio.TransmitRevision,
            radio.RoutingRevision,
            radio.ConfirmedTransmitOrigin,
            radio.ConfirmedMainFrequencyHz.HasValue,
            radio.ConfirmedSubFrequencyHz.HasValue);
    }

}
