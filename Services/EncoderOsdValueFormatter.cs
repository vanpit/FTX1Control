using System;
using System.Globalization;
namespace FTX1Control.Services;

internal enum EncoderOsdValueKind
{
    Frequency,
    Percentage,
    Power,
    Level,
    Offset,
    Decibels,
    PinnedFrequency
}

internal sealed record EncoderOsdValue(string Text, string Unit, EncoderOsdValueKind Kind);

internal sealed record EncoderOsdContent(string FunctionName, EncoderOsdValue Value, long Sequence,
    bool RefreshOnly = false,
    int? FrequencyHz = null,
    char? ModeCode = null,
    bool IsTuning = false,
    ReceiverFilterOsdState? Filters = null,
    bool IsFilterOverride = false,
    string? ActiveFilterParameter = null,
    bool FilterOverrideEnded = false,
    string? EncoderAction = null,
    string? EncoderOverrideFunction = null,
    bool IsTuningLocked = false);

internal static class EncoderOsdValueFormatter
{
    internal static EncoderOsdValue Format(EncoderOsdValueKind kind, object? value,
        RadioValuePresentation? presentation = null)
    {
        return kind switch
        {
            EncoderOsdValueKind.Frequency when value is int frequency =>
                new(FormatFrequency(frequency), "MHz", kind),
            EncoderOsdValueKind.Percentage when TryGetDouble(value, out var raw) =>
                new(FormatPercentage(raw, presentation), "%", kind),
            EncoderOsdValueKind.Power when value is int watts =>
                new(watts.ToString(CultureInfo.InvariantCulture), "W", kind),
            EncoderOsdValueKind.Level when value is int level =>
                new(level.ToString(CultureInfo.InvariantCulture), string.Empty, kind),
            EncoderOsdValueKind.Level when value is string levelText && !string.IsNullOrWhiteSpace(levelText) =>
                new(levelText, string.Empty, kind),
            EncoderOsdValueKind.Offset when value is int offset =>
                new(offset.ToString("+0;-0;0", CultureInfo.InvariantCulture), "Hz", kind),
            EncoderOsdValueKind.Decibels when value is decimal decibels =>
                new(decibels.ToString("+0.0;-0.0;0.0", CultureInfo.InvariantCulture), "dB", kind),
            EncoderOsdValueKind.PinnedFrequency when value is string callSign && !string.IsNullOrWhiteSpace(callSign) =>
                new(callSign, string.Empty, kind),
            EncoderOsdValueKind.PinnedFrequency when value is int pinnedHz =>
                new((pinnedHz / 1_000_000m).ToString("0.######", CultureInfo.InvariantCulture), string.Empty, kind),
            _ => new("—", string.Empty, kind)
        };
    }

    private static string FormatFrequency(int frequencyHz) =>
        $"{frequencyHz / 1_000_000}.{frequencyHz % 1_000_000 / 1000:000} {frequencyHz % 1000:000}";

    private static string FormatPercentage(double raw, RadioValuePresentation? presentation)
    {
        var minimum = presentation?.RawMinimum ?? 0;
        var maximum = presentation?.RawMaximum ?? 255;
        if (maximum <= minimum)
            return "—";

        var percent = Math.Clamp((raw - minimum) * 100 / (maximum - minimum), 0, 100);
        return Math.Round(percent, MidpointRounding.AwayFromZero).ToString(CultureInfo.InvariantCulture);
    }

    private static bool TryGetDouble(object? value, out double result)
    {
        switch (value)
        {
            case int integer:
                result = integer;
                return true;
            case double number when double.IsFinite(number):
                result = number;
                return true;
            default:
                result = 0;
                return false;
        }
    }
}
