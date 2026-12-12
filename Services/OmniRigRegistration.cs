using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using Microsoft.Win32;

namespace FTX1Control.Services;

public sealed record OmniRigRegistrationSnapshot(
    string ExecutablePath,
    DateTimeOffset CreatedUtc,
    IReadOnlyDictionary<string, RegistryValueSnapshot?> Values);

public sealed record RegistryValueSnapshot(
    RegistryValueKind Kind,
    object? Value);

public sealed class OmniRigRegistration
{
    public const string ProgId = "OmniRig.OmniRigX";
    public const string OmniRigClsId = "{0839E8C6-ED30-4950-8087-966F970F0CAE}";
    public const string OmniRigLibId = "{4FE359C5-A58F-459D-BE95-CA559FB4F270}";

    private readonly string _backupDirectory;

    public OmniRigRegistration(string? backupDirectory = null)
    {
        _backupDirectory = backupDirectory ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "FTX1Control",
            "OmniRigRegistration");
    }

    public static string? DetectOriginalServer()
    {
        using var classes = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry32)
            .OpenSubKey($@"Software\Classes\CLSID\{OmniRigClsId}\LocalServer32");
        var path = classes?.GetValue(null)?.ToString()?.Trim().Trim('"');
        if (string.IsNullOrWhiteSpace(path))
            return null;
        path = Environment.ExpandEnvironmentVariables(path);
        return File.Exists(path) ? path : null;
    }

    public void Install(string executablePath)
    {
        if (string.IsNullOrWhiteSpace(executablePath))
            throw new ArgumentException("Executable path is required.", nameof(executablePath));
        if (!Path.IsPathFullyQualified(executablePath))
            throw new ArgumentException("A fully qualified executable path is required.", nameof(executablePath));
        if (!File.Exists(executablePath))
            throw new FileNotFoundException("FTX1Control executable was not found.", executablePath);
        var normalized = Path.GetFullPath(executablePath);
        if (normalized.IndexOf($"{Path.DirectorySeparatorChar}Debug{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase) >= 0
            || normalized.IndexOf($"{Path.DirectorySeparatorChar}Release{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase) >= 0
                && normalized.IndexOf("bin", StringComparison.OrdinalIgnoreCase) < 0)
        {
            throw new InvalidOperationException("Development builds are not allowed for COM registration.");
        }

        Directory.CreateDirectory(_backupDirectory);
        var snapshot = CaptureSnapshot();
        var snapshotPath = Path.Combine(_backupDirectory, $"snapshot-{DateTime.UtcNow:yyyyMMddHHmmssfff}.json");
        File.WriteAllText(snapshotPath, JsonSerializer.Serialize(snapshot, new JsonSerializerOptions { WriteIndented = true }));

        try
        {
            using var classes = RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, RegistryView.Default)
                .CreateSubKey(@"Software\Classes", writable: true);
            if (classes is null)
                throw new InvalidOperationException("Cannot open per-user Classes registration.");
            InstallUnder(classes, normalized);

            using var wowClasses = RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, RegistryView.Registry32)
                .CreateSubKey(@"Software\Classes", writable: true);
            if (wowClasses is not null)
                InstallUnder(wowClasses, normalized);

            Verify(normalized);
        }
        catch
        {
            RestoreLatest();
            throw;
        }
    }

    public void RestoreLatest()
    {
        if (!Directory.Exists(_backupDirectory))
            return;
        string? latest = null;
        foreach (var file in Directory.EnumerateFiles(_backupDirectory, "snapshot-*.json"))
        {
            if (latest is null || StringComparer.Ordinal.Compare(file, latest) > 0)
                latest = file;
        }
        if (latest is null)
            return;

        OmniRigRegistrationSnapshot snapshot;
        try
        {
            snapshot = JsonSerializer.Deserialize<OmniRigRegistrationSnapshot>(File.ReadAllText(latest))
                ?? throw new InvalidDataException("Invalid OmniRig registration snapshot.");
        }
        catch
        {
            throw new InvalidOperationException("The saved OmniRig registration snapshot cannot be restored.");
        }

        var baseKey = RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, RegistryView.Default);
        RestoreValues(baseKey, snapshot.Values);
    }

    public void Verify(string executablePath)
    {
        using var classes = RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, RegistryView.Default)
            .OpenSubKey($@"Software\Classes\{ProgId}\CLSID");
        if (classes?.GetValue(null)?.ToString()?.Equals(OmniRigClsId, StringComparison.OrdinalIgnoreCase) != true)
            throw new InvalidOperationException("OmniRig ProgID registration could not be verified.");

        using var server = RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, RegistryView.Default)
            .OpenSubKey($@"Software\Classes\CLSID\{OmniRigClsId}\LocalServer32");
        var registered = server?.GetValue(null)?.ToString();
        if (!string.Equals(registered, executablePath, StringComparison.OrdinalIgnoreCase)
            && !string.Equals(registered, $"\"{executablePath}\" -Embedding", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("OmniRig CLSID registration could not be verified.");
    }

    private OmniRigRegistrationSnapshot CaptureSnapshot()
    {
        var values = new Dictionary<string, RegistryValueSnapshot?>();
        using var classes = RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, RegistryView.Default)
            .OpenSubKey(@"Software\Classes", writable: false);
        if (classes is not null)
        {
            CaptureSubkey(classes, $@"{ProgId}", values);
            CaptureSubkey(classes, $@"CLSID\{OmniRigClsId}", values);
            CaptureSubkey(classes, $@"TypeLib\{OmniRigLibId}", values);
        }
        return new OmniRigRegistrationSnapshot(Process.GetCurrentProcess().MainModule?.FileName ?? "FTX1Control",
            DateTimeOffset.UtcNow, values);
    }

    private static void CaptureSubkey(RegistryKey root, string path, IDictionary<string, RegistryValueSnapshot?> values)
    {
        using var key = root.OpenSubKey(path);
        if (key is null)
        {
            values[$@"Software\Classes\{path}"] = null;
            return;
        }
        foreach (var name in key.GetValueNames())
        {
            var kind = key.GetValueKind(name);
            values[$@"Software\Classes\{path}|{name}"] = new(kind, key.GetValue(name));
        }
        foreach (var subkeyName in key.GetSubKeyNames())
            CaptureSubkey(key, subkeyName, values);
    }

    private static void RestoreValues(RegistryKey baseKey, IReadOnlyDictionary<string, RegistryValueSnapshot?> values)
    {
        using var classes = baseKey.OpenSubKey(@"Software\Classes", writable: true);
        if (classes is null)
            return;

        foreach (var entry in values)
        {
            var separator = entry.Key.LastIndexOf('|');
            if (separator < 0)
                continue;
            var path = entry.Key.Substring(@"Software\Classes\".Length, separator - @"Software\Classes\".Length);
            using var key = classes.CreateSubKey(path, writable: true);
            if (key is null)
                continue;
            var name = entry.Key.Substring(separator + 1);
            if (entry.Value is null)
                key.DeleteValue(name, throwOnMissingValue: false);
            else
                key.SetValue(name, entry.Value.Value ?? string.Empty, entry.Value.Kind);
        }
    }

    private static void InstallUnder(RegistryKey classes, string executablePath)
    {
        using var progId = classes.CreateSubKey($@"{ProgId}", writable: true);
        progId?.SetValue(null, "OmniRig X");
        using var progCls = progId?.CreateSubKey("CLSID", writable: true);
        progCls?.SetValue(null, OmniRigClsId);

        using var clsid = classes.CreateSubKey($@"CLSID\{OmniRigClsId}", writable: true);
        clsid?.SetValue(null, "FTX1Control OmniRig Server");
        using var progIdSub = clsid?.CreateSubKey("ProgID", writable: true);
        progIdSub?.SetValue(null, ProgId);
        using var version = clsid?.CreateSubKey("Version", writable: true);
        version?.SetValue(null, "1.0");
        using var localServer = clsid?.CreateSubKey("LocalServer32", writable: true);
        localServer?.SetValue(null, $"\"{executablePath}\" -Embedding");
        using var typelib = clsid?.CreateSubKey("TypeLib", writable: true);
        typelib?.SetValue(null, OmniRigLibId);

        using var library = classes.CreateSubKey($@"TypeLib\{OmniRigLibId}\1.0", writable: true);
        library?.SetValue(null, "OmniRig Library");
        using var win32 = library?.CreateSubKey(@"0\win32", writable: true);
        win32?.SetValue(null, executablePath);
        using var flags = library?.CreateSubKey("FLAGS", writable: true);
        flags?.SetValue(null, 0, RegistryValueKind.DWord);
        using var help = library?.CreateSubKey("HELPDIR", writable: true);
        help?.SetValue(null, Path.GetDirectoryName(executablePath) ?? executablePath);
    }
}
