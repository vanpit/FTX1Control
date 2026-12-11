using System;
using System.Collections.Generic;
using System.Linq;

namespace FTX1Control.Services;

public enum SsbAggregationMethod
{
    Median, Percentile70, Percentile75, Percentile80, Percentile90, MeanPower
}

public enum SsbDetectorAlgorithm { TemplateMatching, EdgeShape }
public enum SsbDiagnosticView { Spectrum, Gradient, MatchScore }

internal enum SsbMode { Usb, Lsb }

internal sealed record SsbDetectorOptions(
    SsbAggregationMethod Aggregation = SsbAggregationMethod.Percentile75,
    double HistorySeconds = 3,
    double HoldSeconds = 5,
    SsbDetectorAlgorithm Algorithm = SsbDetectorAlgorithm.TemplateMatching,
    double MinimumBandwidthHz = 2500,
    double MaximumBandwidthHz = 3500,
    double SmoothingHz = 200,
    double MinimumEdgeProminenceDb = 3,
    double RequiredAsymmetryDb = 2,
    double LeakageTolerancePercent = 60,
    double CarrierOffsetHz = 300,
    SsbDiagnosticView DiagnosticView = SsbDiagnosticView.MatchScore);

internal sealed record SsbDetection(
    long FrequencyHz, SsbMode Mode, double MatchScore, double SignalToNoiseDb,
    double BandwidthHz, DateTime FirstDetectedUtc, DateTime LastDetectedUtc)
{
    internal double BandStartFrequencyHz { get; init; }
    internal double BandEndFrequencyHz { get; init; }
    internal double EdgeFrequencyHz { get; init; }
}

internal readonly record struct SsbDiagnosticPoint(
    long FrequencyHz, double Shape, double Threshold, bool LocalMaximum, bool Accepted, bool Eligible,
    double Value = double.NaN);

internal readonly record struct SsbDiagnosticEdge(
    double EdgeFrequencyHz, double BandStartFrequencyHz, double BandEndFrequencyHz,
    double Score, double EdgeContrastDb, double GradientDb, double SignalToNoiseDb,
    double AsymmetryDb, double OccupiedFraction, double TrendDb, bool Eligible, bool Accepted);

internal sealed record SsbDiagnosticProfile(
    IReadOnlyList<SsbDiagnosticPoint> Points,
    SsbDiagnosticView View = SsbDiagnosticView.MatchScore,
    IReadOnlyList<SsbDiagnosticEdge>? Edges = null);

/// <summary>Experimental, spectrum-only SSB detector. Process is called by one worker.</summary>
internal sealed class SsbSignalDetector
{
    // Frequencies are relative to the suppressed carrier, not the centre of the audio passband.
    private static class Settings
    {
        internal const int RasterHz = 100;
        internal const int LocalNoiseRadiusHz = 6500;
        internal const int MergeDistanceHz = 600;
        internal const double PeakProminence = 0.04;
        internal const double MinIndependentOccupiedFraction = 0.5;
        internal const double MinBandwidthHz = 900;
        internal const double EdgeMinOccupiedFraction = 0.25;
        internal const double MinOccupiedFraction = 0.42;
        internal const double OccupiedAboveNoiseDb = 3;
        internal const double EnterSnrDb = 9;
        internal const double SensitivitySnrScale = 0.05;
        internal const double EnterShape = 0.48;
        internal const double SensitivityShapeScale = 0.0015;
        internal const double HoldSnrMarginDb = 1.5;
        internal const double HoldShapeMargin = 0.08;
        internal const double LiveSnrFactor = 0.65;
        internal const double LiveOccupiedFactor = 0.7;
        internal const double OppositePenaltyLimit = 0.25;
        internal const double FrequencyTrackingWeight = 0.25;
        internal const double QualitySnrLimitDb = 20;
        internal const int NoisePercentileDivisor = 4;
        internal const ushort DiscontinuityFlags = 0x0006;
        internal const double PositiveStartHz = 300;
        internal const double PositiveEndHz = 2800;
        // Keep sub-Hz bin arithmetic and the 100 Hz raster exactly representable in doubles.
        internal const ulong MaxCenterHz = 1UL << 52;
        internal const int MinHistoryFrames = 3;
        internal static readonly TimeSpan SampleInterval = TimeSpan.FromMilliseconds(250);
        internal static readonly (double Start, double End, double Weight)[] Template =
        [
            (-PositiveEndHz, -PositiveStartHz, -1), (-PositiveStartHz, PositiveStartHz, -0.5),
            (PositiveStartHz, 800, 1), (800, 1500, 0.8), (1500, 2200, 0.5),
            (2200, PositiveEndHz, 0.3), (PositiveEndHz, 3500, -0.7)
        ];
    }

    private sealed record Sample(DateTime Time, byte[] Data);
    private readonly record struct Candidate(long Frequency, double Shape, double Snr, double Bandwidth,
        double Noise, double Threshold, bool Eligible);
    private readonly record struct EdgeCandidate(
        long Frequency, double EdgeFrequency, double BandStart, double BandEnd, double Shape,
        double Snr, double Bandwidth, double Noise, double Threshold, double Contrast,
        double Gradient, double Spectrum, double Asymmetry, double Occupied, double Trend, bool Eligible);
    private sealed record PendingEdgeCandidate(
        EdgeCandidate Candidate, DateTime FirstDetectedUtc, DateTime LastDetectedUtc, int Confirmations);
    private readonly object _gate = new();
    private readonly List<Sample> _history = new();
    private readonly List<SsbDetection> _detections = new();
    private readonly List<PendingEdgeCandidate> _pendingEdges = new();
    private (uint Stream, ulong Center, uint Rate, ushort Fft, int Bins, ushort Flags)? _configuration;
    private SsbMode? _mode;
    private DateTime? _lastTime;
    private DateTime? _lastSample;
    private DateTime? _lastAnalysis;
    private SsbDiagnosticProfile? _profile;
    private static readonly double[] LinearPowers = CreateLinearPowers();

