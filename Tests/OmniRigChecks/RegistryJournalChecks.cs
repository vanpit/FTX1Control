using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Win32;
using FTX1Control.Services;

namespace OmniRigChecks;

internal static class RegistryJournalChecks
{
    internal static void Run()
    {
        if (!OperatingSystem.IsWindows()) return;
        var id = Guid.NewGuid().ToString("D");
        var token = Guid.NewGuid().ToString("N");
        var scope = $@"Software\Classes\CLSID\{{{id}}}";
        var existingPath = scope + @"\Existing";
        var newPath = scope + @"\New\Child";
        var path32 = scope + @"\ThirtyTwo";
        var directory = Path.Combine(Path.GetTempPath(), "FTX1Control-registry-journal-" + Guid.NewGuid().ToString("N"));
        var journal = Path.Combine(directory, "snapshot.json");
        var interrupted = Path.Combine(directory, "interrupted.json");
        var raced = Path.Combine(directory, "raced.json");
        var crashInstall = Path.Combine(directory, "crash-install.json");
        var crashRestore = Path.Combine(directory, "crash-restore.json");
        var restoreRace = Path.Combine(directory, "restore-race.json");
        using var root = RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, RegistryView.Registry64);
        using var root32 = RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, RegistryView.Registry32);
        using (var collision = root.OpenSubKey(scope))
            if (collision is not null) throw new InvalidOperationException("The test CLSID already exists.");
        Directory.CreateDirectory(directory);
        var created = false;
        try
        {
            using (var key = root.CreateSubKey(scope))
            {
                if (key.ValueCount != 0 || key.SubKeyCount != 0)
                    throw new InvalidOperationException("The test CLSID appeared unexpectedly.");
                key.SetValue("FTX1ControlTestToken", token);
                created = true;
                using var existing = key.CreateSubKey("Existing");
                existing.SetValue("", "before", RegistryValueKind.String);
                existing.SetValue("Untouched", 42, RegistryValueKind.DWord);
            }
            using (var key32 = root32.OpenSubKey(scope, writable: true) ?? root32.CreateSubKey(scope))
            {
                var existingToken = (string?)key32.GetValue("FTX1ControlTestToken");
                if (existingToken is null && (key32.ValueCount != 0 || key32.SubKeyCount != 0)
                    || existingToken is not null && existingToken != token)
                    throw new InvalidOperationException("The 32-bit test CLSID changed unexpectedly.");
                if (existingToken is null) key32.SetValue("FTX1ControlTestToken", token);
            }
            var changes = new[]
            {
                new RegistryRegistrationJournal.Change(RegistryView.Registry64, existingPath, "", 1, StringData("installed")),
                new RegistryRegistrationJournal.Change(RegistryView.Registry64, newPath, "Setting", 3, new byte[] { 1, 2, 3 }),
                new RegistryRegistrationJournal.Change(RegistryView.Registry32, path32, "", 1, StringData("x86"))
            };
            try
            {
                RegistryRegistrationJournal.Apply(interrupted, scope, scope, changes,
                    () => throw new InvalidOperationException("simulated interruption"));
                throw new InvalidOperationException("The simulated interruption was ignored.");
            }
            catch (InvalidOperationException exception) when (exception.Message == "simulated interruption") { }
            using (var external = root.CreateSubKey(newPath))
                external.SetValue("ForeignBefore", "preserve", RegistryValueKind.String);
            RegistryRegistrationJournal.Restore(interrupted, scope, scope);
            AssertValue(existingPath, "", "before");
            using (var external = root.OpenSubKey(newPath, writable: true)!)
            {
                if ((string?)external.GetValue("ForeignBefore") != "preserve")
                    throw new InvalidOperationException("Interrupted recovery removed an externally created key.");
                external.DeleteValue("ForeignBefore");
            }
            using (var parent = root.OpenSubKey(scope + @"\New", writable: true)!)
                parent.DeleteSubKey("Child");
            using (var parent = root.OpenSubKey(scope, writable: true)!)
                parent.DeleteSubKey("New");

            var concurrentWrite = false;
            var rejectedRace = false;
            try
            {
                RegistryRegistrationJournal.Apply(raced, scope, scope, changes, () =>
                {
                    using var key = root.OpenSubKey(existingPath, writable: true)!;
                    key.SetValue("", "racing installer", RegistryValueKind.String);
                    concurrentWrite = true;
                });
            }
            catch (Exception exception) when (exception is IOException or System.ComponentModel.Win32Exception)
            {
                rejectedRace = true;
            }
            if (!rejectedRace)
                throw new InvalidOperationException("A concurrent installer change was not rejected.");
            AssertValue(existingPath, "", concurrentWrite ? "racing installer" : "before");
            if (concurrentWrite)
            {
                using var key = root.OpenSubKey(existingPath, writable: true)!;
                key.SetValue("", "before", RegistryValueKind.String);
            }
            if (File.Exists(raced)) RegistryRegistrationJournal.Restore(raced, scope, scope);

            RunChild("install", scope, crashInstall, token);
            AssertValue(existingPath, "", "before");
            RegistryRegistrationJournal.Restore(crashInstall, scope, scope);
            AssertValue(existingPath, "", "before");
            RegistryRegistrationJournal.Apply(crashRestore, scope, scope, new[] { changes[0] });
            RunChild("restore", scope, crashRestore, token);
            AssertValue(existingPath, "", "before");
            using (var key = root.OpenSubKey(existingPath, writable: true)!)
                key.SetValue("", "installed", RegistryValueKind.String);
            RegistryRegistrationJournal.Restore(crashRestore, scope, scope);
            AssertValue(existingPath, "", "installed");
            using (var key = root.OpenSubKey(existingPath, writable: true)!)
                key.SetValue("", "before", RegistryValueKind.String);

            RegistryRegistrationJournal.Apply(restoreRace, scope, scope, new[] { changes[0] });
            concurrentWrite = false;
            rejectedRace = false;
            try
            {
                RegistryRegistrationJournal.Restore(restoreRace, scope, scope, beforeCommit: () =>
                {
                    using var key = root.OpenSubKey(existingPath, writable: true)!;
                    key.SetValue("", "racing restore", RegistryValueKind.String);
                    concurrentWrite = true;
                });
            }
            catch (Exception exception) when (exception is IOException or System.ComponentModel.Win32Exception)
            {
                rejectedRace = true;
            }
            if (!rejectedRace) throw new InvalidOperationException("A concurrent restore conflict was not rejected.");
            AssertValue(existingPath, "", concurrentWrite ? "racing restore" : "installed");
            if (concurrentWrite)
            {
                using var key = root.OpenSubKey(existingPath, writable: true)!;
                key.SetValue("", "installed", RegistryValueKind.String);
            }
            RegistryRegistrationJournal.Restore(restoreRace, scope, scope);
            AssertValue(existingPath, "", "before");

            RegistryRegistrationJournal.Apply(journal, scope, scope, changes);
            AssertValue(existingPath, "", "installed");
            using (var view32 = root32.OpenSubKey(path32))
                if ((string?)view32?.GetValue("") != "x86")
                    throw new InvalidOperationException("The 32-bit registry view was not updated.");
            using (var child = root.OpenSubKey(newPath, writable: true)
                ?? throw new InvalidOperationException("The installed key is missing."))
            {
                if (child.GetValue("Setting") is not byte[] data || !data.AsSpan().SequenceEqual(new byte[] { 1, 2, 3 }))
                    throw new InvalidOperationException("The installed binary value is incorrect.");
                child.SetValue("Foreign", "preserve", RegistryValueKind.String);
            }
            var journalBytes = File.ReadAllBytes(journal);
            using (var document = JsonDocument.Parse(journalBytes))
            {
                var name = "FTX1ControlJournal-" + document.RootElement.GetProperty("Id").GetGuid().ToString("N");
                using (var child = root.OpenSubKey(newPath, writable: true)!)
                    child.DeleteValue(name);
                try
                {
                    RegistryRegistrationJournal.Restore(journal, scope, scope);
                    throw new InvalidOperationException("A replaced key was accepted.");
                }
                catch (InvalidOperationException exception) when (exception.Message.StartsWith("Registry key ownership changed externally:", StringComparison.Ordinal)) { }
                AssertValue(existingPath, "", "installed");
                using var restoredChild = root.OpenSubKey(newPath, writable: true)!;
                restoredChild.SetValue(name, "Owned:" + Convert.ToHexString(SHA256.HashData(journalBytes)), RegistryValueKind.String);
            }
            using (var key = root.OpenSubKey(existingPath, writable: true)!)
                key.SetValue("", "other installer", RegistryValueKind.String);
            try
            {
                RegistryRegistrationJournal.Restore(journal, scope, scope);
                throw new InvalidOperationException("An external modification was overwritten.");
            }
            catch (InvalidOperationException exception) when (exception.Message.StartsWith("Registry value changed externally:", StringComparison.Ordinal)) { }
            AssertValue(existingPath, "", "other installer");
            using (var child = root.OpenSubKey(newPath)!)
                if (child.GetValue("Setting") is not byte[])
                    throw new InvalidOperationException("A conflicting restore partially modified the registry.");
            using (var key = root.OpenSubKey(existingPath, writable: true)!)
                key.SetValue("", "installed", RegistryValueKind.String);
            RegistryRegistrationJournal.Restore(journal, scope, scope);
            RegistryRegistrationJournal.Restore(journal, scope, scope);
            AssertValue(existingPath, "", "before");
            using (var view32 = root32.OpenSubKey(path32))
                if (view32 is not null) throw new InvalidOperationException("The 32-bit test key was not removed.");
            using (var existing = root.OpenSubKey(existingPath)!)
                if ((int?)existing.GetValue("Untouched") != 42)
                    throw new InvalidOperationException("An untouched value was changed.");
            using (var child = root.OpenSubKey(newPath)!)
                if (child.GetValue("Setting") is not null || (string?)child.GetValue("Foreign") != "preserve")
                    throw new InvalidOperationException("Recovery did not preserve an external value.");
            using (var key = root.OpenSubKey(existingPath, writable: true)!)
                key.SetValue("", "installed", RegistryValueKind.String);
            RegistryRegistrationJournal.Restore(journal, scope, scope);
            AssertValue(existingPath, "", "installed");

            void AssertValue(string path, string name, string expected)
            {
                using var key = root.OpenSubKey(path);
                if ((string?)key?.GetValue(name) != expected)
                    throw new InvalidOperationException("The registry value does not match the expected state.");
            }
        }
        finally
        {
            if (created)
            {
                using var key = root.OpenSubKey(scope, writable: true)
                    ?? throw new InvalidOperationException("The test CLSID disappeared.");
                if ((string?)key.GetValue("FTX1ControlTestToken") != token)
                    throw new InvalidOperationException("Test registration ownership changed; refusing cleanup.");
                var ownedMarkers = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (var journalPath in new[] { journal, interrupted, raced, crashInstall, crashRestore, restoreRace })
                {
                    if (!File.Exists(journalPath)) continue;
                    var contents = File.ReadAllBytes(journalPath);
                    using var document = JsonDocument.Parse(contents);
                    var markerName = "FTX1ControlJournal-" + document.RootElement.GetProperty("Id").GetGuid().ToString("N");
                    var hash = Convert.ToHexString(SHA256.HashData(contents));
                    ownedMarkers.Add(markerName, "Owned:" + hash);
                    using (var marker = key.OpenSubKey(markerName))
                    {
                        if (marker is null) continue;
                        var value = (string?)marker.GetValue("State");
                        if ((value != "Applied:" + hash && value != "Restored:" + hash)
                            || marker.ValueCount != 1 || marker.SubKeyCount != 0)
                            throw new InvalidOperationException("Test journal marker changed; refusing cleanup.");
                    }
                    key.DeleteSubKey(markerName);
                }
                using (var child = key.OpenSubKey(@"New\Child", writable: true))
                {
                    if (child is not null)
                    {
                        foreach (var name in child.GetValueNames())
                        {
                            var value = child.GetValue(name);
                            var owned = ownedMarkers.TryGetValue(name, out var expectedMarker)
                                && value is string marker && marker == expectedMarker;
                            if (!owned && !(name == "Setting" && value is byte[] bytes
                                    && bytes.AsSpan().SequenceEqual(new byte[] { 1, 2, 3 }))
                                && !(name is "Foreign" or "ForeignBefore" && value is string text && text == "preserve"))
                                throw new InvalidOperationException("Unexpected test value; refusing cleanup.");
                            child.DeleteValue(name);
                        }
                        if (child.SubKeyCount != 0) throw new InvalidOperationException("Unexpected test child; refusing cleanup.");
                    }
                }
                using (var parent = key.OpenSubKey("New", writable: true))
                {
                    if (parent is not null)
                    {
                        foreach (var name in parent.GetValueNames())
                        {
                            if (!ownedMarkers.TryGetValue(name, out var expected) || (string?)parent.GetValue(name) != expected)
                                throw new InvalidOperationException("Unexpected test key; refusing cleanup.");
                            parent.DeleteValue(name);
                        }
                        parent.DeleteSubKey("Child", false);
                    }
                }
                key.DeleteSubKey("New", false);
                using (var view32 = root32.OpenSubKey(path32, writable: true))
                {
                    if (view32 is not null)
                    {
                        if (view32.SubKeyCount != 0)
                            throw new InvalidOperationException("The 32-bit test key changed externally; refusing cleanup.");
                        foreach (var name in view32.GetValueNames())
                        {
                            var value = (string?)view32.GetValue(name);
                            if (!(name == "" && value == "x86")
                                && !(ownedMarkers.TryGetValue(name, out var expected) && value == expected))
                                throw new InvalidOperationException("The 32-bit test key changed externally; refusing cleanup.");
                            view32.DeleteValue(name);
                        }
                    }
                }
                using (var key32 = root32.OpenSubKey(scope, writable: true))
                    key32?.DeleteSubKey("ThirtyTwo", false);
                using (var existing = key.OpenSubKey("Existing", writable: true))
                {
                    if (existing is not null)
                    {
                        foreach (var name in existing.GetValueNames())
                        {
                            var value = existing.GetValue(name);
                            if (!(name == "" && value is string text
                                    && text is "before" or "installed" or "other installer" or "racing installer" or "racing restore")
                                && !(name == "Untouched" && value is int number && number == 42))
                                throw new InvalidOperationException("Unexpected test value; refusing cleanup.");
                            existing.DeleteValue(name);
                        }
                    }
                }
                key.DeleteSubKey("Existing", false);
                if (key.SubKeyCount != 0 || key.ValueCount != 1)
                    throw new InvalidOperationException("Unexpected test registration content; refusing cleanup.");
                key.Dispose();
                root.DeleteSubKey(scope);
                using var remaining32 = root32.OpenSubKey(scope, writable: true);
                if (remaining32 is not null)
                {
                    if ((string?)remaining32.GetValue("FTX1ControlTestToken") != token
                        || remaining32.ValueCount != 1 || remaining32.SubKeyCount != 0)
                        throw new InvalidOperationException("The 32-bit test CLSID changed; refusing cleanup.");
                    remaining32.Dispose();
                    root32.DeleteSubKey(scope);
                }
            }
            if (File.Exists(journal)) File.Delete(journal);
            if (File.Exists(interrupted)) File.Delete(interrupted);
            if (File.Exists(raced)) File.Delete(raced);
            if (File.Exists(crashInstall)) File.Delete(crashInstall);
            if (File.Exists(crashRestore)) File.Delete(crashRestore);
            if (File.Exists(restoreRace)) File.Delete(restoreRace);
            Directory.Delete(directory);
        }
    }

    private static byte[] StringData(string value) => Encoding.Unicode.GetBytes(value + "\0");

    internal static void RunCrashProbe(string stage, string scope, string journal, string token)
    {
        const string prefix = @"Software\Classes\CLSID\";
        if (!OperatingSystem.IsWindows() || !scope.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
            || !Guid.TryParse(scope[prefix.Length..], out _)
            || !Path.GetFileName(Path.GetDirectoryName(Path.GetFullPath(journal)))!
                .StartsWith("FTX1Control-registry-journal-", StringComparison.Ordinal))
            throw new InvalidOperationException("The registry crash probe is not isolated.");
        using var root = RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, RegistryView.Registry64);
        using var key = root.OpenSubKey(scope);
        if ((string?)key?.GetValue("FTX1ControlTestToken") != token)
            throw new InvalidOperationException("The registry crash probe does not own its test key.");
        if (stage == "install")
        {
            RegistryRegistrationJournal.Apply(journal, scope, scope, new[]
            {
                new RegistryRegistrationJournal.Change(RegistryView.Registry64, scope + @"\Existing", "", 1,
                    StringData("installed"))
            }, () => Environment.Exit(73));
        }
        else if (stage == "restore")
            RegistryRegistrationJournal.Restore(journal, scope, scope, () => Environment.Exit(73));
        else throw new ArgumentException("Unexpected registry crash probe stage.");
        throw new InvalidOperationException("The registry crash probe did not exit at its interruption point.");
    }

    private static void RunChild(string stage, string scope, string journal, string token)
    {
        var executable = Environment.ProcessPath ?? throw new InvalidOperationException("Test executable path unavailable.");
        var start = new ProcessStartInfo(executable) { UseShellExecute = false };
        if (Path.GetFileNameWithoutExtension(executable).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            start.ArgumentList.Add(typeof(RegistryJournalChecks).Assembly.Location);
        start.ArgumentList.Add("--registration-crash-probe");
        start.ArgumentList.Add(stage);
        start.ArgumentList.Add(scope);
        start.ArgumentList.Add(journal);
        start.ArgumentList.Add(token);
        using var child = Process.Start(start) ?? throw new InvalidOperationException("Unable to start the registry crash probe.");
        if (!child.WaitForExit(30000) || child.ExitCode != 73)
            throw new InvalidOperationException("The registry crash probe did not terminate at the expected point.");
    }
}
