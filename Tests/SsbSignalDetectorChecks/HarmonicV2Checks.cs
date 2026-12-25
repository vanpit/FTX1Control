using System;
using System.Collections.Generic;
using System.Linq;
using FTX1Control.Services;

internal static partial class HarmonicAnalysisChecks
{
    internal static void RunV2()
    {
        foreach (var policy in new[] { HarmonicEvidencePolicy.Baseline, HarmonicEvidencePolicy.Version2 })
        {
            var name = policy.V2 == null ? "P" : "V2";
            var before = GC.GetAllocatedBytesForCurrentThread();
            var states = new HarmonicTrackState[100];
            for (var i = 0; i < states.Length; i++)
                states[i] = new(i, SsbMode.Usb, DateTime.UnixEpoch, Carrier, 2600, Defaults, policy);
            var bytes = (GC.GetAllocatedBytesForCurrentThread() - before) / states.Length;
            GC.KeepAlive(states);
            Console.WriteLine($"{name} allocated bytes/track including reference: {bytes}");
            foreach (var mode in new[] { SsbMode.Usb, SsbMode.Lsb })
            {
                var sign = mode == SsbMode.Usb ? 1 : -1;
                var offsets = new[] { 0,25,50,100,150,200,250,300,400,500 }
                    .SelectMany(x => new[] { x, -x }).Distinct().ToArray();
                var engine = new HarmonicCarrierEstimator(policy, false);
                var detections = offsets.Select(x => Detection(mode) with
                {
                    EstimatedFrequencyHz = Carrier + x + sign * Options.CarrierOffsetHz
                }).ToArray();
                var tracks = detections.Select((d, i) => new HarmonicTrackState(i, mode, d.FirstDetectedUtc,
                    Base(d), d.BandwidthHz, Defaults, policy)).ToArray();
                var errors = new List<double>();
                var acquired = new HashSet<int>();
                int fixes = 0, broken = 0, baseCorrect = 0;
                for (var i = 0; i < 65; i++)
                {
                    var t = 1 + .1 * i;
                    var power = MakeSpectrum(Signal.Voice, mode, 126 + 30 * Math.Sin(t * 3.2), t, .008, 1, Size, i, 8);
                    for (var j = 0; j < tracks.Length; j++)
                    {
                        var d = detections[j];
                        Analyze(engine, tracks[j], d, power, Size, Ticks(t), Defaults);
                        var r = tracks[j].GetResult(Ticks(t), Base(d), Defaults);
                        var was = SsbSignalDetector.RoundAbsoluteFrequency(Base(d), 500) == (long)Rf;
                        var ok = SsbSignalDetector.RoundAbsoluteFrequency(r.OutputCarrierHz, 500) == (long)Rf;
                        if (was) baseCorrect++;
                        if (ok && !was) fixes++;
                        if (was && !ok) broken++;
                        if (!r.UsesHarmonicCarrier) continue;
                        Require(Math.Abs(r.OutputCarrierHz - Base(d)) <= 500, "Search limit exceeded");
                        acquired.Add(offsets[j]);
                        errors.Add(Math.Abs(r.OutputCarrierHz - Carrier));
                    }
                }
                Console.WriteLine($"{name} {mode} offsets {acquired.Count}/19 used {errors.Count}/1235 max {errors.DefaultIfEmpty().Max():F3} grid base {baseCorrect} fixed {fixes} broken {broken}; missed {string.Join(',', offsets.Except(acquired))}");
                if (policy.V2 != null)
                    Require(acquired.Count == 19 && errors.Max() < 10 && broken == 0, "Incorrect V2 offset sweep");
                foreach (var signal in Enum.GetValues<Signal>())
                {
                    var d = Detection(mode);
                    var track = new HarmonicTrackState(1, mode, d.FirstDetectedUtc, Base(d), d.BandwidthHz, Defaults, policy);
                    int used = 0, wrong = 0;
                    for (var i = 0; i < 110; i++)
                    {
                        var t = 1 + .1 * i;
                        var f0 = signal switch
                        {
                            Signal.OctaveComb => i % 12 >= 6 ? 264 : 132,
                            Signal.StaticComb or Signal.Overlap => 132,
                            _ => 121 + 22 * Math.Sin(t * 3) + 10 * Math.Sin(t * 8)
                        };
                        var shift = signal == Signal.Voice ? .55 * t : 0;
                        var p = MakeSpectrum(signal, mode, f0, t, .008, 0, Size, i, rfShift: shift);
                        Analyze(engine, track, d, p, Size, Ticks(t), Defaults);
                        var r = track.GetResult(Ticks(t), Base(d), Defaults);
                        if (!r.UsesHarmonicCarrier) continue;
                        used++;
                        if (Math.Abs(r.OutputCarrierHz - Carrier - shift) > 20) wrong++;
                    }
                    Console.WriteLine($"{name} {mode} {signal}: used {used}, away from first RF >20 Hz {wrong}");
                    if (policy.V2 == null) continue;
                    if (signal is Signal.Voice or Signal.Adjacent or Signal.Clipped)
                        Require(used > 0 && wrong == 0, "Missed or incorrect " + signal);
                    else if (signal != Signal.TwoVoices)
                        Require(used == 0, "False precision on " + signal);
                }
            }
        }
        CheckV2Lifetime();
        CheckV2Publication();
        CompareWindows();
        Console.WriteLine("PASS HCE V2");
    }

