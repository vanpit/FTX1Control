using System;
using System.Diagnostics;

namespace FTX1Control.Services;

// All coordinates in the density are sign * (RF - Anchor), never relative to the
// moving carrier estimate. Each independent FFT contributes at most one unit per bin.
internal sealed partial class HarmonicRfEvidence
{
    private readonly record struct Sample(long Time, HarmonicGrid Grid, double Weight, double Blocker);
    private readonly HarmonicV2Policy _policy;
    private readonly HarmonicAnalysisSettings _fit;
    private HarmonicAnalysisSettings _settings;
    private readonly int _sign;
    private readonly int _minimum;
    private readonly Sample[] _history;
    private readonly double[] _map;
    private SsbDetection? _band;
    private int _head, _count, _accepted, _rejected, _peaks, _support, _conflicts, _confirmations;
    private long _time, _confirmed, _proposed, _lastConflict;
    private double _proposal, _locked, _lockConfidence, _lockSigma, _ms;
    private double _score, _dominance, _consensus, _spread, _folded, _phase, _duration, _sigma, _confidence;
    private double? _candidate, _rival;
    private HarmonicGrid _grid;
    private double? _secondPitch, _thirdPitch;
    private HarmonicReason _reason = HarmonicReason.NoFreshSpectrum;
    private HarmonicLockState _state;
    internal double Anchor { get; }

    internal HarmonicRfEvidence(double anchor, int sign, HarmonicAnalysisSettings settings, HarmonicV2Policy policy)
    {
        Anchor = anchor;
        _sign = sign;
        _policy = policy;
        _settings = settings;
        _minimum = settings.MinimumHarmonics;
        _fit = policy.Partial ? settings with { MinimumHarmonics = Math.Max(3, _minimum - 2) } : settings;
        _history = new Sample[policy.MemorySeconds * settings.AnalysesPerSecond + 4];
        _map = new double[2 * settings.SearchRadiusHz + 1]; // ±2R at 2 Hz/bin
    }

    private static double Age(long now, long then) => (now - then) / 1e7;
    internal long ValidUntil(HarmonicAnalysisSettings settings) =>
        _confirmed == 0 ? 0 : _confirmed + settings.HoldSeconds * TimeSpan.TicksPerSecond;

