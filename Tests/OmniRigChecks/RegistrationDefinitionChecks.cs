using System;
using System.IO;
using System.Linq;
using Microsoft.Win32;
using FTX1Control.Services;

namespace OmniRigChecks;

internal static class RegistrationDefinitionChecks
{
    internal static void Run()
    {
        if (!OperatingSystem.IsWindows()) return;

        var classId = Guid.NewGuid();
        var libraryId = Guid.NewGuid();
        var progId = "FTX1Control.OmniRigProbe." + Guid.NewGuid().ToString("N");
        var token = Guid.NewGuid().ToString("N");
        var directory = Path.Combine(Path.GetTempPath(), "FTX1Control-registration-" + token);
        var journal = Path.Combine(directory, "snapshot.json");
        var markerBase = $@"Software\FTX1Control\OmniRigRegistrationTests\{token}";
        var executable = Path.Combine(directory, "probe-server.exe");
        var typeLibrary = Path.Combine(directory, "probe.tlb");

        try
        {
            Directory.CreateDirectory(directory);
            File.WriteAllBytes(typeLibrary, new byte[] { 0 });
            var interfaceIds = OmniRigRegistration.InstallIsolated(journal, markerBase, classId, progId,
                libraryId, executable, typeLibrary);
            Assert(OmniRigRegistration.IsCompleteRegistrationForExecutable(classId, progId,
                libraryId, executable, typeLibrary, interfaceIds), "The generated registration is incomplete.");

            var changes = OmniRigRegistration.CreateChanges(classId, progId, libraryId,
                executable, typeLibrary, interfaceIds);
            if (changes.Select(change => $"{change.View}:{change.KeyPath}:{change.ValueName}")
                    .Distinct(StringComparer.OrdinalIgnoreCase).Count() != changes.Count)
                throw new InvalidOperationException("The generated registration has duplicate values.");
            if (changes.Any(change => change.View is not (RegistryView.Registry32 or RegistryView.Registry64)))
                throw new InvalidOperationException("The generated registration omitted a registry view.");

            OmniRigRegistration.RestoreIsolated(journal, markerBase);
            if (File.Exists(journal))
                throw new InvalidOperationException("The registration journal remained after a successful restore.");
            if (OmniRigRegistration.IsRegisteredForExecutable(classId, executable))
                throw new InvalidOperationException("The isolated class remained registered after rollback.");
            AssertRegistryKeyAbsent(RegistryView.Registry32, classId);
            AssertRegistryKeyAbsent(RegistryView.Registry64, classId);
            foreach (var interfaceId in interfaceIds)
            {
                AssertRegistryInterfaceAbsent(RegistryView.Registry32, interfaceId);
                AssertRegistryInterfaceAbsent(RegistryView.Registry64, interfaceId);
            }
            foreach (var view in new[] { RegistryView.Registry32, RegistryView.Registry64 })
            {
                using var root = RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, view);
                root.DeleteSubKeyTree(markerBase, throwOnMissingSubKey: false);
            }
        }
        finally
        {
            if (File.Exists(journal))
                OmniRigRegistration.RestoreIsolated(journal, markerBase);
            foreach (var view in new[] { RegistryView.Registry32, RegistryView.Registry64 })
            {
                using var root = RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, view);
                root.DeleteSubKeyTree(markerBase, throwOnMissingSubKey: false);
            }
            try { Directory.Delete(directory, recursive: true); }
            catch (DirectoryNotFoundException) { }
        }
    }

    private static void AssertRegistryKeyAbsent(RegistryView view, Guid classId)
    {
        using var root = RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, view);
        using var key = root.OpenSubKey($@"Software\Classes\CLSID\{{{classId:D}}}");
        if (key is not null)
            throw new InvalidOperationException($"The isolated CLSID remained in the {view} registry view.");
    }

    private static void AssertRegistryInterfaceAbsent(RegistryView view, Guid interfaceId)
    {
        using var root = RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, view);
        using var key = root.OpenSubKey($@"Software\Classes\Interface\{{{interfaceId:D}}}");
        if (key is not null)
            throw new InvalidOperationException($"An isolated interface IID remained in the {view} registry view.");
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
