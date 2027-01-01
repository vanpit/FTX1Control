using System;
using System.Linq;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using FTX1Control.Services;

internal static class Program
{
    private static readonly int[] PowerValues = { 5, 10, 15, 17, 20, 25, 30, 40, 100 };

    private static async Task<int> Main()
    {
        await VerifyOccupiedPort();
        await LocalApiRetryChecks.RunAsync(port =>
            new LocalWebSocketServer(new FakeRadioController(new RadioApiState(false, null, null)), port));
        await VerifyTransmitSideProtocol();
        await VerifyFilterResetProtocol();

        var controller = new FakeRadioController(new RadioApiState(
            true,
            20,
            100,
            Split: false,
            MainVfo: new RadioVfoApiState(7_100_000, 'C', false),
            SubVfo: new RadioVfoApiState(145_500_000, '2', false),
            MainVolumeLevel: 0, SubVolumeLevel: 125,
            NoiseBlankerLevel: 0, NoiseBlankerEnabled: false,
            DigitalNoiseReductionLevel: 4, DigitalNoiseReductionEnabled: true, DLevel: -2.5m,
            PinnedCallSign: "SP1XYZ", PinnedFrequencySelected: true, PinnedFrequencyCount: 2,
            PinnedFrequencyRevision: 2, PinnedFrequencyValue: "SP1XYZ", MicrophoneGainLevel: 42));
        var port = GetAvailablePort();
        var server = new LocalWebSocketServer(controller, port);
        server.Start();

        using var first = await ConnectAsync(port, "test-client");
        await VerifyInitialState(first, 20);
        await VerifyCommandsAndStateChanges(first);
        await VerifySplitAndSwapCommands(first, controller);
        await VerifyAntennaTuneCommand(first, controller);
        await VerifyFilterToggleCommands(first, controller);
        await VerifyPresets(first, controller);
        await VerifyEncoderOverrideCommands(first, controller);
        await VerifyRadioPowerLimit(first, controller);

        using var second = await ConnectAsync(port, "second-client");
        await VerifyInitialState(second, 25);
        await VerifyMultipleClients(first, second, controller);
        await VerifyVfoSwapBroadcastToMultipleClients(first, second);
        await VerifySplitBroadcastToMultipleClients(first, second);
        await VerifyUnsolicitedSplitBroadcast(first, second, controller);
        await VerifyEncoderValues(first, second, controller);
        await VerifyPinnedValues(first, second, controller);
        await VerifyDisconnectedRadio(first, controller);

        await second.CloseAsync(WebSocketCloseStatus.NormalClosure, "test complete", CancellationToken.None);
        using var reconnected = await ConnectAsync(port, "reconnected-client");
        var reconnectedState = await ReceiveAsync(reconnected);
        Assert(GetString(reconnectedState.RootElement, "type") == "hello.ack", "Reconnect handshake acknowledgement was missing.");
        using (reconnectedState)
        {
            var state = await ReceiveAsync(reconnected);
            using (state)
            {
                Assert(GetString(state.RootElement, "type") == "state", "Reconnect did not receive a full state.");
                Assert(GetInt(state.RootElement.GetProperty("data"), "txPowerWatts") == 30,
                    "Reconnect did not receive the current confirmed power.");
                var data = state.RootElement.GetProperty("data");
                Assert(GetInt(data, "noiseBlankerLevel") == 7
                    && data.GetProperty("noiseBlankerEnabled").GetBoolean()
                    && GetInt(data, "digitalNoiseReductionLevel") == 0
                    && !data.GetProperty("digitalNoiseReductionEnabled").GetBoolean()
                    && data.GetProperty("dLevel").GetDecimal() == 0m
                    && GetInt(data, "mainRfGainLevel") == 0 && GetInt(data, "subRfGainLevel") == 132
                    && GetInt(data, "mainSquelchLevel") == 255 && GetInt(data, "subSquelchLevel") == 0
                    && GetInt(data, "processorLevel") == 53 && data.GetProperty("processorEnabled").GetBoolean(),
                    "Reconnect did not receive current encoder values.");
                Assert(GetString(data, "pinnedCallSign") == "K1ABC"
                    && GetString(data, "pinnedFrequencyValue") == "K1ABC"
                    && data.GetProperty("pinnedFrequencySelected").GetBoolean()
                    && GetInt(data, "pinnedFrequencyCount") == 3, "Reconnect lost the current pin.");
            }
        }

        var firstClosed = ObserveServerCloseAsync(first);
        var reconnectedClosed = ObserveServerCloseAsync(reconnected);
        await server.StopAsync();
        await Task.WhenAll(firstClosed, reconnectedClosed);
        Assert(server.ClientCount == 0, "Server shutdown left connected clients.");
        Assert(first.State == WebSocketState.Closed && reconnected.State == WebSocketState.Closed,
            "Server shutdown did not complete the WebSocket close handshake.");

        Console.WriteLine("Local API checks passed.");
        return 0;
    }

    private static async Task VerifyTransmitSideProtocol()
    {
        var controller = new FakeRadioController(new RadioApiState(true, null, null, TransmitSide: "MAIN"));
        var previous = await controller.GetStateAsync();
        var result = await RadioApiProtocol.HandleRequestAsync(
            "{\"type\":\"command\",\"protocolVersion\":\"1.0\",\"requestId\":\"trx\",\"command\":\"trx.side.toggle\"}",
            controller, _ => false);
        Assert(result.Completion is not null, "Transmit side command was not dispatched.");
        var outcome = await result.Completion!;
        using var response = JsonDocument.Parse(RadioApiProtocol.Serialize(RadioApiProtocol.CreateResponse("trx", outcome)));
        Assert(response.RootElement.GetProperty("success").GetBoolean()
            && GetString(response.RootElement.GetProperty("data"), "transmitSide") == "SUB",
            "Transmit side command result did not include confirmed side.");
        using var change = JsonDocument.Parse(RadioApiProtocol.Serialize(
            RadioApiProtocol.CreateStateChanged(previous, await controller.GetStateAsync())!));
        Assert(GetString(change.RootElement.GetProperty("data"), "transmitSide") == "SUB",
            "Transmit side was not included in state changes.");
        using var clarChange = JsonDocument.Parse(RadioApiProtocol.Serialize(
            RadioApiProtocol.CreateStateChanged(previous, previous with { ClarMode = "RX/TX", ClarOffsetHz = -150 })!));
        Assert(GetString(clarChange.RootElement.GetProperty("data"), "clarMode") == "RX/TX"
            && clarChange.RootElement.GetProperty("data").GetProperty("clarOffsetHz").GetInt32() == -150,
            "CLAR changes were not included in state.changed.");
    }

    private static async Task VerifyFilterResetProtocol()
    {
        var controller = new FakeRadioController(new RadioApiState(true, null, null,
            FilterShiftHz: 200, FilterWidthHz: 1200, NotchEnabled: true, ContourEnabled: true));
        foreach (var command in new[] { "filter.shift.reset", "filter.width.reset", "filter.notch.off", "filter.contour.off" })
        {
            for (var attempt = 0; attempt < 2; attempt++)
            {
                var result = await RadioApiProtocol.HandleRequestAsync(
                    $"{{\"type\":\"command\",\"protocolVersion\":\"1.0\",\"requestId\":\"reset\",\"command\":\"{command}\"}}",
                    controller, _ => false);
                Assert(result.Completion is not null && (await result.Completion).Success,
                    $"{command} did not complete successfully.");
            }
        }
        Assert(controller.FilterResetCommands.SequenceEqual(new[]
        {
            "filter.shift.reset", "filter.shift.reset", "filter.width.reset", "filter.width.reset",
            "filter.notch.off", "filter.notch.off", "filter.contour.off", "filter.contour.off"
        }), "Filter reset commands were not dispatched independently.");
        Assert(controller.State.FilterShiftHz == 0 && controller.State.FilterWidthHz == 3000
            && controller.State.NotchEnabled == false && controller.State.ContourEnabled == false,
            "Repeated filter resets did not retain the requested state.");
    }

