using System;
using System.Numerics;


namespace FTX1Control.Services;

// Shared by HCE Audio (projection) and offline replay. Both variants consume a dense, sideband-oriented power slice;
// neither requires a single accepted SpectralPeak.
internal static class SpectrumComb
{
    internal static int Fit(ReadOnlySpan<double> power, HarmonicSpectrum spectrum, double carrier,
        int sign, SsbDetection detection, HarmonicAnalysisSettings settings, Span<HarmonicGrid> result, bool acf,
        bool configuredBand = false)
    {
        if (power.IsEmpty) return 0;
        var bin = spectrum.BinHz;
        var start = Math.Min(detection.BandStartFrequencyHz, detection.BandEndFrequencyHz) - 90;
        var end = Math.Max(detection.BandStartFrequencyHz, detection.BandEndFrequencyHz) + 90;
        var low = Math.Max(configuredBand ? settings.SpeechLowHz - settings.SearchRadiusHz : -200,
            sign * ((sign > 0 ? start : end) - carrier));
        var high = Math.Min(configuredBand ? settings.SpeechHighHz + settings.SearchRadiusHz : 3400,
            sign * ((sign > 0 ? end : start) - carrier));
        var first = (int)Math.Round((carrier + sign * low - spectrum.FirstHz) / bin);
        var length = (int)((high - low) / bin);
        if (length is < 40 or > 512 || (uint)first >= power.Length ||
            (uint)(first + sign * (length - 1)) >= power.Length) return 0;
        low = sign * (spectrum.FirstHz + first * bin - carrier);
        Span<double> db = stackalloc double[length];
        Span<double> weights = stackalloc double[length];
        Span<double> sorted = stackalloc double[length];
        double sum = 0;
        for (var i = 0; i < length; i++)
        {
            var powerBin = power[first + sign * i];
            sum += powerBin;
            db[i] = 10 * Math.Log10(Math.Max(powerBin, 1e-30));
        }
        if (!(sum > 0)) return 0;
        db.CopyTo(sorted);
        sorted.Sort();
        var floor = sorted[length / 4];
        // Local envelope subtraction, clipped influence of a narrow blocker.
        var radius = Math.Clamp((int)Math.Round(130 / bin), 3, 32);
        double total = 0;
        for (var i = 0; i < length; i++)
        {
            var from = Math.Max(0, i - radius);
            var to = Math.Min(length, i + radius + 1);
            double local = 0;
            for (var j = from; j < to; j++) local += db[j];
            var excess = db[i] - Math.Max(floor + (configuredBand ? settings.MinimumPeakSnrDb - 2 : 4),
                local / (to - from) + 1);
            var w = Math.Clamp(excess / 16, 0, 1);
            weights[i] = w * w;
            total += weights[i];
        }
        if (total < 1) return 0;
        var min = Math.Max(settings.MinimumPitchHz, bin * 2.5);
        var max = settings.MaximumPitchHz;
        Span<double> scores = stackalloc double[601];
        scores.Clear();
        if (acf)
        {
            // Whitened spectrum autocorrelation. Require recurrence at the first
            // lag; additional lags alone would favor half-pitch candidates.
            Span<double> corr = stackalloc double[length];
            corr.Clear();
            for (var lag = 1; lag <= Math.Min(length-1, 3*max/bin+1); lag++)
                for (var j = lag; j < length; j++)
                    corr[lag] += weights[j] * weights[j-lag];
            for (var p = (int)Math.Ceiling(min); p <= max; p++)
                scores[p] = Sample(corr,p/bin) + .55*Sample(corr,2*p/bin) + .35*Sample(corr,3*p/bin);
        }
        else
        {
            // Magnitude of the first Fourier coefficient of the folded spectrum:
            // a cosine comb with unknown phase. Every bin contributes once.
            var p = (int)Math.Ceiling(min);
            if (configuredBand && Vector.IsHardwareAccelerated)
                p = RankParallel(weights, bin, p, max, scores);
            for (; p <= max; p += 2)
                scores[p] = MagnitudeSquared(weights, bin, p);
        }
        var count = 0;
        for (var trial = 0; trial < 8; trial++)
        {
            var best = 0;
            for (var p = (int)Math.Ceiling(min); p <= max; p++)
                if (scores[p] > scores[best]) best = p;
            if (best == 0) break;
            var gap = Math.Max(5, best/20);
            scores[Math.Max(0,best-gap)..Math.Min(scores.Length,best+gap+1)].Clear();
            var pitch = (double)best;
            var strength = Project(weights, bin, pitch, out var phase);
            if (strength < .18 * total) continue;
            var offset = low + phase;
            var grid = Refine(weights, power, first, sign, low, bin, offset, pitch, sum, settings, configuredBand);
            if (grid.Quality == 0) continue;
            var pos = 0;
            while (pos < count && result[pos].Quality >= grid.Quality) pos++;
            var duplicate = 0;
            while (duplicate < count && Math.Abs(result[duplicate].PitchHz-grid.PitchHz) > .04*grid.PitchHz)
                duplicate++;
            if (duplicate < pos || pos >= result.Length) continue;
            if (duplicate < count)
            {
                result[(duplicate+1)..count].CopyTo(result[duplicate..]);
                count--;
            }
            count = Math.Min(count+1, result.Length);
            result[pos..(count-1)].CopyTo(result[(pos+1)..count]);
            result[pos] = grid;
        }
        return count;
    }