    internal void Analyze(in HarmonicSpectrum spectrum, ReadOnlySpan<double> power, ReadOnlySpan<byte> native,
        SsbDetection detection, double carrier, HarmonicPeakExtractor extractor, HarmonicGridFitter fitter,
        long started, HarmonicReason? unsupported, HarmonicAnalysisSettings settings)
    {
        _settings = settings;
        if (_time != 0 && Age(spectrum.Timestamp, _time) + .002 < spectrum.IndependentSeconds) return;
        if (_band is null)
        {
            var pad = _policy.PaddingHz;
            var full = _policy.FullBand || detection.BandEndFrequencyHz - detection.BandStartFrequencyHz < 1000;
            _band = detection with
            {
                BandStartFrequencyHz = full ? Anchor - 5000 : detection.BandStartFrequencyHz - pad,
                BandEndFrequencyHz = full ? Anchor + 5000 : detection.BandEndFrequencyHz + pad
            };
        }
        var band = _policy.FixedBand ? _band : detection;
        var origin = _policy.FixedBand ? Anchor : carrier;
        Span<SpectralPeak> peaks = stackalloc SpectralPeak[HarmonicPeakExtractor.MaximumPeaks];
        Span<HarmonicGrid> grids = stackalloc HarmonicGrid[3];
        var reason = unsupported ?? HarmonicReason.OutsideSpectrum;
        var features = default(SpectralFeatures);
        _peaks = unsupported.HasValue ? 0 : extractor.Extract(spectrum, power, native, origin, _sign,
            _policy.FullBand ? 0 : band.BandStartFrequencyHz, _policy.FullBand ? 0 : band.BandEndFrequencyHz,
            _fit, peaks, out features, out reason);
        var fits = 0;
        if (reason == HarmonicReason.InsufficientHarmonics)
        {
            if (features.LevelDb < 15 || features.Tonality > .85)
                reason = HarmonicReason.InsufficientSignalLevel;
            else if (_policy.Projection && !power.IsEmpty && spectrum.BinHz * 512 >=
                Math.Min(band.BandEndFrequencyHz - band.BandStartFrequencyHz + 180,
                    _fit.SpeechHighHz - _fit.SpeechLowHz + 2 * _fit.SearchRadiusHz))
                fits = SpectrumComb.Fit(power, spectrum, origin, _sign, band, _fit, grids, false, configuredBand: true);
            else
                fits = fitter.Fit(peaks[.._peaks], spectrum.BinHz, _fit, grids);
        }
        _secondPitch = fits > 1 ? grids[1].PitchHz : null;
        _thirdPitch = fits > 2 ? grids[2].PitchHz : null;
        var shift = _sign * (origin - Anchor);
        var g = fits == 0 ? default : grids[0];
        var best = fits == 0 ? default : g with
        {
            OffsetHz = g.OffsetHz + shift, FirstHz = g.FirstHz + shift, LastHz = g.LastHz + shift
        };
        var blocker = double.NaN;
        if (fits > 0 && !power.IsEmpty)
        {
            // A strong skirt or saturated peak may be missing from the peak list.
            // Measure concentration directly, including the two adjacent Hann bins.
            var a = origin + _sign * (_fit.SpeechLowHz - _fit.SearchRadiusHz);
            var b = origin + _sign * (_fit.SpeechHighHz + _fit.SearchRadiusHz);
            var lo = (int)Math.Ceiling((Math.Min(a, b) - spectrum.FirstHz) / spectrum.BinHz);
            var hi = (int)Math.Floor((Math.Max(a, b) - spectrum.FirstHz) / spectrum.BinHz);
            double total = 0;
            var peak = lo;
            for (var j = lo; j <= hi; j++)
            {
                total += power[j];
                if (power[j] > power[peak]) peak = j;
            }
            if (power[peak - 1] + power[peak] + power[peak + 1] > .15 * total)
                blocker = _sign * (spectrum.FirstHz + peak * spectrum.BinHz - Anchor);
        }
        else
        {
            var largest = .15;
            foreach (var peak in peaks[.._peaks])
                if (peak.Power > largest)
                {
                    largest = peak.Power;
                    blocker = peak.OffsetHz + shift;
                }
        }
        Observe(spectrum.Timestamp, carrier, best, reason, blocker);
        _ms = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        ExportMap();
    }

    partial void ExportMap();

    private void Clear()
    {
        Array.Clear(_map);
        _head = _count = _conflicts = 0;
        _confirmed = _proposed = _lastConflict = 0;
        _candidate = _rival = null;
        _state = HarmonicLockState.Fallback;
    }