    private static async Task VerifyPresets(ClientWebSocket client, FakeRadioController controller)
    {
        await SendAsync(client, """{"type":"get.presets","protocolVersion":"1.0","requestId":"presets"}""");
        using var list = await ReceiveAsync(client);
        var preset = list.RootElement.GetProperty("data").GetProperty("presets")[0];
        var id = preset.GetProperty("id").GetGuid();
        Assert(id == controller.PresetId && GetString(preset, "name") == "SSB evening",
            "Preset list did not preserve its name and ID.");

        await SendAsync(client, """{"type":"command","protocolVersion":"1.0","requestId":"apply","command":"preset.apply","value":"SSB evening"}""");
        using var malformed = await ReceiveAsync(client);
        Assert(GetString(malformed.RootElement.GetProperty("error"), "code") == "invalid_value",
            "Preset names should not be accepted as IDs.");

        await SendAsync(client, $$"""{"type":"command","protocolVersion":"1.0","requestId":"apply","command":"preset.apply","value":"{{Guid.NewGuid()}}"}""");
        using var missing = await ReceiveAsync(client);
        Assert(GetString(missing.RootElement.GetProperty("error"), "code") == "preset_not_found",
            "A missing preset should be rejected.");

        await SendAsync(client, $$"""{"type":"command","protocolVersion":"1.0","requestId":"apply","command":"preset.apply","value":"{{id}}"}""");
        using var accepted = await ReceiveAsync(client);
        Assert(GetString(accepted.RootElement.GetProperty("data"), "status") == "accepted", "Preset was not accepted.");
        using var confirmed = await ReceiveAsync(client);
        Assert(GetString(confirmed.RootElement, "type") == "command.result"
            && confirmed.RootElement.GetProperty("data").GetProperty("presetId").GetGuid() == id,
            "The confirmed command result must identify the applied preset.");
    }

    private static async Task VerifyOccupiedPort()
    {
        var blocker = new TcpListener(IPAddress.Loopback, 0);
        blocker.Start();
        var port = ((IPEndPoint)blocker.LocalEndpoint).Port;
        var server = new LocalWebSocketServer(new FakeRadioController(new RadioApiState(false, null, null)), port);
        try
        {
            var failed = false;
            try
            {
                server.Start();
            }
            catch (Exception exception) when (exception is HttpListenerException or InvalidOperationException)
            {
                failed = true;
            }

            Assert(failed, "The server unexpectedly started on a port already occupied by TCP.");
        }
        finally
        {
            blocker.Stop();
            await server.StopAsync();
        }
    }

    private static async Task VerifyInitialState(ClientWebSocket client, int expectedPower)
    {
        using var hello = await ReceiveAsync(client);
        Assert(GetString(hello.RootElement, "type") == "hello.ack", "Hello acknowledgement was missing.");
        using var state = await ReceiveAsync(client);
        Assert(GetString(state.RootElement, "type") == "state", "A full state was not sent after hello.");
        var data = state.RootElement.GetProperty("data");
        Assert(data.GetProperty("radioConnected").GetBoolean(), "Initial connection state was incorrect.");
        Assert(GetInt(data, "txPowerWatts") == expectedPower, "Initial configured power was incorrect.");
        Assert(GetInt(data, "maxTxPowerWatts") == 100, "Initial maximum power was incorrect.");
        Assert(!data.GetProperty("split").GetBoolean(), "Initial SPLIT state was incorrect.");
        Assert(GetString(data, "pinnedCallSign") == "SP1XYZ"
            && GetString(data, "pinnedFrequencyValue") == "SP1XYZ"
            && data.GetProperty("pinnedFrequencySelected").GetBoolean()
            && GetInt(data, "pinnedFrequencyCount") == 2, "Initial pin state was incorrect.");
        foreach (var name in new[] { "mainRfGainLevel", "subRfGainLevel", "mainSquelchLevel", "subSquelchLevel" })
            Assert(data.GetProperty(name).ValueKind == JsonValueKind.Null, $"{name} was not initially unknown.");
        Assert(GetInt(data, "noiseBlankerLevel") == 0 && !data.GetProperty("noiseBlankerEnabled").GetBoolean()
            && GetInt(data, "digitalNoiseReductionLevel") == 4 && data.GetProperty("digitalNoiseReductionEnabled").GetBoolean()
            && data.GetProperty("dLevel").GetDecimal() == -2.5m,
            "Initial noise and D-LEVEL values were incorrect.");
        Assert(data.GetProperty("processorLevel").ValueKind == JsonValueKind.Null
            && data.GetProperty("processorEnabled").ValueKind == JsonValueKind.Null,
            "Unsynchronized PROC state was not unknown.");
    }

    private static async Task VerifyCommandsAndStateChanges(ClientWebSocket client)
    {
        foreach (var watts in PowerValues)
        {
            await SendAsync(client,
                $"{{\"type\":\"command\",\"protocolVersion\":\"1.0\",\"requestId\":\"set-{watts}\",\"command\":\"tx.power.set\",\"value\":{watts}}}");
            var sawStateChange = false;
            var sawResult = false;
            while (!sawResult)
            {
                using var message = await ReceiveAsync(client);
                var root = message.RootElement;
                var type = GetString(root, "type");
                if (type == "response")
                {
                    Assert(root.GetProperty("success").GetBoolean(), $"Power {watts} was not accepted.");
                    Assert(GetString(root.GetProperty("data"), "status") == "accepted", "Command response did not distinguish acceptance.");
                }
                else if (type == "state.changed")
                {
                    Assert(GetInt(root.GetProperty("data"), "txPowerWatts") == watts,
                        $"State change notification did not contain confirmed power {watts}.");
                    sawStateChange = true;
                }
                else if (type == "command.result")
                {
                    Assert(root.GetProperty("success").GetBoolean(), $"Power {watts} was not confirmed.");
                    Assert(GetInt(root.GetProperty("data"), "txPowerWatts") == watts,
                        $"Command result did not contain confirmed power {watts}.");
                    sawResult = true;
                }
            }

            Assert(sawStateChange || watts == 20, $"Power {watts} did not broadcast a state change.");
        }

        await SendAsync(client,
            "{\"type\":\"command\",\"protocolVersion\":\"1.0\",\"requestId\":\"bad-json\",\"command\":\"tx.power.set\",\"value\":}");
        using (var malformed = await ReceiveAsync(client))
        {
            Assert(GetString(malformed.RootElement, "error", "code") == "invalid_message",
                "Malformed JSON was not rejected as invalid_message.");
        }

        await SendAsync(client,
            "{\"type\":\"command\",\"protocolVersion\":\"1.0\",\"requestId\":\"bad-value\",\"command\":\"tx.power.set\",\"value\":101}");
        using (var invalid = await ReceiveAsync(client))
        {
            Assert(GetString(invalid.RootElement, "error", "code") == "invalid_value",
                "Out-of-range power was not rejected as invalid_value.");
        }

        await SendAsync(client,
            "{\"type\":\"command\",\"protocolVersion\":\"1.0\",\"requestId\":\"fractional\",\"command\":\"tx.power.set\",\"value\":25.5}");
        using var fractional = await ReceiveAsync(client);
        Assert(GetString(fractional.RootElement, "error", "code") == "invalid_value",
            "Fractional power was not rejected as invalid_value.");

        await SendAsync(client, "{\"type\":\"ping\",\"protocolVersion\":\"1.0\",\"requestId\":\"heartbeat-1\"}");
        using var pong = await ReceiveAsync(client);
        Assert(GetString(pong.RootElement, "type") == "pong"
            && GetString(pong.RootElement, "requestId") == "heartbeat-1", "Heartbeat ping did not receive a correlated pong.");

        await SendAsync(client, "{\"type\":\"get.state\",\"protocolVersion\":\"1.0\",\"requestId\":\"read-state\"}");
        using var stateResponse = await ReceiveAsync(client);
        Assert(GetString(stateResponse.RootElement, "type") == "response"
            && stateResponse.RootElement.GetProperty("success").GetBoolean()
            && GetInt(stateResponse.RootElement.GetProperty("data"), "txPowerWatts") == 100,
            "get.state did not return the full current state.");
    }

