using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using FTX1Control.Services;

internal static class SdrConnectWaterfallTimelineChecks
{
    private static readonly byte[] Identity = Enumerable.Range(0, 256).Select(i => (byte)i).ToArray();
    private static long Ms(double milliseconds) => (long)Math.Round(milliseconds * Stopwatch.Frequency / 1000d);
    private static FtxSpectrumFrame Frame(byte[] data, uint stream = 1) =>
        new(1, 0, 1, stream, 0, 7_100_000, 48_000, (ushort)data.Length, data, true);

    internal static void Run()
    {
        CheckAggregationAndLifecycle();
        var started = Process.GetCurrentProcess().TotalProcessorTime;
        var watch = Stopwatch.StartNew();
        var cases = 0;
        foreach (var fft in new[] { 15, 25, 30, 40, 50, 60 })
        foreach (var lines in new[] { 10, 15, 20, 25, 30, 40, 50, 60 })
        foreach (var pattern in Enumerable.Range(0, 6))
        {
            var result = Simulate(fft, lines, pattern);
            Assert(result.After.Count >= 4 * lines - 2 && result.After.Count <= 5 * lines,
                $"Incorrect line rate: FFT={fft}, lines={lines}, pattern={pattern}, count={result.After.Count}.");
            Assert(result.MultiLine == 0,
                $"More than one line moved per simulated UI tick: FFT={fft}, lines={lines}, pattern={pattern}.");
            if (pattern != 5)
            {
                var intervals = result.After.Zip(result.After.Skip(1), (a, b) => b - a).ToArray();
                var expected = 1000d / lines;
                Assert(intervals.All(interval => Math.Abs(interval - expected) <= 1000d / 240 + 0.01),
                    $"Irregular history movement: FFT={fft}, lines={lines}, pattern={pattern}.");
            }
            if (fft == 50 && (lines == 20 || lines == 40) && pattern == 0)
            {
                Console.WriteLine($"FFT {fft}, {lines} lines/s, simulated 240 Hz UI:");
                Print("before", result.Before);
                Print("after", result.After);
                Console.WriteLine($"  initial delay={result.FirstDelayMs:F3} ms; multi-line advances={result.MultiLine}");
            }
            cases++;
        }
        watch.Stop();
        var cpu = Process.GetCurrentProcess().TotalProcessorTime - started;
        Console.WriteLine($"{cases} simulated cadence cases passed; simulation wall={watch.Elapsed.TotalMilliseconds:F1} ms, CPU={cpu.TotalMilliseconds:F1} ms.");
        MeasureAggregation();
    }