    /// <summary>
    /// Adds a spectrum and periodically evaluates it. Sensitivity is clamped to 0..100;
    /// higher values lower the SNR and shape thresholds. Times are interpreted as UTC.
    /// </summary>
    internal void Process(FtxSpectrumFrame frame, SsbMode mode, int sensitivity, DateTime now,
        SsbDetectorOptions? options = null, bool diagnostics = false)
    {
        lock (_gate)
        {
            options ??= new SsbDetectorOptions();
            if (!Enum.IsDefined(options.Aggregation) || !double.IsFinite(options.HistorySeconds)
                || options.HistorySeconds is < 0.5 or > 5
                || !double.IsFinite(options.HoldSeconds) || options.HoldSeconds is < 1 or > 15
                || !Enum.IsDefined(options.Algorithm) || !Enum.IsDefined(options.DiagnosticView)
                || !double.IsFinite(options.MinimumBandwidthHz) || options.MinimumBandwidthHz is < 2000 or > 3500
                || !double.IsFinite(options.MaximumBandwidthHz) || options.MaximumBandwidthHz is < 2500 or > 4000
                || options.MinimumBandwidthHz > options.MaximumBandwidthHz
                || !double.IsFinite(options.SmoothingHz) || options.SmoothingHz is < 50 or > 800
                || !double.IsFinite(options.MinimumEdgeProminenceDb) || options.MinimumEdgeProminenceDb is < 0.5 or > 12
                || !double.IsFinite(options.RequiredAsymmetryDb) || options.RequiredAsymmetryDb is < 0 or > 12
                || !double.IsFinite(options.LeakageTolerancePercent) || options.LeakageTolerancePercent is < 0 or > 100
                || !double.IsFinite(options.CarrierOffsetHz) || options.CarrierOffsetHz is < 0 or > 1000)
                throw new ArgumentOutOfRangeException(nameof(options));
            now = now.Kind == DateTimeKind.Local ? now.ToUniversalTime() :
                DateTime.SpecifyKind(now, DateTimeKind.Utc);
            if (!frame.FrequencyTrusted || frame.SpectrumData == null || frame.SpectrumData.Length == 0 ||
                frame.FftSize == 0 || frame.SampleRateHz == 0 ||
                frame.CenterFrequencyHz == 0 || frame.CenterFrequencyHz > Settings.MaxCenterHz ||
                frame.SpectrumData.Length > frame.FftSize)
            {
                Clear();
                return;
            }

            var configuration = (frame.StreamId, frame.CenterFrequencyHz, frame.SampleRateHz,
                frame.FftSize, frame.SpectrumData.Length, frame.Flags);
            if ((frame.Flags & Settings.DiscontinuityFlags) != 0 || _configuration != configuration ||
                _mode != mode || (_lastTime.HasValue && now < _lastTime.Value))
                Clear();
            _configuration = configuration;
            _mode = mode;
            _lastTime = now;
            _detections.RemoveAll(d => now - d.LastDetectedUtc > TimeSpan.FromSeconds(options.HoldSeconds));

            var sampleInterval = TimeSpan.FromSeconds(Math.Min(Settings.SampleInterval.TotalSeconds,
                options.HistorySeconds / 4));
            if (_lastSample.HasValue && now - _lastSample.Value < sampleInterval)
                return;
            _lastSample = now;
            _history.Add(new Sample(now, (byte[])frame.SpectrumData.Clone()));
            _history.RemoveAll(s => now - s.Time > TimeSpan.FromSeconds(options.HistorySeconds));
            if (_history.Count < Settings.MinHistoryFrames)
                return;
            if (_lastAnalysis.HasValue && now - _lastAnalysis.Value < Settings.SampleInterval)
                return;
            _lastAnalysis = now;

            int count = frame.SpectrumData.Length;
            var aggregated = new double[count];
            var current = new double[count];
            var temporal = new byte[_history.Count];
            for (int i = 0; i < count; i++)
            {
                for (int j = 0; j < _history.Count; j++)
                    temporal[j] = _history[j].Data[i];
                aggregated[i] = Aggregate(temporal, options.Aggregation);
                current[i] = ToDb(_history[_history.Count - 1].Data[i]);
            }

            double spacing = frame.BinSpacingHz;
            double firstCenter = frame.FirstBinCenterHz;
            if (options.Algorithm == SsbDetectorAlgorithm.EdgeShape)
            {
                var requiredEdgeHistory = Math.Min(4, (int)Math.Ceiling(options.HistorySeconds / sampleInterval.TotalSeconds));
                var requiredEdgeDuration = TimeSpan.FromSeconds(Math.Min(0.75, options.HistorySeconds / 2));
                if (_history.Count < requiredEdgeHistory || now - _history[0].Time < requiredEdgeDuration)
                {
                    _profile = null;
                    return;
                }
                ProcessEdgeShape(aggregated, firstCenter, spacing, mode, sensitivity, now, options, diagnostics);
                return;
            }

            double leftEdge = frame.LowerEdgeHz;
            double rightEdge = frame.UpperEdgeHz;
            double templateLeft = mode == SsbMode.Usb ? -Settings.PositiveEndHz : -3500;
            double templateRight = mode == SsbMode.Usb ? 3500 : Settings.PositiveEndHz;
            double first = Math.Max(0, Math.Ceiling((leftEdge - templateLeft) / Settings.RasterHz) * Settings.RasterHz);
            double last = Math.Floor((rightEdge - templateRight) / Settings.RasterHz) * Settings.RasterHz;
            if (first > last)
            {
                _profile = null;
                return;
            }

            sensitivity = Math.Clamp(sensitivity, 0, 100);
            double enterSnr = Settings.EnterSnrDb - sensitivity * Settings.SensitivitySnrScale;
            double enterShape = Settings.EnterShape - sensitivity * Settings.SensitivityShapeScale;
            var candidates = new List<Candidate>();
            // A local percentile is robust to a few signals; no energy outside the crop is assumed.
            var noiseBuffer = new double[count];
            for (long frequency = (long)first; frequency <= (long)last; frequency += Settings.RasterHz)
            {
                int lo = Math.Max(0, (int)Math.Ceiling((frequency - Settings.LocalNoiseRadiusHz - firstCenter) / spacing));
                int hi = Math.Min(count - 1, (int)Math.Floor((frequency + Settings.LocalNoiseRadiusHz - firstCenter) / spacing));
                int length = hi - lo + 1;
                if (length <= 0)
                    continue;
                Array.Copy(aggregated, lo, noiseBuffer, 0, length);
                Array.Sort(noiseBuffer, 0, length);
                double noise = noiseBuffer[(length - 1) / Settings.NoisePercentileDivisor];
                var historical = Evaluate(aggregated, firstCenter, spacing, frequency, mode, noise);
                var live = Evaluate(current, firstCenter, spacing, frequency, mode, noise);
                bool existing = _detections.Exists(d => Math.Abs((double)d.FrequencyHz - frequency) <= Settings.MergeDistanceHz);
                double snrThreshold = enterSnr - (existing ? Settings.HoldSnrMarginDb : 0);
                double shapeThreshold = enterShape - (existing ? Settings.HoldShapeMargin : 0);
                bool eligible = historical.Snr >= snrThreshold && historical.Shape >= shapeThreshold &&
                    historical.Bandwidth >= Settings.MinBandwidthHz &&
                    historical.Occupied >= Settings.MinOccupiedFraction &&
                    live.Snr >= snrThreshold * Settings.LiveSnrFactor &&
                    live.Occupied >= Settings.MinOccupiedFraction * Settings.LiveOccupiedFactor;
                candidates.Add(new Candidate(frequency, historical.Shape, historical.Snr, historical.Bandwidth, noise, shapeThreshold, eligible));
                if (frequency > long.MaxValue - Settings.RasterHz)
                    break;
            }

            // Separate real peaks by their intervening saddle, not by a fixed distance.
            // Even ineligible raster points participate in the profile.
            var maxima = new List<int>();
            for (int i = 0; i < candidates.Count; i++)
                if (candidates[i].Eligible &&
                    (i == 0 || Quality(candidates[i]) > Quality(candidates[i - 1])) &&
                    (i == candidates.Count - 1 || Quality(candidates[i]) >= Quality(candidates[i + 1])))
                    maxima.Add(i);
            maxima.Sort((a, b) => Quality(candidates[b]).CompareTo(Quality(candidates[a])));
            var peaks = new List<Candidate>();
            var peakIndexes = new List<int>();
            foreach (int index in maxima)
            {
                double height = Quality(candidates[index]);
                bool distinct = true;
                foreach (int stronger in peakIndexes)
                {
                    double saddle = height;
                    for (int i = Math.Min(index, stronger); i <= Math.Max(index, stronger); i++)
                        saddle = Math.Min(saddle, Quality(candidates[i]));
                    if (saddle > height * (1 - Settings.PeakProminence) ||
                        !HasIndependentSupport(aggregated, firstCenter, spacing, candidates[index], candidates[stronger], mode))
                    {
                        distinct = false;
                        break;
                    }
                }
                if (distinct)
                {
                    peaks.Add(candidates[index]);
                    peakIndexes.Add(index);
                }
            }

            if (diagnostics)
            {
                var points = new SsbDiagnosticPoint[candidates.Count];
                for (int i = 0; i < candidates.Count; i++)
                {
                    var c = candidates[i];
                    bool local = (i == 0 || Quality(c) > Quality(candidates[i - 1]))
                        && (i == candidates.Count - 1 || Quality(c) >= Quality(candidates[i + 1]));
                    points[i] = new SsbDiagnosticPoint(c.Frequency, c.Shape, c.Threshold,
                        local, peakIndexes.Contains(i), c.Eligible, c.Shape);
                }
                _profile = new SsbDiagnosticProfile(Array.AsReadOnly(points), options.DiagnosticView);
            }
            else
                _profile = null;

            var matched = new HashSet<int>();
            foreach (var peak in peaks)
            {
                int best = -1;
                double distance = Settings.MergeDistanceHz + 1;
                for (int i = 0; i < _detections.Count; i++)
                {
                    double d = Math.Abs((double)_detections[i].FrequencyHz - peak.Frequency);
                    if (!matched.Contains(i) && d < distance)
                    {
                        distance = d;
                        best = i;
                    }
                }
                if (best < 0)
                {
                    _detections.Add(new SsbDetection(peak.Frequency, mode, peak.Shape, peak.Snr,
                        peak.Bandwidth, now, now));
                    matched.Add(_detections.Count - 1);
                }
                else
                {
                    var old = _detections[best];
                    long stable = (long)(Math.Round((old.FrequencyHz * (1 - Settings.FrequencyTrackingWeight) +
                        peak.Frequency * Settings.FrequencyTrackingWeight) /
                        Settings.RasterHz, MidpointRounding.AwayFromZero) * Settings.RasterHz);
                    _detections[best] = old with { FrequencyHz = stable, MatchScore = peak.Shape,
                        SignalToNoiseDb = peak.Snr, BandwidthHz = peak.Bandwidth, LastDetectedUtc = now };
                    matched.Add(best);
                }
            }
        }
    }

