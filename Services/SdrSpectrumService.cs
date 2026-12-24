using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

namespace FTX1Control.Services;

internal enum SdrDataSource
{
    None,
    SdRuno,
    SdrConnect
}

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
    bool AbsoluteFrequencyScale = false)
{
    public SdrDataSource ActiveSource { get; init; }
    public SdrConnectSettings SdrConnect { get; init; } = new();
    public SdrConnectWaterfallSettings SdrConnectWaterfall { get; init; } = new();
    public Dictionary<string, double> WaterfallBrightnessByBand { get; init; } = new();
    public bool SuspendOnCatDisconnect { get; init; } = true;
    public int SuspensionDelaySeconds { get; init; } = 30;
    public bool ReleaseSdrConnectOnSuspend { get; init; } = true;
    public bool KeepRx2OnSuspend { get; init; } = true;
    public bool SsbDetectionEnabled { get; init; }
    public bool SsbDetectionShadowsEnabled { get; init; } = true;
    public int SsbDetectionSensitivity { get; init; } = 50;
    public SsbAggregationMethod SsbAggregation { get; init; } = SsbAggregationMethod.Percentile75;
    public double SsbHistorySeconds { get; init; } = 3;
    public double SsbHoldSeconds { get; init; } = 5;
    public bool SsbDiagnosticsEnabled { get; init; }
    public SsbDiagnosticLayers SsbDiagnosticLayers { get; init; } = new();
    public double SsbMinimumBandwidthHz { get; init; } = 2500;
    public double SsbMaximumBandwidthHz { get; init; } = 3500;
    public double SsbSmoothingHz { get; init; } = 200;
    public double SsbMinimumEdgeProminenceDb { get; init; } = 3;
    public double SsbRequiredAsymmetryDb { get; init; } = 2;
    public double SsbLeakageTolerancePercent { get; init; } = 60;
    public double SsbCarrierOffsetHz { get; init; } = 0;
    public int SsbFrequencyRasterHz { get; init; } = 100;
    public bool SsbSuppressionEnabled { get; init; } = true;
    public bool SsbDirectionalTrackingEnabled { get; init; } = true;
    public SsbDirectionalTrackingMode? SsbDirectionalTrackingMode { get; init; } = null;
    public int SsbDirectionalTrackingStrength { get; init; } = 50;
    public int SsbDirectionalTrackingEnergyAdaptation { get; init; } = 0;
    public double SsbDirectionalTrackingEnergyThresholdDb { get; init; } = 10;
    public int SsbMinimumSeparationHz { get; init; } = 0;
    public SsbDiagnosticView SsbDiagnosticView { get; init; } = SsbDiagnosticView.MatchScore;
    public bool SsbAdjacentEmissionDetectionEnabled { get; init; }
    public bool SsbContinuousNarrowbandRejection { get; init; }
    public double SsbContinuousNarrowbandMinimumProminenceDb { get; init; } = 6;
    public double SsbContinuousNarrowbandMinimumPresencePercent { get; init; } = 90;
    public double SsbContinuousNarrowbandReleaseSeconds { get; init; } = 1;
    public bool SsbStationaryEmissionRejection { get; init; }
    public SsbStationaryEmissionAlgorithm SsbStationaryEmissionAlgorithm { get; init; }
    public double SsbStationaryEmissionMaximumSpreadDb { get; init; } = 2;
    public double SsbStationaryEmissionMinimumDurationSeconds { get; init; } = 4;
    public bool SsbExperimentalSensitivityEnabled { get; init; }
    public double SsbLevelExponent { get; init; } = 1;
    public double SsbMinimumMatchScore { get; init; } = 0.18;
    public bool SsbLimitToIaruRegion1SsbRanges { get; init; }
    public SsbTemporalOptions SsbTemporal { get; init; } = new();
    public HarmonicAnalysisSettings SsbHarmonic { get; init; } = new();
    public bool SsbHceAudioEnabled { get; init; }
    public int SsbHceAgreementHz { get; init; } = 20;
}

internal sealed class SdrSpectrumSettingsStore
{
    private readonly string _path;

    public SdrSpectrumSettingsStore(string path) => _path = path;
    internal string HceStatsPath => Path.Combine(Path.GetDirectoryName(_path) ?? "", "hce-audio-stats.json");

