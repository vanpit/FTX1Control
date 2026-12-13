using System;
using System.Buffers;
using System.IO;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace FTX1Control.Services;

internal sealed record SdrConnectSettings(
    bool Enabled = false,
    string ExecutablePath = @"C:\Program Files\SDRplay\SDRconnect\SDRconnect_headless.exe",
    string Host = "127.0.0.1",
    int Port = 5454,
    bool AutoStart = true,
    bool StopOnExit = true,
    bool AutoReconnect = true,
    int ReceiveTimeoutMilliseconds = 3000);

internal sealed class SdrConnectSpectrumSource : IDisposable
{
    private readonly object _gate = new();
    private readonly CancellationTokenSource _dispose = new();
    private CancellationTokenSource? _run;
    private Task? _runTask;
    private SdrConnectSettings _settings = new();
    private ClientWebSocket? _socket;
    private long _centerFrequencyHz;
    private long _vfoFrequencyHz;
    private uint _sampleRateHz;
    private uint _sequence;
    private System.Diagnostics.Process? _ownedProcess;
    private bool _disposed;

    public event Action<FtxSpectrumFrame>? FrameReceived;
    public event Action? StateChanged;

    public bool IsConnected { get; private set; }
    public string LastError { get; private set; } = "";
    public string ApiVersion { get; private set; } = "";
    public string ActiveDevice { get; private set; } = "";
    public long CenterFrequencyHz => Interlocked.Read(ref _centerFrequencyHz);
    public long VfoFrequencyHz => Interlocked.Read(ref _vfoFrequencyHz);

    public void Configure(SdrConnectSettings settings)
    {
        if (_disposed)
            return;
        lock (_gate)
        {
            if (_settings == settings)
                return;
            _settings = settings;
        }
        if (!settings.Enabled)
        {
            _run?.Cancel();
            IsConnected = false;
            StateChanged?.Invoke();
            return;
        }
        Restart();
    }

    public void SetPanoramaCenter(long frequencyHz)
    {
        if (frequencyHz <= 0)
            return;
        Interlocked.Exchange(ref _centerFrequencyHz, frequencyHz);
        _ = SendPropertyAsync("device_center_frequency", frequencyHz.ToString(System.Globalization.CultureInfo.InvariantCulture));
    }

    public void SetVfoFrequency(long frequencyHz)
    {
        if (frequencyHz <= 0)
            return;
        if (Interlocked.Exchange(ref _vfoFrequencyHz, frequencyHz) == frequencyHz)
            return;
        _ = SendPropertyAsync("device_vfo_frequency", frequencyHz.ToString(System.Globalization.CultureInfo.InvariantCulture));
    }

    public void SetSampleRate(uint sampleRateHz)
    {
        if (sampleRateHz == 0)
            return;
        _sampleRateHz = sampleRateHz;
        _ = SendPropertyAsync("device_sample_rate", sampleRateHz.ToString(System.Globalization.CultureInfo.InvariantCulture));
    }

    public void SetDemodulator(SdrConnectMode mode)
    {
        _ = SendPropertyAsync("demodulator", mode == SdrConnectMode.Lsb ? "LSB" : "USB");
    }

    public void TestConnection() => Restart();

    private void Restart()
    {
        _run?.Cancel();
        _run?.Dispose();
        _run = CancellationTokenSource.CreateLinkedTokenSource(_dispose.Token);
        _runTask = RunAsync(_run.Token);
    }

    private async Task RunAsync(CancellationToken cancellation)
    {
        var delay = TimeSpan.FromSeconds(1);
        while (!cancellation.IsCancellationRequested)
        {
            try
            {
                if (_settings.AutoStart)
                    await EnsureHeadlessAsync(cancellation).ConfigureAwait(false);

                await ConnectAsync(cancellation).ConfigureAwait(false);
                delay = TimeSpan.FromSeconds(1);
            }
            catch (Exception exception) when (!cancellation.IsCancellationRequested)
            {
                SetError(exception.Message);
                IsConnected = false;
                StateChanged?.Invoke();
                if (!_settings.AutoReconnect)
                    return;
            }

            if (!cancellation.IsCancellationRequested)
            {
                try { await Task.Delay(delay, cancellation).ConfigureAwait(false); }
                catch (OperationCanceledException) { break; }
                delay = delay < TimeSpan.FromSeconds(15) ? delay + TimeSpan.FromSeconds(1) : delay;
            }
        }
    }

    private async Task EnsureHeadlessAsync(CancellationToken cancellation)
    {
        if (await TryProbeAsync(cancellation).ConfigureAwait(false))
            return;
        if (!File.Exists(_settings.ExecutablePath))
        {
            SetError("Nie znaleziono programu SDRconnect Headless.");
            return;
        }

        var startInfo = new System.Diagnostics.ProcessStartInfo
        {
            FileName = _settings.ExecutablePath,
            Arguments = $"--websocket_port={_settings.Port}",
            UseShellExecute = false,
            CreateNoWindow = true,
            WindowStyle = System.Diagnostics.ProcessWindowStyle.Hidden
        };
        var process = System.Diagnostics.Process.Start(startInfo)
            ?? throw new InvalidOperationException("Nie udało się uruchomić SDRconnect Headless.");
        _ownedProcess = process;
        await Task.Delay(500, cancellation).ConfigureAwait(false);
        if (process.HasExited)
            throw new InvalidOperationException($"SDRconnect Headless zakończył działanie: {process.ExitCode}");
    }

