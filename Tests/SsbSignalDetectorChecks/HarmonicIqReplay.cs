using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using FTX1Control.Services;

internal static class HarmonicIqReplay
{
    private const int Pace = 25;
    private static readonly DateTime Epoch = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
    private static readonly HarmonicAnalysisSettings Baseline = new();

    internal static void Run(string path, SsbMode mode, ulong center, uint rate, double? truth, int followSeconds = 0)
    {
        if (rate < 12_000 || rate > 8_000_000 || rate % Pace != 0)
            throw new ArgumentOutOfRangeException(nameof(rate), "Replay requires 12 kS/s–8 MS/s divisible by 25.");
        var compare = Environment.GetEnvironmentVariable("HCE_RF_AB") == "1";
        var extract = Environment.GetEnvironmentVariable("HCE_EXTRACT");
        var experiments = !string.IsNullOrEmpty(extract)
            ? extract.Select(c => new Measurement(new Variant(c.ToString(), Policy: HarmonicEvidencePolicy.Stationary),
                truth, false)).ToArray()
            : compare ? new[]
        {
            new Variant("baseline"),
            new Variant("stationary", Policy: HarmonicEvidencePolicy.Stationary),
            new Variant("uniform", Policy: new(StationaryRf: true)),
            new Variant("thresholds", Policy: new(MinimumDominance: .20, MinimumConsensus: .55)),
            new Variant("short-window", Policy: HarmonicEvidencePolicy.ShortWindow),
            new Variant("short-rf", Policy: HarmonicEvidencePolicy.ShortWindow with
                { StationaryRf = true, MinimumDominance = .20, MinimumConsensus = .55 })
        }.Select(v => new Measurement(v, truth, false)).ToArray() : new[]
        {
            new Variant("baseline"),
            new Variant("short-window", Policy: HarmonicEvidencePolicy.ShortWindow),
            new Variant("harmonics-4", Baseline with { MinimumHarmonics = 4 }),
            new Variant("harmonics-6", Baseline with { MinimumHarmonics = 6 }),
            new Variant("level-12", Policy: new(MinimumLevelDb: 12)),
            new Variant("level-18", Policy: new(MinimumLevelDb: 18)),
            new Variant("window-2", Baseline with { WindowSeconds = 2 }),
            new Variant("window-5", Baseline with { WindowSeconds = 5 }),
            new Variant("zoom-48ms", Policy: new(ZoomSampleRateHz: 21_333)),
            new Variant("zoom-48ms-recency", Policy: new(ZoomSampleRateHz: 21_333, RecencyWeightedConsensus: true)),
            new Variant("zoom-80ms", Policy: new(ZoomSampleRateHz: 12_800)),
            new Variant("spread-18", Baseline with { MinimumPitchSpreadHz = 18 }),
            new Variant("spread-32", Baseline with { MinimumPitchSpreadHz = 32 }),
            new Variant("dominance-25", Policy: new(MinimumDominance: 0.25)),
            new Variant("consensus-62", Policy: new(MinimumConsensus: 0.62)),
            new Variant("recency", Policy: new(RecencyWeightedConsensus: true)),
            new Variant("weighted-votes", Policy: new(QualityWeightedVotes: true)),
            new Variant("trim-weak", Policy: new(TrimIsolatedWeakOutlier: true)),
            new Variant("recency-and-weight", Policy: new(RecencyWeightedConsensus: true, QualityWeightedVotes: true)),
            new Variant("recency-and-trim", Policy: new(RecencyWeightedConsensus: true, TrimIsolatedWeakOutlier: true)),
            new Variant("zoom-48ms-h4", Baseline with { MinimumHarmonics = 4 }, new(ZoomSampleRateHz: 21_333)),
            new Variant("zoom-80ms-h4", Baseline with { MinimumHarmonics = 4 }, new(ZoomSampleRateHz: 12_800)),
            new Variant("alternate-48ms", Policy: new(ZoomSampleRateHz: 21_333, AlternateWithRaw: true)),
            new Variant("alternate-80ms", Policy: new(ZoomSampleRateHz: 12_800, AlternateWithRaw: true)),
            new Variant("alternate-48ms-recency", Policy: new(ZoomSampleRateHz: 21_333, AlternateWithRaw: true,
                RecencyWeightedConsensus: true)),
            new Variant("alternate-48ms-h4", Baseline with { MinimumHarmonics = 4 },
                new(ZoomSampleRateHz: 21_333, AlternateWithRaw: true))
        }.Where(v => followSeconds == 0 || v.Name is "baseline" or "short-window")
            .Select(v => new Measurement(v, truth, limitWork: followSeconds != 0)).ToArray();

        if (Environment.GetEnvironmentVariable("HCE_V2_AB") is { } variants)
        {
            var v = new HarmonicV2Policy();
            var policies = new Dictionary<string, HarmonicEvidencePolicy>
            {
                ["P"] = HarmonicEvidencePolicy.Baseline, ["V2"] = HarmonicEvidencePolicy.Version2,
                ["stationary"] = HarmonicEvidencePolicy.Stationary,
                ["moving"] = new(V2: v with { FixedBand = false }), ["full"] = new(V2: v with { FullBand = true }),
                ["peaks"] = new(V2: v with { Projection = false }), ["strict"] = new(V2: v with { Partial = false }),
                ["pad150"] = new(V2: v with { PaddingHz = 150 }), ["pad300"] = new(V2: v with { PaddingHz = 300 }),
                ["unguarded"] = new(V2: v with { ToneGuard = false }),
                ["equal"] = new(V2: v with { Weighted = false }), ["prior"] = new(V2: v with { Prior = true }),
                ["divide"] = new(V2: v with { DivideAliases = true }), ["noalias"] = new(V2: v with { CheckAliases = false }),
                ["nohold"] = new(V2: v with { Maintenance = false }),
                ["3s"] = new(V2: v with { MemorySeconds = 3 }), ["6s"] = new(V2: v with { MemorySeconds = 6 }),
                ["18s"] = new(V2: v with { MemorySeconds = 18 }), ["low"] = new(V2: v)
            };
            experiments = variants.Split(',').Select(name => new Measurement(new Variant(name,
                name == "low" ? Baseline with { SpeechLowHz = 150 } : Baseline, policies[name]), truth,
                Environment.GetEnvironmentVariable("HCE_V2_BUDGET") == "1")).ToArray();
        }

        var fft = new SdrConnectIqSpectrum(framesPerSecond: Pace);
        fft.SetReference(Enumerable.Repeat((byte)92, 512).ToArray());
        var detector = new SsbSignalDetector();
        var options = new SsbDetectorOptions();
        var chunk = new byte[rate / Pace * 4];
        using var input = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        if (input.Length % 4 != 0)
            throw new InvalidDataException("Expected little-endian interleaved signed PCM16 IQ.");
        var timestamp = 0L;
        var count = 0;
        var accepts = 0;
        var load = Stopwatch.StartNew();
        while (ReadChunk())
        {
            var sequence = (uint)++count;
            fft.AppendIq(chunk, rate);
            if (!fft.TryGenerate(rate, out var bins, out var end) || bins is null)
                continue;
            accepts++;
            var now = 10 * TimeSpan.TicksPerSecond + count * TimeSpan.TicksPerSecond / Pace;
            timestamp = 10 * TimeSpan.TicksPerSecond + end * TimeSpan.TicksPerSecond / rate;
            var frame = new FtxSpectrumFrame(1, 1, sequence, 1, 0, center, rate,
                (ushort)bins.Length, bins, true) { HasSdrConnectIqFft = true };
            detector.Process(frame, mode, 50, Epoch.AddTicks(now), options);
            // Share the same immutable standard detections; selected HCE never returns to the tracker.
            var detections = detector.GetSnapshot();
            if (truth is double hz)
                detections = detections.Where(d => Math.Abs(d.StandardCarrier(options.CarrierOffsetHz) - hz) <= 550).ToArray();
            foreach (var experiment in experiments)
                experiment.Observe(detections, frame, now, options, Read);
        }
        Console.WriteLine(FormattableString.Invariant(
            $"input={Path.GetFileName(path)} mode={mode} center={center} rate={rate} seconds={count / (double)Pace:F2} frames={accepts} elapsed={load.Elapsed.TotalSeconds:F2}s truth={truth}"));
        foreach (var experiment in experiments)
            experiment.Print();
        return;

        bool ReadChunk()
        {
            if (followSeconds == 0)
                return input.ReadAtLeast(chunk, chunk.Length, false) == chunk.Length;
            var filled = 0;
            while (filled < chunk.Length && load.Elapsed.TotalSeconds < followSeconds)
            {
                var read = input.Read(chunk.AsSpan(filled));
                if (read == 0)
                    System.Threading.Thread.Sleep(10);
                else
                    filled += read;
            }
            return filled == chunk.Length;
        }

        bool Read(FtxSpectrumFrame _, Span<double> power, Span<float> iq, out long captured)
        {
            captured = timestamp;
            return fft.TryGetAnalysisInput(power.Length, iq.Length, out var window)
                && fft.TryCopyAnalysisInput(window, power, iq);
        }
    }

