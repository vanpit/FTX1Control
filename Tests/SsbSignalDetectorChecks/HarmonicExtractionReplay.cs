using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;

namespace FTX1Control.Services;

internal sealed partial class HarmonicRfEvidence
{
    private static readonly bool TraceMap = Environment.GetEnvironmentVariable("HCE_V2_MAP") == "1";
    partial void ExportMap()
    {
        if (!TraceMap) return;
        var bins = Convert.ToBase64String(System.Runtime.InteropServices.MemoryMarshal.AsBytes(_map.AsSpan()));
        Console.WriteLine(FormattableString.Invariant($"map,{Anchor:R},{_sign},{_time/1e7-10:F5},{bins}"));
    }
}

// Linked into SsbSignalDetectorChecks only. No reference carrier or speech labels here.
internal sealed partial class HarmonicCarrierEstimator
{
    internal char ExtractionMode { get; set; }
    internal bool TimingOnly { get; set; }
    private readonly Dictionary<long, string> _windowRows = new();

    partial void ReplaySoftPeaks(ref bool soft) => soft = ExtractionMode == 'B';

    partial void ReplayFit(HarmonicTrackState track, SsbDetection detection, HarmonicSpectrum spectrum,
        ReadOnlySpan<double> power, double carrier, HarmonicAnalysisSettings settings, bool eligible,
        ReadOnlySpan<SpectralPeak> peaks, Span<HarmonicGrid> grids, ref int fits, long started)
    {
        if (ExtractionMode == 0) return;
        var sign = detection.Mode == SsbMode.Usb ? 1 : -1;
        fits = !eligible ? 0 : ExtractionMode switch
        {
            'B' when !DistributedEnergy(peaks) => 0,
            'A' or 'B' => _fitter.Fit(peaks, spectrum.BinHz, settings, grids),
            'C' or 'D' => SpectrumComb.Fit(power, spectrum, carrier, sign, detection, settings, grids, ExtractionMode == 'D'),
            _ => throw new ArgumentOutOfRangeException(nameof(ExtractionMode))
        };
        if (TimingOnly) return;
        var us = Stopwatch.GetElapsedTime(started).TotalMicroseconds;
        Record(track, spectrum, carrier, sign, peaks, grids[..fits], us);
    }

    // A single tone plus low-weight noise maxima must not become a comb.
    private static bool DistributedEnergy(ReadOnlySpan<SpectralPeak> peaks)
    {
        var count = 0;
        foreach (var peak in peaks)
            if (peak.Power >= .015) count++;
        return count >= 4;
    }

    private void Record(HarmonicTrackState track, HarmonicSpectrum spectrum, double carrier, int sign,
        ReadOnlySpan<SpectralPeak> peaks, ReadOnlySpan<HarmonicGrid> grids, double us)
    {
        var candidates = string.Join(";", grids.ToArray().Select(g =>
            FormattableString.Invariant($"{g.PitchHz:F6}:{carrier + sign*g.OffsetHz:F6}:{g.Quality:F4}")));
        var points = ExtractionMode != 'A' ? "" : string.Join(";", peaks.ToArray().Select(p =>
            FormattableString.Invariant($"{carrier + sign*p.OffsetHz:F4}:{p.Power:F6}")));
        _windowRows[track.Id] = FormattableString.Invariant(
            $"window,{ExtractionMode},{track.Id},{spectrum.Timestamp/1e7-10:F6},{spectrum.IndependentSeconds:F7},{us:F2},{candidates},{points}");
    }

    internal void WriteExtraction(HarmonicAnalysisResult report)
    {
        if (_windowRows.Remove(report.TrackId, out var row))
            Console.WriteLine(FormattableString.Invariant($"{row},{report.State},{report.OutputCarrierHz:F5}"));
    }
}
