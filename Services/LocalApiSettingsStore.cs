using System;
using System.IO;
using System.Security;
using System.Text.Json;

namespace FTX1Control.Services;

internal sealed record LocalApiSettings(bool Enabled = true, int Port = 18765);

internal sealed class LocalApiSettingsStore
{
    private readonly string _path;

    public LocalApiSettingsStore(string path) => _path = path;

    internal string PresetsPath => Path.Combine(Path.GetDirectoryName(_path)!, "presets.json");

    public static LocalApiSettingsStore CreateDefault() => new(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "FTX1Control",
        "local-api.json"));

    public LocalApiSettings Load()
    {
        string json;
        try
        {
            json = File.ReadAllText(_path);
        }
        catch (FileNotFoundException)
        {
            return new();
        }
        catch (DirectoryNotFoundException)
        {
            return new();
        }

        var settings = JsonSerializer.Deserialize<LocalApiSettings>(json);
        if (settings is null || settings.Port is < 1 or > 65535)
        {
            throw new InvalidDataException("Invalid saved local API settings.");
        }

        return settings;
    }

    public void Save(LocalApiSettings settings)
    {
        if (settings.Port is < 1 or > 65535)
        {
            throw new ArgumentOutOfRangeException(nameof(settings));
        }

        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        var temporaryPath = $"{_path}.{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllText(temporaryPath, JsonSerializer.Serialize(settings));
            File.Move(temporaryPath, _path, overwrite: true);
        }
        finally
        {
            try
            {
                File.Delete(temporaryPath);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or SecurityException)
            {
                System.Diagnostics.Trace.TraceError($"Unable to remove temporary local API settings: {exception}");
            }
        }
    }
}
