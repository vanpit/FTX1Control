using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using FTX1Control.Models;

namespace FTX1Control.Services;

[Flags]
internal enum OmniRigClientPermission { None = 0, Frequency = 1, Mode = 2, Routing = 4, Ptt = 8 }

internal sealed record OmniRigClientCall(OmniRigClientProcessIdentity? Identity,
    OmniRigClientProfile Profile, RadioCommandClient Client)
{
    internal bool Allows(OmniRigClientPermission permission) =>
        (permission & ~(OmniRigClientPermission.Frequency | OmniRigClientPermission.Mode
            | OmniRigClientPermission.Routing | OmniRigClientPermission.Ptt)) == 0
        && (!permission.HasFlag(OmniRigClientPermission.Frequency) || Profile.CanTuneFrequency)
        && (!permission.HasFlag(OmniRigClientPermission.Mode) || Profile.CanChangeMode)
        && (!permission.HasFlag(OmniRigClientPermission.Routing) || Profile.CanChangeRouting)
        && (!permission.HasFlag(OmniRigClientPermission.Ptt) || Profile.CanControlPtt);
}

internal sealed record OmniRigActiveClient(OmniRigClientProcessSnapshot Process,
    Guid CallerId, OmniRigClientProfile Profile);
internal sealed record OmniRigUnknownClient(Guid Session, Guid CallerId, bool Rig1, bool Rig2, DateTime LastActivityUtc);

internal sealed class OmniRigClientRegistry : IDisposable
{
    private sealed record Entry(Guid Id, CancellationTokenSource Lifetime);
    private readonly object _sync = new();
    private readonly Dictionary<OmniRigClientProcessIdentity, Entry> _entries = new();
    private readonly Dictionary<Guid, HashSet<OmniRigClientProcessIdentity>> _sessionProcesses = new();
    private readonly Dictionary<Guid, (Guid CallerId, byte Rigs, DateTime LastActivityUtc)> _unknownSessions = new();
    private CancellationTokenSource _unknownLifetime = new();
    private readonly OmniRigClientProcessTracker _tracker;
    private readonly Action<Guid> _release;
    private OmniRigClientProfiles _profiles;
    private bool _disposed;
    private int _activeReleases;

    internal OmniRigClientRegistry(OmniRigClientProfiles profiles, Action<Guid> release)
    {
        _profiles = profiles ?? throw new ArgumentNullException(nameof(profiles));
        _release = release ?? throw new ArgumentNullException(nameof(release));
        _tracker = new OmniRigClientProcessTracker(ProcessExited);
    }

    internal OmniRigClientProcessTracker Tracker => _tracker;
    internal event Action? ActiveClientsChanged;

    internal OmniRigClientCall Capture(Guid session, int? rig)
    {
        var identity = OperatingSystem.IsWindows() ? _tracker.IdentifyCurrentCall() : null;
        return Capture(identity, session, rig);
    }