    private static async Task VerifySplitAndSwapCommands(ClientWebSocket client, FakeRadioController controller)
    {
        await SendAsync(client,
            "{\"type\":\"get.split\",\"protocolVersion\":\"1.0\",\"requestId\":\"split-read\"}");
        using (var read = await ReceiveAsync(client))
        {
            Assert(GetString(read.RootElement, "type") == "response"
                && read.RootElement.GetProperty("success").GetBoolean()
                && !read.RootElement.GetProperty("data").GetProperty("split").GetBoolean(),
                "get.split did not return the current SPLIT value.");
        }

        await VerifySplitCommand(client, "set-split", "split.set", "\"value\":true", expectedSplit: true);
        await VerifySplitCommand(client, "toggle-split", "split.toggle", string.Empty, expectedSplit: false);

        controller.IgnoreSplitCommands = true;
        await SendAsync(client,
            "{\"type\":\"command\",\"protocolVersion\":\"1.0\",\"requestId\":\"split-not-applied\",\"command\":\"split.set\",\"value\":true}");
        using (var accepted = await ReceiveAsync(client))
        {
            Assert(accepted.RootElement.GetProperty("success").GetBoolean()
                && GetString(accepted.RootElement.GetProperty("data"), "status") == "accepted",
                "An unconfirmed SPLIT command was not accepted for readback.");
        }
        using (var failed = await ReceiveAsync(client))
        {
            Assert(GetString(failed.RootElement, "type") == "command.result"
                && !failed.RootElement.GetProperty("success").GetBoolean()
                && GetString(failed.RootElement, "error", "code") == "split_not_applied"
                && !failed.RootElement.GetProperty("data").GetProperty("split").GetBoolean(),
                "A SPLIT readback mismatch did not return the actual state.");
        }
        controller.IgnoreSplitCommands = false;

        await SendAsync(client,
            "{\"type\":\"command\",\"protocolVersion\":\"1.0\",\"requestId\":\"swap-main-sub\",\"command\":\"vfo.swap\"}");
        var sawAccepted = false;
        var sawVfoChange = false;
        var sawResult = false;
        while (!sawResult)
        {
            using var message = await ReceiveAsync(client);
            var root = message.RootElement;
            var type = GetString(root, "type");
            if (type == "response")
            {
                Assert(root.GetProperty("success").GetBoolean(), "MAIN/SUB swap was not accepted.");
                sawAccepted = true;
            }
            else if (type == "state.changed")
            {
                var data = root.GetProperty("data");
                if (data.TryGetProperty("mainVfo", out var mainVfo))
                {
                    Assert(GetInt(mainVfo, "frequencyHz") == 145_500_000,
                        "MAIN VFO state was not refreshed from the radio after swap.");
                    Assert(GetInt(data.GetProperty("subVfo"), "frequencyHz") == 7_100_000,
                        "SUB VFO state was not refreshed from the radio after swap.");
                    sawVfoChange = true;
                }
            }
            else if (type == "command.result")
            {
                Assert(root.GetProperty("success").GetBoolean()
                    && root.GetProperty("data").GetProperty("mainSubSwapped").GetBoolean(),
                    "MAIN/SUB swap did not return a confirmed result.");
                sawResult = true;
            }
        }

        Assert(sawAccepted && sawVfoChange, "MAIN/SUB swap did not report acceptance and updated radio state.");
        Assert(controller.State.MainVfo?.FrequencyHz == 145_500_000
            && controller.State.SubVfo?.FrequencyHz == 7_100_000,
            "The fake radio did not retain the swapped VFO state.");

        await SendAsync(client,
            "{\"type\":\"command\",\"protocolVersion\":\"1.0\",\"requestId\":\"invalid-split\",\"command\":\"split.set\",\"value\":\"true\"}");
        using var invalid = await ReceiveAsync(client);
        Assert(GetString(invalid.RootElement, "error", "code") == "invalid_value",
            "split.set accepted a non-boolean value.");
    }

    private static async Task VerifyAntennaTuneCommand(ClientWebSocket client, FakeRadioController controller)
    {
        await SendAsync(client,
            "{\"type\":\"command\",\"protocolVersion\":\"1.0\",\"requestId\":\"antenna-tune\",\"command\":\"antenna.tune\"}");
        using (var accepted = await ReceiveAsync(client))
        {
            Assert(GetString(accepted.RootElement, "type") == "response"
                && accepted.RootElement.GetProperty("success").GetBoolean(),
                "ANT TUNE was not accepted.");
        }

        using var result = await ReceiveAsync(client);
        Assert(GetString(result.RootElement, "type") == "command.result"
            && result.RootElement.GetProperty("success").GetBoolean(),
            "ANT TUNE did not complete successfully.");
        Assert(controller.AntennaTuneCommandCount == 1,
            "A single ANT TUNE request did not dispatch exactly one operation.");
    }

    private static async Task VerifySplitCommand(
        ClientWebSocket client,
        string requestId,
        string command,
        string value,
        bool expectedSplit)
    {
        var parameter = value.Length == 0 ? string.Empty : $",{value}";
        await SendAsync(client,
            $"{{\"type\":\"command\",\"protocolVersion\":\"1.0\",\"requestId\":\"{requestId}\",\"command\":\"{command}\"{parameter}}}");
        var sawAccepted = false;
        var sawStateChange = false;
        var sawResult = false;
        while (!sawResult)
        {
            using var message = await ReceiveAsync(client);
            var root = message.RootElement;
            var type = GetString(root, "type");
            if (type == "response")
            {
                Assert(root.GetProperty("success").GetBoolean(), $"{command} was not accepted.");
                sawAccepted = true;
            }
            else if (type == "state.changed" && root.GetProperty("data").TryGetProperty("split", out var split))
            {
                Assert(split.GetBoolean() == expectedSplit, $"{command} broadcast the incorrect SPLIT state.");
                sawStateChange = true;
            }
            else if (type == "command.result")
            {
                Assert(root.GetProperty("success").GetBoolean()
                    && root.GetProperty("data").GetProperty("split").GetBoolean() == expectedSplit,
                    $"{command} did not return the confirmed SPLIT state.");
                sawResult = true;
            }
        }

        Assert(sawAccepted && sawStateChange,
            $"{command} did not report acceptance and broadcast the changed SPLIT state.");
    }

    private static async Task VerifyFilterToggleCommands(ClientWebSocket client, FakeRadioController controller)
    {
        foreach (var (function, command, enabledField, positionField, enabled, position) in new[]
        {
            ("NOTCH", "filter.notch.toggle", "notchEnabled", "notchPositionHz", true, 10),
            ("CONTOUR", "filter.contour.toggle", "contourEnabled", "contourPositionHz", true, 10),
            ("NOTCH", "filter.notch.toggle", "notchEnabled", "notchPositionHz", false, 0),
            ("CONTOUR", "filter.contour.toggle", "contourEnabled", "contourPositionHz", false, 0)
        })
        {
            var requestId = $"{function}-{enabled}";
            await SendAsync(client,
                $"{{\"type\":\"command\",\"protocolVersion\":\"1.0\",\"requestId\":\"{requestId}\",\"command\":\"{command}\"}}");
            var sawState = false;
            var sawResult = false;
            while (!sawResult)
            {
                using var message = await ReceiveAsync(client);
                var root = message.RootElement;
                var type = GetString(root, "type");
                if (type == "response")
                {
                    Assert(root.GetProperty("success").GetBoolean()
                        && GetString(root.GetProperty("data"), "status") == "accepted",
                        $"{function} toggle was not accepted.");
                }
                else if (type == "state.changed")
                {
                    var data = root.GetProperty("data");
                    Assert(data.GetProperty(enabledField).GetBoolean() == enabled
                        && GetInt(data, positionField) == position,
                        $"{function} toggle state/value was not broadcast.");
                    sawState = true;
                }
                else if (type == "command.result")
                {
                    Assert(root.GetProperty("success").GetBoolean(),
                        $"{function} toggle did not complete successfully.");
                    sawResult = true;
                }
            }
            Assert(sawState, $"{function} toggle did not broadcast a state change.");
        }

        controller.SetState(controller.State with { ContourLevelDb = -15m });
        using var levelUpdate = await ReceiveAsync(client);
        var levelData = levelUpdate.RootElement.GetProperty("data");
        Assert(GetString(levelUpdate.RootElement, "type") == "state.changed"
            && levelData.GetProperty("contourLevelDb").GetDecimal() == -15m,
            "The CONTOUR level was not included in its state-change notification.");

        controller.SetState(controller.State with { DnfEnabled = false, AgcMode = "AUTO" });
        using (var update = await ReceiveAsync(client))
        {
            var data = update.RootElement.GetProperty("data");
            Assert(!data.GetProperty("dnfEnabled").GetBoolean() && GetString(data, "agcMode") == "AUTO",
                "DNF/AGC state was not broadcast.");
        }
        await SendAsync(client,
            "{\"type\":\"command\",\"protocolVersion\":\"1.0\",\"requestId\":\"dnf-1\",\"command\":\"filter.dnf.toggle\"}");
        var dnfChanged = false;
        var completed = false;
        while (!completed)
        {
            using var message = await ReceiveAsync(client);
            var root = message.RootElement;
            if (GetString(root, "type") == "state.changed")
                dnfChanged = root.GetProperty("data").GetProperty("dnfEnabled").GetBoolean();
            if (GetString(root, "type") == "command.result")
            {
                Assert(root.GetProperty("success").GetBoolean(), "DNF toggle failed.");
                completed = true;
            }
        }
        Assert(dnfChanged, "DNF toggle did not broadcast the confirmed state.");
        controller.SetState(controller.State with { AmcLevel = 50, MicrophoneEqualizerEnabled = false });
        using (var update = await ReceiveAsync(client))
        {
            var data = update.RootElement.GetProperty("data");
            Assert(GetInt(data, "amcLevel") == 50 && !data.GetProperty("microphoneEqualizerEnabled").GetBoolean(),
                "AMC/MIC EQ state was not broadcast.");
        }
        await SendAsync(client,
            "{\"type\":\"command\",\"protocolVersion\":\"1.0\",\"requestId\":\"mic-eq-1\",\"command\":\"mic.eq.toggle\"}");
        var eqChanged = false;
        completed = false;
        while (!completed)
        {
            using var message = await ReceiveAsync(client);
            var root = message.RootElement;
            if (GetString(root, "type") == "state.changed")
                eqChanged = root.GetProperty("data").GetProperty("microphoneEqualizerEnabled").GetBoolean();
            if (GetString(root, "type") == "command.result")
            {
                Assert(root.GetProperty("success").GetBoolean(), "MIC EQ toggle failed.");
                completed = true;
            }
        }
        Assert(eqChanged, "MIC EQ toggle was not routed or broadcast.");
    }