    private async Task<bool> TryProbeAsync(CancellationToken cancellation)
    {
        using var socket = new ClientWebSocket();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        timeout.CancelAfter(750);
        try
        {
            await socket.ConnectAsync(new Uri($"ws://{_settings.Host}:{_settings.Port}"), timeout.Token).ConfigureAwait(false);
            return true;
        }
        catch (Exception exception) when (exception is WebSocketException or OperationCanceledException)
        {
            return false;
        }
    }

    private async Task ConnectAsync(CancellationToken cancellation)
    {
        _socket?.Dispose();
        _socket = new ClientWebSocket();
        await _socket.ConnectAsync(new Uri($"ws://{_settings.Host}:{_settings.Port}"), cancellation).ConfigureAwait(false);
        IsConnected = true;
        SetError("");
        StateChanged?.Invoke();

        await SendTextAsync("{\"event_type\":\"get_property\",\"property\":\"api_version\",\"device\":\"primary\"}", cancellation).ConfigureAwait(false);
        await SendTextAsync("{\"event_type\":\"get_property\",\"property\":\"device_sample_rate\",\"device\":\"primary\"}", cancellation).ConfigureAwait(false);
        await SendTextAsync("{\"event_type\":\"get_property\",\"property\":\"valid_devices\",\"device\":\"primary\"}", cancellation).ConfigureAwait(false);
        await SendTextAsync("{\"event_type\":\"spectrum_enable\",\"value\":\"true\"}", cancellation).ConfigureAwait(false);

        await ReceiveLoopAsync(cancellation).ConfigureAwait(false);
    }

    private async Task SendPropertyAsync(string property, string value)
    {
        if (_socket?.State != WebSocketState.Open)
            return;
        var json = JsonSerializer.Serialize(new
        {
            event_type = "set_property",
            property,
            value,
            device = "primary"
        });
        try
        {
            await SendTextAsync(json, _dispose.Token).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            SetError(exception.Message);
        }
    }

    private async Task SendTextAsync(string json, CancellationToken cancellation)
    {
        var socket = _socket;
        if (socket?.State != WebSocketState.Open)
            return;
        var bytes = Encoding.UTF8.GetBytes(json);
        await socket.SendAsync(bytes, WebSocketMessageType.Text, true, cancellation).ConfigureAwait(false);
    }

    private async Task ReceiveLoopAsync(CancellationToken cancellation)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(131072);
        try
        {
            while (!cancellation.IsCancellationRequested && _socket?.State == WebSocketState.Open)
            {
                using var message = new MemoryStream();
                WebSocketReceiveResult result;
                do
                {
                    result = await _socket.ReceiveAsync(buffer, cancellation).ConfigureAwait(false);
                    if (result.Count > 0)
                        await message.WriteAsync(buffer.AsMemory(0, result.Count), cancellation).ConfigureAwait(false);
                } while (!result.EndOfMessage);

                if (result.MessageType == WebSocketMessageType.Close)
                    break;
                var payload = message.ToArray();
                if (result.MessageType == WebSocketMessageType.Text)
                    ProcessText(payload);
                else if (result.MessageType == WebSocketMessageType.Binary)
                    ProcessBinary(payload);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
            IsConnected = false;
            StateChanged?.Invoke();
        }
    }

    private void ProcessText(byte[] payload)
    {
        try
        {
            using var json = JsonDocument.Parse(payload);
            var root = json.RootElement;
            if (!root.TryGetProperty("property", out var propertyElement))
                return;
            var property = propertyElement.GetString();
            var value = root.TryGetProperty("value", out var valueElement) ? valueElement.GetString() : null;
            if (property == "api_version") ApiVersion = value ?? "";
            else if (property == "active_device") ActiveDevice = value ?? "";
            else if (property == "valid_devices") ActiveDevice = value ?? ActiveDevice;
            else if (property == "device_center_frequency" && long.TryParse(value, out var center))
                Interlocked.Exchange(ref _centerFrequencyHz, center);
            else if (property == "device_vfo_frequency" && long.TryParse(value, out var vfo))
                Interlocked.Exchange(ref _vfoFrequencyHz, vfo);
            else if (property == "device_sample_rate" && uint.TryParse(value, out var rate))
                _sampleRateHz = rate;
            StateChanged?.Invoke();
        }
        catch (JsonException exception)
        {
            SetError(exception.Message);
        }
    }

    private void ProcessBinary(byte[] payload)
    {
        if (payload.Length < 3)
            return;
        var streamType = BitConverter.ToUInt16(payload, 0);
        if (streamType != 0x0003)
            return;
        var sampleRate = _sampleRateHz != 0 ? _sampleRateHz : 2_048_000u;
        var center = (ulong)Math.Max(0, Interlocked.Read(ref _centerFrequencyHz));
        if (center == 0)
            return;
        var bins = payload.Length - 2;
        var frame = new FtxSpectrumFrame(
            1,
            1,
            ++_sequence,
            0x53524443,
            (ulong)(DateTime.UtcNow.Ticks - DateTime.UnixEpoch.Ticks) / 10,
            center,
            sampleRate,
            (ushort)bins,
            payload.AsSpan(2).ToArray(),
            true);
        FrameReceived?.Invoke(frame);
    }

    private void SetError(string error)
    {
        lock (_gate)
            LastError = error;
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _run?.Cancel();
        _socket?.Dispose();
        if (_settings.StopOnExit && _ownedProcess is { } process && !process.HasExited)
        {
            try { process.CloseMainWindow(); }
            catch { }
            if (!process.WaitForExit(2000))
            {
                try { process.Kill(true); }
                catch { }
            }
        }
        _run?.Dispose();
        _dispose.Dispose();
    }
}
