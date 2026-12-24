using System;

namespace FTX1Control.Services;

internal readonly record struct HarmonicSpectrum(double FirstHz, double BinHz, double SampleRateHz,
    int FftSize, HarmonicSpectrumSource Source, long Timestamp, double InputSampleRateHz = 0)
{
    internal double IndependentSeconds => FftSize / SampleRateHz;
}

internal readonly record struct SpectralPeak(double OffsetHz, double Power, double SnrDb,
    double ProminenceDb, double WidthHz, double Weight);

internal readonly record struct SpectralFeatures(double Low, double Mid, double High, double LevelDb,
    double Tonality)
{
    internal double Distance(SpectralFeatures previous) =>
        (Math.Abs(Low - previous.Low) + Math.Abs(Mid - previous.Mid) + Math.Abs(High - previous.High)) / 2;
}

internal sealed class HarmonicPeakExtractor
{
    internal const int MaximumPeaks = 64;
    private const int MaximumSliceBins = 8192;
    private static readonly double[] BytePowers = CreateBytePowers();
    private readonly double[] _db = new double[MaximumSliceBins];
    private readonly double[] _sorted = new double[MaximumSliceBins];

    private static double[] CreateBytePowers()
    {
        var result = new double[256];
        for (var i = 0; i < result.Length; i++)
            result[i] = Math.Pow(10, i * (128d / 2550));
        return result;
    }

