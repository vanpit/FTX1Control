using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;

namespace FTX1Control.Services;

internal sealed record SsbTemporalFrame(DateTime ReceivedUtc, FtxSpectrumFrame Frame)
{
    public SsbFrameIdentity? Identity { get; init; }
}
internal sealed record SsbTemporalRejection(DateTime WindowEndUtc, double FrequencyHz, string Reason);

internal sealed record SsbTemporalDiagnosticsSnapshot(
    SsbTemporalOptions Options,
    IReadOnlyList<SsbTemporalFrame> History,
    IReadOnlyList<SsbCandidateDiagnostics> Candidates,
    double ObservedInputRateHz,
    int AnalyzedWindows,
    double AverageAnalysisMilliseconds,
    long AverageAllocatedBytes)
{
    public long ReceivedFrames { get; init; }
    public long StoredFrames { get; init; }
    public double ObservedHistoryRateHz { get; init; }
    public int SkippedWindows { get; init; }
    public int InsufficientSamplesWindows { get; init; }
    public int InsufficientCoverageWindows { get; init; }
    public int BacklogWindows { get; init; }
    public double AnalyzedWindowsPerSecond { get; init; }
    public long ReanalyzedWindows { get; init; }
    public long PotentialObservations { get; init; }
    public long AdmittedObservations { get; init; }
    public long LocalMaximumRejections { get; init; }
    public IReadOnlyDictionary<string, long> ObservationRejections { get; init; } = new Dictionary<string, long>();
    public IReadOnlyList<SsbTemporalRejection> RecentRejections { get; init; } = Array.Empty<SsbTemporalRejection>();
    public DateTime? LatestWindowEndUtc { get; init; }
    public IReadOnlyList<double> LatestNonMaximumFrequencies { get; init; } = Array.Empty<double>();
    public int ActiveGroups { get; init; }
    public int ConfirmedGroups { get; init; }
    public int ConfidentGroups { get; init; }
    public int UnconfirmedGroups { get; init; }
    public int LowConfidenceGroups { get; init; }
    public int Conflicts { get; init; }
    public int AdditionalDetections { get; init; }
    public double MaximumAnalysisMilliseconds { get; init; }
    public double AverageBaseAnalysisMilliseconds { get; init; }
    public double MaximumBaseAnalysisMilliseconds { get; init; }
    public double AverageFrameWaitMilliseconds { get; init; }
    public double MaximumFrameWaitMilliseconds { get; init; }
    public double AverageBaseFrameWaitMilliseconds { get; init; }
    public double MaximumBaseFrameWaitMilliseconds { get; init; }
    public double AverageTemporalFrameWaitMilliseconds { get; init; }
    public double MaximumTemporalFrameWaitMilliseconds { get; init; }
    public double BaseAnalysesPerSecond { get; init; }
    public int BaseQueueLength { get; init; }
    public int MaximumBaseQueueLength { get; init; }
    public long BaseOverloadFrames { get; init; }
    public long PublicationOverloadResults { get; init; }
    public int TemporalQueueLength { get; init; }
    public int MaximumTemporalQueueLength { get; init; }
    public long TemporalOverloadFrames { get; init; }
    public long StaleResults { get; init; }
    public IReadOnlyList<SsbNarrowbandMask> NarrowbandMasks { get; init; } = Array.Empty<SsbNarrowbandMask>();
    public IReadOnlyList<SsbDetectionMatch> CombinationMatches { get; init; } = Array.Empty<SsbDetectionMatch>();
}

internal sealed record SsbTemporalReplayResult(
    IReadOnlyList<SsbDetection> Detections,
    SsbTemporalDiagnosticsSnapshot TemporalDiagnostics);

internal sealed class SsbTemporalAnalyzer
{
    private const int MaximumObservationsPerWindow = 256;
    private const int MaximumEvidenceGroups = 2048;
    private const int MaximumInputRateSamples = 1000;

    private sealed record Observation(
        double EdgeHz, double Score, double ShapeConfidence, double SnrDb, double WidthHz,
        double OccupiedFraction, double EdgeContrastDb, double LeakagePenalty, double AsymmetryScore,
        DateTime WindowStartUtc, DateTime WindowEndUtc, bool Contextual);

    private sealed class EvidenceGroup
    {
        internal readonly List<Observation> Observations = [];
    }

    private readonly LinkedList<SsbTemporalFrame> _history = new();
    private readonly List<EvidenceGroup> _groups = [];
    private readonly Queue<DateTime> _inputTimes = new();
    private SsbTemporalOptions _options = new();
    private DateTime? _lastReceivedUtc;
    private DateTime? _measurementStartUtc;
    private DateTime? _nextSampleUtc;
    private DateTime? _nextWindowEndUtc;
    private (uint Stream, uint Rate, ushort Fft, int Bins)? _geometry;
    private SsbMode? _mode;
    private int _sensitivity;
    private SsbDetectorOptions _detectorOptions = new();
    private IReadOnlyList<SsbDetection> _baseDetections = Array.Empty<SsbDetection>();
    private IReadOnlyList<SsbCandidateDiagnostics> _candidates = Array.Empty<SsbCandidateDiagnostics>();
    private IReadOnlyList<SsbDetection> _detections = Array.Empty<SsbDetection>();
    private long _analysisTicks;
    private long _allocatedBytes;
    private long _maxAnalysisTicks;
    private long _receivedFrames;
    private long _storedFrames;
    private long _potentialObservations;
    private long _admittedObservations;
    private long _localMaximumRejections;
    private readonly Queue<SsbTemporalRejection> _recentRejections = new();
    private DateTime? _latestWindowEndUtc;
    private IReadOnlyList<double> _latestNonMaximumFrequencies = Array.Empty<double>();
    private int _insufficientSamplesWindows;
    private int _insufficientCoverageWindows;
    private int _backlogWindows;
    private readonly Dictionary<string, long> _observationRejections = new();
    private int _analyzedWindows;
    private long _reanalyzedWindows;
    private int _timeoutMilliseconds = 2000;
    private bool _enabled;
    private IReadOnlyList<SsbNarrowbandMask> _narrowbandMasks = Array.Empty<SsbNarrowbandMask>();
    private bool _narrowbandMasksChanged;

