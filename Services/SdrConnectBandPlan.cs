using System;
using System.Collections.Generic;

namespace FTX1Control.Services;

internal enum SdrConnectMode
{
    Lsb,
    Usb
}

internal readonly record struct SdrConnectBand(
    string Name,
    long LowerHz,
    long UpperHz,
    long PanoramaCenterHz,
    long DefaultFrequencyHz,
    SdrConnectMode DefaultMode);

internal static class SdrConnectBandPlan
{
    internal static string Step(string current, int delta)
    {
        var index = 0;
        while (index < Bands.Count && Bands[index].Name != current) index++;
        if (index == Bands.Count) index = delta > 0 ? -1 : 0;
        return Bands[(int)(((long)index + delta % Bands.Count + Bands.Count) % Bands.Count)].Name;
    }

    internal static IReadOnlyList<SdrConnectBand> Bands { get; } =
    [
        new("80 m", 3_500_000, 3_800_000, 3_650_000, 3_700_000, SdrConnectMode.Lsb),
        new("40 m", 7_000_000, 7_200_000, 7_100_000, 7_100_000, SdrConnectMode.Lsb),
        new("20 m", 14_000_000, 14_350_000, 14_175_000, 14_200_000, SdrConnectMode.Usb),
        new("15 m", 21_000_000, 21_450_000, 21_225_000, 21_300_000, SdrConnectMode.Usb),
        new("10 m", 28_000_000, 29_700_000, 28_850_000, 28_500_000, SdrConnectMode.Usb)
    ];

    internal static SdrConnectBand? Find(long frequencyHz)
    {
        foreach (var band in Bands)
            if (frequencyHz >= band.LowerHz && frequencyHz < band.UpperHz)
                return band;
        return null;
    }

    internal static SdrConnectBand? Find(string name)
    {
        foreach (var band in Bands)
            if (string.Equals(band.Name, name, StringComparison.OrdinalIgnoreCase))
                return band;
        return null;
    }
}
