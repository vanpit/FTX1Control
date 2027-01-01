using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace FTX1Control.Services;

internal sealed record RadioEncoderApiState(
    bool OverrideActive,
    string? OverrideFunction,
    int OverrideTimeoutSeconds);

internal sealed record RadioApiState(
    bool RadioConnected,
    int? TxPowerWatts,
    int? MaxTxPowerWatts,
    RadioEncoderApiState? Encoder = null,
    bool Split = false,
    RadioVfoApiState? MainVfo = null,
    RadioVfoApiState? SubVfo = null,
    double? MainVolumeLevel = null,
    double? SubVolumeLevel = null,
    int? MainRfGainLevel = null,
    int? SubRfGainLevel = null,
    int? MainSquelchLevel = null,
    int? SubSquelchLevel = null,
    int? NoiseBlankerLevel = null,
    bool? NoiseBlankerEnabled = null,
    int? DigitalNoiseReductionLevel = null,
    bool? DigitalNoiseReductionEnabled = null,
    decimal? DLevel = null,
    string? PinnedCallSign = null,
    bool PinnedFrequencySelected = false,
    int? PinnedFrequencyCount = null,
    long? PinnedFrequencyRevision = null,
    string? PinnedFrequencyValue = null,
    int? ProcessorLevel = null,
    bool? ProcessorEnabled = null,
    int? FilterWidthHz = null,
    int? FilterShiftHz = null,
    int? NotchPositionHz = null,
    bool? NotchEnabled = null,
    int? ContourPositionHz = null,
    bool? ContourEnabled = null,
    decimal? ContourLevelDb = null,
    string? TransmitSide = null,
    int? MicrophoneGainLevel = null,
    bool? DnfEnabled = null,
    string? AgcMode = null,
    int? AmcLevel = null,
    bool? MicrophoneEqualizerEnabled = null,
    string? ClarMode = null,
    int? ClarOffsetHz = null,
    Guid? ActivePresetId = null,
    bool PresetApplying = false);

internal sealed record RadioVfoApiState(
    int? FrequencyHz,
    char? ModeCode,
    bool? IsMemoryMode);

internal sealed record RadioPresetInfo(Guid Id, string Name);

internal sealed record RadioEncoderFunction(
    string Id,
    string Name,
    string Category,
    bool Available,
    string? Parameter,
    string ShortName,
    string? Unit = null,
    string? EnabledParameter = null,
    RadioValuePresentation? Presentation = null,
    string? SecondaryParameter = null);

internal sealed record RadioValuePresentation(
    int RawMinimum,
    int RawMaximum,
    string Format,
    string Unit,
    string Direction);

internal static class RadioEncoderFunctions
{
    private static readonly RadioValuePresentation ReceiverLevelPresentation = new(0, 255, "percent", "%", "ascending");

    internal static readonly IReadOnlyList<RadioEncoderFunction> All =
    [
        new("tx.power", "Transmit power", "Transmit", false, "txPowerWatts", "TX POWER", "W"),
        new("main.volume", "MAIN volume", "Audio", false, "mainVolumeLevel", "AF MAIN"),
        new("sub.volume", "SUB volume", "Audio", false, "subVolumeLevel", "AF SUB"),
        new("main.rfGain", "RF gain MAIN", "Receiver", false, "mainRfGainLevel", "RF MAIN", Presentation: ReceiverLevelPresentation),
        new("sub.rfGain", "RF gain SUB", "Receiver", false, "subRfGainLevel", "RF SUB", Presentation: ReceiverLevelPresentation),
        new("main.squelch", "Squelch MAIN", "Receiver", false, "mainSquelchLevel", "SQL MAIN", Presentation: ReceiverLevelPresentation),
        new("sub.squelch", "Squelch SUB", "Receiver", false, "subSquelchLevel", "SQL SUB", Presentation: ReceiverLevelPresentation),
        new("nb.level", "Noise blanker level", "Noise reduction", false, "noiseBlankerLevel", "NB", EnabledParameter: "noiseBlankerEnabled"),
        new("dnr.level", "Digital noise reduction level", "Noise reduction", false, "digitalNoiseReductionLevel", "DNR", EnabledParameter: "digitalNoiseReductionEnabled"),
        new("dLevel", "D-LEVEL", "Receiver", false, "dLevel", "D-LEVEL", "dB"),
        new("proc.level", "Speech Processor Level", "Encoder Override", false, "processorLevel", "PROC",
            EnabledParameter: "processorEnabled", Presentation: new(0, 100, "percent", "%", "ascending")),
        new("mic.gain", "MIC GAIN", "Encoder Override", false, "microphoneGainLevel", "MIC GAIN",
            Presentation: new(0, 100, "percent", "%", "ascending")),
        new("amc.level", "AMC LEVEL", "Encoder Override", false, "amcLevel", "AMC LEVEL"),
        new("agc.mode", "AGC", "Encoder Override", false, "agcMode", "AGC"),
        new("clar.mode", "CLAR MODE", "Encoder Override", false, "clarMode", "CLAR MODE"),
        new("clar.offset", "CLAR OFFSET", "Encoder Override", false, "clarOffsetHz", "CLAR OFFSET", "Hz"),
        new("filter.width", "Filter bandwidth", "Encoder Override", false, "filterWidthHz", "WIDTH", "Hz"),
        new("filter.shift", "Filter shift", "Encoder Override", false, "filterShiftHz", "SHIFT", "Hz"),
        new("filter.notch", "Manual NOTCH position", "Encoder Override", false, "notchPositionHz", "NOTCH", "Hz",
            EnabledParameter: "notchEnabled"),
        new("filter.contour", "CONTOUR position", "Encoder Override", false, "contourPositionHz", "CNTR", "Hz",
            EnabledParameter: "contourEnabled", SecondaryParameter: "contourLevelDb"),
        new("pinnedFrequency.select", "Pinned Frequency Selection", "Encoder Override", false, "pinnedFrequencyValue", "PINS")
    ];
}

