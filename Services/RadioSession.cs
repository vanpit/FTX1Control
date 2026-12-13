using System;
using System.Collections.Generic;
using System.Threading;
using FTX1Control.Models;

namespace FTX1Control.Services;

internal sealed class RadioSession
{
    private readonly RadioTuningState _state;
    private readonly CatSerialConnection _cat;
    private readonly OmniRigStateEvents _events;
    private readonly OmniRigCommandArbiter? _arbiter;
    private readonly OmniRigCatPttController _ptt;
    private readonly object _clientSync = new();
    private readonly Dictionary<Guid, (WeakReference<OmniRigClientSession> Session, OmniRigCommandArbiter Arbiter)> _clients = new();

    internal RadioSession(RadioTuningState state, CatSerialConnection cat, SemaphoreSlim gate,
        Action<TimeoutException, CancellationTokenSource> handleTimeout,
        OmniRigCommandArbiter? arbiter = null, Func<bool>? serverEnabled = null,
        Func<int>? getPttWatchdogSeconds = null)
    {
        _state = state;
        _cat = cat;
        _arbiter = arbiter;
        _events = new OmniRigStateEvents(state, cat);
        Scheduler = new CatOperationScheduler(gate, cat.Diagnostics, handleTimeout);
        Commands = new RadioCommandService(Scheduler, arbiter, serverEnabled, cat.Diagnostics);
        Confirmations = new RadioStateConfirmation(state, cat, _events, Commands);
        _ptt = new OmniRigCatPttController(Commands, cat,
            new OmniRigRadioState(state, cat).GetSnapshot, getPttWatchdogSeconds ?? (() => 120));
    }

    internal CatOperationScheduler Scheduler { get; }
    internal RadioCommandService Commands { get; }
    internal RadioStateConfirmation Confirmations { get; }
    internal bool IsCatPttActive => _ptt.IsActive;

    internal void SetConnected(bool connected) => _events.SetConnected(connected, _cat.IsPortOpen);

    internal CancellationTokenSource Begin()
    {
        var connection = Commands.BeginConnection();
        Commands.InvalidateFrequencyReservations();
        var started = false;
        try
        {
            Confirmations.Begin(connection);
            started = true;
            return connection;
        }
        finally
        {
            if (!started)
            {
                Commands.CancelConnection();
                Commands.EndConnection();
            }
        }
    }

    internal void StopConfirmations()
    {
        if (Commands.Connection is { } connection)
            Confirmations.End(connection);
    }

    internal void Cancel()
    {
        Commands.InvalidateFrequencyReservations();
        StopConfirmations();
        Commands.CancelConnection();
    }

    internal void End()
    {
        Commands.InvalidateFrequencyReservations();
        Commands.EndConnection();
    }

    internal bool ReleaseCatPtt() => _ptt.ReleaseForShutdown();
    internal bool ReleaseCatPttForDisconnect() => _ptt.ReleaseForDisconnect();
    internal bool ReleaseCatPttSession(Guid owner) => _ptt.ReleaseOwnedBy(owner);

    internal IOmniRigRadioBridge CreateOmniRigBridge() => CreateOmniRigBridgeForSession(null);

    private IOmniRigRadioBridge CreateOmniRigBridgeForSession(OmniRigClientSession? session) =>
        new OmniRigRadioBridge(Commands, _cat, new OmniRigRadioState(_state, _cat).GetSnapshot,
            (connection, revision) => _state.SnapshotForConnection(connection) is
                { ConfirmedIsTransmitting: false } snapshot && snapshot.TransmitRevision == revision, session, _ptt);

    internal OmniRigComServer CreateOmniRigServer(OmniRigCommandArbiter arbiter,
        OmniRigRigProfile rig1Profile, OmniRigRigProfile rig2Profile)
    {
        var client = new OmniRigClientSession(_ptt.OnClientSessionReleased);
        var server = new OmniRigComServer(arbiter, CreateOmniRigBridgeForSession(client),
            rig1Profile, rig2Profile, client,
            () => ReferenceEquals(_arbiter, arbiter) && Commands.ArbitrationActive,
            _cat.Diagnostics);
        _cat.Diagnostics.Record("omnirig.com.activation",
            source: OmniRigClientSession.Describe("COM", client),
            frame: $"Rig1={rig1Profile};Rig2={rig2Profile};Mode={arbiter.Mode};Arbitration={arbiter.ArbitrationEnabled}",
            reason: "Parent instance created by the application's active RadioSession.");
        _events.Subscribe(server, rig1Profile, rig2Profile);
        lock (_clientSync)
        {
            PruneClients();
            _clients.Add(client.Id, (new WeakReference<OmniRigClientSession>(client), arbiter));
        }
        return server;
    }

    internal void Dispose()
    {
        _ptt.Dispose();
        Cancel();
        End();
    }

    internal Guid[] GetOmniRigSessions()
    {
        lock (_clientSync)
        {
            PruneClients();
            return new List<Guid>(_clients.Keys).ToArray();
        }
    }

    internal bool TrySetOmniRigSessionPriority(Guid id, int? priority)
    {
        lock (_clientSync)
        {
            PruneClients();
            if (!_clients.TryGetValue(id, out var item) || !ReferenceEquals(_arbiter, item.Arbiter)
                || !item.Session.TryGetTarget(out var session))
                return false;
            item.Arbiter.SetSessionPriority(session, priority);
            return true;
        }
    }

    private void PruneClients()
    {
        foreach (var item in new List<KeyValuePair<Guid, (WeakReference<OmniRigClientSession> Session,
                     OmniRigCommandArbiter Arbiter)>>(_clients))
            if (!item.Value.Session.TryGetTarget(out _)) _clients.Remove(item.Key);
    }
}
