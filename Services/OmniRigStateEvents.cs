using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using FTX1Control.Models;

namespace FTX1Control.Services;

internal sealed class OmniRigStateEvents(RadioTuningState state, CatSerialConnection cat)
{
    private readonly object _sync = new();
    private readonly List<Subscriber> _subscribers = new();
    private long _statusVersion;
    private bool _lastOnline = state.IsConnected && cat.IsPortOpen;
    private bool IsOnline => state.IsConnected && cat.IsPortOpen;

    private void RecordParameters(OmniRigComServer target, int rig, int parameters) =>
        cat.Diagnostics.Record("omnirig.event.queued", source: OmniRigClientSession.Describe($"Rig{rig}", target.Session),
            frame: $"ParamsChange={parameters}", reason: "Read properties from the current confirmed state.");

    internal void SetConnected(bool connected, bool portOpen)
    {
        lock (_sync)
        {
            state.IsConnected = connected;
            var online = connected && portOpen;
            if (_lastOnline == online) return;
            _lastOnline = online;
            var version = Interlocked.Increment(ref _statusVersion);
            for (var i = _subscribers.Count - 1; i >= 0; i--)
            {
                if (!_subscribers[i].EnqueueStatus(version, online))
                    _subscribers.RemoveAt(i);
            }
        }
    }

    internal void Subscribe(OmniRigComServer server, OmniRigRigProfile rig1, OmniRigRigProfile rig2)
    {
        lock (_sync)
        {
            _subscribers.RemoveAll(item => !item.IsAlive);
            _subscribers.Add(new Subscriber(this, state, server, rig1, rig2));
        }
    }

    internal void Publish(object connection, RadioTuningSnapshot before, RadioTuningSnapshot after)
    {
        lock (_sync)
        {
            if (state.SnapshotForConnection(connection) is null) return;
            for (var i = _subscribers.Count - 1; i >= 0; i--)
            {
                if (!_subscribers[i].Enqueue(connection, before, after))
                    _subscribers.RemoveAt(i);
            }
        }
    }

    private sealed class Subscriber(OmniRigStateEvents owner, RadioTuningState state, OmniRigComServer server,
        OmniRigRigProfile rig1, OmniRigRigProfile rig2)
    {
        private readonly object _sync = new();
        private readonly WeakReference<OmniRigComServer> _server = new(server);
        private object? _connection;
        private int _cookie;
        private int _rig1Changes;
        private int _rig2Changes;
        private bool _statusChange;
        private long _statusVersion;
        private bool _online;
        private bool _scheduled;

        internal bool IsAlive => _server.TryGetTarget(out _);

        internal bool Enqueue(object connection, RadioTuningSnapshot before, RadioTuningSnapshot after)
        {
            if (!_server.TryGetTarget(out var target)) return false;
            var cookie = target.EventCookie;
            if (cookie == 0) return true;
            var first = Changes(before, after, rig1);
            var second = Changes(before, after, rig2);
            if ((first | second) == 0) return true;
            lock (_sync)
            {
                PrepareCookie(cookie);
                if (!ReferenceEquals(_connection, connection))
                {
                    _connection = connection;
                    _rig1Changes = 0;
                    _rig2Changes = 0;
                }
                _rig1Changes |= first;
                _rig2Changes |= second;
                Schedule();
            }
            return true;
        }

        internal bool EnqueueStatus(long version, bool online)
        {
            if (!_server.TryGetTarget(out var target)) return false;
            var cookie = target.EventCookie;
            if (cookie == 0 || rig1 == OmniRigRigProfile.Disabled && rig2 == OmniRigRigProfile.Disabled)
                return true;
            lock (_sync)
            {
                PrepareCookie(cookie);
                _statusChange = true;
                _statusVersion = version;
                _online = online;
                Schedule();
            }
            return true;
        }

        private void PrepareCookie(int cookie)
        {
            if (_cookie == cookie) return;
            _cookie = cookie;
            _connection = null;
            _rig1Changes = 0;
            _rig2Changes = 0;
            _statusChange = false;
        }

        private void Schedule()
        {
            if (_scheduled) return;
            _scheduled = true;
            if (!ThreadPool.QueueUserWorkItem(static item => ((Subscriber)item!).Drain(), this))
            {
                _scheduled = false;
                Trace.TraceError("Unable to queue OmniRig state notifications.");
            }
        }

        private void Drain()
        {
            while (true)
            {
                object? connection;
                int cookie, first, second;
                bool status;
                bool online;
                long version;
                lock (_sync)
                {
                    if ((_rig1Changes | _rig2Changes) == 0 && !_statusChange)
                    {
                        _scheduled = false;
                        _connection = null;
                        return;
                    }
                    connection = _connection;
                    cookie = _cookie;
                    first = _rig1Changes;
                    second = _rig2Changes;
                    status = _statusChange;
                    version = _statusVersion;
                    online = _online;
                    _rig1Changes = 0;
                    _rig2Changes = 0;
                    _statusChange = false;
                }
                if (!_server.TryGetTarget(out var target))
                    continue;
                if (status && Volatile.Read(ref owner._statusVersion) == version
                    && owner.IsOnline == online)
                {
                    if (rig1 != OmniRigRigProfile.Disabled) target.NotifyStatusChangeForCookie(1, cookie);
                    if (rig2 != OmniRigRigProfile.Disabled && Volatile.Read(ref owner._statusVersion) == version
                        && owner.IsOnline == online)
                        target.NotifyStatusChangeForCookie(2, cookie);
                }
                if (connection is null || state.SnapshotForConnection(connection) is null)
                    continue;
                if (first != 0)
                {
                    owner.RecordParameters(target, 1, first);
                    target.NotifyParamsChangeForCookie(1, first, cookie);
                }
                if (second != 0 && state.SnapshotForConnection(connection) is not null)
                {
                    owner.RecordParameters(target, 2, second);
                    target.NotifyParamsChangeForCookie(2, second, cookie);
                }
            }
        }
    }

