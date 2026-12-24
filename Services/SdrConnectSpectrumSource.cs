using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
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
    int ReceiveTimeoutMilliseconds = 3000,
    int FftSize = SdrConnectIqSpectrum.DefaultFftSize,
    int FftFramesPerSecond = SdrConnectIqSpectrum.DefaultFramesPerSecond,
    string Rx2AudioDeviceId = "",
    int Rx2VolumePercent = 75,
    bool? AudioMuted = null,
    int? AudioVolumePercent = null,
    string HfAntenna = "",
    string SixMeterAntenna = "",
    string VhfUhfAntenna = "");

internal sealed class SdrConnectSpectrumSource : IDisposable
{
    private readonly object _gate = new();
    private readonly object _iqGate = new();
    private readonly CancellationTokenSource _dispose = new();
    private readonly SemaphoreSlim _sendGate = new(1, 1);
    private readonly SemaphoreSlim _fftWake = new(0, 1);
    private readonly LatestValueCommandPump _propertyCommands;
    private SdrConnectIqSpectrum _iqSpectrum = new();
    private CancellationTokenSource? _run;
    private Task? _runTask;
    private SdrConnectSettings _settings = new();
    private ClientWebSocket? _socket;
    private long _centerFrequencyHz;
    private long _vfoFrequencyHz;
    private long _requestedCenterHz;
    private long _requestedVfoHz;
    private uint _requestedSampleRateHz;
    private uint _sampleRateHz;
    private string? _requestedDemodulator;
    private string _requestedAntenna = "";
    private string[] _validAntennas = [];
    private string _antennaError = "";
    private double? _spectrumBase;
    private double? _spectrumReference;
    private bool _started;
    private bool _deviceSelected;
    private int _audioMute = -1;
    private int _audioVolume = -1;
    private bool? _savedAudioMute;
    private int? _savedAudioVolumePercent;
    private long _lastFrameTimestamp;
    private long _rateWindowTimestamp;
    private int _rateWindowFrames;
    private double _recentFrameRate;
    private long _frameCount;
    private long _rejectedFrames;
    private int _binCount;
    private long _lastStatusTimestamp;
    private long _lastFineSpectrumTimestamp;
    private long _iqWindowClockOrigin;
    private long _iqWindowEnd;
    private long _iqRateWindowTimestamp;
    private long _iqWindowSamples;
    private int _iqWindowPackets;
    private double _iqPacketsPerSecond;
    private double _iqSamplesPerSecond;
    private long _lastIqTimestamp;
    private long _fftRateWindowTimestamp;
    private int _fftWindowCount;
    private double _fftCalculationsPerSecond;
    private double _iqToFftMilliseconds;
    private bool _usingFineSpectrum;
    private static int _nextStreamId;
    private uint _streamId;
    private uint _sequence;
    private System.Diagnostics.Process? _ownedProcess;
    private bool _disposed;
    private int _spectrumProcessingEnabled = 1;

    public SdrConnectSpectrumSource()
    {
        _propertyCommands = new LatestValueCommandPump(SendPropertyAsync);
    }

    public event Action<FtxSpectrumFrame>? FrameReceived;
    public event Action? StateChanged;
    public event Action? AudioStateChanged;
    public event Action<byte[], int, int, long, uint>? IqSamplesReceived;

