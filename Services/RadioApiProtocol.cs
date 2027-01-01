using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Threading.Tasks;

namespace FTX1Control.Services;

internal sealed record RadioApiRequestResult(object? Response, string? RequestId = null, Task<RadioApiCommandOutcome>? Completion = null);

internal static class RadioApiProtocol
{
    public const string Version = "1.0";
    public const int MaximumMessageBytes = 16 * 1024;
    private const int MinimumPowerWatts = 5;
    private const int MaximumPowerWatts = 100;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    public static bool TryReadHello(string json, out string clientName, out string? errorCode, out string? errorMessage)
    {
        clientName = string.Empty;
        errorCode = null;
        errorMessage = null;
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !TryGetString(root, "type", out var type)
                || type != "hello")
            {
                errorCode = "invalid_message";
                errorMessage = "The first message must be a hello object.";
                return false;
            }

            if (!TryGetString(root, "protocolVersion", out var version) || version != Version)
            {
                errorCode = "unsupported_version";
                errorMessage = $"Protocol version {Version} is required.";
                return false;
            }

            if (!root.TryGetProperty("client", out var client)
                || client.ValueKind != JsonValueKind.Object
                || !TryGetString(client, "name", out clientName)
                || clientName.Length is < 1 or > 128)
            {
                errorCode = "invalid_request";
                errorMessage = "client.name must contain between 1 and 128 characters.";
                return false;
            }

            if (client.TryGetProperty("version", out var clientVersion)
                && (clientVersion.ValueKind != JsonValueKind.String
                    || clientVersion.GetString()!.Length > 64))
            {
                errorCode = "invalid_request";
                errorMessage = "client.version must be a string of at most 64 characters.";
                return false;
            }

