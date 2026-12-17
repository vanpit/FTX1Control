using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace FTX1Control.Services;

internal sealed record SsbDetectionAnalysisSnapshot(
    long AnalysisId,
    long? BaseAnalysisId,
    long? TemporalAnalysisId,
    int TemporalWindowsAnalyzed,
    DateTime AnalysisUtc,
    long MonotonicTicks,
    long SettingsRevision,
    SsbMode Mode,
    int Sensitivity,
    bool BaseDiagnosticsChanged,
    bool TemporalDiagnosticsChanged,
    SsbFrameIdentity? BaseFrame,
    IReadOnlyList<SsbFrameIdentity> TemporalFrames,
    IReadOnlyList<SsbDetection> Detections,
    SsbDiagnosticProfile? DiagnosticProfile,
    SsbTemporalDiagnosticsSnapshot TemporalStatistics);

internal sealed class SsbDetectionWorker : IDisposable
{
    private readonly object _gate = new();
    private readonly SsbFrameIdentityTracker _identityTracker = new();
    private readonly SsbSignalDetector _detector = new();
    private readonly SsbTemporalAnalyzer _temporalAnalyzer = new();
    private readonly SsbConfidenceEstimator _confidenceEstimator = new();
    private const int TemporalQueueCapacity = 128;
    private readonly Queue<(FtxSpectrumFrame Frame, DateTime ReceivedUtc, SsbFrameIdentity Identity)> _temporalQueue = new();
    private FtxSpectrumFrame? _pending;
    private SsbFrameIdentity? _pendingIdentity;
    private DateTime _pendingReceivedUtc;
    private IReadOnlyList<SsbDetection> _snapshot = Array.Empty<SsbDetection>();
    private IReadOnlyList<SsbDetection> _combinedTracks = Array.Empty<SsbDetection>();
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
    private int _resultsDelaySeconds;
    private long _resultsDelayStartedTimestamp;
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
    private long _analysisSequence;
    private long _baseAnalysisSequence;
    private long _temporalAnalysisSequence;
    private long _baseProcessCalls;
    private long _frameWaitTicks;
    private long _maximumFrameWaitTicks;
    private long _framesProcessed;
    private DateTime? _firstProcessedUtc;
    private DateTime? _lastProcessedUtc;
    private IReadOnlyList<SsbCandidateDiagnostics> _lastPublishedBaseCandidates = Array.Empty<SsbCandidateDiagnostics>();
    private SsbTemporalDiagnosticsSnapshot? _lastPublishedTemporalDiagnostics;
    private long _lastPublishedDiagnosticSettingsRevision = -1;

    internal event Action<SsbDetectionAnalysisSnapshot>? AnalysisCompleted;

