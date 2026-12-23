using System;
using System.Collections.Generic;
using System.Diagnostics;

namespace FTX1Control.Services;

// The buffers belong to the publication worker. The source must copy synchronously,
// without keeping a reference, and return the timestamp of the actual FFT/IQ window.
internal delegate bool HarmonicSpectrumReader(FtxSpectrumFrame frame, Span<double> power, Span<float> zoomIq,
    out long capturedTimestamp);

internal sealed class HarmonicCarrierEstimator
{
    private readonly HarmonicPeakExtractor _peaks = new();
    private readonly HarmonicGridFitter _fitter = new();
    private readonly List<HarmonicTrackState> _tracks = new();
    private HarmonicTrackState[] _assigned = [];
    private double[] _power = [];
    private float[] _iq = [];
    private HarmonicIqZoom? _zoom;
    private HarmonicAnalysisSettings? _lastSettings;
    private HarmonicAnalysisSettings? _evidenceSettings;
    private long _epoch = -1;
    private long _lastInputTime;
    private long _lastAnalyzedTime;
    private long _nextPoll;
    private ulong _nativeClockOrigin;
    private long _nativeClockAtArrival;
    private long _nextTrack;
    private uint _lastStreamSequence;
    private bool _hasSequence;
    private int _publication;
    private int _rotation;

    // Monotonic time expressed in TimeSpan ticks, never UTC clock time.
    internal static long TimeTicks() => Stopwatch.GetElapsedTime(0, Stopwatch.GetTimestamp()).Ticks;

    internal IReadOnlyList<SsbDetection> Process(IReadOnlyList<SsbDetection> detections,
        FtxSpectrumFrame? input, long inputTime, bool fromSdrConnect, HarmonicSpectrumReader? reader,
        long now, long epoch, SsbDetectorOptions options, HarmonicAnalysisSettings settings, bool diagnostics,
        out IReadOnlyList<HarmonicAnalysisResult>? reports, bool publish = true)
    {
        reports = null;
        if (_epoch != epoch)
        {
            ResetEvidence();
            _epoch = epoch;
        }
        if (_lastSettings != settings)
        {
            var evidence = settings.EvidenceSettings;
            if (_evidenceSettings != evidence)
                ResetEvidence();
            _evidenceSettings = evidence;
            _lastSettings = settings;
        }
        if (detections.Count == 0)
        {
            _tracks.Clear();
            return detections;
        }

        var count = detections.Count;
        if (_assigned.Length < count)
            _assigned = new HarmonicTrackState[Math.Max(count, _assigned.Length * 2)];
        _publication++;
        for (var i = 0; i < count; i++)
        {
            var detection = detections[i];
            var carrier = BaseCarrier(detection, options);
            var track = MatchTrack(detection, carrier, settings);
            track.LastBase = carrier;
            track.LastDetectedUtc = detection.LastDetectedUtc;
            track.SeenOnPublication = _publication;
            _assigned[i] = track;
        }
        for (var i = _tracks.Count - 1; i >= 0; i--)
            if (_tracks[i].SeenOnPublication != _publication)
                _tracks.RemoveAt(i);

        if (input is { } frame && inputTime > _lastInputTime && now >= _nextPoll)
        {
            if (now - inputTime < TimeSpan.TicksPerSecond / 2
                && (!_hasSequence || IsNewer(frame.SequenceNumber, _lastStreamSequence)))
            {
                if (TryAnalyze(frame, inputTime, fromSdrConnect, reader, detections, options, settings))
                {
                    _lastStreamSequence = frame.SequenceNumber;
                    _hasSequence = true;
                    _lastInputTime = inputTime;
                    var interval = TimeSpan.TicksPerSecond / settings.AnalysesPerSecond;
                    var scheduled = _nextPoll + interval;
                    _nextPoll = scheduled < now + interval / 3 ? now + interval : scheduled;
                }
            }
        }

        if (!publish)
        {
            Array.Clear(_assigned, 0, count);
            return detections;
        }

        List<SsbDetection>? adjusted = null;
        var diagnosticResults = diagnostics ? new HarmonicAnalysisResult[count] : null;
        for (var i = 0; i < count; i++)
        {
            var detection = detections[i];
            var result = _assigned[i].GetResult(now, _assigned[i].LastBase, settings);
            _assigned[i] = null!;
            var rejected = result.Filter == SpeechFilterState.Rejected;
            // Publication adapter, not DSP: keep the exact pre-HCE raster result in
            // every fallback, and use the existing final raster function on corrections.
            var publishedFrequency = result.UsesHarmonicCarrier
                ? SsbSignalDetector.RoundAbsoluteFrequency(result.OutputCarrierHz, options.FrequencyRasterHz)
                : detection.FrequencyHz;
            if (diagnosticResults is not null)
                diagnosticResults[i] = result with { QuantizedCarrierHz = publishedFrequency };
            if (!rejected && publishedFrequency == detection.FrequencyHz)
            {
                adjusted?.Add(detection);
                continue;
            }

            if (adjusted is null)
            {
                adjusted = new List<SsbDetection>(count);
                for (var j = 0; j < i; j++)
                    adjusted.Add(detections[j]);
            }
            if (!rejected)
                adjusted.Add(detection with { FrequencyHz = publishedFrequency });
        }

        reports = diagnosticResults is null ? null : Array.AsReadOnly(diagnosticResults);
        return (IReadOnlyList<SsbDetection>?)adjusted?.AsReadOnly() ?? detections;
    }

