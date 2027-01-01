using System;
using System.Globalization;
using Avalonia.Data.Converters;

namespace FTX1Control.Views;

public sealed class SettingsCategoryConverter(string category) : IValueConverter
{
    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        string.Equals(value?.ToString(), category, StringComparison.Ordinal);

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

public static class SettingsCategoryConverters
{
    public static SettingsCategoryConverter General { get; } = new("General");
    public static SettingsCategoryConverter Radio { get; } = new("Radio");
    public static SettingsCategoryConverter Presets { get; } = new("Presets");
    public static SettingsCategoryConverter Alerts { get; } = new("Alerts");
    public static SettingsCategoryConverter Encoder { get; } = new("Encoder");
    public static SettingsCategoryConverter Keyboard { get; } = new("Keyboard");
    public static SettingsCategoryConverter Osd { get; } = new("Osd");
    public static SettingsCategoryConverter Sdr { get; } = new("Sdr");
    public static SettingsCategoryConverter Audio { get; } = new("Audio");
    public static SettingsCategoryConverter Fpga { get; } = new("Fpga");
    public static SettingsCategoryConverter Api { get; } = new("Api");
    public static SettingsCategoryConverter OmniRig { get; } = new("OmniRig");
    public static SettingsCategoryConverter Arbitration { get; } = new("Arbitration");
    public static SettingsCategoryConverter Log4Om { get; } = new("Log4Om");
    public static SettingsCategoryConverter Diagnostics { get; } = new("Diagnostics");
}
