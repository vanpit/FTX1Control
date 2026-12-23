using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Tasks;

namespace FTX1Control.Services;

public sealed record SsbDiagnosticLayers
{
    public bool LiveFft { get; init; }
    public bool Aggregated { get; init; }
    public bool Smoothed { get; init; }
    public bool MatchScore { get; init; } = true;
    public bool Leakage { get; init; }
    public bool EdgeScore { get; init; }
    public bool Accepted { get; init; } = true;
    public bool BeforeSelection { get; init; }
    public bool ClassificationRejected { get; init; } = true;
    public bool NmsRejected { get; init; } = true;
    public bool StabilizationBlocked { get; init; }
    public bool Tracks { get; init; }
    public bool Regions { get; init; }
    public bool Tooltip { get; init; }
    public bool Legend { get; init; }
    public bool NoiseFloor { get; init; }
    public bool EnergyRegions { get; init; }
    public bool NoiseRelativeEdgeContrast { get; init; }
    public bool ContextualMatchScore { get; init; }
    public bool ContextualCandidates { get; init; }
    public bool ContextualAccepted { get; init; }
    public bool LevelScore { get; init; }
    public bool EffectiveLevelScore { get; init; }
    public bool ShapeConfidence { get; init; }
    public bool OnsetScore { get; init; }
    public bool OccupiedScore { get; init; }
    public bool AsymmetryScore { get; init; }
    public bool TrendScore { get; init; }
    public bool ReturnScore { get; init; }
    public bool BaselineMatchScore { get; init; }
    public bool TemporalScore { get; init; }
    public bool TemporalPeakScore { get; init; }
    public bool TemporalConfidence { get; init; }
    public bool TemporalFrequencyStability { get; init; }
    public bool TemporalMatchScore { get; init; }
    public bool TemporalConfirmations { get; init; }
    public bool TemporalCandidates { get; init; }
    public bool TemporalRejected { get; init; }
    public bool TemporalAccepted { get; init; }
    public bool TemporalDetections { get; init; }
}

internal enum SsbCandidateStatus
{
    NotLocalMaximum, ClassificationRejected, NmsRejected, StabilizationBlocked, Accepted,
    TemporalPotential, TemporalRejected, TemporalNmsRejected, TemporalAccepted
}

internal sealed record SsbDiagnosticMeasurement(string Name, double Value, string Comparison, double Threshold, bool Passed);
internal sealed record SsbAnalysisRegion(string Role, double StartHz, double EndHz);
internal sealed class SsbDiagnosticValues(SsbDiagnosticValues.Schema schema, double[] values)
    : IReadOnlyDictionary<string, double>
{
    internal sealed class Schema(params string[] names)
    {
        internal readonly IReadOnlyList<string> Names = Array.AsReadOnly(names);
        internal readonly Dictionary<string, int> Indices = CreateIndices(names);

        private static Dictionary<string, int> CreateIndices(string[] names)
        {
            var result = new Dictionary<string, int>(names.Length, StringComparer.Ordinal);
            for (var index = 0; index < names.Length; index++)
                result.Add(names[index], index);
            return result;
        }
    }

    public int Count => values.Length;
    public IEnumerable<string> Keys => schema.Names;
    public IEnumerable<double> Values => values;
    public double this[string key] => values[schema.Indices[key]];
    public bool ContainsKey(string key) => schema.Indices.ContainsKey(key);
    public bool TryGetValue(string key, out double value)
    {
        if (schema.Indices.TryGetValue(key, out var index))
        {
            value = values[index];
            return true;
        }
        value = default;
        return false;
    }
    public IEnumerator<KeyValuePair<string, double>> GetEnumerator()
    {
        for (var index = 0; index < values.Length; index++)
            yield return new KeyValuePair<string, double>(schema.Names[index], values[index]);
    }
    System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
}

internal sealed record SsbCandidateDiagnostics(
    double EdgeHz, SsbMode Mode, double Score, IReadOnlyDictionary<string, double> Components,
    IReadOnlyList<SsbDiagnosticMeasurement> Measurements, IReadOnlyList<SsbAnalysisRegion> Regions)
{
    public bool BeforeSelection { get; init; }
    public SsbCandidateStatus Status { get; init; }
    public string Reason { get; init; } = "";
    public double? ConflictHz { get; init; }
    public SsbDetection? TrackBefore { get; init; }
    public SsbDetection? TrackAfter { get; init; }
    public SsbEdgeConfirmation? Confirmation { get; init; }
    public string? StabilizationReason { get; init; }
    public IReadOnlyList<SsbDiagnosticMeasurement>? StabilizationMeasurements { get; init; }
    public IReadOnlyList<SsbDiagnosticMeasurement>? LiveActivityMeasurements { get; init; }
    public bool? PreviousEdgeEligible { get; init; }
    public double? PreviousEdgeScore { get; init; }
    public IReadOnlyDictionary<string, double>? ConflictMetrics { get; init; }
    public bool IsTemporal { get; init; }
    public SsbDetectionMatch? CombinationMatch { get; init; }
}