    private void ProcessEdgeShape(double[] aggregated, double firstCenter, double spacing,
            SsbMode mode, int sensitivity, DateTime now, SsbDetectorOptions options, bool diagnostics)
        {
            const int radiusHz = Settings.LocalNoiseRadiusHz;
            const int widthStepHz = 250;
            var smoothed = SmoothSpectrum(aggregated, spacing, options.SmoothingHz);
            var noiseBuffer = new double[aggregated.Length];
            var candidates = new List<EdgeCandidate>();
            var direction = mode == SsbMode.Usb ? 1d : -1d;
            var fullExtent = radiusHz + options.MaximumBandwidthHz + options.CarrierOffsetHz + options.SmoothingHz;
            var firstCarrier = Math.Ceiling((firstCenter + fullExtent) / Settings.RasterHz) * Settings.RasterHz;
            var lastCarrier = Math.Floor((firstCenter + (aggregated.Length - 1) * spacing - fullExtent)
                / Settings.RasterHz) * Settings.RasterHz;
            var minProminence = Math.Max(0.5, options.MinimumEdgeProminenceDb - sensitivity * 0.015);
            var minSnr = Math.Max(2, 5 - sensitivity * 0.03);
            var scoreThreshold = Math.Max(0.18, 0.22 - sensitivity * 0.001);

            for (long carrier = (long)firstCarrier; carrier <= (long)lastCarrier; carrier += Settings.RasterHz)
            {
                var edge = carrier + direction * options.CarrierOffsetHz;
                int lo = Math.Max(0, (int)Math.Ceiling((carrier - radiusHz - firstCenter) / spacing));
                int hi = Math.Min(aggregated.Length - 1, (int)Math.Floor((carrier + radiusHz - firstCenter) / spacing));
                var length = hi - lo + 1;
                if (length <= 0)
                    continue;
                Array.Copy(aggregated, lo, noiseBuffer, 0, length);
                Array.Sort(noiseBuffer, 0, length);
                var noise = noiseBuffer[(length - 1) / Settings.NoisePercentileDivisor];
                var edgeContrast = MeanOriented(smoothed, firstCenter, spacing, edge, direction, 80, 480)
                    - MeanOriented(smoothed, firstCenter, spacing, edge, direction, -420, -80);
                var gradient = 0d;
                foreach (var scale in new[] { 100d, 200d, 400d })
                {
                    var gradientAtScale = MeanOriented(smoothed, firstCenter, spacing, edge, direction, 0, scale)
                        - MeanOriented(smoothed, firstCenter, spacing, edge, direction, -scale, 0);
                    gradient = Math.Max(gradient, gradientAtScale);
                }

                var best = default(EdgeCandidate);
                var bestWidthScore = double.NegativeInfinity;
                var bestEligible = false;
                for (var width = options.MinimumBandwidthHz; width <= options.MaximumBandwidthHz + 0.1; width += widthStepHz)
                {
                    width = Math.Min(width, options.MaximumBandwidthHz);
                    var start = edge;
                    var end = edge + direction * width;
                    var low = Math.Min(start, end);
                    var high = Math.Max(start, end);
                    var early = MeanOriented(smoothed, firstCenter, spacing, edge, direction, 0, Math.Min(700, width));
                    var middleStart = Math.Min(700, width * 0.25);
                    var middleEnd = Math.Min(1700, width * 0.65);
                    var middle = MeanOriented(smoothed, firstCenter, spacing, edge, direction, middleStart, middleEnd);
                    var lateStart = Math.Min(1700, width * 0.65);
                    var late = MeanOriented(smoothed, firstCenter, spacing, edge, direction, lateStart, width);
                    var tail = MeanOriented(smoothed, firstCenter, spacing, edge, direction, width, width + 600);
                    var mainMean = MeanOriented(smoothed, firstCenter, spacing, edge, direction, 0, width);
                    var oppositeMean = MeanOriented(smoothed, firstCenter, spacing, carrier, -direction, 300, 3000);
                    var preEdgeMean = MeanOriented(smoothed, firstCenter, spacing, edge, direction, -420, -80);
                    var signalSnr = Math.Max(0, mainMean - noise);
                    var mirrorEdge = carrier - direction * options.CarrierOffsetHz;
                    var mirrorRise = MeanOriented(smoothed, firstCenter, spacing, mirrorEdge, -direction, 80, 480)
                        - MeanOriented(smoothed, firstCenter, spacing, mirrorEdge, -direction, -420, -80);
                    var asymmetry = edgeContrast - Math.Max(0, mirrorRise);
                    var asymmetryScore = 1 - Math.Clamp(Math.Max(0, mirrorRise) / Math.Max(minProminence, edgeContrast), 0, 1);
                    var requiredAsymmetryScore = options.RequiredAsymmetryDb == 0
                        ? 0 : options.RequiredAsymmetryDb / (options.RequiredAsymmetryDb + 3)
                            * (1 - sensitivity * 0.002);
                    var occupied = OccupiedFraction(smoothed, firstCenter, spacing, edge, direction, width, noise + 2);
                    var trend = early - late;
                    var edgeScore = Math.Clamp((edgeContrast - minProminence) / Math.Max(1, minProminence * 2), 0, 1);
                    var levelScore = Math.Clamp((signalSnr - minSnr + 4) / 18, 0, 1);
                    var trendScore = Math.Clamp((trend + 2) / 12, 0.1, 1);
                    var returnScore = Math.Clamp((late - tail + 5) / 14, 0, 1);
                    var oppositeLeakRatio = ExcessPowerRatio(oppositeMean, mainMean, noise);
                    var preEdgeLeakRatio = ExcessPowerRatio(preEdgeMean, mainMean, noise);
                    var tailLeakRatio = ExcessPowerRatio(tail, mainMean, noise);
                    var toleratedLeak = options.LeakageTolerancePercent / 100;
                    var leakRatio = Math.Max(oppositeLeakRatio, tailLeakRatio);
                    var leakagePenalty = leakRatio <= toleratedLeak || leakRatio <= 0
                        ? 1
                        : Math.Clamp(1 - 0.7 * (leakRatio - toleratedLeak) / Math.Max(0.01, 1 - toleratedLeak), 0.25, 1);
                    var onsetPenalty = Math.Clamp(1.15 - preEdgeLeakRatio, 0.2, 1);
                    var onsetScore = onsetPenalty;
                    var occupiedScore = Math.Clamp(occupied / 0.45, 0, 1);
                    var leakageScore = (leakagePenalty + onsetScore) / 2;
                    var shape = levelScore * (
                        0.30 * edgeScore
                        + 0.18 * trendScore
                        + 0.15 * returnScore
                        + 0.20 * asymmetryScore
                        + 0.10 * occupiedScore
                        + 0.07 * leakageScore) * onsetScore;
                    var eligible = edgeContrast >= minProminence && gradient >= minProminence * 0.65
                        && signalSnr >= minSnr && asymmetryScore >= requiredAsymmetryScore
                        && asymmetry >= options.RequiredAsymmetryDb * (1 - sensitivity * 0.003)
                        && trend >= -0.5 - sensitivity * 0.005
                        && occupied >= Settings.EdgeMinOccupiedFraction
                        && width * occupied >= Settings.MinBandwidthHz
                        && leakagePenalty >= 0.5 - sensitivity * 0.001
                        && shape >= scoreThreshold;
                    var widthFit = shape + Math.Min(0.08, width / 100_000d);
                    if ((eligible && !bestEligible) || (eligible == bestEligible && widthFit > bestWidthScore))
                    {
                        bestWidthScore = widthFit;
                        bestEligible = eligible;
                        best = new EdgeCandidate((long)Math.Round(carrier / (double)Settings.RasterHz) * Settings.RasterHz,
                            edge, low, high, shape, signalSnr, width * occupied, noise, scoreThreshold,
                            edgeContrast, gradient, ToDisplayLevel(SpectrumAt(smoothed, firstCenter, spacing, edge)),
                            asymmetry, occupied, trend, eligible);
                    }
                    if (width >= options.MaximumBandwidthHz)
                        break;
                }
                candidates.Add(best with { Eligible = bestEligible });
                if (carrier > long.MaxValue - Settings.RasterHz)
                    break;
            }

            var maxima = new List<int>();
            for (int i = 0; i < candidates.Count; i++)
                if (candidates[i].Contrast >= minProminence * 0.5
                    && candidates[i].Gradient >= minProminence * 0.35
                    && (i == 0 || candidates[i].Shape > candidates[i - 1].Shape)
                    && (i == candidates.Count - 1 || candidates[i].Shape >= candidates[i + 1].Shape))
                    maxima.Add(i);
            maxima.Sort((a, b) => candidates[b].Shape.CompareTo(candidates[a].Shape));

            var selected = new List<int>();
            foreach (var index in maxima)
            {
                var candidate = candidates[index];
                if (!candidate.Eligible)
                    continue;
                var duplicate = selected.Any(chosen =>
                {
                    var stronger = candidates[chosen];
                    var edgeDistance = Math.Abs(candidate.EdgeFrequency - stronger.EdgeFrequency);
                    var overlap = IntervalOverlap(candidate.BandStart, candidate.BandEnd,
                        stronger.BandStart, stronger.BandEnd);
                    var smallerBand = Math.Min(candidate.BandEnd - candidate.BandStart,
                        stronger.BandEnd - stronger.BandStart);
                    var overlapRatio = overlap / Math.Max(1, smallerBand);
                    var sameMainRegion = overlapRatio >= 0.65
                        && edgeDistance <= smallerBand * 0.65
                        && candidate.Shape < stronger.Shape * 0.7;
                    return sameMainRegion || (edgeDistance <= Math.Max(600, options.SmoothingHz * 3)
                        && overlapRatio >= 0.55);
                });
                if (!duplicate)
                    selected.Add(index);
            }

            if (diagnostics)
            {
                var accepted = new HashSet<int>(selected);
                var points = new SsbDiagnosticPoint[candidates.Count];
                var edges = new List<SsbDiagnosticEdge>();
                for (int i = 0; i < candidates.Count; i++)
                {
                    var candidate = candidates[i];
                    var local = maxima.Contains(i);
                    var isAccepted = accepted.Contains(i);
                    var value = options.DiagnosticView switch
                    {
                        SsbDiagnosticView.Spectrum => candidate.Spectrum,
                        SsbDiagnosticView.Gradient => Math.Clamp(candidate.Gradient / 16, 0, 1),
                        _ => candidate.Shape
                    };
                    points[i] = new SsbDiagnosticPoint((long)Math.Round(candidate.EdgeFrequency),
                        candidate.Shape, candidate.Threshold, local, isAccepted, candidate.Eligible, value);
                    if (local)
                        edges.Add(new SsbDiagnosticEdge(candidate.EdgeFrequency, candidate.BandStart,
                            candidate.BandEnd, candidate.Shape, candidate.Contrast, candidate.Gradient,
                            candidate.Snr, candidate.Asymmetry, candidate.Occupied, candidate.Trend,
                            candidate.Eligible, isAccepted));
                }
                _profile = new SsbDiagnosticProfile(Array.AsReadOnly(points), options.DiagnosticView,
                    Array.AsReadOnly(edges.ToArray()));
            }
            else
                _profile = null;

            _pendingEdges.RemoveAll(p => now - p.LastDetectedUtc > TimeSpan.FromSeconds(1));
            var matchedTracks = new HashSet<int>();
            var matchedPending = new HashSet<int>();
            foreach (var index in selected)
            {
                var candidate = candidates[index];
                int bestTrack = -1;
                double bestDistance = double.PositiveInfinity;
                for (int i = 0; i < _detections.Count; i++)
                {
                    if (matchedTracks.Contains(i))
                        continue;
                    var previous = _detections[i];
                    var oldEdge = previous.EdgeFrequencyHz == 0 ? previous.FrequencyHz
                        + (mode == SsbMode.Usb ? 300 : -300) : previous.EdgeFrequencyHz;
                    var edgeDistance = Math.Abs(candidate.EdgeFrequency - oldEdge);
                    var overlap = IntervalOverlap(candidate.BandStart, candidate.BandEnd,
                        previous.BandStartFrequencyHz, previous.BandEndFrequencyHz);
                    var oldWidth = Math.Max(1, previous.BandEndFrequencyHz - previous.BandStartFrequencyHz);
                    if (edgeDistance <= Math.Max(600, options.SmoothingHz * 3)
                        && (overlap / Math.Max(1, Math.Min(oldWidth, candidate.BandEnd - candidate.BandStart)) >= 0.35
                            || edgeDistance <= options.SmoothingHz))
                    {
                        if (edgeDistance < bestDistance)
                        {
                            bestTrack = i;
                            bestDistance = edgeDistance;
                        }
                    }
                }
                var carrier = (long)(Math.Round(candidate.Frequency / (double)Settings.RasterHz,
                    MidpointRounding.AwayFromZero) * Settings.RasterHz);
                if (bestTrack < 0)
                {
                    int bestPending = -1;
                    double pendingDistance = double.PositiveInfinity;
                    for (int i = 0; i < _pendingEdges.Count; i++)
                    {
                        if (matchedPending.Contains(i))
                            continue;
                        var pending = _pendingEdges[i].Candidate;
                        var edgeDistance = Math.Abs(candidate.EdgeFrequency - pending.EdgeFrequency);
                        var overlap = IntervalOverlap(candidate.BandStart, candidate.BandEnd,
                            pending.BandStart, pending.BandEnd);
                        var smallerBand = Math.Min(candidate.BandEnd - candidate.BandStart,
                            pending.BandEnd - pending.BandStart);
                        if (edgeDistance <= Math.Max(600, options.SmoothingHz * 3)
                            && (overlap / Math.Max(1, smallerBand) >= 0.35
                                || edgeDistance <= options.SmoothingHz)
                            && edgeDistance < pendingDistance)
                        {
                            bestPending = i;
                            pendingDistance = edgeDistance;
                        }
                    }

                    if (bestPending < 0)
                    {
                        _pendingEdges.Add(new PendingEdgeCandidate(candidate, now, now, 1));
                        matchedPending.Add(_pendingEdges.Count - 1);
                    }
                    else
                    {
                        var pending = _pendingEdges[bestPending];
                        matchedPending.Add(bestPending);
                        if (pending.Confirmations >= 1)
                        {
                            _detections.Add(new SsbDetection(carrier, mode, candidate.Shape, candidate.Snr,
                                candidate.Bandwidth, pending.FirstDetectedUtc, now)
                            {
                                BandStartFrequencyHz = candidate.BandStart,
                                BandEndFrequencyHz = candidate.BandEnd,
                                EdgeFrequencyHz = candidate.EdgeFrequency
                            });
                            matchedTracks.Add(_detections.Count - 1);
                            _pendingEdges[bestPending] = pending with { Confirmations = 0 };
                        }
                        else
                            _pendingEdges[bestPending] = pending with
                            {
                                Candidate = candidate,
                                LastDetectedUtc = now,
                                Confirmations = pending.Confirmations + 1
                            };
                    }
                }
                else
                {
                    var previous = _detections[bestTrack];
                    var stable = (long)(Math.Round((previous.FrequencyHz * 0.85 + carrier * 0.15)
                        / Settings.RasterHz, MidpointRounding.AwayFromZero) * Settings.RasterHz);
                    _detections[bestTrack] = previous with
                    {
                        FrequencyHz = stable,
                        MatchScore = candidate.Shape,
                        SignalToNoiseDb = candidate.Snr,
                        BandwidthHz = candidate.Bandwidth,
                        LastDetectedUtc = now,
                        BandStartFrequencyHz = candidate.BandStart,
                        BandEndFrequencyHz = candidate.BandEnd,
                        EdgeFrequencyHz = candidate.EdgeFrequency
                    };
                    matchedTracks.Add(bestTrack);
                }
            }
            _pendingEdges.RemoveAll(p => p.Confirmations == 0);
        }

