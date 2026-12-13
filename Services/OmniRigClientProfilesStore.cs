using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;

namespace FTX1Control.Services;

internal sealed record OmniRigClientProfile(
    string DisplayName,
    int Priority,
    bool CanTuneFrequency,
    bool CanChangeMode,
    bool CanChangeRouting,
    bool CanControlPtt)
{
    internal static OmniRigClientProfile Default => new("Unknown client", 30, false, false, false, false);
}

internal sealed record OmniRigExecutableProfile(string ExecutablePath, OmniRigClientProfile Profile);

internal sealed record OmniRigClientProfiles(
    OmniRigClientProfile Fallback,
    OmniRigExecutableProfile[] Applications)
{
    internal static OmniRigClientProfiles Default => new(OmniRigClientProfile.Default, Array.Empty<OmniRigExecutableProfile>());

    internal OmniRigClientProfile Resolve(string? executablePath)
    {
        if (executablePath is null) return Fallback;
        if (string.IsNullOrWhiteSpace(executablePath) || !Path.IsPathFullyQualified(executablePath))
            throw new ArgumentException("The client executable path must be absolute.", nameof(executablePath));
        var normalized = Path.GetFullPath(executablePath);
        foreach (var application in Applications)
            if (string.Equals(application.ExecutablePath, normalized, StringComparison.OrdinalIgnoreCase))
                return application.Profile;
        return Fallback;
    }
}

internal sealed class OmniRigClientProfilesStore(string path)
{
    private readonly string _path = Path.GetFullPath(path);

    internal static OmniRigClientProfilesStore CreateDefault() => new(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "FTX1Control", "omnirig-client-profiles.json"));

    internal OmniRigClientProfiles Load()
    {
        string json;
        try { json = File.ReadAllText(_path); }
        catch (FileNotFoundException) { return OmniRigClientProfiles.Default; }
        catch (DirectoryNotFoundException) { return OmniRigClientProfiles.Default; }

        var profiles = JsonSerializer.Deserialize<OmniRigClientProfiles>(json)
            ?? throw new InvalidDataException("OmniRig client profiles contain no settings.");
        return Normalize(profiles);
    }

    internal void Save(OmniRigClientProfiles profiles)
    {
        var normalized = Normalize(profiles);
        var directory = Path.GetDirectoryName(_path)
            ?? throw new InvalidOperationException("The profiles directory is unavailable.");
        Directory.CreateDirectory(directory);
        var temporary = $"{_path}.{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllText(temporary, JsonSerializer.Serialize(normalized));
            File.Move(temporary, _path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }

    private static OmniRigClientProfiles Normalize(OmniRigClientProfiles profiles)
    {
        ArgumentNullException.ThrowIfNull(profiles);
        Validate(profiles.Fallback);
        if (profiles.Applications is null)
            throw new InvalidDataException("The OmniRig application profile list is missing.");

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var applications = new OmniRigExecutableProfile[profiles.Applications.Length];
        for (var index = 0; index < applications.Length; index++)
        {
            var application = profiles.Applications[index]
                ?? throw new InvalidDataException("An OmniRig application profile is missing.");
            Validate(application.Profile);
            if (string.IsNullOrWhiteSpace(application.ExecutablePath)
                || !Path.IsPathFullyQualified(application.ExecutablePath))
                throw new InvalidDataException("An OmniRig profile requires an absolute executable path.");
            var executable = Path.GetFullPath(application.ExecutablePath);
            if (!seen.Add(executable))
                throw new InvalidDataException($"Duplicate OmniRig application profile: {executable}");
            applications[index] = application with { ExecutablePath = executable };
        }
        return profiles with { Applications = applications };
    }

    private static void Validate(OmniRigClientProfile? profile)
    {
        if (profile is null || string.IsNullOrWhiteSpace(profile.DisplayName)
            || profile.Priority is < 0 or > 100)
            throw new InvalidDataException("An OmniRig client profile has an invalid name or priority.");
    }
}
