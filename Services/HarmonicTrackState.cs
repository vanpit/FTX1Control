using System;

namespace FTX1Control.Services;

internal sealed class HarmonicTrackState
{
    private const int ObservationCapacity = 242;
    private const double LatticeHz = 2;
    private readonly double[] _likelihood;
    private readonly Observation[] _observations = new Observation[ObservationCapacity];
    private readonly double _anchor;
    private readonly int _sign;
    private readonly HarmonicEvidencePolicy _policy;
    private int _first;
    private int _count;
    private long _lastSample;
    private long _lastLock;
    private double _lockedHz;
    private double _lockedUncertainty;
    private double _lockConfidence;
    private long _proposalSince;
    private int _proposalFrames;
    private double _proposalHz;
    private long _speechCandidateSince;
    private SpeechFilterState _speechCandidate;
    private SpeechFilterState _speechFilter;
    private int _speechThreshold = -1;
    private double? _speech;
    private double? _estimated;
    private double? _uncertainty;
    private double? _runnerUp;
    private double _confidence;
    private double _dominance;
    private double _consensus;
    private double _pitchSpread;
    private double _independentPitchSpread;
    private double _phaseAlias;
    private int _support;
    private double _duration;
    private HarmonicLockState _state;
    private HarmonicReason _reason = HarmonicReason.GatheringData;
    private AnalysisFrame _lastAnalysis;

    private readonly record struct Observation(long Timestamp, double BaseOffset, SpectralFeatures Features,
        HarmonicGrid Best, HarmonicGrid Second, HarmonicGrid Third)
    {
        internal HarmonicGrid Grid(int index) => index switch { 0 => Best, 1 => Second, _ => Third };
    }

    private readonly record struct AnalysisFrame(HarmonicSpectrum Spectrum, HarmonicGrid Best,
        double? SecondPitch, double? ThirdPitch, int PeakCount, double Milliseconds);

    internal HarmonicTrackState(long id, SsbMode mode, DateTime firstDetectedUtc, double carrier,
        double bandwidth, HarmonicAnalysisSettings settings, HarmonicEvidencePolicy? policy = null)
    {
        _policy = policy ?? HarmonicEvidencePolicy.Default;
        Id = id;
        Mode = mode;
        FirstDetectedUtc = firstDetectedUtc;
        Bandwidth = bandwidth;
        _anchor = carrier;
        _sign = mode == SsbMode.Usb ? 1 : -1;
        if (_policy.V2 is { } v2)
            V2 = new(carrier, _sign, settings, v2);
        _likelihood = new double[2 * settings.SearchRadiusHz + 1];  // ±2·radius at 2 Hz/bin
    }

    internal HarmonicRfEvidence? V2 { get; }
    internal long Id { get; }
    internal SsbMode Mode { get; }
    internal DateTime FirstDetectedUtc { get; }
    internal DateTime LastDetectedUtc { get; set; }
    internal double Bandwidth { get; }
    internal int SeenOnPublication { get; set; }
    internal double LastBase { get; set; }
    internal long LastAttemptTicks { get; set; }
    internal long BudgetSkippedFrames { get; set; }

    internal bool Matches(SsbDetection detection, double carrier, int radius) =>
        Mode == detection.Mode && (FirstDetectedUtc == detection.FirstDetectedUtc
            || (V2 is null && LastDetectedUtc >= detection.FirstDetectedUtc && Math.Abs(LastBase - carrier) <= 150))
        && Math.Abs(_anchor - carrier) <= Math.Max(150, radius * 0.6)
        && Math.Abs(LastBase - carrier) <= Math.Max(150, radius * 0.55)
        && Math.Abs(Bandwidth - detection.BandwidthHz) <= 500;