    internal void Observe(long now, double carrier, HarmonicGrid grid, HarmonicReason reason, double blocker = double.NaN)
    {
        if (now <= _time) return;
        var gap = Age(now, _time);
        if ((_time != 0 && gap > Math.Max(.75, 2.5 / _fit.AnalysesPerSecond)) || reason is
            HarmonicReason.InsufficientResolution or HarmonicReason.OutsideSpectrum)
            Clear();
        _time = now;
        _grid = grid;
        _score = _confidence = _sigma = _dominance = _consensus = _duration = _spread = _folded = _phase = 0;
        _support = 0;
        _candidate = _rival = null;
        if (_confirmed != 0 && (now > ValidUntil(_settings) || Math.Abs(_locked - carrier) > _fit.SearchRadiusHz))
        {
            reason = now > ValidUntil(_settings) ? HarmonicReason.HoldExpired : HarmonicReason.OutsideSearchRange;
            Clear();
        }
        // Exponential forgetting with exact removal at the finite horizon.
        var decay = Math.Exp(-gap / _policy.MemorySeconds);
        for (var i = 0; i < _map.Length; i++) _map[i] *= decay;
        while (_count > 0 && (_count == _history.Length || Age(now, _history[_head].Time) > _policy.MemorySeconds))
        {
            var old = _history[_head];
            Deposit(old, -Math.Exp(-Age(now, old.Time) / _policy.MemorySeconds));
            _head = (_head + 1) % _history.Length;
            _count--;
        }
        if (grid.Count > 0)
        {
            _accepted++;
            var strength = Math.Clamp((grid.Count - _minimum + 3) / 4d, .15, 1);
            var weight = _policy.Weighted ? strength * grid.Quality * Math.Sqrt(grid.Energy) : 1;
            var sample = new Sample(now, grid, weight, blocker);
            _history[(_head + _count++) % _history.Length] = sample;
            Deposit(sample, 1);
            reason = HarmonicReason.GatheringData;
        }
        else _rejected++;

        if (_confirmed != 0 && grid.Quality >= .62 && grid.Count >= _minimum && grid.Energy >= .45)
        {
            var delta = Math.Abs(Residual(grid, _sign * (_locked - Anchor)));
            if (delta <= 11) _conflicts = 0;
            else if (delta > 20)
            {
                _conflicts = Age(now, _lastConflict) > 1 ? 1 : _conflicts + 1;
                _lastConflict = now;
                if (_conflicts >= 3)
                {
                    Clear();
                    _reason = HarmonicReason.ConflictingCarrier;
                    return;
                }
            }
        }
        _reason = Evaluate(carrier, reason);
        if (_reason == HarmonicReason.None) _state = HarmonicLockState.Locked;
        else if (_confirmed != 0) _state = HarmonicLockState.Hold;
        else if (_candidate.HasValue) _state = HarmonicLockState.Candidate;
        else if (_state != HarmonicLockState.Fallback) _state = HarmonicLockState.Acquiring;
    }

    private void Deposit(in Sample sample, double scale)
    {
        var g = sample.Grid;
        var radius = _fit.SearchRadiusHz;
        var first = (int)Math.Ceiling((-2 * radius - g.OffsetHz) / g.PitchHz);
        var last = (int)Math.Floor((2 * radius - g.OffsetHz) / g.PitchHz);
        var amplitude = sample.Weight * scale / (_policy.DivideAliases ? Math.Max(1, last - first + 1) : 1);
        for (var k = first; k <= last; k++)
        {
            var x = g.OffsetHz + k * g.PitchHz;
            // Do not infer the order from the first/last visible tooth. A stray
            // peak outside the voice band reduces the vote but cannot erase it.
            var outside = Math.Max(0, Math.Max(_fit.SpeechLowHz - (g.FirstHz - x), g.LastHz - x - _fit.SpeechHighHz));
            var w = amplitude * Math.Clamp(1 - outside / 900, .35, 1);
            var center = radius + x / 2;
            var width = Math.Clamp(4 + g.SigmaHz * .45, 5, 8);
            for (var j = Math.Max(0, (int)Math.Ceiling(center - width)); j <= Math.Min(_map.Length - 1, center + width); j++)
            {
                var d = (j - center) / width;
                _map[j] += w * (1 - d * d);
            }
        }
    }

    private static double Residual(in HarmonicGrid g, double x) =>
        g.OffsetHz + Math.Round((x - g.OffsetHz) / g.PitchHz) * g.PitchHz - x;