        private static double[] SmoothSpectrum(double[] spectrum, double spacing, double widthHz)
        {
            var powers = new double[spectrum.Length + 1];
            for (int i = 0; i < spectrum.Length; i++)
                powers[i + 1] = powers[i] + Math.Pow(10, spectrum[i] / 10);
            var result = new double[spectrum.Length];
            var radius = Math.Max(spacing, widthHz / 2);
            for (int i = 0; i < spectrum.Length; i++)
            {
                var first = Math.Max(0, (int)Math.Floor(i - radius / spacing));
                var last = Math.Min(spectrum.Length - 1, (int)Math.Ceiling(i + radius / spacing));
                result[i] = 10 * Math.Log10(Math.Max(1e-30, (powers[last + 1] - powers[first]) / (last - first + 1)));
            }
            return result;
        }

    private static double MeanOriented(double[] values, double firstCenter, double spacing,
            double origin, double direction, double start, double end)
        {
            var low = direction > 0 ? origin + start : origin - end;
            var high = direction > 0 ? origin + end : origin - start;
            var first = Math.Max(0, (int)Math.Floor((low - firstCenter) / spacing - 0.5));
            var last = Math.Min(values.Length - 1, (int)Math.Ceiling((high - firstCenter) / spacing + 0.5));
            var sum = 0d;
            var width = 0d;
            for (int i = first; i <= last; i++)
            {
                var center = firstCenter + i * spacing;
                var overlap = Math.Max(0, Math.Min(center + spacing / 2, high) - Math.Max(center - spacing / 2, low));
                sum += values[i] * overlap;
                width += overlap;
            }
            return width > 0 ? sum / width : -160;
        }

