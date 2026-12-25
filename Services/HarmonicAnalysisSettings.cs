using System;
using System.Globalization;

namespace FTX1Control.Services;

internal sealed record HarmonicAnalysisSettings
{
    public bool Enabled { get; init; } = true;
    public bool CorrectCarrier { get; init; } = true;
    public int SearchRadiusHz { get; init; } = 500;
    public int MinimumPitchHz { get; init; } = 65;
    public int MaximumPitchHz { get; init; } = 450;
    public int MinimumHarmonics { get; init; } = 5;
    public double WindowSeconds { get; init; } = 3;
    public int MinimumCarrierConfidence { get; init; } = 70;
    public int HoldSeconds { get; init; } = 5;
    public int SpeechLowHz { get; init; } = 300;
    public int SpeechHighHz { get; init; } = 2900;
    public int MinimumPeakSnrDb { get; init; } = 6;
    public int FitToleranceHz { get; init; } = 15;
    public int MinimumObservationMilliseconds { get; init; } = 1500;
    public int MinimumPitchSpreadHz { get; init; } = 25;
    public int AnalysesPerSecond { get; init; } = 10;
    public bool FilterSpeech { get; init; }
    public int MinimumSpeechConfidence { get; init; } = 60;

    internal HarmonicAnalysisSettings Normalize()
    {
        var analysesPerSecond = Math.Clamp(AnalysesPerSecond, 2, 30);
        var window = double.IsFinite(WindowSeconds)
            ? Math.Clamp(WindowSeconds, MinimumWindowFor(analysesPerSecond), 8) : 3;
        return this with
        {
            SearchRadiusHz = Math.Clamp(SearchRadiusHz, 100, 1000),
            MinimumPitchHz = Math.Clamp(MinimumPitchHz, 50, 120),
            MaximumPitchHz = Math.Clamp(MaximumPitchHz, 250, 600),
            MinimumHarmonics = Math.Clamp(MinimumHarmonics, 3, 12),
            WindowSeconds = window,
            MinimumCarrierConfidence = Math.Clamp(MinimumCarrierConfidence, 40, 95),
            HoldSeconds = Math.Clamp(HoldSeconds, 1, 10),
            SpeechLowHz = Math.Clamp(SpeechLowHz, 100, 600),
            SpeechHighHz = Math.Clamp(SpeechHighHz, 2000, 3500),
            MinimumPeakSnrDb = Math.Clamp(MinimumPeakSnrDb, 3, 20),
            FitToleranceHz = Math.Clamp(FitToleranceHz, 5, 40),
            MinimumObservationMilliseconds = Math.Clamp(MinimumObservationMilliseconds, 500,
                Math.Min(3000, (int)Math.Round(window * 1000))),
            MinimumPitchSpreadHz = Math.Clamp(MinimumPitchSpreadHz, 5, 80),
            AnalysesPerSecond = analysesPerSecond,
            MinimumSpeechConfidence = Math.Clamp(MinimumSpeechConfidence, 0, 100)
        };
    }

    // Leave enough room for four independent frames with scheduling jitter.
    internal static double MinimumWindowFor(int analysesPerSecond) =>
        Math.Max(1, Math.Ceiling(8d / analysesPerSecond) / 2);

    // Output-only controls do not invalidate spectral evidence.
    internal HarmonicAnalysisSettings EvidenceSettings => this with
    {
        CorrectCarrier = true, FilterSpeech = false, MinimumSpeechConfidence = 60,
        MinimumCarrierConfidence = 70, HoldSeconds = 5
    };
}

// Offline ablations never enter persisted receiver settings.
internal sealed record HarmonicV2Policy(int MemorySeconds = 12, bool Projection = true,
    bool FixedBand = true, bool FullBand = false, bool Partial = true, bool Weighted = true,
    bool Prior = false, bool DivideAliases = false, bool CheckAliases = true, bool Maintenance = true,
    int PaddingHz = 0, bool ToneGuard = true);

// Separate from user preferences so replay variants cannot change saved settings.
internal sealed record HarmonicEvidencePolicy(
    double MinimumLevelDb = 15,
    double MinimumDominance = 0.34,
    double MinimumConsensus = 0.72,
    int ZoomSampleRateHz = 0,
    bool AlternateWithRaw = false,
    bool AdaptiveZoom = false,
    bool RecencyWeightedConsensus = false,
    bool QualityWeightedVotes = false,
    bool TrimIsolatedWeakOutlier = false,
    bool StationaryRf = false,
    Action<long, long, double, HarmonicGrid, double?, double?>? TraceRf = null,
    HarmonicV2Policy? V2 = null)
{
    internal static HarmonicEvidencePolicy Baseline { get; } = new();
    internal static HarmonicEvidencePolicy Version2 { get; } = new(V2: new());
    internal static HarmonicEvidencePolicy ShortWindow { get; } = new(
        ZoomSampleRateHz: 21_333, AdaptiveZoom: true);

    internal static HarmonicEvidencePolicy Stationary { get; } = new(
        StationaryRf: true, MinimumDominance: .20, MinimumConsensus: .55);

    // Explicit V1 overrides all other switches. Keep V2 for existing launch scripts.
    internal static HarmonicEvidencePolicy Default { get; } =
        Environment.GetEnvironmentVariable("FTX1_HCE_V1") == "1" ? Baseline :
        Environment.GetEnvironmentVariable("FTX1_HCE_V2") == "1" ? Version2 :
        Environment.GetEnvironmentVariable("FTX1_HCE_RF_TRACK") == "1" ? Stationary :
        Environment.GetEnvironmentVariable("FTX1_HCE_SHORT_WINDOW") == "1" ? ShortWindow : Version2;
}