            return true;
        }
        catch (JsonException)
        {
            errorCode = "invalid_message";
            errorMessage = "The message is not valid JSON.";
            return false;
        }
    }

    public static object CreateHelloAck(Guid sessionId) => new
    {
        type = "hello.ack",
        protocolVersion = Version,
        sessionId = sessionId.ToString()
    };

    public static object CreateState(RadioApiState state) => new
    {
        type = "state",
        protocolVersion = Version,
        data = state
    };

    public static object? CreateStateChanged(RadioApiState previous, RadioApiState current)
    {
        var changed = new Dictionary<string, object?>();
        if (previous.RadioConnected != current.RadioConnected)
        {
            changed.Add("radioConnected", current.RadioConnected);
        }

        if (previous.TxPowerWatts != current.TxPowerWatts)
        {
            changed.Add("txPowerWatts", current.TxPowerWatts);
        }

        if (previous.MaxTxPowerWatts != current.MaxTxPowerWatts)
        {
            changed.Add("maxTxPowerWatts", current.MaxTxPowerWatts);
        }

        if (previous.Encoder != current.Encoder)
        {
            changed.Add("encoder", current.Encoder);
        }

        if (previous.Split != current.Split)
        {
            changed.Add("split", current.Split);
        }

        if (previous.TransmitSide != current.TransmitSide)
        {
            changed.Add("transmitSide", current.TransmitSide);
        }

        if (previous.MainVfo != current.MainVfo)
        {
            changed.Add("mainVfo", current.MainVfo);
        }

        if (previous.SubVfo != current.SubVfo)
        {
            changed.Add("subVfo", current.SubVfo);
        }

        if (previous.MainVolumeLevel != current.MainVolumeLevel) changed.Add("mainVolumeLevel", current.MainVolumeLevel);
        if (previous.SubVolumeLevel != current.SubVolumeLevel) changed.Add("subVolumeLevel", current.SubVolumeLevel);
        if (previous.MainRfGainLevel != current.MainRfGainLevel) changed.Add("mainRfGainLevel", current.MainRfGainLevel);
        if (previous.SubRfGainLevel != current.SubRfGainLevel) changed.Add("subRfGainLevel", current.SubRfGainLevel);
        if (previous.MainSquelchLevel != current.MainSquelchLevel) changed.Add("mainSquelchLevel", current.MainSquelchLevel);
        if (previous.SubSquelchLevel != current.SubSquelchLevel) changed.Add("subSquelchLevel", current.SubSquelchLevel);
        if (previous.NoiseBlankerLevel != current.NoiseBlankerLevel) changed.Add("noiseBlankerLevel", current.NoiseBlankerLevel);
        if (previous.NoiseBlankerEnabled != current.NoiseBlankerEnabled) changed.Add("noiseBlankerEnabled", current.NoiseBlankerEnabled);
        if (previous.DigitalNoiseReductionLevel != current.DigitalNoiseReductionLevel) changed.Add("digitalNoiseReductionLevel", current.DigitalNoiseReductionLevel);
        if (previous.DigitalNoiseReductionEnabled != current.DigitalNoiseReductionEnabled) changed.Add("digitalNoiseReductionEnabled", current.DigitalNoiseReductionEnabled);
        if (previous.DLevel != current.DLevel) changed.Add("dLevel", current.DLevel);
        if (previous.ProcessorLevel != current.ProcessorLevel) changed.Add("processorLevel", current.ProcessorLevel);
        if (previous.MicrophoneGainLevel != current.MicrophoneGainLevel) changed.Add("microphoneGainLevel", current.MicrophoneGainLevel);
        if (previous.ProcessorEnabled != current.ProcessorEnabled) changed.Add("processorEnabled", current.ProcessorEnabled);
        if (previous.FilterWidthHz != current.FilterWidthHz) changed.Add("filterWidthHz", current.FilterWidthHz);
        if (previous.FilterShiftHz != current.FilterShiftHz) changed.Add("filterShiftHz", current.FilterShiftHz);
        if (previous.NotchPositionHz != current.NotchPositionHz) changed.Add("notchPositionHz", current.NotchPositionHz);
        if (previous.NotchEnabled != current.NotchEnabled) changed.Add("notchEnabled", current.NotchEnabled);
        if (previous.ContourPositionHz != current.ContourPositionHz) changed.Add("contourPositionHz", current.ContourPositionHz);
        if (previous.ContourEnabled != current.ContourEnabled) changed.Add("contourEnabled", current.ContourEnabled);
        if (previous.ContourLevelDb != current.ContourLevelDb) changed.Add("contourLevelDb", current.ContourLevelDb);
        if (previous.DnfEnabled != current.DnfEnabled) changed.Add("dnfEnabled", current.DnfEnabled);
        if (previous.AgcMode != current.AgcMode) changed.Add("agcMode", current.AgcMode);
        if (previous.ClarMode != current.ClarMode) changed.Add("clarMode", current.ClarMode);
        if (previous.ClarOffsetHz != current.ClarOffsetHz) changed.Add("clarOffsetHz", current.ClarOffsetHz);
        if (previous.AmcLevel != current.AmcLevel) changed.Add("amcLevel", current.AmcLevel);
        if (previous.MicrophoneEqualizerEnabled != current.MicrophoneEqualizerEnabled)
            changed.Add("microphoneEqualizerEnabled", current.MicrophoneEqualizerEnabled);
        if (previous.PinnedCallSign != current.PinnedCallSign) changed.Add("pinnedCallSign", current.PinnedCallSign);
        if (previous.PinnedFrequencyValue != current.PinnedFrequencyValue) changed.Add("pinnedFrequencyValue", current.PinnedFrequencyValue);
        if (previous.PinnedFrequencySelected != current.PinnedFrequencySelected) changed.Add("pinnedFrequencySelected", current.PinnedFrequencySelected);
        if (previous.PinnedFrequencyCount != current.PinnedFrequencyCount) changed.Add("pinnedFrequencyCount", current.PinnedFrequencyCount);
        if (previous.PinnedFrequencyRevision != current.PinnedFrequencyRevision) changed.Add("pinnedFrequencyRevision", current.PinnedFrequencyRevision);
        if (previous.ActivePresetId != current.ActivePresetId) changed.Add("activePresetId", current.ActivePresetId);
        if (previous.PresetApplying != current.PresetApplying) changed.Add("presetApplying", current.PresetApplying);

        return changed.Count == 0
            ? null
            : new { type = "state.changed", protocolVersion = Version, data = changed };
    }

    public static async Task<RadioApiRequestResult> HandleRequestAsync(
        string json,
        IRadioApiController controller,
        Func<string, bool> isRequestPending)
    {
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(json);
        }
        catch (JsonException)
        {
            return Error(null, "invalid_message", "The message is not valid JSON.");
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return Error(null, "invalid_message", "A message must be a JSON object.");
            }

            if (!TryGetString(root, "protocolVersion", out var version) || version != Version)
            {
                return Error(GetRequestId(root), "unsupported_version", $"Protocol version {Version} is required.");
            }

            if (!TryGetString(root, "type", out var type))
            {
                return Error(GetRequestId(root), "invalid_message", "type must be a string.");
            }

            if (type is not ("ping" or "get.state" or "get.split" or "get.encoderFunctions" or "get.encoderOverride" or "get.presets" or "command"))
            {
                return Error(GetRequestId(root), "unsupported_message", $"Message type '{type}' is not supported.");
            }

            if (!TryGetString(root, "requestId", out var requestId) || requestId.Length is < 1 or > 64)
            {
                return Error(null, "invalid_request", "requestId must contain between 1 and 64 characters.");
            }

            if (isRequestPending(requestId))
            {
                return Error(requestId, "invalid_request", "requestId is already in use.");
            }

            switch (type)
            {
                case "ping":
                    return new RadioApiRequestResult(new
                    {
                        type = "pong",
                        protocolVersion = Version,
                        requestId
                    }, requestId);
                case "get.state":
                {
                    var state = await controller.GetStateAsync();
                    return new RadioApiRequestResult(new
                    {
                        type = "response",
                        protocolVersion = Version,
                        requestId,
                        success = true,
                        data = state
                    }, requestId);
                }
                case "get.split":
                {
                    var outcome = await controller.ReadSplitAsync();
                    return outcome.Success && outcome.Split is bool split
                        ? new RadioApiRequestResult(new
                        {
                            type = "response",
                            protocolVersion = Version,
                            requestId,
                            success = true,
                            data = new { split }
                        }, requestId)
                        : Error(requestId, outcome.ErrorCode ?? "radio_communication_error",
                            outcome.ErrorMessage ?? "The radio did not report its SPLIT state.");
                }
                case "get.encoderFunctions":
                {
                    var functions = await controller.GetEncoderFunctionsAsync();
                    return new RadioApiRequestResult(new
                    {
                        type = "response",
                        protocolVersion = Version,
                        requestId,
                        success = true,
                        data = new { functions }
                    }, requestId);
                }
                case "get.encoderOverride":
                {
                    var state = await controller.GetStateAsync();
                    return new RadioApiRequestResult(new
                    {
                        type = "response",
                        protocolVersion = Version,
                        requestId,
                        success = true,
                        data = state.Encoder
                    }, requestId);
                }
                case "get.presets":
                {
                    try
                    {
                        var presets = await controller.GetPresetsAsync();
                        return new RadioApiRequestResult(new
                        {
                            type = "response",
                            protocolVersion = Version,
                            requestId,
                            success = true,
                            data = new { presets }
                        }, requestId);
                    }
                    catch (System.IO.IOException exception)
                    {
                        return Error(requestId, "preset_storage_error", exception.Message);
                    }
                }
                case "command":
                    return await HandleCommandAsync(root, requestId, controller);
                default:
                    throw new InvalidOperationException($"Unexpected protocol message type: {type}.");
            }
        }
    }

    public static string Serialize(object message) => JsonSerializer.Serialize(message, JsonOptions);

    public static object CreateResponse(string requestId, RadioApiCommandOutcome outcome)
    {
        if (outcome.Success)
        {
            var data = new Dictionary<string, object?>();
            if (outcome.TxPowerWatts is int watts)
            {
                data["txPowerWatts"] = watts;
            }
            if (outcome.Split is bool split)
            {
                data["split"] = split;
            }
            if (outcome.MainSubSwapped is bool swapped)
            {
                data["mainSubSwapped"] = swapped;
            }
            if (outcome.TransmitSide is string transmitSide)
            {
                data["transmitSide"] = transmitSide;
            }
            if (outcome.PresetId is Guid presetId)
            {
                data["presetId"] = presetId;
            }

            return new
            {
                type = "command.result",
                protocolVersion = Version,
                requestId,
                success = true,
                data = data.Count == 0 ? new Dictionary<string, object?> { ["txPowerWatts"] = outcome.TxPowerWatts } : data
            };
        }

        var response = new Dictionary<string, object?>
        {
            ["type"] = "command.result",
            ["protocolVersion"] = Version,
            ["requestId"] = requestId,
            ["success"] = false,
            ["error"] = new
            {
                code = outcome.ErrorCode ?? "radio_communication_error",
                message = outcome.ErrorMessage ?? "The radio did not confirm the requested power."
            }
        };
        if (outcome.TxPowerWatts is int actual)
        {
            response["data"] = new { txPowerWatts = actual };
        }
        else if (outcome.Split is bool split)
        {
            response["data"] = new { split };
        }

        return response;
    }

    public static object CreateResponse(string? requestId, string code, string message) => new
    {
        type = "response",
        protocolVersion = Version,
        requestId,
        success = false,
        error = new { code, message }
    };

    private static async Task<RadioApiRequestResult> HandleCommandAsync(
        JsonElement root,
        string requestId,
        IRadioApiController controller)
    {
        if (!TryGetString(root, "command", out var command))
        {
            return Error(requestId, "invalid_request", "command must be a string.");
        }

        if (command == "preset.apply")
        {
            if (!TryGetString(root, "value", out var valueId) || !Guid.TryParseExact(valueId, "D", out var presetId)
                || presetId == Guid.Empty)
                return Error(requestId, "invalid_value", "value must be a preset ID from get.presets.");

            return await StartCommandAsync(requestId, command, () => controller.StartApplyPresetAsync(presetId));
        }

        if (command == "encoder.override.set")
        {
            if (!TryGetString(root, "value", out var function) || function.Length is < 1 or > 64)
            {
                return Error(requestId, "invalid_value", "value must be a stable encoder function identifier.");
            }

            var outcome = await controller.SetEncoderOverrideAsync(function);
            if (!outcome.Success)
                return Error(requestId, outcome.ErrorCode ?? "radio_busy",
                    outcome.ErrorMessage ?? "The encoder function could not be activated.");

            var data = outcome.EncoderOverrideActive == false
                ? (object)new { status = "cleared" }
                : new { status = "active", function };
            return new RadioApiRequestResult(new
            {
                type = "response",
                protocolVersion = Version,
                requestId,
                success = true,
                data
            }, requestId);
        }

        if (command == "encoder.override.clear")
        {
            var outcome = await controller.ClearEncoderOverrideAsync();
            return outcome.Success
                ? new RadioApiRequestResult(new
                {
                    type = "response",
                    protocolVersion = Version,
                    requestId,
                    success = true,
                    data = new { status = "cleared" }
                }, requestId)
                : Error(requestId, outcome.ErrorCode ?? "radio_busy", outcome.ErrorMessage ?? "The encoder override could not be cleared.");
        }

        if (command == "split.set")
        {
            if (!root.TryGetProperty("value", out var splitValue)
                || splitValue.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            {
                return Error(requestId, "invalid_value", "value must be a boolean SPLIT state.");
            }

            return await StartCommandAsync(requestId, command,
                () => controller.StartSetSplitAsync(splitValue.GetBoolean()));
        }

        if (command == "split.toggle")
        {
            return await StartCommandAsync(requestId, command, controller.StartToggleSplitAsync);
        }

        if (command == "filter.notch.toggle")
        {
            return await StartCommandAsync(requestId, command, controller.StartToggleNotchAsync);
        }

        if (command == "filter.contour.toggle")
        {
            return await StartCommandAsync(requestId, command, controller.StartToggleContourAsync);
        }

        if (command is "filter.shift.reset" or "filter.width.reset" or "filter.notch.off" or "filter.contour.off")
        {
            return await StartCommandAsync(requestId, command, () => controller.StartResetFilterAsync(command));
        }

        if (command == "filter.dnf.toggle")
        {
            return await StartCommandAsync(requestId, command, controller.StartToggleDnfAsync);
        }

        if (command == "mic.eq.toggle")
        {
            return await StartCommandAsync(requestId, command, controller.StartToggleMicrophoneEqualizerAsync);
        }

        if (command == "vfo.swap")
        {
            return await StartCommandAsync(requestId, command, controller.StartSwapMainSubAsync);
        }

        if (command == "trx.side.toggle")
        {
            return await StartCommandAsync(requestId, command, controller.StartToggleTransmitSideAsync);
        }

        if (command == "antenna.tune")
        {
            return await StartCommandAsync(requestId, command, controller.StartAntennaTuningAsync);
        }

        if (command != "tx.power.set")
        {
            return Error(requestId, "unsupported_command", $"Command '{command}' is not supported.");
        }

        if (!root.TryGetProperty("value", out var value)
            || value.ValueKind != JsonValueKind.Number
            || !value.TryGetInt32(out var watts))
        {
            return Error(requestId, "invalid_value", "value must be an integer number of watts.");
        }

        if (watts is < MinimumPowerWatts or > MaximumPowerWatts)
        {
            return Error(requestId, "invalid_value",
                $"Transmit power must be between {MinimumPowerWatts.ToString(CultureInfo.InvariantCulture)} and {MaximumPowerWatts.ToString(CultureInfo.InvariantCulture)} W.");
        }

        Trace.TraceInformation($"Local radio API command received: {command} = {watts} W, request {requestId}.");
        var start = await controller.StartSetTxPowerAsync(watts);
        if (!start.Accepted)
        {
            return Error(requestId, start.ErrorCode ?? "radio_busy",
                start.ErrorMessage ?? "The application could not start the command.");
        }

        if (start.Completion is null)
        {
            return Error(requestId, "radio_busy", "The application did not start the command.");
        }

        return new RadioApiRequestResult(new
        {
            type = "response",
            protocolVersion = Version,
            requestId,
            success = true,
            data = new { status = "accepted" }
        }, requestId, start.Completion);
    }

    private static async Task<RadioApiRequestResult> StartCommandAsync(
        string requestId,
        string command,
        Func<Task<RadioApiCommandStart>> startCommand)
    {
        Trace.TraceInformation($"Local radio API command received: {command}, request {requestId}.");
        var start = await startCommand();
        if (!start.Accepted)
        {
            return Error(requestId, start.ErrorCode ?? "radio_busy",
                start.ErrorMessage ?? "The application could not start the command.");
        }

        if (start.Completion is null)
        {
            return Error(requestId, "radio_busy", "The application did not start the command.");
        }

        return new RadioApiRequestResult(new
        {
            type = "response",
            protocolVersion = Version,
            requestId,
            success = true,
            data = new { status = "accepted" }
        }, requestId, start.Completion);
    }

    private static RadioApiRequestResult Error(string? requestId, string code, string message) =>
        CreateErrorResult(requestId, code, message);

    private static RadioApiRequestResult CreateErrorResult(string? requestId, string code, string message)
    {
        Trace.TraceWarning($"Rejected local radio API request ({code}): {message}");
        return new RadioApiRequestResult(new
        {
            type = "response",
            protocolVersion = Version,
            requestId,
            success = false,
            error = new { code, message }
        }, requestId);
    }

    private static string? GetRequestId(JsonElement root) =>
        root.ValueKind == JsonValueKind.Object
        && root.TryGetProperty("requestId", out var value)
        && value.ValueKind == JsonValueKind.String
        && value.GetString() is { Length: >= 1 and <= 64 } requestId
            ? requestId
            : null;

    private static bool TryGetString(JsonElement element, string propertyName, out string value)
    {
        value = string.Empty;
        if (!element.TryGetProperty(propertyName, out var property)
            || property.ValueKind != JsonValueKind.String)
        {
            return false;
        }

        value = property.GetString() ?? string.Empty;
        return true;
    }
}