    private static double OccupiedFraction(double[] values, double firstCenter, double spacing,
            double origin, double direction, double widthHz, double threshold)
        {
            var low = direction > 0 ? origin : origin - widthHz;
            var high = direction > 0 ? origin + widthHz : origin;
            var first = Math.Max(0, (int)Math.Floor((low - firstCenter) / spacing - 0.5));
            var last = Math.Min(values.Length - 1, (int)Math.Ceiling((high - firstCenter) / spacing + 0.5));
            var occupied = 0d;
            var total = 0d;
            for (int i = first; i <= last; i++)
            {
                var center = firstCenter + i * spacing;
                var overlap = Math.Max(0, Math.Min(center + spacing / 2, high) - Math.Max(center - spacing / 2, low));
                total += overlap;
                if (values[i] >= threshold)
                    occupied += overlap;
            }
            return total > 0 ? occupied / total : 0;
        }

    private static double IntervalOverlap(double a0, double a1, double b0, double b1) =>
            Math.Max(0, Math.Min(Math.Max(a0, a1), Math.Max(b0, b1))
                - Math.Max(Math.Min(a0, a1), Math.Min(b0, b1)));

    private static double ExcessPowerRatio(double secondaryDb, double mainDb, double noiseDb)
    {
        var secondary = Math.Max(0, secondaryDb - noiseDb);
        var main = Math.Max(1, mainDb - noiseDb);
        return Math.Pow(10, Math.Clamp((secondary - main) / 10, -20, 6));
    }