    internal static void ModulateSpeech(string inputPath, string outputPath, SsbMode mode, uint rate, double offset, string? stress = null)
    {
        if (stress is not (null or "--stress" or "--gaps" or "--qsb" or "--burst"))
            throw new ArgumentException("Expected --stress, --gaps, --qsb or --burst.", nameof(stress));
        var (audioRate, samples) = HarmonicAnalysisChecks.ReadWave(inputPath);
        var analytic = HarmonicAnalysisChecks.AnalyticBandpass(samples, audioRate);
        var random = new Random(319);
        var sign = mode == SsbMode.Usb ? 1 : -1;
        Span<byte> pair = stackalloc byte[4];
        using var output = File.Create(outputPath);
        var length = (long)(samples.Length - 1) * rate / audioRate;
        for (long i = 0; i < length; i++)
        {
            var position = i * (double)audioRate / rate;
            var index = 2 * (int)position;
            var fraction = position - (int)position;
            var a = analytic[index] * (1 - fraction) + analytic[index + 2] * fraction;
            var b = sign * (analytic[index + 1] * (1 - fraction) + analytic[index + 3] * fraction);
            var time = i / (double)rate;
            var (sin, cos) = Math.SinCos(2 * Math.PI * offset * time);
            // Deterministic fades, speech gaps and short interfering bursts.
            var gain = stress is "--stress" or "--qsb"
                ? 0.20 + 0.80 * Math.Pow(Math.Sin(Math.PI * time / 2.8), 2) : 1;
            if (stress is "--stress" or "--gaps" && time % 2.4 < 0.24)
                gain = 0;
            var (noiseI, noiseQ) = stress is "--stress" or "--burst" && time % 3.1 < 0.08
                ? Math.SinCos(2 * Math.PI * 910 * time) : (0, 0);
            BinaryPrimitives.WriteInt16LittleEndian(pair, Quantize(gain * (a * cos - b * sin) + noiseI * 0.04));
            BinaryPrimitives.WriteInt16LittleEndian(pair[2..], Quantize(gain * (a * sin + b * cos) + noiseQ * 0.04));
            output.Write(pair);
        }
        return;

        short Quantize(double sample) => (short)Math.Clamp(Math.Round(
            (sample + 0.025 * (random.NextDouble() - 0.5)) * 32768), short.MinValue, short.MaxValue);
    }

