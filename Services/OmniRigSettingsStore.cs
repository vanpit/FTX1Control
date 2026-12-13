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
    OmniRigRigProfile Rig1Profile = OmniRigRigProfile.FullTransceiver,
    OmniRigRigProfile Rig2Profile = OmniRigRigProfile.FullTransceiver,
    string? RegistrationBackupPath = null,
    bool CloseToSystemTray = true);

public sealed record OmniRigSettingsLoadResult(
    OmniRigSettings Settings,
    ArbitrationSettings LegacyArbitrationSettings,
    bool HasLegacyArbitrationSettings);

public sealed class OmniRigSettingsStore
{
    private sealed record LegacyOmniRigSettings(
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

    private readonly string _path;

    public OmniRigSettingsStore(string path) => _path = path;

    public static OmniRigSettingsStore CreateDefault() => new(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "FTX1Control",
        "omnirig-server.json"));

    public OmniRigSettings Load()
        => LoadConfiguration().Settings;

    public OmniRigSettingsLoadResult LoadConfiguration()
    {
        try
        {
            var json = File.ReadAllText(_path);
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            var hasLegacyArbitrationSettings = root.ValueKind == JsonValueKind.Object
                && (root.TryGetProperty(nameof(LegacyOmniRigSettings.Mode), out _)
                    || root.TryGetProperty(nameof(LegacyOmniRigSettings.ArbitrationEnabled), out _)
                    || root.TryGetProperty(nameof(LegacyOmniRigSettings.Rig1Priority), out _)
                    || root.TryGetProperty(nameof(LegacyOmniRigSettings.Rig2Priority), out _)
                    || root.TryGetProperty(nameof(LegacyOmniRigSettings.CatPttWatchdogSeconds), out _));
            var legacy = JsonSerializer.Deserialize<LegacyOmniRigSettings>(json)
                ?? throw new InvalidDataException("OmniRig settings contain no settings.");
            return new(
                new OmniRigSettings(legacy.Enabled, legacy.AutomaticStartup, legacy.StartMinimized,
                    legacy.KeepInSystemTray, legacy.Rig1Profile, legacy.Rig2Profile,
                    legacy.RegistrationBackupPath, legacy.CloseToSystemTray),
                new ArbitrationSettings(legacy.ArbitrationEnabled && legacy.Mode == OmniRigServerMode.Enhanced,
                    legacy.CatPttWatchdogSeconds, legacy.Rig1Priority, legacy.Rig2Priority),
                hasLegacyArbitrationSettings);
        }
        catch (FileNotFoundException)
        {
            return new(new OmniRigSettings(), new ArbitrationSettings(), false);
        }
        catch (DirectoryNotFoundException)
        {
            return new(new OmniRigSettings(), new ArbitrationSettings(), false);
        }
    }

    public void Save(OmniRigSettings settings)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        var temporary = $"{_path}.{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllText(temporary, JsonSerializer.Serialize(settings));
            File.Move(temporary, _path, overwrite: true);
        }
        finally
        {
            try { File.Delete(temporary); } catch { }
        }
    }
}