    private static int Changes(RadioTuningSnapshot before, RadioTuningSnapshot after, OmniRigRigProfile profile)
    {
        if (profile == OmniRigRigProfile.Disabled) return 0;
        var result = 0;
        if (profile != OmniRigRigProfile.SubReceiver && after.ConfirmedMainFrequencyHz is not null
            && before.ConfirmedMainFrequencyHz != after.ConfirmedMainFrequencyHz)
            result |= (int)OmniRigRigParam.FreqA;
        if (profile != OmniRigRigProfile.MainReceiver && after.ConfirmedSubFrequencyHz is not null
            && before.ConfirmedSubFrequencyHz != after.ConfirmedSubFrequencyHz)
            result |= (int)OmniRigRigParam.FreqB;
        if (Frequency(after, profile) is int frequency && Frequency(before, profile) != frequency)
            result |= (int)OmniRigRigParam.Freq;
        var mode = Mode(after, profile);
        if (mode != OmniRigRigParam.Unknown && Mode(before, profile) != mode)
            result |= (int)mode;
        if (profile == OmniRigRigProfile.FullTransceiver)
        {
            if (after.ConfirmedReceiveVfo is int vfo && before.ConfirmedReceiveVfo != vfo)
                result |= (int)(vfo == 0 ? OmniRigRigParam.VfoA : OmniRigRigParam.VfoB);
            if (after.ConfirmedSplit is bool split && before.ConfirmedSplit != split)
                result |= (int)(split ? OmniRigRigParam.SplitOn : OmniRigRigParam.SplitOff);
            if (after.ConfirmedIsTransmitting is bool tx && before.ConfirmedIsTransmitting != tx)
                result |= (int)(tx ? OmniRigRigParam.Tx : OmniRigRigParam.Rx);
        }
        else if (after.ConfirmedIsTransmitting == false && before.ConfirmedIsTransmitting != false)
            result |= (int)OmniRigRigParam.Rx;
        return result;
    }

    private static int? ReceiveVfo(RadioTuningSnapshot snapshot, OmniRigRigProfile profile) => profile switch
    {
        OmniRigRigProfile.MainReceiver => 0,
        OmniRigRigProfile.SubReceiver => 1,
        _ => snapshot.ConfirmedReceiveVfo
    };

    private static int? Frequency(RadioTuningSnapshot snapshot, OmniRigRigProfile profile) =>
        ReceiveVfo(snapshot, profile) switch
        {
            0 => snapshot.ConfirmedMainFrequencyHz,
            1 => snapshot.ConfirmedSubFrequencyHz,
            _ => null
        };

    private static OmniRigRigParam Mode(RadioTuningSnapshot snapshot, OmniRigRigProfile profile) =>
        OmniRigModeMap.FromCat(ReceiveVfo(snapshot, profile) switch
        {
            0 => snapshot.ConfirmedMainModeCode,
            1 => snapshot.ConfirmedSubModeCode,
            _ => null
        });
}