    private sealed record Variant(string Name, HarmonicAnalysisSettings? Settings = null,
        HarmonicEvidencePolicy? Policy = null);

    private sealed class Measurement(Variant variant, double? truth, bool limitWork)
    {
        private HarmonicCarrierEstimator? _engine;
        private readonly Dictionary<long, long> _firstSeen = new();
        private readonly HashSet<long> _active = new();
        private readonly List<double> _latency = new();
        private readonly List<double> _errors = new();
        private int _episodes;
        private int _analyses, _grids, _available, _winnerNear;
        private readonly bool _trace = Environment.GetEnvironmentVariable("HCE_TRACE") == "1";
        private readonly bool _rows = Environment.GetEnvironmentVariable("HCE_V2_AB") != null;

        private void Trace(long id, long ticks, double carrier, HarmonicGrid grid, double? winner, double? rival)
        {
            _analyses++;
            var sign = _mode == SsbMode.Usb ? 1 : -1;
            var origin = carrier + sign * grid.OffsetHz;
            if (grid.Quality > 0)
            {
                _grids++;
                if (truth is double hz && Math.Abs(Math.IEEERemainder(hz - origin, grid.PitchHz)) <= 11)
                {
                    _available++;
                    if (Math.Abs((winner ?? 0) - hz) <= 20) _winnerNear++;
                }
            }
            if (_trace)
                Console.WriteLine(FormattableString.Invariant(
                    $"rf,{variant.Name},{id},{ticks/1e7-10:F3},{carrier:F2},{origin:F2},{grid.PitchHz:F2},{grid.Quality:F3},{winner:F2},{rival:F2}"));
        }
        private SsbMode _mode;
        private readonly Dictionary<HarmonicReason, int> _reasons = new();
        private readonly Dictionary<long, long> _budget = new();
        private readonly Dictionary<long, double> _lastFitTime = new();
        private readonly List<double> _fitTimes = new();
        private readonly List<double> _dominanceSamples = new();
        private readonly List<double> _consensusSamples = new();
        private readonly List<double> _rivalSamples = new();
        private readonly HashSet<long> _lockTracks = new();
        private int _aliasLikeRivals;
        private int _rivalsWithPitch;
        private readonly int[] _bySnr = new int[3];
        private readonly int[] _usesBySnr = new int[3];
        private int _total;
        private int _selected;
        private int _locked;
        private int _wrong;
        private int _aliasErrors;
        private int _candidateFits;
        private double _sumError;
        private double _allError;
        private double _classicError;
        private double _dominance;
        private double _agreement;
        private double _rivalDistance;

