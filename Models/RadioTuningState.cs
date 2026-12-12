namespace FTX1Control.Models;

internal readonly record struct RadioTuningSnapshot(
    int? MainFrequencyHz,
    int? SubFrequencyHz,
    char? MainModeCode,
    char? SubModeCode,
    bool IsSplit,
    int? TransmitVfo,
    bool IsTransmitting,
    bool IsConnected);

internal sealed class RadioTuningState
{
    private readonly object _sync = new();
    private RadioTuningSnapshot _snapshot;

    internal RadioTuningSnapshot Snapshot
    {
        get { lock (_sync) return _snapshot; }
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

    internal bool IsSplit
    {
        get { lock (_sync) return _snapshot.IsSplit; }
        set { lock (_sync) _snapshot = _snapshot with { IsSplit = value }; }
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
