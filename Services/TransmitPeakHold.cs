using System;
using System.Diagnostics;

namespace FTX1Control.Services;

internal sealed class TransmitPeakHold
{
    private const double DecayWattsPerSecond = 20;
    private double? _peak;
    private double? _current;
    private long _peakTimestamp;
    private long _updatedTimestamp;

    public void Reset()
    {
        _peak = null;
        _current = null;
        _peakTimestamp = 0;
        _updatedTimestamp = 0;
    }

    public void Observe(double? value, long timestamp, int holdMilliseconds)
    {
        if (value is not double watts || !double.IsFinite(watts))
            return;

        var currentPeak = GetValue(timestamp, holdMilliseconds);
        _current = watts;
        if (currentPeak is null || watts >= currentPeak)
        {
            _peak = watts;
            _peakTimestamp = timestamp;
        }
        _updatedTimestamp = timestamp;
    }

    public double? GetValue(long timestamp, int holdMilliseconds)
    {
        if (_peak is not double peak)
            return null;

        var holdUntil = _peakTimestamp + (long)(holdMilliseconds / 1000d * Stopwatch.Frequency);
        var start = Math.Max(_updatedTimestamp, holdUntil);
        var elapsed = Math.Max(0, (timestamp - start) / (double)Stopwatch.Frequency);
        _peak = Math.Max(_current ?? 0, peak - elapsed * DecayWattsPerSecond);
        _updatedTimestamp = Math.Max(_updatedTimestamp, timestamp);
        return _peak;
    }
}