        internal void Observe(IReadOnlyList<SsbDetection> detections, FtxSpectrumFrame frame, long now,
            SsbDetectorOptions options, HarmonicSpectrumReader reader)
        {
            _mode = detections.Count == 0 ? default : detections[0].Mode;
            _engine ??= new(_rows ? variant.Policy : (variant.Policy ?? HarmonicEvidencePolicy.Baseline) with { TraceRf = Trace }, limitWork);
            if (!_rows && variant.Name.Length == 1) _engine.ExtractionMode = variant.Name[0];
            _engine.Process(detections, frame, now, true, reader, now, 0, options,
                variant.Settings ?? Baseline, diagnostics: true, out var reports);
            if (reports is null)
                return;
            for (var i = 0; i < reports.Count; i++)
            {
                var report = reports[i];
                if (_rows)
                {
                    var r = report;
                    Console.WriteLine(FormattableString.Invariant(
                        $"row,{variant.Name},{now/1e7-10:F3},{r.TrackId},{r.OriginalCarrierHz:F5},{r.OutputCarrierHz:F5},{r.State},{r.Reason},{r.CandidateHz ?? r.EstimatedCarrierHz:F3},{r.SecondCarrierHz:F3},{r.PitchHz:F3},{r.Harmonics},{r.ValidFrames},{r.Evidence:F4},{r.Dominance:F4},{r.Consensus:F4},{r.PitchSpreadHz:F2},{r.CarrierUncertaintyHz:F2},{r.ConfirmationAge:F3},{r.AnalysisTicks/1e7-10:F5},{r.AnalysisMilliseconds:F5},{r.BudgetSkippedFrames},{r.AcceptedFrames},{r.RejectedFrames},{r.FoldedPitchSpreadHz:F2},{r.PhaseAlias:F3}"));
                    continue;
                }
                _engine.WriteExtraction(report);
                _total++;
                _firstSeen.TryAdd(report.TrackId, now);
                if (!report.UsesHarmonicCarrier) _active.Remove(report.TrackId);
                var snr = detections[i].SignalToNoiseDb;
                var band = snr < 6 ? 0 : snr < 10 ? 1 : 2;
                _bySnr[band]++;
                _reasons[report.Reason] = _reasons.GetValueOrDefault(report.Reason) + 1;
                _budget[report.TrackId] = report.BudgetSkippedFrames;
                if (report.AnalysisMilliseconds != 0 &&
                    _lastFitTime.GetValueOrDefault(report.TrackId) != report.AnalysisMilliseconds)
                {
                    _lastFitTime[report.TrackId] = report.AnalysisMilliseconds;
                    _fitTimes.Add(report.AnalysisMilliseconds);
                    if (report.SecondCarrierHz is double next && report.EstimatedCarrierHz is double best)
                    {
                        var separation = Math.Abs(best - next);
                        _dominanceSamples.Add(report.Dominance);
                        _consensusSamples.Add(report.Consensus);
                        _rivalSamples.Add(separation);
                        if (report.PitchHz is double pitch && pitch > 0)
                        {
                            _rivalsWithPitch++;
                            var harmonic = Math.Round(separation / pitch);
                            if (harmonic >= 1 && Math.Abs(separation - harmonic * pitch) <= 12)
                                _aliasLikeRivals++;
                        }
                    }
                }
                if (report.SecondCarrierHz is double rival && report.EstimatedCarrierHz is double estimate)
                {
                    _candidateFits++;
                    _dominance += report.Dominance;
                    _agreement += report.Consensus;
                    _rivalDistance += Math.Abs(estimate - rival);
                }
                if (truth is double expected)
                {
                    _classicError += Math.Abs(expected - report.OriginalCarrierHz);
                    _allError += Math.Abs(expected - report.OutputCarrierHz);
                }
                if (!report.UsesHarmonicCarrier)
                    continue;
                _selected++;
                _usesBySnr[band]++;
                if (report.State == HarmonicLockState.Locked)
                {
                    _locked++;
                    if (_active.Add(report.TrackId))
                    {
                        _episodes++;
                        if (_trace)
                            Console.WriteLine(FormattableString.Invariant(
                                $"lock,{variant.Name},{report.TrackId},{now/1e7-10:F3},{report.OutputCarrierHz:F2},{report.PitchHz:F2}"));
                    }
                    if (_lockTracks.Add(report.TrackId))
                        _latency.Add((now - _firstSeen[report.TrackId]) / 1e7);
                }
                if (truth is not double truthHz)
                    continue;
                var error = Math.Abs(truthHz - report.OutputCarrierHz);
                _sumError += error;
                _errors.Add(error);
                if (error > 25) _wrong++;
                if (error >= 50) _aliasErrors++;
            }
        }