    internal int AnalyzedWindows => _analyzedWindows;

    internal SsbTemporalAnalyzer CaptureState()
    {
        var state = new SsbTemporalAnalyzer();
        state.RestoreState(this);
        return state;
    }

    internal void RestoreState(SsbTemporalAnalyzer state)
    {
        _history.Clear();
        foreach (var frame in state._history)
            _history.AddLast(frame);
        _groups.Clear();
        foreach (var group in state._groups)
        {
            var copy = new EvidenceGroup();
            copy.Observations.AddRange(group.Observations);
            _groups.Add(copy);
        }
        _inputTimes.Clear();
        foreach (var time in state._inputTimes)
            _inputTimes.Enqueue(time);
        _recentRejections.Clear();
        foreach (var rejection in state._recentRejections)
            _recentRejections.Enqueue(rejection);
        _observationRejections.Clear();
        foreach (var item in state._observationRejections)
            _observationRejections.Add(item.Key, item.Value);
        _options = state._options;
        _lastReceivedUtc = state._lastReceivedUtc;
        _measurementStartUtc = state._measurementStartUtc;
        _nextSampleUtc = state._nextSampleUtc;
        _nextWindowEndUtc = state._nextWindowEndUtc;
        _geometry = state._geometry;
        _mode = state._mode;
        _sensitivity = state._sensitivity;
        _detectorOptions = state._detectorOptions;
        _baseDetections = state._baseDetections;
        _candidates = state._candidates;
        _detections = state._detections;
        _analysisTicks = state._analysisTicks;
        _allocatedBytes = state._allocatedBytes;
        _maxAnalysisTicks = state._maxAnalysisTicks;
        _receivedFrames = state._receivedFrames;
        _storedFrames = state._storedFrames;
        _potentialObservations = state._potentialObservations;
        _admittedObservations = state._admittedObservations;
        _localMaximumRejections = state._localMaximumRejections;
        _latestWindowEndUtc = state._latestWindowEndUtc;
        _latestNonMaximumFrequencies = state._latestNonMaximumFrequencies;
        _insufficientSamplesWindows = state._insufficientSamplesWindows;
        _insufficientCoverageWindows = state._insufficientCoverageWindows;
        _backlogWindows = state._backlogWindows;
        _analyzedWindows = state._analyzedWindows;
        _reanalyzedWindows = state._reanalyzedWindows;
        _timeoutMilliseconds = state._timeoutMilliseconds;
        _enabled = state._enabled;
        _narrowbandMasks = state._narrowbandMasks;
        _narrowbandMasksChanged = state._narrowbandMasksChanged;
    }

    internal void Configure(SsbTemporalOptions options, bool enabled, SsbMode? mode,
        SsbDetectorOptions detectorOptions, int sensitivity, int timeoutMilliseconds)
    {
        var active = enabled && options.Mode != SsbTemporalMode.Disabled;
        if (_options == options && _enabled == active && _mode == mode
            && _detectorOptions == detectorOptions && _sensitivity == sensitivity
            && _timeoutMilliseconds == timeoutMilliseconds)
            return;
        var evidenceOptions = options with
        {
            Mode = SsbTemporalMode.DiagnosticsOnly,
            MinimumIndependentConfirmations = 2,
            MinimumConfidence = 0.4,
            Combination = SsbDetectionCombination.Or,
            MatchToleranceHz = 500,
            CombinedCarrier = SsbCombinedCarrier.EdgeShape
        };
        var previousEvidenceOptions = _options with
        {
            Mode = SsbTemporalMode.DiagnosticsOnly,
            MinimumIndependentConfirmations = 2,
            MinimumConfidence = 0.4,
            Combination = SsbDetectionCombination.Or,
            MatchToleranceHz = 500,
            CombinedCarrier = SsbCombinedCarrier.EdgeShape
        };
        if (previousEvidenceOptions != evidenceOptions || _enabled != active || _mode != mode
            || TemporalClassificationOptions(_detectorOptions) != TemporalClassificationOptions(detectorOptions)
            || _sensitivity != sensitivity)
            Reset();
        _options = options;
        _enabled = active;
        _mode = mode;
        _detectorOptions = detectorOptions;
        _sensitivity = sensitivity;
        _timeoutMilliseconds = timeoutMilliseconds;
        if (_enabled && _mode is not null && _history.Last is { } latest)
            RefreshCandidates(latest.Value.ReceivedUtc);
    }

    private static SsbDetectorOptions TemporalClassificationOptions(SsbDetectorOptions options) =>
        options with
        {
            Aggregation = SsbAggregationMethod.Percentile75,
            HistorySeconds = 3,
            HoldSeconds = 5,
            CarrierOffsetHz = 0,
            FrequencyRasterHz = 100,
            DiagnosticView = SsbDiagnosticView.MatchScore,
            SuppressionEnabled = false,
            MinimumSeparationHz = 0,
            DirectionalTrackingEnabled = false,
            DirectionalTrackingStrength = 0,
            DirectionalTrackingEnergyThresholdDb = 10,
            ExperimentalSensitivityEnabled = options.ExperimentalSensitivityEnabled
                && (options.LevelExponent != 1 || options.MinimumMatchScore != 0.18),
            LevelExponent = options.ExperimentalSensitivityEnabled ? options.LevelExponent : 1,
            MinimumMatchScore = options.ExperimentalSensitivityEnabled ? options.MinimumMatchScore : 0.18,
            Temporal = new SsbTemporalOptions()
        };