    internal void Observe(in HarmonicSpectrum spectrum, double carrier, ReadOnlySpan<HarmonicGrid> grids,
        SpectralFeatures features, int peaks, double milliseconds, HarmonicReason reason,
        HarmonicAnalysisSettings settings)
    {
        var time = spectrum.Timestamp;
        var dt = Seconds(_lastSample, time);
        if (_lastSample != 0 && (dt <= 0 || dt + 0.002 < spectrum.IndependentSeconds))
            return;

        _lastAnalysis = new(spectrum, grids.IsEmpty ? default : grids[0],
            grids.Length > 1 ? grids[1].PitchHz : null, grids.Length > 2 ? grids[2].PitchHz : null,
            peaks, milliseconds);
        _reason = reason;
        if (reason is HarmonicReason.InsufficientResolution or HarmonicReason.OutsideSpectrum)
        {
            _estimated = _uncertainty = _runnerUp = null;
            _support = 0;
            _confidence = _duration = _pitchSpread = _independentPitchSpread = _phaseAlias = 0;
            _dominance = _consensus = 0;
            _lastSample = time;
            HoldOrFallBack(time, carrier, settings, reason, explicitlyUnsupported: true);
            return;
        }

        var elapsed = _lastSample == 0 ? 0 : dt;
        var decayRate = _policy.StationaryRf ? 0 : 1.6 / settings.WindowSeconds;
        var decay = Math.Exp(-elapsed * decayRate);
        for (var i = 0; i < _likelihood.Length; i++)
            _likelihood[i] *= decay;
        while (_count != 0 && (_count == _observations.Length
            || Seconds(_observations[_first].Timestamp, time) > settings.WindowSeconds + 0.002))
        {
            var expired = _observations[_first];
            Deposit(expired, -Math.Exp(-Seconds(expired.Timestamp, time) * decayRate), settings);
            _first = (_first + 1) % _observations.Length;
            _count--;
        }

        var observation = new Observation(time, _sign * (carrier - _anchor), features,
            grids.IsEmpty ? default : grids[0],
            grids.Length > 1 && grids[1].Quality >= grids[0].Quality * 0.82 ? grids[1] : default,
            grids.Length > 2 && grids[2].Quality >= grids[0].Quality * 0.82 ? grids[2] : default);
        _observations[(_first + _count++) % _observations.Length] = observation;
        Deposit(observation, 1, settings);
        _lastSample = time;

        EvaluateCarrier(observation, carrier, settings, reason);
        _policy.TraceRf?.Invoke(Id, time, carrier, observation.Best, _estimated, _runnerUp);
        EvaluateSpeech(time, elapsed, settings);
    }

    private static double Seconds(long old, long current) => TimeSpan.FromTicks(current - old).TotalSeconds;

    private double GridCenter(int i) => (i - _likelihood.Length / 2) * LatticeHz;

    private (int First, int Last) AliasRange(in Observation observation, in HarmonicGrid grid,
        HarmonicAnalysisSettings settings)
    {
        // Keep aliases unless inconsistent with the sideband or occupied voice band, allowing
        // transmit/receive filters and the configured margin to disagree with speech-band edges.
        var lower = Math.Max(-settings.SearchRadiusHz, grid.LastHz - settings.SpeechHighHz - 350);
        var upper = Math.Min(settings.SearchRadiusHz, grid.FirstHz - Math.Max(25, settings.SpeechLowHz - 350));
        return ((int)Math.Ceiling((lower - grid.OffsetHz) / grid.PitchHz),
            (int)Math.Floor((upper - grid.OffsetHz) / grid.PitchHz));
    }