    private static double Sample(ReadOnlySpan<double> x, double index)
    {
        var i = (int)index;
        return i+1 >= x.Length ? 0 : x[i]+(index-i)*(x[i+1]-x[i]);
    }

    // Independent Goertzel recurrences, one pitch per lane. Preserve the
    // scalar expression order and process the remainder in the caller.
    private static int RankParallel(ReadOnlySpan<double> x, double bin, int p, int max, Span<double> scores)
    {
        var lanes = Vector<double>.Count;
        Span<double> coefficients = stackalloc double[lanes];
        for (; p + 2 * (lanes - 1) <= max; p += 2 * lanes)
        {
            for (var i = 0; i < lanes; i++)
                coefficients[i] = 2 * Math.Cos(2 * Math.PI * bin / (p + 2 * i));
            var c = new Vector<double>(coefficients);
            var previous = Vector<double>.Zero;
            var older = Vector<double>.Zero;
            foreach (var value in x)
                (previous, older) = (new Vector<double>(value) + c * previous - older, previous);
            var power = previous * previous + older * older - c * previous * older;
            for (var i = 0; i < lanes; i++)
                scores[p + 2 * i] = power[i];
        }
        return p;
    }

    // Goertzel recurrence for ranking; compute actual phase only for the finalists.
    private static double MagnitudeSquared(ReadOnlySpan<double> x, double bin, double pitch)
    {
        var c = 2 * Math.Cos(2 * Math.PI * bin / pitch);
        double previous = 0, older = 0;
        foreach (var value in x)
            (previous, older) = (value + c * previous - older, previous);
        return previous * previous + older * older - c * previous * older;
    }

    private static double Project(ReadOnlySpan<double> x, double bin, double pitch, out double phase)
    {
        var (s,c) = Math.SinCos(2*Math.PI*bin/pitch);
        double a = 0, b = 0;
        for (var i = x.Length-1; i >= 0; i--)
            (a,b) = (a*c-b*s+x[i], b*c+a*s);
        phase = Math.Atan2(b,a)*pitch/(2*Math.PI);
        return Math.Sqrt(a*a+b*b);
    }

    private static HarmonicGrid Refine(ReadOnlySpan<double> weights, ReadOnlySpan<double> power,
        int first, int sign, double low, double bin, double offset, double pitch, double sum,
        HarmonicAnalysisSettings settings, bool configuredBand)
    {
        for (var iter = 0; iter < 3; iter++)
        {
            double w = 0, wx = 0, wy = 0, xx = 0, xy = 0, yy = 0, energy = 0;
            int n = 0, lo = 0, hi = 0, odd = 0;
            var radius = Math.Min(pitch*.26, bin*1.55 * (configuredBand ? Math.Min(1.5, settings.FitToleranceHz / 15d) : 1));
            var lastOrder = (int)Math.Floor((low+(weights.Length-1)*bin-offset)/pitch);
            for (var k = (int)Math.Ceiling((low-offset)/pitch); k <= lastOrder; k++)
            {
                var center = offset+k*pitch;
                var j = (int)Math.Round((center-low)/bin);
                double mass = 0, moment = 0, e = 0;
                for (var i = Math.Max(0,j-2); i <= Math.Min(weights.Length-1,j+2); i++)
                {
                    var y = low+i*bin;
                    var d = (y-center)/radius;
                    if (Math.Abs(d) > 1) continue;
                    mass += weights[i];
                    // Use linear power for the sub-bin centroid only. Clipping is
                    // retained for the influence of this tooth on the regression.
                    moment += power[first+sign*i]*(y-center);
                    e += power[first+sign*i];
                }
                if (mass < .075) continue;
                if (n++ == 0) lo = k;
                hi = k;
                odd += k & 1;
                var pos = center + moment/e;
                var weight = Math.Min(1, mass);
                w += weight;
                wx += weight*k;
                wy += weight*pos;
                xx += weight*k*k;
                xy += weight*k*pos;
                yy += weight*pos*pos;
                energy += e/sum;
            }
            if (n < settings.MinimumHarmonics || (hi-lo)*pitch < 600 || Math.Min(odd,n-odd)<2) return default;
            pitch = (xy-wx*wy/w)/(xx-wx*wx/w);
            if (!(pitch >= settings.MinimumPitchHz && pitch <= settings.MaximumPitchHz)) return default;
            offset = (wy-pitch*wx)/w;
            if (iter < 2) continue;
            var rms = Math.Sqrt(Math.Max(0,(yy-offset*wy-pitch*xy)/w));
            var coverage = n/(double)(hi-lo+1);
            // Correct for the fraction a random comb would occupy. Coverage and
            // average tooth reliability, not a raw sum, determine the score.
            var chance = 2*radius/pitch;
            var contrast = (energy-chance)/(1-chance);
            if (contrast < .22 || coverage < .28 || w/n < .22) return default;
            var quality = (.3*coverage+.3*Math.Sqrt(contrast)+.25*w/n+.15*Math.Min(1,(hi-lo)*pitch/1600))
                * Math.Exp(-rms*rms/170);
            if (quality < .44) return default;
            return new(offset,pitch,quality,rms,rms,Math.Max(bin*.16,rms),coverage,energy,
                offset+lo*pitch,offset+hi*pitch,n);
        }
        return default;
    }
}
