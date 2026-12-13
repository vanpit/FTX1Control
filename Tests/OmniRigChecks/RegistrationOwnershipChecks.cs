using System;
using System.IO;
using System.Linq;
using Microsoft.Win32;
using FTX1Control.Services;

namespace OmniRigChecks;

internal static class RegistrationOwnershipChecks
{
    internal static void Run()
    {
        if (!OperatingSystem.IsWindows()) return;
        var id = Guid.NewGuid();
        var token = Guid.NewGuid().ToString("N");
        var path = $@"Software\Classes\CLSID\{{{id:D}}}";
        var views = new[] { RegistryView.Registry32, RegistryView.Registry64 };
        var executable = Path.Combine(Path.GetTempPath(), "FTX1Control-registration-probe.exe");
        var expected = $"\"{executable}\"";
        var created = false;
        string? ownedCommand = null;
        try
        {
            foreach (var hive in new[] { RegistryHive.CurrentUser, RegistryHive.LocalMachine })
            foreach (var view in views)
            {
                using var root = RegistryKey.OpenBaseKey(hive, view);
                using var existing = root.OpenSubKey(path);
                if (existing is not null) throw new InvalidOperationException("The random test CLSID already exists.");
            }
            if (OmniRigRegistration.IsRegisteredForExecutable(id, executable))
                throw new InvalidOperationException("An unregistered CLSID was accepted.");
            foreach (var view in views)
            {
                using var root = RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, view);
                using var key = root.OpenSubKey(path, writable: true) ?? root.CreateSubKey(path);
                var existingToken = key.GetValue("FTX1ControlTestToken") as string;
                if (existingToken is not null && existingToken != token)
                    throw new InvalidOperationException("The test CLSID was claimed by another process.");
                if (existingToken is null && (key.ValueCount != 0 || key.SubKeyCount != 0))
                    throw new InvalidOperationException("The test CLSID changed while being created.");
                key.SetValue("FTX1ControlTestToken", token);
                created = true;
                using var server = key.CreateSubKey("LocalServer32");
                server.SetValue(null, expected, RegistryValueKind.String);
                ownedCommand = expected;
            }
            Assert(true, id, executable, "the current executable was rejected");
            SetCommand(expected + " -Embedding");
            Assert(true, id, executable, "the explicit embedding command was rejected");
            SetCommand(expected + " --unexpected");
            Assert(false, id, executable, "extra activation arguments were accepted");
            SetCommand("\"" + Path.Combine(Path.GetTempPath(), "other.exe") + "\"");
            Assert(false, id, executable, "a different executable was accepted");
            SetCommand(executable);
            Assert(false, id, executable, "an ambiguous unquoted executable was accepted");

            void SetCommand(string value)
            {
                foreach (var view in views)
                {
                    using var root = RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, view);
                    using var key = root.OpenSubKey(path, writable: true)
                        ?? throw new InvalidOperationException("The test CLSID disappeared.");
                    if ((string?)key.GetValue("FTX1ControlTestToken") != token)
                        throw new InvalidOperationException("The test CLSID changed ownership.");
                    using var server = key.OpenSubKey("LocalServer32", writable: true)
                        ?? throw new InvalidOperationException("The test LocalServer32 disappeared.");
                    var current = (string?)server.GetValue(null);
                    if (current == value) continue;
                    if (current != ownedCommand)
                        throw new InvalidOperationException("The test command changed externally.");
                    server.SetValue(null, value, RegistryValueKind.String);
                }
                ownedCommand = value;
            }
        }
        finally
        {
            if (created)
            {
                foreach (var view in views)
                {
                    using var root = RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, view);
                    using var key = root.OpenSubKey(path, writable: true);
                    if (key is null) continue;
                    using (var server = key.OpenSubKey("LocalServer32"))
                    {
                        if ((string?)key.GetValue("FTX1ControlTestToken") != token
                            || !key.GetValueNames().SequenceEqual(new[] { "FTX1ControlTestToken" })
                            || !key.GetSubKeyNames().SequenceEqual(new[] { "LocalServer32" })
                            || server is null || (string?)server.GetValue(null) != ownedCommand
                            || !server.GetValueNames().SequenceEqual(new[] { "" }) || server.SubKeyCount != 0)
                            throw new InvalidOperationException("Test registration changed externally; refusing cleanup.");
                    }
                    key.DeleteSubKey("LocalServer32");
                    key.Dispose();
                    root.DeleteSubKey(path);
                }
            }
        }
    }

    private static void Assert(bool expected, Guid id, string executable, string message)
    {
        if (OmniRigRegistration.IsRegisteredForExecutable(id, executable) != expected)
            throw new InvalidOperationException(message);
    }
}