    private void Deposit(in Observation observation, double decay, HarmonicAnalysisSettings settings)
    {
        var total = observation.Best.Quality + observation.Second.Quality + observation.Third.Quality;
        if (total == 0)
            return;
        // Preserve the total-vote normalization across aliases. Discount noisy and
        // diffuse combs rather than using the standard carrier as a frequency prior.
        var evidenceWeight = _policy.QualityWeightedVotes
            ? observation.Best.Quality * Math.Sqrt(observation.Best.Energy) : 1;
        for (var i = 0; i < 3; i++)
        {
            var grid = observation.Grid(i);
            if (grid.Quality == 0)
                continue;
            var (first, last) = AliasRange(observation, grid, settings);
            var weight = decay * evidenceWeight * observation.Best.Quality * grid.Quality / (total * Math.Max(1, last - first + 1));
            // Each possible RF origin gets a vote. Do not penalize low F0 for having
            // more aliases; their locations move apart as the pitch changes.
            if (_policy.StationaryRf)
                weight = decay * grid.Quality / total;
            for (var j = first; j <= last; j++)
            {
                var alias = grid.OffsetHz + j * grid.PitchHz;
                var sigma = _policy.StationaryRf ? 5 : AliasSigma(grid, alias);
                var center = (observation.BaseOffset + alias) / LatticeHz + _likelihood.Length / 2;
                var width = Math.Min(18, 2.5 * sigma) / LatticeHz;
                var start = Math.Max(0, (int)Math.Ceiling(center - width));
                var end = Math.Min(_likelihood.Length - 1, (int)Math.Floor(center + width));
                for (var k = start; k <= end; k++)
                {
                    var distance = (k - center) * LatticeHz / sigma;
                    _likelihood[k] += weight * (1 - 0.16 * distance * distance);
                }
            }
        }
    }

    private static double AliasSigma(in HarmonicGrid grid, double alias)
    {
        var span = grid.LastHz - grid.FirstHz;
        var leverage = ((grid.LastHz + grid.FirstHz) / 2 - alias) / span;
        return Math.Clamp(grid.SigmaHz * Math.Sqrt(1 + 12 * leverage * leverage)
            / Math.Sqrt(grid.Count), 2, 12);
    }

    private double AdjustedCenter(int index)
    {
        var subBin = 0d;
        if (index > 0 && index < _likelihood.Length - 1)
        {
            var left = _likelihood[index - 1];
            var middle = _likelihood[index];
            var right = _likelihood[index + 1];
            var curvature = left - 2 * middle + right;
            if (curvature < -1e-8)
                subBin = Math.Clamp(0.5 * (left - right) / curvature, -0.5, 0.5);
        }
        return GridCenter(index) + subBin * LatticeHz;
    }

