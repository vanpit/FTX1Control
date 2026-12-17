using System;
using System.IO;
using System.Linq;
using System.Threading;
using FTX1Control.Models;
using FTX1Control.Services;
using FTX1Control.ViewModels;

namespace OmniRigChecks;

internal static class ClientManagementChecks
{
    internal static void Run()
    {
        var directory = Path.Combine(Path.GetTempPath(), "FTX1Control-client-ui-" + Guid.NewGuid().ToString("N"));
        var path = Path.Combine(directory, "profiles.json");
        var store = new OmniRigClientProfilesStore(path);
        using var cat = new CatSerialConnection();
        using var gate = new SemaphoreSlim(1, 1);
        var radio = new RadioSession(new RadioTuningState(), cat, gate, (_, _) => { },
            new RadioCommandArbiter(), clientProfiles: OmniRigClientProfiles.Default);
        using var manager = new OmniRigClientManagementViewModel(radio, store, OmniRigClientProfiles.Default, "");
        try
        {
            manager.ClientProfileName = "Unknown";
            manager.ClientCanTune = true;
            manager.ClientProfilePriority = 23;
            manager.SaveClientProfileCommand.Execute(null);
            if (!store.Load().Fallback.CanTuneFrequency || store.Load().Fallback.Priority != 23
                || manager.ClientProfilesError.Length != 0)
                throw new InvalidOperationException("The fallback profile was not saved.");

            var exe = Path.Combine(directory, "logger.exe");
            Directory.CreateDirectory(directory);
            File.WriteAllText(exe, "");
            manager.AddClientProfile(exe);
            var added = store.Load();
            if (added.Applications.Length != 1
                || added.Applications[0].ExecutablePath != Path.GetFullPath(exe)
                || added.Applications[0].Profile.DisplayName != "logger"
                || added.Applications[0].Profile.Priority != 23
                || !added.Applications[0].Profile.CanTuneFrequency
                || manager.SelectedClientProfile?.Path != Path.GetFullPath(exe))
                throw new InvalidOperationException("A client profile could not be added for an unlaunched executable.");

            manager.AddClientProfile(Path.GetFullPath(exe).ToUpperInvariant());
            if (store.Load().Applications.Length != 1 || manager.ClientProfilesError.Length == 0)
                throw new InvalidOperationException("A duplicate client profile was added.");

            manager.ClientProfilesError = "";
            manager.SelectedActiveClient = new(Guid.NewGuid(), "OmniRig", "Logger", 123, exe,
                DateTime.UtcNow, 2, "RIG1", "", DateTime.Now, 23, "");
            if (manager.SelectedClientProfile?.Path != exe || manager.ClientProfileName != "logger")
                throw new InvalidOperationException("Selecting an active client did not select its application profile.");
            manager.EditActiveClientCommand.Execute(null);
            manager.ClientCanChangeMode = true;
            manager.ClientProfilePriority = 67;
            manager.SaveClientProfileCommand.Execute(null);
            var saved = store.Load().Resolve(exe);
            if (saved.DisplayName != "logger" || saved.Priority != 67 || !saved.CanTuneFrequency
                || !saved.CanChangeMode || saved.CanControlPtt || manager.ClientProfiles.Count != 2
                || !manager.CanRemoveClientProfile)
                throw new InvalidOperationException("The selected active client's profile was not saved.");
            manager.ClientProfilePriority = 101;
            manager.SaveClientProfileCommand.Execute(null);
            if (manager.ClientProfilesError.Length == 0 || store.Load().Resolve(exe).Priority != 67)
                throw new InvalidOperationException("An invalid priority was saved or not reported.");

            manager.SelectedClientProfile = manager.ClientProfiles.Single(item => item.Path == Path.GetFullPath(exe));
            manager.RemoveSelectedClientProfile();
            if (store.Load().Applications.Length != 0 || manager.ClientProfiles.Count != 1
                || manager.SelectedClientProfile?.Path is not null || manager.CanRemoveClientProfile)
                throw new InvalidOperationException("The selected client profile was not removed from persistent settings.");
            Console.WriteLine("OmniRig client management persistence checks passed.");
        }
        finally
        {
            radio.Dispose();
            if (File.Exists(path)) File.Delete(path);
            if (File.Exists(Path.Combine(directory, "logger.exe")))
                File.Delete(Path.Combine(directory, "logger.exe"));
            if (Directory.Exists(directory)) Directory.Delete(directory);
        }
    }
}
