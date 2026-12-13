using System;
using System.IO;
using System.Runtime.Versioning;
using Microsoft.Win32;

namespace FTX1Control.Services;

public sealed class OmniRigRegistration
{
    public const string ProgId = "OmniRig.OmniRigX";
    public const string OmniRigClsId = "{0839E8C6-ED30-4950-8087-966F970F0CAE}";
    public const string OmniRigLibId = "{4FE359C5-A58F-459D-BE95-CA559FB4F270}";

    [SupportedOSPlatform("windows")]
    internal static bool IsRegisteredForExecutable(Guid classId, string executablePath, string? probeArguments = null)
    {
        var executable = Path.GetFullPath(executablePath);
        var keyPath = $@"Software\Classes\CLSID\{{{classId:D}}}";
        foreach (var view in new[] { RegistryView.Registry32, RegistryView.Registry64 })
        {
            using var user = RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, view);
            using var machine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, view);
            using var userClass = user.OpenSubKey(keyPath);
            using var machineClass = userClass is null ? machine.OpenSubKey(keyPath) : null;
            using var server = (userClass ?? machineClass)?.OpenSubKey("LocalServer32");
            if (server?.GetValue(null, null, RegistryValueOptions.DoNotExpandEnvironmentNames) is not string command)
                return false;
            var value = command.Trim();
            if (value.Length < 3 || value[0] != '"') return false;
            var end = value.IndexOf('"', 1);
            if (end < 2) return false;
            var arguments = value[(end + 1)..].Trim();
            if (probeArguments is null)
            {
                if (arguments.Length != 0 && !arguments.Equals("-Embedding", StringComparison.OrdinalIgnoreCase))
                    return false;
            }
            else if (!arguments.Equals(probeArguments, StringComparison.Ordinal)
                && !arguments.Equals(probeArguments + " -Embedding", StringComparison.Ordinal))
                return false;
            string path;
            try { path = Path.GetFullPath(value[1..end]); }
            catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
            {
                return false;
            }
            if (!string.Equals(path, executable, StringComparison.OrdinalIgnoreCase)) return false;
        }
        return true;
    }

    public void Install(string executablePath) =>
        throw new NotSupportedException("OmniRig COM registration is disabled: the server and recovery mechanism are incomplete.");

    public void RestoreLatest() =>
        throw new NotSupportedException("Automatic OmniRig registration recovery is disabled: the existing snapshots cannot reliably restore the registry.");
}