    internal int Extract(in HarmonicSpectrum spectrum, ReadOnlySpan<double> power, ReadOnlySpan<byte> native,
        double carrier, int sign, double bandStart, double bandEnd, HarmonicAnalysisSettings settings,
        Span<SpectralPeak> peaks, out SpectralFeatures features, out HarmonicReason reason, bool soft = false)
    {
        features = default;
        reason = HarmonicReason.OutsideSpectrum;
        var binHz = spectrum.BinHz;
        var length = power.IsEmpty ? native.Length : power.Length;
        var a = carrier + sign * (settings.SpeechLowHz - settings.SearchRadiusHz);
        var b = carrier + sign * (settings.SpeechHighHz + settings.SearchRadiusHz);
        var lower = Math.Min(a, b);
        var upper = Math.Max(a, b);
        // Reject clipped slices; treating a truncated passband as silence biases speech scoring.
        if (lower <= spectrum.FirstHz + 2 * binHz || upper >= spectrum.FirstHz + (length - 3) * binHz)
            return 0;
        var first = (int)Math.Ceiling((lower - spectrum.FirstHz) / binHz) - 2;
        var last = (int)Math.Floor((upper - spectrum.FirstHz) / binHz) + 2;
        var count = last - first + 1;
        if (count > _db.Length || count < 10)
            return 0;
        // The tracked band helps keep adjacent SSB channels and strong out-of-band tones out.
        var padding = Math.Max(2 * binHz, 90);
        var useBand = bandEnd - bandStart >= 1000;
        var low = useBand ? Math.Max(lower, bandStart - padding) : lower;
        var high = useBand ? Math.Min(upper, bandEnd + padding) : upper;
        if (high - low < 800)
            return 0;

        var finite = 0;
        var maximumDb = -300d;
        for (var i = 0; i < count; i++)
        {
            var value = power.IsEmpty ? BytePowers[native[first + i]] : power[first + i];
            var db = double.IsFinite(value) && value >= 0 ? 10 * Math.Log10(Math.Max(value, 1e-30)) : double.NaN;
            _db[i] = db;
            if (!double.IsFinite(db))
                continue;
            _sorted[finite++] = db;
            var hz = spectrum.FirstHz + (first + i) * binHz;
            if (hz >= low && hz <= high)
                maximumDb = Math.Max(maximumDb, db);
        }
        if (finite < count * 0.9)
            return 0;
        Array.Sort(_sorted, 0, finite);
        var floor = _sorted[finite / 4];
        reason = HarmonicReason.InsufficientHarmonics;
        var peakCount = 0;
        var broadLow = 0d;
        var broadMid = 0d;
        var broadHigh = 0d;
        double totalPower = 0, peakPower = 0, largestPeak = 0;
        var block = Math.Clamp((int)Math.Round(180 / binHz), 5, 64);
        Span<double> local = stackalloc double[64];
        for (var start = 2; start < count - 2; start += block)
        {
            var end = Math.Min(count - 2, start + block);
            _db.AsSpan(start, end - start).CopyTo(local);
            var sorted = local[..(end - start)];
            sorted.Sort();
            var background = sorted[sorted.Length / 4];
            if (!double.IsFinite(background))
                background = floor;
            var threshold = Math.Max(floor, background - 3) + settings.MinimumPeakSnrDb;
            for (var i = start; i < end; i++)
            {
                var hz = spectrum.FirstHz + (first + i) * binHz;
                if (hz < low || hz > high || !double.IsFinite(_db[i]))
                    continue;
                var center = _db[i];
                var amount = Math.Pow(10, (center - maximumDb) / 10);
                totalPower += amount;
                var portion = (hz - low) / (high - low);
                if (sign < 0)
                    portion = 1 - portion;
                if (portion < 1d / 3)
                    broadLow += amount;
                else if (portion < 2d / 3)
                    broadMid += amount;
                else
                    broadHigh += amount;

                if (center < threshold - (soft ? 3 : 0) || center < maximumDb - (soft ? 50 : 42)
                    || !(center > _db[i - 1] && center >= _db[i + 1])
                    || (center == _db[i + 1] && !(center > _db[i + 2])))
                    continue;
                if (!power.IsEmpty || native[first + i] < 255)
                {
                    var prominence = center - Math.Max(Math.Min(_db[i - 1], _db[i - 2]),
                        Math.Min(_db[i + 1], _db[i + 2]));
                    if (!(prominence >= (soft ? 1 : 2.5)) || !TryInterpolate(_db[i - 1], center, _db[i + 1], out var fraction))
                        continue;
                    var width = HalfPowerWidth(i, count);
                    if (width > (soft ? 5 : 3.8))
                        continue;
                    // Isolated Hann side lobes can be sharp and highly correlated. Reject peaks
                    // in the immediate skirt of a much stronger peak before voting on spacings.
                    var skirt = false;
                    for (var j = Math.Max(0, i - 6); j <= Math.Min(count - 1, i + 6); j++)
                        skirt |= _db[j] > center + 27;
                    if (skirt && !soft)
                        continue;
                    var snr = center - Math.Max(floor, background - 3);
                    var reliability = Math.Clamp((snr - 3) / 19, 0.1, 1)
                        * Math.Clamp(prominence / 9, 0.35, 1)
                        * Math.Clamp(Math.Sqrt(amount) * 3, 0.25, 1);
                    if (soft)
                        reliability *= (skirt ? .12 : 1) * Math.Clamp((center - threshold + 4) / 5, .15, 1)
                            * Math.Clamp(prominence / 4, .25, 1) * Math.Clamp(4.5 - width, .15, 1);
                    var offset = sign * (hz - carrier + fraction * binHz);
                    var integrated = Math.Min(1.7 * amount, amount
                        + Math.Pow(10, (_db[i - 1] - maximumDb) / 10)
                        + Math.Pow(10, (_db[i + 1] - maximumDb) / 10));
                    var peak = new SpectralPeak(offset, integrated, snr, prominence, width * binHz, reliability);
                    peakPower += integrated;
                    largestPeak = Math.Max(largestPeak, integrated);

                    if (peakCount < peaks.Length)
                    {
                        peaks[peakCount++] = peak;
                        continue;
                    }
                    var weakest = 0;
                    for (var j = 1; j < peaks.Length; j++)
                        if (peaks[j].Weight < peaks[weakest].Weight)
                            weakest = j;
                    if (reliability > peaks[weakest].Weight)
                        peaks[weakest] = peak;
                }
            }
        }

        if (totalPower > 0)
            features = new(broadLow / totalPower, broadMid / totalPower, broadHigh / totalPower,
                maximumDb - floor, Math.Min(1, largestPeak / totalPower));

        // Normalize integrated peak energy once, including energy outside the peaks in the denominator.
        if (totalPower > 0)
            for (var i = 0; i < peakCount; i++)
                peaks[i] = peaks[i] with { Power = peaks[i].Power / Math.Max(totalPower, peakPower) };
        return peakCount;
    }

    internal static bool TryInterpolate(double left, double center, double right, out double offset)
    {
        var curvature = left - 2 * center + right;
        offset = 0;
        if (!double.IsFinite(curvature) || curvature >= -0.5)
            return false;
        offset = 0.5 * (left - right) / curvature;
        return Math.Abs(offset) <= 0.5;
    }

    private double HalfPowerWidth(int i, int count) =>
        HalfPowerSide(i, count, -1) + HalfPowerSide(i, count, 1);

    private double HalfPowerSide(int i, int count, int sign)
    {
        var previous = _db[i];
        var half = previous - 3;
        for (var step = 1; step <= 3; step++)
        {
            var index = i + step * sign;
            if (index < 0 || index >= count || !double.IsFinite(_db[index]))
                break;
            var next = _db[index];
            if (next <= half)
                return step - 1 + (previous - half) / (previous - next);
            previous = next;
        }
        return 4;
    }
}

