using System;
using System.Diagnostics;

namespace FTX1Control.Services;

public enum SpectrumGainMode
{
    Off,
    Auto,
    Manual
}

internal sealed record SpectrumGainConfiguration(
    SpectrumGainMode Mode = SpectrumGainMode.Auto,
    int ManualGainDb = 6,
    int AutoMaxGainDb = 18);

internal sealed class SpectrumGainProcessor
{
    private const int MinimumDb = -100;
    private const int MaximumDb = 0;
    private const int HistogramSize = MaximumDb - MinimumDb + 1;
    private const double TargetLevelDb = -15;
    private const double FastTimeConstantSeconds = 0.1;
    private const double SlowTimeConstantSeconds = 2.0;
    private double _autoGainDb;
    private long _lastTimestamp;

    internal void Reset()
    {
        _autoGainDb = 0;
        _lastTimestamp = 0;
    }

    internal void Apply(
        Span<float> spectrum,
        SpectrumGainConfiguration configuration,
        long timestamp)
    {
        if (configuration.Mode == SpectrumGainMode.Off)
        {
            Reset();
            _lastTimestamp = timestamp;
            return;
        }

        double gainDb;
        if (configuration.Mode == SpectrumGainMode.Manual)
        {
            gainDb = Math.Clamp(configuration.ManualGainDb, 0, 30);
            _autoGainDb = 0;
            _lastTimestamp = timestamp;
        }
        else
        {
            var maximumGainDb = Math.Clamp(configuration.AutoMaxGainDb, 0, 30);
            var targetGainDb = EstimateTargetGain(spectrum, maximumGainDb);
            var elapsedSeconds = _lastTimestamp == 0
                ? 0
                : Math.Max(0, (timestamp - _lastTimestamp) / (double)Stopwatch.Frequency);
            var timeConstant = targetGainDb < _autoGainDb
                ? FastTimeConstantSeconds
                : SlowTimeConstantSeconds;
            var smoothing = 1 - Math.Exp(-elapsedSeconds / timeConstant);
            _autoGainDb += (targetGainDb - _autoGainDb) * smoothing;
            _autoGainDb = Math.Clamp(_autoGainDb, 0, maximumGainDb);
            _lastTimestamp = timestamp;
            gainDb = _autoGainDb;
        }

        for (var index = 0; index < spectrum.Length; index++)
        {
            var value = spectrum[index];
            if (!float.IsFinite(value))
                value = MinimumDb;
            spectrum[index] = (float)Math.Clamp(value + gainDb, MinimumDb, MaximumDb);
        }
    }

    private static double EstimateTargetGain(ReadOnlySpan<float> spectrum, int maximumGainDb)
    {
        if (spectrum.IsEmpty || maximumGainDb == 0)
            return 0;

        Span<int> levels = stackalloc int[HistogramSize];
        foreach (var sample in spectrum)
            levels[ToHistogramIndex(sample)]++;

        var noiseFloorDb = GetPercentile(levels, spectrum.Length, 0.25);
        var signalThresholdDb = Math.Max(-75, noiseFloorDb + 12);
        Span<int> signalLevels = stackalloc int[HistogramSize];
        var signalCount = 0;
        foreach (var sample in spectrum)
        {
            var level = ToHistogramIndex(sample) + MinimumDb;
            if (level < signalThresholdDb)
                continue;
            signalLevels[level - MinimumDb]++;
            signalCount++;
        }

        if (signalCount < 3)
            return 0;

        var signalLevelDb = GetPercentile(signalLevels, signalCount, 0.75);
        return Math.Clamp(TargetLevelDb - signalLevelDb, 0, maximumGainDb);
    }

    private static int ToHistogramIndex(float value)
    {
        if (!float.IsFinite(value))
            return 0;
        return Math.Clamp((int)MathF.Round(value), MinimumDb, MaximumDb) - MinimumDb;
    }

    private static int GetPercentile(ReadOnlySpan<int> histogram, int sampleCount, double percentile)
    {
        var target = Math.Max(1, (int)Math.Ceiling(sampleCount * percentile));
        var count = 0;
        for (var index = 0; index < histogram.Length; index++)
        {
            count += histogram[index];
            if (count >= target)
                return index + MinimumDb;
        }
        return MaximumDb;
    }
}