    private void EvaluateCarrier(in Observation current, double carrier, HarmonicAnalysisSettings settings, HarmonicReason currentReason)
    {
        _estimated = _uncertainty = _runnerUp = null;
        if (_state == HarmonicLockState.Fallback && current.Best.Quality >= 0.52)
            _lastLock = 0;
        _confidence = _pitchSpread = _independentPitchSpread = _phaseAlias = _duration = 0;
        _dominance = _consensus = 0;
        _support = 0;
        var max = 0d;
        var winner = -1;
        var from = Math.Max(1, (int)Math.Ceiling((current.BaseOffset - settings.SearchRadiusHz) / LatticeHz)
            + _likelihood.Length / 2);
        var to = Math.Min(_likelihood.Length - 2,
            (int)Math.Floor((current.BaseOffset + settings.SearchRadiusHz) / LatticeHz) + _likelihood.Length / 2);
        for (var i = from; i <= to; i++)
        {
            if (_likelihood[i] <= max)
                continue;
            max = _likelihood[i];
            winner = i;
        }
        if (winner == -1 || max < 0.01)
        {
            HoldOrFallBack(current.Timestamp, carrier, settings, currentReason);
            return;
        }

        var center = AdjustedCenter(winner);
        _estimated = _anchor + _sign * center;
        var second = 0d;
        for (var i = from; i <= to; i++)
        {
            if (Math.Abs(i - winner) * LatticeHz < 20 || _likelihood[i] <= second
                || _likelihood[i] <= _likelihood[i - 1] || _likelihood[i] < _likelihood[i + 1])
                continue;
            second = _likelihood[i];
            _runnerUp = _anchor + _sign * AdjustedCenter(i);
        }

        Span<double> origins = stackalloc double[_policy.StationaryRf ? _count : 0];
        Span<double> pitches = stackalloc double[ObservationCapacity];
        double quality = 0, variance = 0, uncertainty = 0;
        double voicedWeight = 0, supportWeight = 0;
        var firstSupport = 0L;
        var lastSupport = 0L;
        var speechContinuity = 0d;
        var tight = 0;
        var lastSupports = false;
        var trimmed = false;
        for (var i = 0; i < _count; i++)
        {
            var frame = _observations[(_first + i) % _observations.Length];
            if (frame.Best.Quality == 0)
                continue;
            var weight = frame.Best.Quality * frame.Best.Quality;
            if (_policy.RecencyWeightedConsensus)
                weight *= Math.Exp(-Seconds(frame.Timestamp, current.Timestamp) * 1.6 / settings.WindowSeconds);
            var supports = TrySupport(frame, center, settings, out var fitting, out var residual, out var sigma);
            if (_policy.TrimIsolatedWeakOutlier && !trimmed && !supports && lastSupports && i + 1 < _count
                && frame.Best.Quality < 0.62)
            {
                var next = _observations[(_first + i + 1) % _observations.Length];
                if (TrySupport(next, center, settings, out _, out _, out _))
                {
                    weight *= 0.25;
                    trimmed = true;
                }
            }
            voicedWeight += weight;
            lastSupports = supports;
            if (!supports)
                continue;
            if (firstSupport == 0)
                firstSupport = frame.Timestamp;
            lastSupport = frame.Timestamp;
            quality += fitting.Quality;
            variance += residual * residual;
            uncertainty += sigma * sigma;
            if (_policy.StationaryRf)
            {
                var origin = frame.BaseOffset + fitting.OffsetHz;
                if (residual <= 6 && fitting == frame.Best && fitting.Quality >= .52)
                    tight++;
                origins[_support] = origin + Math.Round((center - origin) / fitting.PitchHz) * fitting.PitchHz;
            }
            pitches[_support++] = fitting.PitchHz;
            supportWeight += weight;
            speechContinuity += Math.Abs(fitting.PitchHz - frame.Best.PitchHz) < 10 ? 1 : 0;
        }

        _duration = firstSupport == 0 ? 0 : Seconds(firstSupport, lastSupport);
        // Evaluate before Spread sorts the pitches, breaking correspondence with RF.
        var stationary = !_policy.StationaryRf || (tight >= 6 && IsStationary(origins[.._support], pitches[.._support]));
        _pitchSpread = Spread(pitches[.._support]);
        if (_support >= 4)
        {
            var supportedPitches = pitches[.._support];
            _phaseAlias = PhaseAliasStrength(supportedPitches, settings.SearchRadiusHz);
            _independentPitchSpread = FoldedSpread(supportedPitches);
        }
        var consensus = _consensus = supportWeight / Math.Max(0.01, voicedWeight);
        var dominance = _dominance = 1 - second / max;
        var fitQuality = quality / Math.Max(1, _support);
        if (_support > 0)
            _uncertainty = Math.Sqrt((variance + uncertainty) / _support);
        var minSeconds = settings.MinimumObservationMilliseconds / 1000d;
        var enough = _support >= 4 && _duration + 0.002 >= minSeconds;
        var diverse = _pitchSpread >= settings.MinimumPitchSpreadHz
            && _independentPitchSpread >= settings.MinimumPitchSpreadHz * 0.7;
        // Ambiguity is a hard veto at every user confidence threshold.
        var incumbent = _lastLock != 0 && Math.Abs(_estimated.Value - _lockedHz) < 20;
        var unambiguous = stationary && dominance >= _policy.MinimumDominance && consensus >= (_policy.MinimumConsensus - (incumbent ? 0.08 : 0)) && _phaseAlias <= 0.72
            && speechContinuity >= _support * 0.60 && winner > from && winner < to;
        var precise = _uncertainty is <= 13;
        var evidence = 0.15 * fitQuality + 0.27 * dominance + 0.23 * consensus
            + 0.15 * Math.Min(1, _support / 8d) + 0.13 * Math.Min(1, _pitchSpread / (settings.MinimumPitchSpreadHz * 1.4))
            + 0.07 * (1 - Math.Min(1, (_uncertainty ?? 13) / 13));
        _confidence = 100 * Math.Clamp(0.20 + 0.80 * evidence, 0, 1);
        if (!enough || !diverse || !unambiguous || !precise)
            _confidence = Math.Min(39, _confidence);

        var threshold = settings.MinimumCarrierConfidence - (_state == HarmonicLockState.Locked ? 5 : 0);
        var freshSupport = TrySupport(current, center, settings, out var currentGrid, out _, out _)
            && currentGrid.Quality >= 0.52 && currentGrid.Energy >= 0.30;
        if (enough && diverse && unambiguous && precise && freshSupport && _confidence >= threshold)
        {
            var rf = _estimated.Value;
            if (incumbent)
                rf = Math.Abs(rf - _lockedHz) < 1.3 ? _lockedHz : 0.28 * rf + 0.72 * _lockedHz;
            else if (!ConfirmNewCarrier(rf, current.Timestamp))
            {
                _confidence = Math.Min(39, _confidence);
                HoldOrFallBack(current.Timestamp, carrier, settings, HarmonicReason.GatheringData);
                return;
            }
            _lockedHz = rf;
            _lockedUncertainty = _uncertainty!.Value;
            _lastLock = current.Timestamp;
            _lockConfidence = _confidence;
            _proposalFrames = 0;
            _state = HarmonicLockState.Locked;
            _reason = HarmonicReason.None;
            return;
        }

        if (current.Best.Quality > 0 && !_policy.StationaryRf)
            _proposalFrames = 0;
        var reason = current.Best.Quality == 0 ? currentReason
            : !enough ? HarmonicReason.GatheringData : !diverse ? HarmonicReason.InsufficientPitchVariation
            : !unambiguous || !freshSupport ? HarmonicReason.AmbiguousCarrier : HarmonicReason.InsufficientConfidence;
        HoldOrFallBack(current.Timestamp, carrier, settings, reason);
    }

