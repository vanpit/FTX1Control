using System;
using System.Threading;
using FTX1Control.Models;

namespace FTX1Control.Services;

internal sealed class RadioSession
{
    private readonly RadioTuningState _state;
    private readonly CatSerialConnection _cat;

    internal RadioSession(RadioTuningState state, CatSerialConnection cat, SemaphoreSlim gate,
        Action<TimeoutException, CancellationTokenSource> handleTimeout)
    {
        _state = state;
        _cat = cat;
        Scheduler = new CatOperationScheduler(gate, cat.Diagnostics, handleTimeout);
        Commands = new RadioCommandService(Scheduler);
        Confirmations = new RadioStateConfirmation(state, cat);
    }

    internal CatOperationScheduler Scheduler { get; }
    internal RadioCommandService Commands { get; }
    internal RadioStateConfirmation Confirmations { get; }

    internal CancellationTokenSource Begin()
    {
        var connection = Commands.BeginConnection();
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
        StopConfirmations();
        Commands.CancelConnection();
    }

    internal void End() => Commands.EndConnection();

    internal IOmniRigRadioBridge CreateOmniRigBridge() =>
        new OmniRigRadioBridge(Commands, _cat, new OmniRigRadioState(_state, _cat).GetSnapshot);
}
