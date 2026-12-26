using System;
using System.Collections.Generic;
using System.Linq;

namespace FTX1Control.Services;

public enum SsbAggregationMethod
{
    Median, Percentile70, Percentile75, Percentile80, Percentile90, MeanPower
}

public enum SsbDiagnosticView { Spectrum, Gradient, MatchScore }

internal enum SsbMode { Usb, Lsb }

internal enum SsbTemporalMode { Disabled, DiagnosticsOnly, AdditionalDetections }
internal enum SsbDirectionalTrackingMode { Disabled, EdgeShape, Temporal, Both }
internal enum SsbTemporalResolution { Native, Hz50, Hz100 }
internal enum SsbDetectionCombination { Or, And }
internal enum SsbCombinedCarrier { EdgeShape, Temporal, Average, CloserToSideband }
internal enum SsbStationaryEmissionAlgorithm { MinimumMaximum, PercentileRange, MedianAbsoluteDeviation }

public sealed record SsbSensitivityPresetValues(
    int DetectionSensitivity,
    double MinimumEdgeProminenceDb,
    double RequiredAsymmetryDb,
    double LeakageTolerancePercent,
    bool ExperimentalSensitivityEnabled,
    double LevelExponent,
    double MinimumMatchScore);

public sealed record SsbTemporalPresetValues(
    double HistorySeconds,
    int WindowMilliseconds,
    int OverlapPercent,
    int SampleRateHz,
    SsbAggregationMethod Aggregation,
    int ResolutionIndex,
    double FrequencyToleranceHz,
    int MinimumIndependentConfirmations,
    double MinimumConfidence);

public static class SsbPresetCatalog
{
    private static readonly IReadOnlyList<SsbSensitivityPresetValues> SensitivityPresets =
    [
        new(25, 4, 3, 45, false, 1, 0.18),
        new(50, 3, 2, 60, false, 1, 0.18),
        new(80, 2.5, 1.5, 70, false, 1, 0.18),
        new(100, 2, 1.5, 75, true, 0.75, 0.15)
    ];

    private static readonly IReadOnlyList<SsbTemporalPresetValues> TemporalPresets =
    [
        new(6, 750, 50, 20, SsbAggregationMethod.Percentile75, 2, 150, 4, 0.80),
        new(5, 500, 50, 20, SsbAggregationMethod.Percentile75, 2, 200, 3, 0.65),
        new(8, 500, 50, 20, SsbAggregationMethod.Percentile75, 2, 250, 3, 0.55),
        new(8, 500, 50, 20, SsbAggregationMethod.Percentile75, 2, 250, 2, 0.45)
    ];

    public static IReadOnlyList<SsbSensitivityPresetValues> Sensitivity => SensitivityPresets;
    public static IReadOnlyList<SsbTemporalPresetValues> Temporal => TemporalPresets;

    public static int RecognizeSensitivity(
        int detectionSensitivity, double minimumEdgeProminenceDb, double requiredAsymmetryDb,
        double leakageTolerancePercent, bool experimentalSensitivityEnabled,
        double levelExponent, double minimumMatchScore)
    {
        for (var i = 0; i < SensitivityPresets.Count; i++)
        {
            var preset = SensitivityPresets[i];
            if (detectionSensitivity == preset.DetectionSensitivity
                && DoubleEquals(minimumEdgeProminenceDb, preset.MinimumEdgeProminenceDb)
                && DoubleEquals(requiredAsymmetryDb, preset.RequiredAsymmetryDb)
                && DoubleEquals(leakageTolerancePercent, preset.LeakageTolerancePercent)
                && experimentalSensitivityEnabled == preset.ExperimentalSensitivityEnabled
                && DoubleEquals(levelExponent, preset.LevelExponent)
                && DoubleEquals(minimumMatchScore, preset.MinimumMatchScore))
                return i;
        }
        return 4;
    }

    public static int RecognizeTemporal(
        double historySeconds, int windowMilliseconds, int overlapPercent, int sampleRateHz,
        int aggregationIndex, int resolutionIndex, double frequencyToleranceHz,
        int minimumIndependentConfirmations, double minimumConfidence)
    {
        for (var i = 0; i < TemporalPresets.Count; i++)
        {
            var preset = TemporalPresets[i];
            if (DoubleEquals(historySeconds, preset.HistorySeconds)
                && windowMilliseconds == preset.WindowMilliseconds
                && overlapPercent == preset.OverlapPercent
                && sampleRateHz == preset.SampleRateHz
                && aggregationIndex == (int)preset.Aggregation
                && resolutionIndex == preset.ResolutionIndex
                && DoubleEquals(frequencyToleranceHz, preset.FrequencyToleranceHz)
                && minimumIndependentConfirmations == preset.MinimumIndependentConfirmations
                && DoubleEquals(minimumConfidence, preset.MinimumConfidence))
                return i;
        }
        return 4;
    }

    private static bool DoubleEquals(double left, double right) =>
        Math.Abs(left - right) <= 0.0001;
}

internal sealed record SsbTemporalOptions(
    SsbTemporalMode Mode = SsbTemporalMode.Disabled,
    double HistorySeconds = 5,
    int WindowMilliseconds = 500,
    int OverlapPercent = 50,
    int SampleRateHz = 20,
    SsbAggregationMethod Aggregation = SsbAggregationMethod.Percentile75,
    double FrequencyToleranceHz = 200,
    int MinimumIndependentConfirmations = 3,
    double MinimumConfidence = 0.65)
{
    public SsbTemporalResolution Resolution { get; init; } = SsbTemporalResolution.Hz100;
    public SsbDetectionCombination Combination { get; init; } = SsbDetectionCombination.Or;
    public int MatchToleranceHz { get; init; } = 500;
    public SsbCombinedCarrier CombinedCarrier { get; init; } = SsbCombinedCarrier.EdgeShape;
}

internal sealed record SsbDetectorOptions(
    SsbAggregationMethod Aggregation = SsbAggregationMethod.Percentile75,
    double HistorySeconds = 3,
    double HoldSeconds = 5,
    double MinimumBandwidthHz = 2500,
    double MaximumBandwidthHz = 3500,
    double SmoothingHz = 200,
    double MinimumEdgeProminenceDb = 3,
    double RequiredAsymmetryDb = 2,
    double LeakageTolerancePercent = 60,
    double CarrierOffsetHz = 0,
    int FrequencyRasterHz = 100,
    SsbDiagnosticView DiagnosticView = SsbDiagnosticView.MatchScore,
    bool SuppressionEnabled = true,
    int MinimumSeparationHz = 0,
    bool DirectionalTrackingEnabled = true,
    int DirectionalTrackingStrength = 50,
    bool AdjacentEmissionDetectionEnabled = false,
    bool ExperimentalSensitivityEnabled = false,
    double LevelExponent = 1,
    double MinimumMatchScore = 0.18,
    bool LimitToIaruRegion1SsbRanges = false)
{
    public SsbTemporalOptions Temporal { get; init; } = new();
    public SsbDirectionalTrackingMode? DirectionalTrackingMode { get; init; }
    public int DirectionalTrackingEnergyAdaptation { get; init; }
    public double DirectionalTrackingEnergyThresholdDb { get; init; } = 10;
    public bool ContinuousNarrowbandRejection { get; init; }
    public double ContinuousNarrowbandMinimumProminenceDb { get; init; } = 6;
    public double ContinuousNarrowbandMinimumPresencePercent { get; init; } = 90;
    public double ContinuousNarrowbandReleaseSeconds { get; init; } = 1;
    public bool StationaryEmissionRejection { get; init; }
    public SsbStationaryEmissionAlgorithm StationaryEmissionAlgorithm { get; init; }
    public double StationaryEmissionMaximumSpreadDb { get; init; } = 2;
    public double StationaryEmissionMinimumDurationSeconds { get; init; } = 4;
}

internal sealed record SsbNarrowbandMask(
    double FrequencyHz, double WidthHz, double Presence, double StartHz, double EndHz,
    DateTime LastConfirmedUtc)
{
    public DateTime? GeometrySinceUtc { get; init; }
    public double? LastObservedStartHz { get; init; }
    public double? LastObservedEndHz { get; init; }
}

internal enum SsbDirectionalMovement { Inward, Outward }

internal sealed record SsbEdgeConfirmation(double FrequencyHz, DateTime FirstUtc, DateTime LastUtc, int Count)
{
    public SsbDirectionalMovement? Direction { get; init; }
}

internal enum SsbTrackingReason
{
    SameTransmission,
    DirectionalHysteresis,
    InsufficientQualityAdvantage,
    AwaitingConfirmations,
    NoData,
    EdgeNotCredible,
    Relocation
}

internal sealed record SsbTrackDiagnostic(double EdgeFrequencyHz, SsbTrackingReason Reason);

internal sealed record SsbDirectionalEnergyDiagnostics(
    double? OuterEnergyDb, double? InnerEnergyDb, double? DeltaEnergyDb,
    double NominalStrength, double EffectiveStrength)
{
    public double InwardStrength { get; init; }
    public double OutwardStrength { get; init; }
    public SsbDirectionalMovement Direction { get; init; }
    public double ThresholdDb { get; init; } = 10;
}

internal enum SsbCarrierSource { Standard, Harmonic }

internal sealed record SsbDetection(
    long FrequencyHz, SsbMode Mode, double MatchScore, double SignalToNoiseDb,
    double BandwidthHz, DateTime FirstDetectedUtc, DateTime LastDetectedUtc)
{
    public bool ContextualCandidate { get; init; }
    public double BandStartFrequencyHz { get; init; }
    public double BandEndFrequencyHz { get; init; }
    public double EdgeFrequencyHz { get; init; }
    public double EstimatedFrequencyHz { get; init; }
    // Publication metadata only. The detector and fusion still track EstimatedFrequencyHz.
    public double? StandardCarrierBeforeRasterHz { get; init; }
    public double? HarmonicCarrierBeforeRasterHz => HarmonicEstimate?.CarrierHz;
    public SsbCarrierSource CarrierSource { get; init; }
    public double? SelectedCarrierBeforeRasterHz => CarrierSource == SsbCarrierSource.Harmonic
        ? HarmonicCarrierBeforeRasterHz : StandardCarrierBeforeRasterHz;
    public SsbHarmonicEstimate? HarmonicEstimate { get; init; }
    internal long HarmonicValidUntilTicks { get; init; }

    internal double StandardCarrier(double offsetHz) =>
        double.IsFinite(EstimatedFrequencyHz) && EstimatedFrequencyHz > 0
            ? EstimatedFrequencyHz + (Mode == SsbMode.Usb ? -offsetHz : offsetHz)
            : StandardCarrierBeforeRasterHz ?? FrequencyHz;

    public DateTime LastActivityUtc { get; init; }
    public SsbEdgeConfirmation? EdgeConfirmation { get; init; }
    public DateTime? EdgeUntrustedSinceUtc { get; init; }
    public int DetectionConfidencePercent { get; init; }
    public SsbConfidenceDiagnostics? ConfidenceDiagnostics { get; init; }
    public SsbDirectionalEnergyDiagnostics? DirectionalEnergy { get; init; }
    public SsbDetectionMatch? CombinationMatch { get; init; }
}

internal readonly record struct SsbDiagnosticPoint(
    long FrequencyHz, double Shape, double Threshold, bool LocalMaximum, bool Accepted, bool Eligible,
    double Value = double.NaN, bool SuppressedBySeparation = false, bool Contextual = false);

internal readonly record struct SsbDiagnosticEdge(
    double EdgeFrequencyHz, double BandStartFrequencyHz, double BandEndFrequencyHz,
    double Score, double EdgeContrastDb, double GradientDb, double SignalToNoiseDb,
    double AsymmetryDb, double OccupiedFraction, double TrendDb, bool Eligible, bool Accepted,
    bool SuppressedBySeparation = false, bool Contextual = false);

internal sealed record SsbDiagnosticProfile(
    IReadOnlyList<SsbDiagnosticPoint> Points,
    SsbDiagnosticView View = SsbDiagnosticView.MatchScore,
    IReadOnlyList<SsbDiagnosticEdge>? Edges = null,
    IReadOnlyList<SsbTrackDiagnostic>? Tracking = null)
{
    public SsbDiagnosticSnapshot? Snapshot { get; init; }
    public IReadOnlyList<HarmonicAnalysisResult>? HarmonicResults { get; init; }
    public IReadOnlyList<SsbCandidateDiagnostics> Candidates { get; init; } =
        Array.Empty<SsbCandidateDiagnostics>();
    public IReadOnlyList<SsbCandidateDiagnostics> TemporalCandidates { get; init; } =
        Array.Empty<SsbCandidateDiagnostics>();
    internal int TemporalNonMaxima { get; init; }
    internal IReadOnlyList<double> TemporalNonMaximumFrequencies { get; init; } = Array.Empty<double>();
}

/// <summary>Experimental, spectrum-only SSB detector. Process is called by one worker.</summary>
internal sealed class SsbSignalDetector
{
    // Frequencies are relative to the suppressed carrier, not the centre of the audio passband.
    private static class Settings
    {
        internal const int RasterHz = 100;
        internal const int LocalNoiseRadiusHz = 6500;
        internal const double MinBandwidthHz = 900;
        internal const double EdgeMinOccupiedFraction = 0.25;
        internal const int NoisePercentileDivisor = 4;
        internal const ushort DiscontinuityFlags = 0x0006;
        // Keep sub-Hz bin arithmetic and the 100 Hz raster exactly representable in doubles.
        internal const ulong MaxCenterHz = 1UL << 52;
        internal const int MinHistoryFrames = 3;
        internal static readonly TimeSpan SampleInterval = TimeSpan.FromMilliseconds(250);
        internal const double DirectionalConsistencyHz = 200;
        internal const double DirectionalMaximumScoreImprovement = 0.16;
        internal const double DirectionalHistoryFraction = 0.5;
        internal const double DirectionalDeadbandHz = 0.001;
        internal const double DirectionalEnergyWindowHz = 200;
        internal static readonly TimeSpan EdgeRecoveryDelay = TimeSpan.FromSeconds(1.5);
        internal static readonly TimeSpan RelocationConfirmationDuration = TimeSpan.FromSeconds(1);
        internal const int RelocationConfirmations = 5;
    }

    private static class NarrowbandSettings
    {
        internal const double WindowSeconds = 3;
        internal const double MinimumCoverageSeconds = 2.75;
        internal const double MaximumWidthHz = 150;
        internal const double MinimumPresence = 0.9;
        internal const double MinimumProminenceDb = 6;
        internal const double BackgroundDistanceHz = 200;
        internal const double MinimumBinsPerMaximumWidth = 3;
        internal const int MinimumFrames = 10;
        internal const double ReleaseSeconds = 1;
        internal static readonly TimeSpan GeometryHold = TimeSpan.FromSeconds(3);
    }

    private sealed record Sample(DateTime Time, byte[] Data, bool[]? Valid, ulong Center, uint Rate, ushort Fft, int Bins);
    internal readonly record struct EdgeCandidate(
        long Frequency, double EdgeFrequency, double BandStart, double BandEnd, double Shape,
        double Snr, double Bandwidth, double Noise, double Threshold, double Contrast,
        double Gradient, double Spectrum, double Asymmetry, double Occupied, double Trend, bool Eligible)
    {
        public SsbCandidateDiagnostics? Diagnostics { get; init; }
        public bool Contextual { get; init; }
        public bool Recoverable { get; init; }
        public double ShapeConfidence { get; init; }
        public double LeakagePenalty { get; init; }
        public double AsymmetryScore { get; init; }
    }
    internal sealed record PendingEdgeCandidate(
        EdgeCandidate Candidate, DateTime FirstDetectedUtc, DateTime LastDetectedUtc, int Confirmations);
    internal sealed record DiagnosticGeometry(uint Stream, uint Rate, ushort Fft, int Bins);
    internal sealed record DiagnosticState(
        IReadOnlyList<SsbDiagnosticSample> History, IReadOnlyList<SsbDetection> Tracks,
        IReadOnlyList<PendingEdgeCandidate> Pending, DiagnosticGeometry? Geometry, SsbMode? Mode,
        DateTime? LastTime, DateTime? LastSample, DateTime? LastAnalysis,
        SsbDetectorOptions? LastClassificationOptions, int? LastSensitivity, bool NeedsReclassification,
        int FrequencyRasterHz, double CarrierOffsetHz, bool DirectionalTrackingEnabled, int DirectionalTrackingStrength)
    {
        public IReadOnlyList<SsbNarrowbandMask> NarrowbandMasks { get; init; } = Array.Empty<SsbNarrowbandMask>();
        public int DirectionalTrackingEnergyAdaptation { get; init; }
        public double DirectionalTrackingEnergyThresholdDb { get; init; } = 10;
        public ulong NarrowbandCenterHz { get; init; }
        public DateTime? NarrowbandSinceUtc { get; init; }
    }
    private readonly object _gate = new();
    private readonly List<Sample> _history = new();
    private readonly List<SsbDetection> _detections = new();
    private readonly List<PendingEdgeCandidate> _pendingEdges = new();
    private readonly List<EdgeCandidate> _edgeCandidates = new();
    private double[] _noiseBuffer = Array.Empty<double>();
    private EdgeCandidate?[] _carrierCandidates = Array.Empty<EdgeCandidate?>();
    private double[] _temporalAggregated = Array.Empty<double>();
    private bool[] _temporalValid = Array.Empty<bool>();
    private byte[] _temporalSamples = Array.Empty<byte>();
    private double[] _temporalLive = Array.Empty<double>();
    private int[] _invalidPrefix = Array.Empty<int>();
    private readonly SmoothingWorkspace _temporalSmoothing = new();
    private readonly SmoothingWorkspace _temporalLiveSmoothing = new();
    private FtxSpectrumFrame? _temporalTrackingFrame;
    internal long ParallelAllocatedBytes { get; private set; }
    private (uint Stream, uint Rate, ushort Fft, int Bins)? _configuration;
    private SsbMode? _mode;
    private DateTime? _lastTime;
    private DateTime? _lastSample;
    private DateTime? _lastAnalysis;
    private SsbDiagnosticProfile? _profile;
    private IReadOnlyList<SsbDetection> _recoveryEdges = Array.Empty<SsbDetection>();

    internal IReadOnlyList<SsbDetection> GetRecoveryEdges()
    {
        lock (_gate) return _recoveryEdges;
    }
    private int _frequencyRasterHz = 100;
    private double _carrierOffsetHz;
    private bool _directionalTrackingEnabled = true;
    private int _directionalTrackingStrength = 50;
    private int _directionalTrackingEnergyAdaptation;
    private double _directionalTrackingEnergyThresholdDb = 10;
    private SsbDetectorOptions? _lastClassificationOptions;
    private int? _lastSensitivity;
    private bool _needsReclassification;
    private IReadOnlyList<SsbNarrowbandMask> _narrowbandMasks = Array.Empty<SsbNarrowbandMask>();
    private ulong _narrowbandCenterHz;
    private DateTime? _narrowbandSinceUtc;
    private int[] _narrowbandHits = Array.Empty<int>();
    private bool[] _narrowbandPresent = Array.Empty<bool>();
    private static readonly double[] LinearPowers = CreateLinearPowers();
    private static readonly SsbDiagnosticValues.Schema EdgeComponentSchema = new(
        "LevelScore", "EdgeScore", "TrendScore", "ReturnScore", "AsymmetryScore",
        "OccupiedScore", "LeakageScore", "LeakagePenalty", "OnsetScore",
        "EffectiveLevelScore", "LevelExponent", "ShapeConfidence", "BaselineMatchScore",
        "MatchScore", "EffectiveMatchScoreThreshold", "MatchScoreDelta",
        "OppositeLeakRatio", "PreEdgeLeakRatio", "TailLeakRatio", "NoiseDbFs",
        "EarlyDbFs", "MiddleDbFs", "LateDbFs", "TailDbFs", "MainMeanDbFs",
        "OppositeMeanDbFs", "PreEdgeMeanDbFs", "MirrorRiseDb", "WidthHz", "WidthFit",
        "SignalToNoiseDb", "OccupiedFraction", "AsymmetryDb", "EdgeContrastDb");
    private static readonly SsbDiagnosticValues.Schema TemporalComponentSchema = new(
        "SignalToNoiseDb", "WidthHz", "OccupiedFraction", "EdgeContrastDb",
        "ShapeConfidence", "LeakagePenalty", "AsymmetryScore", "AsymmetryDb", "BinSpacingHz");

