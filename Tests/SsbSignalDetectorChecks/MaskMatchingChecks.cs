using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using FTX1Control.Services;

internal static class MaskMatchingChecks
{
    private static readonly DateTime Now = new(2026, 1, 1, 0, 0, 10, DateTimeKind.Utc);

    internal static void Run()
    {
        var random = new Random(747);
        for (var trial = 0; trial < 500; trial++)
        {
            var old = Masks(random, random.Next(0, 45), true);
            var current = Masks(random, random.Next(0, 45), false);
            var expected = Reference(old, current, 10, Now, TimeSpan.FromSeconds(2));
            var actual = SsbSignalDetector.StabilizeNarrowbandMasks(old, current, 10, Now,
                TimeSpan.FromSeconds(2));
            if (!expected.SequenceEqual(actual))
                throw new InvalidOperationException($"Mask matching differs from the original algorithm in trial {trial}.");
        }
        var overlapping = new[]
        {
            Mask(14_200_000, 14_250_000, Now),
            Mask(14_210_000, 14_210_020, Now),
            Mask(14_220_000, 14_220_020, Now)
        };
        var boundary = new[]
        {
            Mask(14_249_990, 14_250_010, Now),
            Mask(14_210_030, 14_210_050, Now),
            Mask(Math.BitIncrement(14_220_030d), 14_220_050, Now)
        };
        if (!Reference(overlapping, boundary, 10, Now, TimeSpan.FromSeconds(2)).SequenceEqual(
            SsbSignalDetector.StabilizeNarrowbandMasks(overlapping, boundary, 10, Now, TimeSpan.FromSeconds(2))))
            throw new InvalidOperationException("Mask matching differs at nested ranges or floating-point boundaries.");
        Console.WriteLine("PASS 500 randomized mask matching comparisons");
    }

    internal static void Benchmark()
    {
        foreach (var count in new[] { 100, 500, 1000 })
        {
            var old = Enumerable.Range(0, count).Select(i => Mask(i * 100, i * 100 + 20, Now)).ToArray();
            var current = Enumerable.Range(0, count).Select(i => Mask(i * 100 + 5, i * 100 + 25, Now)).ToArray();
            var expected = Reference(old, current, 10, Now, TimeSpan.FromSeconds(2));
            var actual = SsbSignalDetector.StabilizeNarrowbandMasks(old, current, 10, Now,
                TimeSpan.FromSeconds(2));
            if (!expected.SequenceEqual(actual))
                throw new InvalidOperationException($"Mask benchmark output mismatch for {count} masks.");
            var iterations = count == 100 ? 100 : count == 500 ? 20 : 10;
            var before = Measure(() => Reference(old, current, 10, Now, TimeSpan.FromSeconds(2)), iterations);
            var after = Measure(() => SsbSignalDetector.StabilizeNarrowbandMasks(old, current, 10, Now,
                TimeSpan.FromSeconds(2)), iterations);
            Console.WriteLine($"{count} masks: before {before:F3} ms; after {after:F3} ms; speedup {before / after:F1}x");
        }
    }

    private static double Measure(Action action, int iterations)
    {
        action();
        var timer = Stopwatch.StartNew();
        for (var i = 0; i < iterations; i++) action();
        return timer.Elapsed.TotalMilliseconds / iterations;
    }

    private static SsbNarrowbandMask[] Masks(Random random, int count, bool previous)
    {
        var masks = new SsbNarrowbandMask[count];
        for (var i = 0; i < count; i++)
        {
            var start = 14_200_000 + random.Next(0, 60) * 10;
            var mask = Mask(start, start + random.Next(0, 9) * 10, Now.AddSeconds(-random.Next(0, 5)));
            if (previous && random.Next(2) == 0)
            {
                var shift = random.Next(-10, 11) * 10;
                mask = mask with { LastObservedStartHz = mask.StartHz + shift,
                    LastObservedEndHz = mask.EndHz + shift, GeometrySinceUtc = Now.AddSeconds(-random.Next(0, 5)) };
            }
            masks[i] = mask;
        }
        return masks;
    }

    private static SsbNarrowbandMask Mask(double start, double end, DateTime confirmed) =>
        new((start + end) / 2, end - start, 0.9, start, end, confirmed);

