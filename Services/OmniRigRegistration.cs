using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using Microsoft.Win32;

[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("OmniRigChecks")]

namespace FTX1Control.Services;

[SupportedOSPlatform("windows")]
public sealed class OmniRigRegistration
{
    public const string ProgId = "OmniRig.OmniRigX";
    public const string OmniRigClsId = "{0839E8C6-ED30-4950-8087-966F970F0CAE}";
    public const string OmniRigLibId = "{4FE359C5-A58F-459D-BE95-CA559FB4F270}";

    private const string Classes = @"Software\Classes";
    private const string JournalMarkerBase = @"Software\FTX1Control\OmniRigRegistration";
    private const string RegistrationMutexName = @"Local\FTX1Control-OmniRigRegistration";
    private const string StandardAutomationProxy = "{00020424-0000-0000-C000-000000000046}";
    private static readonly RegistryView[] Views = { RegistryView.Registry32, RegistryView.Registry64 };

    public static string DefaultSnapshotPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "FTX1Control", "OmniRigRegistration.snapshot.json");

    [SupportedOSPlatform("windows")]
    internal static bool IsRegisteredForExecutable(Guid classId, string executablePath, string? probeArguments = null) =>
        GetServerRegistrationFailure(classId, executablePath, probeArguments) is null;

    private static string? GetServerRegistrationFailure(Guid classId, string executablePath, string? probeArguments)
    {
        var executable = Path.GetFullPath(executablePath);
        var keyPath = $@"Software\Classes\CLSID\{{{classId:D}}}";
        foreach (var view in Views)
        {
            using var user = RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, view);
            using var machine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, view);
            using var userClass = user.OpenSubKey(keyPath);
            using var machineClass = userClass is null ? machine.OpenSubKey(keyPath) : null;
            using var server = (userClass ?? machineClass)?.OpenSubKey("LocalServer32");
            if (server?.GetValue(null, null, RegistryValueOptions.DoNotExpandEnvironmentNames) is not string command)
                return $"The {view} LocalServer32 value is missing.";
            if (!TryParseLocalServerPath(command, out var path, out var arguments))
                return $"The {view} LocalServer32 command line is malformed: {command}";
            if (probeArguments is null)
            {
                if (arguments.Length != 0 && !arguments.Equals("-Embedding", StringComparison.OrdinalIgnoreCase))
                    return $"The {view} LocalServer32 command has unexpected arguments: {arguments}";
            }
            else if (!arguments.Equals(probeArguments, StringComparison.Ordinal)
                && !arguments.Equals(probeArguments + " -Embedding", StringComparison.Ordinal))
                return $"The {view} LocalServer32 command has unexpected arguments: {arguments}";
            if (!string.Equals(path, executable, StringComparison.OrdinalIgnoreCase))
                return $"The {view} LocalServer32 path differs: {path}";
        }
        return null;
    }

    [SupportedOSPlatform("windows")]
    internal static bool IsCompleteRegistrationForExecutable(string executablePath, string libraryPath) =>
        IsCompleteRegistrationForExecutable(Guid.Parse(OmniRigClsId), ProgId,
            Guid.Parse(OmniRigLibId), executablePath, libraryPath);

    internal static bool IsCompleteRegistrationForExecutable(Guid classId, string progId, Guid libraryId,
        string executablePath, string libraryPath, IReadOnlyList<Guid>? interfaceIds = null) =>
        GetRegistrationFailure(classId, progId, libraryId, executablePath, libraryPath, interfaceIds) is null;

    internal static string? GetRegistrationFailure(Guid classId, string progId, Guid libraryId,
        string executablePath, string libraryPath, IReadOnlyList<Guid>? interfaceIds = null)
    {
        var serverFailure = GetServerRegistrationFailure(classId, executablePath, null);
        if (serverFailure is not null) return serverFailure;
        var clsid = $"{{{classId:D}}}";
        var libid = $"{{{libraryId:D}}}";
        var tlb = Path.GetFullPath(libraryPath);
        foreach (var view in Views)
        {
            using var root = RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, view);
            if (!HasString(root, $@"{Classes}\{progId}\CLSID", null, clsid))
                return $"The {view} ProgID-to-CLSID mapping is incomplete.";
            if (!HasString(root, $@"{Classes}\CLSID\{clsid}\ProgID", null, progId))
                return $"The {view} CLSID ProgID mapping is incomplete.";
            if (!HasString(root, $@"{Classes}\CLSID\{clsid}\VersionIndependentProgID", null, progId))
                return $"The {view} CLSID version-independent ProgID mapping is incomplete.";
            if (!HasString(root, $@"{Classes}\CLSID\{clsid}\TypeLib", null, libid))
                return $"The {view} CLSID TypeLib mapping is incomplete.";
            var architecture = view == RegistryView.Registry32 ? "win32" : "win64";
            if (!HasString(root, $@"{Classes}\TypeLib\{libid}\1.0\0\{architecture}", null, tlb))
                return $"The {view} TypeLib path is incomplete.";
            foreach (var (iid, name) in GetInterfaces(interfaceIds))
            {
                var path = $@"{Classes}\Interface\{iid}";
                if (!HasString(root, path, "ProxyStubClsid32", StandardAutomationProxy)
                    || !HasString(root, path, "TypeLib", libid)
                    || !HasString(root, path + @"\TypeLib", "Version", "1.0"))
                    return $"The {view} Automation proxy mapping for {name} is incomplete.";
            }
        }
        return null;
    }

    [SupportedOSPlatform("windows")]
    public string Install(string executablePath)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("COM registration requires Windows.");
        using var registrationLock = AcquireRegistrationLock();
        var executable = Path.GetFullPath(executablePath);
        if (!File.Exists(executable)) throw new FileNotFoundException("FTX1Control executable was not found.", executable);
        var library = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(executable)!, "OmniRig-independent.tlb"));
        if (!File.Exists(library)) throw new FileNotFoundException("The independent OmniRig type library is missing.", library);

        var snapshot = DefaultSnapshotPath;
        if (File.Exists(snapshot))
        {
            if (IsCompleteRegistrationForExecutable(executable, library)) return snapshot;
            throw new InvalidOperationException("An earlier COM registration snapshot exists. Restore it before installing another build.");
        }
        ThrowIfRegisteredServerIsRunning(Guid.Parse(OmniRigClsId), snapshot, Process.GetCurrentProcess().Id);
        Directory.CreateDirectory(Path.GetDirectoryName(snapshot)!);
        InstallRegistration(snapshot, JournalMarkerBase, Guid.Parse(OmniRigClsId), ProgId,
            Guid.Parse(OmniRigLibId), executable, library);
        if (IsCompleteRegistrationForExecutable(executable, library)) return snapshot;
        RegistryRegistrationJournal.Restore(snapshot, Classes, JournalMarkerBase);
        throw new InvalidOperationException("COM registration verification failed; the prior per-user state was restored. "
            + GetRegistrationFailure(Guid.Parse(OmniRigClsId), ProgId, Guid.Parse(OmniRigLibId), executable, library));
    }

    internal void EnsureNoCompetingServer()
    {
        ThrowIfRegisteredServerIsRunning(Guid.Parse(OmniRigClsId), DefaultSnapshotPath,
            Process.GetCurrentProcess().Id);
    }

    internal static Guid[] InstallIsolated(string snapshotPath, string markerBase, Guid classId,
        string progId, Guid libraryId, string executablePath, string libraryPath)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("COM registration requires Windows.");
        if (classId == Guid.Empty || libraryId == Guid.Empty || string.IsNullOrWhiteSpace(progId))
            throw new ArgumentException("The isolated COM identity is invalid.");
        if (File.Exists(snapshotPath))
            throw new InvalidOperationException("The isolated test snapshot already exists.");
        var interfaceIds = Interfaces.Select(_ => Guid.NewGuid()).ToArray();
        InstallRegistration(snapshotPath, markerBase, classId, progId, libraryId,
            executablePath, libraryPath, interfaceIds);
        if (IsCompleteRegistrationForExecutable(classId, progId, libraryId,
                executablePath, libraryPath, interfaceIds))
            return interfaceIds;
        throw new InvalidOperationException("Isolated COM registration verification failed. "
            + GetRegistrationFailure(classId, progId, libraryId, executablePath, libraryPath, interfaceIds));
    }

    internal static void RestoreIsolated(string snapshotPath, string markerBase)
    {
        RegistryRegistrationJournal.Restore(snapshotPath, Classes, markerBase);
        File.Delete(snapshotPath);
    }

    private static void InstallRegistration(string snapshot, string markerBase, Guid classId,
        string progId, Guid libraryId, string executablePath, string libraryPath,
        IReadOnlyList<Guid>? interfaceIds = null)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(snapshot))!);
        using (var user64 = RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, RegistryView.Registry64))
            user64.CreateSubKey(markerBase, writable: true)?.Dispose();
        RegistryRegistrationJournal.Apply(snapshot, Classes, markerBase,
            CreateChanges(classId, progId, libraryId, executablePath, libraryPath, interfaceIds));
    }

    [SupportedOSPlatform("windows")]
    public void RestoreLatest(string? snapshotPath = null)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("COM registration recovery requires Windows.");
        using var registrationLock = AcquireRegistrationLock();
        var snapshot = Path.GetFullPath(snapshotPath ?? DefaultSnapshotPath);
        if (!File.Exists(snapshot)) throw new FileNotFoundException("No OmniRig registration snapshot is available.", snapshot);
        ThrowIfRegisteredServerIsRunning(Guid.Parse(OmniRigClsId), snapshot, Process.GetCurrentProcess().Id);
        RegistryRegistrationJournal.Restore(snapshot, Classes, JournalMarkerBase);
        File.Delete(snapshot);
    }

    internal static IReadOnlyList<RegistryRegistrationJournal.Change> CreateChanges(
        Guid classId, string progId, Guid libraryId, string executablePath, string libraryPath,
        IReadOnlyList<Guid>? interfaceIds = null)
    {
        var clsid = $"{{{classId:D}}}";
        var libid = $"{{{libraryId:D}}}";
        var serverCommand = $"\"{Path.GetFullPath(executablePath)}\"";
        var tlb = Path.GetFullPath(libraryPath);
        var result = new List<RegistryRegistrationJournal.Change>();

        void String(RegistryView view, string path, string name, string value) =>
            result.Add(new(view, path, name, 1, Encoding.Unicode.GetBytes(value + "\0")));

        void Add(RegistryView view)
        {
            var progIdPath = $@"{Classes}\{progId}";
            var clsidPath = $@"{Classes}\CLSID\{clsid}";
            String(view, progIdPath, "", "OmniRig X");
            String(view, progIdPath + @"\CLSID", "", clsid);
            String(view, clsidPath, "", "OmniRig X");
            String(view, clsidPath + @"\LocalServer32", "", serverCommand);
            String(view, clsidPath + @"\ProgID", "", progId);
            String(view, clsidPath + @"\VersionIndependentProgID", "", progId);
            String(view, clsidPath + @"\TypeLib", "", libid);
            String(view, clsidPath + @"\Version", "", "1.0");

            var platform = view == RegistryView.Registry32 ? "win32" : "win64";
            String(view, $@"{Classes}\TypeLib\{libid}\1.0\0\{platform}", "", tlb);
            String(view, $@"{Classes}\TypeLib\{libid}\1.0", "", "OmniRig");

            foreach (var (iid, name) in GetInterfaces(interfaceIds))
            {
                var interfacePath = $@"{Classes}\Interface\{iid}";
                String(view, interfacePath, "", name);
                String(view, interfacePath, "ProxyStubClsid32", StandardAutomationProxy);
                String(view, interfacePath, "TypeLib", libid);
                String(view, interfacePath + @"\TypeLib", "Version", "1.0");
            }
        }

        foreach (var view in Views) Add(view);
        return result;
    }

    private static IReadOnlyList<(string Id, string Name)> GetInterfaces(IReadOnlyList<Guid>? interfaceIds)
    {
        if (interfaceIds is null) return Interfaces;
        if (interfaceIds.Count != Interfaces.Length)
            throw new ArgumentException("The number of isolated interface identifiers is invalid.", nameof(interfaceIds));
        return Interfaces.Select((item, index) => ($"{{{interfaceIds[index]:D}}}", item.Name)).ToArray();
    }

    private static readonly (string Id, string Name)[] Interfaces =
    {
        ("{3DEE2CC8-1EA3-46E7-B8B4-3E7321F2446A}", "IPortBits"),
        ("{D30A7E51-5862-45B7-BFFA-6415917DA0CF}", "IRigX"),
        ("{501A2858-3331-467A-837A-989FDEDACC7D}", "IOmniRigX"),
        ("{2219175F-E561-47E7-AD17-73C4D8891AA1}", "IOmniRigXEvents")
    };

    private static bool HasString(RegistryKey root, string path, string? name, string expected)
    {
        using var key = root.OpenSubKey(path);
        return key?.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames) is string value
            && string.Equals(value, expected, StringComparison.OrdinalIgnoreCase);
    }

    private static bool TryParseLocalServerPath(string command, out string path, out string arguments)
    {
        path = "";
        arguments = "";
        var value = command.Trim();
        if (value.Length < 3 || value[0] != '"') return false;
        var end = value.IndexOf('"', 1);
        if (end < 2) return false;
        arguments = value[(end + 1)..].Trim();
        try { path = Path.GetFullPath(value[1..end]); }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
        return true;
    }

    [SupportedOSPlatform("windows")]
    private static void ThrowIfRegisteredServerIsRunning(Guid classId, string snapshotPath, int currentProcessId)
    {
        var candidates = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var classPath = $@"{Classes}\CLSID\{{{classId:D}}}\LocalServer32";
        foreach (var hive in new[] { RegistryHive.CurrentUser, RegistryHive.LocalMachine })
        foreach (var view in Views)
        {
            using var root = RegistryKey.OpenBaseKey(hive, view);
            using var key = root.OpenSubKey(classPath);
            if (key?.GetValue(null, null, RegistryValueOptions.DoNotExpandEnvironmentNames) is string command
                && TryParseLocalServerPath(command, out var path, out _))
                candidates.Add(path);
        }
        if (File.Exists(snapshotPath))
            foreach (var path in RegistryRegistrationJournal.ReadPreviousLocalServerPaths(snapshotPath, classId))
                candidates.Add(path);

        foreach (var candidate in candidates)
        {
            var name = Path.GetFileNameWithoutExtension(candidate);
            foreach (var process in Process.GetProcessesByName(name))
            {
                using (process)
                {
                    if (process.Id == currentProcessId) continue;
                    string processPath;
                    try { processPath = process.MainModule?.FileName ?? ""; }
                    catch (Exception exception) when (exception is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
                    {
                        throw new InvalidOperationException($"Cannot verify whether registered server '{candidate}' is still running.", exception);
                    }
                    if (string.Equals(Path.GetFullPath(processPath), candidate, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidOperationException($"Registered COM server '{candidate}' is still running. Close it and its clients first.");
                }
            }
        }
    }

    private static RegistrationLock AcquireRegistrationLock() => new(RegistrationMutexName);

    private sealed class RegistrationLock : IDisposable
    {
        private readonly System.Threading.Mutex _mutex;

        internal RegistrationLock(string name)
        {
            _mutex = new System.Threading.Mutex(false, name);
            try { _mutex.WaitOne(); }
            catch (System.Threading.AbandonedMutexException) { }
        }

        public void Dispose()
        {
            _mutex.ReleaseMutex();
            _mutex.Dispose();
        }
    }
}