internal sealed record SsbDiagnosticSample(DateTime Time, byte[] Data, bool[]? Valid,
    ulong Center, uint Rate, ushort Fft, int Bins);
internal sealed record SsbDiagnosticSnapshot(
    int FormatVersion, string ApplicationVersion, DateTime AnalysisUtc, SsbMode Mode, int Sensitivity,
    SsbDetectorOptions Options, FtxSpectrumFrame Frame, double FirstBinCenterHz, double BinSpacingHz,
    IReadOnlyList<SsbDiagnosticSample> AlignedHistory, IReadOnlyList<double> LiveDbFs,
    IReadOnlyList<double> AggregatedDbFs, IReadOnlyList<double> SmoothedDbFs,
    IReadOnlyList<double> LiveSmoothedDbFs, IReadOnlyList<bool> Valid,
    IReadOnlyList<SsbCandidateDiagnostics> Candidates,
    SsbSignalDetector.DiagnosticState Before, SsbSignalDetector.DiagnosticState After)
{
    public double? ViewportCenterHz { get; init; }
    public double? ViewportWidthHz { get; init; }
    public bool PresentationFrozen { get; init; }
    public IReadOnlyList<HarmonicAnalysisResult>? HarmonicResults { get; init; }
    public IReadOnlyList<SsbDiagnosticPoint> ScoreCurve { get; init; } = Array.Empty<SsbDiagnosticPoint>();
    public IReadOnlyList<SsbTrackDiagnostic> TrackingEvents { get; init; } = Array.Empty<SsbTrackDiagnostic>();
    public SsbTemporalOptions? TemporalOptions { get; init; }
    public IReadOnlyList<SsbTemporalFrame> TemporalHistory { get; init; } = Array.Empty<SsbTemporalFrame>();
    public IReadOnlyList<SsbCandidateDiagnostics> TemporalCandidates { get; init; } =
        Array.Empty<SsbCandidateDiagnostics>();
    public SsbTemporalDiagnosticsSnapshot? TemporalStatistics { get; init; }
    public IReadOnlyList<SsbDetectionMatch> CombinationMatches { get; init; } = Array.Empty<SsbDetectionMatch>();
    public IReadOnlyList<SsbNarrowbandMask> NarrowbandMasks { get; init; } =
        Array.Empty<SsbNarrowbandMask>();
}

internal sealed class SsbDiagnosticPresentation
{
    public SsbDiagnosticProfile? Profile { get; private set; }
    public double CenterHz { get; private set; }
    public double WidthHz { get; private set; }
    public bool Frozen { get; private set; }

    public void Update(SsbDiagnosticProfile? profile, double centerHz, double widthHz)
    {
        if (Frozen)
            return;
        Profile = profile;
        CenterHz = centerHz;
        WidthHz = widthHz;
    }

    public bool Freeze()
    {
        if (Profile?.Snapshot is null)
            return false;
        Frozen = true;
        return true;
    }

    public void Resume() => Frozen = false;
}

internal static class SsbDiagnosticExport
{
    internal static readonly JsonSerializerOptions JsonOptions = new()
    {
        NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals,
        Converters = { new JsonStringEnumConverter() }
    };

    internal static string ApplicationVersion { get; } =
        typeof(SsbSignalDetector).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
        + " / " + GetBuildNumber();

    private static string? GetBuildNumber()
    {
        foreach (var attribute in typeof(SsbSignalDetector).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>())
            if (attribute.Key == "BuildNumber")
                return attribute.Value;
        return typeof(SsbSignalDetector).Assembly.GetName().Version?.ToString();
    }

    internal static async Task SaveAsync(string path, SsbDiagnosticSnapshot snapshot)
    {
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write,
                FileShare.None, 65536, useAsync: true))
                await JsonSerializer.SerializeAsync(stream, snapshot, JsonOptions).ConfigureAwait(false);
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            try
            {
                if (File.Exists(temporary))
                    File.Delete(temporary);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                Trace.TraceWarning($"Unable to remove temporary SSB diagnostic snapshot: {exception.Message}");
            }
        }
    }
}