    internal void Observe(FtxSpectrumFrame frame, DateTime receivedUtc, bool transmitting,
        SsbFrameIdentity? identity = null)
    {
        if (!_enabled || transmitting || _mode is null)
            return;

        if (!frame.FrequencyTrusted || frame.SpectrumData.Length == 0
            || frame.SampleRateHz == 0 || frame.FftSize == 0
            || (frame.Flags & 0x0006) != 0)
        {
            ResetHistory();
            _receivedFrames++;
            return;
        }

        var geometry = (frame.StreamId, frame.SampleRateHz, frame.FftSize, frame.SpectrumData.Length);
        if (_geometry != geometry || (_lastReceivedUtc.HasValue
            && (receivedUtc <= _lastReceivedUtc.Value
                || receivedUtc - _lastReceivedUtc.Value > TimeSpan.FromMilliseconds(_timeoutMilliseconds))))
        {
            ResetHistory();
            _geometry = geometry;
        }
        _geometry = geometry;
        _inputTimes.Enqueue(receivedUtc);
        while (_inputTimes.Count > 1 && receivedUtc - _inputTimes.Peek() > TimeSpan.FromSeconds(5))
            _inputTimes.Dequeue();
        while (_inputTimes.Count > MaximumInputRateSamples)
            _inputTimes.Dequeue();
        _receivedFrames++;
        _lastReceivedUtc = receivedUtc;
        _measurementStartUtc ??= receivedUtc;

        var interval = TimeSpan.FromSeconds(1d / _options.SampleRateHz);
        if (_nextSampleUtc.HasValue && receivedUtc < _nextSampleUtc.Value)
            return;
        if (_nextSampleUtc is null)
            _nextSampleUtc = receivedUtc + interval;
        else
        {
            var elapsedIntervals = (receivedUtc - _nextSampleUtc.Value).Ticks / interval.Ticks + 1;
            _nextSampleUtc = _nextSampleUtc.Value.AddTicks(elapsedIntervals * interval.Ticks);
        }

        var ownedFrame = frame with { SpectrumData = (byte[])frame.SpectrumData.Clone() };
        _history.AddLast(new SsbTemporalFrame(receivedUtc, ownedFrame) { Identity = identity });
        _storedFrames++;
        while (_history.First is { } first
            && receivedUtc - first.Value.ReceivedUtc > TimeSpan.FromSeconds(_options.HistorySeconds))
            _history.RemoveFirst();

        var maximumSamples = (int)Math.Ceiling(_options.HistorySeconds * _options.SampleRateHz) + 1;
        while (_history.Count > maximumSamples)
            _history.RemoveFirst();

        _nextWindowEndUtc ??= receivedUtc + TimeSpan.FromMilliseconds(_options.WindowMilliseconds);
    }

    internal void UpdateBaseDetections(IReadOnlyList<SsbDetection> detections) =>
        _baseDetections = detections;

    internal bool UpdateNarrowbandMasks(IReadOnlyList<SsbNarrowbandMask> masks)
    {
        var snapshot = Array.AsReadOnly(masks.ToArray());
        var changed = !_narrowbandMasks.Select(mask => (mask.StartHz, mask.EndHz))
            .OrderBy(mask => mask.StartHz).ThenBy(mask => mask.EndHz)
            .SequenceEqual(snapshot.Select(mask => (mask.StartHz, mask.EndHz))
                .OrderBy(mask => mask.StartHz).ThenBy(mask => mask.EndHz));
        _narrowbandMasksChanged |= changed;
        _narrowbandMasks = snapshot;
        return changed;
    }

