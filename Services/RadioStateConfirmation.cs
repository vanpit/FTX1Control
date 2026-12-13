using System;
using System.Globalization;
using FTX1Control.Models;

namespace FTX1Control.Services;

internal sealed class RadioStateConfirmation(RadioTuningState state, CatSerialConnection cat,
    OmniRigStateEvents? events = null)
{
    private readonly object _sync = new();
    private object? _session;
    private Action<string>? _handler;

    internal void Begin(object connection)
    {
        ArgumentNullException.ThrowIfNull(connection);
        lock (_sync)
        {
            if (_session is not null)
                throw new InvalidOperationException("Radio state confirmation is already active.");
            state.BeginRadioConfirmations(connection, null, null, null, null, null, null);
            _session = connection;
            _handler = message => ProcessFrame(connection, message);
            cat.RadioStateFrameReceived += _handler;
        }
    }

    internal void End(object connection)
    {
        ArgumentNullException.ThrowIfNull(connection);
        lock (_sync)
        {
            if (ReferenceEquals(_session, connection))
            {
                cat.RadioStateFrameReceived -= _handler;
                _handler = null;
                _session = null;
            }
            state.EndRadioConfirmations(connection);
        }
    }

    internal void ProcessFrame(object connection, string message)
    {
        var before = state.SnapshotForConnection(connection);
        if (before is null) return;
        if (CatSerialConnection.TryParseAutoTransmitState(message, out var isTransmitting, out var origin))
            state.ConfirmTransmitState(connection, isTransmitting, origin);
        else if (CatSerialConnection.TryParseAutoTransmitVfo(message, out var transmitVfo))
            state.ConfirmTransmitVfo(connection, transmitVfo);
        else if (CatSerialConnection.TryParseSplitState(message, out var split))
            state.ConfirmSplitForConnection(connection, split);
        else if (RadioCatParser.TryParseVfoInformation(message, out var vfo, out var frequency, out var mode, out _))
            state.ConfirmTuningForConnection(connection, vfo, frequency, mode);
        else if (RadioCatParser.TryParseVfoMode(message, out vfo, out _))
            state.ConfirmTuningForConnection(connection, vfo, null, char.ToUpperInvariant(message[3]));
        else if (message.Length == 11
            && (message.StartsWith("FA", StringComparison.OrdinalIgnoreCase)
                || message.StartsWith("FB", StringComparison.OrdinalIgnoreCase))
            && int.TryParse(message.AsSpan(2, 9), NumberStyles.None, CultureInfo.InvariantCulture, out frequency))
            state.ConfirmTuningForConnection(connection, char.ToUpperInvariant(message[1]) == 'A' ? 0 : 1,
                frequency, null);
        var after = state.SnapshotForConnection(connection);
        if (after is { } current && before.Value != current)
            events?.Publish(connection, before.Value, current);
    }
}