    /// <summary>
    /// Adds a spectrum and periodically evaluates it. Sensitivity is clamped to 0..100;
    /// higher values lower the SNR and shape thresholds. Times are interpreted as UTC.
    /// Returns true when an analysis with usable spectrum coverage completes.
    /// </summary>
    internal bool Process(FtxSpectrumFrame frame, SsbMode mode, int sensitivity, DateTime now,
        SsbDetectorOptions? options = null, bool diagnostics = false)
    {
        lock (_gate)
        {
            options ??= new SsbDetectorOptions();
            if (!Enum.IsDefined(options.Aggregation) || !double.IsFinite(options.HistorySeconds)
                || options.HistorySeconds is < 0.5 or > 5
                || !double.IsFinite(options.HoldSeconds) || options.HoldSeconds is < 1 or > 15
                || !Enum.IsDefined(options.DiagnosticView)
                || !double.IsFinite(options.MinimumBandwidthHz) || options.MinimumBandwidthHz is < 2000 or > 3500
                || !double.IsFinite(options.MaximumBandwidthHz) || options.MaximumBandwidthHz is < 2500 or > 4000
                || options.MinimumBandwidthHz > options.MaximumBandwidthHz
                || !double.IsFinite(options.SmoothingHz) || options.SmoothingHz is < 50 or > 800
                || !double.IsFinite(options.MinimumEdgeProminenceDb) || options.MinimumEdgeProminenceDb is < 0.5 or > 12
                || !double.IsFinite(options.RequiredAsymmetryDb) || options.RequiredAsymmetryDb is < 0 or > 12
                || !double.IsFinite(options.LeakageTolerancePercent) || options.LeakageTolerancePercent is < 0 or > 100
                || !double.IsFinite(options.CarrierOffsetHz) || options.CarrierOffsetHz is < -1000 or > 1000
                || options.FrequencyRasterHz is not (50 or 100 or 200 or 500 or 1000)
                || options.MinimumSeparationHz is not (0 or 1000 or 1500 or 2000 or 2500 or 3000)
                || (options.DirectionalTrackingMode is { } trackingMode && !Enum.IsDefined(trackingMode))
                || options.DirectionalTrackingStrength is < 0 or > 100
                || options.DirectionalTrackingEnergyAdaptation is < 0 or > 100
                || !double.IsFinite(options.DirectionalTrackingEnergyThresholdDb)
                || options.DirectionalTrackingEnergyThresholdDb is < 1 or > 20
                || Math.Abs(options.DirectionalTrackingEnergyThresholdDb * 2
                    - Math.Round(options.DirectionalTrackingEnergyThresholdDb * 2)) > 1e-8
                || !double.IsFinite(options.LevelExponent) || options.LevelExponent is < 0.25 or > 1
                || Math.Abs(options.LevelExponent * 20 - Math.Round(options.LevelExponent * 20)) > 1e-8
                || !double.IsFinite(options.MinimumMatchScore) || options.MinimumMatchScore is < 0.05 or > 0.22
                || Math.Abs(options.MinimumMatchScore * 100 - Math.Round(options.MinimumMatchScore * 100)) > 1e-8
                || !double.IsFinite(options.ContinuousNarrowbandMinimumProminenceDb)
                || options.ContinuousNarrowbandMinimumProminenceDb is < 1 or > 12
                || Math.Abs(options.ContinuousNarrowbandMinimumProminenceDb * 2
                    - Math.Round(options.ContinuousNarrowbandMinimumProminenceDb * 2)) > 1e-8
                || !double.IsFinite(options.ContinuousNarrowbandMinimumPresencePercent)
                || options.ContinuousNarrowbandMinimumPresencePercent is < 50 or > 100
                || options.ContinuousNarrowbandMinimumPresencePercent % 5 != 0
                || !double.IsFinite(options.ContinuousNarrowbandReleaseSeconds)
                || options.ContinuousNarrowbandReleaseSeconds is < 0 or > 5
                || Math.Abs(options.ContinuousNarrowbandReleaseSeconds * 4
                    - Math.Round(options.ContinuousNarrowbandReleaseSeconds * 4)) > 1e-8
                || !Enum.IsDefined(options.StationaryEmissionAlgorithm)
                || !double.IsFinite(options.StationaryEmissionMaximumSpreadDb)
                || options.StationaryEmissionMaximumSpreadDb is < 0.5 or > 6
                || Math.Abs(options.StationaryEmissionMaximumSpreadDb * 2
                    - Math.Round(options.StationaryEmissionMaximumSpreadDb * 2)) > 1e-8
                || !double.IsFinite(options.StationaryEmissionMinimumDurationSeconds)
                || options.StationaryEmissionMinimumDurationSeconds is < 2 or > 5
                || Math.Abs(options.StationaryEmissionMinimumDurationSeconds * 2
                    - Math.Round(options.StationaryEmissionMinimumDurationSeconds * 2)) > 1e-8
                || !IsValidTemporalOptions(options.Temporal))
                throw new ArgumentOutOfRangeException(nameof(options));
            now = now.Kind == DateTimeKind.Local ? now.ToUniversalTime() :
                DateTime.SpecifyKind(now, DateTimeKind.Utc);
            var spectrumData = frame.SpectrumData;
            var usableFrame = frame.FrequencyTrusted && spectrumData is { Length: > 0 }
                && frame.FftSize != 0 && frame.SampleRateHz != 0
                && frame.CenterFrequencyHz != 0 && frame.CenterFrequencyHz <= Settings.MaxCenterHz
                && spectrumData.Length <= frame.FftSize;
            var configuration = usableFrame ? (frame.StreamId, frame.SampleRateHz,
                frame.FftSize, spectrumData!.Length) : default;
            var configurationChanged = usableFrame
                && ((frame.Flags & Settings.DiscontinuityFlags) != 0 || _configuration != configuration
                    || _mode != mode || (_lastTime.HasValue && now < _lastTime.Value));
            var sampleInterval = TimeSpan.FromSeconds(Math.Min(Settings.SampleInterval.TotalSeconds,
                options.HistorySeconds / 5));
            var willSample = usableFrame && (configurationChanged || !_lastSample.HasValue
                || now - _lastSample.Value >= sampleInterval);
            var diagnosticBefore = diagnostics && willSample ? CaptureState() : null;
            ConfigureOutput(options);
            if (!usableFrame)
            {
                return false;
            }

            if ((frame.Flags & Settings.DiscontinuityFlags) != 0 || _configuration != configuration ||
                _mode != mode || (_lastTime.HasValue && now < _lastTime.Value))
                Clear();
            _configuration = configuration;
            _mode = mode;
            _lastTime = now;
            var classificationOptions = ClassificationOptions(options);
            if (_lastClassificationOptions is not null
                && (ClassificationOptions(_lastClassificationOptions) != classificationOptions
                    || _lastSensitivity != sensitivity))
            {
                _needsReclassification = true;
                _pendingEdges.Clear();
                for (int i = 0; i < _detections.Count; i++)
                    _detections[i] = _detections[i] with { EdgeConfirmation = null };
            }
            _lastClassificationOptions = classificationOptions;
            _lastSensitivity = sensitivity;
            if (!options.ContinuousNarrowbandRejection || _narrowbandCenterHz != frame.CenterFrequencyHz)
            {
                _narrowbandMasks = Array.Empty<SsbNarrowbandMask>();
                _narrowbandCenterHz = options.ContinuousNarrowbandRejection ? frame.CenterFrequencyHz : 0;
                _narrowbandSinceUtc = options.ContinuousNarrowbandRejection ? now : null;
            }
            var directionalTracking = options.DirectionalTrackingEnabled && options.DirectionalTrackingStrength > 0;
            _detections.RemoveAll(d => now - d.LastActivityUtc > TimeSpan.FromSeconds(options.HoldSeconds)
                && (!directionalTracking || d.EdgeUntrustedSinceUtc is null));

            if (_lastSample.HasValue && now - _lastSample.Value < sampleInterval)
                return false;
            _lastSample = now;
            _history.Add(new Sample(now, (byte[])spectrumData!.Clone(), null, frame.CenterFrequencyHz,
                frame.SampleRateHz, frame.FftSize, spectrumData.Length));
            var historySeconds = options.ContinuousNarrowbandRejection
                ? Math.Max(options.HistorySeconds, NarrowbandSettings.WindowSeconds + Settings.SampleInterval.TotalSeconds)
                : options.HistorySeconds;
            if (options.StationaryEmissionRejection)
                historySeconds = Math.Max(historySeconds, 5 + Settings.SampleInterval.TotalSeconds);
            _history.RemoveAll(s => now - s.Time > TimeSpan.FromSeconds(historySeconds));
            if (options.ContinuousNarrowbandRejection)
                UpdateNarrowbandMasks(frame, now, options);
            else
            {
                _narrowbandMasks = Array.Empty<SsbNarrowbandMask>();
                _narrowbandCenterHz = 0;
                _narrowbandSinceUtc = null;
            }
            if (_history.Count < Settings.MinHistoryFrames)
                return false;
            if (_lastAnalysis.HasValue && now - _lastAnalysis.Value < Settings.SampleInterval)
                return false;
            var previousAnalysis = _lastAnalysis;
            _lastAnalysis = now;
            _recoveryEdges = Array.Empty<SsbDetection>();

            int count = frame.SpectrumData.Length;
            var aggregated = new double[count];
            var valid = new bool[count];
            var alignedHistory = RemapHistoryForFrame(frame);
            var classificationHistory = new List<Sample>(alignedHistory.Count);
            foreach (var sample in alignedHistory)
                if (now - sample.Time <= TimeSpan.FromSeconds(options.HistorySeconds))
                    classificationHistory.Add(sample);
            var temporal = new byte[classificationHistory.Count];
            var requiredEdgeDuration = TimeSpan.FromSeconds(Math.Min(0.75, options.HistorySeconds / 2));
            if (classificationHistory.All(sample => sample.Valid is null))
            {
                var firstTime = classificationHistory.Count == 0 ? now : classificationHistory[0].Time;
                var enoughCoverage = now - firstTime >= requiredEdgeDuration;
                for (int i = 0; i < count; i++)
                {
                    for (int j = 0; j < classificationHistory.Count; j++)
                        temporal[j] = classificationHistory[j].Data[i];
                    valid[i] = classificationHistory.Count >= Settings.MinHistoryFrames && enoughCoverage;
                    aggregated[i] = classificationHistory.Count == 0
                        ? double.NaN : Aggregate(temporal, classificationHistory.Count, options.Aggregation);
                }
            }
            else
            {
                for (int i = 0; i < count; i++)
                {
                    var samples = 0;
                    var firstTime = now;
                    for (int j = 0; j < classificationHistory.Count; j++)
                    {
                        var sample = classificationHistory[j];
                        if (sample.Valid is not null && !sample.Valid[i])
                            continue;
                        if (samples == 0)
                            firstTime = sample.Time;
                        temporal[samples++] = sample.Data[i];
                    }
                    valid[i] = samples >= Settings.MinHistoryFrames
                        && now - firstTime >= requiredEdgeDuration;
                    aggregated[i] = samples == 0 ? double.NaN : Aggregate(temporal, samples, options.Aggregation);
                }
            }

            double spacing = frame.BinSpacingHz;
            double firstCenter = frame.FirstBinCenterHz;
            if (now - _history[0].Time < requiredEdgeDuration)
            {
                _profile = null;
                return false;
            }
            var live = frame.SpectrumData;
            if (options.ContinuousNarrowbandRejection && _narrowbandMasks.Count != 0)
            {
                ApplyNarrowbandMask(aggregated, firstCenter, spacing, _narrowbandMasks);
                live = ApplyNarrowbandMask(frame, _narrowbandMasks).SpectrumData;
            }
            return ProcessEdgeShape(aggregated, valid, live, firstCenter, spacing, mode, sensitivity, now,
                previousAnalysis, options, diagnostics, diagnosticBefore, frame, alignedHistory);
        }
    }

    internal static bool IsValidTemporalOptions(SsbTemporalOptions options) =>
        HasValidTemporalOptionValues(options)
        && (options.Mode == SsbTemporalMode.Disabled || HasValidTemporalDependencies(options));

    internal static bool HasValidTemporalOptionValues(SsbTemporalOptions options) =>
        options is not null && Enum.IsDefined(options.Mode)
        && double.IsFinite(options.HistorySeconds) && options.HistorySeconds is >= 1 and <= 10
        && options.WindowMilliseconds is >= 250 and <= 1000
        && options.OverlapPercent is >= 0 and <= 90
        && options.SampleRateHz is >= 5 and <= 20
        && Enum.IsDefined(options.Aggregation)
        && double.IsFinite(options.FrequencyToleranceHz) && options.FrequencyToleranceHz is >= 100 and <= 500
        && options.MinimumIndependentConfirmations is >= 2 and <= 10
        && double.IsFinite(options.MinimumConfidence) && options.MinimumConfidence is >= 0.4 and <= 0.95
        && Enum.IsDefined(options.Resolution)
        && Enum.IsDefined(options.Combination)
        && options.MatchToleranceHz is >= 0 and <= 1000 && options.MatchToleranceHz % 50 == 0
        && Enum.IsDefined(options.CombinedCarrier);

    [ThreadStatic] private static SsbTemporalOptions? _lastTemporalValidationOptions;
    [ThreadStatic] private static bool _lastTemporalDependenciesValid;

    internal static bool HasValidTemporalDependencies(SsbTemporalOptions options)
    {
        if (options is null)
            return false;
        if (options == _lastTemporalValidationOptions)
            return _lastTemporalDependenciesValid;
        var valid = CalculateTemporalDependencies(options);
        _lastTemporalValidationOptions = options;
        _lastTemporalDependenciesValid = valid;
        return valid;
    }

    private static bool CalculateTemporalDependencies(SsbTemporalOptions options)
    {
        if (!HasValidTemporalOptionValues(options))
            return false;

        var windowTicks = TimeSpan.FromMilliseconds(options.WindowMilliseconds).Ticks;
        var sampleTicks = TimeSpan.FromSeconds(1d / options.SampleRateHz).Ticks;
        // A late sample can be followed by one near the next sampling deadline.
        if (sampleTicks * 3 >= windowTicks)
            return false;

        // Observations expire by window end, not window start; touching windows are independent.
        var stepTicks = TimeSpan.FromMilliseconds(options.WindowMilliseconds
            * (100 - options.OverlapPercent) / 100d).Ticks;
        var independentStepTicks = ((windowTicks + stepTicks - 1) / stepTicks) * stepTicks;
        var historyTicks = TimeSpan.FromSeconds(options.HistorySeconds).Ticks;
        var maximumConfirmations = 1 + historyTicks / independentStepTicks;
        if (windowTicks < sampleTicks * 4)
            maximumConfirmations = MaximumSampledTemporalConfirmations(
                windowTicks, stepTicks, sampleTicks, historyTicks);
        if (maximumConfirmations < options.MinimumIndependentConfirmations)
            return false;

        var repeatability = Math.Clamp(maximumConfirmations
            / (2d * options.MinimumIndependentConfirmations), 0, 1);
        var maximumConfidence = 0.40 * repeatability + 0.20 + 0.20 + 0.10 + 0.10;
        return options.MinimumConfidence <= maximumConfidence;
    }

    private static long MaximumSampledTemporalConfirmations(long window, long step, long interval, long history)
    {
        var windowCount = (int)(history / step) + 1;
        // For 3T < window < 4T, five samples require four deadlines in the window.
        // Their first deadline must fall in (start, start + window - 3T].
        var phaseWidth = window - 3 * interval;
        var phases = new HashSet<long> { 1 };
        for (var index = 0; index < windowCount; index++)
        {
            var phase = (index * step % interval + 1) % interval;
            if (phase > 0 && phase <= phaseWidth)
                phases.Add(phase);
        }

        var counts = new int[windowCount];
        var deadlines = new long[windowCount];
        var eligibleDeadlines = new long[windowCount];
        var eligibleMaximums = new int[windowCount];
        var touchingStep = window % step == 0 ? (int)(window / step) : 0;
        var maximum = 0;
        foreach (var phase in phases)
        {
            Array.Clear(counts, 0, counts.Length);
            var eligibleIndex = 0;
            var eligibleCount = 0;
            for (var index = 0; index < windowCount; index++)
            {
                var start = index * step;
                while (eligibleIndex < index && eligibleIndex * step + window <= start)
                {
                    if (counts[eligibleIndex] > 0)
                    {
                        eligibleDeadlines[eligibleCount] = deadlines[eligibleIndex];
                        eligibleMaximums[eligibleCount] = Math.Max(counts[eligibleIndex],
                            eligibleCount == 0 ? 0 : eligibleMaximums[eligibleCount - 1]);
                        eligibleCount++;
                    }
                    eligibleIndex++;
                }

                var offset = (phase - start % interval + interval) % interval;
                if (offset == 0 || offset > phaseWidth)
                    continue;

                var deadline = start + offset;
                deadlines[index] = deadline;
                var low = 0;
                var high = eligibleCount;
                while (low < high)
                {
                    var middle = low + (high - low) / 2;
                    if (eligibleDeadlines[middle] <= deadline - 5 * interval)
                        low = middle + 1;
                    else
                        high = middle;
                }
                var previous = low == 0 ? 0 : eligibleMaximums[low - 1];
                // Touching windows may use one and the same frame at their boundary.
                if (touchingStep > 0 && index >= touchingStep
                    && counts[index - touchingStep] > 0
                    && deadlines[index - touchingStep] + 4 * interval == deadline)
                    previous = Math.Max(previous, counts[index - touchingStep]);
                counts[index] = previous + 1;
                maximum = Math.Max(maximum, counts[index]);
            }
        }
        return maximum;
    }

    internal static SsbTemporalOptions EffectiveTemporalOptions(SsbTemporalOptions options) =>
        HasValidTemporalDependencies(options) ? options : options with { Mode = SsbTemporalMode.Disabled };

    internal static bool HasTemporalOccupiedBandwidth(double widthHz, double occupiedFraction) =>
        occupiedFraction >= Settings.EdgeMinOccupiedFraction
        && widthHz * occupiedFraction >= Settings.MinBandwidthHz;
    internal static bool HasTemporalOccupiedFraction(double occupiedFraction) =>
        occupiedFraction >= Settings.EdgeMinOccupiedFraction;

    internal sealed record TemporalWindowResult(IReadOnlyList<SsbCandidateDiagnostics> Candidates,
        int NonMaxima, IReadOnlyList<double> NonMaximumFrequencies);

    internal static TemporalWindowResult AnalyzeTemporalWindow(
        IReadOnlyList<SsbTemporalFrame> frames, SsbMode mode, int sensitivity, SsbDetectorOptions options,
        IReadOnlyList<SsbNarrowbandMask>? narrowbandMasks = null)
    {
        var isolated = new SsbSignalDetector();
        return isolated.AnalyzeTemporalWindowCore(frames, mode, sensitivity, options, narrowbandMasks);
    }

