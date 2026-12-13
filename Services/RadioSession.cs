using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
using FTX1Control.Models;

namespace FTX1Control.Services;

internal sealed class RadioSession
{
    private readonly RadioTuningState _state;
    private readonly CatSerialConnection _cat;
    private readonly OmniRigStateEvents _events;
    private readonly RadioCommandArbiter? _arbiter;
    private readonly OmniRigCatPttController _ptt;
    private readonly OmniRigClientRegistry? _clientRegistry;
    private readonly object _clientSync = new();
    private readonly Dictionary<Guid, (WeakReference<OmniRigClientSession> Session, RadioCommandArbiter Arbiter)> _clients = new();

    internal RadioSession(RadioTuningState state, CatSerialConnection cat, SemaphoreSlim gate,
        Action<TimeoutException, CancellationTokenSource> handleTimeout,
        RadioCommandArbiter? arbiter = null, Func<bool>? serverEnabled = null,
        Func<int>? getPttWatchdogSeconds = null, OmniRigClientProfiles? clientProfiles = null)
    {
        _state = state;
        _cat = cat;
        _arbiter = arbiter;
        _arbiter?.SetReservationDiagnostic((action, source, reason) =>
            cat.Diagnostics.Record($"arbitration.{action}", source: source, reason: reason));
        _events = new OmniRigStateEvents(state, cat);
        Scheduler = new CatOperationScheduler(gate, cat.Diagnostics, handleTimeout);
        Commands = new RadioCommandService(Scheduler, arbiter, serverEnabled, cat.Diagnostics);
        cat.FrequencyWriteStarting += Commands.NoteFrequencyWrite;
        cat.FrequencyWriteFailed += Commands.NoteFrequencyWriteFailed;
        cat.FrequenciesInvalidated += Commands.InvalidateFrequencies;
        Confirmations = new RadioStateConfirmation(state, cat, _events, Commands);
        _ptt = new OmniRigCatPttController(Commands, cat,
            new OmniRigRadioState(state, cat).GetSnapshot, getPttWatchdogSeconds ?? (() => 120));
        if (clientProfiles is not null)
        {
            _clientRegistry = new OmniRigClientRegistry(clientProfiles, id =>
            {
                _arbiter?.ReleaseClientReservations(id);
                _ptt.ReleaseClientOwnedBy(id);
                cat.Diagnostics.Record("omnirig.client.released", source: $"caller={id:N}",
                    reason: "Client process, session, or profile lifetime ended.");
            });
            _clientRegistry.ActiveClientsChanged += OnOmniRigActiveClientsChanged;
        }
    }

    internal CatOperationScheduler Scheduler { get; }
    internal RadioCommandService Commands { get; }
    internal RadioStateConfirmation Confirmations { get; }
    internal bool IsCatPttActive => _ptt.IsActive;
    internal event Action? OmniRigActiveClientsChanged;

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

    private IOmniRigRadioBridge CreateOmniRigBridgeForSession(OmniRigClientSession? session,
        RadioCommandClient? caller = null) =>
        new OmniRigRadioBridge(Commands, _cat, new OmniRigRadioState(_state, _cat).GetSnapshot,
            (connection, revision) => _state.SnapshotForConnection(connection) is
                { ConfirmedIsTransmitting: false } snapshot && snapshot.TransmitRevision == revision, session, _ptt, caller);