    private static void CompareWindows()
    {
        var d = Detection(SsbMode.Usb);
        foreach (var size in new[] { 1024, 2048, 4096 })
        foreach (var hann in new[] { true, false })
        {
            var policy = HarmonicEvidencePolicy.Version2;
            var engine = new HarmonicCarrierEstimator(policy, false);
            var track = new HarmonicTrackState(1, d.Mode, d.FirstDetectedUtc, Base(d), d.BandwidthHz, Defaults, policy);
            int fits = 0, locked = 0;
            var worst = 0d;
            for (var i = 0; i < 80; i++)
            {
                var t = 1 + .2 * i;
                var p = MakeSpectrum(Signal.Voice, d.Mode, 145 + 32 * Math.Sin(3 * t), t, .02, 2, size, i,
                    slope: 96 * Math.Cos(3 * t), hann: hann);
                Analyze(engine, track, d, p, size, Ticks(t), Defaults);
                var r = track.GetResult(Ticks(t), Base(d), Defaults);
                if (r.Harmonics > 0) fits++;
                if (r.State != HarmonicLockState.Locked) continue;
                locked++;
                worst = Math.Max(worst, Math.Abs(r.OutputCarrierHz - Carrier));
            }
            Console.WriteLine($"window {size} Hann={hann} fits {fits}/80 locked {locked} worst {worst:F2}");
        }
    }

    private static void CheckV2Publication()
    {
        var hce = new HarmonicCarrierEstimator(HarmonicEvidencePolicy.Version2, false);
        var d = Detection(SsbMode.Usb);
        var time = 0L;
        var bins = new double[Size];
        var frame = new FtxSpectrumFrame(1, 1, 0, 1, 0, (ulong)Rf, Rate, Size, new byte[Size], true)
            { HasSdrConnectIqFft = true };
        var options = Options with { FrequencyRasterHz = 500 };
        HarmonicAnalysisResult Sample(int i, SsbDetection detection, long epoch, HarmonicAnalysisSettings settings)
        {
            time = Ticks(1 + .1 * i);
            bins = MakeSpectrum(Signal.Voice, detection.Mode, 140 + 33 * Math.Sin(3.1 * i * .1),
                1 + i * .1, .007, 0, Size, i);
            var output = hce.Process([detection], frame with { SequenceNumber = (uint)i }, time, true, Read,
                time, epoch, options, settings, true, out var diagnostics);
            var r = diagnostics!.Single();
            Require(output.Single().FrequencyHz == (r.UsesHarmonicCarrier ? (long)Rf : detection.FrequencyHz),
                "V2 raster or fallback differs from publication");
            return r;
        }
        bool Read(FtxSpectrumFrame _, Span<double> power, Span<float> iq, out long stamp)
        {
            stamp = time;
            bins.CopyTo(power);
            return true;
        }
        for (var i = 1; i < 40; i++) Sample(i, d, 1, Defaults);
        var r = Sample(40, d, 1, Defaults);
        Require(r.UsesHarmonicCarrier && Math.Abs(r.OutputCarrierHz - Carrier) < 3, "Missing pre-raster RF");
        var muted = Sample(41, d, 1, Defaults with { CorrectCarrier = false });
        Require(!muted.UsesHarmonicCarrier && muted.TrackId == r.TrackId, "Output toggle discarded evidence");
        var replacement = d with { FirstDetectedUtc = d.FirstDetectedUtc.AddMilliseconds(10) };
        var next = Sample(42, replacement, 1, Defaults);
        Require(!next.UsesHarmonicCarrier && next.TrackId != r.TrackId, "New station inherited old RF");
        var changed = Sample(43, replacement, 2, Defaults);
        Require(changed.TrackId != next.TrackId, "Epoch reused old evidence");
        var side = Sample(44, Detection(SsbMode.Lsb), 2, Defaults);
        Require(side.TrackId != changed.TrackId && !side.UsesHarmonicCarrier, "Sideband reused history");
        hce.Process([], null, 0, false, null, time, 2, options, Defaults, false, out _);
        Require(Sample(45, Detection(SsbMode.Lsb), 2, Defaults).TrackId != side.TrackId, "Lost track retained");
    }

    private static void CheckV2Lifetime()
    {
        var settings = Defaults with { HoldSeconds = 1 };
        var h = new HarmonicRfEvidence(Carrier, 1, settings, new());
        HarmonicAnalysisResult Step(int i, double delta = 0, bool silence = false)
        {
            var now = Ticks(1 + .1 * i);
            var p = 108 + (i * 13 % 65) + Math.Sin(i);
            var grid = new HarmonicGrid(delta, p, .86, 2, 2, 2, .8, .83, 300, 2600, 9);
            h.Observe(now, Carrier, silence ? default : grid, HarmonicReason.InsufficientHarmonics);
            return h.Publish(default(HarmonicAnalysisResult) with { OriginalCarrierHz = Carrier }, now, settings, false);
        }
        for (var i = 0; i < 30; i++) Step(i);
        var r = Step(30);
        Require(r.State == HarmonicLockState.Locked, "No V2 acquisition");
        Require(Step(30).AcceptedFrames == r.AcceptedFrames, "Repeated sample counted");
        Require(Step(31, silence: true).State == HarmonicLockState.Hold, "Pause discarded lock");
        Step(32, 54);
        Step(33, 54);
        Require(!Step(34, 54).UsesHarmonicCarrier, "Old RF survived three contradictions");
        for (var i = 35; i < 66; i++) Step(i, 54);
        Require(Math.Abs(Step(66, 54).OutputCarrierHz - Carrier - 54) < 1, "Failed to reacquire");
        for (var i = 67; i < 79; i++) Step(i, silence: true);
        Require(!Step(79, silence: true).UsesHarmonicCarrier, "Expired hold leaked");
        Require(!Step(100).UsesHarmonicCarrier, "Gap reused evidence");
    }
}