    private HarmonicTrackState MatchTrack(SsbDetection detection, double carrier, HarmonicAnalysisSettings settings)
    {
        HarmonicTrackState? best = null;
        var bestDistance = double.PositiveInfinity;
        foreach (var existing in _tracks)
        {
            if (existing.SeenOnPublication == _publication || !existing.Matches(detection, carrier, settings.SearchRadiusHz))
                continue;
            var distance = Math.Abs(existing.LastBase - carrier)
                + (existing.FirstDetectedUtc == detection.FirstDetectedUtc ? 0 : 100);
            if (distance >= bestDistance)
                continue;
            best = existing;
            bestDistance = distance;
        }
        if (best is not null)
            return best;
        var track = new HarmonicTrackState(++_nextTrack, detection.Mode, detection.FirstDetectedUtc,
            carrier, detection.BandwidthHz, settings);
        _tracks.Add(track);
        return track;
    }

    private bool TryAnalyze(FtxSpectrumFrame frame, long timestamp, bool fromSdrConnect, HarmonicSpectrumReader? reader,
        IReadOnlyList<SsbDetection> detections, SsbDetectorOptions options, HarmonicAnalysisSettings settings)
    {
        var spacing = frame.BinSpacingHz;
        var source = !fromSdrConnect ? HarmonicSpectrumSource.NativeUdpFft
            : frame.HasSdrConnectIqFft ? HarmonicSpectrumSource.SdrConnectIqFft : HarmonicSpectrumSource.SdrConnectApiSpectrum;
        var transform = frame.FftSize;
        double rate = frame.SampleRateHz;
        var firstHz = frame.FirstBinCenterHz;
        var decimation = 0;
        ReadOnlySpan<double> rawPower = default;
        if (fromSdrConnect && frame.HasSdrConnectIqFft)
        {
            if (reader is null)
                return false;
            if (spacing * 2.5 > settings.MinimumPitchHz && frame.SampleRateHz >= 12000)
            {
                decimation = HarmonicIqZoom.Decimation(frame.SampleRateHz);
                var length = HarmonicIqZoom.RequiredFloats(decimation);
                if (_iq.Length < length)
                    _iq = new float[length];
                if (!reader(frame, default, _iq.AsSpan(0, length), out timestamp))
                    return false;
                source = HarmonicSpectrumSource.LocalIqFft;
                transform = HarmonicIqZoom.FftSize;
                rate /= decimation;
                spacing = rate / transform;
            }
            else
            {
                if (_power.Length < frame.SpectrumData.Length)
                    _power = new double[frame.SpectrumData.Length];
                var values = _power.AsSpan(0, frame.SpectrumData.Length);
                if (!reader(frame, values, default, out timestamp))
                    return false;
                rawPower = values;
            }
        }
        else if (!fromSdrConnect && frame.TimestampUs != 0)
        {
            if (_nativeClockOrigin == 0)
            {
                _nativeClockOrigin = frame.TimestampUs;
                _nativeClockAtArrival = timestamp;
            }
            if (frame.TimestampUs >= _nativeClockOrigin)
            {
                var elapsed = (frame.TimestampUs - _nativeClockOrigin) * 10d;
                var predicted = _nativeClockAtArrival + elapsed;
                // Unsynchronized remote clocks and replayed packets can disagree
                // with arrival time. Use their timing only inside a bounded skew.
                if (Math.Abs(predicted - timestamp) < TimeSpan.TicksPerSecond / 2)
                    timestamp = (long)predicted;
            }
        }
        if (timestamp <= _lastAnalyzedTime)
            return false;
        _lastAnalyzedTime = timestamp;
        var spectrum = new HarmonicSpectrum(firstHz, spacing, rate, transform, source, timestamp, frame.SampleRateHz);
        var started = Stopwatch.GetTimestamp();
        var completed = 0;
        // Bound each turn of the existing publication worker. Rotate even if a zoom
        // transform overruns the soft limit; a busy frequency range cannot starve the rest.
        while (completed < detections.Count)
        {
            if (completed > 0 && Stopwatch.GetElapsedTime(started).TotalMilliseconds >= 6)
                break;
            var index = (_rotation + completed++) % detections.Count;
            var detection = detections[index];
            var track = _assigned[index];
            if (track.LastAttemptTicks != 0 && timestamp - track.LastAttemptTicks
                < (spectrum.IndependentSeconds - 0.002) * TimeSpan.TicksPerSecond)
                continue;
            var time = Stopwatch.GetTimestamp();
            var localSpectrum = spectrum;
            var outputPower = rawPower;
            var unsupported = source == HarmonicSpectrumSource.SdrConnectApiSpectrum
                || spacing * 2.5 > settings.MinimumPitchHz
                || !double.IsFinite(spacing) || spacing <= 0;
            if (decimation > 0 && !unsupported)
            {
                var sign = detection.Mode == SsbMode.Usb ? 1 : -1;
                var center = BaseCarrier(detection, options) + sign * (settings.SpeechLowHz + settings.SpeechHighHz) / 2;
                var offset = center - frame.CenterFrequencyHz;
                var guard = (settings.SpeechHighHz - settings.SpeechLowHz) / 2d + settings.SearchRadiusHz + 150;
                unsupported = Math.Abs(offset) + guard >= frame.SampleRateHz / 2d || guard > rate * 0.36;
                if (!unsupported)
                {
                    _zoom ??= new HarmonicIqZoom();
                    var transformed = _zoom.Transform(_iq, frame.SampleRateHz, decimation, offset);
                    outputPower = transformed;
                    localSpectrum = spectrum with { FirstHz = center - rate / 2 };
                }
            }
            Analyze(track, detection, localSpectrum, outputPower, frame.SpectrumData, options, settings, time, unsupported);
        }
        for (var i = completed; i < detections.Count; i++)
            _assigned[(_rotation + i) % detections.Count].BudgetSkippedFrames++;
        _rotation = (_rotation + completed) % detections.Count;
        return true;
    }