    internal void ProcessReadyWindows(Func<double, double, bool>? stationaryFilter = null)
    {
        if (!_enabled || _mode is null || _history.Last is not { } latest)
            return;

        var window = TimeSpan.FromMilliseconds(_options.WindowMilliseconds);
        var step = TimeSpan.FromMilliseconds(_options.WindowMilliseconds
            * (100 - _options.OverlapPercent) / 100d);
        var next = _nextWindowEndUtc ?? latest.Value.ReceivedUtc + window;
        if (latest.Value.ReceivedUtc - next > TimeSpan.FromTicks(step.Ticks * 2))
        {
            var skippedSteps = (int)((latest.Value.ReceivedUtc - next).Ticks / step.Ticks);
            _backlogWindows += skippedSteps;
            next += TimeSpan.FromTicks(skippedSteps * step.Ticks);
        }
        var analysisOptions = _detectorOptions with
        {
            Temporal = _options,
            Aggregation = _options.Aggregation
        };
        PruneGroups(latest.Value.ReceivedUtc);
        if (_narrowbandMasksChanged)
        {
            var windows = _groups.SelectMany(group => group.Observations)
                .Select(observation => (observation.WindowStartUtc, observation.WindowEndUtc))
                .Distinct().OrderBy(item => item.WindowEndUtc).ToArray();
            _groups.Clear();
            foreach (var (start, end) in windows)
                AnalyzeWindow(start, end, reanalysis: true);
            _narrowbandMasksChanged = false;
        }
        if (stationaryFilter is not null)
            _groups.RemoveAll(group =>
            {
                var edge = WeightedMedian(group.Observations);
                var width = Median(group.Observations.Select(item => item.WidthHz).ToArray());
                if (!IsStationary(stationaryFilter, _mode.Value, edge, width))
                    return false;
                RecordRejection(latest.Value.ReceivedUtc, edge, "StationaryEmission");
                return true;
            });
        while (latest.Value.ReceivedUtc >= next)
        {
            var start = next - window;
            AnalyzeWindow(start, next);
            next += step;
        }
        _nextWindowEndUtc = next;
        PruneGroups(latest.Value.ReceivedUtc);
        RefreshCandidates(latest.Value.ReceivedUtc);

        void AnalyzeWindow(DateTime start, DateTime end, bool reanalysis = false)
        {
            var frames = _history.Where(item => item.ReceivedUtc >= start && item.ReceivedUtc <= end).ToArray();
            if (frames.Length >= 5
                && frames[^1].ReceivedUtc - frames[0].ReceivedUtc >= TimeSpan.FromTicks(window.Ticks * 3 / 4))
            {
                var started = Stopwatch.GetTimestamp();
                var allocated = GC.GetAllocatedBytesForCurrentThread();
                var result = SsbSignalDetector.AnalyzeTemporalWindow(
                    frames, _mode.Value, _sensitivity, analysisOptions, _narrowbandMasks);
                _localMaximumRejections += result.NonMaxima;
                if (!_latestWindowEndUtc.HasValue || end >= _latestWindowEndUtc.Value)
                {
                    _latestWindowEndUtc = end;
                    _latestNonMaximumFrequencies = result.NonMaximumFrequencies;
                }
                foreach (var frequency in result.NonMaximumFrequencies.Take(256))
                    RecordRejection(end, frequency, "NotLocalMaximum");
                var candidates = stationaryFilter is null ? result.Candidates
                    : result.Candidates.Select(candidate =>
                        candidate.Components.TryGetValue("WidthHz", out var width)
                        && IsStationary(stationaryFilter, candidate.Mode, candidate.EdgeHz, width)
                            ? candidate with { Status = SsbCandidateStatus.ClassificationRejected, Reason = "StationaryEmission" }
                            : candidate).ToArray();
                AddObservations(candidates, start, end);
                var elapsed = Stopwatch.GetTimestamp() - started;
                _analysisTicks += elapsed;
                _maxAnalysisTicks = Math.Max(_maxAnalysisTicks, elapsed);
                _allocatedBytes += GC.GetAllocatedBytesForCurrentThread() - allocated;
                _analyzedWindows++;
                if (reanalysis)
                    _reanalyzedWindows++;
            }
            else if (frames.Length < 5)
                _insufficientSamplesWindows++;
            else
                _insufficientCoverageWindows++;
        }
    }

    internal IReadOnlyList<SsbDetection> GetDetections() => _detections;

    internal IReadOnlyList<SsbDetection> GetMatchingDetections()
    {
        if (_options.Mode != SsbTemporalMode.AdditionalDetections
            || _options.Combination != SsbDetectionCombination.Or)
            return _detections;
        var suppressed = _candidates.Where(candidate => candidate.Reason == "ConflictWithExistingDetection")
            .Select(candidate => new SsbDetection(
                SsbSignalDetector.RoundAbsoluteFrequency(candidate.EdgeHz
                    + (candidate.Mode == SsbMode.Usb ? -_detectorOptions.CarrierOffsetHz : _detectorOptions.CarrierOffsetHz),
                    _detectorOptions.FrequencyRasterHz),
                candidate.Mode, candidate.Score, candidate.Components["SignalToNoiseDb"],
                candidate.Components["WidthHz"], _latestWindowEndUtc ?? DateTime.MinValue,
                _latestWindowEndUtc ?? DateTime.MinValue)
            {
                EstimatedFrequencyHz = candidate.EdgeHz,
                EdgeFrequencyHz = candidate.EdgeHz
            });
        return _detections.Concat(suppressed).ToArray();
    }

    internal SsbTemporalDiagnosticsSnapshot GetDiagnosticsSnapshot()
    {
        var meanMs = _analyzedWindows == 0 ? 0
            : _analysisTicks * 1000d / Stopwatch.Frequency / _analyzedWindows;
        var meanBytes = _analyzedWindows == 0 ? 0 : _allocatedBytes / _analyzedWindows;
        var duration = _history.Count > 1
            ? (_history.Last!.Value.ReceivedUtc - _history.First!.Value.ReceivedUtc).TotalSeconds : 0;
        var measuredDuration = _lastReceivedUtc is { } last && _measurementStartUtc is { } first
            ? (last - first).TotalSeconds : 0;
        return new SsbTemporalDiagnosticsSnapshot(_options, _history.ToArray(), _candidates,
            ObservedInputRateHz(), _analyzedWindows, meanMs, meanBytes)
        {
            ReceivedFrames = _receivedFrames,
            StoredFrames = _storedFrames,
            ObservedHistoryRateHz = duration > 0 ? (_history.Count - 1) / duration : 0,
            SkippedWindows = _insufficientSamplesWindows + _insufficientCoverageWindows + _backlogWindows,
            InsufficientSamplesWindows = _insufficientSamplesWindows,
            InsufficientCoverageWindows = _insufficientCoverageWindows,
            BacklogWindows = _backlogWindows,
            AnalyzedWindowsPerSecond = measuredDuration > 0 ? _analyzedWindows / measuredDuration : 0,
            ReanalyzedWindows = _reanalyzedWindows,
            PotentialObservations = _potentialObservations,
            AdmittedObservations = _admittedObservations,
            LocalMaximumRejections = _localMaximumRejections,
            ObservationRejections = new Dictionary<string, long>(_observationRejections),
            RecentRejections = _recentRejections.ToArray(),
            LatestWindowEndUtc = _latestWindowEndUtc,
            LatestNonMaximumFrequencies = _latestNonMaximumFrequencies,
            ActiveGroups = _groups.Count,
            ConfirmedGroups = _candidates.Count(candidate => candidate.Components["IndependentConfirmations"]
                >= _options.MinimumIndependentConfirmations),
            ConfidentGroups = _candidates.Count(candidate => candidate.Components["TemporalConfidence"]
                >= _options.MinimumConfidence),
            UnconfirmedGroups = _candidates.Count(candidate => candidate.Components["IndependentConfirmations"]
                < _options.MinimumIndependentConfirmations),
            LowConfidenceGroups = _candidates.Count(candidate => candidate.Components["IndependentConfirmations"]
                >= _options.MinimumIndependentConfirmations
                && candidate.Components["TemporalConfidence"] < _options.MinimumConfidence),
            Conflicts = _candidates.Count(candidate => candidate.Status == SsbCandidateStatus.TemporalNmsRejected),
            AdditionalDetections = _detections.Count,
            MaximumAnalysisMilliseconds = _maxAnalysisTicks * 1000d / Stopwatch.Frequency
        };
    }