internal sealed record RadioApiCommandOutcome(
    bool Success,
    int? TxPowerWatts = null,
    string? ErrorCode = null,
    string? ErrorMessage = null,
    bool? Split = null,
    bool? MainSubSwapped = null,
    string? TransmitSide = null,
    bool? EncoderOverrideActive = null,
    Guid? PresetId = null);

internal sealed record RadioApiCommandStart(
    bool Accepted,
    string? ErrorCode = null,
    string? ErrorMessage = null,
    Task<RadioApiCommandOutcome>? Completion = null);

internal interface IRadioApiController
{
    event Action<RadioApiState>? StateChanged;

    Task<RadioApiState> GetStateAsync();

    Task<IReadOnlyList<RadioPresetInfo>> GetPresetsAsync() =>
        Task.FromResult<IReadOnlyList<RadioPresetInfo>>([]);

    Task<RadioApiCommandStart> StartApplyPresetAsync(Guid id) =>
        Task.FromResult(new RadioApiCommandStart(false, "unsupported_command", "Presets are not supported."));

    Task<RadioApiCommandStart> StartSetTxPowerAsync(int watts);

    Task<RadioApiCommandStart> StartAntennaTuningAsync() =>
        Task.FromResult(new RadioApiCommandStart(false, "unsupported_command", "Antenna tuning is not supported."));

    Task<RadioApiCommandStart> StartSetSplitAsync(bool isSplit) =>
        Task.FromResult(new RadioApiCommandStart(false, "unsupported_command", "SPLIT control is not supported."));

    Task<RadioApiCommandStart> StartToggleSplitAsync() =>
        Task.FromResult(new RadioApiCommandStart(false, "unsupported_command", "SPLIT control is not supported."));

    Task<RadioApiCommandStart> StartToggleNotchAsync() =>
        Task.FromResult(new RadioApiCommandStart(false, "unsupported_command", "NOTCH control is not supported."));

    Task<RadioApiCommandStart> StartToggleContourAsync() =>
        Task.FromResult(new RadioApiCommandStart(false, "unsupported_command", "CONTOUR control is not supported."));

    Task<RadioApiCommandStart> StartResetFilterAsync(string function) =>
        Task.FromResult(new RadioApiCommandStart(false, "unsupported_command", "Filter reset is not supported."));

    Task<RadioApiCommandStart> StartToggleDnfAsync() =>
        Task.FromResult(new RadioApiCommandStart(false, "unsupported_command", "DNF control is not supported."));

    Task<RadioApiCommandStart> StartToggleMicrophoneEqualizerAsync() =>
        Task.FromResult(new RadioApiCommandStart(false, "unsupported_command", "MIC EQ control is not supported."));

    Task<RadioApiCommandStart> StartSwapMainSubAsync() =>
        Task.FromResult(new RadioApiCommandStart(false, "unsupported_command", "MAIN/SUB swap is not supported."));

    Task<RadioApiCommandStart> StartToggleTransmitSideAsync() =>
        Task.FromResult(new RadioApiCommandStart(false, "unsupported_command", "Transmit side control is not supported."));

    Task<RadioApiCommandOutcome> ReadSplitAsync() =>
        Task.FromResult(new RadioApiCommandOutcome(false, ErrorCode: "unsupported_command", ErrorMessage: "SPLIT read is not supported."));

    Task<RadioApiCommandOutcome> SetEncoderOverrideAsync(string function) =>
        Task.FromResult(new RadioApiCommandOutcome(false, ErrorCode: "unsupported_command", ErrorMessage: "Encoder overrides are not supported."));

    Task<RadioApiCommandOutcome> ClearEncoderOverrideAsync() =>
        Task.FromResult(new RadioApiCommandOutcome(true));

    Task<IReadOnlyList<RadioEncoderFunction>> GetEncoderFunctionsAsync() =>
        Task.FromResult<IReadOnlyList<RadioEncoderFunction>>([]);
}