    private static async Task VerifyEncoderOverrideCommands(ClientWebSocket client, FakeRadioController controller)
    {
        await SendAsync(client,
            "{\"type\":\"get.encoderFunctions\",\"protocolVersion\":\"1.0\",\"requestId\":\"functions-1\"}");
        using (var functions = await ReceiveAsync(client))
        {
            Assert(functions.RootElement.GetProperty("success").GetBoolean(),
                "Encoder capability discovery failed.");
            Assert(functions.RootElement.GetProperty("data").GetProperty("functions").GetArrayLength() == 21,
                "Encoder capability discovery did not return all functions.");
            var mappings = new Dictionary<string, string>
            {
                ["tx.power"] = "txPowerWatts", ["main.volume"] = "mainVolumeLevel",
                ["sub.volume"] = "subVolumeLevel", ["main.rfGain"] = "mainRfGainLevel",
                ["sub.rfGain"] = "subRfGainLevel", ["main.squelch"] = "mainSquelchLevel",
                ["sub.squelch"] = "subSquelchLevel", ["nb.level"] = "noiseBlankerLevel",
                ["dnr.level"] = "digitalNoiseReductionLevel", ["dLevel"] = "dLevel",
                ["pinnedFrequency.select"] = "pinnedFrequencyValue", ["proc.level"] = "processorLevel",
                ["mic.gain"] = "microphoneGainLevel", ["agc.mode"] = "agcMode", ["amc.level"] = "amcLevel",
                ["clar.mode"] = "clarMode", ["clar.offset"] = "clarOffsetHz",
                ["filter.width"] = "filterWidthHz", ["filter.shift"] = "filterShiftHz",
                ["filter.notch"] = "notchPositionHz", ["filter.contour"] = "contourPositionHz"
            };
            var filterShortNames = new Dictionary<string, string>
            {
                ["filter.width"] = "WIDTH", ["filter.shift"] = "SHIFT",
                ["filter.notch"] = "NOTCH", ["filter.contour"] = "CNTR"
            };
            foreach (var function in functions.RootElement.GetProperty("data").GetProperty("functions").EnumerateArray())
            {
                var id = GetString(function, "id");
                Assert(GetString(function, "parameter") == mappings[id]
                    && !string.IsNullOrEmpty(GetString(function, "shortName"))
                    && function.GetProperty("available").GetBoolean(), $"Incorrect metadata for {id}.");
                var unit = function.GetProperty("unit");
                Assert(id == "tx.power" ? unit.GetString() == "W"
                    : id == "dLevel" ? unit.GetString() == "dB"
                    : id.StartsWith("filter.", StringComparison.Ordinal) || id == "clar.offset" ? unit.GetString() == "Hz"
                    : unit.ValueKind == JsonValueKind.Null,
                    $"Incorrect unit for {id}.");
                if (filterShortNames.TryGetValue(id, out var shortName))
                    Assert(GetString(function, "shortName") == shortName
                        && GetString(function, "category") == "Encoder Override",
                        $"Incorrect Encoder Override metadata for {id}.");
                if (id == "pinnedFrequency.select")
                {
                    Assert(GetString(function, "name") == "Pinned Frequency Selection"
                        && GetString(function, "shortName") == "PINS"
                        && GetString(function, "category") == "Encoder Override", "Incorrect PINS metadata.");
                    Console.WriteLine($"Observed PINS capability: {function.GetRawText()}");
                }
                if (id is "nb.level" or "dnr.level")
                    Assert(GetString(function, "enabledParameter") == (id == "nb.level"
                        ? "noiseBlankerEnabled" : "digitalNoiseReductionEnabled"), $"Incorrect enabled parameter for {id}.");
                if (id is "filter.notch" or "filter.contour")
                    Assert(GetString(function, "enabledParameter") == (id == "filter.notch"
                        ? "notchEnabled" : "contourEnabled"), $"Incorrect enabled parameter for {id}.");
                if (id == "filter.contour")
                    Assert(GetString(function, "secondaryParameter") == "contourLevelDb",
                        "CONTOUR's independent level was not exposed as a secondary value.");
                var presentation = function.GetProperty("presentation");
                if (id is "main.rfGain" or "sub.rfGain" or "main.squelch" or "sub.squelch" or "proc.level" or "mic.gain")
                {
                    Assert(GetInt(presentation, "rawMinimum") == 0 && GetInt(presentation, "rawMaximum") == (id is "proc.level" or "mic.gain" ? 100 : 255)
                        && GetString(presentation, "format") == "percent" && GetString(presentation, "unit") == "%"
                        && GetString(presentation, "direction") == "ascending",
                        $"Incorrect presentation metadata for {id}.");
                    if (id == "main.rfGain")
                        Console.WriteLine($"Observed encoder capability: {function.GetRawText()}");
                    if (id == "proc.level")
                    {
                        Assert(GetString(function, "name") == "Speech Processor Level"
                            && GetString(function, "shortName") == "PROC"
                            && GetString(function, "category") == "Encoder Override"
                            && GetString(function, "enabledParameter") == "processorEnabled", "Incorrect PROC metadata.");
                        Console.WriteLine($"Observed PROC capability: {function.GetRawText()}");
                    }
                    if (id == "mic.gain")
                    {
                        Assert(GetString(function, "name") == "MIC GAIN"
                            && GetString(function, "shortName") == "MIC GAIN"
                            && GetString(function, "category") == "Encoder Override",
                            "Incorrect MIC GAIN metadata.");
                    }
                }
                else Assert(presentation.ValueKind == JsonValueKind.Null, $"Unexpected presentation metadata for {id}.");
            }
        }

        await SendAsync(client,
            "{\"type\":\"command\",\"protocolVersion\":\"1.0\",\"requestId\":\"override-1\",\"command\":\"encoder.override.set\",\"value\":\"main.volume\"}");
        var sawAccepted = false;
        var sawChanged = false;
        while (!sawAccepted || !sawChanged)
        {
            using var message = await ReceiveAsync(client);
            var type = GetString(message.RootElement, "type");
            if (type == "response")
            {
                Assert(message.RootElement.GetProperty("success").GetBoolean(),
                    "Encoder override activation was not accepted.");
                sawAccepted = true;
            }
            else if (type == "state.changed")
            {
                Assert(GetString(message.RootElement.GetProperty("data").GetProperty("encoder"), "overrideFunction") == "main.volume",
                    "Encoder override activation was not broadcast.");
                sawChanged = true;
            }
        }

        await SendAsync(client,
            "{\"type\":\"get.encoderOverride\",\"protocolVersion\":\"1.0\",\"requestId\":\"override-read\"}");
        using (var read = await ReceiveAsync(client))
        {
            Assert(read.RootElement.GetProperty("success").GetBoolean()
                && GetString(read.RootElement.GetProperty("data"), "overrideFunction") == "main.volume",
                "Encoder override readback was incorrect.");
        }

        await SendAsync(client,
            "{\"type\":\"command\",\"protocolVersion\":\"1.0\",\"requestId\":\"override-pins\",\"command\":\"encoder.override.set\",\"value\":\"pinnedFrequency.select\"}");
        sawAccepted = false;
        sawChanged = false;
        while (!sawAccepted || !sawChanged)
        {
            using var message = await ReceiveAsync(client);
            var type = GetString(message.RootElement, "type");
            if (type == "response")
            {
                Assert(message.RootElement.GetProperty("success").GetBoolean(), "PINS activation failed.");
                Console.WriteLine($"Observed PINS activation: {message.RootElement.GetRawText()}");
                sawAccepted = true;
            }
            else if (type == "state.changed")
            {
                var encoder = message.RootElement.GetProperty("data").GetProperty("encoder");
                Assert(encoder.GetProperty("overrideActive").GetBoolean()
                    && GetString(encoder, "overrideFunction") == "pinnedFrequency.select",
                    "PINS did not replace the previous override.");
                Console.WriteLine($"Observed PINS override notification: {message.RootElement.GetRawText()}");
                sawChanged = true;
            }
        }

        await SendAsync(client,
            "{\"type\":\"command\",\"protocolVersion\":\"1.0\",\"requestId\":\"override-clear\",\"command\":\"encoder.override.clear\"}");
        sawAccepted = false;
        sawChanged = false;
        while (!sawAccepted || !sawChanged)
        {
            using var message = await ReceiveAsync(client);
            var type = GetString(message.RootElement, "type");
            if (type == "response")
            {
                Assert(message.RootElement.GetProperty("success").GetBoolean(),
                    "Encoder override cancellation was not accepted.");
                sawAccepted = true;
            }
            else if (type == "state.changed")
            {
                var encoder = message.RootElement.GetProperty("data").GetProperty("encoder");
                Assert(!encoder.GetProperty("overrideActive").GetBoolean()
                    && encoder.GetProperty("overrideFunction").ValueKind == JsonValueKind.Null,
                    "Encoder override cancellation was not broadcast.");
                sawChanged = true;
            }
        }

        await SendAsync(client,
            "{\"type\":\"command\",\"protocolVersion\":\"1.0\",\"requestId\":\"override-reactivate\",\"command\":\"encoder.override.set\",\"value\":\"pinnedFrequency.select\"}");
        sawAccepted = false;
        sawChanged = false;
        while (!sawAccepted || !sawChanged)
        {
            using var message = await ReceiveAsync(client);
            var type = GetString(message.RootElement, "type");
            if (type == "response")
            {
                Assert(GetString(message.RootElement.GetProperty("data"), "status") == "active",
                    "An inactive override did not reactivate.");
                sawAccepted = true;
            }
            else if (type == "state.changed")
            {
                var encoder = message.RootElement.GetProperty("data").GetProperty("encoder");
                Assert(encoder.GetProperty("overrideActive").GetBoolean()
                    && GetString(encoder, "overrideFunction") == "pinnedFrequency.select",
                    "Reactivation did not synchronize the active override state.");
                sawChanged = true;
            }
        }

        await SendAsync(client,
            "{\"type\":\"command\",\"protocolVersion\":\"1.0\",\"requestId\":\"override-toggle-off\",\"command\":\"encoder.override.set\",\"value\":\"pinnedFrequency.select\"}");
        sawAccepted = false;
        sawChanged = false;
        while (!sawAccepted || !sawChanged)
        {
            using var message = await ReceiveAsync(client);
            var type = GetString(message.RootElement, "type");
            if (type == "response")
            {
                Assert(GetString(message.RootElement.GetProperty("data"), "status") == "cleared",
                    "Repeating the active override did not report deactivation.");
                sawAccepted = true;
            }
            else if (type == "state.changed")
            {
                var encoder = message.RootElement.GetProperty("data").GetProperty("encoder");
                Assert(!encoder.GetProperty("overrideActive").GetBoolean()
                    && encoder.GetProperty("overrideFunction").ValueKind == JsonValueKind.Null,
                    "Toggle-off did not synchronize the inactive override state.");
                sawChanged = true;
            }
        }
    }