    internal OmniRigClientCall Capture(OmniRigClientProcessIdentity? identity, Guid session, int? rig)
    {
        OmniRigClientCall call;
        var clientAdded = false;
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (identity is null || !_tracker.IsAlive(identity))
            {
                _unknownSessions.TryGetValue(session, out var previous);
                var callerId = previous.CallerId == Guid.Empty ? Guid.NewGuid() : previous.CallerId;
                _unknownSessions[session] = (callerId, (byte)(previous.Rigs | (rig == 1 ? 1 : rig == 2 ? 2 : 0)), DateTime.UtcNow);
                return new(null, _profiles.Fallback,
                    new("OmniRig", callerId, "Unknown client", _profiles.Fallback.Priority, _unknownLifetime.Token));
            }
            _tracker.Observe(identity, session, rig);
            if (!_sessionProcesses.TryGetValue(session, out var processes))
                _sessionProcesses.Add(session, processes = new());
            processes.Add(identity);
            if (!_entries.TryGetValue(identity, out var entry))
            {
                entry = new(Guid.NewGuid(), new CancellationTokenSource());
                _entries.Add(identity, entry);
                clientAdded = true;
            }
            var profile = _profiles.Resolve(identity.ExecutablePath);
            call = new(identity, profile,
                new("OmniRig", entry.Id, identity.ProcessName, profile.Priority, entry.Lifetime.Token));
        }
        if (clientAdded)
            NotifyActiveClientsChanged();
        return call;
    }

    internal int GetActiveApplicationCount() => Snapshot().Length;

    internal void UpdateProfiles(OmniRigClientProfiles profiles)
    {
        ArgumentNullException.ThrowIfNull(profiles);
        Entry[] previous;
        CancellationTokenSource previousUnknown;
        Guid[] unknownSessions;
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            previous = new Entry[_entries.Count];
            _entries.Values.CopyTo(previous, 0);
            foreach (var entry in previous) Cancel(entry.Lifetime);
            Cancel(_unknownLifetime);
            foreach (var identity in new List<OmniRigClientProcessIdentity>(_entries.Keys))
                _entries[identity] = new(Guid.NewGuid(), new CancellationTokenSource());
            previousUnknown = _unknownLifetime;
            _unknownLifetime = new CancellationTokenSource();
            unknownSessions = new Guid[_unknownSessions.Count];
            var index = 0;
            foreach (var session in new List<Guid>(_unknownSessions.Keys))
            {
                var current = _unknownSessions[session];
                unknownSessions[index++] = current.CallerId;
                _unknownSessions[session] = (Guid.NewGuid(), current.Rigs, current.LastActivityUtc);
            }
            _profiles = profiles;
            _activeReleases++;
        }
        try
        {
            ReleaseAll(previous, previousUnknown, unknownSessions);
        }
        finally { FinishRelease(); }
    }

    internal void ForgetSession(Guid session)
    {
        Guid? unknownCaller = null;
        var applicationClientRemoved = false;
        lock (_sync)
        {
            if (!_disposed)
            {
                if (_unknownSessions.Remove(session, out var unknown))
                {
                    unknownCaller = unknown.CallerId;
                    _activeReleases++;
                }
                applicationClientRemoved = _tracker.ForgetSession(session);
                _sessionProcesses.Remove(session);
            }
        }
        if (unknownCaller is { } id)
            ThreadPool.QueueUserWorkItem(_ =>
            {
                try { _release(id); }
                catch (Exception exception) { Trace.TraceError($"Unknown OmniRig client cleanup failed: {exception}"); }
                finally { FinishRelease(); }
            });
        if (applicationClientRemoved)
            NotifyActiveClientsChanged();
    }

    internal OmniRigActiveClient[] Snapshot()
    {
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var active = new List<OmniRigActiveClient>();
            foreach (var process in _tracker.Snapshot())
                if (_entries.TryGetValue(process.Identity, out var entry))
                    active.Add(new(process, entry.Id, _profiles.Resolve(process.Identity.ExecutablePath)));
            return active.ToArray();
        }
    }

    internal OmniRigUnknownClient[] UnknownSnapshot()
    {
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var result = new List<OmniRigUnknownClient>();
            foreach (var item in _unknownSessions)
                result.Add(new(item.Key, item.Value.CallerId, (item.Value.Rigs & 1) != 0, (item.Value.Rigs & 2) != 0, item.Value.LastActivityUtc));
            return result.ToArray();
        }
    }

    internal bool IsAbandonedSession(Guid session)
    {
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return _sessionProcesses.TryGetValue(session, out var processes)
                && processes.Count == 0 && !_unknownSessions.ContainsKey(session);
        }
    }

    private void ProcessExited(OmniRigClientProcessIdentity identity)
    {
        Entry? entry;
        lock (_sync)
        {
            if (!_entries.Remove(identity, out entry)) return;
            Cancel(entry.Lifetime);
            _activeReleases++;
        }
        var released = false;
        try
        {
            Release(entry);
            released = true;
        }
        finally
        {
            if (released)
            {
                lock (_sync)
                {
                    foreach (var processes in _sessionProcesses.Values) processes.Remove(identity);
                }
            }
            FinishRelease();
            NotifyActiveClientsChanged();
        }
    }

    private void NotifyActiveClientsChanged()
    {
        try { ActiveClientsChanged?.Invoke(); }
        catch (Exception exception) { Trace.TraceError($"OmniRig active-client observer failed: {exception}"); }
    }

    private void Release(Entry entry)
    {
        Cancel(entry.Lifetime);
        try { _release(entry.Id); }
        finally { entry.Lifetime.Dispose(); }
    }

    private void CancelUnknown(CancellationTokenSource lifetime, Guid[] sessions)
    {
        Cancel(lifetime);
        List<Exception>? errors = null;
        try
        {
            foreach (var session in sessions)
            {
                try { _release(session); }
                catch (Exception exception) { (errors ??= new()).Add(exception); }
            }
        }
        finally { lifetime.Dispose(); }
        if (errors is not null) throw new AggregateException("Unknown client cleanup failed.", errors);
    }

    private void ReleaseAll(Entry[] entries, CancellationTokenSource unknownLifetime, Guid[] unknownSessions)
    {
        List<Exception>? errors = null;
        foreach (var entry in entries)
        {
            try { Release(entry); }
            catch (Exception exception) { (errors ??= new()).Add(exception); }
        }
        try { CancelUnknown(unknownLifetime, unknownSessions); }
        catch (Exception exception) { (errors ??= new()).Add(exception); }
        if (errors is not null) throw new AggregateException("OmniRig client cleanup failed.", errors);
    }

    private static void Cancel(CancellationTokenSource lifetime)
    {
        try { lifetime.Cancel(); }
        catch (AggregateException exception) { Trace.TraceError($"OmniRig client cancellation failed: {exception}"); }
    }

    private void FinishRelease()
    {
        lock (_sync)
        {
            _activeReleases--;
            Monitor.PulseAll(_sync);
        }
    }

    public void Dispose()
    {
        Entry[] entries;
        CancellationTokenSource unknownLifetime;
        Guid[] unknownSessions;
        lock (_sync)
        {
            if (_disposed) return;
            _disposed = true;
            entries = new Entry[_entries.Count];
            _entries.Values.CopyTo(entries, 0);
            foreach (var entry in entries) Cancel(entry.Lifetime);
            Cancel(_unknownLifetime);
            _entries.Clear();
            unknownLifetime = _unknownLifetime;
            unknownSessions = new Guid[_unknownSessions.Count];
            var index = 0;
            foreach (var session in _unknownSessions.Values)
                unknownSessions[index++] = session.CallerId;
            _unknownSessions.Clear();
            _sessionProcesses.Clear();
            while (_activeReleases != 0) Monitor.Wait(_sync);
        }
        _tracker.Dispose();
        ReleaseAll(entries, unknownLifetime, unknownSessions);
    }
}
