using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;

namespace FTX1Control.Services;

internal sealed record SsbTemporalFrame(DateTime ReceivedUtc, FtxSpectrumFrame Frame);

internal sealed record SsbTemporalDiagnosticsSnapshot(
    SsbTemporalOptions Options,
    IReadOnlyList<SsbTemporalFrame> History,
    IReadOnlyList<SsbCandidateDiagnostics> Candidates,
    double ObservedInputRateHz,
    int AnalyzedWindows,
    double AverageAnalysisMilliseconds,
    long AverageAllocatedBytes);

internal sealed record SsbTemporalReplayResult(
    IReadOnlyList<SsbDetection> Detections,
    SsbTemporalDiagnosticsSnapshot TemporalDiagnostics);

internal sealed class SsbTemporalAnalyzer
{
    private const int MaximumObservationsPerWindow = 256;
    private const int MaximumSimultaneousCandidates = 8;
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
    private DateTime? _lastStoredUtc;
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
    private int _analyzedWindows;
    private int _timeoutMilliseconds = 2000;
    private bool _enabled;

    internal void Configure(SsbTemporalOptions options, bool enabled, SsbMode? mode,
        SsbDetectorOptions detectorOptions, int sensitivity, int timeoutMilliseconds)
    {
        if (_options != options || _enabled != enabled || _mode != mode
            || _detectorOptions != detectorOptions || _sensitivity != sensitivity
            || _timeoutMilliseconds != timeoutMilliseconds)
        {
            Reset();
            _options = options;
            _enabled = enabled && options.Mode != SsbTemporalMode.Disabled;
            _mode = mode;
            _detectorOptions = detectorOptions;
            _sensitivity = sensitivity;
            _timeoutMilliseconds = timeoutMilliseconds;
        }
    }

