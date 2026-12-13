using System;
using System.IO;
using System.Text.Json;

namespace FTX1Control.Services;

public sealed record ArbitrationSettings(
    bool Enabled = false,
    int CatPttWatchdogSeconds = 120,
    int Rig1Priority = 30,
    int Rig2Priority = 20);

public sealed class ArbitrationSettingsStore
{
    private readonly string _path;

    public ArbitrationSettingsStore(string path) => _path = Path.GetFullPath(path);

    public static ArbitrationSettingsStore CreateDefault() => new(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "FTX1Control", "arbitration.json"));

    public ArbitrationSettings LoadOrMigrate(ArbitrationSettings? legacySettings)
    {
        try
        {
            var json = File.ReadAllText(_path);
            return JsonSerializer.Deserialize<ArbitrationSettings>(json)
                ?? throw new InvalidDataException("Arbitration settings contain no settings.");
        }
        catch (FileNotFoundException)
        {
            return legacySettings is null ? new ArbitrationSettings() : MigrateAndSave(legacySettings);
        }
        catch (DirectoryNotFoundException)
        {
            return legacySettings is null ? new ArbitrationSettings() : MigrateAndSave(legacySettings);
        }
    }

    public void Save(ArbitrationSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var directory = Path.GetDirectoryName(_path)
            ?? throw new InvalidOperationException("The arbitration settings directory is unavailable.");
        Directory.CreateDirectory(directory);
        var temporary = $"{_path}.{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllText(temporary, JsonSerializer.Serialize(settings));
            File.Move(temporary, _path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }

    private ArbitrationSettings MigrateAndSave(ArbitrationSettings legacySettings)
    {
        Save(legacySettings);
        return legacySettings;
    }
}
