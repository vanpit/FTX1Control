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
    RadioVfoApiState? SubVfo = null);

internal sealed record RadioVfoApiState(
    int? FrequencyHz,
    char? ModeCode,
    bool? IsMemoryMode);

internal sealed record RadioEncoderFunction(
    string Id,
    string Name,
    string Category,
    bool Available,
    string? Parameter);

internal static class RadioEncoderFunctions
{
    internal static readonly IReadOnlyList<RadioEncoderFunction> All =
    [
        new("tx.power", "Transmit power", "Transmit", false, "txPowerWatts"),
        new("main.volume", "MAIN volume", "Audio", false, null),
        new("sub.volume", "SUB volume", "Audio", false, null),
        new("main.rfGain", "RF gain MAIN", "Receiver", false, null),
        new("sub.rfGain", "RF gain SUB", "Receiver", false, null),
        new("main.squelch", "Squelch MAIN", "Receiver", false, null),
        new("sub.squelch", "Squelch SUB", "Receiver", false, null),
        new("nb.level", "Noise blanker level", "Noise reduction", false, "noiseBlankerLevel"),
        new("dnr.level", "Digital noise reduction level", "Noise reduction", false, "digitalNoiseReductionLevel"),
        new("dLevel", "D-LEVEL", "Receiver", false, "dLevel")
    ];
}

internal sealed record RadioApiCommandOutcome(
    bool Success,
    int? TxPowerWatts = null,
    string? ErrorCode = null,
    string? ErrorMessage = null,
    bool? Split = null,
    bool? MainSubSwapped = null);

internal sealed record RadioApiCommandStart(
    bool Accepted,
    string? ErrorCode = null,
    string? ErrorMessage = null,
    Task<RadioApiCommandOutcome>? Completion = null);

internal interface IRadioApiController
{
    event Action<RadioApiState>? StateChanged;

    Task<RadioApiState> GetStateAsync();

    Task<RadioApiCommandStart> StartSetTxPowerAsync(int watts);

    Task<RadioApiCommandStart> StartSetSplitAsync(bool isSplit) =>
        Task.FromResult(new RadioApiCommandStart(false, "unsupported_command", "SPLIT control is not supported."));

    Task<RadioApiCommandStart> StartToggleSplitAsync() =>
        Task.FromResult(new RadioApiCommandStart(false, "unsupported_command", "SPLIT control is not supported."));

    Task<RadioApiCommandStart> StartSwapMainSubAsync() =>
        Task.FromResult(new RadioApiCommandStart(false, "unsupported_command", "MAIN/SUB swap is not supported."));

    Task<RadioApiCommandOutcome> ReadSplitAsync() =>
        Task.FromResult(new RadioApiCommandOutcome(false, ErrorCode: "unsupported_command", ErrorMessage: "SPLIT read is not supported."));

    Task<RadioApiCommandOutcome> SetEncoderOverrideAsync(string function) =>
        Task.FromResult(new RadioApiCommandOutcome(false, ErrorCode: "unsupported_command", ErrorMessage: "Encoder overrides are not supported."));

    Task<RadioApiCommandOutcome> ClearEncoderOverrideAsync() =>
        Task.FromResult(new RadioApiCommandOutcome(true));

    Task<IReadOnlyList<RadioEncoderFunction>> GetEncoderFunctionsAsync() =>
        Task.FromResult<IReadOnlyList<RadioEncoderFunction>>([]);
}
