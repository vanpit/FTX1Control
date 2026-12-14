using System;

namespace FTX1Control.Services;

internal readonly record struct SdrConnectTuningConfiguration(long CenterFrequencyHz, uint SampleRateHz);

internal sealed class SdrConnectTuningWindow
{
    private const double SampleEdgeMarginFraction = 0.10;
    private long _centerFrequencyHz;
    private uint _sampleRateHz;

    internal SdrConnectTuningConfiguration Update(long frequencyHz, int viewportWidthHz)
    {
        var band = SdrConnectBandPlan.Find(frequencyHz);
        if (band is { } preset)
        {
            _centerFrequencyHz = preset.PanoramaCenterHz;
            _sampleRateHz = GetSampleRate(preset);
        }
        else
        {
            if (_sampleRateHz == 0)
                _sampleRateHz = 250_000;
            if (_centerFrequencyHz == 0 || !CoversViewport(frequencyHz, viewportWidthHz))
                _centerFrequencyHz = frequencyHz;
        }

        return new SdrConnectTuningConfiguration(_centerFrequencyHz, _sampleRateHz);
    }

    private bool CoversViewport(long frequencyHz, int viewportWidthHz)
    {
        var nominalHalfRate = _sampleRateHz / 2d;
        var edgeMarginHz = _sampleRateHz * SampleEdgeMarginFraction;
        var usableHalfRate = nominalHalfRate - edgeMarginHz;
        var requiredHalfWidth = Math.Max(0, viewportWidthHz) / 2d;
        return Math.Abs(frequencyHz - _centerFrequencyHz) + requiredHalfWidth <= usableHalfRate;
    }

    private static uint GetSampleRate(SdrConnectBand band) => band.Name switch
    {
        "80 m" or "20 m" or "15 m" => 1_000_000,
        "40 m" => 500_000,
        "10 m" => 2_000_000,
        _ => 500_000
    };
}