        internal void Print()
        {
            if (_rows) return;
            _latency.Sort();
            _errors.Sort();
            if (Environment.GetEnvironmentVariable("HCE_RF_AB") == "1")
                Console.WriteLine(FormattableString.Invariant(
                    $"ab,{variant.Name},{_total},{_locked},{_selected-_locked},{_episodes},{_lockTracks.Count},{_firstSeen.Count},{_analyses},{_grids},{_available},{_winnerNear},{string.Join(";", _latency.Select(Invariant))},{string.Join(";", _errors.Select(Invariant))}"));
            _fitTimes.Sort();
            _dominanceSamples.Sort();
            _consensusSamples.Sort();
            _rivalSamples.Sort();
            var p95 = Percentile(_fitTimes, 0.95);
            var bands = string.Join(",", _usesBySnr.Zip(_bySnr, (n, d) => $"{n}/{d}"));
            var accuracy = truth.HasValue ? FormattableString.Invariant(
                $" MAE={_classicError / _total:F2}->{_allError / _total:F2} selectedMAE={_sumError / _selected:F2} wrong25={_wrong} wrong50={_aliasErrors}") : "";
            Console.WriteLine(FormattableString.Invariant(
                $"{variant.Name}: HCE={_selected}/{_total} locked={_locked} SNR={bands} fitP95ms={p95:F4} skipped={_budget.Values.Sum()} dom={_dominance / _candidateFits:F3} consensus={_agreement / _candidateFits:F3} rivalHz={_rivalDistance / _candidateFits:F1}{accuracy} trackLocks={_lockTracks.Count} domP10/50/90={Distribution(_dominanceSamples)} consensusP10/50/90={Distribution(_consensusSamples)} rivalHzP10/50/90={Distribution(_rivalSamples)} aliasLike={_aliasLikeRivals}/{_rivalsWithPitch} reasons={string.Join(",", _reasons.Select(r => $"{r.Key}:{r.Value}"))}"));
        }
        private static string Invariant(double value) => value.ToString("F4", System.Globalization.CultureInfo.InvariantCulture);

        private static double Percentile(List<double> sorted, double p) =>
            sorted.Count == 0 ? double.NaN : sorted[Math.Max(0, (int)Math.Ceiling(p * sorted.Count) - 1)];

        private static string Distribution(List<double> sorted) => FormattableString.Invariant(
            $"{Percentile(sorted, .10):F3}/{Percentile(sorted, .50):F3}/{Percentile(sorted, .90):F3}");
    }
}