    public void Configure(bool enabled, SsbMode? mode, int sensitivity, bool transmitting,
        int timeoutMilliseconds, int resultsDelaySeconds = 0)
    {
        if (resultsDelaySeconds is < 0 or > 10)
            throw new ArgumentOutOfRangeException(nameof(resultsDelaySeconds));
        lock (_gate)
        {
            if (_disposed || (_enabled == enabled && _mode == mode
                && _sensitivity == sensitivity && _transmitting == transmitting
                && _timeoutMilliseconds == timeoutMilliseconds
                && _resultsDelaySeconds == resultsDelaySeconds))
                return;
            var detectorConfigurationChanged = _enabled != enabled || _mode != mode;
            var transmitChanged = _transmitting != transmitting;
            var resultsDelayChanged = _resultsDelaySeconds != resultsDelaySeconds;
            _enabled = enabled;
            _mode = mode;
            _sensitivity = sensitivity;
            _transmitting = transmitting;
            _timeoutMilliseconds = timeoutMilliseconds;
            _resultsDelaySeconds = resultsDelaySeconds;
            _settingsRevision++;
            if (detectorConfigurationChanged || resultsDelayChanged)
            {
                _resultsDelayStartedTimestamp = 0;
                if (resultsDelayChanged && !detectorConfigurationChanged)
                {
                    _snapshot = [];
                    _profile = null;
                    _hasFreshAnalysis = false;
                }
            }
            if (transmitChanged)
            {
                _temporalGeneration++;
                _pending = null;
                _temporalQueue.Clear();
                _hasFreshAnalysis = false;
                _profile = null;
                _temporalStatistics = null;
                if (!_transmitting)
                    _resultsDelayStartedTimestamp = 0;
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
                var updatedSnapshot = _snapshot.Select(detection => detection with
                {
                    FrequencyHz = SsbSignalDetector.RoundAbsoluteFrequency(
                        detection.EstimatedFrequencyHz + (detection.Mode == SsbMode.Usb
                            ? -options.CarrierOffsetHz : options.CarrierOffsetHz), options.FrequencyRasterHz)
                });
                if (options.LimitToIaruRegion1SsbRanges)
                    updatedSnapshot = updatedSnapshot.Where(detection =>
                        !IaruRegion1BandPlan.IsOutsideSsbEmissionRanges(detection));
                _snapshot = Array.AsReadOnly(updatedSnapshot.ToArray());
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
        => SubmitIdentified(frame, _identityTracker.Observe(frame));

    internal void SubmitIdentified(FtxSpectrumFrame frame, SsbFrameIdentity identity)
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
                }, receivedUtc, identity));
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
                _resultsDelayStartedTimestamp = now;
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
                _resultsDelayStartedTimestamp = now;
            }
            if (_resultsDelayStartedTimestamp == 0)
                _resultsDelayStartedTimestamp = now;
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
                _temporalQueue.Enqueue((owned, receivedUtc, identity));
                _maximumTemporalQueueLength = Math.Max(_maximumTemporalQueueLength, _temporalQueue.Count);
            }
            _pending = owned;
            _pendingIdentity = identity;
            _pendingReceivedUtc = receivedUtc;
            StartWorker();
        }
    }

    public SsbDiagnosticProfile? GetProfile()
    {
        lock (_gate)
            return !_transmitting && _hasFreshAnalysis && _diagnostics && _lastFrameTimestamp != 0
                && ResultsDelayElapsed()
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
                && ResultsDelayElapsed()
                && Stopwatch.GetElapsedTime(_lastFrameTimestamp).TotalMilliseconds <= _timeoutMilliseconds
                ? _snapshot : Array.Empty<SsbDetection>();
    }

    internal bool TryGetCurrentSnapshot(out IReadOnlyList<SsbDetection> snapshot)
    {
        lock (_gate)
        {
            var current = !_transmitting && _enabled && _hasFreshAnalysis && _lastFrameTimestamp != 0
                && ResultsDelayElapsed()
                && Stopwatch.GetElapsedTime(_lastFrameTimestamp).TotalMilliseconds <= _timeoutMilliseconds;
            snapshot = current ? _snapshot : Array.Empty<SsbDetection>();
            return current;
        }
    }

    private bool ResultsDelayElapsed() =>
        _resultsDelaySeconds == 0
        || _resultsDelayStartedTimestamp != 0
            && Stopwatch.GetElapsedTime(_resultsDelayStartedTimestamp).TotalSeconds >= _resultsDelaySeconds;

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
            SsbFrameIdentity? frameIdentity;
            DateTime receivedUtc;
            (FtxSpectrumFrame Frame, DateTime ReceivedUtc, SsbFrameIdentity Identity)[] temporalFrames;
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
                frameIdentity = _pendingIdentity;
                receivedUtc = _pendingReceivedUtc;
                _pending = null;
                _pendingIdentity = null;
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
                ProcessBatch(frame, frameIdentity, receivedUtc, temporalFrames, mode, sensitivity, generation,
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
        ProcessBatch(frame, _identityTracker.Observe(frame), DateTime.UtcNow, [], mode, sensitivity, generation, _temporalGeneration,
            settingsRevision, options, diagnostics, _timeoutMilliseconds);
    }

    private void ProcessBatch(FtxSpectrumFrame? frame, SsbFrameIdentity? frameIdentity, DateTime receivedUtc,
        (FtxSpectrumFrame Frame, DateTime ReceivedUtc, SsbFrameIdentity Identity)[] temporalFrames, SsbMode mode,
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
            _combinedTracks = Array.Empty<SsbDetection>();
            _workerGeneration = generation;
        }
        var temporalBefore = _temporalAnalyzer.CaptureState();
        var previousTemporalGeneration = _workerTemporalGeneration;
        var before = _detector.CaptureState();
        var completed = false;
        try
        {
            ProcessBatchCore(frame, frameIdentity, receivedUtc, temporalFrames, mode, sensitivity, generation,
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

    private void ProcessBatchCore(FtxSpectrumFrame? frame, SsbFrameIdentity? frameIdentity, DateTime receivedUtc,
        (FtxSpectrumFrame Frame, DateTime ReceivedUtc, SsbFrameIdentity Identity)[] temporalFrames, SsbMode mode,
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
        var analyzedWindowsBefore = _temporalAnalyzer.AnalyzedWindows;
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
        var baseDetections = options.LimitToIaruRegion1SsbRanges
            ? _detector.GetSnapshot().Where(detection => !IaruRegion1BandPlan.IsOutsideSsbEmissionRanges(detection)).ToArray()
            : _detector.GetSnapshot();
        _temporalAnalyzer.UpdateBaseDetections(baseDetections);
        var previousTemporal = _temporalAnalyzer.GetDetections();
        var narrowbandMasks = _detector.GetNarrowbandMasks();
        var masksChanged = _temporalAnalyzer.UpdateNarrowbandMasks(narrowbandMasks);
        var stationaryFilter = _detector.CreateStationaryEmissionFilter(options);
        foreach (var item in temporalFrames)
        {
            if (DiscardIfStale(before, temporalBefore, previousTemporalGeneration,
                generation, temporalGeneration, settingsRevision))
                return;
            RecordFrameWait(item.ReceivedUtc);
            _temporalAnalyzer.Observe(item.Frame, item.ReceivedUtc, false, item.Identity);
            _temporalAnalyzer.ProcessReadyWindows(stationaryFilter);
        }
        if (temporalFrames.Length == 0)
            _temporalAnalyzer.ProcessReadyWindows(stationaryFilter);
        var temporalDetections = options.LimitToIaruRegion1SsbRanges
            ? _temporalAnalyzer.GetDetections().Where(detection => !IaruRegion1BandPlan.IsOutsideSsbEmissionRanges(detection)).ToArray()
            : _temporalAnalyzer.GetDetections();
        var matchingTemporal = options.LimitToIaruRegion1SsbRanges
            ? _temporalAnalyzer.GetMatchingDetections().Where(detection => !IaruRegion1BandPlan.IsOutsideSsbEmissionRanges(detection)).ToArray()
            : _temporalAnalyzer.GetMatchingDetections();
        var previousTracks = stationaryFilter is null ? _combinedTracks
            : _combinedTracks.Where(detection => !stationaryFilter(
                detection.BandStartFrequencyHz, detection.BandEndFrequencyHz)).ToArray();
        if (masksChanged && options.Temporal.Mode == SsbTemporalMode.AdditionalDetections
            && options.Temporal.Combination == SsbDetectionCombination.And)
            previousTracks = SsbDetectionCombiner.RevalidateHeldAfterMaskChange(
                previousTracks, previousTemporal, temporalDetections, options);
        var combined = SsbDetectionCombiner.Combine(baseDetections, matchingTemporal, previousTracks, options, receivedUtc);
        var and = options.Temporal.Mode == SsbTemporalMode.AdditionalDetections
            && options.Temporal.Combination == SsbDetectionCombination.And;
        IReadOnlyList<SsbDetection> snapshot = and ? combined.Detections
            : temporalDetections.Count == 0 ? baseDetections
            : Array.AsReadOnly(baseDetections.Concat(temporalDetections).ToArray());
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
            BaseAnalysesPerSecond = duration > 0 ? _baseAnalyses / duration : 0,
            NarrowbandMasks = _detector.GetNarrowbandMasks(),
            CombinationMatches = combined.Matches
        };
        var profile = diagnostics ? MergeTemporalDiagnostics(_detector.GetProfile(), stats) : null;
        if (profile?.Snapshot is { } source && source.Options != options)
            profile = null;
        var temporalWindowsAnalyzed = Math.Max(0, stats.AnalyzedWindows - analyzedWindowsBefore);
        var currentBaseCandidates = profile?.Candidates ?? Array.Empty<SsbCandidateDiagnostics>();
        var baseDiagnosticsChanged = settingsRevision != _lastPublishedDiagnosticSettingsRevision
            || !CandidateListsEqual(_lastPublishedBaseCandidates, currentBaseCandidates);
        var temporalDiagnosticsChanged = settingsRevision != _lastPublishedDiagnosticSettingsRevision
            || !TemporalDiagnosticsEqual(_lastPublishedTemporalDiagnostics, stats);
        bool stale;
        SsbDetectionAnalysisSnapshot? completedAnalysis = null;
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
                _combinedTracks = and ? combined.Detections : Array.Empty<SsbDetection>();
                _snapshot = Array.AsReadOnly(_confidenceEstimator.Update(
                    snapshot, stats, receivedUtc).ToArray());
                _profile = profile;
                _temporalStatistics = stats;
                _appliedSettingsRevision = settingsRevision;
                _lastPublishedBaseCandidates = currentBaseCandidates;
                _lastPublishedTemporalDiagnostics = stats;
                _lastPublishedDiagnosticSettingsRevision = settingsRevision;
                if (analyzed)
                    _hasFreshAnalysis = true;
                if (analyzed || temporalWindowsAnalyzed > 0)
                {
                    var baseAnalysisId = analyzed ? ++_baseAnalysisSequence : (long?)null;
                    var temporalAnalysisId = temporalWindowsAnalyzed > 0
                        ? ++_temporalAnalysisSequence : (long?)null;
                    var temporalIdentities = stats.History
                        .Where(historyFrame => historyFrame.Identity.HasValue)
                        .Select(historyFrame => historyFrame.Identity!.Value)
                        .ToArray();
                    completedAnalysis = new SsbDetectionAnalysisSnapshot(
                        ++_analysisSequence,
                        baseAnalysisId,
                        temporalAnalysisId,
                        temporalWindowsAnalyzed,
                        DateTime.UtcNow,
                        Stopwatch.GetTimestamp(),
                        settingsRevision,
                        mode,
                        sensitivity,
                        baseDiagnosticsChanged,
                        temporalDiagnosticsChanged,
                        frameIdentity,
                        temporalIdentities,
                        snapshot,
                        profile,
                        stats);
                }
            }
        }
        if (stale)
        {
            _detector.RestoreDiagnosticState(before);
            _temporalAnalyzer.RestoreState(temporalBefore);
            _workerTemporalGeneration = previousTemporalGeneration;
        }
        else if (completedAnalysis is not null)
            AnalysisCompleted?.Invoke(completedAnalysis);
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

    private SsbDiagnosticProfile? MergeTemporalDiagnostics(SsbDiagnosticProfile? profile, SsbTemporalDiagnosticsSnapshot temporal)
    {
        if (profile is null)
            return null;
        SsbCandidateDiagnostics AttachMatch(SsbCandidateDiagnostics candidate)
        {
            var match = temporal.CombinationMatches
                .Where(item => item.Mode == candidate.Mode
                    && (candidate.IsTemporal ? item.TemporalHz : item.EdgeShapeHz).HasValue)
                .MinBy(item => Math.Abs((candidate.IsTemporal ? item.TemporalHz : item.EdgeShapeHz)!.Value - candidate.EdgeHz));
            var frequency = candidate.IsTemporal ? match?.TemporalHz : match?.EdgeShapeHz;
            return frequency.HasValue && Math.Abs(frequency.Value - candidate.EdgeHz) <= 100
                ? candidate with { CombinationMatch = match } : candidate;
        }
        var temporalCandidates = temporal.Candidates.Select(AttachMatch).ToArray();
        var baseCandidates = profile.Candidates.Select(AttachMatch).ToArray();
        var snapshot = profile.Snapshot is { } source
            ? source with
            {
                TemporalOptions = temporal.Options,
                TemporalHistory = temporal.History,
                Candidates = baseCandidates,
                TemporalCandidates = temporalCandidates,
                TemporalStatistics = temporal,
                CombinationMatches = temporal.CombinationMatches
            }
            : null;
        return profile with
        {
            Candidates = baseCandidates,
            TemporalCandidates = temporalCandidates,
            Snapshot = snapshot
        };
    }

    private static bool TemporalDiagnosticsEqual(
        SsbTemporalDiagnosticsSnapshot? left, SsbTemporalDiagnosticsSnapshot right) =>
        left is not null
        && left.Options == right.Options
        && CandidateListsEqual(left.Candidates, right.Candidates)
        && left.RecentRejections.SequenceEqual(right.RecentRejections)
        && left.LatestNonMaximumFrequencies.SequenceEqual(right.LatestNonMaximumFrequencies)
        && left.NarrowbandMasks.SequenceEqual(right.NarrowbandMasks)
        && left.CombinationMatches.SequenceEqual(right.CombinationMatches)
        && left.ObservationRejections.Count == right.ObservationRejections.Count
        && left.ObservationRejections.All(item =>
            right.ObservationRejections.TryGetValue(item.Key, out var value) && value == item.Value);

    private static bool CandidateListsEqual(
        IReadOnlyList<SsbCandidateDiagnostics> left, IReadOnlyList<SsbCandidateDiagnostics> right)
    {
        if (ReferenceEquals(left, right))
            return true;
        if (left.Count != right.Count)
            return false;
        for (var index = 0; index < left.Count; index++)
        {
            var first = left[index];
            var second = right[index];
            if (!DoubleEquals(first.EdgeHz, second.EdgeHz) || first.Mode != second.Mode
                || !DoubleEquals(first.Score, second.Score)
                || !DictionaryEquals(first.Components, second.Components)
                || !first.Measurements.SequenceEqual(second.Measurements)
                || !first.Regions.SequenceEqual(second.Regions)
                || first.BeforeSelection != second.BeforeSelection || first.Status != second.Status
                || first.Reason != second.Reason || first.ConflictHz != second.ConflictHz
                || first.TrackBefore != second.TrackBefore || first.TrackAfter != second.TrackAfter
                || first.Confirmation != second.Confirmation
                || !NullableMeasurementsEqual(first.StabilizationMeasurements, second.StabilizationMeasurements)
                || !NullableMeasurementsEqual(first.LiveActivityMeasurements, second.LiveActivityMeasurements)
                || first.PreviousEdgeEligible != second.PreviousEdgeEligible
                || !NullableDoubleEquals(first.PreviousEdgeScore, second.PreviousEdgeScore)
                || !NullableDictionaryEquals(first.ConflictMetrics, second.ConflictMetrics)
                || first.IsTemporal != second.IsTemporal || first.CombinationMatch != second.CombinationMatch)
                return false;
        }
        return true;
    }

    private static bool NullableMeasurementsEqual(
        IReadOnlyList<SsbDiagnosticMeasurement>? left, IReadOnlyList<SsbDiagnosticMeasurement>? right) =>
        left is null ? right is null : right is not null && left.SequenceEqual(right);

    private static bool DictionaryEquals(
        IReadOnlyDictionary<string, double> left, IReadOnlyDictionary<string, double> right) =>
        left.Count == right.Count && left.All(item =>
            right.TryGetValue(item.Key, out var value) && DoubleEquals(item.Value, value));

    private static bool NullableDictionaryEquals(
        IReadOnlyDictionary<string, double>? left, IReadOnlyDictionary<string, double>? right) =>
        left is null ? right is null : right is not null && DictionaryEquals(left, right);

    private static bool NullableDoubleEquals(double? left, double? right) =>
        left.HasValue ? right.HasValue && DoubleEquals(left.Value, right.Value) : !right.HasValue;

    private static bool DoubleEquals(double left, double right) =>
        left == right || double.IsNaN(left) && double.IsNaN(right);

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
