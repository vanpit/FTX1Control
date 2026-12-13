using System;
using System.IO;
using System.Text.Json;
using FTX1Control.Models;

namespace FTX1Control.Services;

public sealed record OmniRigSettings(
    bool Enabled = false,
    bool AutomaticStartup = true,
    bool StartMinimized = false,
    bool KeepInSystemTray = false,
    OmniRigServerMode Mode = OmniRigServerMode.Compatibility,
    bool ArbitrationEnabled = false,
    OmniRigRigProfile Rig1Profile = OmniRigRigProfile.FullTransceiver,
    OmniRigRigProfile Rig2Profile = OmniRigRigProfile.FullTransceiver,
    string? RegistrationBackupPath = null,
    int Rig1Priority = 30,
    int Rig2Priority = 20,
    int CatPttWatchdogSeconds = 120,
    bool CloseToSystemTray = true);

public sealed class OmniRigSettingsStore
{
    private readonly string _path;

    public OmniRigSettingsStore(string path) => _path = path;

    public static OmniRigSettingsStore CreateDefault() => new(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "FTX1Control",
        "omnirig-server.json"));

    public OmniRigSettings Load()
    {
        try
        {
            var json = File.ReadAllText(_path);
            return Migrate(JsonSerializer.Deserialize<OmniRigSettings>(json) ?? new OmniRigSettings());
        }
        catch (FileNotFoundException)
        {
            return new OmniRigSettings();
        }
        catch (DirectoryNotFoundException)
        {
            return new OmniRigSettings();
        }
    }

    public void Save(OmniRigSettings settings)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        var temporary = $"{_path}.{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllText(temporary, JsonSerializer.Serialize(Canonicalize(settings)));
            File.Move(temporary, _path, overwrite: true);
        }
        finally
        {
            try { File.Delete(temporary); } catch { }
        }
    }

    private static OmniRigSettings Migrate(OmniRigSettings settings)
    {
        var enabled = settings.ArbitrationEnabled && settings.Mode == OmniRigServerMode.Enhanced;
        return settings with
        {
            Mode = enabled ? OmniRigServerMode.Enhanced : OmniRigServerMode.Compatibility,
            ArbitrationEnabled = enabled
        };
    }

    private static OmniRigSettings Canonicalize(OmniRigSettings settings) =>
        settings with { Mode = settings.ArbitrationEnabled ? OmniRigServerMode.Enhanced : OmniRigServerMode.Compatibility };
}