    private static async Task VerifyRadioPowerLimit(ClientWebSocket client, FakeRadioController controller)
    {
        controller.SetState(controller.State with { TxPowerWatts = 25, MaxTxPowerWatts = 25 });
        using (var stateChange = await ReceiveAsync(client))
        {
            Assert(GetString(stateChange.RootElement, "type") == "state.changed", "Radio power limit change was not published.");
            Assert(GetInt(stateChange.RootElement.GetProperty("data"), "maxTxPowerWatts") == 25,
                "Updated maximum power was incorrect.");
        }

        await SendAsync(client,
            "{\"type\":\"command\",\"protocolVersion\":\"1.0\",\"requestId\":\"over-limit\",\"command\":\"tx.power.set\",\"value\":30}");
        using var response = await ReceiveAsync(client);
        Assert(GetString(response.RootElement, "error", "code") == "power_limit_exceeded",
            "A value above the active radio power limit was not rejected.");
        Assert(controller.State.TxPowerWatts == 25, "An over-limit command changed the configured power.");
        controller.SetState(controller.State with { TxPowerWatts = 25, MaxTxPowerWatts = 100 });
        using var restoredLimit = await ReceiveAsync(client);
        Assert(GetString(restoredLimit.RootElement, "type") == "state.changed"
            && GetInt(restoredLimit.RootElement.GetProperty("data"), "maxTxPowerWatts") == 100,
            "The restored power limit was not published.");
    }

    private static async Task VerifyMultipleClients(
        ClientWebSocket first,
        ClientWebSocket second,
        FakeRadioController controller)
    {
        Assert(controller.State.TxPowerWatts == 25, "Expected power before multi-client update was incorrect.");
        await SendAsync(first,
            "{\"type\":\"command\",\"protocolVersion\":\"1.0\",\"requestId\":\"shared\",\"command\":\"tx.power.set\",\"value\":30}");

        await Task.WhenAll(ReceiveFirstCommandResultAndStateChange(first), ReceiveStateChange(second));
    }

    private static async Task VerifySplitBroadcastToMultipleClients(ClientWebSocket first, ClientWebSocket second)
    {
        await SendAsync(first,
            "{\"type\":\"command\",\"protocolVersion\":\"1.0\",\"requestId\":\"split-broadcast\",\"command\":\"split.set\",\"value\":true}");
        await Task.WhenAll(ReceiveSplitCommandResultAndStateChange(first), ReceiveSplitStateChange(second));
    }

    private static async Task VerifyUnsolicitedSplitBroadcast(
        ClientWebSocket first, ClientWebSocket second, FakeRadioController controller)
    {
        foreach (var value in new[] { false, true })
        {
            controller.SetState(controller.State with { Split = value });
            foreach (var client in new[] { first, second })
            {
                using var message = await ReceiveAsync(client);
                Assert(GetString(message.RootElement, "type") == "state.changed"
                    && message.RootElement.GetProperty("data").GetProperty("split").GetBoolean() == value,
                    "An unsolicited SPLIT change was not broadcast to every client.");
            }
        }
    }

    private static async Task VerifyVfoSwapBroadcastToMultipleClients(ClientWebSocket first, ClientWebSocket second)
    {
        await SendAsync(first,
            "{\"type\":\"command\",\"protocolVersion\":\"1.0\",\"requestId\":\"swap-broadcast\",\"command\":\"vfo.swap\"}");
        await Task.WhenAll(ReceiveVfoSwapCommandAndStateChange(first), ReceiveVfoStateChange(second));
    }

    private static async Task ReceiveVfoSwapCommandAndStateChange(ClientWebSocket client)
    {
        var sawChange = false;
        var sawResult = false;
        while (!sawChange || !sawResult)
        {
            using var message = await ReceiveAsync(client);
            var root = message.RootElement;
            var type = GetString(root, "type");
            if (type == "state.changed" && root.GetProperty("data").TryGetProperty("mainVfo", out var mainVfo))
            {
                Assert(GetInt(mainVfo, "frequencyHz") == 7_100_000
                    && GetInt(root.GetProperty("data").GetProperty("subVfo"), "frequencyHz") == 145_500_000,
                    "The requesting client received incorrect swapped VFO state.");
                sawChange = true;
            }
            else if (type == "command.result")
            {
                Assert(root.GetProperty("success").GetBoolean()
                    && root.GetProperty("data").GetProperty("mainSubSwapped").GetBoolean(),
                    "The MAIN/SUB swap did not return a confirmed result.");
                sawResult = true;
            }
        }
    }