    // Compare the stationary RF trajectory against all translated combs RF + k*F0.
    // The nearest nonzero integer to the variance minimum is the most dangerous alias.
    internal static bool IsStationary(ReadOnlySpan<double> origins, ReadOnlySpan<double> pitches)
    {
        if (origins.Length < 4)
            return false;
        // A fixed comb can make the fitter jump between 2f, 3f and 4f.
        // Such jumps do not constitute independent changes in voice pitch.
        // Search the low common spacings (40-106 Hz), not the RF raster.
        var minimum = 100d;
        foreach (var pitch in pitches)
            minimum = Math.Min(minimum, pitch);
        for (var period = 40; period <= minimum + 6; period++)
        {
            var aligned = 0;
            foreach (var pitch in pitches)
                if (Math.Abs(pitch - period * Math.Round(pitch / period)) <= 6)
                    aligned++;
            if (aligned >= .8 * pitches.Length)
                return false;
        }
        double x = 0, y = 0, xx = 0, yy = 0, xy = 0;
        for (var i = 0; i < origins.Length; i++)
        {
            x += pitches[i];
            y += origins[i];
            xx += pitches[i] * pitches[i];
            yy += origins[i] * origins[i];
            xy += pitches[i] * origins[i];
        }
        var n = origins.Length;
        var pitchVariance = (xx - x * x / n) / n;
        var rfVariance = (yy - y * y / n) / n;
        var covariance = (xy - x * y / n) / n;
        // For |k| >= 1, var(RF+k*F0)-var(RF) = k^2 var(F0)+2k cov(RF,F0).
        return rfVariance <= 49 && pitchVariance - 2 * Math.Abs(covariance) > rfVariance;
    }

    private bool ConfirmNewCarrier(double carrier, long timestamp)
    {
        if (_proposalFrames == 0 || Math.Abs(carrier - _proposalHz) > 10
            || Seconds(_proposalSince, timestamp) > 0.8)
        {
            _proposalFrames = 1;
            _proposalSince = timestamp;
            _proposalHz = carrier;
            return false;
        }
        _proposalFrames++;
        return _proposalFrames >= 2 && Seconds(_proposalSince, timestamp) >= 0.13;
    }

