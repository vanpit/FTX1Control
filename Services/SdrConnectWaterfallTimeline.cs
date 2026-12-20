using System;
using System.Collections.Generic;
using System.Diagnostics;

namespace FTX1Control.Services;

internal sealed class SdrConnectWaterfallTimeline
{
    private const int MaximumLines = 512;
    private const int MaximumPendingSlots = MaximumLines;
    private readonly object _gate = new();
    private readonly Queue<OsdWaterfallLine> _lines = new();
    private readonly Queue<Bucket> _buckets = new();
    private int _linesPerSecond;
    private long _origin;
    private long _nextSlot;
    private long _lastReceived;
    private long _maxGap;
    private uint? _stream;
    private uint _generation;
    private PanoramaSpectrumFrame[]? _lastFrames;
    private long _lastFramesTimestamp;
    private Bucket? _tail;
    private OsdWaterfallLine[]? _snapshot;
    private long _rateWindowStart;
    private long _lastLineTimestamp;
    private int _rateLines;
    private double _recentLineRate;
#if FTX1_REGRESSION_TEST
    internal Action<long, int>? LineAdvanced;
#endif

    internal double RecentLinesPerSecond
    {
        get
        {
            lock (_gate)
                return _lastLineTimestamp != 0 && Stopwatch.GetElapsedTime(_lastLineTimestamp).TotalSeconds <= 2
                    ? _recentLineRate : 0;
        }
    }

    private sealed class Bucket(long slot)
    {
        internal long Slot { get; } = slot;
        internal List<PanoramaSpectrumFrame> Frames { get; } = [];
        internal long LastTimestamp { get; set; }
    }

    internal SdrConnectWaterfallTimeline(int linesPerSecond) => SetSpeed(linesPerSecond);

    internal void SetSpeed(int linesPerSecond)
    {
        if (linesPerSecond is < 1 or > 60)
            throw new ArgumentOutOfRangeException(nameof(linesPerSecond));
        lock (_gate)
        {
            if (_linesPerSecond == linesPerSecond)
                return;
            FlushBuckets();
            _linesPerSecond = linesPerSecond;
            ResetClock();
        }
    }

    internal void Clear()
    {
        lock (_gate)
        {
            _lines.Clear();
            _snapshot = null;
            _stream = null;
            _generation++;
            _rateWindowStart = 0;
            _lastLineTimestamp = 0;
            _rateLines = 0;
            _recentLineRate = 0;
            ResetClock();
        }
    }

    internal bool Add(FtxSpectrumFrame frame, long timestamp, byte[] intensities, int fftRate, int timeoutMilliseconds)
    {
        if (!frame.FrequencyTrusted)
            return false;
        if (fftRate <= 0)
            throw new ArgumentOutOfRangeException(nameof(fftRate));
        lock (_gate)
        {
            var reanchored = false;
            if (_stream is uint stream && stream != frame.StreamId)
            {
                _lines.Clear();
                _snapshot = null;
                _generation++;
                ResetClock();
                reanchored = true;
            }
            _stream = frame.StreamId;
            _maxGap = Math.Min(Math.Max(Stopwatch.Frequency / 4, 4 * Stopwatch.Frequency / fftRate),
                (long)((Int128)Math.Max(1, timeoutMilliseconds) * Stopwatch.Frequency / 1000));
            if (_origin == 0 || timestamp < _lastReceived || timestamp - _lastReceived > _maxGap)
            {
                FlushBuckets();
                ResetClock();
                _origin = timestamp;
                reanchored = true;
            }
            _lastReceived = timestamp;
            var slot = Math.Max(_nextSlot, SlotAt(timestamp));
            if (slot - _nextSlot >= MaximumPendingSlots)
            {
                Advance(timestamp);
                if (_origin == 0)
                {
                    _origin = timestamp;
                    _lastReceived = timestamp;
                    slot = 0;
                    reanchored = true;
                }
                else
                    slot = Math.Max(_nextSlot, SlotAt(timestamp));
            }
            Bucket bucket;
            if (_tail is null || _tail.Slot != slot)
            {
                bucket = new Bucket(slot);
                _buckets.Enqueue(bucket);
                _tail = bucket;
            }
            else
                bucket = _tail;
            bucket.LastTimestamp = timestamp;
            var data = frame.SpectrumData;
            for (var index = 0; index < bucket.Frames.Count; index++)
            {
                var existing = bucket.Frames[index];
                if (existing.LowerEdgeHz != frame.LowerEdgeHz || existing.BinSpacingHz != frame.BinSpacingHz
                    || existing.SpectrumData.Length != data.Length)
                    continue;
                for (var i = 0; i < data.Length; i++)
                    existing.SpectrumData[i] = Math.Max(existing.SpectrumData[i], intensities[data[i]]);
                return reanchored;
            }
            var normalized = new byte[data.Length];
            for (var i = 0; i < data.Length; i++)
                normalized[i] = intensities[data[i]];
            bucket.Frames.Add(new PanoramaSpectrumFrame(frame.LowerEdgeHz, frame.BinSpacingHz, normalized));
            return reanchored;
        }
    }