internal readonly record struct HarmonicGrid(double OffsetHz, double PitchHz, double Quality,
    double RmsHz, double WeightedRmsHz, double SigmaHz, double Coverage,
    double Energy, double FirstHz, double LastHz, int Count);

internal sealed class HarmonicGridFitter
{
    private const int HarmonicSlots = 112;
    private const int IndexOffset = 28;
    private const double PitchStep = 2;
    private const int MaximumSeeds = 8;
    private readonly double[] _votes = new double[308];
    private readonly int[] _matches = new int[HarmonicSlots];
    private readonly double[] _matchWeights = new double[HarmonicSlots];

    internal int Fit(ReadOnlySpan<SpectralPeak> peaks, double binHz, HarmonicAnalysisSettings settings,
        Span<HarmonicGrid> best)
    {
        if (peaks.Length < settings.MinimumHarmonics)
            return 0;
        var minimumPitch = Math.Max(settings.MinimumPitchHz, binHz * 2.5);
        var maximumPitch = settings.MaximumPitchHz;
        if (minimumPitch >= maximumPitch)
            return 0;
        Array.Clear(_votes);
        // All pairs vote, with diminishing influence for more widely separated harmonics.
        for (var i = 1; i < peaks.Length; i++)
        {
            for (var j = 0; j < i; j++)
            {
                var distance = Math.Abs(peaks[i].OffsetHz - peaks[j].OffsetHz);
                var first = Math.Max(1, (int)Math.Ceiling(distance / maximumPitch));
                var last = Math.Min(12, (int)Math.Floor(distance / minimumPitch));
                var weight = peaks[i].Weight * peaks[j].Weight;
                for (var order = first; order <= last; order++)
                {
                    var coordinate = distance / (order * PitchStep);
                    var bucket = (int)coordinate;
                    var fraction = coordinate - bucket;
                    var vote = weight / (1 + 0.16 * (order - 1));
                    _votes[bucket] += vote * (1 - fraction);
                    _votes[bucket + 1] += vote * fraction;
                }
            }
        }

        Span<int> anchors = stackalloc int[5];
        Span<double> anchorWeights = stackalloc double[5];
        anchors.Fill(-1);
        anchorWeights.Clear();
        for (var i = 0; i < peaks.Length; i++)
        {
            for (var j = 0; j < anchors.Length; j++)
            {
                if (peaks[i].Weight <= anchorWeights[j])
                    continue;
                anchors[j..^1].CopyTo(anchors[(j + 1)..]);
                anchorWeights[j..^1].CopyTo(anchorWeights[(j + 1)..]);
                anchors[j] = i;
                anchorWeights[j] = peaks[i].Weight;
                break;
            }
        }

        var count = 0;
        var low = (int)Math.Floor(minimumPitch / PitchStep);
        var high = (int)Math.Ceiling(maximumPitch / PitchStep);
        for (var seed = 0; seed < MaximumSeeds; seed++)
        {
            var winner = -1;
            var highestVote = 0d;
            for (var i = low; i <= high; i++)
            {
                var vote = _votes[i] + 0.6 * (_votes[i - 1] + _votes[i + 1]);
                if (vote > highestVote)
                {
                    highestVote = vote;
                    winner = i;
                }
            }
            if (winner < 0 || highestVote < 0.12)
                break;
            var pitch = Math.Clamp(winner * PitchStep, minimumPitch, maximumPitch);
            _votes.AsSpan(winner - 2, 5).Clear();

            var strongest = default(HarmonicGrid);
            for (var a = 0; a < anchors.Length && anchors[a] >= 0; a++)
            {
                var offset = Math.IEEERemainder(peaks[anchors[a]].OffsetHz, pitch);
                var grid = Refine(peaks, offset, pitch, binHz, minimumPitch, settings);
                if (grid.Quality > strongest.Quality)
                    strongest = grid;
            }
            if (strongest.Quality == 0)
                continue;
            for (var i = count - 1; i >= 0; i--)
            {
                if (Math.Abs(best[i].PitchHz - strongest.PitchHz) > Math.Max(5, strongest.PitchHz * 0.035))
                    continue;
                if (best[i].Quality >= strongest.Quality)
                {
                    strongest = default;
                    break;
                }
                best[(i + 1)..count].CopyTo(best[i..]);
                count--;
            }
            for (var i = 0; strongest.Quality > 0 && i < best.Length; i++)
            {
                if (i < count && strongest.Quality <= best[i].Quality)
                    continue;
                count = Math.Min(count + 1, best.Length);
                best[i..(count - 1)].CopyTo(best[(i + 1)..count]);
                best[i] = strongest;
                break;
            }
        }
        return count;
    }