    internal static SsbTemporalReplayResult Replay(SsbRecording recording, SsbTemporalOptions? temporalOverride = null)
    {
        var detector = new SsbSignalDetector();
        var temporal = new SsbTemporalAnalyzer();
        SsbMode? mode = null;
        var detections = (IReadOnlyList<SsbDetection>)Array.Empty<SsbDetection>();
        var combinedTracks = (IReadOnlyList<SsbDetection>)Array.Empty<SsbDetection>();
        foreach (var item in recording.Frames)
        {
            var options = temporalOverride is null ? item.Radio.Options
                : item.Radio.Options with { Temporal = temporalOverride };
            var nextMode = item.Radio.Mode switch
            {
                "USB" => SsbMode.Usb,
                "LSB" => SsbMode.Lsb,
                _ => (SsbMode?)null
            };
            if (nextMode is null)
            {
                temporal.Configure(options.Temporal, false, null,
                    options, item.Radio.Sensitivity, item.Radio.DataTimeoutMilliseconds);
                mode = null;
                continue;
            }

            var frame = new FtxSpectrumFrame(item.ProtocolVersion, item.Flags, item.SequenceNumber,
                item.StreamId, item.SourceTimestampUs, item.CenterFrequencyHz, item.SampleRateHz,
                item.FftSize, item.SpectrumData, item.FrequencyTrusted);
            var changed = mode != nextMode;
            temporal.Configure(options.Temporal, item.Radio.DetectionEnabled && !item.IsTransmitting,
                nextMode, options, item.Radio.Sensitivity, item.Radio.DataTimeoutMilliseconds);
            detector.Process(frame, nextMode.Value, item.Radio.Sensitivity, item.ReceivedUtc,
                options, item.Radio.DiagnosticsEnabled);
            var previousTemporal = temporal.GetDetections();
            var narrowbandMasks = detector.GetNarrowbandMasks();
            var masksChanged = temporal.UpdateNarrowbandMasks(narrowbandMasks);
            if (changed)
            {
                detections = Array.Empty<SsbDetection>();
                combinedTracks = Array.Empty<SsbDetection>();
            }
            detections = detector.GetSnapshot();
            temporal.Observe(frame, item.ReceivedUtc, item.IsTransmitting);
            temporal.UpdateBaseDetections(detections);
            var stationaryFilter = detector.CreateStationaryEmissionFilter(options);
            temporal.ProcessReadyWindows(stationaryFilter);
            if (stationaryFilter is not null)
                combinedTracks = combinedTracks.Where(detection => !stationaryFilter(
                    detection.BandStartFrequencyHz, detection.BandEndFrequencyHz)).ToArray();
            if (masksChanged && options.Temporal.Mode == SsbTemporalMode.AdditionalDetections
                && options.Temporal.Combination == SsbDetectionCombination.And)
                combinedTracks = SsbDetectionCombiner.RevalidateHeldAfterMaskChange(
                    combinedTracks, previousTemporal, temporal.GetDetections(), options);
            if (options.Temporal.Mode == SsbTemporalMode.AdditionalDetections
                && options.Temporal.Combination == SsbDetectionCombination.And)
            {
                var combined = SsbDetectionCombiner.Combine(detections, temporal.GetDetections(),
                    combinedTracks, options, item.ReceivedUtc);
                detections = combined.Detections;
                combinedTracks = detections;
            }
            else if (options.Temporal.Mode == SsbTemporalMode.AdditionalDetections)
            {
                detections = detections.Concat(temporal.GetDetections()).ToArray();
                combinedTracks = Array.Empty<SsbDetection>();
            }
            else
                combinedTracks = Array.Empty<SsbDetection>();
            mode = nextMode;
        }
        return new SsbTemporalReplayResult(detections, temporal.GetDiagnosticsSnapshot());
    }

    private double ObservedInputRateHz()
    {
        if (_inputTimes.Count < 2)
            return 0;
        var first = _inputTimes.Peek();
        var last = _inputTimes.Last();
        var seconds = (last - first).TotalSeconds;
        return seconds > 0 ? (_inputTimes.Count - 1) / seconds : 0;
    }