    internal long NextDeadline
    {
        get
        {
            lock (_gate)
                return _origin == 0 ? 0 : Deadline(_nextSlot + 1);
        }
    }

    internal bool Advance(long timestamp)
    {
        lock (_gate)
        {
            if (_origin == 0 || timestamp < _origin)
                return false;
            var completed = SlotAt(timestamp);
            var added = 0;
            while (_nextSlot < completed)
            {
                var deadline = Deadline(_nextSlot + 1);
                if (_buckets.Count > 0 && _buckets.Peek().Slot == _nextSlot)
                {
                    var bucket = _buckets.Dequeue();
                    _lastFrames = bucket.Frames.ToArray();
                    _lastFramesTimestamp = bucket.LastTimestamp;
                    if (_buckets.Count == 0)
                        _tail = null;
                }
                if (_lastFrames is null || deadline - _lastFramesTimestamp > _maxGap)
                {
                    ResetClock();
                    break;
                }
                _lines.Enqueue(new OsdWaterfallLine(_lastFrames,
                    OsdWaterfallHistory.NextLineIdentity(), _stream ?? 0, _generation, deadline));
                while (_lines.Count > MaximumLines)
                    _lines.Dequeue();
                _nextSlot++;
                added++;
            }
            if (added > 0)
            {
                _snapshot = null;
#if FTX1_REGRESSION_TEST
                LineAdvanced?.Invoke(Stopwatch.GetTimestamp(), added);
#endif
                _lastLineTimestamp = timestamp;
                if (_rateWindowStart == 0)
                {
                    _rateWindowStart = timestamp;
                    _rateLines = 0;
                }
                else
                    _rateLines += added;
                var elapsed = (timestamp - _rateWindowStart) / (double)Stopwatch.Frequency;
                if (elapsed >= 1)
                {
                    _recentLineRate = _rateLines / elapsed;
                    _rateWindowStart = timestamp;
                    _rateLines = 0;
                }
            }
            return added > 0;
        }
    }

    internal IReadOnlyList<OsdWaterfallLine> GetSnapshot()
    {
        lock (_gate)
            return _snapshot ??= _lines.ToArray();
    }

    private long SlotAt(long timestamp) =>
        (long)(((Int128)(timestamp - _origin) * _linesPerSecond) / Stopwatch.Frequency);

    private long Deadline(long slot) =>
        _origin + (long)(((Int128)slot * Stopwatch.Frequency + _linesPerSecond - 1) / _linesPerSecond);

    private void FlushBuckets()
    {
        while (_buckets.Count > 0)
        {
            var bucket = _buckets.Dequeue();
            _lines.Enqueue(new OsdWaterfallLine(bucket.Frames.ToArray(),
                OsdWaterfallHistory.NextLineIdentity(), _stream ?? 0, _generation, bucket.LastTimestamp));
            while (_lines.Count > MaximumLines)
                _lines.Dequeue();
            _snapshot = null;
        }
    }

    private void ResetClock()
    {
        _buckets.Clear();
        _origin = 0;
        _nextSlot = 0;
        _lastReceived = 0;
        _lastFrames = null;
        _lastFramesTimestamp = 0;
        _tail = null;
    }
}
