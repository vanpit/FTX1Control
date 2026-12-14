using System;
using System.Diagnostics;
using System.IO;
using System.Security;
using System.Text.Json;

namespace FTX1Control.Services;

public sealed record AlertPresentation(bool Lcd = true, bool Trx = true, bool Osd = true, bool High = false);

public sealed record AlertSettings(
    AlertPresentation CatDisconnect,
    AlertPresentation CatError,
    AlertPresentation Swr,
    AlertPresentation Power,
    AlertPresentation Noise,
    AlertPresentation Sub,
    AlertPresentation Sdr)
{
    public AlertPresentation OutOfHamBand { get; init; } = new(Osd: false);
    public AlertPresentation TunerOff { get; init; } = new(High: true);

    public static AlertSettings Default => new(
        new(High: true), new(), new(), new(), new(), new(), new());
}

internal sealed class AlertSettingsStore(string path)
{
    public static AlertSettingsStore CreateDefault() => new(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FTX1Control", "alerts.json"));

    public AlertSettings Load()
    {
        string json;
        try { json = File.ReadAllText(path); }
        catch (FileNotFoundException) { return AlertSettings.Default; }
        catch (DirectoryNotFoundException) { return AlertSettings.Default; }
        var settings = JsonSerializer.Deserialize<AlertSettings>(json);
        if (settings is null || settings.CatDisconnect is null || settings.CatError is null
            || settings.Swr is null || settings.Power is null || settings.Noise is null
            || settings.Sub is null || settings.Sdr is null || settings.OutOfHamBand is null
            || settings.TunerOff is null)
            throw new InvalidDataException("Invalid alert settings.");
        return settings;
    }

    public void Save(AlertSettings settings)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporaryPath = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllText(temporaryPath, JsonSerializer.Serialize(settings));
            File.Move(temporaryPath, path, overwrite: true);
        }
        finally
        {
            try { File.Delete(temporaryPath); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or SecurityException)
            {
                Trace.TraceError($"Unable to remove temporary alert settings: {exception}");
            }
        }
    }
}