    // Reference implementation from 77eaac6, retained to check matching and benchmark equivalence.
    private static IReadOnlyList<SsbNarrowbandMask> Reference(IReadOnlyList<SsbNarrowbandMask> previous,
        IReadOnlyList<SsbNarrowbandMask> detected, double spacing, DateTime now, TimeSpan release)
    {
        var choices = detected.Select(current => previous.Select((old, index) => new
            {
                Index = index,
                Gap = Math.Max(0, Math.Max((old.LastObservedStartHz ?? old.StartHz) - current.EndHz,
                    current.StartHz - (old.LastObservedEndHz ?? old.EndHz))),
                Distance = Math.Abs(((old.LastObservedStartHz ?? old.StartHz)
                    + (old.LastObservedEndHz ?? old.EndHz)) / 2 - current.FrequencyHz),
                Epsilon = Math.Max(Math.Abs(old.FrequencyHz), Math.Abs(current.FrequencyHz))
                    * 4.440892098500626e-16 + spacing * 1e-12
            })
            .Where(item => item.Gap <= spacing + item.Epsilon)
            .OrderBy(item => item.Gap).ThenBy(item => item.Distance).ThenBy(item => item.Index)
            .Select(item => item.Index).ToArray()).ToArray();
        var matchedPrevious = Enumerable.Repeat(-1, previous.Count).ToArray();
        var matchedDetected = Enumerable.Repeat(-1, detected.Count).ToArray();
        foreach (var pair in choices.SelectMany((indices, current) => indices.Select(old => new
            {
                Current = current,
                Old = old,
                Gap = Math.Max(0, Math.Max((previous[old].LastObservedStartHz ?? previous[old].StartHz)
                    - detected[current].EndHz, detected[current].StartHz
                    - (previous[old].LastObservedEndHz ?? previous[old].EndHz))),
                Distance = Math.Abs(((previous[old].LastObservedStartHz ?? previous[old].StartHz)
                    + (previous[old].LastObservedEndHz ?? previous[old].EndHz)) / 2
                    - detected[current].FrequencyHz)
            })).OrderBy(item => item.Gap).ThenBy(item => item.Distance)
            .ThenBy(item => item.Current).ThenBy(item => item.Old))
        {
            if (matchedDetected[pair.Current] >= 0 || matchedPrevious[pair.Old] >= 0) continue;
            matchedDetected[pair.Current] = pair.Old;
            matchedPrevious[pair.Old] = pair.Current;
        }
        for (var current = 0; current < detected.Count; current++)
            if (matchedDetected[current] < 0) Match(current, new bool[previous.Count]);

        var result = new List<SsbNarrowbandMask>();
        for (var current = 0; current < detected.Count; current++)
        {
            var candidate = detected[current];
            var oldIndex = matchedDetected[current];
            if (oldIndex < 0)
            {
                result.Add(candidate with { GeometrySinceUtc = now,
                    LastObservedStartHz = candidate.StartHz, LastObservedEndHz = candidate.EndHz });
                continue;
            }
            var old = previous[oldIndex];
            var since = old.GeometrySinceUtc ?? old.LastConfirmedUtc;
            var epsilon = Math.Max(Math.Abs(old.FrequencyHz), Math.Abs(candidate.FrequencyHz))
                * 4.440892098500626e-16 + spacing * 1e-12;
            var smallChange = Math.Abs(candidate.StartHz - old.StartHz) <= spacing + epsilon
                && Math.Abs(candidate.EndHz - old.EndHz) <= spacing + epsilon;
            result.Add(now - since < TimeSpan.FromSeconds(3) || smallChange
                ? old with { Presence = candidate.Presence, LastConfirmedUtc = candidate.LastConfirmedUtc,
                    GeometrySinceUtc = since, LastObservedStartHz = candidate.StartHz,
                    LastObservedEndHz = candidate.EndHz }
                : candidate with { GeometrySinceUtc = now, LastObservedStartHz = candidate.StartHz,
                    LastObservedEndHz = candidate.EndHz });
        }
        for (var old = 0; old < previous.Count; old++)
            if (matchedPrevious[old] < 0 && now - previous[old].LastConfirmedUtc <= release
                && !detected.Any(current =>
                    current.StartHz <= previous[old].EndHz && current.EndHz >= previous[old].StartHz
                    || current.StartHz <= (previous[old].LastObservedEndHz ?? previous[old].EndHz)
                    && current.EndHz >= (previous[old].LastObservedStartHz ?? previous[old].StartHz)))
                result.Add(previous[old]);
        return result.GroupBy(mask => (mask.StartHz, mask.EndHz))
            .Select(group => group.OrderByDescending(mask => mask.LastConfirmedUtc).First()).ToArray();

        bool Match(int current, bool[] visited)
        {
            foreach (var old in choices[current])
            {
                if (visited[old]) continue;
                visited[old] = true;
                var other = matchedPrevious[old];
                if (other >= 0 && !Match(other, visited)) continue;
                matchedPrevious[old] = current;
                matchedDetected[current] = old;
                return true;
            }
            return false;
        }
    }
}
