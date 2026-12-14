using System;

namespace FTX1Control.Services;

internal sealed class SdrConnectWaterfallSmoother
{
    private byte[] _horizontal = [];
    private byte[] _previous = [];
    private byte[] _lastOutput = [];
    private bool[] _previousValid = [];
    private bool _hasPrevious;
    private bool _hasSignature;
    private double _rangeStartHz;
    private double _rangeEndHz;
    private uint _streamId;
    private uint _generation;
    private int _width;
    private int _frequencyPercent = -1;
    private int _temporalPercent = -1;
    private int _lineRate;
    private long _previousTimestamp;
    private long _lastCommittedLineId;
    private bool _hasLastCommittedLineId;

    internal void Reset()
    {
        _hasPrevious = false;
        _hasSignature = false;
        _previousTimestamp = 0;
        _lastCommittedLineId = 0;
        _hasLastCommittedLineId = false;
        _frequencyPercent = -1;
        _temporalPercent = -1;
        _lineRate = 0;
    }

    internal void ProcessLine(Span<byte> values, ReadOnlySpan<bool> validPixels,
        double rangeStartHz, double rangeEndHz, uint streamId, uint generation,
        long lineId, long timestamp, int linesPerSecond, int frequencyPercent,
        int temporalPercent, bool commitLine)
    {
        if (values.Length == 0 || (!validPixels.IsEmpty && validPixels.Length != values.Length))
            throw new ArgumentException("Waterfall values and validity mask must have matching nonzero widths.");
        if (!double.IsFinite(rangeStartHz) || !double.IsFinite(rangeEndHz) || rangeEndHz <= rangeStartHz)
            throw new ArgumentOutOfRangeException(nameof(rangeEndHz));
        if (linesPerSecond is < 1 or > 60)
            throw new ArgumentOutOfRangeException(nameof(linesPerSecond));
        if (frequencyPercent is < 0 or > 30 || temporalPercent is < 0 or > 80)
            throw new ArgumentOutOfRangeException(nameof(frequencyPercent));

        EnsureBuffers(values.Length);
        if (_frequencyPercent != frequencyPercent || _temporalPercent != temporalPercent
            || _lineRate != linesPerSecond)
        {
            Reset();
            EnsureBuffers(values.Length);
            _frequencyPercent = frequencyPercent;
            _temporalPercent = temporalPercent;
            _lineRate = linesPerSecond;
        }

        if (!_hasSignature || _rangeStartHz != rangeStartHz || _rangeEndHz != rangeEndHz
            || _streamId != streamId || _generation != generation || _width != values.Length)
        {
            ResetHistory();
            _rangeStartHz = rangeStartHz;
            _rangeEndHz = rangeEndHz;
            _streamId = streamId;
            _generation = generation;
            _width = values.Length;
            _hasSignature = true;
        }

        if (commitLine && _hasLastCommittedLineId && lineId == _lastCommittedLineId)
        {
            _lastOutput.AsSpan().CopyTo(values);
            return;
        }

        if (frequencyPercent > 0)
        {
            values.CopyTo(_horizontal);
            var h = frequencyPercent / 100d;
            for (var index = 1; index < values.Length - 1; index++)
            {
                if (!IsValid(validPixels, index - 1) || !IsValid(validPixels, index)
                    || !IsValid(validPixels, index + 1))
                    continue;

                var left = _horizontal[index - 1];
                var center = _horizontal[index];
                var right = _horizontal[index + 1];
                var localPeak = center - (left + right) / 2d;
                var adaptedH = localPeak > 16
                    ? h * (1 - 0.9 * Math.Clamp((localPeak - 16) / 96d, 0, 1))
                    : h;
                values[index] = (byte)Math.Clamp(
                    (int)Math.Round(adaptedH * left + (1 - 2 * adaptedH) * center + adaptedH * right,
                        MidpointRounding.AwayFromZero), 0, 255);
            }
        }

        if (!commitLine)
            return;

        var elapsedSeconds = _previousTimestamp == 0 || timestamp <= _previousTimestamp
            ? 0
            : (timestamp - _previousTimestamp) / (double)System.Diagnostics.Stopwatch.Frequency;
        var resetAfterSeconds = Math.Max(2, 3d / linesPerSecond);
        if ((_previousTimestamp != 0 && timestamp < _previousTimestamp)
            || elapsedSeconds > resetAfterSeconds)
            ResetHistory();

        if (temporalPercent > 0 && _hasPrevious)
        {
            var elapsed = _previousTimestamp == 0 || timestamp <= _previousTimestamp
                ? 1d / linesPerSecond : elapsedSeconds;
            var retention = Math.Pow(temporalPercent / 100d, elapsed * 20);
            var currentWeight = 1 - retention;
            for (var index = 0; index < values.Length; index++)
            {
                if (!IsValid(validPixels, index) || !_previousValid[index])
                    continue;
                values[index] = (byte)Math.Clamp(
                    (int)Math.Round(currentWeight * values[index] + retention * _previous[index],
                        MidpointRounding.AwayFromZero), 0, 255);
            }
        }

        values.CopyTo(_previous);
        values.CopyTo(_lastOutput);
        _previousValid.AsSpan().Clear();
        if (validPixels.IsEmpty)
            _previousValid.AsSpan().Fill(true);
        else
            validPixels.CopyTo(_previousValid);
        _hasPrevious = true;
        _previousTimestamp = timestamp;
        _lastCommittedLineId = lineId;
        _hasLastCommittedLineId = true;
    }

    private void EnsureBuffers(int width)
    {
        if (_horizontal.Length == width)
            return;
        _horizontal = new byte[width];
        _previous = new byte[width];
        _lastOutput = new byte[width];
        _previousValid = new bool[width];
        _hasPrevious = false;
        _hasSignature = false;
    }

    private void ResetHistory()
    {
        _hasPrevious = false;
        _previousTimestamp = 0;
        _lastCommittedLineId = 0;
        _hasLastCommittedLineId = false;
        _previousValid.AsSpan().Clear();
    }

    private static bool IsValid(ReadOnlySpan<bool> validPixels, int index) =>
        validPixels.IsEmpty || validPixels[index];
}