    private static async Task ReceiveVfoStateChange(ClientWebSocket client)
    {
        using var message = await ReceiveAsync(client);
        var data = message.RootElement.GetProperty("data");
        Assert(GetString(message.RootElement, "type") == "state.changed"
            && GetInt(data.GetProperty("mainVfo"), "frequencyHz") == 7_100_000
            && GetInt(data.GetProperty("subVfo"), "frequencyHz") == 145_500_000,
            "The second client did not receive refreshed VFO state.");
    }

    private static async Task ReceiveSplitCommandResultAndStateChange(ClientWebSocket client)
    {
        var sawChange = false;
        var sawResult = false;
        while (!sawChange || !sawResult)
        {
            using var message = await ReceiveAsync(client);
            var root = message.RootElement;
            var type = GetString(root, "type");
            if (type == "state.changed" && root.GetProperty("data").TryGetProperty("split", out var split))
            {
                Assert(split.GetBoolean(), "The requesting client received an incorrect SPLIT notification.");
                sawChange = true;
            }
            else if (type == "command.result")
            {
                Assert(root.GetProperty("success").GetBoolean()
                    && root.GetProperty("data").GetProperty("split").GetBoolean(),
                    "The SPLIT command did not return its confirmed state.");
                sawResult = true;
            }
        }
    }

    private static async Task ReceiveSplitStateChange(ClientWebSocket client)
    {
        using var message = await ReceiveAsync(client);
        Assert(GetString(message.RootElement, "type") == "state.changed"
            && message.RootElement.GetProperty("data").GetProperty("split").GetBoolean(),
            "The second client did not receive the confirmed SPLIT notification.");
    }

    private static async Task ReceiveFirstCommandResultAndStateChange(ClientWebSocket client)
    {
        var sawChange = false;
        var sawResult = false;
        while (!sawChange || !sawResult)
        {
            using var message = await ReceiveAsync(client);
            var type = GetString(message.RootElement, "type");
            if (type == "state.changed")
            {
                Assert(GetInt(message.RootElement.GetProperty("data"), "txPowerWatts") == 30,
                    "The first client received an incorrect power notification.");
                sawChange = true;
            }
            else if (type == "command.result")
            {
                Assert(message.RootElement.GetProperty("success").GetBoolean(),
                    "The shared power command did not complete successfully.");
                sawResult = true;
            }
        }
    }

    private static async Task ReceiveStateChange(ClientWebSocket client)
    {
        using var message = await ReceiveAsync(client);
        Assert(GetString(message.RootElement, "type") == "state.changed",
            "The second client did not receive a state notification.");
        Assert(GetInt(message.RootElement.GetProperty("data"), "txPowerWatts") == 30,
            "The second client received an incorrect power notification.");
    }

    private static async Task VerifyEncoderValues(ClientWebSocket first, ClientWebSocket second, FakeRadioController controller)
    {
        controller.SetState(controller.State with { ProcessorLevel = 0, ProcessorEnabled = false });
        foreach (var client in new[] { first, second })
        {
            using var initial = await ReceiveAsync(client);
            var data = initial.RootElement.GetProperty("data");
            Assert(GetInt(data, "processorLevel") == 0 && !data.GetProperty("processorEnabled").GetBoolean(),
                "Initial PROC synchronization lost zero or disabled state.");
        }
        controller.SetState(controller.State with
        {
            NoiseBlankerLevel = 7, NoiseBlankerEnabled = true,
            DigitalNoiseReductionLevel = 0, DigitalNoiseReductionEnabled = false,
            DLevel = 0m, MainVolumeLevel = 5, MainRfGainLevel = 0, SubRfGainLevel = 132,
            MainSquelchLevel = 255, SubSquelchLevel = 0, ProcessorLevel = 53, ProcessorEnabled = true,
            MicrophoneGainLevel = 43
        });
        foreach (var client in new[] { first, second })
        {
            using var message = await ReceiveAsync(client);
            Assert(GetString(message.RootElement, "type") == "state.changed", "Encoder values were not broadcast.");
            var data = message.RootElement.GetProperty("data");
            Assert(GetInt(data, "noiseBlankerLevel") == 7 && data.GetProperty("noiseBlankerEnabled").GetBoolean()
                && GetInt(data, "digitalNoiseReductionLevel") == 0 && !data.GetProperty("digitalNoiseReductionEnabled").GetBoolean()
                && data.GetProperty("dLevel").GetDecimal() == 0m && GetInt(data, "mainVolumeLevel") == 5
                && GetInt(data, "mainRfGainLevel") == 0 && GetInt(data, "subRfGainLevel") == 132
                && GetInt(data, "mainSquelchLevel") == 255 && GetInt(data, "subSquelchLevel") == 0
                && GetInt(data, "processorLevel") == 53 && data.GetProperty("processorEnabled").GetBoolean()
                && GetInt(data, "microphoneGainLevel") == 43,
                "Encoder change notification lost or misreported a value.");
            if (ReferenceEquals(client, first))
                Console.WriteLine($"Observed WebSocket notification: {message.RootElement.GetRawText()}");
        }

        await SendAsync(first, "{\"type\":\"get.state\",\"protocolVersion\":\"1.0\",\"requestId\":\"encoder-state\"}");
        using var state = await ReceiveAsync(first);
        var full = state.RootElement.GetProperty("data");
        Assert(GetInt(full, "noiseBlankerLevel") == 7 && GetInt(full, "digitalNoiseReductionLevel") == 0
            && full.GetProperty("dLevel").GetDecimal() == 0m
            && GetInt(full, "processorLevel") == 53 && full.GetProperty("processorEnabled").GetBoolean()
            && GetInt(full, "microphoneGainLevel") == 43,
            "get.state did not return current encoder values.");
    }

    private static async Task VerifyPinnedValues(ClientWebSocket first, ClientWebSocket second, FakeRadioController controller)
    {
        controller.SetState(controller.State with
        {
            PinnedCallSign = null, PinnedFrequencyValue = null,
            PinnedFrequencySelected = false, PinnedFrequencyCount = 0, PinnedFrequencyRevision = 3
        });
        foreach (var client in new[] { first, second })
        {
            using var message = await ReceiveAsync(client);
            var data = message.RootElement.GetProperty("data");
            Assert(GetString(message.RootElement, "type") == "state.changed"
                && data.GetProperty("pinnedCallSign").ValueKind == JsonValueKind.Null
                && data.GetProperty("pinnedFrequencyValue").ValueKind == JsonValueKind.Null
                && !data.GetProperty("pinnedFrequencySelected").GetBoolean()
                && GetInt(data, "pinnedFrequencyCount") == 0, "Empty pin state was not broadcast.");
            if (ReferenceEquals(client, first)) Console.WriteLine($"Observed PINS notification: {message.RootElement.GetRawText()}");
        }
        controller.SetState(controller.State with
        {
            PinnedFrequencyValue = "3.7395", PinnedFrequencySelected = true, PinnedFrequencyCount = 1, PinnedFrequencyRevision = 4
        });
        foreach (var client in new[] { first, second })
        {
            using var message = await ReceiveAsync(client);
            var data = message.RootElement.GetProperty("data");
            Assert(GetString(data, "pinnedFrequencyValue") == "3.7395"
                && data.GetProperty("pinnedFrequencySelected").GetBoolean(), "Frequency fallback was not broadcast.");
            if (ReferenceEquals(client, first)) Console.WriteLine($"Observed PINS fallback: {message.RootElement.GetRawText()}");
        }
        await SendAsync(first, "{\"type\":\"get.state\",\"protocolVersion\":\"1.0\",\"requestId\":\"pins-fallback\"}");
        using (var state = await ReceiveAsync(first))
        {
            var data = state.RootElement.GetProperty("data");
            Assert(GetString(data, "pinnedFrequencyValue") == "3.7395"
                && data.GetProperty("pinnedCallSign").ValueKind == JsonValueKind.Null,
                "Full state did not preserve the frequency fallback and callsign semantics.");
        }
        controller.SetState(controller.State with
        {
            PinnedCallSign = "K1ABC", PinnedFrequencyValue = "K1ABC",
            PinnedFrequencySelected = true, PinnedFrequencyCount = 3, PinnedFrequencyRevision = 5
        });
        foreach (var client in new[] { first, second })
        {
            using var message = await ReceiveAsync(client);
            var data = message.RootElement.GetProperty("data");
            Assert(GetString(data, "pinnedCallSign") == "K1ABC"
                && GetString(data, "pinnedFrequencyValue") == "K1ABC"
                && GetInt(data, "pinnedFrequencyCount") == 3, "Text pin state was not broadcast.");
            if (ReferenceEquals(client, first)) Console.WriteLine($"Observed PINS notification: {message.RootElement.GetRawText()}");
        }
    }