    internal void Analyze(HarmonicTrackState track, SsbDetection detection, in HarmonicSpectrum spectrum,
        ReadOnlySpan<double> power, ReadOnlySpan<byte> native, SsbDetectorOptions options,
        HarmonicAnalysisSettings settings, long started, bool unsupported = false)
    {
        Span<SpectralPeak> peaks = stackalloc SpectralPeak[HarmonicPeakExtractor.MaximumPeaks];
        Span<HarmonicGrid> grids = stackalloc HarmonicGrid[3];
        var features = default(SpectralFeatures);
        var reason = HarmonicReason.InsufficientResolution;
        var carrier = BaseCarrier(detection, options);
        var peakCount = unsupported ? 0 : _peaks.Extract(spectrum, power, native, carrier,
            detection.Mode == SsbMode.Usb ? 1 : -1, detection.BandStartFrequencyHz, detection.BandEndFrequencyHz,
            settings, peaks, out features, out reason);
        var fits = features.LevelDb < 15 ? 0 : _fitter.Fit(peaks[..peakCount], spectrum.BinHz, settings, grids);
        track.LastAttemptTicks = spectrum.Timestamp;
        track.Observe(spectrum, carrier, grids[..fits], features, peakCount,
            Stopwatch.GetElapsedTime(started).TotalMilliseconds, fits == 0 ? reason : HarmonicReason.GatheringData, settings);
    }

    private void ResetEvidence()
    {
        _tracks.Clear();
        _lastInputTime = _lastAnalyzedTime = _nextPoll = 0;
        _nativeClockOrigin = 0;
        _hasSequence = false;
        _rotation = 0;
    }

    private static double BaseCarrier(SsbDetection detection, SsbDetectorOptions options) =>
        double.IsFinite(detection.EstimatedFrequencyHz) && detection.EstimatedFrequencyHz > 0
            ? detection.EstimatedFrequencyHz + (detection.Mode == SsbMode.Usb ? -options.CarrierOffsetHz : options.CarrierOffsetHz)
            : detection.FrequencyHz;

    private static bool IsNewer(uint current, uint previous) => unchecked((int)(current - previous)) > 0;
}
