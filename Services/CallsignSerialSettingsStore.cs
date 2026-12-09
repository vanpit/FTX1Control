using System;
using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;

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
    int WaterfallFramesPerSecond = 20, int WaterfallWidthHz = 20_000);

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
            width => width == settings.WaterfallWidthHz);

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