    private static double ToDisplayLevel(double db) => Math.Clamp((db + 140) / 100, 0, 1);

    private static double SpectrumAt(double[] values, double firstCenter, double spacing, double frequency)
    {
        var index = (frequency - firstCenter) / spacing;
        var low = Math.Clamp((int)Math.Floor(index), 0, values.Length - 1);
        var high = Math.Min(values.Length - 1, low + 1);
        var fraction = Math.Clamp(index - low, 0, 1);
        return values[low] * (1 - fraction) + values[high] * fraction;
    }

    private static double ToDb(byte value) => -160 + value * (128.0 / 255);
    private static double[] CreateLinearPowers()
    {
        var result = new double[256];
        for (int i = 0; i < result.Length; i++)
            result[i] = Math.Pow(10, ToDb((byte)i) / 10);
        return result;
    }

    internal static double Aggregate(byte[] samples, SsbAggregationMethod method)
    {
        if (samples.Length == 0)
            throw new ArgumentException("At least one spectrum sample is required.", nameof(samples));
        if (method == SsbAggregationMethod.MeanPower)
        {
            double sum = 0;
            foreach (byte value in samples)
                sum += LinearPowers[value];
            return 10 * Math.Log10(sum / samples.Length);
        }
        double percentile = method switch
        {
            SsbAggregationMethod.Median => 0.5,
            SsbAggregationMethod.Percentile70 => 0.70,
            SsbAggregationMethod.Percentile75 => 0.75,
            SsbAggregationMethod.Percentile80 => 0.80,
            SsbAggregationMethod.Percentile90 => 0.90,
            _ => throw new ArgumentOutOfRangeException(nameof(method))
        };
        Array.Sort(samples);
        return ToDb(samples[(int)Math.Floor((samples.Length - 1) * percentile)]);
    }
    private static double Quality(Candidate c) => c.Shape * Math.Min(c.Snr, Settings.QualitySnrLimitDb);