    public bool IsConnected { get; private set; }
    public bool StartingProcess { get; private set; }
    public string LastError { get; private set; } = "";
    public string ApiVersion { get; private set; } = "";
    public string ActiveDevice { get; private set; } = "";
    public bool Started => _started;
    internal Task? TransitionTask => _runTask;
    public bool DeviceSelected => _deviceSelected;
    public bool CanControl { get; private set; }
    public string[] ValidAntennas => Volatile.Read(ref _validAntennas);
    public string AntennaError => Volatile.Read(ref _antennaError);
    public bool? AudioMute => Volatile.Read(ref _audioMute) switch { 0 => false, 1 => true, _ => null };
    public int? AudioVolumePercent => Volatile.Read(ref _audioVolume) is var value && value >= 0 ? value : null;
    public bool HasCurrentData => Interlocked.Read(ref _lastFrameTimestamp) is var timestamp
        && timestamp != 0 && Stopwatch.GetElapsedTime(timestamp).TotalMilliseconds <= _settings.ReceiveTimeoutMilliseconds;
    internal bool HasCurrentIqData => Interlocked.Read(ref _lastIqTimestamp) is var timestamp
        && timestamp != 0 && Stopwatch.GetElapsedTime(timestamp).TotalMilliseconds <= _settings.ReceiveTimeoutMilliseconds;
    public int BinCount => _binCount;
    public long RejectedFrames => Interlocked.Read(ref _rejectedFrames);
    public long FrameCount => Interlocked.Read(ref _frameCount);
    public long SkippedFftWindows => _iqSpectrum.SkippedWindows;
    public double FftCalculationMilliseconds => _iqSpectrum.LastCalculationMilliseconds;
    public double IqBufferLagMilliseconds => _iqSpectrum.LastInputLagMilliseconds;
    public double IqToFftMilliseconds => IsRecent(Interlocked.Read(ref _lastFineSpectrumTimestamp))
        ? Volatile.Read(ref _iqToFftMilliseconds) : 0;
    public double IqPacketsPerSecond => IsRecent(Interlocked.Read(ref _lastIqTimestamp)) ? Volatile.Read(ref _iqPacketsPerSecond) : 0;
    public double IqSamplesPerSecond => IsRecent(Interlocked.Read(ref _lastIqTimestamp)) ? Volatile.Read(ref _iqSamplesPerSecond) : 0;
    public double FftCalculationsPerSecond => IsRecent(Interlocked.Read(ref _lastFineSpectrumTimestamp)) ? Volatile.Read(ref _fftCalculationsPerSecond) : 0;
    private static bool IsRecent(long timestamp) => timestamp != 0 && Stopwatch.GetElapsedTime(timestamp).TotalSeconds <= 2;
    public double FrameRate => Interlocked.Read(ref _lastFrameTimestamp) is var timestamp
        && timestamp != 0 && Stopwatch.GetElapsedTime(timestamp).TotalSeconds <= 1
            ? Volatile.Read(ref _recentFrameRate) : 0;
    public double FrameAgeSeconds => _lastFrameTimestamp == 0 ? double.PositiveInfinity
        : Stopwatch.GetElapsedTime(_lastFrameTimestamp).TotalSeconds;
    public uint SampleRateHz => _sampleRateHz;
    public long CenterFrequencyHz => Interlocked.Read(ref _centerFrequencyHz);
    public long VfoFrequencyHz => Interlocked.Read(ref _vfoFrequencyHz);

    public void Configure(SdrConnectSettings settings, bool? stopOwnedOnDisable = null)
    {
        if (_disposed)
            return;
        if (settings.FftSize is not (8192 or 16384 or 32768))
            throw new ArgumentOutOfRangeException(nameof(settings), "Unsupported SDRconnect FFT size.");
        if (settings.FftFramesPerSecond is not (15 or 25 or 30 or 40 or 50 or 60))
            throw new ArgumentOutOfRangeException(nameof(settings), "Unsupported SDRconnect FFT rate.");
        lock (_gate)
        {
            if (_settings == settings && stopOwnedOnDisable != true)
                return;
            _settings = settings;
        }
        Restart(stopOwnedOnDisable);
    }

    public void SetPanoramaCenter(long frequencyHz)
    {
        if (frequencyHz <= 0)
            return;
        if (Interlocked.Exchange(ref _requestedCenterHz, frequencyHz) == frequencyHz)
            return;
        _propertyCommands.Enqueue("device_center_frequency", frequencyHz.ToString(CultureInfo.InvariantCulture));
    }

    public void SetVfoFrequency(long frequencyHz)
    {
        if (frequencyHz <= 0)
            return;
        if (Interlocked.Exchange(ref _requestedVfoHz, frequencyHz) == frequencyHz)
            return;
        _propertyCommands.Enqueue("device_vfo_frequency", frequencyHz.ToString(CultureInfo.InvariantCulture));
    }

    public void SetSampleRate(uint sampleRateHz)
    {
        if (sampleRateHz == 0)
            return;
        if (Interlocked.Exchange(ref _requestedSampleRateHz, sampleRateHz) == sampleRateHz)
            return;
        _propertyCommands.Enqueue("device_sample_rate", sampleRateHz.ToString(CultureInfo.InvariantCulture));
    }

    public void SetDemodulator(SdrConnectMode mode)
    {
        var value = mode == SdrConnectMode.Lsb ? "LSB" : "USB";
        if (Interlocked.Exchange(ref _requestedDemodulator, value) == value)
            return;
        _propertyCommands.Enqueue("demodulator", value);
    }

    public void SetAntennaPreset(string antenna)
    {
        lock (_gate)
        {
            if (_requestedAntenna == antenna)
                return;
            _requestedAntenna = antenna;
            ApplyAntennaPreset();
        }
    }

    private void ApplyAntennaPreset()
    {
        var antenna = _requestedAntenna;
        var antennas = ValidAntennas;
        var error = antenna.Length > 0 && antennas.Length > 0 && !antennas.Contains(antenna, StringComparer.Ordinal)
            ? antenna : "";
        Volatile.Write(ref _antennaError, error);
        if (_started && antenna.Length > 0 && error.Length == 0)
            _propertyCommands.Enqueue("active_antenna", antenna);
    }

    internal void InitializeAudioSettings(bool? muted, int? volume)
    {
        if (volume is int value)
            _ = ToDeviceAudioVolume(value);
        lock (_gate)
        {
            _savedAudioMute = muted;
            _savedAudioVolumePercent = volume;
        }
    }

