using System;
using Avalonia.Media;

namespace FTX1Control.Services;

public enum RfPassbandColorScheme
{
    Default,
    Amber,
    Magenta,
    Yellow,
    Orange,
    Coral,
    Monochrome
}

internal readonly record struct RfPassbandPalette(
    Color CentralLine,
    Color BoundaryLine,
    Color Fill,
    byte BoundaryAlpha);

internal static class RfPassbandColorSchemes
{
    internal static RfPassbandPalette Get(RfPassbandColorScheme scheme) =>
        scheme switch
        {
            RfPassbandColorScheme.Amber => new(
                Color.Parse("#FFFFFFFF"), Color.Parse("#FFFFC107"), Color.Parse("#FFFFC107"), 220),
            RfPassbandColorScheme.Magenta => new(
                Color.Parse("#FFFFFFFF"), Color.Parse("#FFFF4DCC"), Color.Parse("#FFFF4DCC"), 220),
            RfPassbandColorScheme.Yellow => new(
                Color.Parse("#FFF5F5F5"), Color.Parse("#FFFFD84D"), Color.Parse("#FFFFD84D"), 220),
            RfPassbandColorScheme.Orange => new(
                Color.Parse("#FFFFFFFF"), Color.Parse("#FFFFB347"), Color.Parse("#FFFFB347"), 220),
            RfPassbandColorScheme.Coral => new(
                Color.Parse("#FFFFFFFF"), Color.Parse("#FFFF7043"), Color.Parse("#FFFF7043"), 220),
            RfPassbandColorScheme.Monochrome => new(
                Color.Parse("#FFFFFFFF"), Color.Parse("#FFCCCCCC"), Color.Parse("#FFFFFFFF"), 220),
            _ => new(
                Color.Parse("#FF9A45"), Color.Parse("#FF48DC7E"), Color.Parse("#FF48DC7E"), 140)
        };
}
