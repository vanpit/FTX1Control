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
    private const int TemporalQueueCapacity = 128;
    private readonly Queue<(FtxSpectrumFrame Frame, DateTime ReceivedUtc)> _temporalQueue = new();
    private FtxSpectrumFrame? _pending;
    private DateTime _pendingReceivedUtc;
    private IReadOnlyList<SsbDetection> _snapshot = Array.Empty<SsbDetection>();
    private SsbDiagnosticProfile? _profile;
    private SsbTemporalDiagnosticsSnapshot? _temporalStatistics;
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
    private long _temporalOverloadFrames;
    private int _maximumTemporalQueueLength;
    private long _staleResults;
    private ulong _centerFrequencyHz;
    private long _temporalGeneration;
    private long _workerTemporalGeneration = -1;
    private long _appliedSettingsRevision = -1;
    private long _baseAnalysisTicks;
    private long _maximumBaseAnalysisTicks;
    private long _baseAnalyses;
    private long _baseProcessCalls;
    private long _frameWaitTicks;
    private long _maximumFrameWaitTicks;
    private long _framesProcessed;
    private DateTime? _firstProcessedUtc;
    private DateTime? _lastProcessedUtc;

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
                _temporalGeneration++;
                _pending = null;
                _temporalQueue.Clear();
                _hasFreshAnalysis = false;
                _profile = null;
                _temporalStatistics = null;
            }
            if (detectorConfigurationChanged)
            {
                _generation++;
                _temporalGeneration++;
                _pending = null;
                _temporalQueue.Clear();
                _snapshot = [];
                _profile = null;
                _geometry = null;
                _lastFrameTimestamp = 0;
                _hasFreshAnalysis = false;
                _faulted = false;
                _centerFrequencyHz = 0;
            }
            StartWorker();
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
                if ((_options.Temporal.Mode == SsbTemporalMode.Disabled)
                    != (options.Temporal.Mode == SsbTemporalMode.Disabled))
                {
                    _temporalGeneration++;
                    _temporalQueue.Clear();
                    _temporalStatistics = null;
                }
                _options = options;
                _faulted = false;
                _settingsRevision++;
                _profile = null;
                _snapshot = Array.AsReadOnly(_snapshot.Select(detection => detection with
                {
                    FrequencyHz = SsbSignalDetector.RoundAbsoluteFrequency(
                        detection.EstimatedFrequencyHz + (detection.Mode == SsbMode.Usb
                            ? -options.CarrierOffsetHz : options.CarrierOffsetHz), options.FrequencyRasterHz)
                }).ToArray());
            }
            if (_diagnostics != diagnostics)
            {
                _diagnostics = diagnostics;
                _settingsRevision++;
                _profile = null;
            }
            StartWorker();
        }
    }

    public void Submit(FtxSpectrumFrame frame)
    {
        var receivedUtc = DateTime.UtcNow;
        lock (_gate)
        {
            if (_disposed || _faulted || !_enabled || _transmitting || _mode is null)
                return;
            if (!frame.FrequencyTrusted || frame.CenterFrequencyHz == 0)
            {
                _pending = null;
                _temporalQueue.Clear();
                _temporalQueue.Enqueue((frame with
                {
                    FrequencyTrusted = false,
                    SpectrumData = (byte[])frame.SpectrumData.Clone()
                }, receivedUtc));
                StartWorker();
                return;
            }
            var geometry = (frame.StreamId, frame.SampleRateHz, frame.FftSize, frame.SpectrumData.Length);
            var now = Stopwatch.GetTimestamp();
            if (_geometry != geometry || (frame.Flags & 0x0006) != 0 || (_lastFrameTimestamp != 0
                && Stopwatch.GetElapsedTime(_lastFrameTimestamp, now).TotalMilliseconds > _timeoutMilliseconds))
            {
                _geometry = geometry;
                _generation++;
                _temporalGeneration++;
                _pending = null;
                _temporalQueue.Clear();
                _snapshot = [];
                _profile = null;
                _temporalStatistics = null;
                _hasFreshAnalysis = false;
            }
            else if (frame.CenterFrequencyHz != 0 && _centerFrequencyHz != 0
                && _centerFrequencyHz != frame.CenterFrequencyHz)
            {
                _settingsRevision++;
                _temporalGeneration++;
                _pending = null;
                _temporalQueue.Clear();
                _profile = null;
                _temporalStatistics = null;
                _hasFreshAnalysis = false;
            }
            if (frame.CenterFrequencyHz != 0)
                _centerFrequencyHz = frame.CenterFrequencyHz;
            _lastFrameTimestamp = now;
            var owned = frame with { SpectrumData = (byte[])frame.SpectrumData.Clone() };
            if (_options.Temporal.Mode != SsbTemporalMode.Disabled)
            {
                if (_temporalQueue.Count == TemporalQueueCapacity)
                {
                    _temporalQueue.Dequeue();
                    _temporalOverloadFrames++;
                }
                _temporalQueue.Enqueue((owned, receivedUtc));
                _maximumTemporalQueueLength = Math.Max(_maximumTemporalQueueLength, _temporalQueue.Count);
            }
            _pending = owned;
            _pendingReceivedUtc = receivedUtc;
            StartWorker();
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
        lock (_gate)
            return _temporalStatistics is { } stats ? stats with
            {
                TemporalQueueLength = _temporalQueue.Count,
                MaximumTemporalQueueLength = _maximumTemporalQueueLength,
                TemporalOverloadFrames = _temporalOverloadFrames,
                StaleResults = _staleResults
            } : null;
    }

    public IReadOnlyList<SsbDetection> GetSnapshot()
    {
        lock (_gate)
            return !_transmitting && _hasFreshAnalysis && _lastFrameTimestamp != 0
                && Stopwatch.GetElapsedTime(_lastFrameTimestamp).TotalMilliseconds <= _timeoutMilliseconds
                ? _snapshot : Array.Empty<SsbDetection>();
    }

    internal bool TryGetCurrentSnapshot(out IReadOnlyList<SsbDetection> snapshot)
    {
        lock (_gate)
        {
            var current = !_transmitting && _enabled && _hasFreshAnalysis && _lastFrameTimestamp != 0
                && Stopwatch.GetElapsedTime(_lastFrameTimestamp).TotalMilliseconds <= _timeoutMilliseconds;
            snapshot = current ? _snapshot : Array.Empty<SsbDetection>();
            return current;
        }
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

    private void StartWorker()
    {
        if (_running || _disposed || _faulted || !_enabled || _transmitting || _mode is null)
            return;
        _running = true;
        _ = Task.Run(ProcessPending);
    }

    private void ProcessPending()
    {
        while (true)
        {
            FtxSpectrumFrame? frame;
            DateTime receivedUtc;
            (FtxSpectrumFrame Frame, DateTime ReceivedUtc)[] temporalFrames;
            SsbMode mode;
            int sensitivity;
            long generation;
            long temporalGeneration;
            long settingsRevision;
            SsbDetectorOptions options;
            bool diagnostics;
            int timeout;
            lock (_gate)
            {
                if (_disposed || !_enabled || _transmitting || _mode is not { } currentMode
                    || (_pending is null && _temporalQueue.Count == 0 && _appliedSettingsRevision == _settingsRevision))
                {
                    _running = false;
                    return;
                }
                frame = _pending;
                receivedUtc = _pendingReceivedUtc;
                _pending = null;
                temporalFrames = _temporalQueue.ToArray();
                _temporalQueue.Clear();
                mode = currentMode;
                sensitivity = _sensitivity;
                generation = _generation;
                temporalGeneration = _temporalGeneration;
                settingsRevision = _settingsRevision;
                options = _options;
                diagnostics = _diagnostics;
                timeout = _timeoutMilliseconds;
            }
            try
            {
                ProcessBatch(frame, receivedUtc, temporalFrames, mode, sensitivity, generation,
                    temporalGeneration, settingsRevision, options, diagnostics, timeout);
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
                        _temporalQueue.Clear();
                        _appliedSettingsRevision = settingsRevision;
                    }
                }
            }
        }
    }

    private void ProcessFrame(FtxSpectrumFrame frame, SsbMode mode, int sensitivity, long generation,
        long settingsRevision, SsbDetectorOptions options, bool diagnostics)
    {
        lock (_gate)
            if (_disposed || _transmitting || generation != _generation || settingsRevision != _settingsRevision)
                return;
        ProcessBatch(frame, DateTime.UtcNow, [], mode, sensitivity, generation, _temporalGeneration,
            settingsRevision, options, diagnostics, _timeoutMilliseconds);
    }

    private void ProcessBatch(FtxSpectrumFrame? frame, DateTime receivedUtc,
        (FtxSpectrumFrame Frame, DateTime ReceivedUtc)[] temporalFrames, SsbMode mode,
        int sensitivity, long generation, long temporalGeneration, long settingsRevision,
        SsbDetectorOptions options, bool diagnostics, int timeout)
    {
        lock (_gate)
        {
            if (_disposed || !_enabled || _transmitting || generation != _generation
                || settingsRevision != _settingsRevision || temporalGeneration != _temporalGeneration)
            {
                _staleResults++;
                return;
            }
        }
        if (_workerGeneration != generation)
        {
            _detector.Reset();
            _workerGeneration = generation;
        }
        var temporalBefore = _temporalAnalyzer.CaptureState();
        var previousTemporalGeneration = _workerTemporalGeneration;
        var before = _detector.CaptureState();
        var completed = false;
        try
        {
            ProcessBatchCore(frame, receivedUtc, temporalFrames, mode, sensitivity, generation,
                temporalGeneration, settingsRevision, options, diagnostics, timeout,
                before, temporalBefore, previousTemporalGeneration);
            completed = true;
        }
        finally
        {
            if (!completed)
            {
                _detector.RestoreDiagnosticState(before);
                _temporalAnalyzer.RestoreState(temporalBefore);
                _workerTemporalGeneration = previousTemporalGeneration;
            }
        }
    }

    private void ProcessBatchCore(FtxSpectrumFrame? frame, DateTime receivedUtc,
        (FtxSpectrumFrame Frame, DateTime ReceivedUtc)[] temporalFrames, SsbMode mode,
        int sensitivity, long generation, long temporalGeneration, long settingsRevision,
        SsbDetectorOptions options, bool diagnostics, int timeout, SsbSignalDetector.DiagnosticState before,
        SsbTemporalAnalyzer temporalBefore, long previousTemporalGeneration)
    {
        if (_workerTemporalGeneration != temporalGeneration)
        {
            _temporalAnalyzer.Configure(options.Temporal, false, mode, options, sensitivity, timeout);
            _workerTemporalGeneration = temporalGeneration;
        }
        _temporalAnalyzer.Configure(options.Temporal, true, mode, options, sensitivity, timeout);
        _detector.ConfigureOutput(options, DateTime.UtcNow);
        var analyzed = false;
        if (frame is { } latest)
        {
            if (temporalFrames.Length == 0)
                RecordFrameWait(receivedUtc);
            var started = Stopwatch.GetTimestamp();
            analyzed = _detector.Process(latest, mode, sensitivity, receivedUtc, options, diagnostics);
            var elapsed = Stopwatch.GetTimestamp() - started;
            _baseAnalysisTicks += elapsed;
            _maximumBaseAnalysisTicks = Math.Max(_maximumBaseAnalysisTicks, elapsed);
            _baseProcessCalls++;
            if (analyzed)
                _baseAnalyses++;
            _firstProcessedUtc ??= receivedUtc;
            _lastProcessedUtc = receivedUtc;
        }
        var baseDetections = _detector.GetSnapshot();
        _temporalAnalyzer.UpdateBaseDetections(baseDetections);
        foreach (var item in temporalFrames)
        {
            if (DiscardIfStale(before, temporalBefore, previousTemporalGeneration,
                generation, temporalGeneration, settingsRevision))
                return;
            RecordFrameWait(item.ReceivedUtc);
            _temporalAnalyzer.Observe(item.Frame, item.ReceivedUtc, false);
            _temporalAnalyzer.ProcessReadyWindows();
        }
        if (temporalFrames.Length == 0)
            _temporalAnalyzer.ProcessReadyWindows();
        var temporalDetections = _temporalAnalyzer.GetDetections();
        var snapshot = temporalDetections.Count == 0
            ? baseDetections
            : Array.AsReadOnly(baseDetections.Concat(temporalDetections).ToArray());
        var profile = diagnostics ? MergeTemporalDiagnostics(_detector.GetProfile()) : null;
        if (profile?.Snapshot is { } source && source.Options != options)
            profile = null;
        var stats = _temporalAnalyzer.GetDiagnosticsSnapshot();
        var duration = _lastProcessedUtc.HasValue && _firstProcessedUtc.HasValue
            ? (_lastProcessedUtc.Value - _firstProcessedUtc.Value).TotalSeconds : 0;
        stats = stats with
        {
            AverageBaseAnalysisMilliseconds = _baseProcessCalls == 0 ? 0
                : _baseAnalysisTicks * 1000d / Stopwatch.Frequency / _baseProcessCalls,
            MaximumBaseAnalysisMilliseconds = _maximumBaseAnalysisTicks * 1000d / Stopwatch.Frequency,
            AverageFrameWaitMilliseconds = _framesProcessed == 0 ? 0
                : _frameWaitTicks / (double)TimeSpan.TicksPerMillisecond / _framesProcessed,
            MaximumFrameWaitMilliseconds = _maximumFrameWaitTicks / (double)TimeSpan.TicksPerMillisecond,
            BaseAnalysesPerSecond = duration > 0 ? _baseAnalyses / duration : 0
        };
        bool stale;
        lock (_gate)
        {
            stale = _disposed || !_enabled || _transmitting || generation != _generation
                || settingsRevision != _settingsRevision || temporalGeneration != _temporalGeneration;
            if (stale)
            {
                _staleResults++;
            }
            else
            {
                _snapshot = snapshot;
                _profile = profile;
                _temporalStatistics = stats;
                _appliedSettingsRevision = settingsRevision;
                if (analyzed)
                    _hasFreshAnalysis = true;
            }
        }
        if (stale)
        {
            _detector.RestoreDiagnosticState(before);
            _temporalAnalyzer.RestoreState(temporalBefore);
            _workerTemporalGeneration = previousTemporalGeneration;
        }
    }

    private bool DiscardIfStale(SsbSignalDetector.DiagnosticState before,
        SsbTemporalAnalyzer temporalBefore, long previousTemporalGeneration,
        long generation, long temporalGeneration, long settingsRevision)
    {
        lock (_gate)
        {
            if (!_disposed && _enabled && !_transmitting && generation == _generation
                && settingsRevision == _settingsRevision && temporalGeneration == _temporalGeneration)
                return false;
            _staleResults++;
        }
        _detector.RestoreDiagnosticState(before);
        _temporalAnalyzer.RestoreState(temporalBefore);
        _workerTemporalGeneration = previousTemporalGeneration;
        return true;
    }

    private void RecordFrameWait(DateTime receivedUtc)
    {
        var ticks = Math.Max(0, (DateTime.UtcNow - receivedUtc).Ticks);
        _frameWaitTicks += ticks;
        _maximumFrameWaitTicks = Math.Max(_maximumFrameWaitTicks, ticks);
        _framesProcessed++;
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

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            _generation++;
            _pending = null;
            _temporalQueue.Clear();
            _snapshot = [];
            _profile = null;
            _temporalStatistics = null;
        }
    }
}
