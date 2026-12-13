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
    bool? ConfirmedIsTransmitting,
    RadioTransmitOrigin? ConfirmedTransmitOrigin,
    int? ConfirmedTransmitVfo,
    long TransmitRevision,
    long RoutingRevision)
{
    internal int? ReceiveVfo => GetReceiveVfo(TransmitVfo, IsConnected && IsSplit);
    internal int? ConfirmedReceiveVfo => ConfirmedSplit is bool split
        ? GetReceiveVfo(ConfirmedTransmitVfo, split)
        : null;

    private static int? GetReceiveVfo(int? transmitVfo, bool split) =>
        transmitVfo is 0 or 1 ? split ? 1 - transmitVfo.Value : transmitVfo : null;
}

internal sealed class RadioTuningState
{
    private readonly object _sync = new();
    private RadioTuningSnapshot _snapshot;
    private object? _confirmationConnection;

    internal RadioTuningSnapshot Snapshot
    {
        get { lock (_sync) return _snapshot; }
    }

    internal RadioTuningSnapshot? SnapshotForConnection(object connection)
    {
        lock (_sync)
            return ReferenceEquals(_confirmationConnection, connection) ? _snapshot : null;
    }

    internal int? MainFrequencyHz
    {
        get { lock (_sync) return _snapshot.MainFrequencyHz; }
        set { lock (_sync) _snapshot = _snapshot with { MainFrequencyHz = value }; }
    }

    internal int? SubFrequencyHz
    {
        get { lock (_sync) return _snapshot.SubFrequencyHz; }
        set { lock (_sync) _snapshot = _snapshot with { SubFrequencyHz = value }; }
    }

    internal char? MainModeCode
    {
        get { lock (_sync) return _snapshot.MainModeCode; }
        set { lock (_sync) _snapshot = _snapshot with { MainModeCode = value }; }
    }

    internal char? SubModeCode
    {
        get { lock (_sync) return _snapshot.SubModeCode; }
        set { lock (_sync) _snapshot = _snapshot with { SubModeCode = value }; }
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

    internal void ConfirmTuningForConnection(object connection, int vfo, int? frequencyHz, char? modeCode)
    {
        ArgumentNullException.ThrowIfNull(connection);
        if (vfo is not (0 or 1)) throw new ArgumentOutOfRangeException(nameof(vfo));
        lock (_sync)
        {
            if (!ReferenceEquals(_confirmationConnection, connection)) return;
            if (vfo == 0)
                _snapshot = _snapshot with
                {
                    ConfirmedMainFrequencyHz = frequencyHz ?? _snapshot.ConfirmedMainFrequencyHz,
                    ConfirmedMainModeCode = modeCode ?? _snapshot.ConfirmedMainModeCode
                };
            else
                _snapshot = _snapshot with
                {
                    ConfirmedSubFrequencyHz = frequencyHz ?? _snapshot.ConfirmedSubFrequencyHz,
                    ConfirmedSubModeCode = modeCode ?? _snapshot.ConfirmedSubModeCode
                };
        }
    }

    internal bool IsSplit
    {
        get { lock (_sync) return _snapshot.IsSplit; }
        set { lock (_sync) _snapshot = _snapshot with { IsSplit = value }; }
    }

    internal void ConfirmSplitForConnection(object connection, bool split)
    {
        ArgumentNullException.ThrowIfNull(connection);
        lock (_sync)
        {
            if (ReferenceEquals(_confirmationConnection, connection) && _snapshot.ConfirmedSplit != split)
                _snapshot = _snapshot with
                {
                    ConfirmedSplit = split,
                    RoutingRevision = _snapshot.RoutingRevision + 1
                };
        }
    }

    internal void ClearConfirmations()
    {
        lock (_sync)
        {
            _confirmationConnection = null;
            _snapshot = _snapshot with
            {
                ConfirmedMainFrequencyHz = null,
                ConfirmedSubFrequencyHz = null,
                ConfirmedMainModeCode = null,
                ConfirmedSubModeCode = null,
                ConfirmedSplit = null,
                ConfirmedIsTransmitting = null,
                ConfirmedTransmitOrigin = null,
                ConfirmedTransmitVfo = null
            };
        }
    }

    internal void BeginRadioConfirmations(object connection, bool? isTransmitting, int? transmitVfo,
        int? mainFrequencyHz, int? subFrequencyHz, char? mainModeCode, char? subModeCode)
    {
        ArgumentNullException.ThrowIfNull(connection);
        if (transmitVfo is not (null or 0 or 1))
            throw new ArgumentOutOfRangeException(nameof(transmitVfo));
        lock (_sync)
        {
            _confirmationConnection = connection;
            _snapshot = _snapshot with
            {
                ConfirmedMainFrequencyHz = mainFrequencyHz,
                ConfirmedSubFrequencyHz = subFrequencyHz,
                ConfirmedMainModeCode = mainModeCode,
                ConfirmedSubModeCode = subModeCode,
                ConfirmedIsTransmitting = isTransmitting,
                ConfirmedTransmitOrigin = null,
                ConfirmedTransmitVfo = transmitVfo,
                ConfirmedSplit = null
            };
        }
    }

    internal void ConfirmTransmitState(object connection, bool isTransmitting,
        RadioTransmitOrigin origin = RadioTransmitOrigin.Unspecified)
    {
        ArgumentNullException.ThrowIfNull(connection);
        lock (_sync)
        {
            if (ReferenceEquals(_confirmationConnection, connection)
                && (_snapshot.ConfirmedIsTransmitting != isTransmitting
                    || _snapshot.ConfirmedTransmitOrigin != origin))
                _snapshot = _snapshot with
                {
                    ConfirmedIsTransmitting = isTransmitting,
                    ConfirmedTransmitOrigin = origin,
                    TransmitRevision = _snapshot.TransmitRevision + 1
                };
        }
    }

    internal void ConfirmTransmitVfo(object connection, int? transmitVfo)
    {
        ArgumentNullException.ThrowIfNull(connection);
        if (transmitVfo is not (null or 0 or 1))
            throw new ArgumentOutOfRangeException(nameof(transmitVfo));
        lock (_sync)
        {
            if (ReferenceEquals(_confirmationConnection, connection) && _snapshot.ConfirmedTransmitVfo != transmitVfo)
                _snapshot = _snapshot with
                {
                    ConfirmedTransmitVfo = transmitVfo,
                    RoutingRevision = _snapshot.RoutingRevision + 1
                };
        }
    }

    internal void EndRadioConfirmations(object connection)
    {
        ArgumentNullException.ThrowIfNull(connection);
        lock (_sync)
        {
            if (ReferenceEquals(_confirmationConnection, connection))
            {
                _confirmationConnection = null;
                _snapshot = _snapshot with
                {
                    ConfirmedMainFrequencyHz = null,
                    ConfirmedSubFrequencyHz = null,
                    ConfirmedMainModeCode = null,
                    ConfirmedSubModeCode = null,
                    ConfirmedIsTransmitting = null,
                    ConfirmedTransmitOrigin = null,
                    ConfirmedTransmitVfo = null,
                    ConfirmedSplit = null
                };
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
