using System;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using FTX1Control.Services;

internal static class LocalApiRetryChecks
{
    public static async Task RunAsync(Func<int, LocalWebSocketServer> createServer)
    {
        await VerifyRecovery(createServer);
        await VerifyCancelAndChange(createServer);
        Console.WriteLine("Local API retry checks passed.");
    }

    private static async Task VerifyRecovery(Func<int, LocalWebSocketServer> createServer)
    {
        var blocker = new TcpListener(IPAddress.Loopback, 0);
        blocker.Start();
        var port = ((IPEndPoint)blocker.LocalEndpoint).Port;
        var retry = new LocalApiRetry();
        var attempts = 0;
        var ready = new TaskCompletionSource<LocalWebSocketServer>(TaskCreationOptions.RunContinuationsAsynchronously);
        void Start(CancellationToken cancellation)
        {
            if (cancellation.IsCancellationRequested) return;
            Interlocked.Increment(ref attempts);
            var server = createServer(port);
            try
            {
                server.Start();
                ready.TrySetResult(server);
            }
            catch (HttpListenerException)
            {
                retry.Schedule(Start);
            }
        }

        try
        {
            Start(CancellationToken.None);
            Assert(Volatile.Read(ref attempts) == 1, "The occupied API port did not fail.");
            blocker.Stop();
            var server = await ready.Task.WaitAsync(TimeSpan.FromSeconds(6));
            await CheckConnection(port);
            retry.Cancel();
            await server.StopAsync();
            Assert(Volatile.Read(ref attempts) == 2, "Unexpected number of API start attempts.");
        }
        finally
        {
            retry.Cancel();
            blocker.Stop();
        }
    }

    private static async Task VerifyCancelAndChange(Func<int, LocalWebSocketServer> createServer)
    {
        var blocker = new TcpListener(IPAddress.Loopback, 0);
        blocker.Start();
        var port = ((IPEndPoint)blocker.LocalEndpoint).Port;
        var retry = new LocalApiRetry();
        var invoked = 0;
        var failed = false;
        try { createServer(port).Start(); }
        catch (HttpListenerException) { failed = true; }
        Assert(failed, "The cancellation test requires an occupied port.");
        retry.Schedule(_ => Interlocked.Increment(ref invoked));
        retry.Cancel();
        blocker.Stop();

        var next = new TcpListener(IPAddress.Loopback, 0);
        next.Start();
        var nextPort = ((IPEndPoint)next.LocalEndpoint).Port;
        next.Stop();
        var replacement = createServer(nextPort);
        replacement.Start();
        try
        {
            await CheckConnection(nextPort);
            await Task.Delay(3400);
            Assert(Volatile.Read(ref invoked) == 0, "A cancelled API retry ran after stop or configuration change.");
            var probe = new TcpListener(IPAddress.Loopback, port);
            probe.Start();
            probe.Stop();
        }
        finally
        {
            retry.Cancel();
            await replacement.StopAsync();
        }
    }

    private static async Task CheckConnection(int port)
    {
        using var client = new ClientWebSocket();
        await client.ConnectAsync(new Uri($"ws://127.0.0.1:{port}/radio"), CancellationToken.None);
        var hello = Encoding.UTF8.GetBytes("{\"type\":\"hello\",\"protocolVersion\":\"1.0\",\"client\":{\"name\":\"retry-test\"}}");
        await client.SendAsync(new ArraySegment<byte>(hello), WebSocketMessageType.Text, true, CancellationToken.None);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var buffer = new byte[16384];
        for (var message = 0; message < 2; message++)
        {
            WebSocketReceiveResult result;
            do { result = await client.ReceiveAsync(new ArraySegment<byte>(buffer), timeout.Token); }
            while (!result.EndOfMessage);
            Assert(result.MessageType == WebSocketMessageType.Text, "API did not complete its handshake.");
        }
        await client.CloseAsync(WebSocketCloseStatus.NormalClosure, "done", timeout.Token);
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }
}