    public static SdrSpectrumSettingsStore CreateDefault() => new(System.IO.Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "FTX1Control", "sdr-spectrum.json"));

    public SdrSpectrumSettings Load()
    {
        try
        {
            var json = System.IO.File.ReadAllText(_path);
            var settings = System.Text.Json.JsonSerializer.Deserialize<SdrSpectrumSettings>(json);
            if (settings is null)
                return new SdrSpectrumSettings();
            if (!double.IsFinite(settings.SsbCarrierOffsetHz) || settings.SsbCarrierOffsetHz is < -1000 or > 1000)
                settings = settings with { SsbCarrierOffsetHz = 0 };
            settings = settings with { SsbHarmonic = (settings.SsbHarmonic ?? new()).Normalize() };
            return IsValid(settings) ? settings : new SdrSpectrumSettings();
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
        settings.SuspensionDelaySeconds is >= 0 and <= 300
        && settings.SsbHarmonic is not null && settings.SsbHarmonic == settings.SsbHarmonic.Normalize()
        && settings.SdrConnect is not null
        && settings.SdrConnect.Rx2AudioDeviceId is not null
        && settings.SdrConnect.HfAntenna is not null
        && settings.SdrConnect.SixMeterAntenna is not null
        && settings.SdrConnect.VhfUhfAntenna is not null
        && settings.SdrConnect.Rx2VolumePercent is >= 0 and <= 100
        && (settings.SdrConnect.AudioVolumePercent is null or (>= 0 and <= 100))
        && settings.SdrConnectWaterfall is not null
        && SdrWaterfallLevels.IsValid(settings.SdrConnectWaterfall)
        && settings.WaterfallBrightnessByBand is not null
        && settings.WaterfallBrightnessByBand.Values.All(value =>
            double.IsFinite(value) && value is >= -40 and <= 40)
        && settings.SdrConnect.FftSize is 8192 or 16384 or 32768
        && settings.SdrConnect.FftFramesPerSecond is 15 or 25 or 30 or 40 or 50 or 60
        && settings.Port is > 0 and <= 65535
        && settings.DataTimeoutMilliseconds is >= 500 and <= 5000
        && settings.ViewWidthHz is 4000 or 6000 or 8000 or 10000 or 12000 or 16000 or 20000 or 24000 or 32000 or 48000
        && settings.WaterfallHeight is >= 60 and <= 240
        && settings.HistorySeconds is >= 2 and <= 20
        && settings.MaxFps is >= 1 and <= 60
        && settings.DynamicRangeDb is >= 10 and <= 100
        && settings.NoiseOffsetDb is >= 0 and <= 30
        && settings.SsbDetectionSensitivity is >= 0 and <= 100
        && Enum.IsDefined(settings.SsbAggregation)
        && Enum.IsDefined(settings.SsbDiagnosticView)
        && Enum.IsDefined(settings.SsbStationaryEmissionAlgorithm)
        && settings.SsbDiagnosticLayers is not null
        && double.IsFinite(settings.SsbHistorySeconds) && settings.SsbHistorySeconds is >= 0.5 and <= 5
        && double.IsFinite(settings.SsbHoldSeconds) && settings.SsbHoldSeconds is >= 1 and <= 15
        && double.IsFinite(settings.SsbMinimumBandwidthHz) && settings.SsbMinimumBandwidthHz is >= 2000 and <= 3500
        && double.IsFinite(settings.SsbMaximumBandwidthHz) && settings.SsbMaximumBandwidthHz is >= 2500 and <= 4000
        && settings.SsbMinimumBandwidthHz <= settings.SsbMaximumBandwidthHz
        && double.IsFinite(settings.SsbSmoothingHz) && settings.SsbSmoothingHz is >= 50 and <= 800
        && double.IsFinite(settings.SsbMinimumEdgeProminenceDb) && settings.SsbMinimumEdgeProminenceDb is >= 0.5 and <= 12
        && double.IsFinite(settings.SsbRequiredAsymmetryDb) && settings.SsbRequiredAsymmetryDb is >= 0 and <= 12
        && double.IsFinite(settings.SsbLeakageTolerancePercent) && settings.SsbLeakageTolerancePercent is >= 0 and <= 100
        && double.IsFinite(settings.SsbCarrierOffsetHz) && settings.SsbCarrierOffsetHz is >= -1000 and <= 1000
        && settings.SsbFrequencyRasterHz is 50 or 100 or 200 or 500 or 1000
        && (settings.SsbDirectionalTrackingMode is null || Enum.IsDefined(settings.SsbDirectionalTrackingMode.Value))
        && settings.SsbDirectionalTrackingStrength is >= 0 and <= 100
        && settings.SsbDirectionalTrackingEnergyAdaptation is >= 0 and <= 100
        && double.IsFinite(settings.SsbDirectionalTrackingEnergyThresholdDb)
        && settings.SsbDirectionalTrackingEnergyThresholdDb is >= 1 and <= 20
        && Math.Abs(settings.SsbDirectionalTrackingEnergyThresholdDb * 2
            - Math.Round(settings.SsbDirectionalTrackingEnergyThresholdDb * 2)) <= 1e-8
        && settings.SsbMinimumSeparationHz is 0 or 1000 or 1500 or 2000 or 2500 or 3000
        && double.IsFinite(settings.SsbLevelExponent) && settings.SsbLevelExponent is >= 0.25 and <= 1
        && Math.Abs(settings.SsbLevelExponent * 20 - Math.Round(settings.SsbLevelExponent * 20)) <= 1e-8
        && double.IsFinite(settings.SsbMinimumMatchScore) && settings.SsbMinimumMatchScore is >= 0.05 and <= 0.22
        && Math.Abs(settings.SsbMinimumMatchScore * 100 - Math.Round(settings.SsbMinimumMatchScore * 100)) <= 1e-8
        && double.IsFinite(settings.SsbContinuousNarrowbandMinimumProminenceDb)
        && settings.SsbContinuousNarrowbandMinimumProminenceDb is >= 1 and <= 12
        && Math.Abs(settings.SsbContinuousNarrowbandMinimumProminenceDb * 2
            - Math.Round(settings.SsbContinuousNarrowbandMinimumProminenceDb * 2)) <= 1e-8
        && double.IsFinite(settings.SsbContinuousNarrowbandMinimumPresencePercent)
        && settings.SsbContinuousNarrowbandMinimumPresencePercent is >= 50 and <= 100
        && settings.SsbContinuousNarrowbandMinimumPresencePercent % 5 == 0
        && double.IsFinite(settings.SsbContinuousNarrowbandReleaseSeconds)
        && settings.SsbContinuousNarrowbandReleaseSeconds is >= 0 and <= 5
        && Math.Abs(settings.SsbContinuousNarrowbandReleaseSeconds * 4
            - Math.Round(settings.SsbContinuousNarrowbandReleaseSeconds * 4)) <= 1e-8
        && double.IsFinite(settings.SsbStationaryEmissionMaximumSpreadDb)
        && settings.SsbStationaryEmissionMaximumSpreadDb is >= 0.5 and <= 6
        && Math.Abs(settings.SsbStationaryEmissionMaximumSpreadDb * 2
            - Math.Round(settings.SsbStationaryEmissionMaximumSpreadDb * 2)) <= 1e-8
        && double.IsFinite(settings.SsbStationaryEmissionMinimumDurationSeconds)
        && settings.SsbStationaryEmissionMinimumDurationSeconds is >= 2 and <= 5
        && Math.Abs(settings.SsbStationaryEmissionMinimumDurationSeconds * 2
            - Math.Round(settings.SsbStationaryEmissionMinimumDurationSeconds * 2)) <= 1e-8
        && SsbSignalDetector.HasValidTemporalOptionValues(settings.SsbTemporal);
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
    private readonly SdrWaterfallLevels _sdrConnectLevels = new(true);
    private long _lastValidTimestamp;
    private byte[]? _lastValidIntensitySnapshot;
    private long _dataAvailabilityTimestamp;
    private uint _streamId;
    private bool _externalReconfigurationPending;
    private bool _isTransmitting;
    private bool _disposed;

    public event Action? StateChanged;
    public event Action<FtxSpectrumFrame>? FrameReceived;
    public event Action<FtxSpectrumFrame, bool>? RecordingFrameReceived;

    public bool IsListening { get; private set; }
    public string LastError { get; private set; } = string.Empty;
    public FtxSpectrumFrame? LastValidFrame { get; private set; }
    internal bool IsExternalReconfigurationPending
    {
        get { lock (_gate) return _externalReconfigurationPending; }
    }
    public SdrWaterfallLevels Levels => _settings.ActiveSource == SdrDataSource.SdrConnect
        ? _sdrConnectLevels : _levels;

    public void SetTransmitting(bool isTransmitting)
    {
        lock (_gate)
        {
            if (isTransmitting != _isTransmitting)
            {
                _sdrConnectLevels.PauseSdrConnect();
                _sdrConnectLevels.ResetVisualSmoothing();
            }
            _isTransmitting = isTransmitting;
        }
    }

    public void Configure(SdrSpectrumSettings settings, double waterfallBrightnessDb = 0)
    {
        if (_disposed)
            return;
        bool resetDataAvailability;
        lock (_gate)
        {
            _sdrConnectLevels.ConfigureSdrConnect(settings.SdrConnectWaterfall, waterfallBrightnessDb);
            resetDataAvailability = (settings.Enabled || settings.ActiveSource == SdrDataSource.SdrConnect)
                && (!_settings.Enabled && _settings.ActiveSource != SdrDataSource.SdrConnect
                || _settings.ActiveSource != settings.ActiveSource
                || _settings.ListenAddress != settings.ListenAddress
                || _settings.Port != settings.Port);
            if (_settings.Enabled == settings.Enabled
                && _settings.ActiveSource == settings.ActiveSource
                && _settings.ListenAddress == settings.ListenAddress
                && _settings.Port == settings.Port
                && _settings.DataTimeoutMilliseconds == settings.DataTimeoutMilliseconds)
            {
                _settings = settings;
                _levels.SetDynamicRange(settings.DynamicRangeDb);
                return;
            }
            _settings = settings;
            if (resetDataAvailability || (!settings.Enabled && settings.ActiveSource != SdrDataSource.SdrConnect))
            {
                _externalReconfigurationPending = false;
                LastValidFrame = null;
                _lastValidIntensitySnapshot = null;
                _lastValidTimestamp = 0;
                _streamId = 0;
                _history.Clear();
                _historySnapshot = [];
                _sdrConnectLevels.ResetVisualSmoothing();
            }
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
        LastError = string.Empty;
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
        var failureReported = false;
        var lastWarningTimestamp = 0L;
        while (!cancellation.IsCancellationRequested)
        {
            UdpClient? client = null;
            var retry = false;
            try
            {
                client = new UdpClient(AddressFamily.InterNetwork);
                client.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, false);
                client.Client.Bind(new IPEndPoint(address, port));
                lock (_gate)
                {
                    if (cancellation.IsCancellationRequested)
                        return;
                    IsListening = true;
                    LastError = string.Empty;
                }
                failureReported = false;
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
                        frame = frame with
                        {
                            DiagnosticTiming = new SdrFrameTiming
                            {
                                Datagram = result.Buffer,
                                Received = received,
                                ReceivedUtcUs = receivedUtcUs,
                                Parsed = Stopwatch.GetTimestamp()
                            }
                        };
                        SdrTimingDiagnostics.Received(frame);
                    }
                    if (!cancellation.IsCancellationRequested)
                        AcceptFrame(frame, SdrDataSource.SdRuno);
                }

            }
            catch (OperationCanceledException) { }
            catch (SocketException exception) when (!cancellation.IsCancellationRequested)
            {
                lock (_gate)
                {
                    if (cancellation.IsCancellationRequested)
                        return;
                    IsListening = false;
                    LastError = exception.Message;
                }
                if (!failureReported)
                {
                    if (lastWarningTimestamp == 0 || Stopwatch.GetElapsedTime(lastWarningTimestamp) >= TimeSpan.FromSeconds(30))
                    {
                        Trace.TraceWarning($"SDR spectrum UDP receiver: {exception.Message}");
                        lastWarningTimestamp = Stopwatch.GetTimestamp();
                    }
                    StateChanged?.Invoke();
                    failureReported = true;
                }
                retry = true;
            }
            catch (Exception exception)
            {
                lock (_gate)
                {
                    if (cancellation.IsCancellationRequested)
                        return;
                    LastError = exception.Message;
                }
                Trace.TraceWarning($"SDR spectrum UDP receiver: {exception.Message}");
                StateChanged?.Invoke();
            }
            finally
            {
                client?.Dispose();
                if (!cancellation.IsCancellationRequested)
                {
                    lock (_gate)
                    {
                        if (!cancellation.IsCancellationRequested)
                            IsListening = false;
                    }
                    StateChanged?.Invoke();
                }
            }
            if (!retry)
                return;
            try { await Task.Delay(TimeSpan.FromSeconds(3), cancellation).ConfigureAwait(false); }
            catch (OperationCanceledException) { return; }
        }
    }

    internal void InvalidateExternalFrames()
    {
        lock (_gate)
        {
            if (_settings.ActiveSource != SdrDataSource.SdrConnect)
                return;
            LastValidFrame = null;
            _lastValidTimestamp = 0;
            _history.Clear();
            _historySnapshot = [];
            _dataAvailabilityTimestamp = Stopwatch.GetTimestamp();
            _externalReconfigurationPending = true;
        }
        StateChanged?.Invoke();
    }

    internal void AcceptFrame(FtxSpectrumFrame frame, SdrDataSource source)
    {
        var updateLevels = false;
        lock (_gate)
        {
            if (_disposed || (source == SdrDataSource.SdRuno
                    ? !_settings.Enabled || _settings.ActiveSource == SdrDataSource.SdrConnect
                    : source != SdrDataSource.SdrConnect || _settings.ActiveSource != source))
                return;
            PublishRecordingFrame(frame);
            if (!frame.FrequencyTrusted)
            {
                if (source == SdrDataSource.SdrConnect)
                    _sdrConnectLevels.PauseSdrConnect();
                if (!_isTransmitting)
                    PublishDetectionFrame(frame);
                return;
            }
            _dataAvailabilityTimestamp = Stopwatch.GetTimestamp();
            if (source == SdrDataSource.SdrConnect)
                _externalReconfigurationPending = false;
            if (_streamId != 0 && _streamId != frame.StreamId)
            {
                _history.Clear();
                _historySnapshot = [];
            }
            _streamId = frame.StreamId;
            if (source == SdrDataSource.SdrConnect && !_isTransmitting)
                _sdrConnectLevels.Observe(frame, Stopwatch.GetTimestamp(), _settings.DataTimeoutMilliseconds);
            if (!_isTransmitting || !_settings.FreezeDuringTx)
            {
                LastValidFrame = frame;
                _lastValidIntensitySnapshot = source == SdrDataSource.SdrConnect
                    ? _sdrConnectLevels.GetIntensitySnapshot() : null;
                _lastValidTimestamp = Stopwatch.GetTimestamp();
                _history.AddLast(frame);
                var maxFrames = Math.Max(50, Math.Min(512, _settings.HistorySeconds * _settings.MaxFps));
                while (_history.Count > maxFrames)
                    _history.RemoveFirst();
                _historySnapshot = [.. _history];
                if (SdrTimingDiagnostics.Enabled)
                    SdrTimingDiagnostics.Stored(frame);
                updateLevels = true;
            }
            if (!_isTransmitting)
                PublishDetectionFrame(frame);
        }
        if (updateLevels && source == SdrDataSource.SdRuno)
            _levels.Observe(frame);
        StateChanged?.Invoke();
    }

    private void PublishDetectionFrame(FtxSpectrumFrame frame)
    {
        try { FrameReceived?.Invoke(frame); }
        catch (Exception exception)
        {
            Trace.TraceError($"SDR frame subscriber failed: {exception}");
        }
    }

    private void PublishRecordingFrame(FtxSpectrumFrame frame)
    {
        try { RecordingFrameReceived?.Invoke(frame, _isTransmitting); }
        catch (Exception exception)
        {
            Trace.TraceError($"SDR recording subscriber failed: {exception}");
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
        => TryGetCurrentPresentation(out frame, out history, out receivedTimestamp, out _, out _);

    internal bool TryGetCurrentPresentation(out FtxSpectrumFrame? frame,
        out IReadOnlyList<FtxSpectrumFrame> history, out long receivedTimestamp,
        out SdrWaterfallLevels levels, out byte[]? intensitySnapshot)
    {
        lock (_gate)
        {
            frame = LastValidFrame;
            history = _historySnapshot;
            receivedTimestamp = _lastValidTimestamp;
            levels = Levels;
            intensitySnapshot = _lastValidIntensitySnapshot;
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
