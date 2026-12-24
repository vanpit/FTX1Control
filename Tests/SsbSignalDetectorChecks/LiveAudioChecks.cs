using System;
using System.IO;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Collections.Generic;
using System.Threading;
using System.Text.Json;
using FTX1Control.Services;

internal static class LiveAudioChecks
{
    static void Check(bool value, string message)
    {
        if (!value) throw new InvalidOperationException(message);
    }

    internal static void Run(string? manifest)
    {
        const int center = 7100000;
        long now = 100 * TimeSpan.TicksPerSecond;
        var utc = DateTime.UtcNow;
        foreach (var mode in new[] { SsbMode.Lsb, SsbMode.Usb })
        {
            var low = center + (mode == SsbMode.Lsb ? -2900 : 300);
            var rx = new AudioReceiver(center, mode, low, low + 2600, 0, 0, center, 0);
            var d = new SsbDetection(center, mode, 1, 25, 2600, utc.AddSeconds(-3), utc)
                { BandStartFrequencyHz = rx.Low, BandEndFrequencyHz = rx.High };
            foreach (var diff in new[] { 0d, .49, -.49, 23, -42 })
            {
                double hz = center - diff;
                var rf = d with { HarmonicEstimate = new(hz, HarmonicLockState.Locked, 85,
                    HarmonicReason.None, HarmonicSpectrumSource.LocalIqFft, 16),
                    HarmonicValidUntilTicks = now + 5 * TimeSpan.TicksPerSecond };
                var evidence = new AudioEvidence(rx, now - HarmonicAudio.Delay, now - HarmonicAudio.Delay,
                    HarmonicLockState.Locked, HarmonicReason.None, hz);
                foreach (var ink in Enum.GetValues<CarrierInk>())
                {
                    var row = ink is CarrierInk.Rf or CarrierInk.Agreement ? rf : d;
                    var match = ink is CarrierInk.Audio or CarrierInk.Agreement ?
                        AudioMatch.Find([row], 0, evidence, now, utc) : default;
                    foreach (var marks in new[] { new AudioMarkers(match, default, 20, 5), new AudioMarkers(default, match, 20, 5) })
                    {
                        var marker = marks.Select(row, hz, now, out _);
                        Check(marker.Ink == ink && marker.Hz == hz && marker.Difference(center) == Math.Round(diff)
                            && marker.HasLine(center) == (Math.Abs(diff) >= .5), "Wrong marker or difference");
                    }
                }
                foreach (int gap in new[] { 20, 21, -21 })
                {
                    var marks = new AudioMarkers(new(rf, hz + gap, now), default, 20, 5);
                    var marker = marks.Select(rf, center, now, out var delta);
                    Check(marker.Hz == hz && delta == gap && marker.Ink == (gap == 20 ? CarrierInk.Agreement : CarrierInk.Rf),
                        "Agreement boundary or RF priority");
                }
                Check(AudioMatch.Find([d, d with { FrequencyHz = center + 80 }], 0, evidence, now, utc) == default, "Ambiguous");
                Check(AudioMatch.Find([d with { Mode = mode == SsbMode.Usb ? SsbMode.Lsb : SsbMode.Usb }], 0, evidence, now, utc) == default, "Sideband");
                Check(AudioMatch.Find([d with { BandStartFrequencyHz = center + 9000 }], 0, evidence, now, utc) == default, "Filter");
                Check(AudioMatch.Find([d], 0, evidence, now + TimeSpan.TicksPerSecond, utc) == default, "Stale");
                foreach (var state in Enum.GetValues<HarmonicLockState>())
                    Check((AudioMatch.Find([d], 0, evidence with { State = state }, now, utc).Detection != null)
                        == HceCoverage.Valid(state), "State gate");
                Check(default(AudioMarkers).Select(d, null, now, out _).Hz == null, "Invented 0 Hz");
                Check(default(AudioMarkers).Select(rf, center, now + 6 * TimeSpan.TicksPerSecond, out _).Ink == CarrierInk.Standard,
                    "RF expiry");
            }
        }
        Console.WriteLine("PASS marker sources, rounding, sidebands, matching, ambiguity, freshness and expiry");
        var stats = new HceCoverage();
        var previous = HarmonicLockState.Acquiring;
        foreach (var state in new[] { HarmonicLockState.Locked, HarmonicLockState.Hold, HarmonicLockState.Locked,
                     HarmonicLockState.Hold, HarmonicLockState.Fallback, HarmonicLockState.Locked })
        {
            stats.Observe(previous, state, HarmonicReason.HoldExpired);
            previous = state;
        }
        var summary = JsonSerializer.SerializeToElement(stats.Snapshot());
        Check(summary.GetProperty("episodes").GetInt32() == 2 && summary.GetProperty("hold").GetInt32() == 2
            && summary.GetProperty("locked").GetInt32() == 3 && summary.GetProperty("losses").GetProperty("HoldExpired").GetInt32() == 1,
            "HOLD counted as new lock or loss");
        var channel = new HarmonicAudio();
        var receiver = new AudioReceiver(center, SsbMode.Usb, center + 300, center + 2900, 1, 1, center, 0);
        var block = new List<float>(new float[4800]);
        channel.Configure(receiver, 1, now);
        channel.Push(block, 48000, 1, now);
        now += 2 * HarmonicAudio.Delay;
        channel.Push(block, 48000, 1, now);
        Check(SpinWait.SpinUntil(() => channel.Configure(receiver, 1, now).Sample == now - HarmonicAudio.Delay, 2000),
            "48 kHz worker or latency");
        Check(channel.Configure(receiver, 1, now).State == HarmonicLockState.Acquiring, "Silence created a lock");
        foreach (var next in new AudioReceiver?[] { receiver with { Hz = center + 1 }, receiver with { FilterKey = 2 },
                     receiver with { Mode = SsbMode.Lsb }, null, receiver with { TxRevision = 2 }, receiver })
        {
            Check(channel.Configure(next, 1, now).Sample == 0, "Previous channel survived change");
            if (next == null) continue;
            now += 2 * HarmonicAudio.Delay;
            channel.Push(block, 48000, 1, now);
            Check(SpinWait.SpinUntil(() => channel.Configure(next, 1, now).Sample > 0, 2000), "No fresh PCM");
        }
        Check(channel.Configure(receiver, 2, now).Sample == 0, "Session rollover");
        channel.Push(block, 48000, 1, now + TimeSpan.TicksPerSecond);
        Check(channel.Configure(receiver, 2, now + TimeSpan.TicksPerSecond).Sample == 0, "Old WASAPI callback");
        Console.WriteLine("PASS 48 kHz worker, delay, silence, VFO, filter, mode, TX and session resets");
        if (manifest == null) return;
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        int n = 0, locks = 0, hold = 0, bad = 0, episodes = 0, resampledLocks = 0, resampledBad = 0;
        var input48 = new float[3120];
        double max = 0;
        foreach (string line in File.ReadLines(manifest))
        {
            var f = line.Split('|');
            if (!f[0].EndsWith("_flat.f32")) continue;
            var pcm = MemoryMarshal.Cast<byte,float>(File.ReadAllBytes(f[0]).AsSpan());
            var truth = double.Parse(Path.GetFileName(f[0]).Split('-')[3]);
            int dial = int.Parse(f[1]);
            var mode = Enum.Parse<SsbMode>(f[2], true);
            int low = dial + (mode == SsbMode.Lsb ? -2900 : 300);
            var rx = new AudioReceiver(dial, mode, low, low + 2600, 0, 0, dial, 0);
            var engine = new HarmonicAudio();
            var at48 = new HarmonicAudio();
            bool valid = false;
            foreach (string t in f[3].Split(','))
            {
                int end = (int)Math.Round(double.Parse(t) * 16000);
                for (int j = 0; j < input48.Length; j++)
                {
                    int source = end - 1024 - 8 + j / 3;
                    input48[j] = pcm[source] + (pcm[source+1] - pcm[source]) * (j % 3 / 3f);
                }
                var test48 = at48.Analyze(rx, 48000, TimeSpan.FromSeconds(10 + double.Parse(t)).Ticks, input48);
                if (test48.State == HarmonicLockState.Locked) resampledLocks++;
                if (test48.Carrier is double f48 && Math.Abs(f48 - truth) > 20) resampledBad++;
                var r = engine.Analyze(rx, 16000, TimeSpan.FromSeconds(10 + double.Parse(t)).Ticks,
                    pcm.Slice(end - 1024 - 24, 1048));
                n++;
                if (r.State == HarmonicLockState.Locked)
                {
                    if (!valid) episodes++;
                    locks++;
                }
                if (r.State == HarmonicLockState.Hold) hold++;
                valid = HceCoverage.Valid(r.State);
                if (valid)
                {
                    double error = Math.Abs(r.Carrier!.Value - truth);
                    max = Math.Max(max, error);
                    if (error > 20) bad++;
                }
            }
        }
        Console.WriteLine($"PCM N={n} LOCKED={locks} HOLD={hold} episodes={episodes} max={max:F2} Hz bad={bad}");
        Check(n == 3792 && locks == 97 && hold == 1021 && episodes == 16 && bad == 0, "C replay regression");
        Console.WriteLine($"48 kHz resampling: LOCKED={resampledLocks} bad={resampledBad}");
        Check(resampledLocks > 0 && resampledBad == 0, "48 kHz conversion");
    }
}
