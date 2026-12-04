using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace FTX1Control.Services;

internal sealed class LocalWebSocketServer
{
    private const int MaximumClients = 32;
    private static readonly TimeSpan ClientHeartbeatTimeout = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan ClientHandshakeTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan HeartbeatCheckInterval = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan CloseTimeout = TimeSpan.FromSeconds(2);
    private readonly IRadioApiController _controller;
    private readonly int _port;
    private readonly HttpListener _listener = new();
    private readonly CancellationTokenSource _stop = new();
    private readonly SemaphoreSlim _clientSlots = new(MaximumClients, MaximumClients);
    private readonly ConcurrentDictionary<Guid, ClientConnection> _clients = new();
    private readonly ConcurrentDictionary<Guid, Task> _connectionTasks = new();
    private readonly SemaphoreSlim _stateGate = new(1, 1);
    private Task? _acceptLoop;
    private RadioApiState? _lastState;
    private bool _started;
    private volatile bool _stopped;

    public LocalWebSocketServer(IRadioApiController controller, int port)
    {
        _controller = controller;
        _port = port;
    }

    public event Action<int>? ClientCountChanged;

    public int ClientCount => _clients.Count;

    public string Address => $"ws://127.0.0.1:{_port}/radio";

    public void Start()
    {
        if (_started || _stopped)
        {
            throw new InvalidOperationException("The local WebSocket server cannot be started in its current state.");
        }

        _listener.Prefixes.Add($"http://127.0.0.1:{_port}/");
        try
        {
            _listener.Start();
            _controller.StateChanged += OnStateChanged;
            _started = true;
            _acceptLoop = AcceptLoopAsync(_stop.Token);
            Trace.TraceInformation($"Local radio WebSocket API started at {Address}.");
        }
        catch
        {
            _listener.Close();
            _stopped = true;
            throw;
        }
    }

    public async Task StopAsync()
    {
        if (_stopped)
        {
            return;
        }

        _stopped = true;
        _controller.StateChanged -= OnStateChanged;
        var clients = _clients.Values.ToArray();
        await Task.WhenAll(Array.ConvertAll(clients, client => client.CloseAsync()));
        if (_listener.IsListening)
        {
            _listener.Stop();
        }

        _stop.Cancel();

        if (_acceptLoop is not null)
        {
            await ObserveShutdownTaskAsync(_acceptLoop);
        }

        var connectionTasks = _connectionTasks.Values.ToArray();
        await ObserveShutdownTaskAsync(Task.WhenAll(connectionTasks));

        _listener.Close();
        Trace.TraceInformation("Local radio WebSocket API stopped.");
    }

    private async Task AcceptLoopAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            HttpListenerContext context;
            try
            {
                context = await _listener.GetContextAsync().WaitAsync(cancellationToken);
            }
            catch (Exception exception) when ((_stopped || cancellationToken.IsCancellationRequested)
                && (exception is OperationCanceledException or HttpListenerException or ObjectDisposedException or InvalidOperationException))
            {
                return;
            }

