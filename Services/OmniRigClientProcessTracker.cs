using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.Versioning;

namespace FTX1Control.Services;

internal sealed record OmniRigClientProcessIdentity(
    int ProcessId, DateTime CreationTimeUtc, string ProcessName, string ExecutablePath);

internal sealed record OmniRigClientProcessSnapshot(
    OmniRigClientProcessIdentity Identity, Guid[] Sessions, bool Rig1, bool Rig2, DateTime LastActivityUtc);

internal sealed class OmniRigClientProcessTracker : IDisposable
{
    private sealed record Entry(Process Process, OmniRigClientProcessIdentity Identity)
    {
        internal Dictionary<Guid, byte> Sessions { get; } = new();
        internal DateTime LastActivityUtc { get; set; }
    }

    private readonly object _sync = new();
    private readonly Dictionary<int, Entry> _processes = new();
    private readonly Action<OmniRigClientProcessIdentity> _onExit;
    private bool _disposed;

    internal OmniRigClientProcessTracker(Action<OmniRigClientProcessIdentity> onExit) =>
        _onExit = onExit ?? throw new ArgumentNullException(nameof(onExit));

    [SupportedOSPlatform("windows")]
    internal OmniRigClientProcessIdentity? IdentifyCurrentCall()
    {
        var callStartedUtc = DateTime.UtcNow;
        var call = OmniRigRpcCallProbe.Query("client-identity");
        if (!IsUsableCall(call))
        {
            Trace.TraceWarning($"OmniRig COM caller is unknown: RPC status={call.Status}, locality={call.Locality}, call status={call.CallStatus}.");
            return null;
        }
        var identity = Identify((int)call.Pid!.Value, callStartedUtc);
        var after = OmniRigRpcCallProbe.Query("client-identity-check");
        if (identity is null || !MatchesCall(call, after, identity))
        {
            Trace.TraceWarning("OmniRig COM caller identity became ambiguous while opening the process.");
            return null;
        }
        lock (_sync)
        {
            if (!_processes.TryGetValue(identity.ProcessId, out var entry)
                || entry.Identity != identity || entry.Process.HasExited)
                return null;
        }
        return identity;
    }

    internal static bool MatchesCall(OmniRigRpcCallProbe.Observation before,
        OmniRigRpcCallProbe.Observation after, OmniRigClientProcessIdentity identity) =>
        IsUsableCall(before) && IsUsableCall(after)
        && before.Pid == after.Pid && before.Pid == identity.ProcessId;

    private static bool IsUsableCall(OmniRigRpcCallProbe.Observation call) =>
        call.Status == 0 && call.Locality == 1 && call.ProtocolSequence == 3
        && call.Pid is > 0 and <= int.MaxValue && call.CallStatus is 0 or 1;

    internal OmniRigClientProcessIdentity? Identify(int processId, DateTime callStartedUtc)
    {
        if (processId <= 0 || callStartedUtc.Kind != DateTimeKind.Utc)
            throw new ArgumentException("The process ID and UTC call timestamp must be valid.");

        Entry? exited = null;
        OmniRigClientProcessIdentity? result;
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_processes.TryGetValue(processId, out var cached))
            {
                if (!cached.Process.HasExited)
                    return cached.Identity.CreationTimeUtc <= callStartedUtc ? cached.Identity : null;
                RemoveLocked(processId, cached);
                exited = cached;
            }

            result = IdentifyLocked(processId, callStartedUtc);
        }
        if (exited is not null) NotifyExit(exited.Identity);
        return result;
    }

    internal void Observe(OmniRigClientProcessIdentity identity, Guid session, int? rig)
    {
        if (rig is not (null or 1 or 2)) throw new ArgumentOutOfRangeException(nameof(rig));
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!_processes.TryGetValue(identity.ProcessId, out var entry) || entry.Identity != identity)
                return;
            entry.Sessions.TryGetValue(session, out var rigs);
            entry.Sessions[session] = (byte)(rigs | (rig == 1 ? 1 : rig == 2 ? 2 : 0));
            entry.LastActivityUtc = DateTime.UtcNow;
        }
    }

    internal bool IsAlive(OmniRigClientProcessIdentity identity)
    {
        lock (_sync)
            return !_disposed && _processes.TryGetValue(identity.ProcessId, out var entry)
                && entry.Identity == identity && !entry.Process.HasExited;
    }

    internal bool ForgetSession(Guid session)
    {
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var lastSessionRemoved = false;
            foreach (var entry in _processes.Values)
                if (entry.Sessions.Remove(session) && entry.Sessions.Count == 0)
                    lastSessionRemoved = true;
            return lastSessionRemoved;
        }
    }

    internal OmniRigClientProcessSnapshot[] Snapshot()
    {
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return _processes.Values.Where(entry => entry.Sessions.Count != 0)
                .Select(entry => new OmniRigClientProcessSnapshot(entry.Identity, entry.Sessions.Keys.ToArray(),
                    entry.Sessions.Values.Any(rigs => (rigs & 1) != 0),
                    entry.Sessions.Values.Any(rigs => (rigs & 2) != 0), entry.LastActivityUtc)).ToArray();
        }
    }

    private OmniRigClientProcessIdentity? IdentifyLocked(int processId, DateTime callStartedUtc)
    {
        Process? process = null;
        try
        {
            process = Process.GetProcessById(processId);
            _ = process.Handle;
            var created = process.StartTime.ToUniversalTime();
            if (created > callStartedUtc || process.HasExited)
                return null;
            var executable = process.MainModule?.FileName;
            if (string.IsNullOrWhiteSpace(executable) || !Path.IsPathFullyQualified(executable))
                return null;
            var identity = new OmniRigClientProcessIdentity(processId, created,
                process.ProcessName, Path.GetFullPath(executable));
            var entry = new Entry(process, identity);
            process.Exited += (_, _) => ProcessExited(entry);
            process.EnableRaisingEvents = true;
            if (process.HasExited)
                return null;
            _processes.Add(processId, entry);
            process = null;
            return identity;
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException
            or Win32Exception or NotSupportedException or IOException or UnauthorizedAccessException)
        {
            Trace.TraceWarning($"OmniRig COM caller PID {processId} could not be identified: {exception.Message}");
            return null;
        }
        finally { process?.Dispose(); }
    }

    private void ProcessExited(Entry entry)
    {
        lock (_sync)
        {
            if (!_processes.TryGetValue(entry.Identity.ProcessId, out var current)
                || !ReferenceEquals(entry, current))
                return;
            RemoveLocked(entry.Identity.ProcessId, entry);
        }
        NotifyExit(entry.Identity);
    }

    private void NotifyExit(OmniRigClientProcessIdentity identity)
    {
        try { _onExit(identity); }
        catch (Exception exception) { Trace.TraceError($"OmniRig client process cleanup failed: {exception}"); }
    }

    private void RemoveLocked(int processId, Entry entry)
    {
        _processes.Remove(processId);
        entry.Process.Dispose();
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed) return;
            _disposed = true;
            foreach (var entry in _processes.Values) entry.Process.Dispose();
            _processes.Clear();
        }
    }
}