    internal static double Spread(Span<double> samples)
    {
        if (samples.Length < 4)
            return 0;
        samples.Sort();
        return samples[(int)Math.Round((samples.Length - 1) * 0.8)]
            - samples[(int)Math.Round((samples.Length - 1) * 0.2)];
    }

    internal static double FoldedSpread(Span<double> pitches)
    {
        var median = pitches[pitches.Length / 2]; // Spread already sorted these.
        var lower = median * Math.Sqrt(0.5);
        var upper = lower * 2;
        for (var i = 0; i < pitches.Length; i++)
        {
            while (pitches[i] < lower)
                pitches[i] *= 2;
            while (pitches[i] > upper)
                pitches[i] /= 2;
        }
        return Spread(pitches);
    }

    // Test whether the supporting pitches admit a second RF origin even when
    // the tracker's search limits or an incomplete voice band mask that alias.
    // Octave jumps, and note sequences sharing a common period, can otherwise
    // look like enough pitch diversity for a wrong but stationary carrier.
    internal static double PhaseAliasStrength(ReadOnlySpan<double> pitches, int radius)
    {
        Span<double> votes = stackalloc double[1005];
        var limit = Math.Max(500, 2 * radius) / LatticeHz;
        votes[..((int)limit + 5)].Clear();
        foreach (var pitch in pitches)
        {
            for (var offset = pitch / LatticeHz; offset <= limit + 3; offset += pitch / LatticeHz)
            {
                var middle = (int)Math.Round(offset);
                for (var i = middle - 2; i <= middle + 2 && i <= limit; i++)
                    votes[i] += 1 - 0.16 * (i - offset) * (i - offset);
            }
        }
        var largest = 0d;
        for (var i = 20; i <= limit; i++)
            largest = Math.Max(largest, votes[i]);
        return largest / pitches.Length;
    }

    private bool TrySupport(in Observation frame, double offset, HarmonicAnalysisSettings settings,
        out HarmonicGrid fitting, out double residual, out double sigma)
    {
        fitting = default;
        residual = sigma = 0;
        for (var i = 0; i < 3; i++)
        {
            var grid = frame.Grid(i);
            if (grid.Quality == 0)
                continue;
            var n = (int)Math.Round((offset - frame.BaseOffset - grid.OffsetHz) / grid.PitchHz);
            var (first, last) = AliasRange(frame, grid, settings);
            if (n < first || n > last)
                continue;
            var alias = grid.OffsetHz + n * grid.PitchHz;
            var uncertainty = AliasSigma(grid, alias);
            var error = Math.Abs(frame.BaseOffset + alias - offset);
            if (error > (_policy.StationaryRf ? 11 : Math.Min(18, 2.25 * uncertainty)))
                continue;
            fitting = grid;
            residual = error;
            sigma = uncertainty;
            return true;
        }
        return false;
    }

    private void HoldOrFallBack(long time, double carrier, HarmonicAnalysisSettings settings,
        HarmonicReason reason, bool explicitlyUnsupported = false)
    {
        var age = _lastLock == 0 ? double.PositiveInfinity : Seconds(_lastLock, time);
        if (!explicitlyUnsupported && age <= settings.HoldSeconds
            && Math.Abs(carrier - _lockedHz) <= settings.SearchRadiusHz)
        {
            _state = HarmonicLockState.Hold;
            _reason = HarmonicReason.HoldingLastCarrier;
            _confidence = Math.Max(0, _lockConfidence * (1 - 0.55 * age / settings.HoldSeconds));
        }
        else
        {
            var wasLocked = _lastLock != 0;
            _state = explicitlyUnsupported || wasLocked
                ? HarmonicLockState.Fallback : HarmonicLockState.Acquiring;
            _reason = !explicitlyUnsupported && wasLocked && age > settings.HoldSeconds
                ? HarmonicReason.HoldExpired : reason;
            _confidence = Math.Min(_confidence, 39);
        }
    }