    private HarmonicReason Evaluate(double carrier, HarmonicReason reason)
    {
        var radius = _fit.SearchRadiusHz;
        var shift = _sign * (carrier - Anchor);
        var winner = -1;
        double max = 0;
        for (var j = 1; j < _map.Length - 1; j++)
        {
            var distance = Math.Abs((j - radius) * 2 - shift);
            if (distance > radius + 4 || _map[j] <= 1e-6) continue;
            var score = _map[j] * (_policy.Prior ? 1 - .06 * distance / radius : 1);
            if (score <= max) continue;
            max = score;
            winner = j;
        }
        if (winner == -1) return reason;
        _score = _map[winner];
        var x = (winner - radius) * 2d;
        double second = 0;
        for (var j = 1; j < _map.Length - 1; j++)
        {
            if (Math.Abs(j - winner) < 10 || _map[j] <= second || Math.Abs((j - radius) * 2 - shift) > radius + 16)
                continue;
            second = _map[j];
            _rival = Anchor + _sign * (j - radius) * 2;
        }
        _dominance = 1 - second / _score;
        Span<double> origins = stackalloc double[_count];
        Span<double> pitches = stackalloc double[_count];
        double sum = 0, matched = 0, weighted = 0, squares = 0, all = 0;
        int strong = 0, recent = 0, centralLine = 0, concentrated = 0;
        long first = 0, last = 0;
        for (var i = 0; i < _count; i++)
        {
            ref readonly var s = ref _history[(_head + i) % _history.Length];
            var g = s.Grid;
            var residual = Residual(g, x);
            all += s.Weight;
            if (Math.Abs(residual) > 11) continue;
            matched += s.Weight;
            var w = s.Weight / Math.Max(1, Math.Abs(residual) / 4);
            sum += w;
            weighted += w * residual;
            squares += w * (residual * residual + g.SigmaHz * g.SigmaHz);
            _support++;
            if (Math.Abs(residual) > 7 || g.Count < Math.Max(4, _minimum - 1) || g.Quality < .50) continue;
            // A persistent line can be fitted as order zero at *any* pitch.
            // Veto the solution, rather than promoting its next alias.
            if (Math.Abs(s.Blocker - x) < 30) centralLine++;
            if (g.Energy >= .45) concentrated++;
            if (first == 0) first = s.Time;
            last = s.Time;
            if (Age(_time, s.Time) <= 2) recent++;
            origins[strong] = residual;
            pitches[strong++] = g.PitchHz;
        }
        _consensus = matched / Math.Max(.001, all);
        _duration = Age(last, first);
        if (sum <= 0) return HarmonicReason.WeakSupport;
        var refined = x + weighted / sum;
        _sigma = Math.Sqrt(Math.Max(0, squares / sum - Math.Pow(weighted / sum, 2)));
        _candidate = Anchor + _sign * refined;
        if (Math.Abs(refined - shift) > radius + 3) return HarmonicReason.OutsideSearchRange;
        // A boundary peak within regression error may only correct up to the configured limit.
        var rf = Math.Clamp(_candidate.Value, carrier - radius, carrier + radius);
        var incumbent = _policy.Maintenance && _confirmed != 0 && Math.Abs(rf - _locked) <= 10;
        if (strong < (incumbent ? 5 : 7) || _duration + .002 < _fit.MinimumObservationMilliseconds / 1000d)
            return HarmonicReason.WeakSupport;
        if (_policy.ToneGuard && centralLine * 5 >= strong) return HarmonicReason.CentralTone;
        if (concentrated < .30 * strong) return HarmonicReason.WeakSupport;
        pitches = pitches[..strong];
        var stationary = HarmonicTrackState.IsStationary(origins[..strong], pitches);
        _phase = HarmonicTrackState.PhaseAliasStrength(pitches, radius);
        _spread = HarmonicTrackState.Spread(pitches);
        // Discrete plateaux (e.g. four repeated notes) are not independent
        // evidence of changing pitch even when P80-P20 is large.
        var groups = 1;
        var previous = pitches[0];
        foreach (var pitch in pitches)
            if (pitch - previous >= 3)
            {
                groups++;
                previous = pitch;
            }
        _folded = HarmonicTrackState.FoldedSpread(pitches);
        if (_policy.CheckAliases && (groups < 5 || !stationary || _phase > .72 || _folded < _fit.MinimumPitchSpreadHz * .48))
            return HarmonicReason.MovingAlias;
        if (_dominance < (incumbent ? .10 : .20)) return HarmonicReason.RivalTooClose;
        if (_consensus < (incumbent ? .30 : .42) || _sigma > 8) return HarmonicReason.AmbiguousCarrier;
        _confidence = 100 * (.38 + .22 * Math.Min(1, strong / 12d) + .20 * _consensus
            + .12 * _dominance + .08 * (1 - _sigma / 10));
        if (_confidence < _settings.MinimumCarrierConfidence - (incumbent ? 5 : 0)) return HarmonicReason.InsufficientConfidence;
        if (_grid.Count == 0) return reason;
        if (recent < (incumbent ? 1 : 2) || Math.Abs(Residual(_grid, refined)) > (incumbent ? 11 : 8)
            || _grid.Count < (incumbent ? 3 : 4)) return HarmonicReason.NoCurrentSupport;
        if (!incumbent && (_proposed == 0 || Age(_time, _proposed) > 1.5 || Math.Abs(_proposal - rf) > 7))
        {
            _proposed = _time;
            _proposal = rf;
            _confirmations = 1;
            return HarmonicReason.Confirming;
        }
        // Marginal consensus requires support on three independent captures, not
        // a single isolated match after a break in the utterance.
        if (!incumbent && (++_confirmations < (_consensus < .60 ? 3 : 2) || Age(_time, _proposed) < .13))
            return HarmonicReason.Confirming;
        _locked = incumbent ? .75 * _locked + .25 * rf : rf;
        _lockSigma = _sigma;
        _lockConfidence = _confidence;
        _confirmed = _time;
        _proposed = 0;
        _conflicts = 0;
        return HarmonicReason.None;
    }

