using System;
using System.IO;
using FTX1Control.Services;

namespace OmniRigChecks;

internal static class ClientProfileChecks
{
    internal static void Run()
    {
        var directory = Path.Combine(Path.GetTempPath(), "FTX1Control-profiles-" + Guid.NewGuid().ToString("N"));
        var path = Path.Combine(directory, "profiles.json");
        try
        {
            var store = new OmniRigClientProfilesStore(path);
            var initial = store.Load();
            if (initial.Fallback.CanTuneFrequency || initial.Fallback.CanChangeMode
                || initial.Fallback.CanChangeRouting || initial.Fallback.CanControlPtt
                || initial.Applications.Length != 0)
                throw new InvalidOperationException("The default unknown-client profile must deny control permissions.");

            var executable = Path.Combine(directory, "app", "..", "radio.exe");
            var profile = new OmniRigClientProfile("Radio", 85, true, false, true, false);
            var fallback = initial.Fallback with { Priority = 20, CanControlPtt = false };
            store.Save(new(fallback, new[] { new OmniRigExecutableProfile(executable, profile) }));
            var loaded = store.Load();
            if (loaded.Fallback != fallback || loaded.Applications.Length != 1
                || loaded.Applications[0].Profile != profile
                || loaded.Applications[0].ExecutablePath != Path.GetFullPath(executable))
                throw new InvalidOperationException("Client profiles did not survive a normalized round trip.");
            if (loaded.Resolve(executable.ToUpperInvariant()) != profile
                || loaded.Resolve(Path.Combine(directory, "new-client.exe")) != fallback
                || loaded.Resolve(null) != fallback)
                throw new InvalidOperationException("Known, new, and unknown clients resolved to incorrect profiles.");

            var original = File.ReadAllText(path);
            ExpectInvalid(() => store.Save(new(fallback, new[]
            {
                new OmniRigExecutableProfile(executable, profile),
                new OmniRigExecutableProfile(Path.GetFullPath(executable).ToUpperInvariant(), profile)
            })));
            ExpectInvalid(() => store.Save(new(fallback with { Priority = 101 }, Array.Empty<OmniRigExecutableProfile>())));
            ExpectInvalid(() => store.Save(new(fallback, new[] { new OmniRigExecutableProfile("radio.exe", profile) })));
            if (File.ReadAllText(path) != original)
                throw new InvalidOperationException("An invalid profile update overwrote saved profiles.");

            File.WriteAllText(path, "{\"Fallback\":null,\"Applications\":[]}");
            ExpectInvalid(() => store.Load());
            Console.WriteLine("OmniRig client profile persistence checks passed.");
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
            if (Directory.Exists(directory)) Directory.Delete(directory);
        }
    }

    private static void ExpectInvalid(Action action)
    {
        try { action(); }
        catch (InvalidDataException) { return; }
        throw new InvalidOperationException("Invalid client profiles were accepted.");
    }
}
