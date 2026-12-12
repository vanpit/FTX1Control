using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace FTX1Control.Services;

internal sealed class SsbDetectionWorker : IDisposable
{
    private readonly object _gate = new();
    private readonly SsbSignalDetector _detector = new();
    private readonly SsbTemporalAnalyzer _temporalAnalyzer = new();
    private FtxSpectrumFrame? _pending;
    private IReadOnlyList<SsbDetection> _snapshot = Array.Empty<SsbDetection>();
    private SsbDiagnosticProfile? _profile;
    private SsbDetectorOptions _options = new();
    private bool _diagnostics;
    private (uint Stream, uint Rate, ushort Fft, int Bins)? _geometry;
    private SsbMode? _mode;
    private bool _enabled;
    private bool _transmitting;
    private bool _hasFreshAnalysis;
    private bool _running;
    private bool _disposed;
    private bool _faulted;
    private int _sensitivity = 50;
    private int _timeoutMilliseconds = 2000;
    private long _lastFrameTimestamp;
    private long _generation;
    private long _workerGeneration = -1;
    private long _settingsRevision;

    public void Configure(bool enabled, SsbMode? mode, int sensitivity, bool transmitting,
        int timeoutMilliseconds)
    {
        lock (_gate)
        {
            if (_disposed || (_enabled == enabled && _mode == mode
                && _sensitivity == sensitivity && _transmitting == transmitting
                && _timeoutMilliseconds == timeoutMilliseconds))
                return;
            var detectorConfigurationChanged = _enabled != enabled || _mode != mode;
            var transmitChanged = _transmitting != transmitting;
            _enabled = enabled;
            _mode = mode;
            _sensitivity = sensitivity;
            _transmitting = transmitting;
            _timeoutMilliseconds = timeoutMilliseconds;
            _settingsRevision++;
            if (transmitChanged)
            {
                _pending = null;
                _hasFreshAnalysis = false;
                _profile = null;
            }
            if (detectorConfigurationChanged)
            {
                _generation++;
                _pending = null;
                _snapshot = [];
                _profile = null;
                _geometry = null;
                _lastFrameTimestamp = 0;
                _hasFreshAnalysis = false;
                _faulted = false;
            }
            UpdateTemporalConfiguration();
        }
    }

    public void ConfigureDetector(SsbDetectorOptions options, bool diagnostics)
    {
        lock (_gate)
        {
            if (_disposed)
                return;
            if (_options != options)
            {
                var strengthOnly = _options with { DirectionalTrackingStrength = options.DirectionalTrackingStrength } == options;
                _options = options;
                _settingsRevision++;
                _profile = null;
                _detector.ConfigureOutput(options, strengthOnly ? null : DateTime.UtcNow);
                if (_workerGeneration == _generation)
                    _snapshot = _detector.GetSnapshot();
                UpdateTemporalConfiguration();
            }
            if (_diagnostics != diagnostics)
            {
                _diagnostics = diagnostics;
                _settingsRevision++;
                _profile = null;
            }
        }
    }

    public void Submit(FtxSpectrumFrame frame)
    {
        var receivedUtc = DateTime.UtcNow;
        lock (_gate)
        {
            if (_disposed || _faulted || !_enabled || _transmitting || _mode is null)
                return;
            if (!frame.FrequencyTrusted)
            {
                _pending = null;
                _temporalAnalyzer.Observe(frame, receivedUtc, _transmitting);
                return;
            }
            var geometry = (frame.StreamId, frame.SampleRateHz, frame.FftSize, frame.SpectrumData.Length);
            var now = Stopwatch.GetTimestamp();
            if (_geometry != geometry || (frame.Flags & 0x0006) != 0 || (_lastFrameTimestamp != 0
                && Stopwatch.GetElapsedTime(_lastFrameTimestamp, now).TotalMilliseconds > _timeoutMilliseconds))
            {
                _geometry = geometry;
                _generation++;
                _snapshot = [];
                _profile = null;
                _hasFreshAnalysis = false;
            }
            _lastFrameTimestamp = now;
            _temporalAnalyzer.Observe(frame, receivedUtc, _transmitting);
            _pending = frame;
            if (_running)
                return;
            _running = true;
            _ = Task.Run(ProcessPending);
        }
    }

    public SsbDiagnosticProfile? GetProfile()
    {
        lock (_gate)
            return !_transmitting && _hasFreshAnalysis && _diagnostics && _lastFrameTimestamp != 0
                && Stopwatch.GetElapsedTime(_lastFrameTimestamp).TotalMilliseconds <= _timeoutMilliseconds
                ? _profile : null;
    }

    internal SsbTemporalDiagnosticsSnapshot? GetTemporalStatistics()
    {
        if (!Monitor.TryEnter(_gate))
            return null;
        try
        {
            return _temporalAnalyzer.GetDiagnosticsSnapshot();
        }
        finally { Monitor.Exit(_gate); }
    }

    public IReadOnlyList<SsbDetection> GetSnapshot()
    {
        lock (_gate)
            return !_transmitting && _hasFreshAnalysis && _lastFrameTimestamp != 0
                && Stopwatch.GetElapsedTime(_lastFrameTimestamp).TotalMilliseconds <= _timeoutMilliseconds
                ? _snapshot : Array.Empty<SsbDetection>();
    }