    private void AddObservations(IReadOnlyList<SsbCandidateDiagnostics> candidates,
        DateTime windowStart, DateTime windowEnd)
    {
        var admitted = 0;
        foreach (var candidate in candidates
            .Where(item => item.BeforeSelection || item.Components.ContainsKey("RegionWidthHz"))
            .OrderByDescending(item => item.Score))
        {
            _potentialObservations++;
            if (!TryObservation(candidate, windowStart, windowEnd, out var observation, out var reason))
            {
                RecordRejection(windowEnd, candidate.EdgeHz, reason);
                continue;
            }
            var tolerance = Math.Max(_options.FrequencyToleranceHz,
                candidate.Components.TryGetValue("BinSpacingHz", out var spacing) && double.IsFinite(spacing)
                    ? spacing * 1.5 : _options.FrequencyToleranceHz);
            var group = _groups
                .Select(item => (Group: item, Distance: Math.Abs(WeightedMedian(item.Observations) - observation.EdgeHz)))
                .Where(item => item.Distance <= tolerance)
                .OrderBy(item => item.Distance)
                .Select(item => item.Group)
                .FirstOrDefault();
            if (group is not null && group.Observations.Any(item => item.WindowStartUtc == windowStart))
            {
                RecordRejection(windowEnd, candidate.EdgeHz, "DuplicateWindowObservation");
                continue;
            }
            if (admitted >= MaximumObservationsPerWindow)
            {
                RecordRejection(windowEnd, candidate.EdgeHz, "WindowObservationLimit");
                continue;
            }
            if (group is null && _groups.Count >= MaximumEvidenceGroups)
            {
                var weakest = _groups
                    .Where(item => CountIndependent(item.Observations.OrderBy(value => value.WindowStartUtc).ToArray())
                        < _options.MinimumIndependentConfirmations)
                    .MinBy(item => item.Observations.Average(value => value.ShapeConfidence));
                if (weakest is null || weakest.Observations.Average(value => value.ShapeConfidence) >= observation.ShapeConfidence)
                {
                    RecordRejection(windowEnd, candidate.EdgeHz, "EvidenceGroupLimit");
                    continue;
                }
                RecordRejection(windowEnd, WeightedMedian(weakest.Observations), "EvidenceGroupEvicted");
                _groups.Remove(weakest);
            }
            group ??= new EvidenceGroup();
            if (!_groups.Contains(group))
                _groups.Add(group);
            group.Observations.Add(observation);
            admitted++;
            _admittedObservations++;
        }
    }

    private void RecordRejection(DateTime windowEnd, double frequency, string reason)
    {
        if (reason != "NotLocalMaximum")
        {
            _observationRejections.TryGetValue(reason, out var count);
            _observationRejections[reason] = count + 1;
        }
        _recentRejections.Enqueue(new SsbTemporalRejection(windowEnd, frequency, reason));
        while (_recentRejections.Count > 256)
            _recentRejections.Dequeue();
    }

    private bool TryObservation(SsbCandidateDiagnostics candidate, DateTime start,
        DateTime end, out Observation observation, out string reason)
    {
        observation = default!;
        if (candidate.Reason == "StationaryEmission")
        {
            reason = candidate.Reason;
            return false;
        }
        reason = "MissingData";
        var components = candidate.Components;
        var contextual = components.ContainsKey("RegionWidthHz");
        var asymmetryDb = double.NaN;
        if (!Read("SignalToNoiseDb", out var snr)
            || !Read("WidthHz", out var width)
            || !Read("OccupiedFraction", out var occupied)
            || !Read(contextual ? "CorrectedEdgeContrastDb" : "EdgeContrastDb", out var contrast)
            || !Read("ShapeConfidence", out var shape)
            || !Read(contextual ? "ContextLeakagePenalty" : "LeakagePenalty", out var leakage)
            || !Read("AsymmetryScore", out var asymmetry)
            || (!contextual && !Read("AsymmetryDb", out asymmetryDb))
            || !double.IsFinite(candidate.EdgeHz) || !double.IsFinite(candidate.Score))
            return false;

        var minimumSnr = Math.Max(2, 5 - _sensitivity * 0.03) * 0.45;
        reason = snr < minimumSnr ? "InsufficientSnr"
            : width < _detectorOptions.MinimumBandwidthHz * 0.7
                || width > _detectorOptions.MaximumBandwidthHz * 1.15 ? "Bandwidth"
            : !SsbSignalDetector.HasTemporalOccupiedFraction(occupied) ? "OccupiedFraction"
            : !SsbSignalDetector.HasTemporalOccupiedBandwidth(width, occupied) ? "EffectiveBandwidth"
            : contrast < Math.Max(0.5, _detectorOptions.MinimumEdgeProminenceDb * 0.35) ? "EdgeContrast"
            : shape < 0.25 ? "Shape"
            : leakage < 0.25 ? "Leakage"
            : asymmetry < 0.25 || (!contextual && _detectorOptions.RequiredAsymmetryDb > 0
                && asymmetryDb < _detectorOptions.RequiredAsymmetryDb * 0.25) ? "Asymmetry" : "";
        if (reason.Length != 0)
            return false;

        observation = new Observation(candidate.EdgeHz, candidate.Score, shape, snr,
            width, occupied, contrast, leakage, asymmetry, start, end,
            contextual);
        return true;

        bool Read(string name, out double value) =>
            components.TryGetValue(name, out value) && double.IsFinite(value);
    }

    private static bool IsStationary(Func<double, double, bool> filter, SsbMode mode, double edge, double width) =>
        double.IsFinite(edge) && double.IsFinite(width) && width > 0
        && filter(mode == SsbMode.Usb ? edge : edge - width,
            mode == SsbMode.Usb ? edge + width : edge);

    private void PruneGroups(DateTime now)
    {
        var cutoff = now - TimeSpan.FromSeconds(_options.HistorySeconds);
        foreach (var group in _groups)
            group.Observations.RemoveAll(item => item.WindowEndUtc < cutoff);
        _groups.RemoveAll(group => group.Observations.Count == 0);
    }