    public void SetAudioMute(bool muted)
    {
        lock (_gate)
        {
            _savedAudioMute = muted;
            _propertyCommands.Enqueue("audio_mute", muted ? "true" : "false");
        }
    }

    public void SetAudioVolumePercent(int volume)
    {
        var deviceVolume = ToDeviceAudioVolume(volume);
        lock (_gate)
        {
            _savedAudioVolumePercent = volume;
            _propertyCommands.Enqueue("audio_volume_percent", deviceVolume.ToString(CultureInfo.InvariantCulture));
        }
    }

    internal static int ToDeviceAudioVolume(int volume)
    {
        if (volume is < 0 or > 100)
            throw new ArgumentOutOfRangeException(nameof(volume));
        return (int)Math.Round(volume / 2d, MidpointRounding.AwayFromZero);
    }

    public void TestConnection() => Restart();

    internal void SetSpectrumProcessingEnabled(bool enabled)
    {
        lock (_iqGate)
        {
            if (Interlocked.Exchange(ref _spectrumProcessingEnabled, enabled ? 1 : 0) == (enabled ? 1 : 0))
                return;
            _iqSpectrum = new SdrConnectIqSpectrum(_settings.FftSize, _settings.FftFramesPerSecond);
            _lastFineSpectrumTimestamp = 0;
            _iqWindowClockOrigin = 0;
            _iqWindowEnd = 0;
            _usingFineSpectrum = false;
            Interlocked.Exchange(ref _lastFrameTimestamp, 0);
            Interlocked.Exchange(ref _frameCount, 0);
            _streamId = NextStreamId();
        }
        if (enabled && _fftWake.CurrentCount == 0)
            _fftWake.Release();
    }

    private void Restart(bool? stopOwnedOnDisable = null)
    {
        var oldCancellation = _run;
        var oldTask = _runTask;
        oldCancellation?.Cancel();
        _run = CancellationTokenSource.CreateLinkedTokenSource(_dispose.Token);
        var enabled = _settings.Enabled;
        var stopOwnedProcess = stopOwnedOnDisable ?? _settings.StopOnExit;
        var token = _run.Token;
        _runTask = Task.Run(() => RestartAsync(oldTask, oldCancellation, enabled, stopOwnedProcess, token));
    }

    private async Task RestartAsync(Task? oldTask, CancellationTokenSource? oldCancellation,
        bool enabled, bool stopOwnedProcess, CancellationToken cancellation)
    {
        if (oldTask is not null)
        {
            try { await oldTask.ConfigureAwait(false); }
            catch (OperationCanceledException) { }
            catch (Exception exception) { Trace.TraceError($"SDRconnect shutdown failed: {exception}"); }
        }
        oldCancellation?.Dispose();
        if (!enabled)
        {
            _socket?.Dispose();
            _socket = null;
            IsConnected = false;
            if (stopOwnedProcess)
                StopOwnedProcess();
            StateChanged?.Invoke();
            return;
        }
        if (!cancellation.IsCancellationRequested)
            await RunAsync(cancellation).ConfigureAwait(false);
    }