    internal OmniRigComServer CreateOmniRigServer(RadioCommandArbiter arbiter,
        OmniRigRigProfile rig1Profile, OmniRigRigProfile rig2Profile)
    {
        var client = new OmniRigClientSession(id =>
        {
            _ptt.OnClientSessionReleased(id);
            _clientRegistry?.ForgetSession(id);
        });
        var bridge = CreateOmniRigBridgeForSession(client);
        IOmniRigRadioBridge BridgeForCall(OmniRigClientPermission permission, int rig)
        {
            var call = _clientRegistry!.Capture(client.Id, rig);
            if (!Commands.ArbitrationActive) return bridge;
            var source = call.Identity is null ? "Unknown client" :
                $"OmniRig:{call.Identity.ProcessName} pid={call.Identity.ProcessId} started={call.Identity.CreationTimeUtc:O}";
            if (!call.Allows(permission))
            {
                _cat.Diagnostics.Record("omnirig.client.denied", source: source,
                    frame: $"Rig{rig}; permission={permission}", reason: "Client profile does not permit this operation.");
                throw new COMException("The OmniRig client profile does not permit this operation.", unchecked((int)0x80070005));
            }
            _cat.Diagnostics.Record("omnirig.client.accepted", source: source,
                frame: $"Rig{rig}; protocol={call.Client.Protocol}; permission={permission}; client={call.Client.Id:N}; priority={call.Client.Priority}");
            return CreateOmniRigBridgeForSession(client, call.Client);
        }
        void ObserveCall(int? rig) => _clientRegistry!.Capture(client.Id, rig);
        int FilterWritable(int rig, int mask)
        {
            if (!Commands.ArbitrationActive) return mask;
            var profile = _clientRegistry!.Capture(client.Id, rig).Profile;
            if (!profile.CanTuneFrequency)
                mask &= ~(int)(OmniRigRigParam.Freq | OmniRigRigParam.FreqA | OmniRigRigParam.FreqB);
            if (!profile.CanChangeMode)
                mask &= ~(int)(OmniRigRigParam.CwUpper | OmniRigRigParam.CwLower | OmniRigRigParam.SsbUpper
                    | OmniRigRigParam.SsbLower | OmniRigRigParam.DigitalUpper | OmniRigRigParam.DigitalLower
                    | OmniRigRigParam.Am | OmniRigRigParam.Fm);
            if (!profile.CanChangeRouting)
                mask &= ~(int)(OmniRigRigParam.VfoA | OmniRigRigParam.VfoB | OmniRigRigParam.SplitOn | OmniRigRigParam.SplitOff);
            if (!profile.CanControlPtt) mask &= ~(int)OmniRigRigParam.Tx;
            return mask;
        }
        var server = new OmniRigComServer(arbiter, bridge,
            rig1Profile, rig2Profile, client,
            () => ReferenceEquals(_arbiter, arbiter) && Commands.ArbitrationActive,
            _cat.Diagnostics, _clientRegistry is null ? null : BridgeForCall,
            _clientRegistry is null ? null : ObserveCall,
            _clientRegistry is null ? null : FilterWritable);
        _cat.Diagnostics.Record("omnirig.com.activation",
            source: OmniRigClientSession.Describe("COM", client),
            frame: $"Rig1={rig1Profile};Rig2={rig2Profile};ClientArbitration={arbiter.ArbitrationEnabled}",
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
        _cat.FrequencyWriteStarting -= Commands.NoteFrequencyWrite;
        _cat.FrequencyWriteFailed -= Commands.NoteFrequencyWriteFailed;
        _cat.FrequenciesInvalidated -= Commands.InvalidateFrequencies;
        if (_clientRegistry is not null)
            _clientRegistry.ActiveClientsChanged -= OnOmniRigActiveClientsChanged;
        _clientRegistry?.Dispose();
        _ptt.Dispose();
        Cancel();
        End();
    }

    internal OmniRigActiveClient[] GetOmniRigClients() => _clientRegistry?.Snapshot() ?? Array.Empty<OmniRigActiveClient>();
    internal int GetOmniRigActiveApplicationCount() => _clientRegistry?.GetActiveApplicationCount() ?? 0;
    internal OmniRigUnknownClient[] GetOmniRigUnknownClients() => _clientRegistry?.UnknownSnapshot() ?? Array.Empty<OmniRigUnknownClient>();

    private void OnOmniRigActiveClientsChanged() => OmniRigActiveClientsChanged?.Invoke();

    internal (Guid Owner, string Protocol, string Client, string Resource, bool Running)[] GetOmniRigReservations() =>
        _arbiter?.GetClientReservations() ?? Array.Empty<(Guid, string, string, string, bool)>();

    internal void UpdateOmniRigClientProfiles(OmniRigClientProfiles profiles)
    {
        if (_clientRegistry is null)
            throw new InvalidOperationException("OmniRig client profiles are unavailable.");
        _clientRegistry.UpdateProfiles(profiles);
        Commands.InvalidateFrequencyReservations();
    }

    internal Guid[] GetOmniRigSessions()
    {
        lock (_clientSync)
        {
            PruneClients();
            return new List<Guid>(_clients.Keys).ToArray();
        }
    }

    internal Guid[] GetBlockingOmniRigSessions(bool recordDiagnostic = true)
    {
        lock (_clientSync)
        {
            PruneClients();
            var blocking = new List<Guid>();
            foreach (var id in _clients.Keys)
                if (_clientRegistry is null || !_clientRegistry.IsAbandonedSession(id))
                    blocking.Add(id);
            if (recordDiagnostic)
                _cat.Diagnostics.Record("omnirig.com.shutdown_check",
                    frame: $"ManagedSessions={_clients.Count};BlockingSessions={blocking.Count}",
                    reason: "Managed sessions remain tracked independently of process exit and COM reference rundown.");
            return blocking.ToArray();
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
            if (session.Priority == priority) return true;
            session.Priority = priority;
            Commands.InvalidateFrequencyReservations();
            return true;
        }
    }

    private void PruneClients()
    {
        foreach (var item in new List<KeyValuePair<Guid, (WeakReference<OmniRigClientSession> Session,
                     RadioCommandArbiter Arbiter)>>(_clients))
            if (!item.Value.Session.TryGetTarget(out _)) _clients.Remove(item.Key);
    }
}
