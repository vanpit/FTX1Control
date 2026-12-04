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

        var controller = new FakeRadioController(new RadioApiState(true, 20, 100));
        var port = GetAvailablePort();
        var server = new LocalWebSocketServer(controller, port);
        server.Start();

        using var first = await ConnectAsync(port, "test-client");
        await VerifyInitialState(first, 20);
        await VerifyCommandsAndStateChanges(first);
        await VerifyEncoderOverrideCommands(first, controller);
        await VerifyRadioPowerLimit(first, controller);

        using var second = await ConnectAsync(port, "second-client");
        await VerifyInitialState(second, 25);
        await VerifyMultipleClients(first, second, controller);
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

    private static async Task VerifyEncoderOverrideCommands(ClientWebSocket client, FakeRadioController controller)
    {
        await SendAsync(client,
            "{\"type\":\"get.encoderFunctions\",\"protocolVersion\":\"1.0\",\"requestId\":\"functions-1\"}");
        using (var functions = await ReceiveAsync(client))
        {
            Assert(functions.RootElement.GetProperty("success").GetBoolean(),
                "Encoder capability discovery failed.");
            Assert(functions.RootElement.GetProperty("data").GetProperty("functions").GetArrayLength() == 10,
                "Encoder capability discovery did not return all functions.");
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
    }

    private static async Task VerifyRadioPowerLimit(ClientWebSocket client, FakeRadioController controller)
    {
        controller.SetState(new RadioApiState(true, 25, 25));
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
        controller.SetState(new RadioApiState(true, 25, 100));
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

    private static async Task VerifyDisconnectedRadio(ClientWebSocket client, FakeRadioController controller)
    {
        controller.SetState(new RadioApiState(false, null, null));
        using (var stateChange = await ReceiveAsync(client))
        {
            Assert(GetString(stateChange.RootElement, "type") == "state.changed", "Radio disconnect was not broadcast.");
            Assert(!stateChange.RootElement.GetProperty("data").GetProperty("radioConnected").GetBoolean(),
                "Radio disconnect state was incorrect.");
        }

        await SendAsync(client,
            "{\"type\":\"command\",\"protocolVersion\":\"1.0\",\"requestId\":\"offline\",\"command\":\"tx.power.set\",\"value\":25}");
        using var response = await ReceiveAsync(client);
        Assert(GetString(response.RootElement, "error", "code") == "radio_disconnected",
            "Power command while disconnected was not rejected.");
        Assert(controller.State.TxPowerWatts is null, "A disconnected command changed radio state.");
        controller.SetState(new RadioApiState(true, 30, 100));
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
        public event Action<RadioApiState>? StateChanged;

        public RadioApiState State { get; private set; } = initialState;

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

        public Task<RadioApiCommandOutcome> SetEncoderOverrideAsync(string function)
        {
            if (!State.RadioConnected)
                return Task.FromResult(new RadioApiCommandOutcome(false, ErrorCode: "radio_disconnected", ErrorMessage: "No radio connection."));
            SetState(State with
            {
                Encoder = new RadioEncoderApiState(true, function, 3)
            });
            return Task.FromResult(new RadioApiCommandOutcome(true));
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