    private async Task RunAsync(CancellationToken cancellation)
    {
        var delay = TimeSpan.FromSeconds(1);
        while (!cancellation.IsCancellationRequested)
        {
            try
            {
                if (_settings.AutoStart && IsLocalHost(_settings.Host))
                    await EnsureHeadlessAsync(cancellation).ConfigureAwait(false);

                await ConnectAsync(cancellation).ConfigureAwait(false);
                delay = TimeSpan.FromSeconds(1);
                if (!_settings.AutoReconnect)
                    return;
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
        cancellation.ThrowIfCancellationRequested();
        if (_ownedProcess is { HasExited: false })
            return;
        _ownedProcess?.Dispose();
        _ownedProcess = null;
        if (!File.Exists(_settings.ExecutablePath))
            throw new FileNotFoundException("Nie znaleziono programu SDRconnect Headless.", _settings.ExecutablePath);

        var startInfo = new System.Diagnostics.ProcessStartInfo
        {
            FileName = _settings.ExecutablePath,
            Arguments = $"--websocket_port={_settings.Port}",
            UseShellExecute = false,
            CreateNoWindow = true,
            WindowStyle = System.Diagnostics.ProcessWindowStyle.Hidden
        };
        StartingProcess = true;
        StateChanged?.Invoke();
        try
        {
            var process = System.Diagnostics.Process.Start(startInfo)
                ?? throw new InvalidOperationException("Nie udało się uruchomić SDRconnect Headless.");
            _ownedProcess = process;
            await Task.Delay(500, cancellation).ConfigureAwait(false);
            if (process.HasExited)
                throw new InvalidOperationException($"SDRconnect Headless zakończył działanie: {process.ExitCode}");
        }

        finally
        {
            StartingProcess = false;
            StateChanged?.Invoke();
        }
    }

    private static bool IsLocalHost(string host) =>
        string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase)
        || IPAddress.TryParse(host, out var address) && IPAddress.IsLoopback(address);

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
            cancellation.ThrowIfCancellationRequested();
            return false;
        }
    }

    private async Task ConnectAsync(CancellationToken cancellation)
    {
        _socket?.Dispose();
        _socket = new ClientWebSocket();
        await _socket.ConnectAsync(new Uri($"ws://{_settings.Host}:{_settings.Port}"), cancellation).ConfigureAwait(false);
        _started = false;
        _deviceSelected = false;
        Volatile.Write(ref _validAntennas, []);
        Volatile.Write(ref _antennaError, "");
        Volatile.Write(ref _audioMute, -1);
        Volatile.Write(ref _audioVolume, -1);
        AudioStateChanged?.Invoke();
        ActiveDevice = "";
        CanControl = false;
        _streamId = NextStreamId();
        _sampleRateHz = 0;
        _spectrumBase = null;
        _spectrumReference = null;
        _iqSpectrum = new SdrConnectIqSpectrum(_settings.FftSize, _settings.FftFramesPerSecond);
        ResetIqSpectrum();
        Interlocked.Exchange(ref _centerFrequencyHz, 0);
        Interlocked.Exchange(ref _lastFrameTimestamp, 0);
        _binCount = 0;
        _rateWindowTimestamp = 0;
        _rateWindowFrames = 0;
        Volatile.Write(ref _recentFrameRate, 0);
        _iqRateWindowTimestamp = _lastIqTimestamp = _fftRateWindowTimestamp = 0;
        _iqWindowPackets = _fftWindowCount = 0;
        _iqWindowSamples = 0;
        Volatile.Write(ref _iqPacketsPerSecond, 0);
        Volatile.Write(ref _iqSamplesPerSecond, 0);
        Volatile.Write(ref _fftCalculationsPerSecond, 0);
        Interlocked.Exchange(ref _frameCount, 0);
        IsConnected = true;
        SetError("");
        StateChanged?.Invoke();

        await SendTextAsync("{\"event_type\":\"get_property\",\"property\":\"api_version\",\"device\":\"primary\"}", cancellation).ConfigureAwait(false);
        await SendTextAsync("{\"event_type\":\"get_property\",\"property\":\"valid_devices\",\"device\":\"primary\"}", cancellation).ConfigureAwait(false);

        using var fftCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        var fftTask = RunIqFftAsync(fftCancellation.Token);
        try { await ReceiveLoopAsync(cancellation).ConfigureAwait(false); }
        finally
        {
            fftCancellation.Cancel();
            try { await fftTask.ConfigureAwait(false); }
            catch (OperationCanceledException) when (fftCancellation.IsCancellationRequested) { }
        }
    }

    private async Task SendPropertyAsync(string property, string value)
    {
        if (property == "active_antenna")
        {
            lock (_gate)
            {
                if (!_started || value != _requestedAntenna
                    || (ValidAntennas.Length > 0 && !ValidAntennas.Contains(value, StringComparer.Ordinal)))
                    return;
            }
        }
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
        await _sendGate.WaitAsync(cancellation).ConfigureAwait(false);
        try
        {
            if (socket.State == WebSocketState.Open)
                await socket.SendAsync(bytes, WebSocketMessageType.Text, true, cancellation).ConfigureAwait(false);
        }
        finally { _sendGate.Release(); }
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
                    if (message.Length + result.Count > 1024 * 1024)
                        throw new InvalidDataException("SDRconnect WebSocket message exceeds 1 MiB.");
                    if (result.Count > 0)
                        await message.WriteAsync(buffer.AsMemory(0, result.Count), cancellation).ConfigureAwait(false);
                } while (!result.EndOfMessage);

                if (result.MessageType == WebSocketMessageType.Close)
                    break;
                var payload = message.ToArray();
                if (result.MessageType == WebSocketMessageType.Text)
                    await ProcessTextAsync(payload, cancellation).ConfigureAwait(false);
                else if (result.MessageType == WebSocketMessageType.Binary)
                    ProcessBinary(payload);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
            IsConnected = false;
            Volatile.Write(ref _validAntennas, []);
            Volatile.Write(ref _audioMute, -1);
            Volatile.Write(ref _audioVolume, -1);
            AudioStateChanged?.Invoke();
            StateChanged?.Invoke();
        }
    }

    private async Task ProcessTextAsync(byte[] payload, CancellationToken cancellation)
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
            else if (property == "can_control")
                CanControl = string.Equals(value, "true", StringComparison.OrdinalIgnoreCase);
            else if (property == "valid_devices" && !_deviceSelected)
            {
                if (string.IsNullOrWhiteSpace(value)
                    || value.Contains("Refreshing", StringComparison.OrdinalIgnoreCase))
                {
                    await Task.Delay(500, cancellation).ConfigureAwait(false);
                    await SendTextAsync("{\"event_type\":\"get_property\",\"property\":\"valid_devices\",\"device\":\"primary\"}", cancellation).ConfigureAwait(false);
                    return;
                }
                var devices = (value ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .Where(device => (device.StartsWith("RSP", StringComparison.OrdinalIgnoreCase)
                        || device.StartsWith("nRSP", StringComparison.OrdinalIgnoreCase))
                        && device.Contains('(') && device.EndsWith(')')).ToArray();
                if (devices.Length != 1)
                    throw new InvalidOperationException(devices.Length == 0
                        ? "SDRconnect: brak fizycznego urządzenia SDR (lub urządzenie jest zajęte)."
                        : "SDRconnect: dostępnych jest kilka urządzeń; nie można jednoznacznie wybrać odbiornika.");
                _deviceSelected = true;
                await SendTextAsync(JsonSerializer.Serialize(new { event_type = "selected_device_name", value = devices[0] }), cancellation).ConfigureAwait(false);
                await SendTextAsync("{\"event_type\":\"device_stream_enable\",\"value\":\"true\"}", cancellation).ConfigureAwait(false);
                foreach (var name in new[] { "started", "can_control", "active_device", "device_center_frequency",
                    "device_vfo_frequency", "device_sample_rate", "spectrum_base", "spectrum_ref_level",
                    "audio_mute", "audio_volume_percent", "valid_antennas", "active_antenna" })
                    await SendTextAsync(JsonSerializer.Serialize(new { event_type = "get_property", property = name, device = "primary" }), cancellation).ConfigureAwait(false);
                await SendTextAsync("{\"event_type\":\"spectrum_enable\",\"value\":\"true\"}", cancellation).ConfigureAwait(false);
                await SendTextAsync("{\"event_type\":\"iq_stream_enable\",\"value\":\"true\"}", cancellation).ConfigureAwait(false);
            }
            else if (property == "started")
            {
                var wasStarted = _started;
                lock (_iqGate)
                    _started = string.Equals(value, "true", StringComparison.OrdinalIgnoreCase);
                if (_started)
                {
                    if (!wasStarted)
                    {
                        lock (_gate)
                        {
                            if (_savedAudioMute is bool savedMute)
                                _propertyCommands.Enqueue("audio_mute", savedMute ? "true" : "false");
                            if (_savedAudioVolumePercent is int savedVolume)
                                _propertyCommands.Enqueue("audio_volume_percent",
                                    ToDeviceAudioVolume(savedVolume).ToString(CultureInfo.InvariantCulture));
                            ApplyAntennaPreset();
                        }
                    }
                    await SendTextAsync("{\"event_type\":\"get_property\",\"property\":\"audio_mute\",\"device\":\"primary\"}", cancellation).ConfigureAwait(false);
                    await SendTextAsync("{\"event_type\":\"get_property\",\"property\":\"audio_volume_percent\",\"device\":\"primary\"}", cancellation).ConfigureAwait(false);
                    if (_requestedSampleRateHz != 0)
                        _propertyCommands.Enqueue("device_sample_rate", _requestedSampleRateHz.ToString(CultureInfo.InvariantCulture));
                    if (_requestedCenterHz > 0)
                        _propertyCommands.Enqueue("device_center_frequency", _requestedCenterHz.ToString(CultureInfo.InvariantCulture));
                    if (_requestedVfoHz > 0)
                        _propertyCommands.Enqueue("device_vfo_frequency", _requestedVfoHz.ToString(CultureInfo.InvariantCulture));
                    if (Volatile.Read(ref _requestedDemodulator) is string requestedDemodulator)
                        _propertyCommands.Enqueue("demodulator", requestedDemodulator);
                }
            }
            else if (property == "valid_antennas")
            {
                var antennas = (value ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .Distinct(StringComparer.Ordinal).ToArray();
                lock (_gate)
                {
                    Volatile.Write(ref _validAntennas, antennas);
                    ApplyAntennaPreset();
                }
            }
            else if (property == "device_center_frequency" && long.TryParse(value, out var center))
            {
                lock (_iqGate)
                {
                    var previous = Interlocked.Exchange(ref _centerFrequencyHz, center);
                    if (previous != 0 && previous != center)
                    {
                        _streamId = NextStreamId();
                        ResetIqSpectrum();
                    }
                }
            }
            else if (property == "device_vfo_frequency" && long.TryParse(value, out var vfo))
            {
                Interlocked.Exchange(ref _vfoFrequencyHz, vfo);
                var requestedVfo = Interlocked.Read(ref _requestedVfoHz);
                if (requestedVfo > 0 && requestedVfo != vfo)
                    _propertyCommands.Enqueue("device_vfo_frequency",
                        requestedVfo.ToString(CultureInfo.InvariantCulture));
            }
            else if (property == "audio_mute")
            {
                if (bool.TryParse(value, out var muted))
                {
                    Volatile.Write(ref _audioMute, muted ? 1 : 0);
                    AudioStateChanged?.Invoke();
                }
                else
                    SetError($"SDRconnect: invalid audio_mute value '{value}'.");
            }
            else if (property == "audio_volume_percent")
            {
                if (int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var volume)
                    && volume is >= 0 and <= 50)
                {
                    Volatile.Write(ref _audioVolume, volume * 2);
                    AudioStateChanged?.Invoke();
                }
                else
                    SetError($"SDRconnect: invalid audio_volume_percent value '{value}'.");
            }
            else if (property == "device_sample_rate" && uint.TryParse(value, out var rate))
            {
                lock (_iqGate)
                {
                    if (_sampleRateHz != 0 && _sampleRateHz != rate)
                    {
                        _streamId = NextStreamId();
                        ResetIqSpectrum();
                    }
                    _sampleRateHz = rate;
                }
            }
            else if (property == "spectrum_base" && double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var bottom))
                _spectrumBase = bottom;
            else if (property == "spectrum_ref_level" && double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var top))
                _spectrumReference = top;
            if (property is "api_version" or "active_device" or "can_control" or "valid_devices"
                or "started" or "device_center_frequency" or "device_vfo_frequency"
                or "device_sample_rate" or "spectrum_base" or "spectrum_ref_level"
                or "audio_mute" or "audio_volume_percent" or "valid_antennas" or "active_antenna")
                StateChanged?.Invoke();
        }
        catch (JsonException exception)
        {
            SetError(exception.Message);
        }
    }

    private void ProcessBinary(byte[] payload)
    {
        var isIq = false;
        long center = 0;
        uint sampleRate = 0;
        lock (_iqGate)
        {
            isIq = ProcessBinaryCore(payload);
            if (isIq)
            {
                center = _centerFrequencyHz;
                sampleRate = _sampleRateHz;
            }
        }
        if (isIq)
            IqSamplesReceived?.Invoke(payload, 2, payload.Length - 2, center, sampleRate);
    }

    private bool ProcessBinaryCore(byte[] payload)
    {
        if (payload.Length < 2)
            return false;
        var streamType = BinaryPrimitives.ReadUInt16LittleEndian(payload);
        if (streamType is not (0x0002 or 0x0003))
            return false;
        if (payload.Length == 2 || (streamType == 0x0002 && (payload.Length - 2) % 4 != 0))
        {
            Interlocked.Increment(ref _rejectedFrames);
            return false;
        }
        var sampleRate = _sampleRateHz;
        var center = (ulong)Math.Max(0, Interlocked.Read(ref _centerFrequencyHz));
        if (Volatile.Read(ref _spectrumProcessingEnabled) == 0)
        {
            if (streamType != 0x0002 || !_started || center == 0 || sampleRate == 0
                || (_requestedCenterHz != 0 && (ulong)_requestedCenterHz != center)
                || (_requestedSampleRateHz != 0 && _requestedSampleRateHz != sampleRate))
                return false;
            RecordIqInput(payload.Length - 2);
            return true;
        }
        if (!_started || center == 0 || sampleRate == 0
            || (_requestedCenterHz != 0 && (ulong)_requestedCenterHz != center)
            || (_requestedSampleRateHz != 0 && _requestedSampleRateHz != sampleRate)
            || _spectrumBase is not double bottom
            || _spectrumReference is not double top || top <= bottom
            || (streamType == 0x0003 && payload.Length - 2 > ushort.MaxValue))
        {
            ResetIqSpectrum();
            Interlocked.Increment(ref _rejectedFrames);
            return false;
        }
        if (streamType == 0x0002)
        {
            _iqSpectrum.AppendIq(payload.AsSpan(2), sampleRate);
            RecordIqInput(payload.Length - 2);
            return true;
        }
        var bins = payload.Length - 2;
        var spectrum = new byte[bins];
        for (var i = 0; i < bins; i++)
        {
            var db = bottom + payload[i + 2] * (top - bottom) / 255d;
            spectrum[i] = (byte)Math.Clamp((int)Math.Round((db + 160d) * 255d / 128d), 0, 255);
        }
        if (_usingFineSpectrum && Stopwatch.GetElapsedTime(_lastFineSpectrumTimestamp).TotalSeconds > 1)
        {
            ResetIqSpectrum();
            _streamId = NextStreamId();
        }
        _iqSpectrum.SetReference(spectrum);
        if (!_usingFineSpectrum)
            PublishSpectrum(spectrum, center, sampleRate);
        return false;
    }

    private void ResetIqSpectrum()
    {
        lock (_iqGate)
        {
            _iqSpectrum.Reset();
            _lastFineSpectrumTimestamp = 0;
            _iqWindowClockOrigin = 0;
            _iqWindowEnd = 0;
            _usingFineSpectrum = false;
        }
    }

    private void RecordIqInput(int bytes)
    {
        var now = Stopwatch.GetTimestamp();
        Interlocked.Exchange(ref _lastIqTimestamp, now);
        if (_iqRateWindowTimestamp == 0)
        {
            _iqRateWindowTimestamp = now;
            return;
        }
        _iqWindowPackets++;
        _iqWindowSamples += bytes / 4;
        var seconds = Stopwatch.GetElapsedTime(_iqRateWindowTimestamp, now).TotalSeconds;
        if (seconds >= 1)
        {
            Volatile.Write(ref _iqPacketsPerSecond, _iqWindowPackets / seconds);
            Volatile.Write(ref _iqSamplesPerSecond, _iqWindowSamples / seconds);
            _iqWindowPackets = 0;
            _iqWindowSamples = 0;
            _iqRateWindowTimestamp = now;
        }
    }

    private async Task RunIqFftAsync(CancellationToken cancellation)
    {
        var interval = Stopwatch.Frequency / (double)_settings.FftFramesPerSecond;
        var next = (double)Stopwatch.GetTimestamp();
        try
        {
            while (!cancellation.IsCancellationRequested)
            {
                if (Volatile.Read(ref _spectrumProcessingEnabled) == 0)
                {
                    await _fftWake.WaitAsync(cancellation).ConfigureAwait(false);
                    next = Stopwatch.GetTimestamp();
                    continue;
                }
                var now = Stopwatch.GetTimestamp();
                if (now < next)
                {
                    var milliseconds = Math.Max(1, (int)Math.Ceiling((next - now) * 1000 / Stopwatch.Frequency));
                    await Task.Delay(milliseconds, cancellation).ConfigureAwait(false);
                    continue;
                }
                PublishIqIfReady();
                next = now - next >= interval ? now + interval : next + interval;
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            Trace.TraceError($"SDRconnect IQ FFT worker failed: {exception}");
            SetError(exception.Message);
            _socket?.Abort();
            throw;
        }
    }

    private void PublishIqIfReady()
    {
        lock (_iqGate)
        {
            if (Volatile.Read(ref _spectrumProcessingEnabled) == 0)
                return;
            var sampleRate = _sampleRateHz;
            var center = Interlocked.Read(ref _centerFrequencyHz);
            if (!_started || center <= 0 || sampleRate == 0
                || (_requestedCenterHz != 0 && _requestedCenterHz != center)
                || (_requestedSampleRateHz != 0 && _requestedSampleRateHz != sampleRate)
                || !_iqSpectrum.TryGenerate(sampleRate, out var fine, out var windowEnd) || fine is null)
                return;
            if (!_usingFineSpectrum)
            {
                _usingFineSpectrum = true;
                _streamId = NextStreamId();
            }
            var now = Stopwatch.GetTimestamp();
            var inputTime = Interlocked.Read(ref _lastIqTimestamp);
            Volatile.Write(ref _iqToFftMilliseconds, _iqSpectrum.LastInputLagMilliseconds
                + (inputTime == 0 ? 0 : Stopwatch.GetElapsedTime(inputTime, now).TotalMilliseconds));
            Interlocked.Exchange(ref _lastFineSpectrumTimestamp, now);
            var sampleClock = (long)(windowEnd * (double)TimeSpan.TicksPerSecond / sampleRate);
            var arrivalClock = Stopwatch.GetElapsedTime(0, inputTime == 0 ? now : inputTime).Ticks
                - TimeSpan.FromMilliseconds(_iqSpectrum.LastInputLagMilliseconds).Ticks;
            // Keep sample-clock spacing through packet jitter, but re-anchor after a
            // discontinuity or accumulated drift. The first clock excludes FFT cost.
            if (_iqWindowEnd == 0 || Math.Abs(_iqWindowClockOrigin + sampleClock - arrivalClock)
                > TimeSpan.TicksPerSecond / 4)
                _iqWindowClockOrigin = arrivalClock - sampleClock;
            _iqWindowEnd = windowEnd;
            if (_fftRateWindowTimestamp == 0)
            {
                _fftRateWindowTimestamp = now;
            }
            else
                _fftWindowCount++;
            var seconds = Stopwatch.GetElapsedTime(_fftRateWindowTimestamp, now).TotalSeconds;
            if (seconds >= 1)
            {
                Volatile.Write(ref _fftCalculationsPerSecond, _fftWindowCount / seconds);
                _fftWindowCount = 0;
                _fftRateWindowTimestamp = now;
            }
            PublishSpectrum(fine, (ulong)center, sampleRate);
        }
    }

    internal bool TryReadHarmonicSpectrum(FtxSpectrumFrame frame, Span<double> power, Span<float> iq,
        out long capturedTimestamp)
    {
        capturedTimestamp = 0;
        SdrConnectIqSpectrum fft;
        SdrConnectIqSpectrum.AnalysisInput input;
        if (!Monitor.TryEnter(_iqGate))
            return false;
        try
        {
            fft = _iqSpectrum;
            var lastIq = Interlocked.Read(ref _lastIqTimestamp);
            if (!_usingFineSpectrum || _iqWindowEnd == 0 || lastIq == 0
                || Stopwatch.GetElapsedTime(lastIq).TotalMilliseconds >= 500 || frame.StreamId != _streamId
                || frame.SampleRateHz != _sampleRateHz || frame.FftSize != _iqSpectrum.FftSize
                || frame.CenterFrequencyHz != (ulong)Interlocked.Read(ref _centerFrequencyHz)
                || (_requestedCenterHz != 0 && (ulong)_requestedCenterHz != frame.CenterFrequencyHz)
                || (_requestedSampleRateHz != 0 && _requestedSampleRateHz != frame.SampleRateHz)
                || !fft.TryGetAnalysisInput(power.Length, iq.Length, out input))
                return false;
            capturedTimestamp = _iqWindowClockOrigin
                + (long)(_iqWindowEnd * (double)TimeSpan.TicksPerSecond / _sampleRateHz);
        }
        finally { Monitor.Exit(_iqGate); }
        return fft.TryCopyAnalysisInput(input, power, iq);
    }

    private void PublishSpectrum(byte[] spectrum, ulong center, uint sampleRate)
    {
        var bins = spectrum.Length;
        var frame = new FtxSpectrumFrame(
            1,
            1,
            ++_sequence,
            _streamId,
            (ulong)(DateTime.UtcNow.Ticks - DateTime.UnixEpoch.Ticks) / 10,
            center,
            sampleRate,
            (ushort)bins,
            spectrum,
            true) { HasSdrConnectIqFft = _usingFineSpectrum };
        var now = Stopwatch.GetTimestamp();
        if (_rateWindowTimestamp == 0)
        {
            _rateWindowTimestamp = now;
        }
        else
            _rateWindowFrames++;
        var elapsed = Stopwatch.GetElapsedTime(_rateWindowTimestamp, now).TotalSeconds;
        if (elapsed >= 1)
        {
            Volatile.Write(ref _recentFrameRate, _rateWindowFrames / elapsed);
            _rateWindowTimestamp = now;
            _rateWindowFrames = 0;
        }
        Interlocked.Exchange(ref _lastFrameTimestamp, now);
        Interlocked.Increment(ref _frameCount);
        _binCount = bins;
        FrameReceived?.Invoke(frame);
        if (_lastStatusTimestamp == 0 || Stopwatch.GetElapsedTime(_lastStatusTimestamp).TotalSeconds >= 1)
        {
            _lastStatusTimestamp = now;
            StateChanged?.Invoke();
        }
    }

    private void SetError(string error)
    {
        lock (_gate)
            LastError = error;
    }

    private static uint NextStreamId()
    {
        var id = unchecked((uint)Interlocked.Increment(ref _nextStreamId));
        return id == 0 ? unchecked((uint)Interlocked.Increment(ref _nextStreamId)) : id;
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _dispose.Cancel();
        _run?.Cancel();
        _socket?.Dispose();
        if (_runTask is not null)
        {
            try { _runTask.GetAwaiter().GetResult(); }
            catch (OperationCanceledException) { }
            catch (Exception exception) { Trace.TraceError($"SDRconnect shutdown failed: {exception}"); }
        }
        if (_settings.StopOnExit)
        {
            try { StopOwnedProcess(); }
            catch (Exception exception) when (exception is InvalidOperationException
                or System.ComponentModel.Win32Exception or TimeoutException)
            {
                Trace.TraceError($"Unable to stop owned SDRconnect process during shutdown: {exception}");
            }
        }
        else
        {
            _ownedProcess?.Dispose();
            _ownedProcess = null;
        }
    }

    private void StopOwnedProcess()
    {
        var process = _ownedProcess;
        if (process is null)
            return;
        try
        {
            if (!process.HasExited)
            {
                if (!process.CloseMainWindow() || !process.WaitForExit(2000))
                {
                    process.Kill();
                    if (!process.WaitForExit(5000))
                        throw new TimeoutException("The owned SDRconnect process did not exit.");
                }
            }
            _ownedProcess = null;
            process.Dispose();
        }
        catch (Exception exception) when (exception is InvalidOperationException or System.ComponentModel.Win32Exception
            or TimeoutException)
        {
            Trace.TraceError($"Unable to stop owned SDRconnect process: {exception}");
            SetError($"Unable to stop owned SDRconnect process: {exception.Message}");
            throw;
        }
    }
}