    private static void CheckAggregationAndLifecycle()
    {
        var timeline = new SdrConnectWaterfallTimeline(20);
        var start = Stopwatch.Frequency;
        timeline.Add(Frame([1, 8, 2]), start, Identity, 50, 1000);
        timeline.Add(Frame([9, 3, 2]), start + Ms(20), Identity, 50, 1000);
        timeline.Add(Frame([1, 1, 10]), start + Ms(40), Identity, 50, 1000);
        Assert(timeline.GetSnapshot().Count == 0, "An incomplete bucket was presented.");
        Assert(timeline.Advance(start + Ms(50)), "The first deadline did not advance.");
        var first = timeline.GetSnapshot();
        Assert(first.Count == 1 && first[0].Frames[0].SpectrumData.SequenceEqual(new byte[] { 9, 8, 10 }),
            "The bucket did not preserve narrow peaks.");
        timeline.Add(Frame([40, 40, 40]), start + Ms(60), Identity, 50, 1000);
        Assert(first[0].Frames[0].SpectrumData.SequenceEqual(new byte[] { 9, 8, 10 }),
            "A published line was mutated.");
        timeline.Advance(start + Ms(100));
        timeline.Advance(start + Ms(350));
        var beforePause = timeline.GetSnapshot().Count;
        timeline.Add(Frame([7, 7, 7]), start + Ms(1_000), Identity, 50, 1000);
        Assert(!timeline.Advance(start + Ms(1_040)), "Restart presented an incomplete line.");
        timeline.Advance(start + Ms(1_050));
        Assert(timeline.GetSnapshot().Count == beforePause + 1, "Restart generated fictional catch-up history.");
        timeline.SetSpeed(40);
        timeline.Add(Frame([5, 5, 5]), start + Ms(1_060), Identity, 50, 1000);
        Assert(timeline.Advance(start + Ms(1_085)), "Speed change did not establish a new deadline.");
        timeline.Add(Frame([6, 6, 6], stream: 2), start + Ms(1_100), Identity, 50, 1000);
        Assert(timeline.GetSnapshot().Count == 0, "A new stream retained the previous stream's lines.");
        timeline.Advance(start + Ms(1_125));
        timeline.Clear();
        Assert(timeline.GetSnapshot().Count == 0, "Clear retained waterfall lines.");

        var hidden = new SdrConnectWaterfallTimeline(60);
        for (var i = 0; i < 15 * 10; i++)
        {
            var time = start + (long)((Int128)i * Stopwatch.Frequency / 15);
            hidden.Add(Frame([1, 2, 3]), time, Identity, 15, 1000);
            hidden.Advance(time);
        }
        Assert(hidden.GetSnapshot().Count == 512, "Hidden history did not retain the last 512 lines.");

        var shortTimeout = new SdrConnectWaterfallTimeline(40);
        shortTimeout.Add(Frame([1, 2, 3]), start, Identity, 50, 100);
        shortTimeout.Advance(start + Ms(100));
        var oldCount = shortTimeout.GetSnapshot().Count;
        shortTimeout.Add(Frame([4, 5, 6]), start + Ms(200), Identity, 50, 100);
        shortTimeout.Advance(start + Ms(225));
        Assert(shortTimeout.GetSnapshot().Count == oldCount + 1,
            "The source timeout was filled with fictional lines.");

        var fractional = new SdrConnectWaterfallTimeline(60);
        fractional.Add(Frame([1, 2, 3]), start, Identity, 60, 1000);
        for (var slot = 1; slot <= 600; slot++)
        {
            var deadline = start + (long)(((Int128)slot * Stopwatch.Frequency + 59) / 60);
            fractional.Add(Frame([1, 2, 3]), deadline - 1, Identity, 60, 1000);
            Assert(fractional.Advance(deadline), "A fractional deadline was missed.");
            Assert(fractional.GetSnapshot()[^1].Timestamp == deadline, "Fractional deadlines drifted.");
        }
    }

    private static (List<double> Before, List<double> After, int MultiLine, double FirstDelayMs)
        Simulate(int fft, int lines, int pattern)
    {
        const int seconds = 5;
        var start = Stopwatch.Frequency;
        var timeline = new SdrConnectWaterfallTimeline(lines);
        var old = new OsdWaterfallHistory(lines);
        var before = new List<double>();
        var after = new List<double>();
        var arrivals = new List<long>();
        var previous = start - 1;
        for (var i = 0; i < fft * seconds; i++)
        {
            if (pattern == 4 && i > 0 && i % 17 == 0)
                continue;
            if (pattern == 5 && i * 1000d / fft >= 2_000 && i * 1000d / fft < 2_600)
                continue;
            var jitter = pattern switch
            {
                1 => (i % 5 - 2),
                2 => (i % 3 - 1) * 5,
                3 when i % 31 == 15 => 20 + i / 31 % 4 * 10,
                _ => 0
            };
            var time = start + Ms(i * 1000d / fft + jitter);
            time = Math.Max(previous + 1, time);
            arrivals.Add(time);
            previous = time;
        }
        var frame = Frame([10, 20, 30, 40]);
        var next = 0;
        var oldIdentity = 0L;
        var priorCount = 0;
        var multiLine = 0;
        for (var tick = 0; tick <= seconds * 240; tick++)
        {
            var now = start + (long)((Int128)tick * Stopwatch.Frequency / 240);
            while (next < arrivals.Count && arrivals[next] <= now)
            {
                var received = arrivals[next++];
                timeline.Add(frame, received, Identity, fft, 1000);
                old.AddNormalized(frame, received, Identity);
                var oldSnapshot = old.GetSnapshot();
                if (oldSnapshot.Count > 0 && oldSnapshot[^1].Identity != oldIdentity)
                {
                    oldIdentity = oldSnapshot[^1].Identity;
                    before.Add((received - start) * 1000d / Stopwatch.Frequency);
                }
            }
            timeline.Advance(now);
            var count = timeline.GetSnapshot().Count;
            if (count > priorCount)
            {
                if (count - priorCount > 1)
                    multiLine++;
                after.Add((now - start) * 1000d / Stopwatch.Frequency);
                priorCount = count;
            }
        }
        return (before, after, multiLine, after.Count > 0
            ? after[0] - (arrivals[0] - start) * 1000d / Stopwatch.Frequency : double.NaN);
    }

