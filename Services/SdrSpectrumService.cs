using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

namespace FTX1Control.Services;

internal sealed record SdrSpectrumSettings(
    bool Enabled = false,
    string ListenAddress = "127.0.0.1",
    int Port = 49160,
    int DataTimeoutMilliseconds = 2000,
    int ViewWidthHz = 10_000,
    int WaterfallHeight = 120,
    int HistorySeconds = 8,
    int MaxFps = 25,
    bool AutoLevels = true,
    int DynamicRangeDb = 60,
    int NoiseOffsetDb = 10,
    double MinimumDbFs = -120,
    double MaximumDbFs = -40,
    bool ShowFilter = true,
    bool FreezeDuringTx = true,
    bool AbsoluteFrequencyScale = false);

internal sealed class SdrSpectrumSettingsStore
{
    private readonly string _path;

    public SdrSpectrumSettingsStore(string path) => _path = path;

    public static SdrSpectrumSettingsStore CreateDefault() => new(System.IO.Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "FTX1Control", "sdr-spectrum.json"));

    public SdrSpectrumSettings Load()
    {
        try
        {
            var json = System.IO.File.ReadAllText(_path);
            var settings = System.Text.Json.JsonSerializer.Deserialize<SdrSpectrumSettings>(json);
            return settings is null || !IsValid(settings) ? new SdrSpectrumSettings() : settings;
        }
        catch (Exception exception) when (exception is System.IO.IOException
            or System.IO.DirectoryNotFoundException
            or System.IO.FileNotFoundException
            or System.Text.Json.JsonException
            or UnauthorizedAccessException)
        {
            return new SdrSpectrumSettings();
        }
    }

    public void Save(SdrSpectrumSettings settings)
    {
        if (!IsValid(settings))
            throw new ArgumentOutOfRangeException(nameof(settings));
        System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(_path)!);
        var temporary = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        System.IO.File.WriteAllText(temporary, System.Text.Json.JsonSerializer.Serialize(settings));
        System.IO.File.Move(temporary, _path, overwrite: true);
    }

    public static bool IsValid(SdrSpectrumSettings settings) =>
        settings.Port is > 0 and <= 65535
        && settings.DataTimeoutMilliseconds is >= 500 and <= 5000
        && settings.ViewWidthHz is 4000 or 6000 or 8000 or 10000 or 12000 or 16000 or 20000 or 24000 or 32000 or 48000
        && settings.WaterfallHeight is >= 60 and <= 240
        && settings.HistorySeconds is >= 2 and <= 20
        && settings.MaxFps is >= 1 and <= 60
        && settings.DynamicRangeDb is >= 10 and <= 100
        && settings.NoiseOffsetDb is >= 0 and <= 30;
}

internal sealed class SdrSpectrumService : IDisposable
{
    private readonly object _gate = new();
    private readonly LinkedList<FtxSpectrumFrame> _history = new();
    private FtxSpectrumFrame[] _historySnapshot = [];
    private readonly CancellationTokenSource _disposeCancellation = new();
    private CancellationTokenSource? _receiverCancellation;
    private Task? _receiveTask;
    private SdrSpectrumSettings _settings = new();
    private readonly SdrWaterfallLevels _levels = new();
    private long _lastValidTimestamp;
    private long _dataAvailabilityTimestamp;
    private uint _streamId;
    private bool _isTransmitting;
    private bool _disposed;

    public event Action? StateChanged;

    public bool IsListening { get; private set; }
    public string LastError { get; private set; } = string.Empty;
    public FtxSpectrumFrame? LastValidFrame { get; private set; }
    public SdrWaterfallLevels Levels => _levels;

    public void SetTransmitting(bool isTransmitting)
    {
        lock (_gate)
            _isTransmitting = isTransmitting;
    }

    public void Configure(SdrSpectrumSettings settings)
    {
        if (_disposed)
            return;
        bool resetDataAvailability;
        lock (_gate)
        {
            resetDataAvailability = settings.Enabled && (!_settings.Enabled
                || _settings.ListenAddress != settings.ListenAddress
                || _settings.Port != settings.Port);
            if (_settings.Enabled == settings.Enabled
                && _settings.ListenAddress == settings.ListenAddress
                && _settings.Port == settings.Port
                && _settings.DataTimeoutMilliseconds == settings.DataTimeoutMilliseconds)
            {
                _settings = settings;
                _levels.SetDynamicRange(settings.DynamicRangeDb);
                return;
            }
            _settings = settings;
        }
        StopReceiver();
        if (resetDataAvailability)
        {
            lock (_gate)
                _dataAvailabilityTimestamp = Stopwatch.GetTimestamp();
        }
        if (settings.Enabled)
            StartReceiver();
    }

    private void StartReceiver()
    {
        var settings = _settings;
        if (!IPAddress.TryParse(settings.ListenAddress, out var address))
        {
            LastError = "Nieprawidłowy adres nasłuchiwania";
            StateChanged?.Invoke();
            return;
        }
        _receiverCancellation?.Cancel();
        _receiverCancellation?.Dispose();
        _receiverCancellation = CancellationTokenSource.CreateLinkedTokenSource(_disposeCancellation.Token);
        var receiverCancellation = _receiverCancellation;
        _receiveTask = ReceiveAsync(address, settings.Port, receiverCancellation.Token);
    }

