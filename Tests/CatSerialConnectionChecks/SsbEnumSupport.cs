namespace FTX1Control.Services;

internal enum SsbDetectionOsdSortOrder
{
    Frequency,
    SignalStrength,
    Confidence
}

internal enum SsbDetectionBandPlanFilter
{
    None,
    ExcludeNarrowDigital,
    ExcludeNarrowAndPreferredDigital
}