    internal static void Print(string label, List<double> timestamps)
    {
        var intervals = timestamps.Zip(timestamps.Skip(1), (a, b) => b - a).OrderBy(x => x).ToArray();
        var mean = intervals.Average();
        var deviation = Math.Sqrt(intervals.Average(x => (x - mean) * (x - mean)));
        double Percentile(double p) => intervals[(int)Math.Ceiling(p * intervals.Length) - 1];
        Console.WriteLine($"  {label}: mean={mean:F3} ms, SD={deviation:F3}, P95={Percentile(.95):F3}, P99={Percentile(.99):F3}, max={intervals[^1]:F3}, rate={1000 / mean:F3}/s");
    }

    private static void MeasureAggregation()
    {
        var data = Enumerable.Range(0, 32768).Select(i => (byte)(i % 256)).ToArray();
        var frame = Frame(data);
        foreach (var clocked in new[] { false, true })
        {
            var oldPanorama = new OsdWaterfallHistory(20);
            var oldTuning = new OsdWaterfallHistory(40);
            var panorama = new SdrConnectWaterfallTimeline(20);
            var tuning = new SdrConnectWaterfallTimeline(40);
            var start = Stopwatch.Frequency;
            var nextFft = 0;
            var allocated = GC.GetAllocatedBytesForCurrentThread();
            var cpu = Process.GetCurrentProcess().TotalProcessorTime;
            var wall = Stopwatch.StartNew();
            for (var tick = 0; tick <= 4 * 240; tick++)
            {
                var now = start + (long)((Int128)tick * Stopwatch.Frequency / 240);
                while (nextFft < 200 && start + (long)((Int128)nextFft * Stopwatch.Frequency / 50) <= now)
                {
                    var received = start + (long)((Int128)nextFft++ * Stopwatch.Frequency / 50);
                    if (clocked)
                    {
                        panorama.Add(frame, received, Identity, 50, 1000);
                        tuning.Add(frame, received, Identity, 50, 1000);
                    }
                    else
                    {
                        oldPanorama.AddNormalized(frame, received, Identity);
                        oldTuning.AddNormalized(frame, received, Identity);
                        _ = oldPanorama.GetSnapshot();
                        _ = oldTuning.GetSnapshot();
                    }
                }
                if (clocked)
                {
                    if (panorama.Advance(now)) _ = panorama.GetSnapshot();
                    if (tuning.Advance(now)) _ = tuning.GetSnapshot();
                }
            }
            wall.Stop();
            cpu = Process.GetCurrentProcess().TotalProcessorTime - cpu;
            allocated = GC.GetAllocatedBytesForCurrentThread() - allocated;
            Console.WriteLine($"Synthetic 32768-bin history {(clocked ? "after" : "before")}: CPU={cpu.TotalMilliseconds:F1} ms, wall={wall.Elapsed.TotalMilliseconds:F1} ms, allocations={allocated / 1024d / 1024:F2} MiB per 4 s of simulated input (no UI/raster).");
        }
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
