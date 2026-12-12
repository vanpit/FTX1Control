using System;

namespace FTX1Control.Models;

internal readonly record struct RadioTuningSnapshot(
    int? MainFrequencyHz,
    int? SubFrequencyHz,
    char? MainModeCode,
    char? SubModeCode,
    bool IsSplit,
    int? TransmitVfo,
    bool IsTransmitting,
    bool IsConnected,
    int? ConfirmedMainFrequencyHz,
    int? ConfirmedSubFrequencyHz,
    char? ConfirmedMainModeCode,
    char? ConfirmedSubModeCode,
    bool? ConfirmedSplit,
    bool? ConfirmedIsTransmitting)
{
    internal int? ReceiveVfo => GetReceiveVfo(TransmitVfo, IsConnected && IsSplit);
    internal int? ConfirmedReceiveVfo => ConfirmedSplit is bool split
        ? GetReceiveVfo(TransmitVfo, split)
        : null;

    private static int? GetReceiveVfo(int? transmitVfo, bool split) =>
        transmitVfo is 0 or 1 ? split ? 1 - transmitVfo.Value : transmitVfo : null;
}

internal sealed class RadioTuningState
{
    private readonly object _sync = new();
    private RadioTuningSnapshot _snapshot;
    private object? _transmitConfirmationConnection;

    internal RadioTuningSnapshot Snapshot
    {
        get { lock (_sync) return _snapshot; }
    }

    internal int? MainFrequencyHz
    {
        get { lock (_sync) return _snapshot.MainFrequencyHz; }
        set { lock (_sync) _snapshot = _snapshot with { MainFrequencyHz = value, ConfirmedMainFrequencyHz = value }; }
    }

    internal int? SubFrequencyHz
    {
        get { lock (_sync) return _snapshot.SubFrequencyHz; }
        set { lock (_sync) _snapshot = _snapshot with { SubFrequencyHz = value, ConfirmedSubFrequencyHz = value }; }
    }

    internal char? MainModeCode
    {
        get { lock (_sync) return _snapshot.MainModeCode; }
        set { lock (_sync) _snapshot = _snapshot with { MainModeCode = value, ConfirmedMainModeCode = value }; }
    }

    internal char? SubModeCode
    {
        get { lock (_sync) return _snapshot.SubModeCode; }
        set { lock (_sync) _snapshot = _snapshot with { SubModeCode = value, ConfirmedSubModeCode = value }; }
    }

    internal void SetUnconfirmedFrequency(int vfo, int frequencyHz)
    {
        if (vfo is not (0 or 1)) throw new ArgumentOutOfRangeException(nameof(vfo));
        lock (_sync)
            _snapshot = vfo == 0
                ? _snapshot with { MainFrequencyHz = frequencyHz }
                : _snapshot with { SubFrequencyHz = frequencyHz };
    }

    internal void SetUnconfirmedMode(int vfo, char modeCode)
    {
        if (vfo is not (0 or 1)) throw new ArgumentOutOfRangeException(nameof(vfo));
        lock (_sync)
            _snapshot = vfo == 0
                ? _snapshot with { MainModeCode = modeCode }
                : _snapshot with { SubModeCode = modeCode };
    }

    internal bool IsSplit
    {
        get { lock (_sync) return _snapshot.IsSplit; }
        set { lock (_sync) _snapshot = _snapshot with { IsSplit = value }; }
    }

    internal void ConfirmSplit(bool split)
    {
        lock (_sync) _snapshot = _snapshot with { ConfirmedSplit = split };
    }

    internal void ClearConfirmations()
    {
        lock (_sync)
        {
            _transmitConfirmationConnection = null;
            _snapshot = _snapshot with
            {
                ConfirmedMainFrequencyHz = null,
                ConfirmedSubFrequencyHz = null,
                ConfirmedMainModeCode = null,
                ConfirmedSubModeCode = null,
                ConfirmedSplit = null,
                ConfirmedIsTransmitting = null
            };
        }
    }

    internal void BeginTransmitConfirmations(object connection, bool isTransmitting)
    {
        ArgumentNullException.ThrowIfNull(connection);
        lock (_sync)
        {
            _transmitConfirmationConnection = connection;
            _snapshot = _snapshot with { ConfirmedIsTransmitting = isTransmitting };
        }
    }

    internal void ConfirmTransmitState(object connection, bool isTransmitting)
    {
        ArgumentNullException.ThrowIfNull(connection);
        lock (_sync)
        {
            if (ReferenceEquals(_transmitConfirmationConnection, connection))
                _snapshot = _snapshot with { ConfirmedIsTransmitting = isTransmitting };
        }
    }

    internal void EndTransmitConfirmations(object connection)
    {
        ArgumentNullException.ThrowIfNull(connection);
        lock (_sync)
        {
            if (ReferenceEquals(_transmitConfirmationConnection, connection))
            {
                _transmitConfirmationConnection = null;
                _snapshot = _snapshot with { ConfirmedIsTransmitting = null };
            }
        }
    }

    internal int? TransmitVfo
    {
        get { lock (_sync) return _snapshot.TransmitVfo; }
        set { lock (_sync) _snapshot = _snapshot with { TransmitVfo = value }; }
    }

    internal bool IsTransmitting
    {
        get { lock (_sync) return _snapshot.IsTransmitting; }
        set { lock (_sync) _snapshot = _snapshot with { IsTransmitting = value }; }
    }

    internal bool IsConnected
    {
        get { lock (_sync) return _snapshot.IsConnected; }
        set { lock (_sync) _snapshot = _snapshot with { IsConnected = value }; }
    }
}