    internal HarmonicAnalysisResult Publish(HarmonicAnalysisResult legacy, long time, HarmonicAnalysisSettings settings, bool stale)
    {
        var carrier = legacy.OriginalCarrierHz;
        if (_confirmed != 0 && (time > ValidUntil(settings) || Math.Abs(carrier - _locked) > settings.SearchRadiusHz
            || _lockConfidence < settings.MinimumCarrierConfidence - 5))
        {
            _reason = time > ValidUntil(settings) ? HarmonicReason.HoldExpired :
                Math.Abs(carrier - _locked) > settings.SearchRadiusHz ? HarmonicReason.OutsideSearchRange : HarmonicReason.InsufficientConfidence;
            Clear();
        }
        var usable = _confirmed != 0;
        var state = stale ? (usable ? HarmonicLockState.Hold : HarmonicLockState.Fallback) : _state;
        var age = usable ? Math.Max(0, Age(time, _confirmed)) : (double?)null;
        var correct = usable && settings.CorrectCarrier;
        return legacy with
        {
            State = state, Reason = stale ? HarmonicReason.NoFreshSpectrum : _reason,
            EstimatedCarrierHz = usable ? _locked : stale ? null : _candidate,
            OutputCarrierHz = correct ? _locked : carrier, UsesHarmonicCarrier = correct,
            CarrierConfidence = usable ? _lockConfidence * (1 - .55 * age!.Value / settings.HoldSeconds) : Math.Min(39, _confidence),
            CarrierUncertaintyHz = usable ? _lockSigma : _candidate.HasValue ? _sigma : null,
            CandidateHz = _candidate, SecondCarrierHz = _rival, Evidence = _score, ConfirmationAge = age,
            Dominance = _dominance, Consensus = _consensus, ValidFrames = _support, ObservedSeconds = _duration,
            PitchSpreadHz = _spread, FoldedPitchSpreadHz = _folded, PhaseAlias = _phase,
            PitchHz = _grid.Count > 0 ? _grid.PitchHz : null, SecondPitchHz = _secondPitch, ThirdPitchHz = _thirdPitch,
            Harmonics = _grid.Count, PeakCount = _peaks, FitRmsHz = _grid.Count > 0 ? _grid.RmsHz : null,
            WeightedFitRmsHz = _grid.Count > 0 ? _grid.WeightedRmsHz : null,
            Coverage = _grid.Count > 0 ? _grid.Coverage : null, HarmonicEnergy = _grid.Count > 0 ? _grid.Energy : null,
            AcceptedFrames = _accepted, RejectedFrames = _rejected, AnalysisMilliseconds = _ms
        };
    }
}
