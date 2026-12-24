using System;
using System.Collections.Generic;

namespace FTX1Control.Services;

internal enum CarrierInk { Standard, Rf, Audio, Agreement }

internal sealed class HceCoverage
{
    private long _samples, _locked, _hold, _episodes;
    private readonly Dictionary<string, long> _losses = new();
    internal static bool Valid(HarmonicLockState s) => s is HarmonicLockState.Locked or HarmonicLockState.Hold;

    internal void Observe(HarmonicLockState previous, HarmonicLockState state, HarmonicReason reason, string? reset = null)
    {
        _samples++;
        if (state == HarmonicLockState.Locked)
        {
            _locked++;
            if (!Valid(previous)) _episodes++;
        }
        if (state == HarmonicLockState.Hold) _hold++;
        if (Valid(previous) && !Valid(state)) Loss(reason, reset);
    }

    internal void Loss(HarmonicReason reason, string? reset = null)
    {
        string key = reset ?? reason.ToString();
        _losses[key] = _losses.GetValueOrDefault(key) + 1;
    }

    internal object Snapshot() => new { samples = _samples, locked = _locked, hold = _hold, episodes = _episodes,
        lockedPercent = 100d * _locked / Math.Max(1, _samples), holdPercent = 100d * _hold / Math.Max(1, _samples),
        losses = new Dictionary<string, long>(_losses) };
}
internal readonly record struct CarrierMarker(double? Hz, CarrierInk Ink)
{
    internal double Difference(long final) => Math.Round(final - Hz!.Value, MidpointRounding.AwayFromZero);
    internal bool HasLine(long final) => Hz.HasValue && Difference(final) != 0;
}

internal readonly record struct AudioMatch(SsbDetection? Detection, double Hz, long LockTime)
{
    internal bool Concurrent(long rfTime) => Math.Abs(rfTime - LockTime) <= TimeSpan.TicksPerSecond / 2;

    internal static AudioMatch Find(IReadOnlyList<SsbDetection> list, double offset, AudioEvidence audio,
        long now, DateTime utc)
    {
        if (audio.State is not (HarmonicLockState.Locked or HarmonicLockState.Hold)
            || audio.Carrier is not double hz || !double.IsFinite(hz) || hz <= 0
            || audio.Sample > now || now - audio.Sample > TimeSpan.TicksPerSecond / 2
            || audio.LastLock <= 0 || audio.LastLock > audio.Sample
            || now - audio.LastLock > 5 * TimeSpan.TicksPerSecond) return default;
        var rx = audio.Receiver;
        if (Math.Abs(hz - rx.Hz) > 500) return default;
        var lockUtc = utc.AddTicks(audio.LastLock - now);
        var earliest = utc.AddSeconds(-1);
        var latest = utc.AddMilliseconds(100);
        SsbDetection? candidate = null;
        for (int i = 0; i < list.Count; i++)
        {
            var d = list[i];
            var activity = d.LastActivityUtc > d.LastDetectedUtc ? d.LastActivityUtc : d.LastDetectedUtc;
            if (d.Mode != rx.Mode || activity < earliest || activity > latest) continue;
            var standard = d.StandardCarrier(offset);
            if (!double.IsFinite(standard) || Math.Abs(standard - rx.Hz) > 1000) continue;
            double low = Math.Max(rx.Low, d.BandStartFrequencyHz), high = Math.Min(rx.High, d.BandEndFrequencyHz);
            var voiceLow = hz + (rx.Mode == SsbMode.Usb ? 300 : -2900);
            if (!(Math.Min(high, voiceLow + 2600) - Math.Max(low, voiceLow) >= Math.Max(800, .5 * (rx.High - rx.Low)))) continue;
            // Do not choose the nearest of two plausible occupants of the IF.
            if (candidate != null) return default;
            candidate = d;
        }
        if (candidate == null || candidate.FirstDetectedUtc > lockUtc.AddMilliseconds(250)
            || Math.Abs(candidate.StandardCarrier(offset) - hz) > 500) return default;
        return new(candidate, hz, audio.LastLock);
    }
}

internal readonly record struct AudioMarkers(AudioMatch Main, AudioMatch Sub, int Tolerance, int RfHoldSeconds)
{
    internal static double? Rf(SsbDetection d, long now) =>
        d.HarmonicEstimate is { State: HarmonicLockState.Locked or HarmonicLockState.Hold, CarrierHz: double hz }
        && hz > 0 && double.IsFinite(hz) && d.HarmonicValidUntilTicks > now ? hz : null;

    internal CarrierMarker Select(SsbDetection d, double? standard, long now, out double? delta)
    {
        delta = null;
        var rf = Rf(d, now);
        var main = ReferenceEquals(Main.Detection, d);
        var sub = ReferenceEquals(Sub.Detection, d);
        var match = main ? Main : Sub;
        // Two receivers on one station must not silently resolve contradictory audio.
        bool audio = (main || sub) && (!(main && sub) || Math.Abs(Main.Hz - Sub.Hz) <= Tolerance)
            && now - match.LockTime <= 5 * TimeSpan.TicksPerSecond;
        if (rf is double value)
        {
            long rfTime = d.HarmonicValidUntilTicks - RfHoldSeconds * TimeSpan.TicksPerSecond;
            if (audio && match.Concurrent(rfTime))
            {
                delta = match.Hz - value;
                if (Math.Abs(delta.Value) <= Tolerance && (!main || !sub ||
                    (Math.Abs(Sub.Hz - value) <= Tolerance && Sub.Concurrent(rfTime))))
                    return new(value, CarrierInk.Agreement);
            }
            return new(value, CarrierInk.Rf);
        }
        if (audio) return new(match.Hz, CarrierInk.Audio);
        return new(standard is > 0 && double.IsFinite(standard.Value) ? standard : null, CarrierInk.Standard);
    }
}