    private static async Task VerifyDisconnectedRadio(ClientWebSocket client, FakeRadioController controller)
    {
        controller.SetState(controller.State with
        {
            RadioConnected = false,
            TxPowerWatts = null,
            MaxTxPowerWatts = null,
            MainRfGainLevel = null, SubRfGainLevel = null, MainSquelchLevel = null, SubSquelchLevel = null,
            NoiseBlankerLevel = null, NoiseBlankerEnabled = null,
            DigitalNoiseReductionLevel = null, DigitalNoiseReductionEnabled = null, DLevel = null,
            ProcessorLevel = null, ProcessorEnabled = null, MicrophoneGainLevel = null,
            PinnedCallSign = null, PinnedFrequencyValue = null,
            PinnedFrequencySelected = false, PinnedFrequencyCount = null, PinnedFrequencyRevision = null
        });
        using (var stateChange = await ReceiveAsync(client))
        {
            Assert(GetString(stateChange.RootElement, "type") == "state.changed", "Radio disconnect was not broadcast.");
            Assert(!stateChange.RootElement.GetProperty("data").GetProperty("radioConnected").GetBoolean(),
                "Radio disconnect state was incorrect.");
            var data = stateChange.RootElement.GetProperty("data");
            Assert(data.GetProperty("noiseBlankerLevel").ValueKind == JsonValueKind.Null
                && data.GetProperty("noiseBlankerEnabled").ValueKind == JsonValueKind.Null
                && data.GetProperty("digitalNoiseReductionLevel").ValueKind == JsonValueKind.Null
                && data.GetProperty("digitalNoiseReductionEnabled").ValueKind == JsonValueKind.Null
                && data.GetProperty("dLevel").ValueKind == JsonValueKind.Null
                && data.GetProperty("processorLevel").ValueKind == JsonValueKind.Null
                && data.GetProperty("processorEnabled").ValueKind == JsonValueKind.Null
                && data.GetProperty("microphoneGainLevel").ValueKind == JsonValueKind.Null
                && data.GetProperty("mainRfGainLevel").ValueKind == JsonValueKind.Null
                && data.GetProperty("subRfGainLevel").ValueKind == JsonValueKind.Null
                && data.GetProperty("mainSquelchLevel").ValueKind == JsonValueKind.Null
                && data.GetProperty("subSquelchLevel").ValueKind == JsonValueKind.Null,
                "Radio disconnect did not invalidate noise and D-LEVEL values.");
            Assert(data.GetProperty("pinnedCallSign").ValueKind == JsonValueKind.Null
                && data.GetProperty("pinnedFrequencyValue").ValueKind == JsonValueKind.Null
                && !data.GetProperty("pinnedFrequencySelected").GetBoolean()
                && data.GetProperty("pinnedFrequencyCount").ValueKind == JsonValueKind.Null,
                "Radio disconnect did not invalidate pin state.");
        }

        await SendAsync(client,
            "{\"type\":\"command\",\"protocolVersion\":\"1.0\",\"requestId\":\"offline\",\"command\":\"tx.power.set\",\"value\":25}");
        using var response = await ReceiveAsync(client);
        Assert(GetString(response.RootElement, "error", "code") == "radio_disconnected",
            "Power command while disconnected was not rejected.");
        Assert(controller.State.TxPowerWatts is null, "A disconnected command changed radio state.");

        await SendAsync(client,
            "{\"type\":\"get.split\",\"protocolVersion\":\"1.0\",\"requestId\":\"offline-split-read\"}");
        using (var splitRead = await ReceiveAsync(client))
        {
            Assert(GetString(splitRead.RootElement, "error", "code") == "radio_disconnected",
                "get.split returned a value while the radio was disconnected.");
        }

        await SendAsync(client,
            "{\"type\":\"command\",\"protocolVersion\":\"1.0\",\"requestId\":\"offline-split-toggle\",\"command\":\"split.toggle\"}");
        using (var splitCommand = await ReceiveAsync(client))
        {
            Assert(GetString(splitCommand.RootElement, "error", "code") == "radio_disconnected",
                "split.toggle was queued while the radio was disconnected.");
        }

        await SendAsync(client,
            "{\"type\":\"command\",\"protocolVersion\":\"1.0\",\"requestId\":\"offline-swap\",\"command\":\"vfo.swap\"}");
        using (var swapCommand = await ReceiveAsync(client))
        {
            Assert(GetString(swapCommand.RootElement, "error", "code") == "radio_disconnected",
                "vfo.swap was queued while the radio was disconnected.");
        }

        controller.SetState(controller.State with
        {
            RadioConnected = true,
            TxPowerWatts = 30,
            MaxTxPowerWatts = 100,
            MainRfGainLevel = 0, SubRfGainLevel = 132, MainSquelchLevel = 255, SubSquelchLevel = 0,
            NoiseBlankerLevel = 7, NoiseBlankerEnabled = true,
            DigitalNoiseReductionLevel = 0, DigitalNoiseReductionEnabled = false, DLevel = 0m,
            ProcessorLevel = 53, ProcessorEnabled = true,
            PinnedCallSign = "K1ABC", PinnedFrequencyValue = "K1ABC",
            PinnedFrequencySelected = true, PinnedFrequencyCount = 3, PinnedFrequencyRevision = 5
        });
        using var reconnect = await ReceiveAsync(client);
        Assert(GetString(reconnect.RootElement, "type") == "state.changed", "Radio reconnection was not broadcast.");
    }

    private static async Task<ClientWebSocket> ConnectAsync(int port, string clientName)
    {
        var client = new ClientWebSocket();
        await client.ConnectAsync(new Uri($"ws://127.0.0.1:{port}/radio"), CancellationToken.None);
        await SendAsync(client,
            $"{{\"type\":\"hello\",\"protocolVersion\":\"1.0\",\"client\":{{\"name\":\"{clientName}\"}}}}");
        return client;
    }