    internal TemporalWindowResult AnalyzeTemporalWindowCore(
        IReadOnlyList<SsbTemporalFrame> frames, SsbMode mode, int sensitivity, SsbDetectorOptions options,
        IReadOnlyList<SsbNarrowbandMask>? narrowbandMasks)
    {
        if (frames.Count < 5)
            return new TemporalWindowResult(Array.Empty<SsbCandidateDiagnostics>(), 0, Array.Empty<double>());
        lock (_gate)
        {
            _temporalTrackingFrame = null;
            Clear();
            var reducedFrames = frames.Select(item => item with
            {
                Frame = ReduceTemporalResolution(
                    options.ContinuousNarrowbandRejection && narrowbandMasks is { Count: > 0 }
                        ? ApplyNarrowbandMask(item.Frame, narrowbandMasks) : item.Frame,
                    options.Temporal.Resolution)
            }).ToArray();
            var latest = reducedFrames[^1];
            var frame = latest.Frame;
            var geometry = (frame.StreamId, frame.SampleRateHz, frame.FftSize, frame.SpectrumData.Length);
            foreach (var item in reducedFrames)
            {
                var sample = item.Frame;
                if (!sample.FrequencyTrusted || sample.SpectrumData.Length != geometry.Length
                    || sample.StreamId != geometry.StreamId || sample.SampleRateHz != geometry.SampleRateHz
                    || sample.FftSize != geometry.FftSize || (sample.Flags & Settings.DiscontinuityFlags) != 0)
                    return new TemporalWindowResult(Array.Empty<SsbCandidateDiagnostics>(), 0, Array.Empty<double>());
                _history.Add(new Sample(item.ReceivedUtc, sample.SpectrumData, null, sample.CenterFrequencyHz,
                    sample.SampleRateHz, sample.FftSize, sample.SpectrumData.Length));
            }
            _configuration = geometry;
            _mode = mode;
            var aligned = RemapHistoryForFrame(frame);
            var count = frame.SpectrumData.Length;
            var aggregated = ResizeWorkspace(ref _temporalAggregated, count);
            var valid = ResizeWorkspace(ref _temporalValid, count);
            Array.Clear(valid);
            if (_temporalSamples.Length < aligned.Count)
                _temporalSamples = new byte[aligned.Count];
            var sampleBytes = _temporalSamples;
            if (aligned.All(sample => sample.Valid is null))
            {
                for (int bin = 0; bin < count; bin++)
                {
                    for (int sample = 0; sample < aligned.Count; sample++)
                        sampleBytes[sample] = aligned[sample].Data[bin];
                    if (aligned.Count < 5)
                    {
                        aggregated[bin] = -160;
                        continue;
                    }
                    valid[bin] = true;
                    aggregated[bin] = Aggregate(sampleBytes, aligned.Count, options.Temporal.Aggregation);
                }
            }
            else
            {
                for (int bin = 0; bin < count; bin++)
                {
                    var actualSamples = 0;
                    for (int sample = 0; sample < aligned.Count; sample++)
                    {
                        var alignedSample = aligned[sample];
                        if (alignedSample.Valid is not null && !alignedSample.Valid[bin])
                            continue;
                        sampleBytes[actualSamples++] = alignedSample.Data[bin];
                    }
                    if (actualSamples < 5)
                    {
                        aggregated[bin] = -160;
                        continue;
                    }
                    valid[bin] = true;
                    aggregated[bin] = Aggregate(sampleBytes, actualSamples, options.Temporal.Aggregation);
                }
            }
            if (!valid.Any(value => value))
                return new TemporalWindowResult(Array.Empty<SsbCandidateDiagnostics>(), 0, Array.Empty<double>());
            var analysisOptions = options with
            {
                SuppressionEnabled = false,
                MinimumSeparationHz = 0,
                DirectionalTrackingEnabled = false,
                DirectionalTrackingStrength = 0,
                CarrierOffsetHz = 0,
                FrequencyRasterHz = Settings.RasterHz
            };
            ProcessEdgeShape(aggregated, valid, frame.SpectrumData, frame.FirstBinCenterHz,
                frame.BinSpacingHz, mode, sensitivity, latest.ReceivedUtc, null, analysisOptions, true,
                null, frame, aligned, captureSnapshot: false, compactDiagnostics: true);
            _temporalTrackingFrame = frame;
            var candidates = _profile?.Candidates.Select(candidate =>
            {
                if (candidate.Components.ContainsKey("BinSpacingHz"))
                    return candidate;
                var components = new Dictionary<string, double>(candidate.Components)
                {
                    ["BinSpacingHz"] = frame.BinSpacingHz
                };
                return candidate with { Components = components };
            }).ToArray() ?? Array.Empty<SsbCandidateDiagnostics>();
            return new TemporalWindowResult(candidates, _profile?.TemporalNonMaxima ?? 0,
                _profile?.TemporalNonMaximumFrequencies ?? Array.Empty<double>());
        }
    }

    internal (SsbDetection Track, SsbCandidateDiagnostics Diagnostics) StabilizeTemporal(
        SsbDetection previous, SsbDetection proposed, SsbCandidateDiagnostics diagnostics,
        DateTime? previousAnalysis, DateTime now, SsbDetectorOptions options)
    {
        if (_temporalTrackingFrame is not { } frame || _edgeCandidates.Count == 0)
            return (previous, diagnostics with { TrackBefore = previous, TrackAfter = previous, Reason = "NoData" });

        var closest = _edgeCandidates.MinBy(candidate => Math.Abs(candidate.EdgeFrequency - proposed.EstimatedFrequencyHz));
        if (Math.Abs(closest.EdgeFrequency - proposed.EstimatedFrequencyHz) > Settings.RasterHz)
            return (previous, diagnostics with { TrackBefore = previous, TrackAfter = previous, Reason = "NoData" });
        var candidate = closest with
        {
            EdgeFrequency = proposed.EstimatedFrequencyHz,
            BandStart = proposed.BandStartFrequencyHz,
            BandEnd = proposed.BandEndFrequencyHz,
            Diagnostics = diagnostics
        };
        var firstCenter = frame.FirstBinCenterHz;
        var spacing = frame.BinSpacingHz;
        var fullExtent = Settings.LocalNoiseRadiusHz + options.MaximumBandwidthHz + options.SmoothingHz;
        var firstCarrier = Math.Ceiling((firstCenter + fullExtent) / Settings.RasterHz) * Settings.RasterHz;
        var lastCarrier = Math.Floor((firstCenter + (frame.SpectrumData.Length - 1) * spacing - fullExtent)
            / Settings.RasterHz) * Settings.RasterHz;
        var events = new List<SsbTrackDiagnostic>();
        ApplyDirectionalStabilization(true, options, previous, ref candidate,
            proposed.EstimatedFrequencyHz, previous.EstimatedFrequencyHz, previousAnalysis, now,
            _temporalSmoothing.Result, _temporalValid, _invalidPrefix, firstCenter, spacing,
            fullExtent, firstCarrier, lastCarrier, proposed.Mode == SsbMode.Usb ? 1 : -1,
            true, _edgeCandidates, events, out var confirmation, out var energy, out var accept, out var reason);
        var estimated = accept
            ? previous.EstimatedFrequencyHz * 0.85 + proposed.EstimatedFrequencyHz * 0.15
            : previous.EstimatedFrequencyHz;
        var track = proposed with
        {
            FrequencyHz = RoundAbsoluteFrequency(estimated + (proposed.Mode == SsbMode.Usb
                ? -options.CarrierOffsetHz : options.CarrierOffsetHz), options.FrequencyRasterHz),
            EstimatedFrequencyHz = estimated,
            EdgeFrequencyHz = estimated,
            FirstDetectedUtc = previous.FirstDetectedUtc,
            EdgeConfirmation = confirmation,
            DirectionalEnergy = energy
        };
        return (track, candidate.Diagnostics! with
        {
            TrackBefore = previous, TrackAfter = track, Confirmation = confirmation,
            Reason = accept ? "SameTransmission" : reason
        });
    }

    internal static FtxSpectrumFrame ReduceTemporalResolution(FtxSpectrumFrame frame,
        SsbTemporalResolution resolution = SsbTemporalResolution.Hz100)
    {
        var source = frame.SpectrumData;
        var oldSpacing = frame.BinSpacingHz;
        var targetSpacing = resolution switch
        {
            SsbTemporalResolution.Native => 0,
            SsbTemporalResolution.Hz50 => 50,
            SsbTemporalResolution.Hz100 => 100,
            _ => throw new ArgumentOutOfRangeException(nameof(resolution))
        };
        if (targetSpacing == 0 || source.Length < 2 || oldSpacing >= targetSpacing)
            return frame;

        var span = oldSpacing * source.Length;
        var targetBins = Math.Min(source.Length, (int)Math.Ceiling(span / targetSpacing));
        if (targetBins >= source.Length || targetBins < 2 || targetBins > ushort.MaxValue)
            return frame;
        var targetRate = (uint)Math.Max(targetBins, Math.Round(span));
        var spacing = targetRate / (double)targetBins;
        var sourceFirst = frame.FirstBinCenterHz;
        var targetFirst = frame.CenterFrequencyHz - (targetBins / 2) * spacing;
        var reduced = new byte[targetBins];
        for (int i = 0; i < targetBins; i++)
        {
            var low = targetFirst + i * spacing - spacing / 2;
            var high = low + spacing;
            var first = Math.Max(0, (int)Math.Floor((low - (sourceFirst - oldSpacing / 2)) / oldSpacing));
            var last = Math.Min(source.Length - 1,
                (int)Math.Ceiling((high - (sourceFirst - oldSpacing / 2)) / oldSpacing) - 1);
            var power = 0d;
            var covered = 0d;
            for (int sourceBin = first; sourceBin <= last; sourceBin++)
            {
                var sourceLow = sourceFirst + sourceBin * oldSpacing - oldSpacing / 2;
                var overlap = Math.Max(0, Math.Min(high, sourceLow + oldSpacing) - Math.Max(low, sourceLow));
                if (overlap <= 0)
                    continue;
                power += LinearPowers[source[sourceBin]] * overlap;
                covered += overlap;
            }
            if (covered <= 0)
                return frame;
            var db = 10 * Math.Log10(power / covered);
            reduced[i] = (byte)Math.Clamp(Math.Round((db + 160) * 255 / 128), 0, 255);
        }

        return frame with { SampleRateHz = targetRate, FftSize = (ushort)targetBins, SpectrumData = reduced };
    }

    private readonly record struct EdgeMetrics(
        double Width, double Early, double MiddleStart, double MiddleEnd, double Middle, double Late,
        double Tail, double MainMean, double OppositeMean, double PreEdgeMean, double MirrorRise,
        double LevelScore, double EdgeScore, double TrendScore, double ReturnScore, double OccupiedScore,
        double LeakageScore, double OnsetScore, double BaselineShape, double EffectiveLevelScore,
        double OppositeLeakRatio, double PreEdgeLeakRatio, double TailLeakRatio, double WidthFit);