    private void RefreshCandidates(DateTime now)
    {
        var temporalCandidates = new List<SsbCandidateDiagnostics>();
        var detections = new List<SsbDetection>();
        var mode = _mode!.Value;
        var minimumSeparation = _detectorOptions.MinimumSeparationHz == 0
            ? _detectorOptions.MinimumBandwidthHz
            : _detectorOptions.MinimumSeparationHz;
        var simultaneousCount = _groups.Count(group =>
            CountIndependent(group.Observations.OrderBy(item => item.WindowStartUtc).ToArray())
                >= _options.MinimumIndependentConfirmations);

        foreach (var group in _groups.OrderByDescending(item =>
            item.Observations.Average(observation => observation.Score)))
        {
            var values = group.Observations;
            if (values.Count == 0)
                continue;
            var ordered = values.OrderBy(item => item.WindowStartUtc).ToArray();
            var independentCount = CountIndependent(ordered);
            var temporalScore = Percentile(ordered.Select(item => item.Score).ToArray(), 0.75);
            var peak = ordered.Max(item => item.Score);
            var medianFrequency = WeightedMedian(ordered);
            var frequencyMad = MedianAbsoluteDeviation(ordered.Select(item => item.EdgeHz).ToArray(), medianFrequency);
            var frequencyStability = Math.Exp(-1.4826 * frequencyMad / Math.Max(1, _options.FrequencyToleranceHz));
            var shape = ordered.Average(item => item.ShapeConfidence);
            var snr = Median(ordered.Select(item => item.SnrDb).ToArray());
            var medianWidth = Median(ordered.Select(item => item.WidthHz).ToArray());
            var occupied = Median(ordered.Select(item => item.OccupiedFraction).ToArray());
            var contrast = Median(ordered.Select(item => item.EdgeContrastDb).ToArray());
            var leakage = Median(ordered.Select(item => item.LeakagePenalty).ToArray());
            var asymmetry = Median(ordered.Select(item => item.AsymmetryScore).ToArray());
            var widthMad = MedianAbsoluteDeviation(ordered.Select(item => item.WidthHz).ToArray(), medianWidth);
            var widthConsistency = Math.Exp(-1.4826 * widthMad / Math.Max(100, medianWidth * 0.15));
            var repeatability = Math.Clamp(independentCount
                / (2d * _options.MinimumIndependentConfirmations), 0, 1);
            var snrConfidence = Math.Clamp((snr - Math.Max(2, 5 - _sensitivity * 0.03) * 0.45) / 12, 0, 1);
            var confidence = 0.40 * repeatability + 0.20 * frequencyStability
                + 0.20 * shape + 0.10 * widthConsistency + 0.10 * snrConfidence;
            var temporalMatchScore = 0.65 * temporalScore + 0.35 * confidence;
            var ready = independentCount >= _options.MinimumIndependentConfirmations
                && confidence >= _options.MinimumConfidence;

            var baseConflict = ready && _options.Mode == SsbTemporalMode.AdditionalDetections
                && _options.Combination == SsbDetectionCombination.Or
                ? _baseDetections.FirstOrDefault(detection =>
                    (_detectorOptions.SuppressionEnabled
                        && Math.Abs(detection.EstimatedFrequencyHz - medianFrequency) < minimumSeparation)
                    || IntersectsBand(detection, medianFrequency, medianWidth, mode))
                : null;
            var temporalConflict = ready && _options.Mode == SsbTemporalMode.AdditionalDetections
                ? detections.FirstOrDefault(detection =>
                    (_detectorOptions.SuppressionEnabled
                        && Math.Abs(detection.EstimatedFrequencyHz - medianFrequency) < minimumSeparation)
                    || IntersectsBand(detection, medianFrequency, medianWidth, mode))
                : null;
            var status = !ready ? independentCount < _options.MinimumIndependentConfirmations
                    ? SsbCandidateStatus.TemporalPotential : SsbCandidateStatus.TemporalRejected
                : baseConflict is not null || temporalConflict is not null
                    ? SsbCandidateStatus.TemporalNmsRejected
                : SsbCandidateStatus.TemporalAccepted;
            var conflictHz = baseConflict?.EstimatedFrequencyHz ?? temporalConflict?.EstimatedFrequencyHz;
            var outputFrequency = SsbSignalDetector.RoundAbsoluteFrequency(
                medianFrequency + (mode == SsbMode.Usb ? -_detectorOptions.CarrierOffsetHz
                    : _detectorOptions.CarrierOffsetHz), _detectorOptions.FrequencyRasterHz);
            var frequencySpread = ordered.Max(item => item.EdgeHz) - ordered.Min(item => item.EdgeHz);
            var components = new Dictionary<string, double>
            {
                ["EstimatedCarrierHz"] = medianFrequency,
                ["ObservationCount"] = ordered.Length,
                ["ContextualObservationCount"] = ordered.Count(item => item.Contextual),
                ["BasicObservationCount"] = ordered.Count(item => !item.Contextual),
                ["IndependentConfirmations"] = independentCount,
                ["FrequencySpreadHz"] = frequencySpread,
                ["TemporalScore"] = temporalScore,
                ["TemporalPeakScore"] = peak,
                ["TemporalConfidence"] = confidence,
                ["TemporalFrequencyStability"] = frequencyStability,
                ["TemporalMatchScore"] = temporalMatchScore,
                ["AggregatedShapeConfidence"] = shape,
                ["SignalToNoiseDb"] = snr,
                ["WidthHz"] = medianWidth,
                ["OccupiedFraction"] = occupied,
                ["EdgeContrastDb"] = contrast,
                ["LeakagePenalty"] = leakage,
                ["AsymmetryScore"] = asymmetry,
                ["WidthConsistency"] = widthConsistency,
                ["SupportDurationSeconds"] = SupportDuration(ordered),
                ["TemporalDetection"] = status == SsbCandidateStatus.TemporalAccepted
                    && _options.Mode == SsbTemporalMode.AdditionalDetections ? 1 : 0,
                ["ObservedInputRateHz"] = ObservedInputRateHz(),
                ["SimultaneousCandidateCount"] = simultaneousCount
            };
            temporalCandidates.Add(new SsbCandidateDiagnostics(medianFrequency, mode,
                temporalMatchScore, components, Array.Empty<SsbDiagnosticMeasurement>(),
                Array.Empty<SsbAnalysisRegion>())
            {
                BeforeSelection = true,
                Status = status,
                Reason = baseConflict is not null ? "ConflictWithExistingDetection"
                    : temporalConflict is not null ? "ConflictWithTemporalDetection"
                    : ready ? "TemporalEvidenceThresholdMet"
                    : independentCount < _options.MinimumIndependentConfirmations
                        ? "CollectingIndependentEvidence" : "TemporalConfidenceBelowThreshold",
                ConflictHz = conflictHz,
                IsTemporal = true
            });

            if (status == SsbCandidateStatus.TemporalAccepted
                && _options.Mode == SsbTemporalMode.AdditionalDetections)
            {
                detections.Add(new SsbDetection(outputFrequency, mode, temporalMatchScore, snr,
                    medianWidth, ordered[0].WindowStartUtc, ordered[^1].WindowEndUtc)
                {
                    EdgeFrequencyHz = medianFrequency,
                    EstimatedFrequencyHz = medianFrequency,
                    BandStartFrequencyHz = mode == SsbMode.Usb ? medianFrequency : medianFrequency - medianWidth,
                    BandEndFrequencyHz = mode == SsbMode.Usb ? medianFrequency + medianWidth : medianFrequency,
                    LastActivityUtc = ordered[^1].WindowEndUtc
                });
            }
        }

        _candidates = temporalCandidates;
        _detections = detections;
    }

