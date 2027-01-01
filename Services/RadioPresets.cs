using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Globalization;
using System.Text.Json;
using FTX1Control.Models;

namespace FTX1Control.Services;

internal sealed record RadioPreset(Guid Id, string Name, Dictionary<string, decimal> Values);
internal sealed record PresetChoice(decimal Value, string Label)
{
    public override string ToString() => Label;
}

internal sealed record PresetParameter(string Id, string Polish, string English, decimal Min = 0,
    decimal Max = 0, decimal Step = 1, PresetChoice[]? Choices = null)
{
    public override string ToString() => Label;
    internal string Label => LanguageService.IsEnglish ? English : Polish;
    internal bool Accepts(decimal value) => Choices is not null
        ? Choices.Any(choice => choice.Value == value)
        : value >= Min && value <= Max && (value - Min) % Step == 0;

    internal string Range => Step == 1
        ? FormattableString.Invariant($"{Min} – {Max}")
        : FormattableString.Invariant($"{Min} – {Max} / {Step}");

    internal static bool TryParse(string? text, out decimal value)
    {
        const NumberStyles style = NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint;
        return decimal.TryParse(text?.Trim(), style, CultureInfo.CurrentCulture, out value)
            || decimal.TryParse(text?.Trim(), style, CultureInfo.InvariantCulture, out value)
            || decimal.TryParse(text?.Trim().Replace(',', '.'), style, CultureInfo.InvariantCulture, out value);
    }
}

internal static class PresetParameters
{
    private static readonly PresetChoice[] Modes = "123456789ABCDEFHI"
        .Select(code => new PresetChoice(code, RadioCatParser.GetModeDisplay(code)!)).ToArray();
    private static readonly PresetChoice[] Toggle = Choices("OFF", "ON");
    private static readonly PresetChoice[] Agc = Choices("OFF", "FAST", "MID", "SLOW", "AUTO");
    private static readonly PresetChoice[] Clar = Choices("OFF", "RX", "TX", "RX+TX");

    private static PresetChoice[] Choices(params string[] labels) =>
        labels.Select((label, index) => new PresetChoice(index, label)).ToArray();