    private void EvaluateSpeech(long time, double elapsed, HarmonicAnalysisSettings settings)
    {
        if (_count < 4 || Seconds(_observations[_first].Timestamp, time) + 0.002
            < settings.MinimumObservationMilliseconds / 1000d)
            return;
        Span<double> pitches = stackalloc double[ObservationCapacity];
        double quality = 0, energy = 0, changes = 0, smooth = 0, tone = 0, dynamics = 0, weightSum = 0, voiced = 0;
        double pitchTransitions = 0, jumps = 0;
        var pitched = 0;
        Observation? previous = null;
        for (var i = 0; i < _count; i++)
        {
            var sample = _observations[(_first + i) % _observations.Length];
            var weight = Math.Exp(-Seconds(sample.Timestamp, time) * 1.4 / settings.WindowSeconds);
            weightSum += weight;
            tone += weight * sample.Features.Tonality;
            if (sample.Best.Quality > 0)
            {
                voiced += weight;
                quality += weight * sample.Best.Quality;
                energy += weight * sample.Best.Energy;
                pitches[pitched++] = sample.Best.PitchHz;
            }

            if (previous is { } prior)
            {
                changes += weight * sample.Features.Distance(prior.Features);
                dynamics += weight * Math.Min(1, Math.Abs(sample.Features.LevelDb - prior.Features.LevelDb) / 12d);
                if (prior.Best.Quality > 0 && sample.Best.Quality > 0)
                {
                    var delta = Math.Abs(prior.Best.PitchHz - sample.Best.PitchHz);
                    pitchTransitions += weight;
                    if (delta > Math.Max(30, 0.22 * Math.Min(prior.Best.PitchHz, sample.Best.PitchHz)))
                        jumps += weight;
                    smooth += weight * (delta <= 0.5 ? 0.2 : Math.Clamp(1 - (delta - 25) / 60, 0, 1));
                }
            }
            previous = sample;
        }

        var variability = Math.Min(1, Spread(pitches[..pitched]) / 28);
        var harmonicActivity = voiced / weightSum;
        var presence = Math.Min(1, harmonicActivity / 0.26);
        var envelopeMotion = Math.Min(1, (5.5 * changes + 0.8 * dynamics) / weightSum);
        var continuity = Math.Min(1, smooth / Math.Max(1, pitchTransitions) * 1.4);
        // A non-voiced frame is not negative evidence by itself. A few recurring, reliable
        // voiced segments plus a moving spectral envelope can be enough to recognize speech.
        // Conversely, octave jumping in a stationary spectrum is weak evidence.
        var score = presence * (0.29 * Math.Min(1, quality / Math.Max(0.01, voiced) * 1.45)
            + 0.18 * variability + 0.13 * Math.Sqrt(energy / Math.Max(0.01, voiced))
            + 0.08 * continuity + 0.24 * envelopeMotion
            + 0.08 * Math.Min(1, _support / Math.Max(1d, pitched)))
            * (1 - 0.30 * tone / weightSum)
            * (1 - 0.42 * (1 - envelopeMotion) * jumps / Math.Max(1, pitchTransitions));
        score = 100 * Math.Clamp(score, 0, 1);
        var alpha = _speech is null ? 1 : 1 - Math.Exp(-elapsed / (score >= _speech ? 0.38 : 0.8));
        _speech = (_speech ?? score) + alpha * (score - (_speech ?? score));
    }

