using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace FTX1Control.Services;

[SupportedOSPlatform("windows")]
internal static class RegistryRegistrationJournal
{
    internal sealed record Change(RegistryView View, string KeyPath, string ValueName, uint Type, byte[] Data);
    private sealed record KeySnapshot(RegistryView View, string Path, bool Existed);
    private sealed record ValueSnapshot(Change Change, bool Existed, uint Type, byte[] Data);
    private sealed record Snapshot(int Version, Guid Id, string Scope, string MarkerBase, KeySnapshot[] Keys, ValueSnapshot[] Values);
    private const int Missing = 2;
    private const int Access = 0x3001F;

    internal static void Apply(string journalPath, string scope, string markerBase, IReadOnlyList<Change> changes,
        Action? afterSnapshot = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(journalPath);
        Validate(scope, changes);
        ValidateMarkerBase(markerBase);
        var capturedChanges = changes.Select(change => change with { Data = change.Data.ToArray() }).ToArray();
        using var transaction = Begin();
        using var root32 = RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, RegistryView.Registry32);
        using var root64 = RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, RegistryView.Registry64);
        foreach (var view in capturedChanges.Select(change => change.View).Distinct())
        {
            using var scopeKey = Open(Root(view, root32, root64), scope, view, transaction);
            if (scopeKey is null) throw new InvalidOperationException("The registry journal scope does not exist.");
        }
        using (var markerRoot = Open(root64, markerBase, RegistryView.Registry64, transaction))
            if (markerRoot is null) throw new InvalidOperationException("The registry journal marker base does not exist.");
        var keys = new Dictionary<string, KeySnapshot>(StringComparer.OrdinalIgnoreCase);
        var values = new List<ValueSnapshot>();
        foreach (var change in capturedChanges)
        {
            var root = Root(change.View, root32, root64);
            foreach (var path in Parents(scope, change.KeyPath))
            {
                var identity = $"{change.View}:{path}";
                if (!keys.ContainsKey(identity))
                {
                    using var key = Open(root, path, change.View, transaction);
                    keys.Add(identity, new KeySnapshot(change.View, path, key is not null));
                }
            }
            using var target = Open(root, change.KeyPath, change.View, transaction);
            var prior = target is null ? null : Read(target, change.ValueName);
            values.Add(new ValueSnapshot(change, prior is not null, prior?.Type ?? 0, prior?.Data ?? Array.Empty<byte>()));
        }

        var snapshot = new Snapshot(1, Guid.NewGuid(), scope, markerBase, keys.Values.ToArray(), values.ToArray());
        var data = JsonSerializer.SerializeToUtf8Bytes(snapshot);
        foreach (var item in snapshot.Keys.Where(key => !key.Existed))
        {
            using var key = Create(Root(item.View, root32, root64), item.Path, item.View, transaction);
            WriteOwnedKeyMarker(key, snapshot.Id, data);
            if (KeyExistsCommitted(Root(item.View, root32, root64), item.Path, item.View))
                throw new InvalidOperationException($"Registry key appeared externally: {item.Path}.");
        }
        foreach (var item in values)
        {
            var change = item.Change;
            using var key = Create(Root(change.View, root32, root64), change.KeyPath, change.View, transaction);
            Check(RegSetValueExW(key, change.ValueName, 0, change.Type, change.Data, change.Data.Length));
        }
        foreach (var item in values)
        {
            var change = item.Change;
            var current = ReadCommitted(Root(change.View, root32, root64), change.KeyPath, change.ValueName, change.View);
            if (!Equals(current, item.Existed, item.Type, item.Data))
                throw new InvalidOperationException($"Registry value changed externally: {change.KeyPath} [{change.ValueName}].");
        }
        var markerPath = MarkerPath(snapshot);
        using (var existingMarker = Open(root64, markerPath, RegistryView.Registry64, transaction))
            if (existingMarker is not null) throw new InvalidOperationException("The registry journal marker already exists.");
        using (var marker = Create(root64, markerPath, RegistryView.Registry64, transaction))
            WriteMarker(marker, "Applied", data);
        if (KeyExistsCommitted(root64, markerPath, RegistryView.Registry64))
            throw new InvalidOperationException("The registry journal marker changed externally.");
        using (var stream = new FileStream(journalPath, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                   4096, FileOptions.WriteThrough))
        {
            stream.Write(data);
            stream.Flush(flushToDisk: true);
        }
        afterSnapshot?.Invoke();
        Commit(transaction);
    }

    internal static void Restore(string journalPath, string expectedScope, string expectedMarkerBase,
        Action? afterCommit = null, Action? beforeCommit = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(journalPath);
        var journal = File.ReadAllBytes(journalPath);
        var snapshot = JsonSerializer.Deserialize<Snapshot>(journal)
            ?? throw new InvalidDataException("The registry journal is empty.");
        if (snapshot.Version != 1 || snapshot.Id == Guid.Empty
            || !string.Equals(snapshot.Scope, expectedScope, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(snapshot.MarkerBase, expectedMarkerBase, StringComparison.OrdinalIgnoreCase)
            || snapshot.Values is null || snapshot.Keys is null
            || snapshot.Values.Any(item => item is null || item.Change is null || item.Data is null)
            || snapshot.Keys.Any(item => item is null || item.Path is null))
            throw new InvalidDataException("The registry journal has an unexpected version or scope.");
        Validate(expectedScope, snapshot.Values.Select(item => item.Change).ToArray());
        ValidateMarkerBase(expectedMarkerBase);
        var expectedKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in snapshot.Values)
        foreach (var path in Parents(expectedScope, item.Change.KeyPath))
            expectedKeys.Add($"{item.Change.View}:{path}");
        if (snapshot.Keys.Length != expectedKeys.Count
            || snapshot.Keys.Any(key => !expectedKeys.Remove($"{key.View}:{key.Path}")))
            throw new InvalidDataException("The registry journal has inconsistent key snapshots.");
        using var transaction = Begin();
        using var root32 = RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, RegistryView.Registry32);
        using var root64 = RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, RegistryView.Registry64);
        var markerPath = MarkerPath(snapshot);
        using var marker = Open(root64, markerPath, RegistryView.Registry64, transaction);
        var markerState = marker is null ? null : Read(marker, "State");
        if (marker is not null && markerState is null)
            throw new InvalidOperationException("The registry journal marker changed externally.");
        if (Equals(markerState, true, 1, MarkerData("Restored", journal))) return;
        if (markerState is not null && !Equals(markerState, true, 1, MarkerData("Applied", journal)))
            throw new InvalidOperationException("The registry journal marker changed externally.");
        var observed = new List<RawValue?>();
        foreach (var item in snapshot.Values)
        {
            var change = item.Change;
            using var key = Open(Root(change.View, root32, root64), change.KeyPath, change.View, transaction);
            var current = key is null ? null : Read(key, change.ValueName);
            if (!Equals(current, item.Existed, item.Type, item.Data)
                && !Equals(current, true, change.Type, change.Data))
                throw new InvalidOperationException($"Registry value changed externally: {change.KeyPath} [{change.ValueName}].");
            if (markerState is null && !Equals(current, item.Existed, item.Type, item.Data))
                throw new InvalidOperationException("The registry journal has no committed ownership marker.");
            observed.Add(current);
        }
        using var writableMarker = marker ?? Create(root64, markerPath, RegistryView.Registry64, transaction);
        WriteMarker(writableMarker, "Restored", journal);
        var committedMarker = ReadCommitted(root64, markerPath, "State", RegistryView.Registry64);
        if (!Equals(committedMarker, markerState is not null, markerState?.Type ?? 0, markerState?.Data ?? Array.Empty<byte>()))
            throw new InvalidOperationException("The registry journal marker changed externally.");
        if (markerState is null)
        {
            beforeCommit?.Invoke();
            Commit(transaction);
            afterCommit?.Invoke();
            return;
        }
        foreach (var item in snapshot.Keys.Where(key => !key.Existed))
        {
            using var key = Open(Root(item.View, root32, root64), item.Path, item.View, transaction);
            if (key is null) continue;
            if (!Equals(Read(key, OwnedKeyMarkerName(snapshot.Id)), true, 1, MarkerData("Owned", journal)))
                throw new InvalidOperationException($"Registry key ownership changed externally: {item.Path}.");
        }
        foreach (var item in snapshot.Values)
        {
            var change = item.Change;
            var root = Root(change.View, root32, root64);
            using var key = Open(root, change.KeyPath, change.View, transaction);
            var current = key is null ? null : Read(key, change.ValueName);
            if (Equals(current, item.Existed, item.Type, item.Data)) continue;
            if (key is null) throw new InvalidOperationException("The registered key disappeared during recovery.");
            if (item.Existed) Check(RegSetValueExW(key, change.ValueName, 0, item.Type, item.Data, item.Data.Length));
            else Check(RegDeleteValueW(key, change.ValueName));
        }
        for (var index = 0; index < snapshot.Values.Length; index++)
        {
            var change = snapshot.Values[index].Change;
            var current = ReadCommitted(Root(change.View, root32, root64), change.KeyPath, change.ValueName, change.View);
            var original = observed[index];
            if (!Equals(current, original is not null, original?.Type ?? 0, original?.Data ?? Array.Empty<byte>()))
                throw new InvalidOperationException($"Registry value changed externally: {change.KeyPath} [{change.ValueName}].");
        }
        foreach (var item in snapshot.Keys.Where(key => !key.Existed).OrderByDescending(key => key.Path.Length))
        {
            var root = Root(item.View, root32, root64);
            using var key = Open(root, item.Path, item.View, transaction);
            if (key is null) continue;
            Check(RegDeleteValueW(key, OwnedKeyMarkerName(snapshot.Id)));
            if (!Equals(ReadCommitted(root, item.Path, OwnedKeyMarkerName(snapshot.Id), item.View),
                    true, 1, MarkerData("Owned", journal)))
                throw new InvalidOperationException($"Registry key ownership changed externally: {item.Path}.");
            Check(RegQueryInfoKeyW(key, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, out var subkeys,
                IntPtr.Zero, IntPtr.Zero, out var values, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero));
            if (subkeys != 0 || values != 0) continue;
            key.Dispose();
            Check(RegDeleteKeyTransactedW(root.Handle, item.Path, ViewFlag(item.View), 0, transaction, IntPtr.Zero));
        }
        beforeCommit?.Invoke();
        Commit(transaction);
        afterCommit?.Invoke();
    }

    internal static IReadOnlyList<string> ReadPreviousLocalServerPaths(string journalPath, Guid classId)
    {
        var snapshot = JsonSerializer.Deserialize<Snapshot>(File.ReadAllBytes(journalPath))
            ?? throw new InvalidDataException("The registry journal is empty.");
        if (snapshot.Version != 1 || snapshot.Id == Guid.Empty
            || !string.Equals(snapshot.Scope, @"Software\Classes", StringComparison.OrdinalIgnoreCase)
            || snapshot.Values is null)
            throw new InvalidDataException("The registry journal has an unexpected version or scope.");
        var keyPath = $@"Software\Classes\CLSID\{{{classId:D}}}\LocalServer32";
        return snapshot.Values
            .Where(item => item.Change.KeyPath.Equals(keyPath, StringComparison.OrdinalIgnoreCase)
                && item.Change.ValueName.Length == 0 && item.Existed && item.Type == 1)
            .Select(item => Encoding.Unicode.GetString(item.Data).TrimEnd('\0'))
            .ToArray();
    }

    private static void ValidateMarkerBase(string markerBase)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(markerBase);
        if (markerBase.StartsWith('\\') || markerBase.EndsWith('\\') || markerBase.Contains("\\\\", StringComparison.Ordinal))
            throw new ArgumentException("The registry journal marker base is invalid.");
    }

    private static string MarkerPath(Snapshot snapshot) =>
        $@"{snapshot.MarkerBase}\FTX1ControlJournal-{snapshot.Id:N}";
    private static string OwnedKeyMarkerName(Guid id) => $"FTX1ControlJournal-{id:N}";
    private static byte[] MarkerData(string state, byte[] journal) =>
        System.Text.Encoding.Unicode.GetBytes(state + ":" + Convert.ToHexString(SHA256.HashData(journal)) + "\0");
    private static void WriteMarker(SafeRegistryHandle key, string state, byte[] journal)
    {
        var data = MarkerData(state, journal);
        Check(RegSetValueExW(key, "State", 0, 1, data, data.Length));
    }
    private static void WriteOwnedKeyMarker(SafeRegistryHandle key, Guid id, byte[] journal)
    {
        var data = MarkerData("Owned", journal);
        Check(RegSetValueExW(key, OwnedKeyMarkerName(id), 0, 1, data, data.Length));
    }

    private static void Validate(string scope, IReadOnlyList<Change> changes)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(scope);
        ArgumentNullException.ThrowIfNull(changes);
        if (scope.StartsWith('\\') || scope.EndsWith('\\') || scope.Contains("\\\\", StringComparison.Ordinal)
            || changes.Count == 0)
            throw new ArgumentException("The registry scope or change list is invalid.");
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var change in changes)
        {
            if (change is null || change.View is not (RegistryView.Registry32 or RegistryView.Registry64)
                || change.KeyPath is null || !change.KeyPath.StartsWith(scope + "\\", StringComparison.OrdinalIgnoreCase)
                || change.KeyPath.EndsWith('\\') || change.KeyPath.Contains("\\\\", StringComparison.Ordinal)
                || change.ValueName is null || change.ValueName.Contains('\\') || change.Data is null
                || !seen.Add($"{change.View}:{change.KeyPath}\0{change.ValueName}"))
                throw new ArgumentException("The registry change is invalid, duplicated, or outside its scope.");
        }
    }

    private static IEnumerable<string> Parents(string scope, string path)
    {
        var position = scope.Length;
        while (position < path.Length)
        {
            var next = path.IndexOf('\\', position + 1);
            if (next < 0) { yield return path; yield break; }
            yield return path[..next];
            position = next;
        }
    }

    private sealed record RawValue(uint Type, byte[] Data);
    private static bool Equals(RawValue? value, bool exists, uint type, byte[] data) =>
        exists ? value is not null && value.Type == type && value.Data.SequenceEqual(data) : value is null;

    private static RawValue? Read(SafeRegistryHandle key, string name)
    {
        var length = 0;
        var status = RegQueryValueExW(key, name, IntPtr.Zero, out var type, null, ref length);
        if (status == Missing) return null;
        Check(status);
        var data = new byte[length];
        Check(RegQueryValueExW(key, name, IntPtr.Zero, out type, data, ref length));
        if (length != data.Length) Array.Resize(ref data, length);
        return new RawValue(type, data);
    }

    private static RegistryKey Root(RegistryView view, RegistryKey root32, RegistryKey root64) =>
        view == RegistryView.Registry32 ? root32 : root64;
    private static int ViewFlag(RegistryView view) => view == RegistryView.Registry32 ? 0x200 : 0x100;

    private static SafeRegistryHandle? Open(RegistryKey root, string path, RegistryView view, SafeFileHandle transaction)
    {
        var status = RegOpenKeyTransactedW(root.Handle, path, 0, Access | ViewFlag(view), out var key, transaction, IntPtr.Zero);
        if (status == Missing) { key?.Dispose(); return null; }
        Check(status);
        return key;
    }

    private static RawValue? ReadCommitted(RegistryKey root, string path, string name, RegistryView view)
    {
        var status = RegOpenKeyExW(root.Handle, path, 0, 1 | ViewFlag(view), out var key);
        if (status == Missing) { key?.Dispose(); return null; }
        Check(status);
        using (key) return Read(key, name);
    }

    private static bool KeyExistsCommitted(RegistryKey root, string path, RegistryView view)
    {
        var status = RegOpenKeyExW(root.Handle, path, 0, 1 | ViewFlag(view), out var key);
        if (status == Missing) { key?.Dispose(); return false; }
        Check(status);
        key.Dispose();
        return true;
    }

    private static SafeRegistryHandle Create(RegistryKey root, string path, RegistryView view, SafeFileHandle transaction)
    {
        Check(RegCreateKeyTransactedW(root.Handle, path, 0, null, 0, Access | ViewFlag(view), IntPtr.Zero,
            out var key, out _, transaction, IntPtr.Zero));
        return key;
    }

    private static SafeFileHandle Begin()
    {
        var transaction = CreateTransaction(IntPtr.Zero, IntPtr.Zero, 0, 0, 0, 0, "FTX1Control registration");
        if (!transaction.IsInvalid) return transaction;
        var error = Marshal.GetLastWin32Error();
        transaction.Dispose();
        throw new Win32Exception(error);
    }

    private static void Commit(SafeFileHandle transaction)
    {
        if (!CommitTransaction(transaction)) throw new Win32Exception(Marshal.GetLastWin32Error());
    }
    private static void Check(int status) { if (status != 0) throw new Win32Exception(status); }

    [DllImport("KtmW32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateTransaction(IntPtr attributes, IntPtr id, uint options, uint isolation,
        uint flags, uint timeout, string description);
    [DllImport("KtmW32.dll", SetLastError = true)]
    private static extern bool CommitTransaction(SafeFileHandle transaction);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int RegOpenKeyExW(SafeRegistryHandle root, string path, int options, int access,
        out SafeRegistryHandle key);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int RegOpenKeyTransactedW(SafeRegistryHandle root, string path, int options, int access,
        out SafeRegistryHandle key, SafeFileHandle transaction, IntPtr extended);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int RegCreateKeyTransactedW(SafeRegistryHandle root, string path, int reserved, string? type,
        uint options, int access, IntPtr security, out SafeRegistryHandle key, out uint disposition,
        SafeFileHandle transaction, IntPtr extended);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int RegDeleteKeyTransactedW(SafeRegistryHandle root, string path, int view, int reserved,
        SafeFileHandle transaction, IntPtr extended);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int RegQueryValueExW(SafeRegistryHandle key, string name, IntPtr reserved, out uint type,
        [Out] byte[]? data, ref int length);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int RegSetValueExW(SafeRegistryHandle key, string name, int reserved, uint type,
        byte[] data, int length);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int RegDeleteValueW(SafeRegistryHandle key, string name);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int RegQueryInfoKeyW(SafeRegistryHandle key, IntPtr className, IntPtr classLength,
        IntPtr reserved, out uint subkeys, IntPtr maxSubkey, IntPtr maxClass, out uint values, IntPtr maxValueName,
        IntPtr maxValue, IntPtr security, IntPtr lastWrite);
}