internal enum HarmonicLockState { Acquiring, Locked, Hold, Fallback, Candidate }
internal enum SpeechFilterState { Unknown, Accepted, Rejected }
internal enum HarmonicReason
{
    GatheringData, NoFreshSpectrum, InsufficientResolution, OutsideSpectrum,
    InsufficientHarmonics, InsufficientPitchVariation, AmbiguousCarrier,
    InsufficientConfidence, HoldingLastCarrier, HoldExpired, None, SpectrumUnavailable, InsufficientSignalLevel, OutsideSearchRange,
    WeakSupport, MovingAlias, RivalTooClose, NoCurrentSupport, Confirming, ConflictingCarrier, CentralTone
}

internal enum HarmonicSpectrumSource { None, NativeUdpFft, SdrConnectApiSpectrum, SdrConnectIqFft, LocalIqFft }

// Small enough to publish independently of the diagnostic profile.
internal readonly record struct SsbHarmonicEstimate(double? CarrierHz, HarmonicLockState State,
    double Confidence, HarmonicReason Reason, HarmonicSpectrumSource SpectrumSource, double BinSpacingHz);

internal readonly record struct HarmonicAnalysisResult(
    long TrackId, SsbMode Mode, double OriginalCarrierHz, double? EstimatedCarrierHz,
    double OutputCarrierHz, long? QuantizedCarrierHz, bool UsesHarmonicCarrier,
    double CarrierConfidence, double? SpeechConfidence, bool SpeechFilterEnabled,
    double? CarrierUncertaintyHz, HarmonicLockState State, SpeechFilterState Filter, HarmonicReason Reason,
    double BinSpacingHz, double SampleRateHz, double InputSampleRateHz, HarmonicSpectrumSource Source,
    int PeakCount, int Harmonics, double? FitRmsHz, double? WeightedFitRmsHz, double? Coverage,
    double? HarmonicEnergy, double? PitchHz, double PitchSpreadHz, int ValidFrames, double ObservedSeconds,
    double? SecondCarrierHz, double? SecondPitchHz, double? ThirdPitchHz, double AnalysisMilliseconds,
    long BudgetSkippedFrames, double Dominance, double Consensus, double FoldedPitchSpreadHz, double PhaseAlias)
{
    internal double? CandidateHz { get; init; }
    internal double Evidence { get; init; }
    internal int AcceptedFrames { get; init; }
    internal int RejectedFrames { get; init; }
    internal double? ConfirmationAge { get; init; }
    internal long AnalysisTicks { get; init; }

    internal string Format() => FormattableString.Invariant(
        $"HCE #{TrackId} {Mode} · {State.ToString().ToUpperInvariant()} · {Reason}\n") +
        FormattableString.Invariant(
        $"RF: {OriginalCarrierHz:F2} → {Measure(EstimatedCarrierHz, "F2")} Hz (Δ {Measure(EstimatedCarrierHz - OriginalCarrierHz, "+0.00;-0.00;0.00")}); output {OutputCarrierHz:F2} → {Measure(QuantizedCarrierHz, "F0")} Hz\n") +
        FormattableString.Invariant(
        $"Carrier: {CarrierConfidence:F0}%; uncertainty ±{Measure(CarrierUncertaintyHz, "F2")} Hz; competing RF {Measure(SecondCarrierHz, "F2")} Hz; dominance {Dominance:P0}, agreement {Consensus:P0}\n") +
        FormattableString.Invariant(
        $"Speech: {Measure(SpeechConfidence, "F0")}%; filter: {(SpeechFilterEnabled ? Filter.ToString() : "Off")}{(Filter == SpeechFilterState.Rejected ? " (sustained score below threshold)" : "")}\n") +
        FormattableString.Invariant(
        $"F0: {Measure(PitchHz, "F1")} Hz (spread {PitchSpreadHz:F1}, octave-folded {FoldedPitchSpreadHz:F1}; alternatives {Measure(SecondPitchHz, "F1")}, {Measure(ThirdPitchHz, "F1")}); phase alias {PhaseAlias:P0}; {PeakCount} peaks, {Harmonics} harmonics\n") +
        FormattableString.Invariant(
        $"Fit RMS {Measure(FitRmsHz, "F1")} / weighted {Measure(WeightedFitRmsHz, "F1")} Hz; coverage {Measure(Coverage, "P0")}; harmonic energy {Measure(HarmonicEnergy, "P0")}; {ValidFrames} independent fits / {ObservedSeconds:F2} s\n") +
        FormattableString.Invariant(
        $"{Source}: FFT {SampleRateHz:F0} S/s (input {InputSampleRateHz:F0} S/s), {BinSpacingHz:F2} Hz/bin; ")
        + FormattableString.Invariant($"analysis {AnalysisMilliseconds:F3} ms; {BudgetSkippedFrames} skipped by budget")
        + (AcceptedFrames + RejectedFrames == 0 ? "" : FormattableString.Invariant(
            $"\nV2: candidate {Measure(CandidateHz, "F2")} Hz; evidence {Evidence:F2}; fits {AcceptedFrames}/{AcceptedFrames + RejectedFrames}; last confirmation {Measure(ConfirmationAge, "F2")} s ago"));

    private static string Measure(double? value, string format) =>
        value?.ToString(format, CultureInfo.InvariantCulture) ?? "—";
}
