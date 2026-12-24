using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Threading;
using Avalonia.Threading;
using FTX1Control.ViewModels;

namespace FTX1Control.Services;

internal sealed partial class EncoderOsdService
{
    private LiveHceAudio? _liveAudio;

    private void ConfigureLiveAudio()
    {
        _liveAudio?.Dispose();
        _liveAudio = _model.SsbHceAudioEnabled
            ? new LiveHceAudio(_model, _audio, _ssbDetector, EnqueueRfPresentation) : null;
    }
}

// UI thread owns receiver snapshots and matching; WASAPI only feeds bounded rings.
internal sealed class LiveHceAudio : IDisposable
{
    private readonly MainViewModel _model;
    private readonly AudioSpectrumService _source;
    private readonly SsbDetectionWorker _rf;
    private readonly Action _changed;
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(100) };
    private readonly HarmonicAudio _left = new(), _right = new();
    private AudioEvidence _main = AudioEvidence.Missing, _sub = AudioEvidence.Missing;
    private readonly HceCoverage _mainStats = new(), _subStats = new(), _rfStats = new();
    private readonly long _cpuStart;
    private long _agree, _disagree, _reported;
    private double? _delta;
    private (long Audio, long Rf) _lastMainPair, _lastSubPair;
    private long _session;
    private IReadOnlyList<SsbDetection> _previous = Array.Empty<SsbDetection>();

    internal LiveHceAudio(MainViewModel model, AudioSpectrumService source, SsbDetectionWorker rf, Action changed)
    {
        _model = model;
        _source = source;
        _rf = rf;
        _changed = changed;
        _cpuStart = Interlocked.Read(ref rf.HarmonicCpuTicks);
        rf.MeasureHceCpu = true;
        source.ReceiverPcm += Feed;
        _timer.Tick += Tick;
        _timer.Start();
        Refresh();
    }

    private void Feed(List<float> main, List<float>? sub, int rate, long session)
    {
        long now = HarmonicCarrierEstimator.TimeTicks();
        _left.Push(main, rate, session, now);
        _right.Push(sub, rate, session, now);
    }

    internal void Refresh() => Update(false);
    private void Tick(object? sender, EventArgs e) => Update(true);

    private void Update(bool sample)
    {
        long now = HarmonicCarrierEstimator.TimeTicks();
        var capture = _source.GetSnapshot();
        bool active = capture.State == AudioCaptureState.Active && !_model.IsCatDisconnecting;
        var left = active ? _model.LiveHceReceiver(0) : null;
        var right = active ? _model.LiveHceReceiver(1) : null;
        var main = _left.Configure(left, capture.SessionId, now);
        var sub = _right.Configure(right, capture.SessionId, now);
        bool changed = main.Carrier != _main.Carrier || sub.Carrier != _sub.Carrier
            || main.LastLock != _main.LastLock || sub.LastLock != _sub.LastLock;
        string? ResetReason(AudioReceiver old, AudioReceiver? current) =>
            !active || _session != capture.SessionId ? "AudioSource" :
            _model.IsTransmitting ? "TX" : current is not { } rx ? "UnconfirmedRX" :
            old.Mode != rx.Mode ? "Mode" : old.Hz != rx.Hz || old.Dial != rx.Dial ? "TuningOrClar" :
            old.FilterKey != rx.FilterKey ? "Filter" : old != rx ? "RoutingOrTX" : null;
        if (sample || _main.State != main.State)
            _mainStats.Observe(_main.State, main.State, main.Reason, ResetReason(_main.Receiver, left));
        if (sample || _sub.State != sub.State)
            _subStats.Observe(_sub.State, sub.State, sub.Reason, ResetReason(_sub.Receiver, right));
        _session = capture.SessionId;
        _main = main;
        _sub = sub;
        if (changed || !sample) _changed();
        if (!sample) return;
        var list = _rf.GetSnapshot();
        var markers = Markers(list);
        Compare(markers.Main, ref _lastMainPair, markers, now);
        Compare(markers.Sub, ref _lastSubPair, markers, now);
        for (int i = 0; i < list.Count; i++)
        {
            var d = list[i];
            var prior = Previous(_previous, d)?.HarmonicEstimate?.State ?? HarmonicLockState.Fallback;
            if (d.HarmonicEstimate is { } h) _rfStats.Observe(prior, h.State, h.Reason);
            else if (HceCoverage.Valid(prior)) _rfStats.Loss(HarmonicReason.SpectrumUnavailable);
        }
        for (int i = 0; i < _previous.Count; i++)
        {
            var d = _previous[i];
            if (d.HarmonicEstimate is { } h && HceCoverage.Valid(h.State) && Previous(list, d) == null)
                _rfStats.Loss(HarmonicReason.NoFreshSpectrum);
        }
        _previous = list;
        if (now - _reported >= 10 * TimeSpan.TicksPerSecond)
        {
            _reported = now;
            Report();
        }
    }

    private void Compare(AudioMatch match, ref (long Audio, long Rf) last, AudioMarkers markers, long now)
    {
        if (match.Detection is not { } d || AudioMarkers.Rf(d, now) is not double rf) return;
        long rfTime = d.HarmonicValidUntilTicks - markers.RfHoldSeconds * TimeSpan.TicksPerSecond;
        if (last == (match.LockTime, rfTime) || !match.Concurrent(rfTime)) return;
        last = (match.LockTime, rfTime);
        _delta = match.Hz - rf;
        if (Math.Abs(_delta.Value) <= markers.Tolerance) _agree++; else _disagree++;
    }

    private static SsbDetection? Previous(IReadOnlyList<SsbDetection> list, SsbDetection d)
    {
        for (int i = 0; i < list.Count; i++)
        {
            var other = list[i];
            if (other.FirstDetectedUtc == d.FirstDetectedUtc && other.Mode == d.Mode
                && Math.Abs(other.FrequencyHz - d.FrequencyHz) <= 1000) return other;
        }
        return null;
    }

    internal AudioMarkers Markers(IReadOnlyList<SsbDetection> detections)
    {
        long now = HarmonicCarrierEstimator.TimeTicks();
        var utc = DateTime.UtcNow;
        double offset = _model.SdrSsbCarrierOffsetHz;
        return new(AudioMatch.Find(detections, offset, _main, now, utc),
            AudioMatch.Find(detections, offset, _sub, now, utc),
            _model.SsbHceAgreementHz, _model.SsbHceHoldSeconds);
    }

    private void Report()
    {
        var summary = new
        {
            utc = DateTime.UtcNow, rf = _rfStats.Snapshot(), main = _mainStats.Snapshot(), sub = _subStats.Snapshot(),
            mainState = _main.State.ToString(), subState = _sub.State.ToString(),
            mainHz = _main.Carrier, subHz = _sub.Carrier, agreement = _agree, disagreement = _disagree,
            lastAudioMinusRfHz = _delta, toleranceHz = _model.SsbHceAgreementHz,
            rfCpuMs = (Interlocked.Read(ref _rf.HarmonicCpuTicks) - _cpuStart) / 10000d,
            mainCpuMs = Interlocked.Read(ref _left.CpuTicks) / 10000d, subCpuMs = Interlocked.Read(ref _right.CpuTicks) / 10000d,
            mainFrames = Interlocked.Read(ref _left.Frames), subFrames = Interlocked.Read(ref _right.Frames)
        };
        ThreadPool.QueueUserWorkItem(static job =>
        {
            try
            {
                File.WriteAllText(job.path, JsonSerializer.Serialize(job.summary));
            }
            catch (Exception ex) { Trace.TraceWarning($"HCE statistics: {ex.Message}"); }
        }, (path: _model.HceStatsPath, summary), false);
    }

    public void Dispose()
    {
        _timer.Stop();
        _timer.Tick -= Tick;
        _source.ReceiverPcm -= Feed;
        _rf.MeasureHceCpu = false;
        if (HceCoverage.Valid(_main.State)) _mainStats.Loss(HarmonicReason.SpectrumUnavailable, "StoppedOrSourceChanged");
        if (HceCoverage.Valid(_sub.State)) _subStats.Loss(HarmonicReason.SpectrumUnavailable, "StoppedOrSourceChanged");
        Report();
    }
}
