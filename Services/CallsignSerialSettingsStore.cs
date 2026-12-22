using System;
using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Linq;

namespace FTX1Control.Services;

internal readonly record struct CallsignColors(byte Prefix, byte Digits, byte Suffix)
{
    public static CallsignColors White => new(0xFF, 0xFF, 0xFF);
}

internal readonly record struct FrequencyColor(byte Red, byte Green, byte Blue)
{
    public static FrequencyColor Default => new(0x40, 0x80, 0xFF);
}

internal sealed record CallsignSerialSettings(string? PortName, int BaudRate,
    byte PrefixColor = 0xFF, byte DigitsColor = 0xFF, byte SuffixColor = 0xFF, byte FrequencyColor = 0,
    byte TuneColor = 0xFF, byte TuneFrequencyColor = 0, bool ExternalSpectrumEnabled = false,
    HdmiBottomPanelMode BottomPanelMode = HdmiBottomPanelMode.AudioSpectrum,
    int WaterfallFramesPerSecond = 20, int WaterfallWidthHz = 20_000,
    HdmiStatusPanelSettings? StatusPanel = null,
    int HdmiAutoOffMinutes = 0);

internal sealed class CallsignSerialSettingsStore
{
    private readonly string _path;
    public CallsignSerialSettingsStore(string path) => _path = path;
    public static CallsignSerialSettingsStore CreateDefault() => new(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FTX1Control", "callsign-serial.json"));

    public CallsignSerialSettings Load()
    {
        string json;
        try { json = File.ReadAllText(_path); }
        catch (FileNotFoundException) { return new(null, 115200); }
        catch (DirectoryNotFoundException) { return new(null, 115200); }

        var settings = JsonSerializer.Deserialize<CallsignSerialSettings>(json);
        if (settings is null || !IsValid(settings))
            throw new InvalidDataException("Invalid callsign serial settings.");
        return settings;
    }

    public static bool IsValid(CallsignSerialSettings settings) =>
        (settings.PortName is null
            || Regex.IsMatch(settings.PortName, @"\ACOM[0-9]+\z", RegexOptions.IgnoreCase))
        && Enum.IsDefined(settings.BottomPanelMode)
        && settings.WaterfallFramesPerSecond is 5 or 10 or 15 or 20 or 25 or 30
        && Array.Exists(FpgaWaterfallProtocol.WidthOptionsHz,
            width => width == settings.WaterfallWidthHz)
        && settings.HdmiAutoOffMinutes is >= 0 and <= 60
        && IsStatusPanelValid(settings.StatusPanel);

    private static bool IsStatusPanelValid(HdmiStatusPanelSettings? panel)
    {
        if (panel is null) return true;
        if (panel.FieldCount is < 1 or > 8
            || panel.LabelScale is not (1 or 2 or 3 or 4 or 6 or 8)
            || panel.ValueScale is not (1 or 2 or 3 or 4 or 6 or 8)
            || panel.LabelScale > panel.ValueScale
            || panel.LeftMargin < 0 || panel.RightMargin < 0 || panel.TopMargin < 0
            || panel.VerticalGap < 0 || panel.HorizontalGap < 0)
            return false;
        return panel.ParameterIds is null
            || (panel.ParameterIds.Length == panel.FieldCount
                && panel.ParameterIds.All(id => HdmiStatusPanelCatalog.Find(id) is not null));
    }

    public void Save(CallsignSerialSettings settings)
    {
        if (!IsValid(settings))
            throw new ArgumentOutOfRangeException(nameof(settings));
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        var temporaryPath = $"{_path}.{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllText(temporaryPath, JsonSerializer.Serialize(settings));
            File.Move(temporaryPath, _path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporaryPath)) File.Delete(temporaryPath);
        }
    }
}