    private static bool HasIndependentSupport(double[] spectrum, double firstCenter, double spacing,
        Candidate candidate, Candidate stronger, SsbMode mode)
    {
        double start = candidate.Frequency + (mode == SsbMode.Usb ? Settings.PositiveStartHz : -Settings.PositiveEndHz);
        double end = candidate.Frequency + (mode == SsbMode.Usb ? Settings.PositiveEndHz : -Settings.PositiveStartHz);
        double otherStart = stronger.Frequency + (mode == SsbMode.Usb ? Settings.PositiveStartHz : -Settings.PositiveEndHz);
        double otherEnd = stronger.Frequency + (mode == SsbMode.Usb ? Settings.PositiveEndHz : -Settings.PositiveStartHz);
        if (end <= otherStart || start >= otherEnd)
            return true;

        // The extra shoulder must contain energy not already explained by the stronger
        // passband. A ripple or the tail of one voice spectrum cannot provide it.
        if (start < otherStart) end = Math.Min(end, otherStart);
        else start = Math.Max(start, otherEnd);
        double width = end - start;
        if (width <= 0) return false;
        int lo = Math.Max(0, (int)Math.Floor((start - firstCenter) / spacing - 0.5));
        int hi = Math.Min(spectrum.Length - 1, (int)Math.Ceiling((end - firstCenter) / spacing + 0.5));
        double occupied = 0;
        for (int i = lo; i <= hi; i++)
        {
            double center = firstCenter + i * spacing;
            double overlap = Math.Max(0, Math.Min(center + spacing / 2, end) -
                Math.Max(center - spacing / 2, start));
            if (spectrum[i] - candidate.Noise >= Settings.OccupiedAboveNoiseDb)
                occupied += overlap;
        }
        return occupied >= width * Settings.MinIndependentOccupiedFraction;
    }

