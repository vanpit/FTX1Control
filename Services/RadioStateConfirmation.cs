using System;
using System.Globalization;
using FTX1Control.Models;

namespace FTX1Control.Services;

internal sealed class RadioStateConfirmation(RadioTuningState state)
{
    internal void ProcessFrame(object connection, string message)
    {
        if (CatSerialConnection.TryParseAutoTransmitState(message, out var isTransmitting))
            state.ConfirmTransmitState(connection, isTransmitting);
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
    }
}
