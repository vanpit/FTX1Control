using System;
using System.Collections.Generic;
using System.Diagnostics;

namespace FTX1Control.Services;

internal sealed record OsdWaterfallLine(
    IReadOnlyList<PanoramaSpectrumFrame> Frames,
    long Identity = 0,
    uint StreamId = 0,
    uint Generation = 0,
    long Timestamp = 0,
    bool IsPending = false)
{
    public OsdWaterfallLine(IReadOnlyList<PanoramaSpectrumFrame> frames)
        : this(frames, 0, 0, 0, 0, false) { }
}

internal sealed class OsdWaterfallHistory
{
    private const int MaximumLines = 512;
    private static long _nextLineIdentity;
    internal static long NextLineIdentity() => System.Threading.Interlocked.Increment(ref _nextLineIdentity);
    private readonly object _gate = new();
    private readonly Queue<OsdWaterfallLine> _lines = new();
    private readonly List<PanoramaSpectrumFrame> _pending = [];
    private int _linesPerSecond;
    private long _pendingIdentity;
    private long _pendingTimestamp;
    private uint _generation;
    private long _origin;
    private long _slot;
    private uint? _stream;
    private bool _normalized;
    private long _rateWindowStart;
    private long _lastLineTimestamp;
    private int _rateLines;
    private double _recentLineRate;
    private OsdWaterfallLine[]? _snapshot;

    internal double RecentLinesPerSecond
    {
        get
        {
            lock (_gate)
                return _lastLineTimestamp != 0 && Stopwatch.GetElapsedTime(_lastLineTimestamp).TotalSeconds <= 2
                    ? _recentLineRate : 0;
        }
    }

    internal OsdWaterfallHistory(int linesPerSecond) => SetSpeed(linesPerSecond);

    internal void Clear()
    {
        lock (_gate)
        {
            _snapshot = null;
            _lines.Clear();
            _pending.Clear();
            _stream = null;
            _origin = 0;
            _pendingIdentity = 0;
            _pendingTimestamp = 0;
            _generation++;
            _rateWindowStart = 0;
            _lastLineTimestamp = 0;
            _rateLines = 0;
            _recentLineRate = 0;
        }
    }

    internal void SetSpeed(int linesPerSecond)
    {
        if (linesPerSecond is < 1 or > 60)
            throw new ArgumentOutOfRangeException(nameof(linesPerSecond));
        lock (_gate)
        {
            if (_linesPerSecond == linesPerSecond)
                return;
            _snapshot = null;
            CommitPending();
            _linesPerSecond = linesPerSecond;
            _origin = 0;
        }
    }

    internal void Add(FtxSpectrumFrame frame, long timestamp) => AddNormalized(frame, timestamp, null);

    internal void AddNormalized(FtxSpectrumFrame frame, long timestamp, byte[]? intensities)
    {
        if (!frame.FrequencyTrusted)
            return;
        lock (_gate)
        {
            _snapshot = null;
            if (_stream is uint stream
                && (stream != frame.StreamId || _normalized != (intensities is not null)))
            {
                _lines.Clear();
                _pending.Clear();
                _origin = 0;
                _pendingIdentity = 0;
                _pendingTimestamp = 0;
                _generation++;
            }
            _stream = frame.StreamId;
            _normalized = intensities is not null;
            if (_origin == 0)
            {
                _origin = timestamp;
                _slot = 0;
                StartPendingLine(timestamp);
                RecordLine(timestamp);
            }
            var slot = (long)((timestamp - _origin) / (double)Stopwatch.Frequency * _linesPerSecond);
            if (slot != _slot)
            {
                CommitPending();
                _slot = slot;
                StartPendingLine(timestamp);
                RecordLine(timestamp);
            }

            var data = frame.SpectrumData;
            if (intensities is not null)
            {
                data = new byte[frame.SpectrumData.Length];
                for (var i = 0; i < data.Length; i++)
                    data[i] = intensities[frame.SpectrumData[i]];
            }
            var incoming = new PanoramaSpectrumFrame(frame.LowerEdgeHz, frame.BinSpacingHz, data);
            for (var index = 0; index < _pending.Count; index++)
            {
                var existing = _pending[index];
                if (existing.LowerEdgeHz != incoming.LowerEdgeHz || existing.BinSpacingHz != incoming.BinSpacingHz
                    || existing.SpectrumData.Length != incoming.SpectrumData.Length)
                    continue;
                for (var bin = 0; bin < existing.SpectrumData.Length; bin++)
                    existing.SpectrumData[bin] = Math.Max(existing.SpectrumData[bin], incoming.SpectrumData[bin]);
                return;
            }
            _pending.Add(intensities is null
                ? incoming with { SpectrumData = (byte[])incoming.SpectrumData.Clone() }
                : incoming);
        }
    }

    internal IReadOnlyList<OsdWaterfallLine> GetSnapshot()
    {
        lock (_gate)
        {
            if (_snapshot is not null)
                return _snapshot;
            var result = new OsdWaterfallLine[_lines.Count + (_pending.Count > 0 ? 1 : 0)];
            _lines.CopyTo(result, 0);
            if (_pending.Count > 0)
            {
                var frames = new PanoramaSpectrumFrame[_pending.Count];
                for (var i = 0; i < frames.Length; i++)
                    frames[i] = _pending[i] with { SpectrumData = (byte[])_pending[i].SpectrumData.Clone() };
                result[^1] = new OsdWaterfallLine(
                    frames, _pendingIdentity, _stream ?? 0, _generation, _pendingTimestamp, true);
            }
            return _snapshot = result;
        }
    }

    private void RecordLine(long timestamp)
    {
        _lastLineTimestamp = timestamp;
        if (_rateWindowStart == 0)
        {
            _rateWindowStart = timestamp;
        }
        else
            _rateLines++;
        var seconds = (timestamp - _rateWindowStart) / (double)Stopwatch.Frequency;
        if (seconds >= 1)
        {
            _recentLineRate = _rateLines / seconds;
            _rateLines = 0;
            _rateWindowStart = timestamp;
        }
    }

    private void StartPendingLine(long timestamp)
    {
        _pendingIdentity = NextLineIdentity();
        _pendingTimestamp = timestamp;
    }

    private void CommitPending()
    {
        if (_pending.Count == 0)
            return;
        _lines.Enqueue(new OsdWaterfallLine(
            _pending.ToArray(), _pendingIdentity, _stream ?? 0, _generation, _pendingTimestamp));
        _pending.Clear();
        _pendingIdentity = 0;
        _pendingTimestamp = 0;
        while (_lines.Count > MaximumLines - 1)
            _lines.Dequeue();
    }
}