    private SpeechFilterState Filter(long time, HarmonicAnalysisSettings settings, double? speech)
    {
        if (!settings.FilterSpeech || speech is null)
        {
            _speechFilter = _speechCandidate = SpeechFilterState.Unknown;
            return _speechFilter;
        }
        if (_speechThreshold != settings.MinimumSpeechConfidence)
        {
            _speechThreshold = settings.MinimumSpeechConfidence;
            _speechFilter = _speechCandidate = SpeechFilterState.Unknown;
        }
        var threshold = _speechThreshold + (_speechFilter == SpeechFilterState.Rejected ? 5
            : _speechFilter == SpeechFilterState.Accepted ? -5 : 0);
        var next = speech >= Math.Clamp(threshold, 0, 100)
            ? SpeechFilterState.Accepted : SpeechFilterState.Rejected;
        if (next != _speechCandidate)
        {
            _speechCandidate = next;
            _speechCandidateSince = time;
        }
        if (Seconds(_speechCandidateSince, time) >= (next == SpeechFilterState.Rejected ? 0.65 : 0.4))
            _speechFilter = next;
        return _speechFilter;
    }

    internal long ValidUntil(HarmonicAnalysisSettings settings) =>
        V2?.ValidUntil(settings) ?? LegacyValidUntil(settings);

    private long LegacyValidUntil(HarmonicAnalysisSettings settings) =>
        _lastLock == 0 || _state is not (HarmonicLockState.Locked or HarmonicLockState.Hold)
            ? 0 : _lastLock + settings.HoldSeconds * TimeSpan.TicksPerSecond;

    internal HarmonicAnalysisResult GetResult(long time, double carrier, HarmonicAnalysisSettings settings)
    {
        var geometryUnsupported = _reason is HarmonicReason.OutsideSpectrum or HarmonicReason.InsufficientResolution;
        var stale = _lastSample == 0 || Seconds(_lastSample, time) > Math.Max(0.5, 2d / settings.AnalysesPerSecond);
        var validUntil = LegacyValidUntil(settings);
        if (!geometryUnsupported && (stale || (validUntil != 0 && time > validUntil)))
            HoldOrFallBack(time, carrier, settings, stale ? HarmonicReason.NoFreshSpectrum : _reason);
        if (LegacyValidUntil(settings) != 0 && _lockConfidence < settings.MinimumCarrierConfidence - 5)
        {
            _state = HarmonicLockState.Fallback;
            _reason = HarmonicReason.InsufficientConfidence;
            _lastLock = 0;
        }
        if (LegacyValidUntil(settings) != 0 && Math.Abs(carrier - _lockedHz) > settings.SearchRadiusHz)
            HoldOrFallBack(time, carrier, settings, HarmonicReason.OutsideSearchRange);
        var usable = _state is HarmonicLockState.Locked or HarmonicLockState.Hold;
        var correct = settings.CorrectCarrier && usable;
        var output = correct ? _lockedHz : carrier;
        var speech = stale || geometryUnsupported ? null : _speech;
        // Hysteresis time is measured only using observed data, not repeated publications.
        var filter = Filter(_lastSample, settings, speech);
        var fit = _lastAnalysis.Best;
        var result = new HarmonicAnalysisResult(Id, Mode, carrier, usable ? _lockedHz : stale ? null : _estimated, output, null, correct,
            _confidence, speech, settings.FilterSpeech, usable ? _lockedUncertainty : _uncertainty, _state, filter, _reason,
            _lastAnalysis.Spectrum.BinHz, _lastAnalysis.Spectrum.SampleRateHz,
            _lastAnalysis.Spectrum.InputSampleRateHz, _lastAnalysis.Spectrum.Source,
            _lastAnalysis.PeakCount, fit.Count, fit.Count > 0 ? fit.RmsHz : null,
            fit.Count > 0 ? fit.WeightedRmsHz : null, fit.Count > 0 ? fit.Coverage : null,
            fit.Count > 0 ? fit.Energy : null, fit.Count > 0 ? fit.PitchHz : null,
            _pitchSpread, _support, _duration, _runnerUp, _lastAnalysis.SecondPitch, _lastAnalysis.ThirdPitch,
            _lastAnalysis.Milliseconds, BudgetSkippedFrames, _dominance, _consensus,
            _independentPitchSpread, _phaseAlias) { AnalysisTicks = _lastSample };
        return V2 is null ? result : V2.Publish(result, time, settings, stale);
    }
}