    private static bool IntersectsBand(SsbDetection detection, double center, double width, SsbMode mode)
    {
        var start = detection.BandStartFrequencyHz;
        var end = detection.BandEndFrequencyHz;
        if (end <= start)
            return false;
        var candidateStart = mode == SsbMode.Usb ? center : center - width;
        var candidateEnd = mode == SsbMode.Usb ? center + width : center;
        var overlap = Math.Max(0, Math.Min(end, candidateEnd) - Math.Max(start, candidateStart));
        return overlap / Math.Max(1, Math.Min(end - start, width)) >= 0.55;
    }

    private static int CountIndependent(IReadOnlyList<Observation> observations)
    {
        var count = 0;
        DateTime? previousEnd = null;
        foreach (var observation in observations)
        {
            if (previousEnd is null || observation.WindowStartUtc >= previousEnd.Value)
            {
                count++;
                previousEnd = observation.WindowEndUtc;
            }
        }
        return count;
    }

    private static double SupportDuration(IReadOnlyList<Observation> observations)
    {
        var ordered = observations.OrderBy(item => item.WindowStartUtc).ToArray();
        var start = ordered[0].WindowStartUtc;
        var end = ordered[0].WindowEndUtc;
        var ticks = 0L;
        for (int i = 1; i < ordered.Length; i++)
        {
            if (ordered[i].WindowStartUtc <= end)
                end = ordered[i].WindowEndUtc > end ? ordered[i].WindowEndUtc : end;
            else
            {
                ticks += (end - start).Ticks;
                start = ordered[i].WindowStartUtc;
                end = ordered[i].WindowEndUtc;
            }
        }
        ticks += (end - start).Ticks;
        return TimeSpan.FromTicks(ticks).TotalSeconds;
    }

    private static double WeightedMedian(IReadOnlyList<Observation> observations)
    {
        var ordered = observations.OrderBy(item => item.EdgeHz).ToArray();
        var total = ordered.Sum(item => Math.Max(0.05, item.ShapeConfidence));
        var halfway = total / 2;
        var accumulated = 0d;
        foreach (var item in ordered)
        {
            accumulated += Math.Max(0.05, item.ShapeConfidence);
            if (accumulated >= halfway)
                return item.EdgeHz;
        }
        return ordered[^1].EdgeHz;
    }

    private static double MedianAbsoluteDeviation(double[] values, double median)
    {
        for (int i = 0; i < values.Length; i++)
            values[i] = Math.Abs(values[i] - median);
        return Median(values);
    }

    private static double Median(double[] values)
    {
        Array.Sort(values);
        var middle = values.Length / 2;
        return values.Length % 2 == 0 ? (values[middle - 1] + values[middle]) / 2 : values[middle];
    }

    private static double Percentile(double[] values, double percentile)
    {
        Array.Sort(values);
        return values[(int)Math.Floor((values.Length - 1) * percentile)];
    }

    private void ResetHistory()
    {
        _history.Clear();
        _groups.Clear();
        _inputTimes.Clear();
        _geometry = null;
        _lastReceivedUtc = null;
        _measurementStartUtc = null;
        _nextSampleUtc = null;
        _nextWindowEndUtc = null;
        _candidates = Array.Empty<SsbCandidateDiagnostics>();
        _detections = Array.Empty<SsbDetection>();
        _analysisTicks = 0;
        _allocatedBytes = 0;
        _maxAnalysisTicks = 0;
        _analyzedWindows = 0;
        _reanalyzedWindows = 0;
        _receivedFrames = 0;
        _storedFrames = 0;
        _potentialObservations = 0;
        _admittedObservations = 0;
        _localMaximumRejections = 0;
        _recentRejections.Clear();
        _latestWindowEndUtc = null;
        _latestNonMaximumFrequencies = Array.Empty<double>();
        _insufficientSamplesWindows = 0;
        _insufficientCoverageWindows = 0;
        _backlogWindows = 0;
        _observationRejections.Clear();
        _narrowbandMasksChanged = false;
    }

    private void Reset()
    {
        ResetHistory();
        _inputTimes.Clear();
        _baseDetections = Array.Empty<SsbDetection>();
    }
}