    public long? FindNext(long frequencyHz, bool seekRight, char? mode)
    {
        int raster;
        lock (_gate) raster = _options.FrequencyRasterHz;
        return FindNext(GetSnapshot(), frequencyHz, seekRight, mode, raster);
    }

    internal static long? FindNext(IReadOnlyList<SsbDetection> detections, long frequencyHz,
        bool seekRight, char? mode, int raster)
    {
        var snapshot = detections.Where(detection => mode switch
        {
            '1' => detection.Mode == SsbMode.Lsb,
            '2' => detection.Mode == SsbMode.Usb,
            _ => true
        }).ToArray();
        var current = snapshot.OrderBy(d => Math.Abs((double)d.FrequencyHz - frequencyHz))
            .ThenBy(d => d.FrequencyHz).FirstOrDefault();
        var currentFrequency = current is not null
            && Math.Abs((double)current.FrequencyHz - frequencyHz) <= raster / 2d
                ? (long?)current.FrequencyHz : null;
        SsbDetection? best = null;
        var targets = new HashSet<long>();
        foreach (var detection in snapshot)
        {
            if (!targets.Add(detection.FrequencyHz) || detection.FrequencyHz == currentFrequency)
                continue;
            var distance = seekRight
                ? (double)detection.FrequencyHz - frequencyHz
                : frequencyHz - (double)detection.FrequencyHz;
            if (distance <= 0)
                continue;
            if (seekRight)
            {
                if (best is null || detection.FrequencyHz < best.FrequencyHz)
                    best = detection;
            }
            else if (best is null || detection.FrequencyHz > best.FrequencyHz)
            {
                best = detection;
            }
        }
        return best?.FrequencyHz;
    }

    public SsbDetection? FindNearest(long frequencyHz)
    {
        SsbDetection? nearest = null;
        var distance = double.PositiveInfinity;
        foreach (var detection in GetSnapshot())
        {
            var candidateDistance = Math.Abs((double)detection.FrequencyHz - frequencyHz);
            if (candidateDistance < distance)
            {
                nearest = detection;
                distance = candidateDistance;
            }
        }
        return nearest;
    }

    private void ProcessPending()
    {
        while (true)
        {
            FtxSpectrumFrame frame;
            SsbMode mode;
            int sensitivity;
            long generation;
            long settingsRevision;
            SsbDetectorOptions options;
            bool diagnostics;
            lock (_gate)
            {
                if (_disposed || _transmitting || _pending is not { } latest || _mode is not { } currentMode)
                {
                    _running = false;
                    return;
                }
                frame = latest;
                _pending = null;
                mode = currentMode;
                sensitivity = _sensitivity;
                generation = _generation;
                settingsRevision = _settingsRevision;
                options = _options;
                diagnostics = _diagnostics;
            }
            try
            {
                ProcessFrame(frame, mode, sensitivity, generation, settingsRevision, options, diagnostics);
            }
            catch (Exception exception)
            {
                Trace.TraceError($"SSB detection stopped: {exception}");
                lock (_gate)
                {
                    if (!_transmitting && generation == _generation && settingsRevision == _settingsRevision)
                    {
                        _faulted = true;
                        _snapshot = [];
                        _profile = null;
                        _pending = null;
                    }
                }
            }
        }
    }

    private void ProcessFrame(FtxSpectrumFrame frame, SsbMode mode, int sensitivity, long generation,
        long settingsRevision, SsbDetectorOptions options, bool diagnostics)
    {
        lock (_gate)
        {
            if (_disposed || _transmitting || generation != _generation || settingsRevision != _settingsRevision)
                return;
            if (_workerGeneration != generation)
            {
                _detector.Reset();
                _workerGeneration = generation;
            }
            var analyzed = _detector.Process(frame, mode, sensitivity, DateTime.UtcNow, options, diagnostics);
            var baseDetections = _detector.GetSnapshot();
            _temporalAnalyzer.UpdateBaseDetections(baseDetections);
            _temporalAnalyzer.ProcessReadyWindows();
            var temporalDetections = _temporalAnalyzer.GetDetections();
            _snapshot = temporalDetections.Count == 0
                ? baseDetections
                : Array.AsReadOnly(baseDetections.Concat(temporalDetections).ToArray());
            _profile = _diagnostics && diagnostics ? MergeTemporalDiagnostics(_detector.GetProfile()) : null;
            if (analyzed)
                _hasFreshAnalysis = true;
        }
    }

    private SsbDiagnosticProfile? MergeTemporalDiagnostics(SsbDiagnosticProfile? profile)
    {
        var temporal = _temporalAnalyzer.GetDiagnosticsSnapshot();
        if (profile is null)
            return null;
        var snapshot = profile.Snapshot is { } source
            ? source with
            {
                TemporalOptions = temporal.Options,
                TemporalHistory = temporal.History,
                TemporalCandidates = temporal.Candidates,
                TemporalStatistics = temporal
            }
            : null;
        return profile with
        {
            TemporalCandidates = temporal.Candidates,
            Snapshot = snapshot
        };
    }

    private void UpdateTemporalConfiguration() =>
        _temporalAnalyzer.Configure(_options.Temporal,
            _enabled && !_transmitting && _options.Temporal.Mode != SsbTemporalMode.Disabled,
            _mode, _options, _sensitivity, _timeoutMilliseconds);

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            _generation++;
            _pending = null;
            _snapshot = [];
            _profile = null;
        }
    }
}