            var id = Guid.NewGuid();
            var task = HandleContextAsync(id, context, cancellationToken);
            _connectionTasks[id] = task;
            _ = task.ContinueWith(
                completedTask => _connectionTasks.TryRemove(id, out var removedTask),
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }
    }

    private async Task HandleContextAsync(Guid id, HttpListenerContext context, CancellationToken serverCancellation)
    {
        ClientConnection? client = null;
        string? connectedClientName = null;
        var clientSlotReserved = false;
        try
        {
            if (_stopped)
            {
                context.Response.StatusCode = (int)HttpStatusCode.ServiceUnavailable;
                context.Response.Close();
                return;
            }

            if (context.Request.HttpMethod != "GET"
                || !string.Equals(context.Request.Url?.AbsolutePath, "/radio", StringComparison.Ordinal)
                || !context.Request.IsWebSocketRequest)
            {
                context.Response.StatusCode = (int)HttpStatusCode.NotFound;
                context.Response.Close();
                return;
            }

            if (!IsAllowedOrigin(context.Request.Headers["Origin"]))
            {
                context.Response.StatusCode = (int)HttpStatusCode.Forbidden;
                context.Response.Close();
                Trace.TraceWarning("Rejected local radio API connection with a non-loopback origin.");
                return;
            }

            if (!await _clientSlots.WaitAsync(0, serverCancellation))
            {
                context.Response.StatusCode = (int)HttpStatusCode.ServiceUnavailable;
                context.Response.Close();
                return;
            }

            clientSlotReserved = true;
            var socketContext = await context.AcceptWebSocketAsync(null, 4096, TimeSpan.FromSeconds(30));
            client = new ClientConnection(id, socketContext.WebSocket);
            using var handshakeTimeout = CancellationTokenSource.CreateLinkedTokenSource(serverCancellation);
            handshakeTimeout.CancelAfter(ClientHandshakeTimeout);
            var firstMessage = await ReceiveMessageAsync(client.Socket, handshakeTimeout.Token);
            if (firstMessage.MessageType != WebSocketMessageType.Text)
            {
                await RejectHandshakeAsync(client, null, "invalid_message", "The first message must be a text hello message.");
                return;
            }

            string hello;
            try
            {
                hello = new UTF8Encoding(false, true).GetString(firstMessage.Payload);
            }
            catch (DecoderFallbackException)
            {
                await RejectHandshakeAsync(client, null, "invalid_message", "The hello message is not valid UTF-8.");
                return;
            }

            if (!RadioApiProtocol.TryReadHello(hello, out var clientName, out var errorCode, out var errorMessage))
            {
                await RejectHandshakeAsync(client, null, errorCode!, errorMessage!);
                return;
            }

            connectedClientName = clientName;
            await _stateGate.WaitAsync(serverCancellation);
            try
            {
                var state = await _controller.GetStateAsync();
                await client.SendAsync(RadioApiProtocol.CreateHelloAck(Guid.NewGuid()), serverCancellation);
                await client.SendAsync(RadioApiProtocol.CreateState(state), serverCancellation);
                _lastState = state;
                if (!_clients.TryAdd(id, client))
                {
                    throw new InvalidOperationException("Unable to register the local API client.");
                }

                clientSlotReserved = false;
            }
            finally
            {
                _stateGate.Release();
            }

            Trace.TraceInformation($"Local radio API client connected: {clientName} ({id}).");
            ClientCountChanged?.Invoke(_clients.Count);
            await RunClientAsync(client, serverCancellation);
        }
        catch (Exception exception) when (IsExpectedConnectionEnd(exception, serverCancellation)) { }
        catch (Exception exception)
        {
            Trace.TraceError($"Local radio API client {id} failed: {exception}");
        }
        finally
        {
            if (client is not null)
            {
                var wasConnected = _clients.TryRemove(id, out _);
                client.Abort();
                client.Dispose();
                if (wasConnected)
                {
                    _clientSlots.Release();
                    Trace.TraceInformation($"Local radio API client disconnected: {connectedClientName ?? id.ToString()}.");
                    ClientCountChanged?.Invoke(_clients.Count);
                }
            }

            if (clientSlotReserved)
            {
                _clientSlots.Release();
            }
        }
    }

    private async Task RunClientAsync(ClientConnection client, CancellationToken serverCancellation)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(serverCancellation);
        var receiveTask = ReceiveClientMessagesAsync(client, lifetime.Token);
        var heartbeatTask = WatchHeartbeatAsync(client, lifetime.Token);
        await Task.WhenAny(receiveTask, heartbeatTask);
        lifetime.Cancel();
        client.Abort();
        await ObserveShutdownTaskAsync(Task.WhenAll(receiveTask, heartbeatTask));
    }

    private async Task ReceiveClientMessagesAsync(ClientConnection client, CancellationToken cancellationToken)
    {
        var invalidMessageCount = 0;
        while (!cancellationToken.IsCancellationRequested && client.Socket.State == WebSocketState.Open)
        {
            var message = await ReceiveMessageAsync(client.Socket, cancellationToken);
            if (message.MessageType == WebSocketMessageType.Close)
            {
                if (client.Socket.State == WebSocketState.CloseReceived)
                {
                    await client.Socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "Connection closed.", cancellationToken);
                }

                client.MarkCloseReceived();
                return;
            }

            if (message.MessageType != WebSocketMessageType.Text)
            {
                Trace.TraceWarning("Rejected a non-text local radio API message.");
                await client.SendAsync(
                    RadioApiProtocol.CreateResponse(null, "invalid_message", "Only UTF-8 JSON text messages are supported."),
                    cancellationToken);
                if (++invalidMessageCount >= 3)
                {
                    return;
                }

                continue;
            }

            string json;
            try
            {
                json = new UTF8Encoding(false, true).GetString(message.Payload);
            }
            catch (DecoderFallbackException)
            {
                Trace.TraceWarning("Rejected a local radio API message containing invalid UTF-8.");
                await client.SendAsync(
                    RadioApiProtocol.CreateResponse(null, "invalid_message", "The message is not valid UTF-8."),
                    cancellationToken);
                if (++invalidMessageCount >= 3)
                {
                    return;
                }

                continue;
            }

            RadioApiRequestResult result;
            try
            {
                result = await RadioApiProtocol.HandleRequestAsync(
                    json, _controller, client.PendingRequests.ContainsKey);
            }
            catch (Exception exception)
            {
                Trace.TraceError($"Local radio API request handling failed: {exception}");
                result = new RadioApiRequestResult(
                    RadioApiProtocol.CreateResponse(null, "radio_communication_error", "The application could not process the request."));
            }

            if (result.RequestId is null && result.Completion is null)
            {
                invalidMessageCount++;
                Trace.TraceWarning("Rejected a malformed local radio API message.");
                if (invalidMessageCount >= 3)
                {
                    return;
                }
            }
            else
            {
                invalidMessageCount = 0;
                client.MarkMessageReceived();
            }

            if (result.Response is not null)
            {
                await client.SendAsync(result.Response, cancellationToken);
            }

            if (result.Completion is not null && result.RequestId is not null)
            {
                if (!client.PendingRequests.TryAdd(result.RequestId, 0))
                {
                    await client.SendAsync(
                        RadioApiProtocol.CreateResponse(result.RequestId, "invalid_request", "requestId is already in use."),
                        cancellationToken);
                    continue;
                }

                _ = CompleteCommandAsync(client, result.RequestId, result.Completion);
            }
        }
    }

    private async Task CompleteCommandAsync(
        ClientConnection client,
        string requestId,
        Task<RadioApiCommandOutcome> completion)
    {
        try
        {
            var outcome = await completion;
            if (!outcome.Success)
            {
                Trace.TraceWarning($"Local radio API command {requestId} failed ({outcome.ErrorCode}): {outcome.ErrorMessage}");
            }

            if (client.Socket.State == WebSocketState.Open)
            {
                await client.SendAsync(RadioApiProtocol.CreateResponse(requestId, outcome), CancellationToken.None);
            }
        }
        catch (Exception exception) when (IsExpectedConnectionEnd(exception, CancellationToken.None))
        {
        }
        catch (Exception exception)
        {
            Trace.TraceError($"Local radio API command {requestId} failed: {exception}");
            try
            {
                await client.SendAsync(
                    RadioApiProtocol.CreateResponse(requestId,
                        new RadioApiCommandOutcome(false, ErrorCode: "radio_communication_error",
                            ErrorMessage: "The application could not complete the command.")),
                    CancellationToken.None);
            }
            catch (Exception sendException) when (IsExpectedConnectionEnd(sendException, CancellationToken.None))
            {
            }
        }
        finally
        {
            client.PendingRequests.TryRemove(requestId, out _);
        }
    }

    private async Task WatchHeartbeatAsync(ClientConnection client, CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            await Task.Delay(HeartbeatCheckInterval, cancellationToken);
            if (DateTimeOffset.UtcNow - client.LastMessageAt > ClientHeartbeatTimeout)
            {
                Trace.TraceWarning($"Closing local radio API client {client.Id} after heartbeat timeout.");
                return;
            }
        }
    }

    private async Task BroadcastStateChangedAsync(RadioApiState state)
    {
        var acquired = false;
        try
        {
            await _stateGate.WaitAsync();
            acquired = true;
            if (_stopped)
            {
                return;
            }

            if (_lastState is not { } previous)
            {
                _lastState = state;
                return;
            }

            var message = RadioApiProtocol.CreateStateChanged(previous, state);
            _lastState = state;
            if (message is null)
            {
                return;
            }

            var sends = new Task[_clients.Count];
            var index = 0;
            foreach (var client in _clients.Values)
            {
                sends[index++] = SendStateChangedAsync(client, message);
            }

            await Task.WhenAll(sends);
        }
        catch (ObjectDisposedException)
        {
        }
        catch (Exception exception)
        {
            Trace.TraceError($"Unable to publish local radio API state: {exception}");
        }
        finally
        {
            if (acquired)
            {
                _stateGate.Release();
            }
        }
    }

    private static async Task SendStateChangedAsync(ClientConnection client, object message)
    {
        try
        {
            await client.SendAsync(message, CancellationToken.None);
        }
        catch (Exception exception) when (IsExpectedConnectionEnd(exception, CancellationToken.None))
        {
            client.Abort();
        }
    }

    private void OnStateChanged(RadioApiState state) => _ = BroadcastStateChangedAsync(state);

    private static async Task RejectHandshakeAsync(
        ClientConnection client,
        string? requestId,
        string code,
        string message)
    {
        Trace.TraceWarning($"Rejected local radio API handshake: {code}.");
        try
        {
            await client.SendAsync(RadioApiProtocol.CreateResponse(requestId, code, message), CancellationToken.None);
            using var closeTimeout = new CancellationTokenSource(CloseTimeout);
            await client.Socket.CloseOutputAsync(WebSocketCloseStatus.PolicyViolation, message, closeTimeout.Token);
        }
        catch (Exception exception) when (IsExpectedConnectionEnd(exception, CancellationToken.None))
        {
        }
    }

    private static async Task<(WebSocketMessageType MessageType, byte[] Payload)> ReceiveMessageAsync(
        WebSocket socket,
        CancellationToken cancellationToken)
    {
        using var payload = new MemoryStream();
        var buffer = new byte[4096];
        WebSocketReceiveResult result;
        do
        {
            result = await socket.ReceiveAsync(new ArraySegment<byte>(buffer), cancellationToken);
            if (result.MessageType == WebSocketMessageType.Close)
            {
                return (WebSocketMessageType.Close, Array.Empty<byte>());
            }

            if (payload.Length + result.Count > RadioApiProtocol.MaximumMessageBytes)
            {
                throw new InvalidDataException("Local radio API message exceeds the 16 KiB limit.");
            }

            payload.Write(buffer, 0, result.Count);
        }
        while (!result.EndOfMessage);

        return (result.MessageType, payload.ToArray());
    }

    private static bool IsAllowedOrigin(string? origin)
    {
        if (string.IsNullOrEmpty(origin))
        {
            return true;
        }

        return Uri.TryCreate(origin, UriKind.Absolute, out var uri)
            && (uri.Scheme is "http" or "https")
            && (string.Equals(uri.Host, "localhost", StringComparison.OrdinalIgnoreCase)
                || IPAddress.TryParse(uri.Host, out var address) && IPAddress.IsLoopback(address));
    }

    private static bool IsExpectedConnectionEnd(Exception exception, CancellationToken cancellationToken) =>
        exception is WebSocketException or HttpListenerException or IOException or ObjectDisposedException
            or OperationCanceledException or InvalidOperationException
        || cancellationToken.IsCancellationRequested;

    private static async Task ObserveShutdownTaskAsync(Task task)
    {
        try
        {
            await task.WaitAsync(CloseTimeout + CloseTimeout);
        }
        catch (Exception exception) when (exception is OperationCanceledException or TimeoutException
            or WebSocketException or HttpListenerException or IOException or ObjectDisposedException)
        {
        }
    }

    private sealed class ClientConnection(Guid id, WebSocket socket) : IDisposable
    {
        private readonly SemaphoreSlim _sendGate = new(1, 1);
        private readonly TaskCompletionSource _closeReceived = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Guid Id { get; } = id;
        public WebSocket Socket { get; } = socket;
        public ConcurrentDictionary<string, byte> PendingRequests { get; } = new(StringComparer.Ordinal);
        private long _lastMessageUtcTicks = DateTimeOffset.UtcNow.UtcDateTime.Ticks;
        public DateTimeOffset LastMessageAt => new(Interlocked.Read(ref _lastMessageUtcTicks), TimeSpan.Zero);

        public async Task SendAsync(object message, CancellationToken cancellationToken) =>
            await SendAsync(RadioApiProtocol.Serialize(message), cancellationToken);

        public async Task SendAsync(string json, CancellationToken cancellationToken)
        {
            var bytes = Encoding.UTF8.GetBytes(json);
            if (bytes.Length > RadioApiProtocol.MaximumMessageBytes)
            {
                throw new InvalidDataException("Local radio API server message exceeds the 16 KiB limit.");
            }

            await _sendGate.WaitAsync(cancellationToken);
            try
            {
                if (Socket.State != WebSocketState.Open)
                {
                    throw new WebSocketException("The WebSocket connection is not open.");
                }

                await Socket.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, cancellationToken);
            }
            finally
            {
                _sendGate.Release();
            }
        }

        public void MarkMessageReceived() =>
            Interlocked.Exchange(ref _lastMessageUtcTicks, DateTimeOffset.UtcNow.UtcDateTime.Ticks);

        public async Task CloseAsync()
        {
            try
            {
                using var timeout = new CancellationTokenSource(CloseTimeout);
                await _sendGate.WaitAsync(timeout.Token);
                try
                {
                    if (Socket.State == WebSocketState.Open)
                    {
                        await Socket.CloseOutputAsync(WebSocketCloseStatus.EndpointUnavailable, "Application is shutting down.", timeout.Token);
                    }
                }
                finally
                {
                    _sendGate.Release();
                }

                await _closeReceived.Task.WaitAsync(timeout.Token);
            }
            catch (Exception exception) when (IsExpectedConnectionEnd(exception, CancellationToken.None))
            {
            }
            finally
            {
                Socket.Abort();
            }
        }

        public void MarkCloseReceived() => _closeReceived.TrySetResult();

        public void Abort() => Socket.Abort();

        public void Dispose()
        {
            Socket.Dispose();
            _sendGate.Dispose();
        }
    }
}