    private bool ProcessEdgeShape(double[] aggregated, bool[] valid, byte[] live, double firstCenter, double spacing,
            SsbMode mode, int sensitivity, DateTime now, DateTime? previousAnalysis,
            SsbDetectorOptions options, bool diagnostics, DiagnosticState? diagnosticBefore,
            FtxSpectrumFrame frame, List<Sample> alignedHistory, bool captureSnapshot = true,
            bool compactDiagnostics = false)
        {
            var availableMin = firstCenter - spacing / 2d;
            var availableMax = firstCenter + (aggregated.Length - 0.5) * spacing;
            _detections.RemoveAll(d => d.EstimatedFrequencyHz < availableMin || d.EstimatedFrequencyHz > availableMax);
            _pendingEdges.RemoveAll(p => p.Candidate.Frequency < availableMin || p.Candidate.Frequency > availableMax);
            const int radiusHz = Settings.LocalNoiseRadiusHz;
            var smoothed = SmoothSpectrum(aggregated, spacing, options.SmoothingHz,
                compactDiagnostics ? _temporalSmoothing : null);
            var liveDb = compactDiagnostics ? ResizeWorkspace(ref _temporalLive, live.Length) : new double[live.Length];
            for (var index = 0; index < live.Length; index++)
                liveDb[index] = ToDb(live[index]);
            var liveSmoothed = SmoothSpectrum(liveDb, spacing, options.SmoothingHz,
                compactDiagnostics ? _temporalLiveSmoothing : null);
            var invalidPrefix = ResizeWorkspace(ref _invalidPrefix, valid.Length + 1);
            invalidPrefix[0] = 0;
            for (int i = 0; i < valid.Length; i++)
                invalidPrefix[i + 1] = invalidPrefix[i] + (valid[i] ? 0 : 1);
            if (_noiseBuffer.Length < aggregated.Length)
                _noiseBuffer = new double[aggregated.Length];
            var serialNoiseBuffer = _noiseBuffer;
            var candidates = _edgeCandidates;
            candidates.Clear();
            var direction = mode == SsbMode.Usb ? 1d : -1d;
            var directionalTracking = options.DirectionalTrackingEnabled && options.DirectionalTrackingStrength > 0;
            var fullExtent = radiusHz + options.MaximumBandwidthHz + options.SmoothingHz;
            var firstCarrier = Math.Ceiling((firstCenter + fullExtent) / Settings.RasterHz) * Settings.RasterHz;
            var lastCarrier = Math.Floor((firstCenter + (aggregated.Length - 1) * spacing - fullExtent)
                / Settings.RasterHz) * Settings.RasterHz;
            var minProminence = Math.Max(0.5, options.MinimumEdgeProminenceDb - sensitivity * 0.015);
            var minSnr = Math.Max(2, 5 - sensitivity * 0.03);
            var scoreThreshold = EffectiveMatchScoreThreshold(options, sensitivity, contextual: false);
            var widths = CandidateWidths(options.MinimumBandwidthHz, options.MaximumBandwidthHz).ToArray();
            var candidateCount = Math.Max(0, (int)((lastCarrier - firstCarrier) / Settings.RasterHz) + 1);
            candidates.EnsureCapacity(candidateCount);

            if (candidateCount >= 2048 && Environment.ProcessorCount > 1)
            {
                if (_carrierCandidates.Length < candidateCount)
                    _carrierCandidates = new EdgeCandidate?[candidateCount];
                var callerThread = Environment.CurrentManagedThreadId;
                long workerAllocations = 0;
                var partitions = System.Collections.Concurrent.Partitioner.Create(0, candidateCount,
                    Math.Max(256, (candidateCount + 7) / 8));
                System.Threading.Tasks.Parallel.ForEach(partitions,
                    new System.Threading.Tasks.ParallelOptions { MaxDegreeOfParallelism = Math.Min(8, Environment.ProcessorCount) },
                    range =>
                    {
                        var allocated = GC.GetAllocatedBytesForCurrentThread();
                        var buffer = System.Buffers.ArrayPool<double>.Shared.Rent(
                            Math.Min(aggregated.Length, (int)Math.Ceiling(2 * radiusHz / spacing) + 2));
                        try
                        {
                            for (var index = range.Item1; index < range.Item2; index++)
                                _carrierCandidates[index] = EvaluateCarrier(
                                    (long)firstCarrier + (long)index * Settings.RasterHz, buffer);
                        }
                        finally
                        {
                            System.Buffers.ArrayPool<double>.Shared.Return(buffer);
                            if (Environment.CurrentManagedThreadId != callerThread)
                                System.Threading.Interlocked.Add(ref workerAllocations,
                                    GC.GetAllocatedBytesForCurrentThread() - allocated);
                        }
                    });
                ParallelAllocatedBytes += workerAllocations;
                for (var index = 0; index < candidateCount; index++)
                    if (_carrierCandidates[index] is { } candidate)
                        candidates.Add(candidate);
                Array.Clear(_carrierCandidates, 0, candidateCount);
            }
            else
                for (var index = 0; index < candidateCount; index++)
                    if (EvaluateCarrier((long)firstCarrier + (long)index * Settings.RasterHz, serialNoiseBuffer) is { } candidate)
                        candidates.Add(candidate);

            EdgeCandidate? EvaluateCarrier(long carrier, double[] noiseBuffer)
            {
                var edge = (double)carrier;
                var validLo = Math.Max(0, (int)Math.Floor((edge - fullExtent - firstCenter) / spacing));
                var validHi = Math.Min(valid.Length - 1, (int)Math.Ceiling((edge + fullExtent - firstCenter) / spacing));
                if (invalidPrefix[validHi + 1] != invalidPrefix[validLo])
                    return null;
                int lo = Math.Max(0, (int)Math.Ceiling((carrier - radiusHz - firstCenter) / spacing));
                int hi = Math.Min(aggregated.Length - 1, (int)Math.Floor((carrier + radiusHz - firstCenter) / spacing));
                var length = hi - lo + 1;
                if (length <= 0)
                    return null;
                Array.Copy(aggregated, lo, noiseBuffer, 0, length);
                var noise = SelectNoisePercentile(noiseBuffer.AsSpan(0, length));
                var edgeContrast = MeanOriented(smoothed, firstCenter, spacing, edge, direction, 80, 480)
                    - MeanOriented(smoothed, firstCenter, spacing, edge, direction, -420, -80);
                var gradient = 0d;
                for (var scale = 100d; scale <= 400; scale *= 2)
                {
                    var gradientAtScale = MeanOriented(smoothed, firstCenter, spacing, edge, direction, 0, scale)
                        - MeanOriented(smoothed, firstCenter, spacing, edge, direction, -scale, 0);
                    gradient = Math.Max(gradient, gradientAtScale);
                }

                var best = default(EdgeCandidate);
                var bestMetrics = default(EdgeMetrics);
                var bestWidthScore = double.NegativeInfinity;
                var bestEligible = false;
                var oppositeMeanValue = MeanOriented(smoothed, firstCenter, spacing, carrier, -direction, 300, 3000);
                var preEdgeMeanValue = MeanOriented(smoothed, firstCenter, spacing, edge, direction, -420, -80);
                var mirrorRiseValue = MeanOriented(smoothed, firstCenter, spacing, edge, -direction, 80, 480)
                    - MeanOriented(smoothed, firstCenter, spacing, edge, -direction, -420, -80);
                var earlyValue = MeanOriented(smoothed, firstCenter, spacing, edge, direction, 0,
                    Math.Min(700, options.MinimumBandwidthHz));
                foreach (var width in widths)
                {
                    var start = edge;
                    var end = edge + direction * width;
                    var low = Math.Min(start, end);
                    var high = Math.Max(start, end);
                    var early = options.MinimumBandwidthHz >= 700 ? earlyValue
                        : MeanOriented(smoothed, firstCenter, spacing, edge, direction, 0, Math.Min(700, width));
                    var middleStart = Math.Min(700, width * 0.25);
                    var middleEnd = Math.Min(1700, width * 0.65);
                    var middle = MeanOriented(smoothed, firstCenter, spacing, edge, direction, middleStart, middleEnd);
                    var lateStart = Math.Min(1700, width * 0.65);
                    var late = MeanOriented(smoothed, firstCenter, spacing, edge, direction, lateStart, width);
                    var tail = MeanOriented(smoothed, firstCenter, spacing, edge, direction, width, width + 600);
                    var mainMean = MeanOriented(smoothed, firstCenter, spacing, edge, direction, 0, width);
                    var oppositeMean = oppositeMeanValue;
                    var preEdgeMean = preEdgeMeanValue;
                    var signalSnr = Math.Max(0, mainMean - noise);
                    var mirrorRise = mirrorRiseValue;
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
                    var leakRatio = Math.Max(oppositeLeakRatio, tailLeakRatio);
                    var leakagePenalty = LeakagePenalty(leakRatio, options.LeakageTolerancePercent);
                    var onsetPenalty = Math.Clamp(1.15 - preEdgeLeakRatio, 0.2, 1);
                    var onsetScore = onsetPenalty;
                    var occupiedScore = Math.Clamp(occupied / 0.45, 0, 1);
                    var leakageScore = (leakagePenalty + onsetScore) / 2;
                    var asymmetryEnabled = options.RequiredAsymmetryDb > 0;
                    var scoreComponents = CalculateMatchScore(levelScore, edgeScore, trendScore, returnScore,
                        asymmetryScore, occupiedScore, leakageScore, onsetScore, asymmetryEnabled, options);
                    var baselineShape = scoreComponents.BaselineMatchScore;
                    var effectiveLevelScore = scoreComponents.EffectiveLevelScore;
                    var shapeConfidence = scoreComponents.ShapeConfidence;
                    var shape = scoreComponents.MatchScore;
                    var passesShape = edgeContrast >= minProminence && gradient >= minProminence * 0.65
                        && signalSnr >= minSnr && MeetsAsymmetry(asymmetry, asymmetryScore,
                            options.RequiredAsymmetryDb, requiredAsymmetryScore, sensitivity)
                        && occupied >= Settings.EdgeMinOccupiedFraction
                        && width * occupied >= Settings.MinBandwidthHz
                        && shape >= scoreThreshold;
                    var passesTrend = trend >= -0.5 - sensitivity * 0.005;
                    var passesLeakage = leakagePenalty >= 0.5 - sensitivity * 0.001;
                    var eligible = passesShape && passesTrend && passesLeakage;
                    var widthFit = shape + Math.Min(0.08, width / 100_000d);
                    if ((eligible && !bestEligible) || (eligible == bestEligible && widthFit > bestWidthScore))
                    {
                        bestWidthScore = widthFit;
                        bestEligible = eligible;
                        best = new EdgeCandidate((long)Math.Round(carrier / (double)Settings.RasterHz) * Settings.RasterHz,
                            edge, low, high, shape, signalSnr, width * occupied, noise, scoreThreshold,
                            edgeContrast, gradient, ToDisplayLevel(SpectrumAt(smoothed, firstCenter, spacing, edge)),
                            asymmetry, occupied, trend, eligible)
                        {
                            Recoverable = passesShape && shape >= 0.25 && passesTrend != passesLeakage
                                && trend >= -1.5 && leakagePenalty >= 0.25,
                            ShapeConfidence = shapeConfidence,
                            LeakagePenalty = leakagePenalty,
                            AsymmetryScore = asymmetryScore
                        };
                        if (diagnostics && !compactDiagnostics)
                            bestMetrics = new EdgeMetrics(width, early, middleStart, middleEnd, middle, late,
                                tail, mainMean, oppositeMean, preEdgeMean, mirrorRise, levelScore, edgeScore,
                                trendScore, returnScore, occupiedScore, leakageScore, onsetScore, baselineShape,
                                effectiveLevelScore, oppositeLeakRatio, preEdgeLeakRatio, tailLeakRatio, widthFit);
                    }
                }
                if (diagnostics && !compactDiagnostics && bestWidthScore > double.NegativeInfinity)
                {
                    var (width, early, middleStart, middleEnd, middle, late, tail, mainMean,
                        oppositeMean, preEdgeMean, mirrorRise, levelScore, edgeScore, trendScore,
                        returnScore, occupiedScore, leakageScore, onsetScore, baselineShape,
                        effectiveLevelScore, oppositeLeakRatio, preEdgeLeakRatio, tailLeakRatio,
                        widthFit) = bestMetrics;
                    var signalSnr = best.Snr;
                    var asymmetryScore = best.AsymmetryScore;
                    var asymmetry = best.Asymmetry;
                    var requiredAsymmetryScore = options.RequiredAsymmetryDb == 0
                        ? 0 : options.RequiredAsymmetryDb / (options.RequiredAsymmetryDb + 3)
                            * (1 - sensitivity * 0.002);
                    var asymmetryEnabled = options.RequiredAsymmetryDb > 0;
                    var trend = best.Trend;
                    var occupied = best.Occupied;
                    var leakagePenalty = best.LeakagePenalty;
                    var shape = best.Shape;
                    var shapeConfidence = best.ShapeConfidence;
                    var eligible = bestEligible;
                    var lateStart = Math.Min(1700, width * 0.65);
                    var checks = new[]
                    {
                        new SsbDiagnosticMeasurement("EdgeContrastDb", edgeContrast, ">=", minProminence, edgeContrast >= minProminence),
                        new SsbDiagnosticMeasurement("GradientDb", gradient, ">=", minProminence * 0.65, gradient >= minProminence * 0.65),
                        new SsbDiagnosticMeasurement("SignalToNoiseDb", signalSnr, ">=", minSnr, signalSnr >= minSnr),
                        new SsbDiagnosticMeasurement("AsymmetryScore", asymmetryScore, asymmetryEnabled ? ">=" : "disabled", requiredAsymmetryScore,
                            !asymmetryEnabled || asymmetryScore >= requiredAsymmetryScore),
                        new SsbDiagnosticMeasurement("AsymmetryDb", asymmetry, asymmetryEnabled ? ">=" : "disabled", options.RequiredAsymmetryDb * (1 - sensitivity * 0.003),
                            !asymmetryEnabled || asymmetry >= options.RequiredAsymmetryDb * (1 - sensitivity * 0.003)),
                        new SsbDiagnosticMeasurement("TrendDb", trend, ">=", -0.5 - sensitivity * 0.005, trend >= -0.5 - sensitivity * 0.005),
                        new SsbDiagnosticMeasurement("OccupiedFraction", occupied, ">=", Settings.EdgeMinOccupiedFraction, occupied >= Settings.EdgeMinOccupiedFraction),
                        new SsbDiagnosticMeasurement("OccupiedBandwidthHz", width * occupied, ">=", Settings.MinBandwidthHz, width * occupied >= Settings.MinBandwidthHz),
                        new SsbDiagnosticMeasurement("LeakagePenalty", leakagePenalty, ">=", 0.5 - sensitivity * 0.001, leakagePenalty >= 0.5 - sensitivity * 0.001),
                        new SsbDiagnosticMeasurement("MatchScore", shape, ">=", scoreThreshold, shape >= scoreThreshold)
                    };
                    var components = new SsbDiagnosticValues(EdgeComponentSchema,
                    [
                        levelScore, edgeScore, trendScore, returnScore, asymmetryScore,
                        occupiedScore, leakageScore, leakagePenalty, onsetScore,
                        effectiveLevelScore, options.LevelExponent, shapeConfidence, baselineShape,
                        shape, scoreThreshold, shape - baselineShape,
                        oppositeLeakRatio, preEdgeLeakRatio, tailLeakRatio, noise,
                        early, middle, late, tail, mainMean, oppositeMean, preEdgeMean,
                        mirrorRise, width, widthFit, signalSnr, occupied, asymmetry, edgeContrast
                    ]);
                    var regions = new List<SsbAnalysisRegion>(18);
                    void Region(string role, double from, double to, double orientation = 0)
                    {
                        var sign = orientation == 0 ? direction : orientation;
                        var a = edge + sign * from;
                        var b = edge + sign * to;
                        regions.Add(new SsbAnalysisRegion(role, Math.Min(a, b), Math.Max(a, b)));
                    }
                    Region("Main", 0, width);
                    Region("Early", 0, Math.Min(700, width));
                    Region("Middle", middleStart, middleEnd);
                    Region("Late", lateStart, width);
                    Region("TailPenalty", width, width + 600);
                    Region("OppositePenalty", 300, 3000, -direction);
                    Region("PreEdgePenalty", -420, -80);
                    Region("EdgeInside", 80, 480);
                    Region("EdgeOutside", -420, -80);
                    Region("MirrorInside", 80, 480, -direction);
                    Region("MirrorOutside", -420, -80, -direction);
                    for (var scale = 100d; scale <= 400; scale *= 2)
                    {
                        Region(scale == 100 ? "GradientInside100" : scale == 200 ? "GradientInside200" : "GradientInside400", 0, scale);
                        Region(scale == 100 ? "GradientOutside100" : scale == 200 ? "GradientOutside200" : "GradientOutside400", -scale, 0);
                    }
                    Region("LocalNoise", -radiusHz, radiusHz, 1);
                    best = best with { Diagnostics = new SsbCandidateDiagnostics(edge, mode, shape, components,
                        Array.AsReadOnly(checks), regions.AsReadOnly())
                    {
                        Status = eligible ? SsbCandidateStatus.NotLocalMaximum : SsbCandidateStatus.ClassificationRejected,
                        Reason = eligible ? "NotLocalMaximum" : string.Join(", ", checks.Where(c => !c.Passed).Select(c => c.Name))
                    }};
                }
                return best with { Eligible = bestEligible };
            }

            var trackingDiagnostics = new List<SsbTrackDiagnostic>();
            for (int i = 0; i < _detections.Count; i++)
            {
                var detection = _detections[i];
                var edge = detection.EstimatedFrequencyHz;
                var oldCandidate = candidates.Count == 0
                    ? (EdgeCandidate?)null
                    : candidates.MinBy(c => Math.Abs(c.EdgeFrequency - edge));
                var evaluationAvailable = IsEdgeEvaluationAvailable(edge, valid, invalidPrefix,
                    firstCenter, spacing, fullExtent, firstCarrier, lastCarrier)
                    && oldCandidate.HasValue
                    && Math.Abs(oldCandidate.Value.EdgeFrequency - edge) <= Settings.RasterHz;
                if (!directionalTracking)
                {
                    if (HasLiveActivity(liveSmoothed, firstCenter, spacing, edge, direction,
                        detection.BandStartFrequencyHz, detection.BandEndFrequencyHz, minSnr))
                        _detections[i] = detection with { LastActivityUtc = now };
                    continue;
                }

                if (!evaluationAvailable)
                {
                    _detections[i] = detection with { EdgeUntrustedSinceUtc = null };
                    trackingDiagnostics.Add(new SsbTrackDiagnostic(edge, SsbTrackingReason.NoData));
                    continue;
                }
                if (oldCandidate!.Value.Eligible)
                {
                    var activity = HasLiveActivity(liveSmoothed, firstCenter, spacing, edge, direction,
                        detection.BandStartFrequencyHz, detection.BandEndFrequencyHz, minSnr);
                    _detections[i] = detection with
                    {
                        LastActivityUtc = activity ? now : detection.LastActivityUtc,
                        EdgeUntrustedSinceUtc = null
                    };
                }
                else
                {
                    _detections[i] = detection with { EdgeUntrustedSinceUtc = detection.EdgeUntrustedSinceUtc ?? now };
                    trackingDiagnostics.Add(new SsbTrackDiagnostic(edge, SsbTrackingReason.EdgeNotCredible));
                }
            }

            var maxima = new List<int>();
            for (int i = 0; i < candidates.Count; i++)
                if (candidates[i].Contrast >= minProminence * 0.5
                    && candidates[i].Gradient >= minProminence * 0.35
                    && (i == 0 || candidates[i].Shape > candidates[i - 1].Shape)
                    && (i == candidates.Count - 1 || candidates[i].Shape >= candidates[i + 1].Shape))
                    maxima.Add(i);
            maxima.Sort((a, b) => candidates[b].Shape.CompareTo(candidates[a].Shape));
            // Keep only local maxima and do not require the diagnostic overlay.
            var recovery = !compactDiagnostics && options.Temporal.Mode == SsbTemporalMode.AdditionalDetections
                && options.Temporal.Combination == SsbDetectionCombination.And ? new List<SsbDetection>() : null;
            void KeepRecoveryEdge(EdgeCandidate edge)
            {
                if (recovery is null || edge.Shape < 0.25 || edge.Contextual)
                    return;
                recovery.Add(new SsbDetection(OutputFrequency(edge.EdgeFrequency, mode), mode,
                    edge.Shape, edge.Snr, edge.Bandwidth, now, now)
                {
                    EstimatedFrequencyHz = edge.EdgeFrequency,
                    EdgeFrequencyHz = edge.EdgeFrequency,
                    BandStartFrequencyHz = edge.BandStart,
                    BandEndFrequencyHz = edge.BandEnd,
                    LastActivityUtc = now
                });
            }
            if (recovery is not null)
                foreach (var index in maxima)
                    if (candidates[index].Recoverable)
                        KeepRecoveryEdge(candidates[index]);
            var temporalNonMaxima = compactDiagnostics ? candidates.Count - maxima.Count : 0;
            var maximumIndices = compactDiagnostics ? new HashSet<int>(maxima) : null;
            var temporalNonMaximumFrequencies = compactDiagnostics
                ? candidates.Where((candidate, index) => !maximumIndices!.Contains(index))
                    .Select(candidate => candidate.EdgeFrequency).ToArray()
                : Array.Empty<double>();
            var temporalContextual = compactDiagnostics ? new List<SsbCandidateDiagnostics>() : null;
            if (diagnostics)
                foreach (var index in maxima)
                {
                    var candidate = candidates[index];
                    var candidateDiagnostics = candidate.Diagnostics;
                    if (compactDiagnostics)
                    {
                        var components = new SsbDiagnosticValues(TemporalComponentSchema,
                        [
                            candidate.Snr, candidate.BandEnd - candidate.BandStart,
                            candidate.Occupied, candidate.Contrast, candidate.ShapeConfidence,
                            candidate.LeakagePenalty, candidate.AsymmetryScore, candidate.Asymmetry, spacing
                        ]);
                        candidateDiagnostics = new SsbCandidateDiagnostics(candidate.EdgeFrequency,
                            mode, candidate.Shape, components, Array.Empty<SsbDiagnosticMeasurement>(),
                            Array.Empty<SsbAnalysisRegion>())
                        {
                            Status = candidate.Eligible ? SsbCandidateStatus.StabilizationBlocked
                                : SsbCandidateStatus.ClassificationRejected,
                            Reason = candidate.Eligible ? "AwaitingTrackUpdate" : "ClassificationRejected"
                        };
                    }
                    candidates[index] = candidate with { Diagnostics = candidateDiagnostics! with
                    {
                        BeforeSelection = true,
                        Status = candidate.Eligible ? SsbCandidateStatus.StabilizationBlocked : SsbCandidateStatus.ClassificationRejected,
                        Reason = candidate.Eligible ? "AwaitingTrackUpdate" : candidateDiagnostics!.Reason
                    }};
                }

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
                    var conflict = sameMainRegion || (edgeDistance <= Math.Max(600, options.SmoothingHz * 3)
                        && overlapRatio >= 0.55);
                    if (diagnostics && conflict)
                    {
                        var conflictMetrics = new Dictionary<string, double>
                        {
                            ["EdgeDistanceHz"] = edgeDistance, ["OverlapRatio"] = overlapRatio,
                            ["SmallerBandHz"] = smallerBand, ["StrongerScore"] = stronger.Shape,
                            ["MaximumEdgeDistanceHz"] = sameMainRegion ? smallerBand * 0.65 : Math.Max(600, options.SmoothingHz * 3),
                            ["MinimumOverlapRatio"] = sameMainRegion ? 0.65 : 0.55
                        };
                        if (sameMainRegion)
                            conflictMetrics["MaximumWeakerScore"] = stronger.Shape * 0.7;
                        candidates[index] = candidate with { Diagnostics = candidate.Diagnostics! with
                        {
                            Status = SsbCandidateStatus.NmsRejected,
                            Reason = sameMainRegion ? "SameMainRegion" : "NearbyOverlappingEdge",
                            ConflictHz = stronger.EdgeFrequency,
                            ConflictMetrics = conflictMetrics
                        }};
                    }
                    return conflict;
                });
                if (!duplicate)
                    selected.Add(index);
            }

            if (options.AdjacentEmissionDetectionEnabled)
            {
                var contextual = BuildContextualCandidates(smoothed, firstCenter, spacing, valid,
                    mode, sensitivity, options, now, candidates, selected, diagnostics, temporalContextual);
                foreach (var candidate in contextual)
                {
                    if (!candidate.Eligible)
                        continue;
                    var contextConflict = selected.Any(index =>
                    {
                        var stronger = candidates[index];
                        var edgeDistance = Math.Abs(candidate.EdgeFrequency - stronger.EdgeFrequency);
                        var overlap = IntervalOverlap(candidate.BandStart, candidate.BandEnd,
                            stronger.BandStart, stronger.BandEnd);
                        var smallerBand = Math.Min(
                            candidate.BandEnd - candidate.BandStart,
                            stronger.BandEnd - stronger.BandStart);
                        var overlapRatio = overlap / Math.Max(1, smallerBand);
                        return edgeDistance <= Math.Max(600, options.SmoothingHz * 3)
                            || (overlapRatio >= 0.65 && candidate.Shape < stronger.Shape * 0.7);
                    });
                    if (contextConflict)
                        continue;
                    candidates.Add(candidate);
                    selected.Add(candidates.Count - 1);
                }
            }

            if (options.StationaryEmissionRejection)
            {
                selected.RemoveAll(index =>
                {
                    var candidate = candidates[index];
                    if (!IsStationaryEmission(alignedHistory, now, firstCenter, spacing,
                        candidate.BandStart, candidate.BandEnd, options))
                        return false;
                    if (diagnostics)
                        candidates[index] = candidate with { Diagnostics = candidate.Diagnostics! with
                        {
                            Status = SsbCandidateStatus.ClassificationRejected, Reason = "StationaryEmission"
                        }};
                    return true;
                });
                _detections.RemoveAll(detection => IsStationaryEmission(alignedHistory, now, firstCenter,
                    spacing, detection.BandStartFrequencyHz, detection.BandEndFrequencyHz, options));
            }

            var suppressed = new HashSet<int>();
            if (options.SuppressionEnabled)
            {
                var separation = MinimumSeparation(options);
                var ranked = selected.Select(index => (
                    Index: index, Edge: candidates[index].EdgeFrequency,
                    Score: candidates[index].Contextual ? candidates[index].Shape * 0.75 : candidates[index].Shape,
                    Tracked: _detections.Any(d => Math.Abs(d.EstimatedFrequencyHz - candidates[index].EdgeFrequency)
                        <= Math.Max(600, options.SmoothingHz * 3))));
                var kept = SelectBySeparation(ranked, separation);
                suppressed.UnionWith(selected.Except(kept));
                selected = kept;
                if (diagnostics)
                    foreach (var index in suppressed)
                    {
                        var candidate = candidates[index];
                        candidates[index] = candidate with { Diagnostics = candidate.Diagnostics! with
                        {
                            Status = SsbCandidateStatus.NmsRejected, Reason = "MinimumSeparation",
                            ConflictMetrics = new Dictionary<string, double> { ["MinimumSeparationHz"] = separation },
                            ConflictHz = candidates[kept.First(k =>
                                Math.Abs(candidates[k].EdgeFrequency - candidate.EdgeFrequency) < separation)].EdgeFrequency
                        }};
                    }
            }

            if (directionalTracking)
            {
                var relocationCandidates = new HashSet<int>();
                foreach (var index in selected)
                {
                    var candidate = candidates[index];
                    for (int i = 0; i < _detections.Count; i++)
                    {
                        var detection = _detections[i];
                        if (detection.EdgeUntrustedSinceUtc is { } untrustedSince
                            && now - untrustedSince >= Settings.EdgeRecoveryDelay
                            && IsRelocationCandidate(candidate, detection, options))
                            relocationCandidates.Add(i);
                    }
                }
                for (int i = _detections.Count - 1; i >= 0; i--)
                {
                    var detection = _detections[i];
                    if (detection.EdgeUntrustedSinceUtc is { } untrustedSince
                        && now - untrustedSince >= Settings.EdgeRecoveryDelay
                        && !relocationCandidates.Contains(i)
                        && now - detection.LastActivityUtc > TimeSpan.FromSeconds(options.HoldSeconds))
                    {
                        trackingDiagnostics.Add(new SsbTrackDiagnostic(
                            detection.EstimatedFrequencyHz, SsbTrackingReason.EdgeNotCredible));
                        _detections.RemoveAt(i);
                    }
                }
            }

            if (diagnostics && !compactDiagnostics)
            {
                var accepted = new HashSet<int>(selected);
                var points = new SsbDiagnosticPoint[candidates.Count];
                var edges = new List<SsbDiagnosticEdge>();
                for (int i = 0; i < candidates.Count; i++)
                {
                    var candidate = candidates[i];
                    var local = candidates[i].Diagnostics?.BeforeSelection == true;
                    var isAccepted = accepted.Contains(i);
                    var value = options.DiagnosticView switch
                    {
                        SsbDiagnosticView.Spectrum => candidate.Spectrum,
                        SsbDiagnosticView.Gradient => Math.Clamp(candidate.Gradient / 16, 0, 1),
                        _ => candidate.Shape
                    };
                    points[i] = new SsbDiagnosticPoint((long)Math.Round(candidate.EdgeFrequency),
                        candidate.Shape, candidate.Threshold, local, isAccepted, candidate.Eligible, value,
                        suppressed.Contains(i), candidate.Contextual);
                    if (local)
                        edges.Add(new SsbDiagnosticEdge(candidate.EdgeFrequency, candidate.BandStart,
                            candidate.BandEnd, candidate.Shape, candidate.Contrast, candidate.Gradient,
                            candidate.Snr, candidate.Asymmetry, candidate.Occupied, candidate.Trend,
                            candidate.Eligible, isAccepted, suppressed.Contains(i), candidate.Contextual));
                }
                _profile = new SsbDiagnosticProfile(Array.AsReadOnly(points), options.DiagnosticView,
                    Array.AsReadOnly(edges.ToArray()));
            }
            else if (diagnostics)
                _profile = new SsbDiagnosticProfile(Array.Empty<SsbDiagnosticPoint>(), options.DiagnosticView,
                    Array.Empty<SsbDiagnosticEdge>());
            else
                _profile = null;

            _pendingEdges.RemoveAll(p => now - p.LastDetectedUtc > TimeSpan.FromSeconds(1));
            var matchedTracks = new HashSet<int>();
            var matchedPending = new HashSet<int>();
            foreach (var index in selected)
            {
                var candidate = candidates[index];
                void Observe(SsbCandidateStatus status, string reason, SsbDetection? before = null,
                    SsbDetection? after = null, SsbEdgeConfirmation? confirmation = null)
                {
                    if (diagnostics)
                        candidates[index] = candidates[index] with { Diagnostics = candidate.Diagnostics! with
                        {
                            Status = status, Reason = reason, TrackBefore = before,
                            TrackAfter = after, Confirmation = confirmation
                        }};
                }
                var estimatedCarrier = candidate.EdgeFrequency;
                var carrier = OutputFrequency(estimatedCarrier, mode);
                var recoveryTrack = -1;
                if (directionalTracking)
                {
                    double recoveryDistance = double.PositiveInfinity;
                    for (int i = 0; i < _detections.Count; i++)
                    {
                        if (matchedTracks.Contains(i))
                            continue;
                        var previous = _detections[i];
                        if (previous.EdgeUntrustedSinceUtc is not { } untrustedSince
                            || now - untrustedSince < Settings.EdgeRecoveryDelay
                            || !IsRelocationCandidate(candidate, previous, options))
                            continue;
                        var distance = Math.Abs(candidate.EdgeFrequency - previous.EstimatedFrequencyHz);
                        if (distance < recoveryDistance)
                        {
                            recoveryTrack = i;
                            recoveryDistance = distance;
                        }
                    }
                }

                if (recoveryTrack >= 0)
                {
                    var previous = _detections[recoveryTrack];
                    var pending = previous.EdgeConfirmation;
                    var confirmation = pending is not null && pending.LastUtc == previousAnalysis
                        && Math.Abs(pending.FrequencyHz - estimatedCarrier) <= Settings.DirectionalConsistencyHz
                        ? pending with { LastUtc = now, Count = pending.Count + 1 }
                        : new SsbEdgeConfirmation(estimatedCarrier, now, now, 1);
                    if (confirmation.Count < Settings.RelocationConfirmations
                        || now - confirmation.FirstUtc < Settings.RelocationConfirmationDuration)
                    {
                        _detections[recoveryTrack] = previous with { EdgeConfirmation = confirmation };
                        matchedTracks.Add(recoveryTrack);
                        trackingDiagnostics.Add(new SsbTrackDiagnostic(previous.EstimatedFrequencyHz,
                            SsbTrackingReason.AwaitingConfirmations));
                        Observe(SsbCandidateStatus.StabilizationBlocked, "RelocationAwaitingConfirmations",
                            previous, _detections[recoveryTrack], confirmation);
                        if (diagnostics)
                            candidates[index] = candidates[index] with { Diagnostics = candidates[index].Diagnostics! with
                            {
                                StabilizationMeasurements = Array.AsReadOnly(new[]
                                {
                                    new SsbDiagnosticMeasurement("RelocationConfirmations", confirmation.Count, ">=",
                                        Settings.RelocationConfirmations, confirmation.Count >= Settings.RelocationConfirmations),
                                    new SsbDiagnosticMeasurement("RelocationDurationSeconds", (now - confirmation.FirstUtc).TotalSeconds, ">=",
                                        Settings.RelocationConfirmationDuration.TotalSeconds, now - confirmation.FirstUtc >= Settings.RelocationConfirmationDuration)
                                })
                            }};
                        continue;
                    }

                    _detections[recoveryTrack] = previous with
                    {
                        FrequencyHz = carrier,
                        EstimatedFrequencyHz = estimatedCarrier,
                        MatchScore = candidate.Shape,
                        SignalToNoiseDb = candidate.Snr,
                        BandwidthHz = candidate.Bandwidth,
                        LastDetectedUtc = now,
                        LastActivityUtc = now,
                        BandStartFrequencyHz = candidate.BandStart,
                        BandEndFrequencyHz = candidate.BandEnd,
                        EdgeFrequencyHz = estimatedCarrier,
                        EdgeConfirmation = null,
                        EdgeUntrustedSinceUtc = null,
                        ContextualCandidate = candidate.Contextual
                    };
                    matchedTracks.Add(recoveryTrack);
                    trackingDiagnostics.Add(new SsbTrackDiagnostic(estimatedCarrier, SsbTrackingReason.Relocation));
                    Observe(SsbCandidateStatus.Accepted, "Relocation", previous, _detections[recoveryTrack]);
                    continue;
                }

                int bestTrack = -1;
                double bestDistance = double.PositiveInfinity;
                var bestSameTransmission = false;
                for (int i = 0; i < _detections.Count; i++)
                {
                    if (matchedTracks.Contains(i))
                        continue;
                    var previous = _detections[i];
                    var oldEdge = previous.EdgeFrequencyHz == 0 ? previous.FrequencyHz
                        : previous.EstimatedFrequencyHz;
                    var edgeDistance = Math.Abs(candidate.EdgeFrequency - oldEdge);
                    var sameTransmission = SameTransmission(candidate, oldEdge, previous.BandStartFrequencyHz,
                        previous.BandEndFrequencyHz, options.SmoothingHz);
                    if ((options.SuppressionEnabled && edgeDistance < MinimumSeparation(options))
                        || sameTransmission)
                    {
                        if (bestTrack < 0
                            || (directionalTracking && sameTransmission && !bestSameTransmission)
                            || (sameTransmission == bestSameTransmission && edgeDistance < bestDistance))
                        {
                            bestTrack = i;
                            bestDistance = edgeDistance;
                            bestSameTransmission = sameTransmission;
                        }
                    }
                }
                if (bestTrack >= 0 && directionalTracking && !bestSameTransmission)
                {
                    var previous = _detections[bestTrack];
                    if (IsRelocationCandidate(candidate, previous, options)
                        && (previous.EdgeUntrustedSinceUtc is not { } untrustedSince
                            || now - untrustedSince < Settings.EdgeRecoveryDelay))
                    {
                        trackingDiagnostics.Add(new SsbTrackDiagnostic(
                            previous.EstimatedFrequencyHz, SsbTrackingReason.SameTransmission));
                        KeepRecoveryEdge(candidate);
                        Observe(SsbCandidateStatus.StabilizationBlocked, "EdgeRecoveryDelay", previous, previous);
                        continue;
                    }
                    bestTrack = -1;
                }
                if (bestTrack < 0)
                {
                    var activityMeasurements = diagnostics ? new List<SsbDiagnosticMeasurement>() : null;
                    var hasActivity = HasLiveActivity(liveSmoothed, firstCenter, spacing, candidate.EdgeFrequency,
                        direction, candidate.BandStart, candidate.BandEnd, minSnr, activityMeasurements);
                    if (diagnostics)
                        candidate = candidate with { Diagnostics = candidate.Diagnostics! with
                        {
                            LiveActivityMeasurements = activityMeasurements!.AsReadOnly()
                        }};
                    if (!hasActivity)
                    {
                        Observe(SsbCandidateStatus.StabilizationBlocked, "NoLiveActivity");
                        continue;
                    }
                    int bestPending = -1;
                    double pendingDistance = double.PositiveInfinity;
                    for (int i = 0; i < _pendingEdges.Count; i++)
                    {
                        if (matchedPending.Contains(i))
                            continue;
                        var pending = _pendingEdges[i].Candidate;
                        var edgeDistance = Math.Abs(candidate.EdgeFrequency - pending.EdgeFrequency);
                        if (SameTransmission(candidate, pending.EdgeFrequency, pending.BandStart,
                                pending.BandEnd, options.SmoothingHz)
                            && edgeDistance < pendingDistance)
                        {
                            bestPending = i;
                            pendingDistance = edgeDistance;
                        }
                    }

                    if (bestPending < 0)
                    {
                        _pendingEdges.Add(new PendingEdgeCandidate(candidate with { Diagnostics = null }, now, now, 1));
                        matchedPending.Add(_pendingEdges.Count - 1);
                        Observe(SsbCandidateStatus.StabilizationBlocked, "NewTrackAwaitingConfirmation");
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
                                ContextualCandidate = candidate.Contextual,
                                BandStartFrequencyHz = candidate.BandStart,
                                BandEndFrequencyHz = candidate.BandEnd,
                                EdgeFrequencyHz = candidate.EdgeFrequency,
                                EstimatedFrequencyHz = estimatedCarrier,
                                LastActivityUtc = now
                            });
                            matchedTracks.Add(_detections.Count - 1);
                            _pendingEdges[bestPending] = pending with { Confirmations = 0 };
                            Observe(SsbCandidateStatus.Accepted, "NewTrack", after: _detections[^1]);
                        }
                        else
                        {
                            _pendingEdges[bestPending] = pending with
                            {
                                Candidate = candidate with { Diagnostics = null },
                                LastDetectedUtc = now,
                                Confirmations = pending.Confirmations + 1
                            };
                            Observe(SsbCandidateStatus.StabilizationBlocked, "NewTrackAwaitingConfirmation");
                        }
                    }
                }
                else
                {
                    var previous = _detections[bestTrack];
                    var previousEstimated = previous.EstimatedFrequencyHz != 0
                        ? previous.EstimatedFrequencyHz : previous.FrequencyHz;
                    SsbEdgeConfirmation? confirmation = null;
                    SsbDirectionalEnergyDiagnostics? directionalEnergy = null;
                    var accept = true;
                    var blockedReason = "";
                    ApplyDirectionalStabilization(directionalTracking, options, previous, ref candidate,
                        estimatedCarrier, previousEstimated, previousAnalysis, now, smoothed, valid,
                        invalidPrefix, firstCenter, spacing, fullExtent, firstCarrier, lastCarrier,
                        direction, diagnostics, candidates, trackingDiagnostics,
                        out confirmation, out directionalEnergy, out accept, out blockedReason);
                    if (!accept)
                    {
                        _detections[bestTrack] = previous with
                        {
                            LastDetectedUtc = now,
                            EdgeConfirmation = confirmation,
                            DirectionalEnergy = directionalEnergy
                        };
                        matchedTracks.Add(bestTrack);
                        Observe(SsbCandidateStatus.StabilizationBlocked, blockedReason,
                            previous, _detections[bestTrack], confirmation);
                        continue;
                    }
                    var estimated = previousEstimated * 0.85 + estimatedCarrier * 0.15;
                    var stable = OutputFrequency(estimated, mode);
                    _detections[bestTrack] = previous with
                    {
                        FrequencyHz = stable,
                        EstimatedFrequencyHz = estimated,
                        MatchScore = candidate.Shape,
                        SignalToNoiseDb = candidate.Snr,
                        BandwidthHz = candidate.Bandwidth,
                        LastDetectedUtc = now,
                        BandStartFrequencyHz = candidate.BandStart,
                        BandEndFrequencyHz = candidate.BandEnd,
                        EdgeFrequencyHz = estimated,
                        EdgeConfirmation = confirmation,
                        DirectionalEnergy = directionalEnergy,
                        EdgeUntrustedSinceUtc = null,
                        ContextualCandidate = candidate.Contextual
                    };
                    matchedTracks.Add(bestTrack);
                    if (directionalTracking)
                        trackingDiagnostics.Add(new SsbTrackDiagnostic(estimated,
                            SsbTrackingReason.SameTransmission));
                    Observe(SsbCandidateStatus.Accepted, "SameTransmission", previous, _detections[bestTrack], confirmation);
                }
            }
            _pendingEdges.RemoveAll(p => p.Confirmations == 0);
            if (_needsReclassification)
            {
                var deferred = false;
                for (int i = _detections.Count - 1; i >= 0; i--)
                {
                    if (matchedTracks.Contains(i))
                        continue;
                    var edge = _detections[i].EstimatedFrequencyHz;
                    if (edge < firstCarrier || edge > lastCarrier)
                    {
                        deferred = true;
                        continue;
                    }
                    var lo = Math.Max(0, (int)Math.Floor((edge - fullExtent - firstCenter) / spacing));
                    var hi = Math.Min(valid.Length - 1, (int)Math.Ceiling((edge + fullExtent - firstCenter) / spacing));
                    if (invalidPrefix[hi + 1] == invalidPrefix[lo])
                        _detections.RemoveAt(i);
                    else
                        deferred = true;
                }
                _needsReclassification = deferred;
            }
            SuppressTracks(options);
            if (recovery is not null)
                _recoveryEdges = recovery.ToArray();
            if (diagnostics && _profile is not null)
            {
                var observations = candidates.Where(candidate => candidate.Diagnostics is not null)
                    .Select(candidate => candidate.Diagnostics!)
                    .Concat(temporalContextual ?? Enumerable.Empty<SsbCandidateDiagnostics>()).ToArray();
                for (int i = 0; i < observations.Length; i++)
                {
                    var observation = observations[i];
                    if (observation.TrackAfter is { } after)
                    {
                        var held = _detections.FirstOrDefault(d => d.FirstDetectedUtc == after.FirstDetectedUtc
                            && d.EstimatedFrequencyHz == after.EstimatedFrequencyHz);
                        observations[i] = observation with { TrackAfter = held };
                        if (held is null && observation.Status == SsbCandidateStatus.Accepted)
                            observations[i] = observations[i] with
                            {
                                Status = SsbCandidateStatus.NmsRejected, Reason = "TrackMinimumSeparation",
                                ConflictMetrics = new Dictionary<string, double> { ["MinimumSeparationHz"] = MinimumSeparation(options) },
                                ConflictHz = _detections.FirstOrDefault(d =>
                                    Math.Abs(d.EstimatedFrequencyHz - after.EstimatedFrequencyHz) < MinimumSeparation(options))?.EstimatedFrequencyHz
                            };
                    }
                }
                SsbDiagnosticSnapshot? snapshot = null;
                if (captureSnapshot)
                {
                    snapshot = new SsbDiagnosticSnapshot(1, SsbDiagnosticExport.ApplicationVersion, now, mode,
                        sensitivity, options, frame with { SpectrumData = _history[^1].Data },
                        firstCenter, spacing, Array.AsReadOnly(alignedHistory.Select(ToDiagnosticSample).ToArray()),
                        Array.AsReadOnly(liveDb), Array.AsReadOnly(aggregated), Array.AsReadOnly(smoothed),
                        Array.AsReadOnly(liveSmoothed), Array.AsReadOnly(valid), Array.AsReadOnly(observations),
                        diagnosticBefore!, CaptureState())
                    {
                        ScoreCurve = _profile.Points,
                        TrackingEvents = Array.AsReadOnly(trackingDiagnostics.ToArray()),
                        NarrowbandMasks = _narrowbandMasks
                    };
                }
                _profile = _profile with
                {
                    Tracking = Array.AsReadOnly(trackingDiagnostics.ToArray()),
                    Snapshot = snapshot,
                    Candidates = Array.AsReadOnly(observations),
                    TemporalNonMaxima = temporalNonMaxima,
                    TemporalNonMaximumFrequencies = temporalNonMaximumFrequencies
                };
            }
            return candidates.Count > 0;
        }

        private static void ApplyDirectionalStabilization(bool directionalTracking, SsbDetectorOptions options,
            SsbDetection previous, ref EdgeCandidate candidate, double estimatedCarrier, double previousEstimated,
            DateTime? previousAnalysis, DateTime now, double[] smoothed, bool[] valid, int[] invalidPrefix,
            double firstCenter, double spacing, double fullExtent, double firstCarrier, double lastCarrier,
            double direction, bool diagnostics, List<EdgeCandidate> candidates,
            List<SsbTrackDiagnostic> trackingDiagnostics, out SsbEdgeConfirmation? confirmation,
            out SsbDirectionalEnergyDiagnostics? directionalEnergy, out bool accept, out string blockedReason)
        {
            confirmation = null;
            directionalEnergy = null;
            accept = true;
            blockedReason = "";
            if (directionalTracking
                && Math.Abs(estimatedCarrier - previousEstimated) > Settings.DirectionalDeadbandHz)
            {
                var energyAvailable = TryDirectionalEnergy(smoothed, valid, firstCenter, spacing,
                    previousEstimated, estimatedCarrier, direction, out var outerEnergy, out var innerEnergy);
                var deltaEnergy = innerEnergy - outerEnergy;
                var movement = (estimatedCarrier - previousEstimated) * direction > 0
                    ? SsbDirectionalMovement.Inward : SsbDirectionalMovement.Outward;
                var (inwardStrength, outwardStrength) = DirectionalStrengths(
                    options.DirectionalTrackingStrength, options.DirectionalTrackingEnergyAdaptation,
                    energyAvailable ? deltaEnergy : null, options.DirectionalTrackingEnergyThresholdDb);
                var effectiveStrength = movement == SsbDirectionalMovement.Inward
                    ? inwardStrength : outwardStrength;
                directionalEnergy = new SsbDirectionalEnergyDiagnostics(
                    energyAvailable ? outerEnergy : null, energyAvailable ? innerEnergy : null,
                    energyAvailable ? deltaEnergy : null, options.DirectionalTrackingStrength, effectiveStrength)
                {
                    InwardStrength = inwardStrength,
                    OutwardStrength = outwardStrength,
                    Direction = movement,
                    ThresholdDb = options.DirectionalTrackingEnergyThresholdDb
                };
                if (diagnostics && energyAvailable)
                    candidate = candidate with { Diagnostics = candidate.Diagnostics! with
                    {
                        StabilizationMeasurements = Array.AsReadOnly(new[]
                        {
                            new SsbDiagnosticMeasurement("OuterEnergyDb", outerEnergy, "=", outerEnergy, energyAvailable),
                            new SsbDiagnosticMeasurement("InnerEnergyDb", innerEnergy, "=", innerEnergy, energyAvailable),
                            new SsbDiagnosticMeasurement("DeltaEnergyDb", deltaEnergy, "=", deltaEnergy, energyAvailable),
                            new SsbDiagnosticMeasurement("DirectionalEnergyThresholdDb", options.DirectionalTrackingEnergyThresholdDb, "=", options.DirectionalTrackingEnergyThresholdDb, true),
                            new SsbDiagnosticMeasurement("NominalDirectionalStrength", options.DirectionalTrackingStrength, "=", options.DirectionalTrackingStrength, true),
                            new SsbDiagnosticMeasurement("EffectiveDirectionalStrength", effectiveStrength, "=", effectiveStrength, true),
                            new SsbDiagnosticMeasurement("InwardDirectionalStrength", inwardStrength, "=", inwardStrength, true),
                            new SsbDiagnosticMeasurement("OutwardDirectionalStrength", outwardStrength, "=", outwardStrength, true),
                            new SsbDiagnosticMeasurement("DirectionalMovement", movement == SsbDirectionalMovement.Inward ? 1 : -1, "=", 0, true)
                        })
                    }};
                else if (diagnostics)
                    candidate = candidate with { Diagnostics = candidate.Diagnostics! with
                    {
                        StabilizationMeasurements = Array.AsReadOnly(new[]
                        {
                            new SsbDiagnosticMeasurement("DirectionalEnergyUnavailable", 0, "=", 0, false),
                            new SsbDiagnosticMeasurement("DirectionalEnergyThresholdDb", options.DirectionalTrackingEnergyThresholdDb, "=", options.DirectionalTrackingEnergyThresholdDb, true),
                            new SsbDiagnosticMeasurement("NominalDirectionalStrength", options.DirectionalTrackingStrength, "=", options.DirectionalTrackingStrength, true),
                            new SsbDiagnosticMeasurement("EffectiveDirectionalStrength", effectiveStrength, "=", effectiveStrength, true),
                            new SsbDiagnosticMeasurement("InwardDirectionalStrength", inwardStrength, "=", inwardStrength, true),
                            new SsbDiagnosticMeasurement("OutwardDirectionalStrength", outwardStrength, "=", outwardStrength, true),
                            new SsbDiagnosticMeasurement("DirectionalMovement", movement == SsbDirectionalMovement.Inward ? 1 : -1, "=", 0, true)
                        })
                    }};
                if (effectiveStrength > 0)
                {
                    var oldCandidate = candidates.Count == 0
                        ? (EdgeCandidate?)null
                        : candidates.MinBy(c => Math.Abs(c.EdgeFrequency - previousEstimated));
                    var oldAvailable = IsEdgeEvaluationAvailable(previousEstimated, valid, invalidPrefix,
                            firstCenter, spacing, fullExtent, firstCarrier, lastCarrier)
                        && oldCandidate.HasValue
                        && Math.Abs(oldCandidate.Value.EdgeFrequency - previousEstimated) <= Settings.RasterHz;
                    if (diagnostics && oldAvailable)
                        candidate = candidate with { Diagnostics = candidate.Diagnostics! with
                        {
                            PreviousEdgeEligible = oldCandidate!.Value.Eligible,
                            PreviousEdgeScore = oldCandidate.Value.Shape,
                            StabilizationMeasurements = Array.AsReadOnly(candidate.Diagnostics!.StabilizationMeasurements!.Concat(new[]
                            {
                                new SsbDiagnosticMeasurement("QualityAdvantage", candidate.Shape, oldCandidate.Value.Eligible ? ">=" : "bypassed (old edge ineligible)",
                                    oldCandidate.Value.Shape + DirectionalScoreImprovement(effectiveStrength),
                                    !oldCandidate.Value.Eligible || candidate.Shape >= oldCandidate.Value.Shape + DirectionalScoreImprovement(effectiveStrength))
                            }).ToArray())
                        }};
                    if (!oldAvailable)
                    {
                        accept = false;
                        blockedReason = "NoData";
                        trackingDiagnostics.Add(new SsbTrackDiagnostic(previousEstimated, SsbTrackingReason.NoData));
                    }
                    else if (HasDirectionalEvidence(true, oldCandidate!.Value.Eligible,
                        oldCandidate.Value.Shape, candidate.Shape, effectiveStrength))
                    {
                        var pending = previous.EdgeConfirmation;
                        confirmation = UpdateDirectionalConfirmation(
                            pending, movement, previousAnalysis, estimatedCarrier, now);
                        // Successive analyses reuse spectrum history and are not independent samples.
                        var requiredConfirmations = DirectionalConfirmations(effectiveStrength);
                        var requiredDuration = options.HistorySeconds * Settings.DirectionalHistoryFraction
                            * (effectiveStrength / options.DirectionalTrackingStrength);
                        accept = confirmation.Count >= requiredConfirmations
                            && now - confirmation.FirstUtc >= TimeSpan.FromSeconds(requiredDuration);
                        if (diagnostics)
                            candidate = candidate with { Diagnostics = candidate.Diagnostics! with
                            {
                                StabilizationMeasurements = Array.AsReadOnly(candidate.Diagnostics!.StabilizationMeasurements!.Concat(new[]
                                {
                                    new SsbDiagnosticMeasurement("DirectionalConfirmations", confirmation.Count, ">=",
                                        requiredConfirmations,
                                        confirmation.Count >= requiredConfirmations),
                                    new SsbDiagnosticMeasurement("DirectionalDurationSeconds", (now - confirmation.FirstUtc).TotalSeconds, ">=",
                                        requiredDuration,
                                        now - confirmation.FirstUtc >= TimeSpan.FromSeconds(requiredDuration))
                                }).ToArray())
                            }};
                        if (!accept)
                        {
                            blockedReason = "DirectionalHysteresisAwaitingConfirmations";
                            trackingDiagnostics.Add(new SsbTrackDiagnostic(previousEstimated,
                                SsbTrackingReason.DirectionalHysteresis));
                            trackingDiagnostics.Add(new SsbTrackDiagnostic(previousEstimated,
                                SsbTrackingReason.AwaitingConfirmations));
                        }
                    }
                    else
                    {
                        accept = false;
                        blockedReason = "InsufficientQualityAdvantage";
                        trackingDiagnostics.Add(new SsbTrackDiagnostic(previousEstimated,
                            SsbTrackingReason.DirectionalHysteresis));
                        trackingDiagnostics.Add(new SsbTrackDiagnostic(previousEstimated,
                            SsbTrackingReason.InsufficientQualityAdvantage));
                    }
                }
            }
        }

        internal static int DirectionalConfirmations(double strength) =>
            strength == 0 ? 0 : Math.Max(2, 1 + (int)Math.Floor((strength + 12) / 25));

        internal static double DirectionalScoreImprovement(double strength) =>
            Settings.DirectionalMaximumScoreImprovement * strength / 100;

        internal static bool HasDirectionalEvidence(bool oldAvailable, bool oldEligible,
            double oldScore, double newScore, double strength) =>
            oldAvailable && (!oldEligible || newScore >= oldScore + DirectionalScoreImprovement(strength));

        internal static double EffectiveDirectionalStrength(double strength, int adaptation, double deltaEnergyDb) =>
            DirectionalStrengths(strength, adaptation, deltaEnergyDb).Inward;

        internal static (double Inward, double Outward) DirectionalStrengths(
            double strength, int adaptation, double? deltaEnergyDb, double thresholdDb = 10)
        {
            var k = deltaEnergyDb is { } delta
                ? adaptation / 100d * Math.Clamp(delta / thresholdDb, 0, 1)
                : 0;
            return (strength * (1 - k), strength * k);
        }

        internal static SsbEdgeConfirmation UpdateDirectionalConfirmation(
            SsbEdgeConfirmation? pending, SsbDirectionalMovement movement, DateTime? previousAnalysis,
            double frequency, DateTime now) =>
            pending is not null && pending.Direction == movement && pending.LastUtc == previousAnalysis
                && Math.Abs(pending.FrequencyHz - frequency) <= Settings.DirectionalConsistencyHz
                ? pending with { LastUtc = now, Count = pending.Count + 1 }
                : new SsbEdgeConfirmation(frequency, now, now, 1) { Direction = movement };

        internal static bool TryDirectionalEnergy(double[] spectrum, bool[] valid, double firstCenter,
            double spacing, double previous, double proposed, double direction,
            out double outerEnergy, out double innerEnergy)
        {
            var outer = (proposed - previous) * direction > 0 ? previous : proposed;
            var inner = outer == previous ? proposed : previous;
            var outerAvailable = TryLocalEnergy(spectrum, valid, firstCenter, spacing, outer, out outerEnergy);
            var innerAvailable = TryLocalEnergy(spectrum, valid, firstCenter, spacing, inner, out innerEnergy);
            return outerAvailable && innerAvailable;
        }

        private static bool TryLocalEnergy(double[] spectrum, bool[] valid, double firstCenter,
            double spacing, double center, out double energy)
        {
            energy = double.NaN;
            var halfWidth = Settings.DirectionalEnergyWindowHz / 2;
            var low = center - halfWidth;
            var high = center + halfWidth;
            if (low < firstCenter - spacing / 2 || high > firstCenter + (spectrum.Length - 0.5) * spacing)
                return false;
            var first = Math.Max(0, (int)Math.Floor((low - firstCenter) / spacing + 0.5));
            var last = Math.Min(spectrum.Length - 1, (int)Math.Ceiling((high - firstCenter) / spacing - 0.5));
            var sum = 0d;
            var width = 0d;
            var bins = 0;
            for (var i = first; i <= last; i++)
            {
                var binCenter = firstCenter + i * spacing;
                var overlap = Math.Max(0, Math.Min(binCenter + spacing / 2, high) - Math.Max(binCenter - spacing / 2, low));
                if (overlap <= 0)
                    continue;
                if (!valid[i] || !double.IsFinite(spectrum[i]))
                    return false;
                sum += spectrum[i] * overlap;
                width += overlap;
                bins++;
            }
            if (bins < 2 || width < Settings.DirectionalEnergyWindowHz - 1e-6)
                return false;
            energy = sum / width;
            return true;
        }

        private static bool SameTransmission(EdgeCandidate candidate, double edge, double bandStart,
            double bandEnd, double smoothingHz)
        {
            var distance = Math.Abs(candidate.EdgeFrequency - edge);
            var overlap = IntervalOverlap(candidate.BandStart, candidate.BandEnd, bandStart, bandEnd);
            var smallerBand = Math.Min(candidate.BandEnd - candidate.BandStart, bandEnd - bandStart);
            return distance <= Math.Max(600, smoothingHz * 3)
                && (overlap / Math.Max(1, smallerBand) >= 0.35 || distance <= smoothingHz);
        }

        private static bool IsRelocationCandidate(EdgeCandidate candidate, SsbDetection track,
            SsbDetectorOptions options)
        {
            var distance = Math.Abs(candidate.EdgeFrequency - track.EstimatedFrequencyHz);
            var recoveryRange = Math.Max(MinimumSeparation(options), options.SmoothingHz * 3);
            if (distance > recoveryRange)
                return false;
            var overlap = IntervalOverlap(candidate.BandStart, candidate.BandEnd,
                track.BandStartFrequencyHz, track.BandEndFrequencyHz);
            var smallerBand = Math.Min(candidate.BandEnd - candidate.BandStart,
                track.BandEndFrequencyHz - track.BandStartFrequencyHz);
            return overlap / Math.Max(1, smallerBand) >= 0.35;
        }

        private static bool IsEdgeEvaluationAvailable(double edge, bool[] valid, int[] invalidPrefix,
            double firstCenter, double spacing, double fullExtent, double firstCarrier, double lastCarrier)
        {
            if (edge < firstCarrier || edge > lastCarrier)
                return false;
            var lo = Math.Max(0, (int)Math.Floor((edge - fullExtent - firstCenter) / spacing));
            var hi = Math.Min(valid.Length - 1, (int)Math.Ceiling((edge + fullExtent - firstCenter) / spacing));
            return hi >= lo && invalidPrefix[hi + 1] == invalidPrefix[lo];
        }

        internal static double LeakagePenalty(double ratio, double tolerancePercent) =>
            Math.Clamp(1 - 0.7 * Math.Max(0, ratio - tolerancePercent / 100) / 0.4, 0.25, 1);

        internal static bool MeetsAsymmetry(double asymmetry, double score, double required,
            double requiredScore, int sensitivity) =>
            required == 0 || (score >= requiredScore && asymmetry >= required * (1 - sensitivity * 0.003));

        internal static double ShapeScore(double level, double edge, double trend, double returnScore,
            double asymmetry, double occupied, double leakage, double onset, bool asymmetryEnabled) =>
            level * (0.30 * edge + 0.18 * trend + 0.15 * returnScore
                + (asymmetryEnabled ? 0.20 * asymmetry : 0)
                + 0.10 * occupied + 0.07 * leakage) / (asymmetryEnabled ? 1 : 0.8) * onset;

        internal static double ShapeConfidence(double edge, double trend, double returnScore,
            double asymmetry, double occupied, double leakage, bool asymmetryEnabled) =>
            (0.30 * edge + 0.18 * trend + 0.15 * returnScore
                + (asymmetryEnabled ? 0.20 * asymmetry : 0)
                + 0.10 * occupied + 0.07 * leakage) / (asymmetryEnabled ? 1 : 0.8);

        internal static (double EffectiveLevelScore, double ShapeConfidence,
            double BaselineMatchScore, double MatchScore) CalculateMatchScore(
            double level, double edge, double trend, double returnScore, double asymmetry,
            double occupied, double leakage, double onset, bool asymmetryEnabled, SsbDetectorOptions options)
        {
            var baseline = ShapeScore(level, edge, trend, returnScore, asymmetry,
                occupied, leakage, onset, asymmetryEnabled);
            var effectiveLevel = EffectiveLevelScore(level, options);
            var confidence = ShapeConfidence(edge, trend, returnScore, asymmetry,
                occupied, leakage, asymmetryEnabled);
            var score = !options.ExperimentalSensitivityEnabled || options.LevelExponent == 1
                ? baseline : effectiveLevel * confidence * onset;
            return (effectiveLevel, confidence, baseline, score);
        }

        private static SsbDetectorOptions ClassificationOptions(SsbDetectorOptions options) => options with
        {
            HoldSeconds = 0, CarrierOffsetHz = 0, FrequencyRasterHz = 100,
            DiagnosticView = SsbDiagnosticView.MatchScore, SuppressionEnabled = false, MinimumSeparationHz = 0,
            DirectionalTrackingEnabled = true, DirectionalTrackingStrength = 50,
            DirectionalTrackingMode = null,
            DirectionalTrackingEnergyAdaptation = 0,
            DirectionalTrackingEnergyThresholdDb = 10,
            Temporal = new SsbTemporalOptions(),
            ExperimentalSensitivityEnabled = options.ExperimentalSensitivityEnabled
                && (options.LevelExponent != 1 || options.MinimumMatchScore != 0.18),
            LevelExponent = options.ExperimentalSensitivityEnabled ? options.LevelExponent : 1,
            MinimumMatchScore = options.ExperimentalSensitivityEnabled ? options.MinimumMatchScore : 0.18
        };

        internal static double EffectiveMatchScoreThreshold(SsbDetectorOptions options, int sensitivity,
            bool contextual)
        {
            sensitivity = Math.Clamp(sensitivity, 0, 100);
            var baseline = Math.Max(0.18, 0.22 - sensitivity * 0.001);
            var effective = baseline;
            if (options.ExperimentalSensitivityEnabled)
            {
                var floor = options.MinimumMatchScore;
                if (floor >= 0.18)
                    effective = Math.Max(floor, baseline);
                else if (sensitivity > 40)
                    effective = 0.18 + (floor - 0.18) * (sensitivity - 40) / 60.0;
            }
            return contextual ? 0.22 + (effective - baseline) : effective;
        }

        private static double EffectiveLevelScore(double level, SsbDetectorOptions options) =>
            !options.ExperimentalSensitivityEnabled || options.LevelExponent == 1
                ? level : Math.Pow(level, options.LevelExponent);

        internal static IEnumerable<double> CandidateWidths(double minimum, double maximum)
        {
            for (var width = minimum; ; width = Math.Min(width + 250, maximum))
            {
                yield return width;
                if (width >= maximum)
                    yield break;
            }
        }

        internal static List<int> SelectBySeparation(
            IEnumerable<(int Index, double Edge, double Score, bool Tracked)> candidates, double separation)
        {
            var kept = new List<(int Index, double Edge)>();
            foreach (var candidate in candidates.OrderByDescending(c => c.Score + (c.Tracked ? 0.02 : 0))
                .ThenBy(c => c.Edge))
                if (!kept.Any(other => Math.Abs(candidate.Edge - other.Edge) < separation))
                    kept.Add((candidate.Index, candidate.Edge));
            return kept.Select(candidate => candidate.Index).ToList();
        }

        private static bool HasLiveActivity(double[] live, double firstCenter, double spacing,
                double edge, double direction, double bandStart, double bandEnd, double minSnr,
                List<SsbDiagnosticMeasurement>? measurements = null)
        {
            var lo = Math.Max(0, (int)Math.Ceiling((edge - Settings.LocalNoiseRadiusHz - firstCenter) / spacing));
            var hi = Math.Min(live.Length - 1, (int)Math.Floor((edge + Settings.LocalNoiseRadiusHz - firstCenter) / spacing));
            if (hi < lo || bandEnd <= bandStart)
                return false;
            var noiseSamples = new double[hi - lo + 1];
            Array.Copy(live, lo, noiseSamples, 0, noiseSamples.Length);
            var noise = SelectNoisePercentile(noiseSamples);
            var width = bandEnd - bandStart;
            var snr = MeanOriented(live, firstCenter, spacing, edge, direction, 0, width) - noise;
            var threshold = Math.Max(2, minSnr * 0.65);
            var passed = snr >= threshold;
            measurements?.Add(new SsbDiagnosticMeasurement("LiveSignalToNoiseDb", snr, ">=", threshold, passed));
            if (!passed)
                return false;
            var occupied = OccupiedFraction(live, firstCenter, spacing, edge, direction, width, noise + 2);
            measurements?.Add(new SsbDiagnosticMeasurement("LiveOccupiedFraction", occupied, ">=", 0.12, occupied >= 0.12));
            return occupied >= 0.12;
        }

        private static bool IsStationaryEmission(List<Sample> history, DateTime now, double firstCenter,
            double spacing, double bandStart, double bandEnd, SsbDetectorOptions options)
        {
            if (options.LimitToIaruRegion1SsbRanges
                && IaruRegion1BandPlan.IsOutsideSsbEmissionRanges(bandStart, bandEnd))
                return false;
            var first = (int)Math.Ceiling((bandStart - firstCenter) / spacing);
            var last = (int)Math.Floor((bandEnd - firstCenter) / spacing);
            if (first < 0 || last < first)
                return false;
            var levels = new List<double>();
            var firstTime = now;
            var previousTime = now;
            foreach (var sample in history)
            {
                if (now - sample.Time > TimeSpan.FromSeconds(5))
                    continue;
                if (levels.Count > 0 && sample.Time - previousTime > TimeSpan.FromMilliseconds(750))
                    return false;
                if (last >= sample.Data.Length)
                    return false;
                double power = 0;
                for (var i = first; i <= last; i++)
                {
                    if (sample.Valid is not null && !sample.Valid[i])
                        return false;
                    power += LinearPowers[sample.Data[i]];
                }
                var level = 10 * Math.Log10(power / (last - first + 1));
                if (levels.Count == 0)
                    firstTime = sample.Time;
                levels.Add(level);
                previousTime = sample.Time;
            }
            return levels.Count >= 15
                && now - firstTime >= TimeSpan.FromSeconds(options.StationaryEmissionMinimumDurationSeconds)
                && GetStationaryEmissionSpread(levels, options.StationaryEmissionAlgorithm)
                    < options.StationaryEmissionMaximumSpreadDb;
        }

        private static double GetStationaryEmissionSpread(
            List<double> levels, SsbStationaryEmissionAlgorithm algorithm)
        {
            levels.Sort();
            return algorithm switch
            {
                SsbStationaryEmissionAlgorithm.MinimumMaximum => levels[^1] - levels[0],
                SsbStationaryEmissionAlgorithm.PercentileRange =>
                    GetPercentile(levels, 0.9) - GetPercentile(levels, 0.1),
                SsbStationaryEmissionAlgorithm.MedianAbsoluteDeviation =>
                    GetMedianAbsoluteDeviation(levels),
                _ => double.PositiveInfinity
            };
        }

        private static double GetMedianAbsoluteDeviation(List<double> sortedLevels)
        {
            var median = GetPercentile(sortedLevels, 0.5);
            var deviations = new double[sortedLevels.Count];
            for (var index = 0; index < sortedLevels.Count; index++)
                deviations[index] = Math.Abs(sortedLevels[index] - median);
            Array.Sort(deviations);
            return 1.4826 * GetPercentile(deviations, 0.5);
        }

        private static double GetPercentile(IReadOnlyList<double> sortedValues, double percentile)
        {
            var position = (sortedValues.Count - 1) * percentile;
            var lower = (int)Math.Floor(position);
            var upper = (int)Math.Ceiling(position);
            return sortedValues[lower] + (sortedValues[upper] - sortedValues[lower]) * (position - lower);
        }

        private sealed class SmoothingWorkspace
        {
            internal double[] Powers = Array.Empty<double>();
            internal int[] Counts = Array.Empty<int>();
            internal double[] Result = Array.Empty<double>();
        }

        private static T[] ResizeWorkspace<T>(ref T[] values, int length)
        {
            if (values.Length != length)
                values = new T[length];
            return values;
        }

        private static double[] SmoothSpectrum(double[] spectrum, double spacing, double widthHz,
            SmoothingWorkspace? workspace = null)
        {
            var powers = workspace is null ? new double[spectrum.Length + 1]
                : ResizeWorkspace(ref workspace.Powers, spectrum.Length + 1);
            var counts = workspace is null ? new int[spectrum.Length + 1]
                : ResizeWorkspace(ref workspace.Counts, spectrum.Length + 1);
            powers[0] = 0;
            counts[0] = 0;
            for (int i = 0; i < spectrum.Length; i++)
            {
                var valid = double.IsFinite(spectrum[i]);
                powers[i + 1] = powers[i] + (valid ? Math.Pow(10, spectrum[i] / 10) : 0);
                counts[i + 1] = counts[i] + (valid ? 1 : 0);
            }
            var result = workspace is null ? new double[spectrum.Length]
                : ResizeWorkspace(ref workspace.Result, spectrum.Length);
            var radius = Math.Max(spacing, widthHz / 2);
            for (int i = 0; i < spectrum.Length; i++)
            {
                var first = Math.Max(0, (int)Math.Floor(i - radius / spacing));
                var last = Math.Min(spectrum.Length - 1, (int)Math.Ceiling(i + radius / spacing));
                var count = counts[last + 1] - counts[first];
                result[i] = count == 0 ? double.NaN
                    : 10 * Math.Log10(Math.Max(1e-30, (powers[last + 1] - powers[first]) / count));
            }
            return result;
        }

    internal static double SelectNoisePercentile(Span<double> values)
    {
        var target = (values.Length - 1) / Settings.NoisePercentileDivisor;
        var budget = 2 * (System.Numerics.BitOperations.Log2((uint)values.Length) + 1);
        while (values.Length > 24 && budget-- > 0)
        {
            var a = values[0];
            var b = values[values.Length / 2];
            var c = values[^1];
            if (a.CompareTo(b) > 0) (a, b) = (b, a);
            if (b.CompareTo(c) > 0) (b, c) = (c, b);
            if (a.CompareTo(b) > 0) b = a;
            var lower = 0;
            var current = 0;
            var upper = values.Length - 1;
            while (current <= upper)
            {
                var comparison = values[current].CompareTo(b);
                if (comparison < 0)
                {
                    (values[lower], values[current]) = (values[current], values[lower]);
                    lower++;
                    current++;
                }
                else if (comparison > 0)
                {
                    (values[upper], values[current]) = (values[current], values[upper]);
                    upper--;
                }
                else
                    current++;
            }
            if (target < lower)
                values = values[..lower];
            else if (target > upper)
            {
                target -= upper + 1;
                values = values[(upper + 1)..];
            }
            else
                return b;
        }
        values.Sort();
        return values[target];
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
        => Aggregate(samples, samples.Length, method);

    internal static double AggregateValid(byte[] samples, bool[] valid, SsbAggregationMethod method)
    {
        if (samples.Length != valid.Length)
            throw new ArgumentException("Spectrum sample and validity counts must match.");
        var count = 0;
        for (int i = 0; i < samples.Length; i++)
            if (valid[i])
                samples[count++] = samples[i];
        return count == 0 ? double.NaN : Aggregate(samples, count, method);
    }

    private static double Aggregate(byte[] samples, int count, SsbAggregationMethod method)
    {
        if (count == 0)
            throw new ArgumentException("At least one spectrum sample is required.", nameof(samples));
        if (method == SsbAggregationMethod.MeanPower)
        {
            double sum = 0;
            for (int i = 0; i < count; i++)
                sum += LinearPowers[samples[i]];
            return 10 * Math.Log10(sum / count);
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
        Array.Sort(samples, 0, count);
        return ToDb(samples[(int)Math.Floor((count - 1) * percentile)]);
    }

        private IReadOnlyList<EdgeCandidate> BuildContextualCandidates(
            double[] smoothed, double firstCenter, double spacing, bool[] valid,
            SsbMode mode, int sensitivity, SsbDetectorOptions options, DateTime now,
            List<EdgeCandidate> candidates, List<int> selected, bool diagnostics,
            List<SsbCandidateDiagnostics>? temporalCandidates = null)
        {
            var result = new List<EdgeCandidate>();
            if (selected.Count == 0)
                return result;

            var lo = 0;
            var hi = smoothed.Length - 1;
            var noiseSamples = new double[hi - lo + 1];
            for (int i = lo; i <= hi; i++)
                noiseSamples[i - lo] = smoothed[i];
            Array.Sort(noiseSamples);
            var noise = noiseSamples[(noiseSamples.Length - 1) / Settings.NoisePercentileDivisor];
            var threshold = noise + 3.0;
            var direction = mode == SsbMode.Usb ? 1d : -1d;
            var gapLimit = Math.Max(options.SmoothingHz * 2, 600d);
            var regions = new List<(double Start, double End)>();
            int? activeStart = null;
            int activeEnd = -1;
            for (int i = 0; i < smoothed.Length; i++)
            {
                if (!valid[i] || smoothed[i] < threshold)
                {
                    if (activeStart is not null)
                    {
                        var end = firstCenter + activeEnd * spacing;
                        var start = firstCenter + activeStart.Value * spacing;
                        if (regions.Count > 0 && start - regions[^1].End <= gapLimit)
                        {
                            regions[^1] = (regions[^1].Start, end);
                        }
                        else
                        {
                            regions.Add((start, end));
                        }
                        activeStart = null;
                    }
                    continue;
                }
                activeStart ??= i;
                activeEnd = i;
            }
            if (activeStart is not null)
            {
                var end = firstCenter + activeEnd * spacing;
                var start = firstCenter + activeStart.Value * spacing;
                if (regions.Count > 0 && start - regions[^1].End <= gapLimit)
                    regions[^1] = (regions[^1].Start, end);
                else
                    regions.Add((start, end));
            }

            var minimumContextWidth = options.MinimumBandwidthHz * 1.45;
            foreach (var region in regions)
            {
                var regionWidth = region.End - region.Start;
                if (regionWidth < minimumContextWidth)
                    continue;

                var basicContext = selected.Where(index =>
                {
                    var candidate = candidates[index];
                    var edgeDistance = Math.Abs(candidate.EdgeFrequency - region.Start)
                        + Math.Abs(candidate.EdgeFrequency - region.End);
                    return edgeDistance <= options.MaximumBandwidthHz * 3
                        || (candidate.BandStart >= region.Start - options.MaximumBandwidthHz
                            && candidate.BandEnd <= region.End + options.MaximumBandwidthHz);
                }).ToList();
                if (basicContext.Count == 0)
                    continue;

                var firstRaster = (long)(Math.Ceiling((region.Start + 200) / Settings.RasterHz) * Settings.RasterHz);
                var lastRaster = (long)(Math.Floor((region.End - 200) / Settings.RasterHz) * Settings.RasterHz);
                EdgeCandidate best = default;
                var bestScore = double.NegativeInfinity;
                SsbCandidateDiagnostics? temporalBest = null;
                var temporalBestScore = double.NegativeInfinity;
                for (long carrier = firstRaster; carrier <= lastRaster; carrier += Settings.RasterHz)
                {
                    var edge = (double)carrier;
                    var inside = MeanOriented(smoothed, firstCenter, spacing, edge, direction, 80, 480);
                    var outside = MeanOriented(smoothed, firstCenter, spacing, edge, direction, -420, -80);
                    var noiseRelativeContrast = inside - noise;
                    var edgeContrast = inside - outside;

                    var positiveGradient = 0d;
                    var negativeGradient = 0d;
                    foreach (var scale in new[] { 100d, 200d, 400d })
                    {
                        var current = MeanOriented(smoothed, firstCenter, spacing, edge, direction, 0, scale);
                        var previous = MeanOriented(smoothed, firstCenter, spacing, edge, direction, -scale, 0);
                        var gradient = current - previous;
                        positiveGradient = Math.Max(positiveGradient, gradient);
                        negativeGradient = Math.Min(negativeGradient, gradient);
                    }
                    var credibleSlope = noiseRelativeContrast >= 2.5
                        && (positiveGradient >= 1.5 || negativeGradient <= -1.5);

                    var nearestBasic = basicContext
                        .Select(index => candidates[index])
                        .OrderBy(candidate => Math.Min(
                            Math.Abs(edge - candidate.BandStart),
                            Math.Abs(edge - candidate.BandEnd)))
                        .First();
                    var distanceToBasicEdge = Math.Abs(edge - nearestBasic.EdgeFrequency);
                    var distanceToBasicBand = Math.Min(
                        Math.Abs(edge - nearestBasic.BandStart),
                        Math.Abs(edge - nearestBasic.BandEnd));
                    if (distanceToBasicEdge < Math.Max(700, options.SmoothingHz * 3)
                        || distanceToBasicBand > options.MaximumBandwidthHz * 1.05)
                        continue;

                    foreach (var width in CandidateWidths(options.MinimumBandwidthHz, options.MaximumBandwidthHz))
                    {
                        var bandStart = direction > 0 ? edge : edge - width;
                        var bandEnd = direction > 0 ? edge + width : edge;
                        var occupied = OccupiedFraction(smoothed, firstCenter, spacing, edge, direction,
                            width, noise + 2);
                        var mainMean = MeanOriented(smoothed, firstCenter, spacing, edge, direction, 0, width);
                        var early = MeanOriented(smoothed, firstCenter, spacing, edge, direction, 0,
                            Math.Min(700, width));
                        var late = MeanOriented(smoothed, firstCenter, spacing, edge, direction,
                            Math.Min(1700, width * 0.65), width);
                        var tail = MeanOriented(smoothed, firstCenter, spacing, edge, direction,
                            width, width + 600);
                        var preEdge = outside;
                        var opposite = MeanOriented(smoothed, firstCenter, spacing, carrier,
                            -direction, 300, 3000);
                        var snr = Math.Max(0, mainMean - noise);
                        var trend = early - late;
                        var overlap = IntervalOverlap(bandStart, bandEnd,
                            nearestBasic.BandStart, nearestBasic.BandEnd);
                        var overlapRatio = overlap / Math.Max(1, width);
                        if (overlapRatio >= 0.65)
                            continue;

                        var mirrorRise = MeanOriented(smoothed, firstCenter, spacing, edge,
                            -direction, 80, 480)
                            - MeanOriented(smoothed, firstCenter, spacing, edge,
                            -direction, -420, -80);
                        var asymmetry = edgeContrast - Math.Max(0, mirrorRise);
                        var asymmetryScore = 1 - Math.Clamp(Math.Max(0, mirrorRise)
                            / Math.Max(1, Math.Max(noiseRelativeContrast, edgeContrast)), 0, 1);
                        var levelScore = Math.Clamp((snr - Math.Max(2, 5 - sensitivity * 0.03) + 4) / 18, 0, 1);
                        var edgeScore = Math.Clamp((noiseRelativeContrast - 1.5) / 8, 0.1, 1);
                        var trendScore = Math.Clamp((trend + 2) / 12, 0.1, 1);
                        var returnScore = Math.Clamp((late - tail + 5) / 14, 0, 1);
                        var oppositeLeakRatio = ExcessPowerRatio(opposite, mainMean, noise);
                        var preEdgeLeakRatio = ExcessPowerRatio(preEdge, mainMean, noise);
                        var tailLeakRatio = ExcessPowerRatio(tail, mainMean, noise);
                        var leakagePenalty = LeakagePenalty(
                            Math.Max(oppositeLeakRatio, tailLeakRatio), options.LeakageTolerancePercent);
                        var onsetPenalty = Math.Clamp(1.15 - preEdgeLeakRatio, 0.2, 1);
                        var occupiedScore = Math.Clamp(occupied / 0.45, 0, 1);
                        var leakageScore = (leakagePenalty + onsetPenalty) / 2;
                        var scoreComponents = CalculateMatchScore(levelScore, edgeScore, trendScore, returnScore,
                            asymmetryScore, occupiedScore, leakageScore, onsetPenalty,
                            options.RequiredAsymmetryDb > 0, options);
                        var baselineShape = scoreComponents.BaselineMatchScore;
                        var effectiveLevelScore = scoreComponents.EffectiveLevelScore;
                        var shapeConfidence = scoreComponents.ShapeConfidence;
                        var shape = scoreComponents.MatchScore;
                        var scoreThreshold = EffectiveMatchScoreThreshold(options, sensitivity, contextual: true);
                        var effectiveWidth = width * occupied;
                        var eligible = credibleSlope
                            && snr >= Math.Max(2, 5 - sensitivity * 0.03) * 0.75
                            && occupied >= 0.18
                            && effectiveWidth >= Settings.MinBandwidthHz
                            && trend >= -3
                            && leakagePenalty >= 0.35
                            && shape >= scoreThreshold;
                        var fit = shape + Math.Min(0.06, width / 150_000d);

                        if ((eligible && fit > bestScore)
                            || (temporalCandidates is not null && credibleSlope && fit > temporalBestScore))
                        {
                            var evaluated = new EdgeCandidate(
                                (long)Math.Round(carrier / (double)Settings.RasterHz) * Settings.RasterHz,
                                edge, bandStart, bandEnd, shape, snr, effectiveWidth, noise,
                                scoreThreshold, edgeContrast, Math.Max(positiveGradient, Math.Abs(negativeGradient)),
                                ToDisplayLevel(SpectrumAt(smoothed, firstCenter, spacing, edge)),
                                asymmetry, occupied, trend, eligible)
                            {
                                Contextual = true,
                                Diagnostics = diagnostics
                                    ? new SsbCandidateDiagnostics(edge, mode, shape,
                                        new Dictionary<string, double>
                                        {
                                            ["OriginalEdgeContrastDb"] = edgeContrast,
                                            ["NoiseRelativeEdgeContrastDb"] = noiseRelativeContrast,
                                            ["CorrectedEdgeContrastDb"] = Math.Max(edgeContrast, noiseRelativeContrast),
                                            ["PositiveGradientDb"] = positiveGradient,
                                            ["NegativeGradientDb"] = negativeGradient,
                                            ["ContextLeakagePenalty"] = leakagePenalty,
                                            ["ContextOnsetPenalty"] = onsetPenalty,
                                            ["OppositeLeakRatio"] = oppositeLeakRatio,
                                            ["PreEdgeLeakRatio"] = preEdgeLeakRatio,
                                            ["TailLeakRatio"] = tailLeakRatio,
                                            ["NoiseDbFs"] = noise,
                                            ["ContextOriginalMatchScore"] = baselineShape,
                                            ["ContextCorrectedMatchScore"] = fit,
                                            ["EdgeContrastDb"] = edgeContrast,
                                            ["LevelScore"] = levelScore,
                                            ["EdgeScore"] = edgeScore,
                                            ["TrendScore"] = trendScore,
                                            ["ReturnScore"] = returnScore,
                                            ["AsymmetryScore"] = asymmetryScore,
                                            ["OccupiedScore"] = occupiedScore,
                                            ["EffectiveLevelScore"] = effectiveLevelScore,
                                            ["LevelExponent"] = options.LevelExponent,
                                            ["ShapeConfidence"] = shapeConfidence,
                                            ["OnsetScore"] = onsetPenalty,
                                            ["BaselineMatchScore"] = baselineShape,
                                            ["MatchScore"] = shape,
                                            ["EffectiveMatchScoreThreshold"] = scoreThreshold,
                                            ["MatchScoreDelta"] = shape - baselineShape,
                                            ["WidthHz"] = width,
                                            ["OccupiedFraction"] = occupied,
                                            ["SignalToNoiseDb"] = snr,
                                            ["AsymmetryDb"] = asymmetry,
                                            ["RegionWidthHz"] = regionWidth,
                                            ["RegionStartHz"] = region.Start,
                                            ["RegionEndHz"] = region.End,
                                            ["NeighborFrequencyHz"] = nearestBasic.EdgeFrequency
                                        },
                                        Array.AsReadOnly(new[]
                                        {
                                            new SsbDiagnosticMeasurement("NoiseRelativeEdgeContrastDb",
                                                noiseRelativeContrast, ">=", 2.5, noiseRelativeContrast >= 2.5),
                                            new SsbDiagnosticMeasurement("CredibleSlope",
                                                positiveGradient - negativeGradient, ">=", 1.5, credibleSlope),
                                            new SsbDiagnosticMeasurement("ContextMatchScore",
                                                shape, ">=", scoreThreshold, shape >= scoreThreshold),
                                            new SsbDiagnosticMeasurement("SignalToNoiseDb", snr, ">=",
                                                Math.Max(2, 5 - sensitivity * 0.03) * 0.75,
                                                snr >= Math.Max(2, 5 - sensitivity * 0.03) * 0.75),
                                            new SsbDiagnosticMeasurement("OccupiedFraction", occupied, ">=", 0.18, occupied >= 0.18),
                                            new SsbDiagnosticMeasurement("OccupiedBandwidthHz", effectiveWidth, ">=",
                                                Settings.MinBandwidthHz, effectiveWidth >= Settings.MinBandwidthHz),
                                            new SsbDiagnosticMeasurement("TrendDb", trend, ">=", -3, trend >= -3),
                                            new SsbDiagnosticMeasurement("LeakagePenalty", leakagePenalty, ">=", 0.35,
                                                leakagePenalty >= 0.35)
                                        }),
                                        Array.AsReadOnly(new[]
                                        {
                                            new SsbAnalysisRegion("EnergyRegion", region.Start, region.End),
                                            new SsbAnalysisRegion("ContextMain", bandStart, bandEnd),
                                            new SsbAnalysisRegion("NeighborEmission",
                                                nearestBasic.BandStart, nearestBasic.BandEnd)
                                        }))
                                    {
                                        Status = SsbCandidateStatus.NotLocalMaximum,
                                        Reason = "ContextualAdjacentEmission",
                                        ConflictHz = nearestBasic.EdgeFrequency
                                    }
                                    : null
                            };
                            if (eligible && fit > bestScore)
                            {
                                bestScore = fit;
                                best = evaluated;
                            }
                            if (temporalCandidates is not null && credibleSlope && fit > temporalBestScore)
                            {
                                temporalBestScore = fit;
                                temporalBest = evaluated.Diagnostics;
                            }
                        }
                    }
                }
                if (best.Eligible)
                    result.Add(best);
                if (temporalBest is not null)
                    temporalCandidates!.Add(temporalBest);
            }
            return result;
        }

    private static double MinimumSeparation(SsbDetectorOptions options) =>
        options.MinimumSeparationHz == 0 ? options.MinimumBandwidthHz : options.MinimumSeparationHz;

    private long OutputFrequency(double edge, SsbMode mode) =>
        RoundAbsoluteFrequency(edge + (mode == SsbMode.Usb ? -_carrierOffsetHz : _carrierOffsetHz), _frequencyRasterHz);

    internal void ConfigureOutput(SsbDetectorOptions options, DateTime? now = null)
    {
        lock (_gate)
        {
            var trackingChanged = _directionalTrackingEnabled != options.DirectionalTrackingEnabled
                || _directionalTrackingStrength != options.DirectionalTrackingStrength
                || _directionalTrackingEnergyAdaptation != options.DirectionalTrackingEnergyAdaptation;
            trackingChanged |= _directionalTrackingEnergyThresholdDb != options.DirectionalTrackingEnergyThresholdDb;
            _directionalTrackingEnabled = options.DirectionalTrackingEnabled;
            _directionalTrackingStrength = options.DirectionalTrackingStrength;
            _directionalTrackingEnergyAdaptation = options.DirectionalTrackingEnergyAdaptation;
            _directionalTrackingEnergyThresholdDb = options.DirectionalTrackingEnergyThresholdDb;
            _frequencyRasterHz = options.FrequencyRasterHz;
            _carrierOffsetHz = options.CarrierOffsetHz;
            if (options.LimitToIaruRegion1SsbRanges && _narrowbandMasks.Count != 0 && _history.Count != 0)
            {
                var sample = _history[^1];
                var spacing = (double)sample.Rate / sample.Fft;
                var margin = NarrowbandRangeMargin(options, spacing);
                _narrowbandMasks = _narrowbandMasks.Where(mask =>
                    IaruRegion1BandPlan.GetSsbRanges().Any(range =>
                        mask.FrequencyHz >= range.StartHz - margin
                        && mask.FrequencyHz <= range.EndHz + margin)).ToArray();
            }
            for (int i = 0; i < _detections.Count; i++)
            {
                var detection = _detections[i];
                _detections[i] = detection with
                {
                    FrequencyHz = OutputFrequency(detection.EstimatedFrequencyHz, detection.Mode),
                    EdgeConfirmation = trackingChanged ? null : detection.EdgeConfirmation,
                    EdgeUntrustedSinceUtc = trackingChanged ? null : detection.EdgeUntrustedSinceUtc
                };
            }
            if (now.HasValue)
                _detections.RemoveAll(d => now.Value - d.LastActivityUtc > TimeSpan.FromSeconds(options.HoldSeconds));
            SuppressTracks(options);
        }
    }

    private void SuppressTracks(SsbDetectorOptions options)
    {
        if (!options.SuppressionEnabled)
            return;
        var separation = MinimumSeparation(options);
        var kept = new List<SsbDetection>();
        foreach (var detection in _detections.OrderByDescending(d => d.LastActivityUtc)
            .ThenByDescending(d => d.MatchScore).ThenBy(d => d.EstimatedFrequencyHz))
            if (!kept.Any(d => Math.Abs(d.EstimatedFrequencyHz - detection.EstimatedFrequencyHz) < separation))
                kept.Add(detection);
        _detections.Clear();
        _detections.AddRange(kept);
    }

    /// <summary>Returns a detached, frequency-ordered snapshot; held detections expire on Process.</summary>
    internal IReadOnlyList<SsbDetection> GetSnapshot()
    {
        lock (_gate)
        {
            var result = _detections.GroupBy(d => d.FrequencyHz)
                .Select(group => group.OrderByDescending(d => d.MatchScore).First()).ToArray();
            Array.Sort(result, (a, b) => a.FrequencyHz.CompareTo(b.FrequencyHz));
            return Array.AsReadOnly(result);
        }
    }

    internal SsbDiagnosticProfile? GetProfile()
    {
        lock (_gate) return _profile;
    }

    internal IReadOnlyList<SsbNarrowbandMask> GetNarrowbandMasks() => _narrowbandMasks;

    private static double NarrowbandRangeMargin(SsbDetectorOptions options, double spacing) =>
        Settings.LocalNoiseRadiusHz + options.MaximumBandwidthHz + options.SmoothingHz
        + NarrowbandSettings.MaximumWidthHz + NarrowbandSettings.BackgroundDistanceHz + 2 * spacing;

    private void UpdateNarrowbandMasks(FtxSpectrumFrame frame, DateTime now, SsbDetectorOptions options)
    {
        var spacing = frame.BinSpacingHz;
        if (_narrowbandCenterHz != frame.CenterFrequencyHz)
        {
            _narrowbandMasks = Array.Empty<SsbNarrowbandMask>();
            _narrowbandCenterHz = frame.CenterFrequencyHz;
            _narrowbandSinceUtc = now;
        }
        if (spacing > NarrowbandSettings.MaximumWidthHz / NarrowbandSettings.MinimumBinsPerMaximumWidth)
        {
            _narrowbandMasks = Array.Empty<SsbNarrowbandMask>();
            return;
        }
        var cutoff = now - TimeSpan.FromSeconds(
            NarrowbandSettings.WindowSeconds + Settings.SampleInterval.TotalSeconds);
        if (_narrowbandSinceUtc is { } since && since > cutoff)
            cutoff = since;
        var sampleCount = 0;
        var firstTime = now;
        foreach (var sample in _history)
            if (sample.Center == frame.CenterFrequencyHz && sample.Time >= cutoff)
            {
                if (sampleCount++ == 0)
                    firstTime = sample.Time;
            }
        if (sampleCount < NarrowbandSettings.MinimumFrames
            || now - firstTime < TimeSpan.FromSeconds(NarrowbandSettings.MinimumCoverageSeconds))
        {
            _narrowbandMasks = _narrowbandMasks.Where(mask =>
                now - mask.LastConfirmedUtc <= TimeSpan.FromSeconds(options.ContinuousNarrowbandReleaseSeconds)).ToArray();
            return;
        }
        var count = frame.SpectrumData.Length;
        var distance = Math.Max(2, (int)Math.Ceiling(NarrowbandSettings.BackgroundDistanceHz / spacing));
        if (count <= 2 * distance + 2)
        {
            _narrowbandMasks = Array.Empty<SsbNarrowbandMask>();
            return;
        }
        if (_narrowbandHits.Length != count)
        {
            _narrowbandHits = new int[count];
            _narrowbandPresent = new bool[count];
        }
        var hits = _narrowbandHits;
        var present = _narrowbandPresent;
        Array.Clear(hits, 0, hits.Length);
        var firstCenter = frame.FirstBinCenterHz;
        var ranges = new List<(int Start, int End)>();
        var firstBin = distance + 1;
        var endBin = count - distance - 1;
        if (!options.LimitToIaruRegion1SsbRanges)
            ranges.Add((firstBin, endBin));
        else
        {
            var margin = NarrowbandRangeMargin(options, spacing);
            foreach (var range in IaruRegion1BandPlan.GetSsbRanges())
            {
                var startHz = range.StartHz - margin;
                var endHz = range.EndHz + margin;
                if (endHz < firstCenter + firstBin * spacing
                    || startHz > firstCenter + (endBin - 1) * spacing)
                    continue;
                var start = startHz <= firstCenter + firstBin * spacing ? firstBin
                    : (int)Math.Ceiling((startHz - firstCenter) / spacing);
                var end = endHz >= firstCenter + (endBin - 1) * spacing ? endBin
                    : (int)Math.Floor((endHz - firstCenter) / spacing) + 1;
                if (ranges.Count > 0 && start <= ranges[^1].End)
                    ranges[^1] = (ranges[^1].Start, Math.Max(ranges[^1].End, end));
                else
                    ranges.Add((start, end));
            }
        }
        var threshold = options.ContinuousNarrowbandMinimumProminenceDb * 255 / 128;
        foreach (var sample in _history)
        {
            if (sample.Center != frame.CenterFrequencyHz || sample.Time < cutoff)
                continue;
            Array.Clear(present, 0, present.Length);
            foreach (var (start, end) in ranges)
            {
                for (var i = start - 1; i <= end; i++)
                    present[i] = sample.Data[i] - sample.Data[i - distance] >= threshold
                        && sample.Data[i] - sample.Data[i + distance] >= threshold;
                for (var i = start; i < end; i++)
                    if (present[i - 1] || present[i] || present[i + 1])
                        hits[i]++;
            }
        }
        var detected = new List<SsbNarrowbandMask>();
        foreach (var (rangeStart, rangeEnd) in ranges)
        {
            for (var i = rangeStart; i < rangeEnd;)
            {
                if (hits[i] < sampleCount * options.ContinuousNarrowbandMinimumPresencePercent / 100)
                {
                    i++;
                    continue;
                }
                var start = i;
                var best = hits[i];
                while (++i < rangeEnd
                    && hits[i] >= sampleCount * options.ContinuousNarrowbandMinimumPresencePercent / 100)
                    best = Math.Max(best, hits[i]);
                var end = i - 1;
                if ((start == rangeStart && rangeStart != firstBin)
                    || (i == rangeEnd && rangeEnd != endBin))
                    continue;
                var width = Math.Max(spacing, (end - start - 1) * spacing);
                if (width > NarrowbandSettings.MaximumWidthHz)
                    continue;
                detected.Add(new SsbNarrowbandMask(firstCenter + (start + end) * spacing / 2,
                    width, best / (double)sampleCount,
                    firstCenter + start * spacing - spacing / 2,
                    firstCenter + end * spacing + spacing / 2, now) { GeometrySinceUtc = now });
            }
        }
        _narrowbandMasks = StabilizeNarrowbandMasks(_narrowbandMasks, detected, spacing, now,
            TimeSpan.FromSeconds(options.ContinuousNarrowbandReleaseSeconds));
    }

    internal static IReadOnlyList<SsbNarrowbandMask> StabilizeNarrowbandMasks(
        IReadOnlyList<SsbNarrowbandMask> previous, IReadOnlyList<SsbNarrowbandMask> detected,
        double spacing, DateTime now, TimeSpan release)
    {
        var sortedPrevious = new (double Start, double End, int Index)[previous.Count];
        var maximumFrequency = 0d;
        for (var i = 0; i < previous.Count; i++)
        {
            var old = previous[i];
            sortedPrevious[i] = (old.LastObservedStartHz ?? old.StartHz,
                old.LastObservedEndHz ?? old.EndHz, i);
            maximumFrequency = Math.Max(maximumFrequency, Math.Abs(old.FrequencyHz));
        }
        Array.Sort(sortedPrevious, (a, b) => a.Start.CompareTo(b.Start));
        var previousMaxEnd = new double[previous.Count];
        for (var i = 0; i < sortedPrevious.Length; i++)
            previousMaxEnd[i] = i == 0 ? sortedPrevious[i].End
                : Math.Max(previousMaxEnd[i - 1], sortedPrevious[i].End);

        var choices = new List<(int Old, double Gap, double Distance)>[detected.Count];
        var pairs = new List<(int Current, int Old, double Gap, double Distance)>();
        for (var currentIndex = 0; currentIndex < detected.Count; currentIndex++)
        {
            var current = detected[currentIndex];
            var padding = spacing + Math.Max(maximumFrequency, Math.Abs(current.FrequencyHz))
                * 4.440892098500626e-16 + spacing * 1e-12;
            var first = 0;
            var last = sortedPrevious.Length;
            while (first < last)
            {
                var middle = first + (last - first) / 2;
                if (previousMaxEnd[middle] < Math.BitDecrement(current.StartHz - padding))
                    first = middle + 1;
                else
                    last = middle;
            }
            var candidates = new List<(int Old, double Gap, double Distance)>();
            for (var i = first; i < sortedPrevious.Length
                && sortedPrevious[i].Start <= Math.BitIncrement(current.EndHz + padding); i++)
            {
                var range = sortedPrevious[i];
                var old = previous[range.Index];
                var gap = Math.Max(0, Math.Max(range.Start - current.EndHz, current.StartHz - range.End));
                var epsilon = Math.Max(Math.Abs(old.FrequencyHz), Math.Abs(current.FrequencyHz))
                    * 4.440892098500626e-16 + spacing * 1e-12;
                if (gap > spacing + epsilon)
                    continue;
                var distance = Math.Abs((range.Start + range.End) / 2 - current.FrequencyHz);
                candidates.Add((range.Index, gap, distance));
                pairs.Add((currentIndex, range.Index, gap, distance));
            }
            candidates.Sort((a, b) =>
            {
                var order = a.Gap.CompareTo(b.Gap);
                if (order == 0) order = a.Distance.CompareTo(b.Distance);
                return order != 0 ? order : a.Old.CompareTo(b.Old);
            });
            choices[currentIndex] = candidates;
        }
        var matchedPrevious = new int[previous.Count];
        var matchedDetected = new int[detected.Count];
        Array.Fill(matchedPrevious, -1);
        Array.Fill(matchedDetected, -1);

        // First preserve the nearest matches; augment only when needed to match another detection.
        pairs.Sort((a, b) =>
        {
            var order = a.Gap.CompareTo(b.Gap);
            if (order == 0) order = a.Distance.CompareTo(b.Distance);
            if (order == 0) order = a.Current.CompareTo(b.Current);
            return order != 0 ? order : a.Old.CompareTo(b.Old);
        });
        foreach (var pair in pairs)
        {
            if (matchedDetected[pair.Current] >= 0 || matchedPrevious[pair.Old] >= 0)
                continue;
            matchedDetected[pair.Current] = pair.Old;
            matchedPrevious[pair.Old] = pair.Current;
        }
        for (var current = 0; current < detected.Count; current++)
            if (matchedDetected[current] < 0)
                Match(current, new bool[previous.Count]);

        var result = new List<SsbNarrowbandMask>(detected.Count + previous.Count);
        for (var current = 0; current < detected.Count; current++)
        {
            var candidate = detected[current];
            var oldIndex = matchedDetected[current];
            if (oldIndex < 0)
            {
                result.Add(candidate with { GeometrySinceUtc = now,
                    LastObservedStartHz = candidate.StartHz, LastObservedEndHz = candidate.EndHz });
                continue;
            }
            var old = previous[oldIndex];
            var since = old.GeometrySinceUtc ?? old.LastConfirmedUtc;
            var epsilon = Math.Max(Math.Abs(old.FrequencyHz), Math.Abs(candidate.FrequencyHz))
                * 4.440892098500626e-16 + spacing * 1e-12;
            var smallChange = Math.Abs(candidate.StartHz - old.StartHz) <= spacing + epsilon
                && Math.Abs(candidate.EndHz - old.EndHz) <= spacing + epsilon;
            result.Add(now - since < NarrowbandSettings.GeometryHold || smallChange
                ? old with { Presence = candidate.Presence, LastConfirmedUtc = candidate.LastConfirmedUtc,
                    GeometrySinceUtc = since, LastObservedStartHz = candidate.StartHz,
                    LastObservedEndHz = candidate.EndHz }
                : candidate with { GeometrySinceUtc = now, LastObservedStartHz = candidate.StartHz,
                    LastObservedEndHz = candidate.EndHz });
        }
        var sortedDetected = new (double Start, double End)[detected.Count];
        for (var i = 0; i < detected.Count; i++)
            sortedDetected[i] = (detected[i].StartHz, detected[i].EndHz);
        Array.Sort(sortedDetected, (a, b) => a.Start.CompareTo(b.Start));
        var detectedMaxEnd = new double[detected.Count];
        for (var i = 0; i < sortedDetected.Length; i++)
            detectedMaxEnd[i] = i == 0 ? sortedDetected[i].End
                : Math.Max(detectedMaxEnd[i - 1], sortedDetected[i].End);
        for (var old = 0; old < previous.Count; old++)
            if (matchedPrevious[old] < 0 && now - previous[old].LastConfirmedUtc <= release
                && !Overlaps(previous[old].StartHz, previous[old].EndHz)
                && !Overlaps(previous[old].LastObservedStartHz ?? previous[old].StartHz,
                    previous[old].LastObservedEndHz ?? previous[old].EndHz))
                result.Add(previous[old]);
        var unique = new List<SsbNarrowbandMask>(result.Count);
        var indices = new Dictionary<(double, double), int>();
        foreach (var mask in result)
        {
            var key = (mask.StartHz, mask.EndHz);
            if (!indices.TryGetValue(key, out var index))
            {
                indices.Add(key, unique.Count);
                unique.Add(mask);
            }
            else if (mask.LastConfirmedUtc > unique[index].LastConfirmedUtc)
                unique[index] = mask;
        }
        return unique.ToArray();

        bool Overlaps(double start, double end)
        {
            var first = 0;
            var last = sortedDetected.Length;
            while (first < last)
            {
                var middle = first + (last - first) / 2;
                if (sortedDetected[middle].Start <= end)
                    first = middle + 1;
                else
                    last = middle;
            }
            return first > 0 && detectedMaxEnd[first - 1] >= start;
        }

        bool Match(int current, bool[] visited)
        {
            foreach (var choice in choices[current])
            {
                var old = choice.Old;
                if (visited[old])
                    continue;
                visited[old] = true;
                var other = matchedPrevious[old];
                if (other >= 0 && !Match(other, visited))
                    continue;
                matchedPrevious[old] = current;
                matchedDetected[current] = old;
                return true;
            }
            return false;
        }
    }

    internal static FtxSpectrumFrame ApplyNarrowbandMask(
        FtxSpectrumFrame frame, IReadOnlyList<SsbNarrowbandMask> masks)
    {
        if (masks.Count == 0)
            return frame;
        var values = (byte[])frame.SpectrumData.Clone();
        foreach (var mask in masks)
        {
            var start = Math.Max(1, (int)Math.Ceiling((mask.StartHz - frame.FirstBinCenterHz) / frame.BinSpacingHz));
            var end = Math.Min(values.Length - 2, (int)Math.Floor((mask.EndHz - frame.FirstBinCenterHz) / frame.BinSpacingHz));
            if (start > end)
                continue;
            var left = values[start - 1];
            var right = values[end + 1];
            for (var i = start; i <= end; i++)
                values[i] = (byte)Math.Clamp(Math.Round(left + (right - left) * (i - start + 1d) / (end - start + 2d)), 0, 255);
        }
        return frame with { SpectrumData = values };
    }

    private static void ApplyNarrowbandMask(double[] values, double firstCenter, double spacing,
        IReadOnlyList<SsbNarrowbandMask> masks)
    {
        foreach (var mask in masks)
        {
            var start = Math.Max(1, (int)Math.Ceiling((mask.StartHz - firstCenter) / spacing));
            var end = Math.Min(values.Length - 2, (int)Math.Floor((mask.EndHz - firstCenter) / spacing));
            if (start > end)
                continue;
            var left = values[start - 1];
            var right = values[end + 1];
            for (var i = start; i <= end; i++)
                values[i] = left + (right - left) * (i - start + 1d) / (end - start + 2d);
        }
    }

    private static SsbDiagnosticSample ToDiagnosticSample(Sample sample) =>
        new(sample.Time, sample.Data, sample.Valid, sample.Center, sample.Rate, sample.Fft, sample.Bins);

    internal DiagnosticState CaptureState() => new(
        Array.AsReadOnly(_history.Select(ToDiagnosticSample).ToArray()),
        Array.AsReadOnly(_detections.ToArray()), Array.AsReadOnly(_pendingEdges.ToArray()),
        _configuration is { } geometry ? new DiagnosticGeometry(geometry.Stream, geometry.Rate, geometry.Fft, geometry.Bins) : null,
        _mode, _lastTime, _lastSample, _lastAnalysis, _lastClassificationOptions, _lastSensitivity,
        _needsReclassification, _frequencyRasterHz, _carrierOffsetHz, _directionalTrackingEnabled, _directionalTrackingStrength)
    {
        NarrowbandMasks = _narrowbandMasks,
        DirectionalTrackingEnergyAdaptation = _directionalTrackingEnergyAdaptation,
        DirectionalTrackingEnergyThresholdDb = _directionalTrackingEnergyThresholdDb,
        NarrowbandCenterHz = _narrowbandCenterHz,
        NarrowbandSinceUtc = _narrowbandSinceUtc
    };

    internal void RestoreDiagnosticState(DiagnosticState state)
    {
        lock (_gate)
        {
            Clear();
            _history.AddRange(state.History.Select(s => new Sample(s.Time, s.Data, s.Valid, s.Center, s.Rate, s.Fft, s.Bins)));
            _detections.AddRange(state.Tracks);
            _pendingEdges.AddRange(state.Pending);
            _configuration = state.Geometry is { } g ? (g.Stream, g.Rate, g.Fft, g.Bins) : null;
            _mode = state.Mode;
            _lastTime = state.LastTime;
            _lastSample = state.LastSample;
            _lastAnalysis = state.LastAnalysis;
            _lastClassificationOptions = state.LastClassificationOptions;
            _lastSensitivity = state.LastSensitivity;
            _needsReclassification = state.NeedsReclassification;
            _frequencyRasterHz = state.FrequencyRasterHz;
            _carrierOffsetHz = state.CarrierOffsetHz;
            _directionalTrackingEnabled = state.DirectionalTrackingEnabled;
            _directionalTrackingStrength = state.DirectionalTrackingStrength;
            _directionalTrackingEnergyAdaptation = state.DirectionalTrackingEnergyAdaptation;
            _directionalTrackingEnergyThresholdDb = state.DirectionalTrackingEnergyThresholdDb;
            _narrowbandMasks = state.NarrowbandMasks ?? Array.Empty<SsbNarrowbandMask>();
            _narrowbandCenterHz = state.NarrowbandCenterHz;
            _narrowbandSinceUtc = state.NarrowbandSinceUtc;
        }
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

    internal static long RoundAbsoluteFrequency(double frequencyHz, int rasterHz) =>
        (long)(Math.Round(frequencyHz / (double)rasterHz, MidpointRounding.AwayFromZero) * rasterHz);

    internal void Reset() { lock (_gate) Clear(); }

    internal Func<double, double, bool>? CreateStationaryEmissionFilter(SsbDetectorOptions options)
    {
        lock (_gate)
        {
            if (!options.StationaryEmissionRejection || _history.Count == 0)
                return null;
            var latest = _history[^1];
            var frame = new FtxSpectrumFrame(0, 0, 0, 0, 0, latest.Center, latest.Rate,
                latest.Fft, latest.Data, true);
            var aligned = RemapHistoryForFrame(frame);
            return (start, end) => IsStationaryEmission(aligned, latest.Time, frame.FirstBinCenterHz,
                frame.BinSpacingHz, start, end, options);
        }
    }

    private List<Sample> RemapHistoryForFrame(FtxSpectrumFrame frame)
    {
        var aligned = new List<Sample>(_history.Count);
        var targetSpacing = (double)frame.SampleRateHz / frame.FftSize;
        var targetFirst = frame.FirstBinCenterHz;
        foreach (var old in _history)
        {
            if (old.Center == frame.CenterFrequencyHz && old.Rate == frame.SampleRateHz
                && old.Fft == frame.FftSize && old.Bins == frame.SpectrumData.Length)
            {
                aligned.Add(old);
                continue;
            }
            var oldSpacing = (double)old.Rate / old.Fft;
            var oldFirst = (double)old.Center - (old.Bins / 2) * oldSpacing;
            if (oldSpacing != targetSpacing || old.Bins != frame.SpectrumData.Length)
                throw new InvalidOperationException("Spectrum history geometry changed without a reset.");
            var remapped = new byte[frame.SpectrumData.Length];
            var valid = new bool[remapped.Length];
            for (int i = 0; i < remapped.Length; i++)
            {
                var frequency = targetFirst + i * targetSpacing;
                var oldIndex = (frequency - oldFirst) / oldSpacing;
                if (oldIndex < 0 || oldIndex > old.Bins - 1)
                    continue;
                var low = (int)Math.Floor(oldIndex);
                var fraction = oldIndex - low;
                var high = fraction < 1e-9 ? low : low + 1;
                if (high >= old.Bins || (old.Valid is not null && (!old.Valid[low] || !old.Valid[high])))
                    continue;
                var linear = LinearPowers[old.Data[low]] * (1 - fraction)
                    + LinearPowers[old.Data[high]] * fraction;
                var db = 10 * Math.Log10(linear);
                remapped[i] = (byte)Math.Clamp(Math.Round((db + 160) * 255 / 128), 0, 255);
                valid[i] = true;
            }
            aligned.Add(old with { Data = remapped, Valid = valid, Center = frame.CenterFrequencyHz,
                Rate = frame.SampleRateHz, Fft = frame.FftSize, Bins = frame.SpectrumData.Length });
        }
        return aligned;
    }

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
        _recoveryEdges = Array.Empty<SsbDetection>();
        _lastClassificationOptions = null;
        _lastSensitivity = null;
        _needsReclassification = false;
        _narrowbandMasks = Array.Empty<SsbNarrowbandMask>();
        _narrowbandCenterHz = 0;
        _narrowbandSinceUtc = null;
        _profile = null;
    }
}