    // Order matters: tune first, set band/mode-dependent controls next, enable SPLIT last.
    internal static readonly IReadOnlyList<PresetParameter> All =
    [
        new("main.frequency", "Częstotliwość MAIN (Hz)", "MAIN frequency (Hz)", 1, 999_999_999),
        new("main.mode", "Tryb MAIN", "MAIN mode", Choices: Modes),
        new("sub.frequency", "Częstotliwość SUB (Hz)", "SUB frequency (Hz)", 1, 999_999_999),
        new("sub.mode", "Tryb SUB", "SUB mode", Choices: Modes),
        new("tx.power", "Moc TX (W)", "TX power (W)", 5, 100),
        new("main.volume", "Głośność MAIN (%)", "MAIN volume (%)", 0, 100),
        new("sub.volume", "Głośność SUB (%)", "SUB volume (%)", 0, 100),
        new("main.rfGain", "RF GAIN MAIN (%)", "MAIN RF gain (%)", 0, 100),
        new("sub.rfGain", "RF GAIN SUB (%)", "SUB RF gain (%)", 0, 100),
        new("main.squelch", "Squelch MAIN (%)", "MAIN squelch (%)", 0, 100),
        new("sub.squelch", "Squelch SUB (%)", "SUB squelch (%)", 0, 100),
        new("nb.level", "Poziom NB (0 = OFF)", "NB level (0 = OFF)", 0, 10),
        new("dnr.level", "Poziom DNR (0 = OFF)", "DNR level (0 = OFF)", 0, 10),
        new("dLevel", "D-LEVEL (dB)", "D-LEVEL (dB)", -30, 30, 0.5m),
        new("mic.gain", "Wzmocnienie mikrofonu (%)", "Microphone gain (%)", 0, 100),
        new("mic.eq", "Korektor mikrofonu", "Microphone equalizer", Choices: Toggle),
        new("amc.level", "Poziom AMC", "AMC level", 1, 100),
        new("proc.level", "Poziom PROC (0 = OFF)", "PROC level (0 = OFF)", 0, 100),
        new("main.agc", "AGC MAIN", "MAIN AGC", Choices: Agc),
        new("sub.agc", "AGC SUB", "SUB AGC", Choices: Agc),
        new("main.dnf", "Auto DNF MAIN", "MAIN Auto DNF", Choices: Toggle),
        new("sub.dnf", "Auto DNF SUB", "SUB Auto DNF", Choices: Toggle),
        new("main.clarMode", "Tryb CLAR MAIN", "MAIN CLAR mode", Choices: Clar),
        new("sub.clarMode", "Tryb CLAR SUB", "SUB CLAR mode", Choices: Clar),
        new("main.clarOffset", "Offset CLAR MAIN (Hz)", "MAIN CLAR offset (Hz)", -9990, 9990, 10),
        new("sub.clarOffset", "Offset CLAR SUB (Hz)", "SUB CLAR offset (Hz)", -9990, 9990, 10),
        new("filter.width", "Szerokość filtra RX (Hz)", "RX filter bandwidth (Hz)", 50, 16000),
        new("filter.shift", "SHIFT RX (Hz)", "RX SHIFT (Hz)", -1200, 1200, 20),
        new("filter.notch", "NOTCH RX", "RX NOTCH", Choices: Toggle),
        new("filter.notchHz", "Pozycja NOTCH RX (Hz)", "RX NOTCH position (Hz)", 10, 3200, 10),
        new("filter.contour", "CONTOUR RX", "RX CONTOUR", Choices: Toggle),
        new("filter.contourHz", "Pozycja CONTOUR RX (Hz)", "RX CONTOUR position (Hz)", 10, 3200, 10),
        new("split", "SPLIT", "SPLIT", Choices: Toggle)
    ];

    internal static bool Valid(RadioPreset preset) =>
        preset.Id != Guid.Empty && !string.IsNullOrWhiteSpace(preset.Name) && preset.Name.Length <= 80
        && preset.Values is { Count: > 0 }
        && preset.Values.All(pair => All.Any(parameter => parameter.Id == pair.Key && parameter.Accepts(pair.Value)));
}

internal sealed class RadioPresetStore(string path)
{
    private List<RadioPreset>? _presets;

    internal IReadOnlyList<RadioPreset> GetAll()
    {
        if (_presets is not null) return _presets;

        List<RadioPreset>? loaded;
        try
        {
            loaded = JsonSerializer.Deserialize<List<RadioPreset>>(File.ReadAllText(path));
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            return _presets = [];
        }

        if (loaded is null || loaded.Any(preset => preset is null || !PresetParameters.Valid(preset))
            || loaded.Select(preset => preset.Id).Distinct().Count() != loaded.Count
            || loaded.Select(preset => preset.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count() != loaded.Count)
            throw new InvalidDataException("Invalid saved radio presets.");

        return _presets = loaded;
    }

    internal void Save(RadioPreset preset)
    {
        if (!PresetParameters.Valid(preset)) throw new ArgumentException("Invalid radio preset.");
        var next = GetAll().ToList();
        if (next.Any(item => item.Id != preset.Id && item.Name.Equals(preset.Name, StringComparison.OrdinalIgnoreCase)))
            throw new ArgumentException(LanguageService.IsEnglish
                ? "A preset with this name already exists." : "Preset o tej nazwie już istnieje.");

        var index = next.FindIndex(item => item.Id == preset.Id);
        if (index < 0) next.Add(preset);
        else next[index] = preset;
        Write(next);
    }

    internal void Delete(Guid id) => Write(GetAll().Where(preset => preset.Id != id).ToList());

    private void Write(List<RadioPreset> next)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllText(temporary, JsonSerializer.Serialize(next, new JsonSerializerOptions { WriteIndented = true }));
            File.Move(temporary, path, overwrite: true);
            _presets = next;
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }
}