    private void StopReceiver()
    {
        _receiverCancellation?.Cancel();
        lock (_gate)
        {
            IsListening = false;
        }
        StateChanged?.Invoke();
    }

    private async Task ReceiveAsync(IPAddress address, int port, CancellationToken cancellation)
    {
        UdpClient? client = null;
        try
        {
            client = new UdpClient(AddressFamily.InterNetwork);
            client.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, false);
            client.Client.Bind(new IPEndPoint(address, port));
            lock (_gate) IsListening = true;
            StateChanged?.Invoke();

            while (!cancellation.IsCancellationRequested)
            {
                var result = await client.ReceiveAsync(cancellation).ConfigureAwait(false);
                var received = SdrTimingDiagnostics.Enabled ? Stopwatch.GetTimestamp() : 0;
                var receivedUtcUs = SdrTimingDiagnostics.Enabled
                    ? (DateTime.UtcNow.Ticks - DateTime.UnixEpoch.Ticks) / 10 : 0;
                if (!FtxSpectrumProtocol.TryParse(result.Buffer, out var frame))
                    continue;
                if (SdrTimingDiagnostics.Enabled)
                {
                    frame = frame with { DiagnosticTiming = new SdrFrameTiming
                    {
                        Datagram = result.Buffer, Received = received, ReceivedUtcUs = receivedUtcUs,
                        Parsed = Stopwatch.GetTimestamp()
                    } };
                    SdrTimingDiagnostics.Received(frame);
                }
                if (!frame.FrequencyTrusted)
                {
                    Trace.TraceInformation(
                        $"SDR frame ignored: sequence={frame.SequenceNumber}; stream={frame.StreamId}; reason=frequency-untrusted");
                    continue;
                }

                lock (_gate)
                {
                    if (cancellation.IsCancellationRequested)
                        break;
                    _dataAvailabilityTimestamp = Stopwatch.GetTimestamp();
                    if (_streamId != 0 && _streamId != frame.StreamId)
                    {
                        _history.Clear();
                        _historySnapshot = [];
                    }
                    _streamId = frame.StreamId;
                    if (_isTransmitting && _settings.FreezeDuringTx)
                    {
                        // Preserve the last RX history and do not update levels during TX.
                    }
                    else
                    {
                        LastValidFrame = frame;
                        _lastValidTimestamp = Stopwatch.GetTimestamp();
                        _history.AddLast(frame);
                        var maxFrames = Math.Max(50, Math.Min(512,
                            (int)(_settings.HistorySeconds * _settings.MaxFps)));
                        while (_history.Count > maxFrames)
                            _history.RemoveFirst();
                        _historySnapshot = [.. _history];
                        if (SdrTimingDiagnostics.Enabled)
                            SdrTimingDiagnostics.Stored(frame);
                    }
                }
                if (!_isTransmitting || !_settings.FreezeDuringTx)
                    _levels.Observe(frame);
                StateChanged?.Invoke();
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception exception)
        {
            LastError = exception.Message;
            Trace.TraceWarning($"SDR spectrum UDP receiver: {exception.Message}");
            StateChanged?.Invoke();
        }
        finally
        {
            client?.Dispose();
            lock (_gate) IsListening = false;
            StateChanged?.Invoke();
        }
    }

    public IReadOnlyList<FtxSpectrumFrame> GetHistory()
    {
        lock (_gate)
            return _historySnapshot;
    }

    public bool HasCurrentValidData(out long ageMilliseconds)
    {
        lock (_gate)
        {
            ageMilliseconds = _lastValidTimestamp == 0
                ? long.MaxValue
                : (long)Stopwatch.GetElapsedTime(_lastValidTimestamp).TotalMilliseconds;
            return _lastValidTimestamp != 0
                && ageMilliseconds <= _settings.DataTimeoutMilliseconds;
        }
    }

    public TimeSpan GetTimeWithoutValidData()
    {
        lock (_gate)
            return _dataAvailabilityTimestamp == 0
                ? TimeSpan.Zero
                : Stopwatch.GetElapsedTime(_dataAvailabilityTimestamp);
    }

    internal bool TryGetCurrentPresentation(out FtxSpectrumFrame? frame,
        out IReadOnlyList<FtxSpectrumFrame> history)
        => TryGetCurrentPresentation(out frame, out history, out _);

    internal bool TryGetCurrentPresentation(out FtxSpectrumFrame? frame,
        out IReadOnlyList<FtxSpectrumFrame> history, out long receivedTimestamp)
    {
        lock (_gate)
        {
            frame = LastValidFrame;
            history = _historySnapshot;
            receivedTimestamp = _lastValidTimestamp;
            return HasCurrentValidData(out _) && frame is { FrequencyTrusted: true };
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _disposeCancellation.Cancel();
        _receiverCancellation?.Cancel();
        try { _receiveTask?.Wait(TimeSpan.FromSeconds(1)); }
        catch (AggregateException) { }
        _disposeCancellation.Dispose();
    }
}
