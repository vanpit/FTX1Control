using System;
using System.Threading;
using FTX1Control.Models;

namespace FTX1Control.Services;

internal sealed class RadioSession
{
    private readonly RadioTuningState _state;
    private readonly CatSerialConnection _cat;
    private readonly OmniRigStateEvents _events;

    internal RadioSession(RadioTuningState state, CatSerialConnection cat, SemaphoreSlim gate,
        Action<TimeoutException, CancellationTokenSource> handleTimeout,
        OmniRigCommandArbiter? arbiter = null, Func<bool>? serverEnabled = null)
    {
        _state = state;
        _cat = cat;
        _events = new OmniRigStateEvents(state, cat);
        Scheduler = new CatOperationScheduler(gate, cat.Diagnostics, handleTimeout);
        Commands = new RadioCommandService(Scheduler, arbiter, serverEnabled, cat.Diagnostics);
        Confirmations = new RadioStateConfirmation(state, cat, _events);
    }

    internal CatOperationScheduler Scheduler { get; }
    internal RadioCommandService Commands { get; }
    internal RadioStateConfirmation Confirmations { get; }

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

    internal IOmniRigRadioBridge CreateOmniRigBridge() =>
        new OmniRigRadioBridge(Commands, _cat, new OmniRigRadioState(_state, _cat).GetSnapshot,
            (connection, revision) => _state.SnapshotForConnection(connection) is
                { ConfirmedIsTransmitting: false } snapshot && snapshot.TransmitRevision == revision);

    internal OmniRigComServer CreateOmniRigServer(OmniRigCommandArbiter arbiter,
        OmniRigRigProfile rig1Profile, OmniRigRigProfile rig2Profile)
    {
        var server = new OmniRigComServer(arbiter, CreateOmniRigBridge(), rig1Profile, rig2Profile);
        _events.Subscribe(server, rig1Profile, rig2Profile);
        return server;
    }
}
