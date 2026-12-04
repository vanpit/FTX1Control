using System;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

internal static class Program
{
    private static async Task<int> Main(string[] args)
    {
        var endpoint = args.Length > 0 ? args[0] : "ws://127.0.0.1:18765/radio";
        using var client = new ClientWebSocket();
        using var sendGate = new SemaphoreSlim(1, 1);
        try
        {
            await client.ConnectAsync(new Uri(endpoint), CancellationToken.None);
            await SendAsync(client, sendGate, new
            {
                type = "hello",
                protocolVersion = "1.0",
                client = new { name = "FTX1Control manual test client", version = "1.0" }
            });
            Console.WriteLine(await ReceiveTextAsync(client));
            Console.WriteLine(await ReceiveTextAsync(client));

            var nextRequestId = 0;
            string NextRequestId() => $"manual-{Interlocked.Increment(ref nextRequestId)}";
            using var receiveStop = new CancellationTokenSource();
            using var heartbeatStop = new CancellationTokenSource();
            var receiveTask = ReceiveLoopAsync(client, receiveStop.Token);
            var heartbeatTask = SendHeartbeatLoopAsync(client, sendGate, NextRequestId, heartbeatStop.Token);
            Console.WriteLine("Commands: power <watts>, state, ping, quit");
            while (true)
            {
                var input = Console.ReadLine();
                if (input is null || input.Equals("quit", StringComparison.OrdinalIgnoreCase))
                {
                    break;
                }

                var parts = input.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                var requestId = NextRequestId();
                if (parts.Length == 2 && parts[0].Equals("power", StringComparison.OrdinalIgnoreCase)
                    && int.TryParse(parts[1], out var watts))
                {
                    await SendAsync(client, sendGate, new
                    {
                        type = "command",
                        protocolVersion = "1.0",
                        requestId,
                        command = "tx.power.set",
                        value = watts
                    });
                }
                else if (parts.Length == 1 && parts[0].Equals("state", StringComparison.OrdinalIgnoreCase))
                {
                    await SendAsync(client, sendGate, new { type = "get.state", protocolVersion = "1.0", requestId });
                }
                else if (parts.Length == 1 && parts[0].Equals("ping", StringComparison.OrdinalIgnoreCase))
                {
                    await SendAsync(client, sendGate, new { type = "ping", protocolVersion = "1.0", requestId });
                }
                else
                {
                    Console.WriteLine("Use: power <watts>, state, ping, or quit.");
                }
            }

            heartbeatStop.Cancel();
            if (client.State == WebSocketState.Open)
            {
                await sendGate.WaitAsync();
                try
                {
                    await client.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "Test client exiting.", CancellationToken.None);
                }
                finally
                {
                    sendGate.Release();
                }
            }

            try
            {
                await receiveTask.WaitAsync(TimeSpan.FromSeconds(5));
            }
            catch (TimeoutException)
            {
                receiveStop.Cancel();
                client.Abort();
                try
                {
                    await receiveTask;
                }
                catch (Exception exception) when (exception is OperationCanceledException or WebSocketException)
                {
                }
            }

            await heartbeatTask;
            return 0;
        }
        catch (Exception exception) when (exception is WebSocketException or UriFormatException or InvalidOperationException)
        {
            Console.Error.WriteLine($"Unable to use the radio WebSocket API: {exception.Message}");
            return 1;
        }
    }

    private static async Task ReceiveLoopAsync(ClientWebSocket client, CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            var message = await ReceiveTextAsync(client, cancellationToken);
            if (message is null)
            {
                return;
            }

            Console.WriteLine(message);
        }
    }

    private static async Task SendHeartbeatLoopAsync(
        ClientWebSocket client,
        SemaphoreSlim sendGate,
        Func<string> nextRequestId,
        CancellationToken cancellationToken)
    {
        try
        {
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(20));
            while (await timer.WaitForNextTickAsync(cancellationToken))
            {
                await SendAsync(client, sendGate, new
                {
                    type = "ping",
                    protocolVersion = "1.0",
                    requestId = nextRequestId()
                });
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (WebSocketException)
        {
        }
    }

    private static async Task<string?> ReceiveTextAsync(ClientWebSocket client, CancellationToken cancellationToken = default)
    {
        using var payload = new System.IO.MemoryStream();
        var buffer = new byte[4096];
        WebSocketReceiveResult result;
        do
        {
            result = await client.ReceiveAsync(new ArraySegment<byte>(buffer), cancellationToken);
            if (result.MessageType == WebSocketMessageType.Close)
            {
                return null;
            }

            payload.Write(buffer, 0, result.Count);
        }
        while (!result.EndOfMessage);

        return Encoding.UTF8.GetString(payload.ToArray());
    }

    private static async Task SendAsync(ClientWebSocket client, SemaphoreSlim sendGate, object message)
    {
        var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(message));
        await sendGate.WaitAsync();
        try
        {
            await client.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, CancellationToken.None);
        }
        finally
        {
            sendGate.Release();
        }
    }
}
