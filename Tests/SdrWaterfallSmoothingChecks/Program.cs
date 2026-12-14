using System;
using System.Diagnostics;
using System.Linq;
using FTX1Control.Services;

static void Assert(bool condition, string message)
{
    if (!condition)
        throw new InvalidOperationException(message);
}

static SdrConnectWaterfallSmoother NewSmoother() => new();

static void Process(SdrConnectWaterfallSmoother smoother, byte[] values, int lineId,
    int frequency = 0, int temporal = 0, uint stream = 1, double startHz = 1000,
    double endHz = 2000, long timestamp = 0, bool[]? valid = null, int rate = 20)
{
    smoother.ProcessLine(values, valid ?? [], startHz, endHz, stream, 1, lineId,
        timestamp, rate, frequency, temporal, commitLine: true);
}

var original = new byte[] { 22, 38, 51, 90, 43, 61, 99 };
var untouched = (byte[])original.Clone();
Process(NewSmoother(), original, 1);
Assert(original.AsSpan().SequenceEqual(untouched), "0% smoothing changed the input row.");

var horizontal = new byte[] { 100, 102, 110, 114, 118 };
Process(NewSmoother(), horizontal, 1, frequency: 15);
var expected = (int)Math.Round(0.15 * 102 + 0.7 * 110 + 0.15 * 114,
    MidpointRounding.AwayFromZero);
Assert(horizontal[2] == expected, "The horizontal three-point filter did not match its equation.");

var noise = new byte[1024];
var random = new Random(1234);
for (var index = 0; index < noise.Length; index++)
    noise[index] = (byte)random.Next(80, 121);
var rawVariance = Variance(noise.AsSpan(1, noise.Length - 2));
Process(NewSmoother(), noise, 1, frequency: 30);
var filteredVariance = Variance(noise.AsSpan(1, noise.Length - 2));
Assert(filteredVariance < rawVariance * 0.8,
    $"Frequency smoothing did not reduce white-noise variance enough ({rawVariance:F2} -> {filteredVariance:F2}).");

var narrow = new byte[9];
narrow.AsSpan().Fill(100);
narrow[4] = 220;
Process(NewSmoother(), narrow, 1, frequency: 30);
Assert(narrow[4] > 200 && Array.IndexOf(narrow, narrow.Max()) == 4,
    "Adaptive frequency smoothing weakened or shifted a strong narrow emission.");

var temporalSmoother = NewSmoother();
var firstLine = new byte[3] { 100, 100, 100 };
var secondLine = new byte[3] { 200, 200, 200 };
var firstTimestamp = Stopwatch.Frequency;
Process(temporalSmoother, firstLine, 1, temporal: 20, timestamp: firstTimestamp);
Process(temporalSmoother, secondLine, 2, temporal: 20,
    timestamp: firstTimestamp + Stopwatch.Frequency / 20);
Assert(secondLine[1] == 180, "The temporal EMA did not match its equation at 20 lines per second.");

var fasterRateSmoother = NewSmoother();
var fastFirst = new byte[] { 100 };
var fastSecond = new byte[] { 200 };
Process(fasterRateSmoother, fastFirst, 10, temporal: 20, rate: 40, timestamp: firstTimestamp);
Process(fasterRateSmoother, fastSecond, 11, temporal: 20, rate: 40,
    timestamp: firstTimestamp + Stopwatch.Frequency / 40);
Assert(fastSecond[0] == 155, "Temporal smoothing did not compensate for the faster line rate.");

var boundary = new byte[] { 100, 220, 100 };
Process(NewSmoother(), boundary, 20, frequency: 30,
    valid: [true, true, false]);
Assert(boundary[0] == 100 && boundary[1] == 220,
    "Horizontal smoothing crossed a valid-data boundary.");

var resetSmoother = NewSmoother();
var oldFrequency = new byte[] { 100, 220, 100 };
var newFrequency = new byte[] { 100, 100, 100 };
Process(resetSmoother, oldFrequency, 30, temporal: 80);
Process(resetSmoother, newFrequency, 31, temporal: 80, startHz: 2000, endHz: 3000,
    timestamp: Stopwatch.Frequency / 20);
Assert(newFrequency[1] == 100,
    "A frequency-range change carried an old emission into the new view.");

var streamResetSmoother = NewSmoother();
var oldStream = new byte[] { 100, 220, 100 };
var newStream = new byte[] { 100, 100, 100 };
Process(streamResetSmoother, oldStream, 40, temporal: 80);
Process(streamResetSmoother, newStream, 41, temporal: 80, stream: 2,
    timestamp: Stopwatch.Frequency / 20);
Assert(newStream[1] == 100, "A new SDR stream inherited temporal filter state.");

var gapResetSmoother = NewSmoother();
var beforeGap = new byte[] { 200 };
var afterGap = new byte[] { 100 };
Process(gapResetSmoother, beforeGap, 50, temporal: 80, timestamp: firstTimestamp);
Process(gapResetSmoother, afterGap, 51, temporal: 80,
    timestamp: firstTimestamp + 3 * Stopwatch.Frequency);
Assert(afterGap[0] == 100, "A prolonged loss of input left a temporal ghost.");

var duplicateSmoother = NewSmoother();
var committed = new byte[] { 100, 200, 100 };
Process(duplicateSmoother, committed, 60, temporal: 50);
var firstOutput = (byte[])committed.Clone();
var sameLineAgain = new byte[] { 100, 100, 100 };
Process(duplicateSmoother, sameLineAgain, 60, temporal: 50,
    timestamp: firstTimestamp + Stopwatch.Frequency / 20);
Assert(sameLineAgain.AsSpan().SequenceEqual(firstOutput),
    "The same committed line was filtered more than once.");

var source = new byte[] { 100, 200, 100 };
var visualCopy = (byte[])source.Clone();
Process(NewSmoother(), visualCopy, 70, frequency: 20);
Assert(source[1] == 200 && source.AsSpan().SequenceEqual(new byte[] { 100, 200, 100 }),
    "Presentation smoothing mutated the shared source samples.");

static double Variance(ReadOnlySpan<byte> values)
{
    var mean = 0d;
    foreach (var value in values)
        mean += value;
    mean /= values.Length;
    var variance = 0d;
    foreach (var value in values)
        variance += (value - mean) * (value - mean);
    return variance / values.Length;
}

Console.WriteLine("SDRconnect waterfall smoothing checks passed.");