    private HarmonicGrid Refine(ReadOnlySpan<SpectralPeak> peaks, double offset, double pitch,
        double binHz, double minimumPitch, HarmonicAnalysisSettings settings)
    {
        var sigmaFloor = Math.Max(1.2, binHz * 0.16);
        var baseTolerance = Math.Max(settings.FitToleranceHz, binHz * 0.55);
        for (var iteration = 0; iteration < 3; iteration++)
        {
            var tolerance = Math.Min(pitch * 0.21, baseTolerance) * (iteration == 0 ? 1.25 : 1);
            Array.Clear(_matchWeights);
            for (var i = 0; i < peaks.Length; i++)
            {
                var index = (int)Math.Round((peaks[i].OffsetHz - offset) / pitch);
                var slot = index + IndexOffset;
                if ((uint)slot >= HarmonicSlots)
                    continue;
                var residual = Math.Abs(peaks[i].OffsetHz - offset - index * pitch);
                if (residual >= tolerance)
                    continue;
                var weight = peaks[i].Weight * Math.Min(1, (tolerance * 0.48) / Math.Max(residual, 0.01));
                if (weight <= _matchWeights[slot])
                    continue;
                _matches[slot] = i;
                _matchWeights[slot] = weight;
            }
            double w = 0, wx = 0, wy = 0, wxx = 0, wxy = 0;
            double first = double.PositiveInfinity, last = double.NegativeInfinity, energy = 0;
            var count = 0;
            var minimumIndex = 0;
            var maximumIndex = 0;
            for (var slot = 0; slot < HarmonicSlots; slot++)
            {
                var weight = _matchWeights[slot];
                if (weight == 0)
                    continue;
                var x = slot - IndexOffset;
                var peak = peaks[_matches[slot]];
                var y = peak.OffsetHz;
                w += weight;
                wx += weight * x;
                wy += weight * y;
                wxx += weight * x * x;
                wxy += weight * x * y;
                energy += peak.Power;
                if (count++ == 0)
                {
                    first = y;
                    minimumIndex = x;
                }
                last = y;
                maximumIndex = x;
            }
            var variance = wxx - wx * wx / Math.Max(w, 1e-9);
            if (count < settings.MinimumHarmonics || last - first < 600 || variance <= 0)
                return default;
            var fittedPitch = (wxy - wx * wy / w) / variance;
            if (fittedPitch < minimumPitch - 1 || fittedPitch > settings.MaximumPitchHz + 1
                || Math.Abs(fittedPitch - pitch) > Math.Max(5, pitch * 0.065))
                return default;
            pitch = fittedPitch;
            offset = (wy - pitch * wx) / w;
            if (iteration < 2)
                continue;

            double squares = 0, weightedSquares = 0, snr = 0;
            for (var slot = 0; slot < HarmonicSlots; slot++)
            {
                if (_matchWeights[slot] == 0)
                    continue;
                var peak = peaks[_matches[slot]];
                var residual = peak.OffsetHz - offset - (slot - IndexOffset) * pitch;
                squares += residual * residual;
                weightedSquares += _matchWeights[slot] * residual * residual;
                snr += peak.SnrDb;
            }
            var rms = Math.Sqrt(squares / count);
            var weightedRms = Math.Sqrt(weightedSquares / w);
            var coverage = count / (double)(maximumIndex - minimumIndex + 1);
            var regularity = Math.Exp(-Math.Pow(weightedRms / Math.Max(sigmaFloor * 1.8, tolerance * 0.46), 2));
            var support = Math.Min(1, count / 9d) * 0.55 + Math.Min(1, (last - first) / 1700) * 0.45;
            var quality = regularity * (0.32 * coverage + 0.25 * Math.Sqrt(Math.Min(1, energy))
                + 0.25 * support + 0.18 * Math.Clamp(snr / count / 20, 0, 1));
            // Random local maxima can be fitted after searching many phases/pitches.
            // Demand line energy beyond the comb's approximate chance occupancy.
            var chanceOccupancy = Math.Min(0.35, 2 * tolerance / pitch);
            if (quality < 0.44 || coverage < 0.28 || energy < Math.Max(0.24, chanceOccupancy + 0.07))
                return default;
            // Phase is represented near the centre of its observed harmonics. Extrapolation
            // to each alias is accounted for separately by the accumulator.
            return new(offset, pitch, quality, rms, weightedRms, Math.Max(sigmaFloor, weightedRms),
                coverage, energy, first, last, count);
        }
        return default;
    }
}