    private static async Task SendAsync(ClientWebSocket client, string text)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        await client.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, CancellationToken.None);
    }

    private static async Task<JsonDocument> ReceiveAsync(ClientWebSocket client)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var payload = new System.IO.MemoryStream();
        var buffer = new byte[4096];
        WebSocketReceiveResult result;
        do
        {
            result = await client.ReceiveAsync(new ArraySegment<byte>(buffer), timeout.Token);
            if (result.MessageType == WebSocketMessageType.Close)
            {
                throw new InvalidOperationException("The server closed a client connection unexpectedly.");
            }

            payload.Write(buffer, 0, result.Count);
        }
        while (!result.EndOfMessage);

        return JsonDocument.Parse(payload.ToArray());
    }

    private static async Task ObserveServerCloseAsync(ClientWebSocket client)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var buffer = new byte[4096];
        while (true)
        {
            var result = await client.ReceiveAsync(new ArraySegment<byte>(buffer), timeout.Token);
            if (result.MessageType == WebSocketMessageType.Close)
            {
                if (client.State == WebSocketState.CloseReceived)
                {
                    await client.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "Close acknowledged.", timeout.Token);
                }

                return;
            }
        }
    }

    private static int GetAvailablePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private static string GetString(JsonElement element, string propertyName) =>
        element.GetProperty(propertyName).GetString() ?? string.Empty;

    private static string GetString(JsonElement element, string parent, string propertyName) =>
        GetString(element.GetProperty(parent), propertyName);

    private static int GetInt(JsonElement element, string propertyName) =>
        element.GetProperty(propertyName).GetInt32();

    private static void Assert(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
    }

    private sealed class FakeRadioController(RadioApiState initialState) : IRadioApiController
    {
        internal Guid PresetId { get; } = Guid.NewGuid();

        public Task<IReadOnlyList<RadioPresetInfo>> GetPresetsAsync() =>
            Task.FromResult<IReadOnlyList<RadioPresetInfo>>([new(PresetId, "SSB evening")]);

        public Task<RadioApiCommandStart> StartApplyPresetAsync(Guid id) => Task.FromResult(id == PresetId
            ? new RadioApiCommandStart(true, Completion: Task.FromResult(new RadioApiCommandOutcome(true, PresetId: id)))
            : new RadioApiCommandStart(false, "preset_not_found", "This preset no longer exists."));

        public event Action<RadioApiState>? StateChanged;

        public RadioApiState State { get; private set; } = initialState;
        public bool IgnoreSplitCommands { get; set; }
        public int AntennaTuneCommandCount { get; private set; }
        public List<string> FilterResetCommands { get; } = new();

        public Task<RadioApiState> GetStateAsync() => Task.FromResult(State);

        public Task<RadioApiCommandStart> StartSetTxPowerAsync(int watts)
        {
            if (!State.RadioConnected)
            {
                return Task.FromResult(new RadioApiCommandStart(false, "radio_disconnected", "No radio connection."));
            }

            if (State.MaxTxPowerWatts is not int maximum || watts > maximum)
            {
                return Task.FromResult(new RadioApiCommandStart(false, "power_limit_exceeded", "Power exceeds the radio limit."));
            }

            SetState(State with { TxPowerWatts = watts });
            return Task.FromResult(new RadioApiCommandStart(true,
                Completion: Task.FromResult(new RadioApiCommandOutcome(true, watts))));
        }

        public Task<RadioApiCommandStart> StartAntennaTuningAsync()
        {
            if (!State.RadioConnected)
            {
                return Task.FromResult(new RadioApiCommandStart(false, "radio_disconnected", "No radio connection."));
            }

            AntennaTuneCommandCount++;
            return Task.FromResult(new RadioApiCommandStart(true,
                Completion: Task.FromResult(new RadioApiCommandOutcome(true))));
        }

        public Task<RadioApiCommandStart> StartSetSplitAsync(bool isSplit)
        {
            if (!State.RadioConnected)
            {
                return Task.FromResult(new RadioApiCommandStart(false, "radio_disconnected", "No radio connection."));
            }

            if (IgnoreSplitCommands)
            {
                return Task.FromResult(new RadioApiCommandStart(true,
                    Completion: Task.FromResult(new RadioApiCommandOutcome(false,
                        ErrorCode: "split_not_applied",
                        ErrorMessage: "SPLIT readback did not match the request.",
                        Split: State.Split))));
            }

            SetState(State with { Split = isSplit });
            return Task.FromResult(new RadioApiCommandStart(true,
                Completion: Task.FromResult(new RadioApiCommandOutcome(true, Split: State.Split))));
        }

        public Task<RadioApiCommandStart> StartToggleSplitAsync()
        {
            if (!State.RadioConnected)
            {
                return Task.FromResult(new RadioApiCommandStart(false, "radio_disconnected", "No radio connection."));
            }

            SetState(State with { Split = !State.Split });
            return Task.FromResult(new RadioApiCommandStart(true,
                Completion: Task.FromResult(new RadioApiCommandOutcome(true, Split: State.Split))));
        }

        public Task<RadioApiCommandStart> StartToggleNotchAsync() =>
            StartToggleFilterAsync(notch: true);

        public Task<RadioApiCommandStart> StartToggleContourAsync() =>
            StartToggleFilterAsync(notch: false);

        public Task<RadioApiCommandStart> StartResetFilterAsync(string function)
        {
            FilterResetCommands.Add(function);
            SetState(function switch
            {
                "filter.shift.reset" => State with { FilterShiftHz = 0 },
                "filter.width.reset" => State with { FilterWidthHz = 3000 },
                "filter.notch.off" => State with { NotchEnabled = false },
                "filter.contour.off" => State with { ContourEnabled = false },
                _ => throw new InvalidOperationException("Unexpected filter reset.")
            });
            return Task.FromResult(new RadioApiCommandStart(true,
                Completion: Task.FromResult(new RadioApiCommandOutcome(true))));
        }

        public Task<RadioApiCommandStart> StartToggleDnfAsync()
        {
            if (!State.RadioConnected || State.DnfEnabled is not bool enabled)
                return Task.FromResult(new RadioApiCommandStart(false, "function_unavailable", "DNF is unknown."));
            SetState(State with { DnfEnabled = !enabled });
            return Task.FromResult(new RadioApiCommandStart(true,
                Completion: Task.FromResult(new RadioApiCommandOutcome(true))));
        }

        public Task<RadioApiCommandStart> StartToggleMicrophoneEqualizerAsync()
        {
            if (!State.RadioConnected || State.MicrophoneEqualizerEnabled is not bool enabled)
                return Task.FromResult(new RadioApiCommandStart(false, "function_unavailable", "MIC EQ is unknown."));
            SetState(State with { MicrophoneEqualizerEnabled = !enabled });
            return Task.FromResult(new RadioApiCommandStart(true,
                Completion: Task.FromResult(new RadioApiCommandOutcome(true))));
        }

        private Task<RadioApiCommandStart> StartToggleFilterAsync(bool notch)
        {
            if (!State.RadioConnected)
            {
                return Task.FromResult(new RadioApiCommandStart(false, "radio_disconnected", "No radio connection."));
            }

            var enabled = notch ? State.NotchEnabled != true : State.ContourEnabled != true;
            if (notch)
            {
                var position = enabled ? State.NotchPositionHz is > 0 ? State.NotchPositionHz : 10 : 0;
                SetState(State with { NotchEnabled = enabled, NotchPositionHz = position });
            }
            else
            {
                var position = enabled ? State.ContourPositionHz is > 0 ? State.ContourPositionHz : 10 : 0;
                SetState(State with { ContourEnabled = enabled, ContourPositionHz = position });
            }
            return Task.FromResult(new RadioApiCommandStart(true,
                Completion: Task.FromResult(new RadioApiCommandOutcome(true))));
        }

        public Task<RadioApiCommandStart> StartSwapMainSubAsync()
        {
            if (!State.RadioConnected)
            {
                return Task.FromResult(new RadioApiCommandStart(false, "radio_disconnected", "No radio connection."));
            }

            SetState(State with { MainVfo = State.SubVfo, SubVfo = State.MainVfo });
            return Task.FromResult(new RadioApiCommandStart(true,
                Completion: Task.FromResult(new RadioApiCommandOutcome(true, MainSubSwapped: true))));
        }

        public Task<RadioApiCommandStart> StartToggleTransmitSideAsync()
        {
            var side = State.TransmitSide == "MAIN" ? "SUB" : "MAIN";
            SetState(State with { TransmitSide = side });
            return Task.FromResult(new RadioApiCommandStart(true,
                Completion: Task.FromResult(new RadioApiCommandOutcome(true, TransmitSide: side))));
        }

        public Task<RadioApiCommandOutcome> ReadSplitAsync() =>
            Task.FromResult(State.RadioConnected
                ? new RadioApiCommandOutcome(true, Split: State.Split)
                : new RadioApiCommandOutcome(false, ErrorCode: "radio_disconnected", ErrorMessage: "No radio connection."));

        public Task<RadioApiCommandOutcome> SetEncoderOverrideAsync(string function)
        {
            if (!State.RadioConnected)
                return Task.FromResult(new RadioApiCommandOutcome(false, ErrorCode: "radio_disconnected", ErrorMessage: "No radio connection."));
            if (State.Encoder is { OverrideActive: true } encoder
                && encoder.OverrideFunction == function)
            {
                SetState(State with
                {
                    Encoder = new RadioEncoderApiState(false, null, 3)
                });
                return Task.FromResult(new RadioApiCommandOutcome(true, EncoderOverrideActive: false));
            }

            SetState(State with
            {
                Encoder = new RadioEncoderApiState(true, function, 3)
            });
            return Task.FromResult(new RadioApiCommandOutcome(true, EncoderOverrideActive: true));
        }

        public Task<RadioApiCommandOutcome> ClearEncoderOverrideAsync()
        {
            SetState(State with
            {
                Encoder = new RadioEncoderApiState(false, null, 3)
            });
            return Task.FromResult(new RadioApiCommandOutcome(true));
        }

        public Task<IReadOnlyList<RadioEncoderFunction>> GetEncoderFunctionsAsync() =>
            Task.FromResult<IReadOnlyList<RadioEncoderFunction>>(
                RadioEncoderFunctions.All.Select(function => function with { Available = State.RadioConnected }).ToArray());

        public void SetState(RadioApiState state)
        {
            State = state;
            StateChanged?.Invoke(state);
        }
    }
}