    private static (double Shape, double Snr, double Bandwidth, double Occupied) Evaluate(
        double[] values, double firstCenter, double spacing, long carrier, SsbMode mode, double noise)
    {
        double weighted = 0, positiveWeight = 0, positiveEnergy = 0, positiveWidth = 0;
        double oppositeEnergy = 0, oppositeWidth = 0;
        double occupied = 0, bandwidth = 0;
        foreach (var segment in Settings.Template)
        {
            double start = mode == SsbMode.Usb ? segment.Start : -segment.End;
            double end = mode == SsbMode.Usb ? segment.End : -segment.Start;
            int lo = Math.Max(0, (int)Math.Floor((carrier + start - firstCenter) / spacing - 0.5));
            int hi = Math.Min(values.Length - 1, (int)Math.Ceiling((carrier + end - firstCenter) / spacing + 0.5));
            double energy = 0, width = 0;
            for (int i = lo; i <= hi; i++)
            {
                double center = firstCenter + i * spacing;
                double overlap = Math.Max(0, Math.Min(center + spacing / 2, carrier + end) -
                    Math.Max(center - spacing / 2, carrier + start));
                double excess = Math.Max(0, values[i] - noise);
                energy += excess * overlap;
                width += overlap;
                if (segment.Weight > 0 && excess >= Settings.OccupiedAboveNoiseDb)
                {
                    occupied += overlap;
                    bandwidth += overlap;
                }
            }
            if (width <= 0) continue;
            if (segment.Start == -Settings.PositiveEndHz)
            {
                oppositeEnergy = energy;
                oppositeWidth = width;
            }
            else
                weighted += segment.Weight * energy / width;
            if (segment.Weight > 0)
            {
                positiveWeight += segment.Weight;
                positiveEnergy += energy;
                positiveWidth += width;
            }
        }
        double snr = positiveWidth > 0 ? positiveEnergy / positiveWidth : 0;
        // A neighbouring transmission can occupy the opposite side without invalidating
        // this carrier. Limit that one penalty; the carrier gap and far edge remain strict.
        if (oppositeWidth > 0)
            weighted -= Math.Min(oppositeEnergy / oppositeWidth, snr * Settings.OppositePenaltyLimit);
        double shape = positiveWeight > 0 && snr > 0 ? weighted / (positiveWeight * snr) : 0;
        return (Math.Clamp(shape, 0, 1), snr, bandwidth, positiveWidth > 0 ? occupied / positiveWidth : 0);
    }

    /// <summary>Returns a detached, frequency-ordered snapshot; held detections expire on Process.</summary>
    internal IReadOnlyList<SsbDetection> GetSnapshot()
    {
        lock (_gate)
        {
            var result = _detections.ToArray();
            Array.Sort(result, (a, b) => a.FrequencyHz.CompareTo(b.FrequencyHz));
            return Array.AsReadOnly(result);
        }
    }

    internal SsbDiagnosticProfile? GetProfile()
    {
        lock (_gate) return _profile;
    }

    /// <summary>Returns the nearest held detection, or null; no maximum distance is imposed.</summary>
    internal SsbDetection? FindNearest(long frequencyHz)
    {
        lock (_gate)
        {
            SsbDetection? best = null;
            double distance = double.PositiveInfinity;
            foreach (var detection in _detections)
            {
                double d = Math.Abs((double)detection.FrequencyHz - frequencyHz);
                if (d < distance || (d == distance && detection.FrequencyHz < best!.FrequencyHz))
                {
                    distance = d;
                    best = detection;
                }
            }
            return best;
        }
    }

    internal void Reset() { lock (_gate) Clear(); }

    private void Clear()
    {
        _history.Clear();
        _detections.Clear();
        _pendingEdges.Clear();
        _configuration = null;
        _mode = null;
        _lastTime = null;
        _lastSample = null;
        _lastAnalysis = null;
        _profile = null;
    }
}
