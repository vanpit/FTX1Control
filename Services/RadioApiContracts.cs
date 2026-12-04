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
    RadioEncoderApiState? Encoder = null);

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
        new("main.rfGain", "RF GAIN MAIN", "Receiver", false, null),
        new("sub.rfGain", "RF GAIN SUB", "Receiver", false, null),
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
    string? ErrorMessage = null);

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

    Task<RadioApiCommandOutcome> SetEncoderOverrideAsync(string function) =>
        Task.FromResult(new RadioApiCommandOutcome(false, ErrorCode: "unsupported_command", ErrorMessage: "Encoder overrides are not supported."));

    Task<RadioApiCommandOutcome> ClearEncoderOverrideAsync() =>
        Task.FromResult(new RadioApiCommandOutcome(true));

    Task<IReadOnlyList<RadioEncoderFunction>> GetEncoderFunctionsAsync() =>
        Task.FromResult<IReadOnlyList<RadioEncoderFunction>>([]);
}