    internal void Observe(FtxSpectrumFrame frame, DateTime receivedUtc, bool transmitting)
    {
        if (!_enabled || transmitting || _mode is null)
            return;

        _inputTimes.Enqueue(receivedUtc);
        while (_inputTimes.Count > 1 && receivedUtc - _inputTimes.Peek() > TimeSpan.FromSeconds(5))
            _inputTimes.Dequeue();
        while (_inputTimes.Count > MaximumInputRateSamples)
            _inputTimes.Dequeue();

        if (!frame.FrequencyTrusted || frame.SpectrumData.Length == 0
            || frame.SampleRateHz == 0 || frame.FftSize == 0
            || (frame.Flags & 0x0006) != 0)
        {
            ResetHistory();
            return;
        }

        var geometry = (frame.StreamId, frame.SampleRateHz, frame.FftSize, frame.SpectrumData.Length);
        if (_geometry != geometry || (_lastStoredUtc.HasValue
            && (receivedUtc <= _lastStoredUtc.Value
                || receivedUtc - _lastStoredUtc.Value > TimeSpan.FromMilliseconds(_timeoutMilliseconds))))
        {
            ResetHistory();
            _geometry = geometry;
        }
        _geometry = geometry;

        var interval = TimeSpan.FromSeconds(1d / _options.SampleRateHz);
        if (_lastStoredUtc.HasValue && receivedUtc - _lastStoredUtc.Value < interval)
            return;

        var ownedFrame = frame with { SpectrumData = (byte[])frame.SpectrumData.Clone() };
        _history.AddLast(new SsbTemporalFrame(receivedUtc, ownedFrame));
        _lastStoredUtc = receivedUtc;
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

    internal void ProcessReadyWindows()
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
            next += TimeSpan.FromTicks(skippedSteps * step.Ticks);
        }
        var analysisOptions = _detectorOptions with
        {
            Temporal = _options,
            Aggregation = _options.Aggregation
        };
        while (latest.Value.ReceivedUtc >= next)
        {
            var start = next - window;
            var frames = _history.Where(item => item.ReceivedUtc >= start && item.ReceivedUtc <= next).ToArray();
            if (frames.Length >= 5
                && frames[^1].ReceivedUtc - frames[0].ReceivedUtc >= TimeSpan.FromTicks(window.Ticks * 3 / 4))
            {
                var started = Stopwatch.GetTimestamp();
                var allocated = GC.GetAllocatedBytesForCurrentThread();
                var candidates = SsbSignalDetector.AnalyzeTemporalWindow(
                    frames, _mode.Value, _sensitivity, analysisOptions);
                _analysisTicks += Stopwatch.GetTimestamp() - started;
                _allocatedBytes += GC.GetAllocatedBytesForCurrentThread() - allocated;
                _analyzedWindows++;
                AddObservations(candidates, start, next);
            }
            next += step;
        }
        _nextWindowEndUtc = next;
        PruneGroups(latest.Value.ReceivedUtc);
        RefreshCandidates(latest.Value.ReceivedUtc);
    }

    internal IReadOnlyList<SsbDetection> GetDetections() => _detections;

    internal SsbTemporalDiagnosticsSnapshot GetDiagnosticsSnapshot()
    {
        var meanMs = _analyzedWindows == 0 ? 0
            : _analysisTicks * 1000d / Stopwatch.Frequency / _analyzedWindows;
        var meanBytes = _analyzedWindows == 0 ? 0 : _allocatedBytes / _analyzedWindows;
        return new SsbTemporalDiagnosticsSnapshot(_options, _history.ToArray(), _candidates,
            ObservedInputRateHz(), _analyzedWindows, meanMs, meanBytes);
    }

    internal static SsbTemporalReplayResult Replay(SsbRecording recording)
    {
        var detector = new SsbSignalDetector();
        var temporal = new SsbTemporalAnalyzer();
        SsbMode? mode = null;
        var detections = (IReadOnlyList<SsbDetection>)Array.Empty<SsbDetection>();
        foreach (var item in recording.Frames)
        {
            var nextMode = item.Radio.Mode switch
            {
                "USB" => SsbMode.Usb,
                "LSB" => SsbMode.Lsb,
                _ => (SsbMode?)null
            };
            if (nextMode is null)
            {
                temporal.Configure(item.Radio.Options.Temporal, false, null,
                    item.Radio.Options, item.Radio.Sensitivity, item.Radio.DataTimeoutMilliseconds);
                mode = null;
                continue;
            }

            var frame = new FtxSpectrumFrame(item.ProtocolVersion, item.Flags, item.SequenceNumber,
                item.StreamId, item.SourceTimestampUs, item.CenterFrequencyHz, item.SampleRateHz,
                item.FftSize, item.SpectrumData, item.FrequencyTrusted);
            var changed = mode != nextMode;
            temporal.Configure(item.Radio.Options.Temporal, item.Radio.DetectionEnabled && !item.IsTransmitting,
                nextMode, item.Radio.Options, item.Radio.Sensitivity, item.Radio.DataTimeoutMilliseconds);
            detector.Process(frame, nextMode.Value, item.Radio.Sensitivity, item.ReceivedUtc,
                item.Radio.Options, item.Radio.DiagnosticsEnabled);
            if (changed)
                detections = Array.Empty<SsbDetection>();
            detections = detector.GetSnapshot();
            temporal.Observe(frame, item.ReceivedUtc, item.IsTransmitting);
            temporal.UpdateBaseDetections(detections);
            temporal.ProcessReadyWindows();
            if (item.Radio.Options.Temporal.Mode == SsbTemporalMode.AdditionalDetections)
                detections = detections.Concat(temporal.GetDetections()).ToArray();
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
        foreach (var candidate in candidates
            .Where(item => item.BeforeSelection)
            .OrderByDescending(item => item.Score)
            .Take(MaximumObservationsPerWindow))
        {
            if (!TryObservation(candidate, windowStart, windowEnd, out var observation))
                continue;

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
                continue;
            group ??= new EvidenceGroup();
            if (!_groups.Contains(group))
                _groups.Add(group);
            group.Observations.Add(observation);
        }
    }

    private bool TryObservation(SsbCandidateDiagnostics candidate, DateTime start,
        DateTime end, out Observation observation)
    {
        observation = default!;
        var components = candidate.Components;
        if (!Read("SignalToNoiseDb", out var snr)
            || !Read("WidthHz", out var width)
            || !Read("OccupiedFraction", out var occupied)
            || !Read("EdgeContrastDb", out var contrast)
            || !Read("ShapeConfidence", out var shape)
            || !Read("LeakagePenalty", out var leakage)
            || !Read("AsymmetryScore", out var asymmetry)
            || !Read("AsymmetryDb", out var asymmetryDb)
            || !double.IsFinite(candidate.EdgeHz) || !double.IsFinite(candidate.Score))
            return false;

        var minimumSnr = Math.Max(2, 5 - _sensitivity * 0.03) * 0.45;
        if (snr < minimumSnr || width < _detectorOptions.MinimumBandwidthHz * 0.7
            || width > _detectorOptions.MaximumBandwidthHz * 1.15
            || !SsbSignalDetector.HasTemporalOccupiedBandwidth(width, occupied)
            || contrast < Math.Max(0.5, _detectorOptions.MinimumEdgeProminenceDb * 0.35)
            || shape < 0.25 || leakage < 0.25 || asymmetry < 0.25
            || (_detectorOptions.RequiredAsymmetryDb > 0
                && asymmetryDb < _detectorOptions.RequiredAsymmetryDb * 0.25))
            return false;

        observation = new Observation(candidate.EdgeHz, candidate.Score, shape, snr,
            width, occupied, contrast, leakage, asymmetry, start, end,
            components.ContainsKey("RegionWidthHz"));
        return true;

        bool Read(string name, out double value) =>
            components.TryGetValue(name, out value) && double.IsFinite(value);
    }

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
        var excessiveCandidates = simultaneousCount > MaximumSimultaneousCandidates;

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
            var ready = !excessiveCandidates
                && independentCount >= _options.MinimumIndependentConfirmations
                && confidence >= _options.MinimumConfidence;

            var baseConflict = ready && _options.Mode == SsbTemporalMode.AdditionalDetections
                ? _baseDetections.FirstOrDefault(detection =>
                    Math.Abs(detection.EstimatedFrequencyHz - medianFrequency) < minimumSeparation
                    || IntersectsBand(detection, medianFrequency, medianWidth))
                : null;
            var temporalConflict = ready && _options.Mode == SsbTemporalMode.AdditionalDetections
                ? detections.FirstOrDefault(detection =>
                    Math.Abs(detection.EstimatedFrequencyHz - medianFrequency) < minimumSeparation
                    || IntersectsBand(detection, medianFrequency, medianWidth))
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
                    : excessiveCandidates ? "ExcessiveSimultaneousCandidates"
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

    private static bool IntersectsBand(SsbDetection detection, double center, double width)
    {
        var start = detection.BandStartFrequencyHz;
        var end = detection.BandEndFrequencyHz;
        if (end <= start)
            return false;
        var overlap = Math.Max(0, Math.Min(end, center + width) - Math.Max(start, center));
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
        _geometry = null;
        _lastStoredUtc = null;
        _nextWindowEndUtc = null;
        _candidates = Array.Empty<SsbCandidateDiagnostics>();
        _detections = Array.Empty<SsbDetection>();
        _analysisTicks = 0;
        _allocatedBytes = 0;
        _analyzedWindows = 0;
    }

    private void Reset()
    {
        ResetHistory();
        _inputTimes.Clear();
        _baseDetections = Array.Empty<SsbDetection>();
    }
}
