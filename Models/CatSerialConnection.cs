using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Globalization;
using System.Diagnostics;
using System.Threading;
using FTX1Control.Services;

namespace FTX1Control.Models;

public sealed class UnsupportedRadioException : Exception
{
    public UnsupportedRadioException(string identification)
        : base($"Nieprawidłowy identyfikator radia: {identification}; Oczekiwano ID0840.")
    {
    }
}

public sealed class CatSettingUnavailableException : Exception
{
    public CatSettingUnavailableException(string command)
        : base($"The radio did not respond to {command}; the setting is unavailable in the current context.") =>
        Command = command;

    public string Command { get; }
}

internal sealed class CatCommandRejectedException : IOException
{
    public CatCommandRejectedException(string command)
        : base($"Radio odrzuciło polecenie CAT {command}") =>
        Command = command;

    public string Command { get; }
}

public readonly record struct CatCommunicationSnapshot(
    DateTimeOffset LastValidMessageUtc,
    DateTimeOffset LastValidQueryResponseUtc,
    int ConsecutiveTimeoutCount,
    int PortErrorCount,
    int QueueLength)
{
    public long QueriesSent { get; init; }
    public long FramesReceived { get; init; }
    public long TotalTimeouts { get; init; }
    public long Resynchronizations { get; init; }
    public double AverageResponseMilliseconds { get; init; }
    public double MaximumResponseMilliseconds { get; init; }
}

public readonly record struct ReceiverFilterCatState(
    int WidthCode,
    int ShiftHz,
    bool NotchEnabled,
    int? NotchHz,
    bool ContourEnabled,
    int? ContourFrequencyHz,
    decimal? ContourLevelDb = null,
    int? ContourWidthCode = null);

public sealed class CatSerialConnection : IDisposable
{
    private readonly CatDiagnosticsService _diagnostics;
    private readonly bool _meterDiagnosticsEnabled =
        Environment.GetEnvironmentVariable("FTX1_CAT_METER_DIAGNOSTICS") == "1";
    private readonly Func<string, int, ICatSerialTransport> _createTransport;
    private ICatSerialTransport? _serialPort;
    private Action? _dataReceivedHandler;
    private Guid? _sessionId;

    private readonly object _lifecycleSync = new();
    private readonly object _sync = new();
    private readonly object _receiveSync = new();
    private readonly StringBuilder _receiveBuffer = new();
    private bool _autoInformationEnabled;
    private PendingQuery? _activeQuery;
    private int _consecutiveTimeoutCount;
    private int _portErrorCount;
    private DateTimeOffset _lastValidMessageUtc;
    private DateTimeOffset _lastValidQueryResponseUtc;
    private bool _resynchronizationRequired;
    private bool _resynchronizationAfterUnavailable;
    private (int Vfo, int FrequencyHz)? _frequencyConfirmation;
    private bool _frequencyConfirmed;
    private int _frequencyConfirmationOwner;
    private long _nextTransactionId;
    private long _queriesSent;
    private long _framesReceived;
    private long _totalTimeouts;
    private long _successfulResponses;
    private long _resynchronizations;
    private double _totalResponseMilliseconds;
    private double _maximumResponseMilliseconds;

    private sealed class PendingQuery
    {
        public required long TransactionId { get; init; }
        public required string Command { get; init; }
        public required string ExpectedPrefix { get; init; }
        public bool AllowRejected { get; init; }
        public bool ClassifyRejected { get; init; }
        public Func<string, bool>? DispatchResponse { get; init; }
        public string? Response { get; set; }
        public Exception? Error { get; set; }
        public Stopwatch Stopwatch { get; } = new();
        public DateTimeOffset SentUtc { get; set; }
    }

    public CatSerialConnection() : this(new CatDiagnosticsService())
    {
    }

    public CatSerialConnection(CatDiagnosticsService diagnostics)
        : this(diagnostics, static (name, rate) => new CatSerialTransport(name, rate))
    {
    }

    internal CatSerialConnection(CatDiagnosticsService diagnostics, Func<string, int, ICatSerialTransport> createTransport)
    {
        _diagnostics = diagnostics ?? throw new ArgumentNullException(nameof(diagnostics));
        _createTransport = createTransport ?? throw new ArgumentNullException(nameof(createTransport));
    }

    public CatDiagnosticsService Diagnostics => _diagnostics;

    public event Action<string>? AutoInformationReceived;
    internal event Action<string>? RadioStateFrameReceived;
    public event Action<string, CancellationToken>? TransmitMeterReceived;
    public event Action<Exception>? AutoInformationError;
    public event Action<string>? CatFrameLogged;
    internal event Action? Resynchronized;
    internal event Action<int, int>? FrequencyWriteStarting;
    internal event Action<int, int>? FrequencyWriteFailed;
    internal event Action? FrequenciesInvalidated;

    public CatCommunicationSnapshot GetCommunicationSnapshot()
    {
        lock (_sync)
        {
            return new(
                _lastValidMessageUtc,
                _lastValidQueryResponseUtc,
                Volatile.Read(ref _consecutiveTimeoutCount),
                Volatile.Read(ref _portErrorCount),
                _activeQuery is null ? 0 : 1)
            {
                QueriesSent = _queriesSent,
                FramesReceived = _framesReceived,
                TotalTimeouts = _totalTimeouts,
                Resynchronizations = _resynchronizations,
                AverageResponseMilliseconds = _successfulResponses == 0 ? 0 : _totalResponseMilliseconds / _successfulResponses,
                MaximumResponseMilliseconds = _maximumResponseMilliseconds
            };
        }
    }

    public bool IsPortOpen
    {
        get
        {
            lock (_sync)
            {
                return _serialPort?.IsOpen == true;
            }

        }
    }

    internal bool RunSynchronized(Func<bool> operation)
    {
        lock (_sync)
            return operation();
    }

    internal void EnsureReadyForCommand(string description)
    {
        lock (_sync)
            EnsureSynchronized(description);
    }

    public void Connect(string portName, int baudRate)
    {
        lock (_lifecycleSync)
            ConnectCore(portName, baudRate);
    }

    private void ConnectCore(string portName, int baudRate)
    {
        Disconnect("reconnect requested");
        _sessionId = Guid.NewGuid();
        _diagnostics.SetSession(_sessionId);
        _diagnostics.Record("connection.connecting", reason: $"port={portName}; baud={baudRate}");
        lock (_receiveSync)
        {
            _receiveBuffer.Clear();
        }
        lock (_sync)
        {
            _activeQuery = null;
            _consecutiveTimeoutCount = 0;
            _portErrorCount = 0;
            _lastValidMessageUtc = default;
            _lastValidQueryResponseUtc = default;
            _resynchronizationRequired = false;
            _resynchronizationAfterUnavailable = false;
            _nextTransactionId = 0;
            _queriesSent = 0;
            _framesReceived = 0;
            _totalTimeouts = 0;
            _successfulResponses = 0;
            _resynchronizations = 0;
            _totalResponseMilliseconds = 0;
            _maximumResponseMilliseconds = 0;
        }

        var serialPort = _createTransport(portName, baudRate);
        Action dataReceivedHandler = () => OnDataReceived(serialPort);

        try
        {
            serialPort.Open();
            lock (_sync)
            {
                _serialPort = serialPort;
                _dataReceivedHandler = dataReceivedHandler;
                serialPort.DataReceived += dataReceivedHandler;
            }
            _diagnostics.Record("connection.connected", reason: $"port={portName}; baud={baudRate}");
        }
        catch (Exception exception)
        {
            lock (_sync)
            {
                if (ReferenceEquals(_serialPort, serialPort))
                {
                    _serialPort = null;
                    _dataReceivedHandler = null;
                }
            }
            serialPort.DataReceived -= dataReceivedHandler;
            serialPort.Dispose();
            Interlocked.Increment(ref _portErrorCount);
            _diagnostics.Record("transport.error", reason: $"Unable to open CAT port {portName}: {exception.Message}", critical: true);
            _diagnostics.Record("connection.connect_failed", reason: exception.Message, critical: true);
            _sessionId = null;
            _diagnostics.SetSession(null);
            throw;
        }
    }

    public void SetContinuousLogFolder(string? folder) => _diagnostics.SetContinuousLogFolder(folder);

    public (int Main, int Sub) ReadMeters()
    {
        lock (_sync)
        {
            var response = Query("MS;");
            if (response.Length != 4 || !response.StartsWith("MS", StringComparison.OrdinalIgnoreCase)
                || !int.TryParse(response.AsSpan(2, 1), out var mainMeter)
                || !int.TryParse(response.AsSpan(3, 1), out var subMeter)
                || mainMeter is < 0 or > 6 || subMeter is < 0 or > 6)
            {
                throw new InvalidDataException($"Unexpected CAT meter response: {response};");
            }

            return (mainMeter, subMeter);
        }
    }

    public void VerifyRadioIdentification()
    {
        lock (_sync)
        {
            var response = Query("ID;");
            if (!string.Equals(response, "ID0840", StringComparison.Ordinal))
            {
                throw new UnsupportedRadioException(response);
            }
        }
    }

    internal bool HasInitializedVfoFrequencies()
    {
        lock (_sync)
        {
            var main = ReadFrequency("FA");
            var sub = ReadFrequency("FB");
            return main > 0 && sub > 0;
        }
    }

    public (int MainFrequencyHz, int SubFrequencyHz, bool IsTransmitting) ReadRadioState()
    {
        lock (_sync)
        {
            var isTransmitting = ReadTransmitStatus();
            var mainFrequency = ReadFrequency("FA");
            var subFrequency = ReadFrequency("FB");
            return (mainFrequency, subFrequency, isTransmitting);
        }
    }

    private bool ReadTransmitStatus(bool dispatchResponse = false)
    {
        var status = Query("RI0;", dispatchResponse: dispatchResponse ? IsValidTransmitStatus : null);
        if (!IsValidTransmitStatus(status))
            throw new InvalidDataException($"Unexpected CAT radio status response: {status};");

        return status[5] == '1';
    }

    private static bool IsValidTransmitStatus(string status)
    {
        if (status.Length != 10 || !status.StartsWith("RI0", StringComparison.OrdinalIgnoreCase)
            || !int.TryParse(status.AsSpan(3, 7), out _)
            || status[5] is not ('0' or '1' or '2'))
            return false;
        return true;
    }

    internal static bool TryParseAutoTransmitState(string message, out bool isTransmitting)
        => TryParseAutoTransmitState(message, out isTransmitting, out _);

    internal static bool TryParseAutoTransmitState(string message, out bool isTransmitting,
        out RadioTransmitOrigin origin)
    {
        if (message.Equals("TX", StringComparison.OrdinalIgnoreCase))
        {
            isTransmitting = true;
            origin = RadioTransmitOrigin.Unspecified;
            return true;
        }
        if (message.Equals("RX", StringComparison.OrdinalIgnoreCase))
        {
            isTransmitting = false;
            origin = RadioTransmitOrigin.Receive;
            return true;
        }
        if (message.Length == 3 && message.StartsWith("TX", StringComparison.OrdinalIgnoreCase)
            && message[2] is '0' or '1' or '2')
        {
            isTransmitting = message[2] != '0';
            origin = message[2] switch
            {
                '0' => RadioTransmitOrigin.Receive,
                '1' => RadioTransmitOrigin.CatPtt,
                _ => RadioTransmitOrigin.PhysicalPtt
            };
            return true;
        }
        if (IsValidTransmitStatus(message))
        {
            isTransmitting = message[5] == '1';
            origin = isTransmitting ? RadioTransmitOrigin.Unspecified : RadioTransmitOrigin.Receive;
            return true;
        }
        isTransmitting = false;
        origin = RadioTransmitOrigin.Unspecified;
        return false;
    }

    internal void SetCatPtt(bool enabled)
    {
        lock (_sync)
            WriteFrame(GetOpenPort(), enabled ? "TX1;" : "TX0;");
    }

    public int ReadTransmitVfo() => ReadTransmitVfo(false);

    private int ReadTransmitVfo(bool dispatchResponse)
    {
        lock (_sync)
        {
            var response = Query("FT;", dispatchResponse: dispatchResponse ? IsValidTransmitVfo : null);
            if (!IsValidTransmitVfo(response))
            {
                throw new InvalidDataException($"Unexpected CAT transmit VFO response: {response};");
            }

            return response[2] - '0';
        }
    }

    private static bool IsValidTransmitVfo(string response) =>
        response.Length == 3 && response.StartsWith("FT", StringComparison.OrdinalIgnoreCase)
        && response[2] is '0' or '1';

    internal static bool TryParseAutoTransmitVfo(string message, out int transmitVfo)
    {
        transmitVfo = IsValidTransmitVfo(message) ? message[2] - '0' : -1;
        return transmitVfo >= 0;
    }

    public (bool IsTransmitting, int Target, int Confirmed) ToggleTransmitVfo()
    {
        lock (_sync)
        {
            var current = ReadTransmitVfo(true);
            if (ReadTransmitStatus(true))
                return (true, current, current);

            var target = 1 - current;
            WriteFrame(GetOpenPort(), $"FT{target};");
            return (false, target, ReadTransmitVfo(true));
        }
    }

    public int SetTransmitVfo(int vfo)
    {
        if (vfo is not (0 or 1))
            throw new ArgumentOutOfRangeException(nameof(vfo), "VFO must be 0 (MAIN) or 1 (SUB).");

        lock (_sync)
        {
            var current = ReadTransmitVfo(true);
            if (current == vfo)
                return current;
            if (ReadTransmitStatus(true))
                throw new InvalidOperationException("Transmit VFO cannot be changed while transmitting.");

            WriteFrame(GetOpenPort(), $"FT{vfo};");
            return ReadTransmitVfo(true);
        }
    }

    public (char Main, char Sub) ReadVfoModes()
    {
        lock (_sync)
        {
            return (ReadVfoMode("MD0"), ReadVfoMode("MD1"));
        }
    }

    internal char ReadVfoMode(int vfo)
    {
        if (vfo is not (0 or 1))
            throw new ArgumentOutOfRangeException(nameof(vfo));

        lock (_sync)
            return ReadVfoMode($"MD{vfo}", dispatchResponse: true);
    }

    public (bool Main, bool Sub) ReadVfoMemoryModes()
    {
        lock (_sync)
        {
            return (ReadVfoMemoryMode("VM0"), ReadVfoMemoryMode("VM1"));
        }
    }

    public static bool TryParseVfoMemoryMode(string response, out int vfo, out bool isMemory)
    {
        vfo = -1;
        isMemory = false;
        if (response.Length != 5
            || !response.StartsWith("VM", StringComparison.OrdinalIgnoreCase)
            || response[2] is not ('0' or '1'))
        {
            return false;
        }

        if (response.AsSpan(3, 2).SequenceEqual("00"))
        {
            isMemory = false;
        }
        else if (response.AsSpan(3, 2).SequenceEqual("11"))
        {
            isMemory = true;
        }
        else
        {
            return false;
        }

        vfo = response[2] - '0';
        return true;
    }

    public (int Main, int Sub) ReadAudioGains()
    {
        lock (_sync)
        {
            return (ReadAudioGain("AG0"), ReadAudioGain("AG1"));
        }
    }

    public (int Watts, Dictionary<int, int> Limits, string? Warning) ReadRfPowerSettings() =>
        ReadRfPowerSettings(classifyRejected: false);

    internal (int Watts, Dictionary<int, int> Limits, string? Warning) ReadRfPowerSettings(bool classifyRejected)
    {
        lock (_sync)
        {
            var response = Query("PC;", classifyRejected: classifyRejected);
            if (!TryParseRfPower(response, out var watts))
            {
                throw new InvalidDataException($"Nieobsługiwana odpowiedź CAT mocy SPA-1: {response};");
            }

            var limits = new Dictionary<int, int>();
            var errors = new List<string>();
            for (var item = 5; item <= 11; item++)
            {
                var command = $"EX0307{item:D2}";
                try
                {
                    response = Query($"{command};", classifyRejected: classifyRejected);
                    if (!TryParseRfPowerLimit(response, out var responseItem, out var limit) || responseItem != item)
                    {
                        throw new InvalidDataException($"Nieoczekiwana odpowiedź: {response};");
                    }

                    limits.Add(item, limit);
                }
                catch (CatCommandRejectedException)
                {
                    throw;
                }
                catch (InvalidDataException exception)
                {
                    errors.Add($"{command}: {exception.Message}");
                }
            }

            return (watts, limits, errors.Count == 0 ? null : string.Join(" ", errors));
        }
    }

    public static bool TryParseRfPower(string response, out int watts)
    {
        watts = 0;
        return response.Length == 6
            && response.StartsWith("PC2", StringComparison.OrdinalIgnoreCase)
            && int.TryParse(response.AsSpan(3, 3), NumberStyles.None, CultureInfo.InvariantCulture, out watts)
            && watts is >= 5 and <= 100;
    }

    public static bool TryParseRfPowerLimit(string response, out int item, out int watts)
    {
        item = 0;
        watts = 0;
        return response.Length == 11
            && response.StartsWith("EX0307", StringComparison.OrdinalIgnoreCase)
            && int.TryParse(response.AsSpan(6, 2), NumberStyles.None, CultureInfo.InvariantCulture, out item)
            && item is >= 5 and <= 11
            && int.TryParse(response.AsSpan(8, 3), NumberStyles.None, CultureInfo.InvariantCulture, out watts)
            && watts >= 5 && watts <= (item switch { 5 or 6 => 100, 7 or 8 or 9 => 50, 10 => 25, _ => 13 });
    }

    public int ReadReceiverLevel(string command, int vfo)
    {
        if (command is not ("RG" or "SQ")) throw new ArgumentOutOfRangeException(nameof(command));
        if (vfo is not (0 or 1)) throw new ArgumentOutOfRangeException(nameof(vfo));
        lock (_sync)
        {
            var response = Query($"{command}{vfo};");
            if (!TryParseReceiverLevel(response, command, out var responseVfo, out var level) || responseVfo != vfo)
            {
                throw new InvalidDataException($"Nieoczekiwana odpowiedź CAT {command}{vfo}: {response};");
            }
            return level;
        }
    }

    public static bool TryParseReceiverLevel(string response, string command, out int vfo, out int level)
    {
        vfo = 0;
        level = 0;
        if (command is not ("RG" or "SQ")
            || response.Length != 6
            || !response.StartsWith(command, StringComparison.OrdinalIgnoreCase)
            || response[2] is not ('0' or '1')
            || !int.TryParse(response.AsSpan(3, 3), NumberStyles.None, CultureInfo.InvariantCulture, out level)
            || level is < 0 or > 255)
        {
            return false;
        }
        vfo = response[2] - '0';
        return true;
    }

    public void SetRfGain(int vfo, int level)
    {
        if (vfo is not (0 or 1)) throw new ArgumentOutOfRangeException(nameof(vfo));
        if (level is < 0 or > 255) throw new ArgumentOutOfRangeException(nameof(level));
        lock (_sync)
        {
            var serialPort = GetOpenPort();
            var command = $"RG{vfo}{level:D3};";
            WriteFrame(serialPort, command);
        }
    }

    public void SetSquelch(int vfo, int level)
    {
        if (vfo is not (0 or 1)) throw new ArgumentOutOfRangeException(nameof(vfo));
        if (level is < 0 or > 255) throw new ArgumentOutOfRangeException(nameof(level));
        lock (_sync)
        {
            var serialPort = GetOpenPort();
            var command = $"SQ{vfo}{level:D3};";
            WriteFrame(serialPort, command);
        }
    }

    public void SetRfPower(int watts)
    {
        if (watts is < 5 or > 100)
        {
            throw new ArgumentOutOfRangeException(nameof(watts));
        }

        lock (_sync)
        {
            var serialPort = GetOpenPort();
            var command = $"PC2{watts:D3};";
            WriteFrame(serialPort, command);
        }
    }

    public bool ReadSplitState()
    {
        lock (_sync)
        {
            var response = Query("ST;");
            if (!TryParseSplitState(response, out var isSplit))
            {
                throw new InvalidDataException($"Unexpected CAT SPLIT response: {response};");
            }

            return isSplit;
        }
    }

    public static bool TryParseTunerState(string response, out bool? enabled)
    {
        enabled = null;
        if (response.Length != 5 || !response.StartsWith("AC", StringComparison.OrdinalIgnoreCase)
            || response[2] is not ('0' or '1') || response[3] is not ('0' or '2'))
            return false;
        if (response[3] == '0')
        {
            if (response[4] is not ('0' or '1' or '3'))
                return false;
            enabled = response[4] switch { '0' => false, '1' => true, _ => null };
        }
        else if (response[4] is not ('0' or '1' or '2' or '3'))
            return false;
        return true;
    }

    public static bool TryParseTunerConfiguration(string response, out int item, out int value)
    {
        item = 0;
        value = 0;
        if (response.Length != 9 || !response.StartsWith("EX0307", StringComparison.OrdinalIgnoreCase)
            || response[6] != '0' || response[7] is not ('1' or '2' or '4')
            || response[8] is < '0' or > '3')
            return false;
        item = response[7] - '0';
        value = response[8] - '0';
        return item != 4 || value <= 1;
    }

    public void RequestInitialTunerState()
    {
        lock (_sync)
        {
            foreach (var item in new[] { 4, 1, 2 })
            {
                var response = Query($"EX0307{item:D2};",
                    dispatchResponse: message => TryParseTunerConfiguration(message, out var actual, out _) && actual == item);
                if (!TryParseTunerConfiguration(response, out var actual, out _) || actual != item)
                    throw new InvalidDataException($"Nieoczekiwana odpowiedź CAT ustawienia tunera: {response};");
            }
            RequestTunerState();
        }
    }

    public void RequestTunerState()
    {
        lock (_sync)
        {
            var response = Query("AC;", dispatchResponse: message => TryParseTunerState(message, out _));
            if (!TryParseTunerState(response, out _))
                throw new InvalidDataException($"Nieoczekiwana odpowiedź CAT tunera: {response};");
        }
    }

    public void RequestInitialSplitState()
    {
        lock (_sync)
        {
            var response = Query("ST;", dispatchResponse: message => TryParseSplitState(message, out _));
            if (!TryParseSplitState(response, out _))
            {
                throw new InvalidDataException($"Unexpected CAT SPLIT response: {response};");
            }
        }
    }

    public bool SetSplitState(bool isSplit)
    {
        lock (_sync)
        {
            var serialPort = GetOpenPort();
            var command = isSplit ? "ST1;" : "ST0;";
            WriteFrame(serialPort, command);
            return ReadSplitState();
        }
    }

    public void SwapMainSub()
    {
        lock (_sync)
        {
            var serialPort = GetOpenPort();
            EnsureSynchronized("SV;");
            FrequenciesInvalidated?.Invoke();
            WriteFrame(serialPort, "SV;");
        }
    }

    public static bool TryParseSplitState(string response, out bool isSplit)
    {
        isSplit = false;
        if (response.Length != 3
            || !response.StartsWith("ST", StringComparison.OrdinalIgnoreCase)
            || response[2] is not ('0' or '1'))
        {
            return false;
        }

        isSplit = response[2] == '1';
        return true;
    }

    public void RequestRfPower()
    {
        lock (_sync)
        {
            DispatchAutoInformation(Query("PC;"));
        }
    }

    public void RequestDLevel() => ReadDLevel();

    internal decimal ReadDLevel()
    {
        lock (_sync)
        {
            var response = Query("SS04;");
            if (!TryParseDLevel(response, out var level))
                throw new InvalidDataException($"Unexpected CAT D-LEVEL response: {response};");
            DispatchAutoInformation(response);
            return level;
        }
    }

    public void RequestProcessorLevel() => ReadProcessorLevel();

    internal int ReadProcessorLevel()
    {
        lock (_sync)
        {
            var response = Query("PL;", dispatchResponse: message => TryParseProcessorLevel(message, out _));
            if (!TryParseProcessorLevel(response, out var level))
                throw new InvalidDataException($"Nieoczekiwana odpowiedź CAT poziomu PROC: {response};");
            return level;
        }
    }

    public int ReadMicrophoneGain() => ReadMicrophoneGain(classifyRejected: false);

    internal int ReadMicrophoneGain(bool classifyRejected)
    {
        lock (_sync)
        {
            var response = Query("MG;", dispatchResponse: message => TryParseMicrophoneGain(message, out _),
                classifyRejected: classifyRejected);
            if (!TryParseMicrophoneGain(response, out var level))
                throw new InvalidDataException($"Nieoczekiwana odpowiedź CAT wzmocnienia mikrofonu: {response};");
            return level;
        }
    }

    public void RequestProcessorEnabled() => ReadProcessorEnabled();

    private bool ReadProcessorEnabled()
    {
        lock (_sync)
        {
            var response = Query("PR0;", dispatchResponse: message => TryParseProcessorEnabled(message, out _));
            if (!TryParseProcessorEnabled(response, out var enabled))
                throw new InvalidDataException($"Nieoczekiwana odpowiedź CAT stanu PROC: {response};");
            return enabled;
        }
    }

    public void RequestAmcLevel() => ReadAmcLevel();

    internal int ReadAmcLevel()
    {
        var response = Query("AO;", dispatchResponse: message => TryParseAmcLevel(message, out _));
        if (!TryParseAmcLevel(response, out var level))
            throw new InvalidDataException($"Nieoczekiwana odpowiedź CAT AMC LEVEL: {response};");
        return level;
    }

    public void RequestMicrophoneEqualizerEnabled() => ReadMicrophoneEqualizerEnabled();

    internal bool ReadMicrophoneEqualizerEnabled()
    {
        var response = Query("PR1;", dispatchResponse: message => TryParseMicrophoneEqualizerEnabled(message, out _));
        if (!TryParseMicrophoneEqualizerEnabled(response, out var enabled))
            throw new InvalidDataException($"Nieoczekiwana odpowiedź CAT MIC EQ: {response};");
        return enabled;
    }

    public static bool TryParseAmcLevel(string response, out int level)
    {
        level = 0;
        return response.Length == 5 && response.StartsWith("AO", StringComparison.OrdinalIgnoreCase)
            && int.TryParse(response.AsSpan(2), NumberStyles.None, CultureInfo.InvariantCulture, out level)
            && level is >= 1 and <= 100;
    }

    public static bool TryParseMicrophoneEqualizerEnabled(string response, out bool enabled)
    {
        enabled = false;
        // The FTX-1 firmware reports PR10/PR11 for OFF/ON, unlike the 2508-C manual.
        if (response.Length != 4 || !response.StartsWith("PR1", StringComparison.OrdinalIgnoreCase)
            || response[3] is not ('0' or '1'))
            return false;
        enabled = response[3] == '1';
        return true;
    }

    public void SetAmcLevel(int level)
    {
        if (level is < 1 or > 100)
            throw new ArgumentOutOfRangeException(nameof(level));
        lock (_sync)
            WriteFrame(GetOpenPort(), $"AO{level:D3};");
    }

    public void SetMicrophoneEqualizerEnabled(bool enabled)
    {
        lock (_sync)
            WriteFrame(GetOpenPort(), enabled ? "PR11;" : "PR10;");
    }

    public static bool TryParseProcessorLevel(string response, out int level)
    {
        level = 0;
        return response.Length == 5
            && response.StartsWith("PL", StringComparison.OrdinalIgnoreCase)
            && int.TryParse(response.AsSpan(2), NumberStyles.None, CultureInfo.InvariantCulture, out level)
            && level is >= 0 and <= 100;
    }

    public static bool TryParseMicrophoneGain(string response, out int level)
    {
        level = 0;
        return response.Length == 5
            && response.StartsWith("MG", StringComparison.OrdinalIgnoreCase)
            && int.TryParse(response.AsSpan(2), NumberStyles.None, CultureInfo.InvariantCulture, out level)
            && level is >= 0 and <= 100;
    }

    public static bool TryParseProcessorEnabled(string response, out bool enabled)
    {
        enabled = false;
        if (response.Length != 4 || !response.StartsWith("PR0", StringComparison.OrdinalIgnoreCase)
            || response[3] is not ('0' or '1' or '2'))
            return false;
        enabled = response[3] is '1' or '2';
        return true;
    }

    public void SetMicrophoneGain(int level)
    {
        if (level is < 0 or > 100)
            throw new ArgumentOutOfRangeException(nameof(level), "MIC GAIN must be between 0 and 100.");

        lock (_sync)
        {
            WriteFrame(GetOpenPort(), $"MG{level:D3};");
        }
    }

    public void SetProcessorLevel(int level)
    {
        if (level is < 0 or > 100)
            throw new ArgumentOutOfRangeException(nameof(level), "PROC level must be between 0 and 100.");

        lock (_sync)
        {
            var serialPort = GetOpenPort();
            var command = level == 0 ? "PR00;" : $"PL{level:D3};";
            WriteFrame(serialPort, command);
            // Some firmware rejects PL reads while the processor is disabled.
            if (level == 0 && ReadProcessorEnabled())
                throw new InvalidDataException("Radio nadal zgłasza włączony PROC po poleceniu wyłączenia.");
        }
    }

    public void RequestNoiseBlankerLevel()
    {
        lock (_sync)
        {
            DispatchAutoInformation(Query("NL0;"));
        }
    }

    public void SetNoiseBlankerLevel(int level) => SetNoiseControlLevel("NL", level);

    public int? ReadFuncKnobFunction() => ReadFuncKnobFunction(classifyRejected: false);

    internal int? ReadFuncKnobFunction(bool classifyRejected)
    {
        lock (_sync)
        {
            var response = Query("SF0;", allowRejected: !classifyRejected, classifyRejected: classifyRejected);
            if (response == "?")
            {
                return null;
            }
            if (!TryParseFuncKnobFunction(response, out var functionCode))
            {
                throw new InvalidDataException($"Nieoczekiwana odpowiedź CAT funkcji pokrętła FUNC: {response};");
            }

            return functionCode;
        }
    }

    public void SetFuncKnobFunction(int functionCode)
    {
        if (functionCode is < 0 or > 0x11)
        {
            throw new ArgumentOutOfRangeException(nameof(functionCode));
        }

        var functionChar = functionCode < 10
            ? (char)('0' + functionCode)
            : (char)('A' + functionCode - 10);

        lock (_sync)
        {
            var serialPort = GetOpenPort();
            var frame = $"SF0{functionChar};";
            WriteFrame(serialPort, frame);
        }
    }

    public static bool TryParseFuncKnobFunction(string response, out int functionCode)
    {
        functionCode = 0;
        if (response.Length != 4
            || !response.StartsWith("SF0", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var functionChar = char.ToUpperInvariant(response[3]);
        if (functionChar is >= '0' and <= '9')
        {
            functionCode = functionChar - '0';
            return true;
        }

        if (functionChar is >= 'A' and <= 'H')
        {
            functionCode = functionChar - 'A' + 10;
            return functionCode <= 0x11;
        }

        return false;
    }

    public int ReadTuningSpeed() => ReadTuningSpeed(classifyRejected: false);

    internal int ReadTuningSpeed(bool classifyRejected)
    {
        lock (_sync)
        {
            var response = Query("FN;", classifyRejected: classifyRejected);
            if (!TryParseTuningSpeed(response, out var speedCode))
            {
                throw new InvalidDataException($"Nieoczekiwana odpowiedź CAT szybkości strojenia: {response};");
            }

            return speedCode;
        }
    }

    public void SetTuningSpeed(int speedCode)
    {
        if (speedCode is < 0 or > 2)
        {
            throw new ArgumentOutOfRangeException(nameof(speedCode));
        }

        lock (_sync)
        {
            var serialPort = GetOpenPort();
            var frame = $"FN{speedCode};";
            WriteFrame(serialPort, frame);
        }
    }

    public static bool TryParseTuningSpeed(string response, out int speedCode)
    {
        speedCode = 0;
        if (response.Length != 3
            || !response.StartsWith("FN", StringComparison.OrdinalIgnoreCase)
            || response[2] is not (>= '0' and <= '2'))
        {
            return false;
        }

        speedCode = response[2] - '0';
        return true;
    }

    public void RequestDigitalNoiseReductionLevel()
    {
        lock (_sync)
        {
            DispatchAutoInformation(Query("RL0;"));
        }
    }

    public void SetDigitalNoiseReductionLevel(int level) => SetNoiseControlLevel("RL", level);

    internal int ReadNoiseControlLevel(string command)
    {
        lock (_sync)
        {
            var response = Query($"{command}0;");
            if (!TryParseNoiseControlLevel(response, command, out var level))
                throw new InvalidDataException($"Unexpected CAT {command} response: {response};");
            DispatchAutoInformation(response);
            return level;
        }
    }

    public static bool TryParseNoiseControlLevel(string response, string command, out int level)
    {
        level = 0;
        var digits = command switch
        {
            "NL" => 3,
            "RL" => 2,
            _ => 0
        };
        return digits != 0
            && response.Length == 3 + digits
            && response.StartsWith($"{command}0", StringComparison.OrdinalIgnoreCase)
            && int.TryParse(response.AsSpan(3, digits), NumberStyles.None, CultureInfo.InvariantCulture, out level)
            && level is >= 0 and <= 10;
    }

    public bool ReadDigitalNotchEnabled(int vfo)
    {
        ValidateReceiver(vfo);
        var response = Query($"BC{vfo};", timeoutMeansUnavailable: true);
        if (!TryParseDigitalNotch(response, vfo, out var enabled))
            throw new InvalidDataException($"Unexpected CAT DNF response: {response};");
        return enabled;
    }

    public int ReadAgcMode(int vfo)
    {
        ValidateReceiver(vfo);
        var response = Query($"GT{vfo};", timeoutMeansUnavailable: true);
        if (!TryParseAgcMode(response, vfo, out var mode))
            throw new InvalidDataException($"Unexpected CAT AGC response: {response};");
        return mode;
    }

    public void RequestClarifier(int vfo, int kind) => ReadClarifier(vfo, kind);

    internal int ReadClarifier(int vfo, int kind)
    {
        ValidateReceiver(vfo);
        if (kind is not (0 or 1)) throw new ArgumentOutOfRangeException(nameof(kind));
        var response = Query($"CF{vfo}0{kind};",
            dispatchResponse: message => TryParseClarifier(message, out _, out _, out _));
        if (!TryParseClarifier(response, out var actualVfo, out var actualKind, out var value)
            || actualVfo != vfo || actualKind != kind)
            throw new InvalidDataException($"Unexpected CAT CLAR response: {response};");
        return value;
    }

    public void SetClarifier(int vfo, int kind, int value)
    {
        var frame = FormatClarifierSet(vfo, kind, value);
        lock (_sync)
            WriteFrame(GetOpenPort(), frame);
    }

    public static string FormatClarifierSet(int vfo, int kind, int value)
    {
        ValidateReceiver(vfo);
        if (kind == 0)
        {
            if (value is < 0 or > 3) throw new ArgumentOutOfRangeException(nameof(value));
            return $"CF{vfo}00{(value is 1 or 3 ? 1 : 0)}{(value is 2 or 3 ? 1 : 0)}000;";
        }
        if (kind != 1) throw new ArgumentOutOfRangeException(nameof(kind));
        if (value is < -9990 or > 9990) throw new ArgumentOutOfRangeException(nameof(value));
        return $"CF{vfo}01{(value < 0 ? '-' : '+')}{Math.Abs(value):D4};";
    }

    public static bool TryParseClarifier(string response, out int vfo, out int kind, out int value)
    {
        vfo = kind = value = 0;
        if (response.Length != 10 || !response.StartsWith("CF", StringComparison.OrdinalIgnoreCase)
            || response[2] is not ('0' or '1') || response[3] != '0'
            || response[4] is not ('0' or '1'))
            return false;
        vfo = response[2] - '0';
        kind = response[4] - '0';
        if (kind == 0)
        {
            if (response[5] is not ('0' or '1') || response[6] is not ('0' or '1')
                || !response.AsSpan(7, 3).SequenceEqual("000"))
                return false;
            value = (response[5] == '1' ? 1 : 0) + (response[6] == '1' ? 2 : 0);
            return true;
        }
        if (response[5] is not ('+' or '-')
            || !int.TryParse(response.AsSpan(6, 4), NumberStyles.None, CultureInfo.InvariantCulture, out value))
            return false;
        if (response[5] == '-') value = -value;
        return true;
    }

    public void SetDigitalNotchEnabled(int vfo, bool enabled)
    {
        ValidateReceiver(vfo);
        lock (_sync)
            WriteFrame(GetOpenPort(), $"BC{vfo}{(enabled ? 1 : 0)};");
    }

    public void SetAgcMode(int vfo, int mode)
    {
        ValidateReceiver(vfo);
        if (mode is < 0 or > 4) throw new ArgumentOutOfRangeException(nameof(mode));
        lock (_sync)
            WriteFrame(GetOpenPort(), $"GT{vfo}{mode};");
    }

    private static void ValidateReceiver(int vfo)
    {
        if (vfo is not (0 or 1)) throw new ArgumentOutOfRangeException(nameof(vfo));
    }

    public static bool TryParseDigitalNotch(string response, int vfo, out bool enabled)
    {
        enabled = false;
        if (vfo is not (0 or 1) || response.Length != 4
            || !response.StartsWith("BC", StringComparison.OrdinalIgnoreCase)
            || response[2] != '0' + vfo || response[3] is not ('0' or '1'))
            return false;
        enabled = response[3] == '1';
        return true;
    }

    public static bool TryParseAgcMode(string response, int vfo, out int mode)
    {
        mode = 0;
        if (vfo is not (0 or 1) || response.Length != 4
            || !response.StartsWith("GT", StringComparison.OrdinalIgnoreCase)
            || response[2] != '0' + vfo || response[3] is < '0' or > '6')
            return false;
        mode = Math.Min(response[3] - '0', 4);
        return true;
    }

    public ReceiverFilterCatState ReadReceiverFilterState(int vfo) =>
        ReadReceiverFilterState(vfo, classifyRejected: false);

    internal int ReadReceiverFilterValue(int vfo, string function) =>
        ReadReceiverFilterValue(vfo, function, publish: false);

    internal int ReadReceiverFilterValue(int vfo, string function, bool publish)
    {
        if (vfo is not (0 or 1))
            throw new ArgumentOutOfRangeException(nameof(vfo));

        var command = function switch
        {
            "filter.width" => $"SH{vfo};",
            "filter.shift" => $"IS{vfo};",
            "filter.notch" => $"BP{vfo}0;",
            "filter.notchHz" => $"BP{vfo}1;",
            "filter.contour" => $"CO{vfo}0;",
            "filter.contourHz" => $"CO{vfo}1;",
            _ => throw new ArgumentException("Unknown receiver filter.", nameof(function))
        };
        var response = Query(command);
        var value = function switch
        {
            "filter.width" when TryParseWidth(response, vfo, out var width) => width,
            "filter.shift" when TryParseIfShift(response, vfo, out var shift) => shift,
            "filter.notch" when TryParseManualNotch(response, vfo, out var notch, out _) => notch ? 1 : 0,
            "filter.notchHz" when TryParseManualNotchFrequency(response, vfo, out var notchHz) && notchHz is int hz => hz,
            "filter.contour" when TryParseContour(response, vfo, out var contour, out _) => contour ? 1 : 0,
            "filter.contourHz" when TryParseContourFrequency(response, vfo, out var contourHz) && contourHz is int hz => hz,
            _ => throw new InvalidDataException($"Unexpected CAT {function} response: {response};")
        };
        if (publish) DispatchAutoInformation(response);
        return value;
    }

    internal ReceiverFilterCatState ReadReceiverFilterState(int vfo, bool classifyRejected)
    {
        if (vfo is not (0 or 1))
            throw new ArgumentOutOfRangeException(nameof(vfo));

        lock (_sync)
        {
            var widthResponse = Query($"SH{vfo};", classifyRejected: classifyRejected);
            if (!TryParseWidth(widthResponse, vfo, out var widthCode))
                throw new InvalidDataException($"Unexpected CAT WIDTH response: {widthResponse};");

            var shiftResponse = Query($"IS{vfo};", classifyRejected: classifyRejected);
            if (!TryParseIfShift(shiftResponse, vfo, out var shiftHz))
                throw new InvalidDataException($"Unexpected CAT IF SHIFT response: {shiftResponse};");

            var notchResponse = Query($"BP{vfo}0;", classifyRejected: classifyRejected);
            if (!TryParseManualNotch(notchResponse, vfo, out var notchEnabled, out var notchHz))
                throw new InvalidDataException($"Unexpected CAT NOTCH response: {notchResponse};");

            if (notchEnabled)
            {
                notchResponse = Query($"BP{vfo}1;", classifyRejected: classifyRejected);
                TryParseManualNotchFrequency(notchResponse, vfo, out notchHz);
            }

            var contourResponse = Query($"CO{vfo}0;", classifyRejected: classifyRejected);
            if (!TryParseContour(contourResponse, vfo, out var contourEnabled, out var contourHz))
                throw new InvalidDataException($"Unexpected CAT CONTOUR response: {contourResponse};");
            if (contourEnabled)
            {
                contourResponse = Query($"CO{vfo}1;", classifyRejected: classifyRejected);
                TryParseContourFrequency(contourResponse, vfo, out contourHz);
            }

            decimal? contourLevel = null;
            try
            {
                var levelResponse = Query("EX030305;");
                if (TryParseContourLevel(levelResponse, out var level))
                    contourLevel = level;
            }
            catch (Exception exception) when (exception is InvalidDataException or IOException
                or TimeoutException or InvalidOperationException)
            { }

            int? contourWidth = null;
            try
            {
                var menuWidthResponse = Query("EX030306;");
                if (TryParseContourWidth(menuWidthResponse, out var menuWidthCode))
                    contourWidth = menuWidthCode;
            }
            catch (Exception exception) when (exception is InvalidDataException or IOException
                or TimeoutException or InvalidOperationException)
            { }

            return new ReceiverFilterCatState(widthCode, shiftHz, notchEnabled, notchHz,
                contourEnabled, contourHz, contourLevel, contourWidth);
        }
    }

    public void SetReceiverFilterWidth(int vfo, int widthCode)
    {
        if (vfo is not (0 or 1)) throw new ArgumentOutOfRangeException(nameof(vfo));
        if (widthCode is < 0 or > 23) throw new ArgumentOutOfRangeException(nameof(widthCode));
        lock (_sync)
        {
            var serialPort = GetOpenPort();
            WriteFrame(serialPort, $"SH{vfo}0{widthCode:D2};");
        }
    }

    public void SetIfShift(int vfo, int shiftHz)
    {
        if (vfo is not (0 or 1)) throw new ArgumentOutOfRangeException(nameof(vfo));
        if (shiftHz is < -1200 or > 1200 || shiftHz % 20 != 0)
            throw new ArgumentOutOfRangeException(nameof(shiftHz), "IF SHIFT must be between -1200 and +1200 Hz in 20 Hz steps.");
        lock (_sync)
        {
            var serialPort = GetOpenPort();
            WriteFrame(serialPort, $"IS{vfo}0{(shiftHz < 0 ? '-' : '+')}{Math.Abs(shiftHz):D4};");
        }
    }

    public void SetManualNotchEnabled(int vfo, bool enabled)
    {
        if (vfo is not (0 or 1)) throw new ArgumentOutOfRangeException(nameof(vfo));
        lock (_sync)
        {
            var serialPort = GetOpenPort();
            WriteFrame(serialPort, $"BP{vfo}0{(enabled ? 1 : 0):D3};");
        }
    }

    public void SetManualNotchFrequency(int vfo, int frequencyHz)
    {
        if (vfo is not (0 or 1)) throw new ArgumentOutOfRangeException(nameof(vfo));
        if (frequencyHz is < 10 or > 3200 || frequencyHz % 10 != 0)
            throw new ArgumentOutOfRangeException(nameof(frequencyHz), "Manual NOTCH frequency must be between 10 and 3200 Hz in 10 Hz steps.");
        lock (_sync)
        {
            var serialPort = GetOpenPort();
            WriteFrame(serialPort, $"BP{vfo}1{frequencyHz / 10:D3};");
        }
    }

    public void SetContourEnabled(int vfo, bool enabled)
    {
        if (vfo is not (0 or 1)) throw new ArgumentOutOfRangeException(nameof(vfo));
        lock (_sync)
        {
            var serialPort = GetOpenPort();
            WriteFrame(serialPort, $"CO{vfo}0{(enabled ? 1 : 0):D4};");
        }
    }

    public void SetContourFrequency(int vfo, int frequencyHz)
    {
        if (vfo is not (0 or 1)) throw new ArgumentOutOfRangeException(nameof(vfo));
        if (frequencyHz is < 10 or > 3200 || frequencyHz % 10 != 0)
            throw new ArgumentOutOfRangeException(nameof(frequencyHz), "CONTOUR frequency must be between 10 and 3200 Hz in 10 Hz steps.");
        lock (_sync)
        {
            var serialPort = GetOpenPort();
            WriteFrame(serialPort, $"CO{vfo}1{frequencyHz:D4};");
        }
    }

    public static bool TryParseWidth(string response, int vfo, out int widthCode)
    {
        widthCode = 0;
        return response.Length == 6
            && response.StartsWith("SH", StringComparison.OrdinalIgnoreCase)
            && response[2] == (char)('0' + vfo)
            && response[3] == '0'
            && int.TryParse(response.AsSpan(4, 2), NumberStyles.None, CultureInfo.InvariantCulture, out widthCode)
            && widthCode is >= 0 and <= 23;
    }

    public static bool TryParseIfShift(string response, int vfo, out int shiftHz)
    {
        shiftHz = 0;
        if (response.Length != 9
            || !response.StartsWith("IS", StringComparison.OrdinalIgnoreCase)
            || response[2] != (char)('0' + vfo)
            || response[3] != '0'
            || (response[4] is not '+' and not '-')
            || !int.TryParse(response.AsSpan(5, 4), NumberStyles.None, CultureInfo.InvariantCulture, out var magnitude)
            || magnitude is < 0 or > 1200
            || magnitude % 20 != 0)
            return false;

        shiftHz = response[4] == '-' ? -magnitude : magnitude;
        return true;
    }

    public static bool TryParseManualNotch(string response, int vfo, out bool enabled, out int? frequencyHz)
    {
        enabled = false;
        frequencyHz = null;
        if (response.Length != 7
            || !response.StartsWith("BP", StringComparison.OrdinalIgnoreCase)
            || response[2] != (char)('0' + vfo)
            || response[3] != '0'
            || !int.TryParse(response.AsSpan(4, 3), NumberStyles.None, CultureInfo.InvariantCulture, out var state))
            return false;

        enabled = state == 1;
        return state is 0 or 1;
    }

    public static bool TryParseManualNotchFrequency(string response, int vfo, out int? frequencyHz)
    {
        frequencyHz = null;
        if (response.Length != 7
            || !response.StartsWith("BP", StringComparison.OrdinalIgnoreCase)
            || response[2] != (char)('0' + vfo)
            || response[3] != '1'
            || !int.TryParse(response.AsSpan(4, 3), NumberStyles.None, CultureInfo.InvariantCulture, out var code)
            || code is < 1 or > 320)
            return false;

        frequencyHz = code * 10;
        return true;
    }

    public static bool TryParseContour(string response, int vfo, out bool enabled, out int? frequencyHz)
    {
        enabled = false;
        frequencyHz = null;
        if (response.Length != 8
            || !response.StartsWith("CO", StringComparison.OrdinalIgnoreCase)
            || response[2] != (char)('0' + vfo)
            || response[3] != '0'
            || !int.TryParse(response.AsSpan(4, 4), NumberStyles.None, CultureInfo.InvariantCulture, out var value))
            return false;

        enabled = value == 1;
        if (enabled)
        {
            frequencyHz = null;
        }
        return value is 0 or 1;
    }

    public static bool TryParseContourFrequency(string response, int vfo, out int? frequencyHz)
    {
        frequencyHz = null;
        if (response.Length != 8
            || !response.StartsWith("CO", StringComparison.OrdinalIgnoreCase)
            || response[2] != (char)('0' + vfo)
            || response[3] != '1'
            || !int.TryParse(response.AsSpan(4, 4), NumberStyles.None, CultureInfo.InvariantCulture, out var value)
            || value is < 10 or > 3200)
            return false;

        frequencyHz = value;
        return true;
    }

    public static bool TryParseContourLevel(string response, out decimal level)
    {
        level = 0;
        if (response.Length != 11
            || !response.StartsWith("EX030305", StringComparison.OrdinalIgnoreCase)
            || (response[8] is not '+' and not '-')
            || !decimal.TryParse(response.AsSpan(8, 3),
                NumberStyles.AllowLeadingSign | NumberStyles.AllowLeadingWhite,
                CultureInfo.InvariantCulture, out level)
            || level is < -40 or > 20)
            return false;
        return true;
    }

    public static bool TryParseContourWidth(string response, out int widthCode)
    {
        widthCode = 0;
        return response.Length == 10
            && response.StartsWith("EX030306", StringComparison.OrdinalIgnoreCase)
            && int.TryParse(response.AsSpan(8, 2), NumberStyles.None,
                CultureInfo.InvariantCulture, out widthCode)
            && widthCode is >= 1 and <= 11;
    }

    private void SetNoiseControlLevel(string command, int level)
    {
        if (level is < 0 or > 10)
        {
            throw new ArgumentOutOfRangeException(nameof(level), $"{command} must be between 0 and 10.");
        }

        lock (_sync)
        {
            var serialPort = GetOpenPort();
            var frame = command switch
            {
                "NL" => $"NL0{level:D3};",
                "RL" => $"RL0{level:D2};",
                _ => throw new ArgumentOutOfRangeException(nameof(command))
            };
            WriteFrame(serialPort, frame);
        }
    }

    public void SetDLevel(decimal level)
    {
        if (level is < -30m or > 30m || level * 2 != decimal.Truncate(level * 2))
        {
            throw new ArgumentOutOfRangeException(nameof(level), "D-LEVEL must be between -30 and +30 dB in 0.5 dB steps.");
        }

        lock (_sync)
        {
            var serialPort = GetOpenPort();
            var command = $"SS04{level.ToString("+00.0;-00.0;+00.0", CultureInfo.InvariantCulture)};";
            WriteFrame(serialPort, command);
        }
    }

    public static bool TryParseDLevel(string response, out decimal level)
    {
        level = 0;
        if (response.Length != 9
            || !response.StartsWith("SS04", StringComparison.OrdinalIgnoreCase)
            || response[4] is not ('+' or '-')
            || response[5] is < '0' or > '9'
            || response[6] is < '0' or > '9'
            || response[7] != '.'
            || response[8] is not ('0' or '5')
            || !decimal.TryParse(response.AsSpan(4, 5), NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint,
                CultureInfo.InvariantCulture, out level)
            || level is < -30m or > 30m)
        {
            level = 0;
            return false;
        }

        return true;
    }

    public bool ReadPeakMeterDetector() => ReadPeakMeterDetector(classifyRejected: false);

    internal bool ReadPeakMeterDetector(bool classifyRejected)
    {
        lock (_sync)
        {
            var response = Query("EX030513;", classifyRejected: classifyRejected);
            if (!TryParseMeterDetector(response, out var isPeak))
            {
                throw new InvalidDataException($"Unexpected CAT meter detector response: {response};");
            }

            return isPeak;
        }
    }

    public void SetAndRequestMeterDetector(bool isPeak)
    {
        lock (_sync)
        {
            var serialPort = GetOpenPort();
            var command = $"EX030513{(isPeak ? '1' : '0')};";
            WriteFrame(serialPort, command);
            // Give the radio time to apply the setting before querying it.
            Thread.Sleep(250);
            DispatchAutoInformation(Query("EX030513;"));
        }
    }

    public void RequestMeterDetector()
    {
        lock (_sync)
        {
            DispatchAutoInformation(Query("EX030513;"));
        }
    }

    public void StartAntennaTuning()
    {
        lock (_sync)
        {
            var serialPort = GetOpenPort();
            WriteFrame(serialPort, "AC103;");
        }
    }

    public void PowerOff()
    {
        lock (_sync)
        {
            var serialPort = GetOpenPort();
            WriteFrame(serialPort, "PS0;");
            _autoInformationEnabled = false;
        }
    }

    public static bool TryParseMeterDetector(string response, out bool isPeak)
    {
        isPeak = false;
        if (response.Length != 9
            || !response.StartsWith("EX030513", StringComparison.OrdinalIgnoreCase)
            || response[8] is not ('0' or '1'))
        {
            return false;
        }

        isPeak = response[8] == '1';
        return true;
    }

    public static bool TryParseMeterReading(
        string response,
        out int meterCode,
        out int value,
        out int additionalValue)
    {
        meterCode = 0;
        value = 0;
        additionalValue = 0;
        return response.Length == 9
            && response.StartsWith("RM", StringComparison.OrdinalIgnoreCase)
            && int.TryParse(response.AsSpan(2, 1), NumberStyles.None, CultureInfo.InvariantCulture, out meterCode)
            && int.TryParse(response.AsSpan(3, 3), NumberStyles.None, CultureInfo.InvariantCulture, out value)
            && int.TryParse(response.AsSpan(6, 3), NumberStyles.None, CultureInfo.InvariantCulture, out additionalValue)
            && value is >= 0 and <= 255
            && additionalValue is >= 0 and <= 999;
    }

    public void EnableAutoInformation()
    {
        lock (_sync)
        {
            var serialPort = GetOpenPort();
            _autoInformationEnabled = true;
            WriteFrame(serialPort, "AI1;");
        }
    }

    public void RequestTransmitMeterReading(int meterCode, CancellationToken cancellationToken)
    {
        if (meterCode is not (4 or 5 or 6))
            throw new ArgumentOutOfRangeException(nameof(meterCode));

        lock (_sync)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var response = Query($"RM{meterCode};", dispatchResponse: message =>
            {
                if (!cancellationToken.IsCancellationRequested
                    && TryParseMeterReading(message, out var code, out _, out _) && code == meterCode)
                    TransmitMeterReceived?.Invoke(message, cancellationToken);
                return false;
            });
            cancellationToken.ThrowIfCancellationRequested();
            if (!TryParseMeterReading(response, out var responseCode, out _, out _) || responseCode != meterCode)
                throw new InvalidDataException($"Unexpected CAT meter response: {response};");
        }
    }

    public void SetMeters(int mainMeter, int subMeter)
    {
        if (mainMeter is < 0 or > 5 || subMeter is < 0 or > 5)
        {
            throw new ArgumentOutOfRangeException(nameof(mainMeter), "Meter codes must be between 0 and 5; TEMP (6) is radio-only.");
        }

        lock (_sync)
        {
            var serialPort = GetOpenPort();
            var command = $"MS{mainMeter}{subMeter};";
            WriteFrame(serialPort, command);
        }
    }

    public void SetAudioGain(int vfo, int level)
    {
        if (vfo is not (0 or 1))
        {
            throw new ArgumentOutOfRangeException(nameof(vfo), "VFO must be 0 (MAIN) or 1 (SUB).");
        }

        if (level is < 0 or > 255)
        {
            throw new ArgumentOutOfRangeException(nameof(level), "AF gain must be between 0 and 255.");
        }

        lock (_sync)
        {
            var serialPort = GetOpenPort();
            var command = $"AG{vfo}{level:D3};";
            WriteFrame(serialPort, command);
        }
    }

    public int SetAndReadFrequency(int vfo, int frequencyHz)
    {
        if (vfo is not (0 or 1))
        {
            throw new ArgumentOutOfRangeException(nameof(vfo), "VFO must be 0 (MAIN) or 1 (SUB).");
        }

        if (frequencyHz is < 0 or > 999_999_999)
        {
            throw new ArgumentOutOfRangeException(nameof(frequencyHz), "Frequency must fit in nine digits.");
        }

        lock (_sync)
        {
            return SetAndConfirmFrequency(vfo, frequencyHz, null);
        }
    }

    public void SetFrequencyAndMode(int vfo, int frequencyHz, char modeCode)
    {
        if (vfo is not (0 or 1))
        {
            throw new ArgumentOutOfRangeException(nameof(vfo), "VFO must be 0 (MAIN) or 1 (SUB).");
        }

        if (frequencyHz is < 0 or > 999_999_999)
        {
            throw new ArgumentOutOfRangeException(nameof(frequencyHz), "Frequency must fit in nine digits.");
        }

        modeCode = NormalizeModeCode(modeCode);

        lock (_sync)
        {
            var serialPort = GetOpenPort();
            var modeCommand = $"MD{vfo}{modeCode};";
            WriteFrequency(serialPort, vfo, frequencyHz);
            WriteFrame(serialPort, modeCommand);
        }
    }

    public void SetModeNoReadback(int vfo, char modeCode)
    {
        if (vfo is not (0 or 1))
        {
            throw new ArgumentOutOfRangeException(nameof(vfo), "VFO must be 0 (MAIN) or 1 (SUB).");
        }

        modeCode = NormalizeModeCode(modeCode);
        lock (_sync)
        {
            WriteFrame(GetOpenPort(), $"MD{vfo}{modeCode};");
        }
    }

    private static char NormalizeModeCode(char modeCode)
    {
        modeCode = char.ToUpperInvariant(modeCode);
        if (modeCode is not (>= '1' and <= '9') and not (>= 'A' and <= 'F') and not ('H' or 'I'))
        {
            throw new ArgumentOutOfRangeException(nameof(modeCode), "Unsupported CAT mode code.");
        }

        return modeCode;
    }

    public void SetFrequencyNoReadback(int vfo, int frequencyHz)
    {
        if (vfo is not (0 or 1))
        {
            throw new ArgumentOutOfRangeException(nameof(vfo), "VFO must be 0 (MAIN) or 1 (SUB).");
        }

        if (frequencyHz is < 0 or > 999_999_999)
        {
            throw new ArgumentOutOfRangeException(nameof(frequencyHz), "Frequency must fit in nine digits.");
        }

        lock (_sync)
        {
            WriteFrequency(GetOpenPort(), vfo, frequencyHz);
        }
    }

    public int SetAndReadFrequencyAndMode(int vfo, int frequencyHz, char modeCode)
    {
        lock (_sync)
        {
            return SetAndConfirmFrequency(vfo, frequencyHz, modeCode);
        }
    }

    private int SetAndConfirmFrequency(int vfo, int frequencyHz, char? modeCode)
    {
        GetOpenPort();
        EnsureSynchronized(vfo == 0 ? "FA" : "FB");
        _frequencyConfirmation = (vfo, frequencyHz);
        _frequencyConfirmationOwner = Environment.CurrentManagedThreadId;
        _frequencyConfirmed = false;
        try
        {
            if (modeCode is char mode)
                SetFrequencyAndMode(vfo, frequencyHz, mode);
            else
                WriteFrequency(GetOpenPort(), vfo, frequencyHz);
            if (_autoInformationEnabled)
            {
                var elapsed = Stopwatch.StartNew();
                while (!_frequencyConfirmed && elapsed.ElapsedMilliseconds < 150)
                    Monitor.Wait(_sync, Math.Max(1, 150 - (int)elapsed.ElapsedMilliseconds));
                if (_frequencyConfirmed)
                    return frequencyHz;
            }
            else
            {
                var elapsed = Stopwatch.StartNew();
                while (elapsed.ElapsedMilliseconds < 5)
                    Monitor.Wait(_sync, Math.Max(1, 5 - (int)elapsed.ElapsedMilliseconds));
            }
            return ReadFrequency(vfo == 0 ? "FA" : "FB");
        }
        finally
        {
            _frequencyConfirmation = null;
            _frequencyConfirmationOwner = 0;
            Monitor.PulseAll(_sync);
        }
    }

    private void WriteFrequency(ICatSerialTransport serialPort, int vfo, int frequencyHz)
    {
        var command = $"{(vfo == 0 ? "FA" : "FB")}{frequencyHz:D9};";
        EnsureSynchronized(command);
        FrequencyWriteStarting?.Invoke(vfo, frequencyHz);
        try { WriteFrame(serialPort, command); }
        catch
        {
            FrequencyWriteFailed?.Invoke(vfo, frequencyHz);
            throw;
        }
    }

    private int ReadFrequency(string command)
    {
        var response = Query($"{command};");
        if (response.Length != 11 || !response.StartsWith(command, StringComparison.OrdinalIgnoreCase)
            || !int.TryParse(response.AsSpan(2, 9), NumberStyles.None, CultureInfo.InvariantCulture, out var frequency))
        {
            throw new InvalidDataException($"Unexpected CAT {command} frequency response: {response};");
        }

        return frequency;
    }

    private char ReadVfoMode(string command, bool dispatchResponse = false)
    {
        var response = Query($"{command};", dispatchResponse: dispatchResponse
            ? message => RadioCatParser.TryParseVfoMode(message, out _, out _)
            : null);
        if (response.Length != 4 || !response.StartsWith(command, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException($"Unexpected CAT {command} mode response: {response};");
        }

        return response[3];
    }

    private bool ReadVfoMemoryMode(string command)
    {
        var response = Query($"{command};");
        if (!TryParseVfoMemoryMode(response, out _, out var isMemory))
        {
            throw new InvalidDataException($"Unexpected CAT {command} VFO/Memory mode response: {response};");
        }

        return isMemory;
    }

    internal int ReadAudioGain(int vfo)
    {
        ValidateReceiver(vfo);
        lock (_sync)
            return ReadAudioGain($"AG{vfo}");
    }

    private int ReadAudioGain(string command)
    {
        var response = Query($"{command};");
        if (response.Length != 6
            || !response.StartsWith(command, StringComparison.OrdinalIgnoreCase)
            || !int.TryParse(response.AsSpan(3, 3), out var level)
            || level is < 0 or > 255)
        {
            throw new InvalidDataException($"Unexpected CAT {command} audio gain response: {response};");
        }

        return level;
    }

    private void OnDataReceived(ICatSerialTransport source)
    {
        try
        {
            lock (_sync)
            {
                var serialPort = _serialPort;
                if (!ReferenceEquals(serialPort, source) || serialPort.IsOpen != true)
                {
                    return;
                }

                var data = serialPort.ReadExisting();
                if (data.Length == 0)
                {
                    return;
                }

                if (_meterDiagnosticsEnabled)
                    _diagnostics.Record("meter.rx_chunk", direction: "RX", frame: data,
                        source: "radio", inheritOperationContext: false);

                List<string> messages = new();
                lock (_receiveSync)
                {
                    _receiveBuffer.Append(data);
                    var separatorIndex = _receiveBuffer.ToString().IndexOf(';');
                    while (separatorIndex >= 0)
                    {
                        if (separatorIndex > 256)
                        {
                            _receiveBuffer.Clear();
                            throw new InvalidDataException("CAT Auto Information frame exceeded the maximum length.");
                        }

                        messages.Add(_receiveBuffer.ToString(0, separatorIndex).Trim());
                        _receiveBuffer.Remove(0, separatorIndex + 1);
                        separatorIndex = _receiveBuffer.ToString().IndexOf(';');
                    }

                    if (_receiveBuffer.Length > 256)
                    {
                        _receiveBuffer.Clear();
                        throw new InvalidDataException("CAT Auto Information frame exceeded the maximum length.");
                    }
                }

                foreach (var message in messages)
                {
                    LogFrame("RX", $"{message};");
                    RadioStateFrameReceived?.Invoke(message);
                    DispatchReceivedFrame(message);
                }
                Monitor.PulseAll(_sync);
            }
        }
        catch (Exception exception) when (exception is IOException or InvalidOperationException or InvalidDataException)
        {
            if (exception is IOException)
            {
                Interlocked.Increment(ref _portErrorCount);
            }
            var eventName = exception switch
            {
                IOException or InvalidOperationException => "transport.error",
                InvalidDataException => "synchronization.failed",
                _ => "frame.receive_error"
            };
            _diagnostics.Record(eventName, reason: exception.Message, critical: true,
                source: "radio", inheritOperationContext: false);
            AutoInformationError?.Invoke(exception);
        }
    }

    private string Query(string command, bool allowRejected = false, Func<string, bool>? dispatchResponse = null,
        bool isResynchronizationQuery = false, bool timeoutMeansUnavailable = false, bool classifyRejected = false)
    {
        lock (_sync)
        {
            var serialPort = GetOpenPort();
            if (!isResynchronizationQuery)
                EnsureSynchronized(command);

            while (_activeQuery is not null || (_frequencyConfirmation is not null
                && _frequencyConfirmationOwner != Environment.CurrentManagedThreadId))
            {
                Monitor.Wait(_sync, 1100);
            }

            var pending = new PendingQuery
            {
                TransactionId = ++_nextTransactionId,
                Command = command,
                ExpectedPrefix = command.TrimEnd(';'),
                AllowRejected = allowRejected,
                ClassifyRejected = classifyRejected,
                DispatchResponse = dispatchResponse
            };
            _activeQuery = pending;
            var timeoutMilliseconds = serialPort.ReadTimeout;
            _diagnostics.Record("query.started", transactionId: pending.TransactionId,
                expectedResponse: pending.ExpectedPrefix, reason: $"timeoutMs={timeoutMilliseconds}");
            try
            {
                pending.SentUtc = WriteFrame(serialPort, command, pending.TransactionId, pending.ExpectedPrefix);
                pending.Stopwatch.Restart();
                _queriesSent++;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
                or InvalidOperationException or TimeoutException or System.ComponentModel.Win32Exception)
            {
                _activeQuery = null;
                _resynchronizationRequired = true;
                _resynchronizationAfterUnavailable = false;
                Monitor.PulseAll(_sync);
                throw;
            }

            while (pending.Response is null && pending.Error is null)
            {
                var remaining = timeoutMilliseconds - (int)pending.Stopwatch.ElapsedMilliseconds;
                if (remaining <= 0)
                {
                    if (ReferenceEquals(_activeQuery, pending))
                    {
                        _activeQuery = null;
                    }
                    _totalTimeouts++;
                    _resynchronizationRequired = true;
                    Monitor.PulseAll(_sync);
                    if (timeoutMeansUnavailable)
                    {
                        _resynchronizationAfterUnavailable = true;
                        _diagnostics.Record("query.unavailable", transactionId: pending.TransactionId,
                            expectedResponse: pending.ExpectedPrefix, sentUtc: pending.SentUtc,
                            responseWaitMilliseconds: pending.Stopwatch.Elapsed.TotalMilliseconds,
                            durationMilliseconds: pending.Stopwatch.Elapsed.TotalMilliseconds,
                            reason: "No response; the setting is unavailable in the current radio context.");
                        LogUiFrame("RX", $"UNAVAILABLE command={pending.ExpectedPrefix};");
                        throw new CatSettingUnavailableException(command);
                    }
                    _resynchronizationAfterUnavailable = false;
                    Interlocked.Increment(ref _consecutiveTimeoutCount);
                    var timeoutText = $"TIMEOUT expected={pending.ExpectedPrefix}; elapsed={pending.Stopwatch.ElapsedMilliseconds}ms;";
                    _diagnostics.Record("query.timeout", transactionId: pending.TransactionId,
                        expectedResponse: pending.ExpectedPrefix, sentUtc: pending.SentUtc,
                        responseWaitMilliseconds: pending.Stopwatch.Elapsed.TotalMilliseconds,
                        durationMilliseconds: pending.Stopwatch.Elapsed.TotalMilliseconds,
                        reason: "No matching CAT response before the query deadline.", critical: true);
                    LogUiFrame("RX", timeoutText);
                    throw new TimeoutException($"Przekroczono czas oczekiwania na odpowiedź CAT dla {command}");
                }

                Monitor.Wait(_sync, remaining);
            }

            if (pending.Error is not null)
            {
                throw pending.Error;
            }
            if (pending.Response is null)
            {
                throw new TimeoutException($"Przekroczono czas oczekiwania na odpowiedź CAT dla {command}");
            }

            Interlocked.Exchange(ref _consecutiveTimeoutCount, 0);
            _lastValidQueryResponseUtc = DateTimeOffset.UtcNow;
            var responseMilliseconds = pending.Stopwatch.Elapsed.TotalMilliseconds;
            _successfulResponses++;
            _totalResponseMilliseconds += responseMilliseconds;
            _maximumResponseMilliseconds = Math.Max(_maximumResponseMilliseconds, responseMilliseconds);
            if (isResynchronizationQuery && !string.Equals(pending.Response, "ID0840", StringComparison.Ordinal))
            {
                _resynchronizationRequired = true;
                _resynchronizationAfterUnavailable = false;
                _diagnostics.Record("synchronization.failed", transactionId: pending.TransactionId,
                    frame: pending.Response, expectedResponse: "ID0840", matchResult: "rejected",
                    reason: "The diagnostic ID response did not identify an FTX-1.", critical: true);
                throw new InvalidDataException($"Nieoczekiwana odpowiedź CAT podczas ponownej synchronizacji: {pending.Response};");
            }
            if (isResynchronizationQuery)
            {
                _resynchronizationRequired = false;
            }
            return pending.Response;
        }
    }

    private void LogFrame(string direction, string frame) =>
        WriteDiagnosticFrame(direction, frame);

    private void EnsureSynchronized(string nextCommand)
    {
        if (!_resynchronizationRequired) return;
        _diagnostics.Record("recovery.started", expectedResponse: "ID0840",
            reason: _resynchronizationAfterUnavailable
                ? $"Resynchronizing before {nextCommand} after an unavailable setting."
                : $"Resynchronizing before {nextCommand} after a timed out or failed CAT transaction.",
            critical: !_resynchronizationAfterUnavailable);
        var response = Query("ID;", isResynchronizationQuery: true);
        _resynchronizationAfterUnavailable = false;
        _resynchronizations++;
        _diagnostics.Record("recovery.completed", frame: response,
            expectedResponse: "ID0840", matchResult: "matched");
        Resynchronized?.Invoke();
    }

    private DateTimeOffset WriteFrame(ICatSerialTransport serialPort, string frame, long? transactionId = null,
        string? expectedResponse = null)
    {
        if (transactionId is null && frame != "AI0;")
            EnsureSynchronized(frame);
        DateTimeOffset sentUtc;
        try
        {
            serialPort.Write(frame);
            sentUtc = DateTimeOffset.UtcNow;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
            or InvalidOperationException or TimeoutException or System.ComponentModel.Win32Exception)
        {
            if (frame != "AI0;")
            {
                _resynchronizationRequired = true;
                _resynchronizationAfterUnavailable = false;
            }
            if (exception is IOException or TimeoutException or System.ComponentModel.Win32Exception)
            {
                Interlocked.Increment(ref _portErrorCount);
            }
            _diagnostics.Record("transport.error", frame: frame, transactionId: transactionId,
                expectedResponse: expectedResponse, reason: $"CAT write failed: {exception.Message}", critical: true);
            throw;
        }
        WriteDiagnosticFrame("TX", frame, transactionId, expectedResponse, sentUtc);
        return sentUtc;
    }

    private void WriteDiagnosticFrame(string direction, string frame, long? transactionId = null,
        string? expectedResponse = null, DateTimeOffset? sentUtc = null)
    {
        _diagnostics.Record("frame", direction, frame, transactionId, expectedResponse,
            sentUtc: sentUtc, responseUtc: direction == "RX" ? DateTimeOffset.UtcNow : null,
            source: direction == "RX" ? "radio" : _diagnostics.CurrentOperationSource ?? "CAT direct call",
            inheritOperationContext: direction != "RX");
        CatFrameLogged?.Invoke($"[{direction}] {frame}");
    }

    private void LogUiFrame(string direction, string frame) =>
        CatFrameLogged?.Invoke($"[{direction}] {frame}");

    private void DispatchReceivedFrame(string message)
    {
        _lastValidMessageUtc = DateTimeOffset.UtcNow;
        _framesReceived++;

        if (_frequencyConfirmation is { } target)
        {
            if (RadioCatParser.TryParseVfoInformation(message, out var vfo, out var frequency, out _, out _)
                && vfo == target.Vfo)
                _frequencyConfirmed = frequency == target.FrequencyHz;
            else if (message.Length == 11
                && message.StartsWith(target.Vfo == 0 ? "FA" : "FB", StringComparison.OrdinalIgnoreCase)
                && int.TryParse(message.AsSpan(2), NumberStyles.None, CultureInfo.InvariantCulture, out frequency))
                _frequencyConfirmed = frequency == target.FrequencyHz;
        }

        var pending = _activeQuery;
        if (pending is not null)
        {
            if (message == "?")
            {
                var responseUtc = DateTimeOffset.UtcNow;
                var responseWaitMilliseconds = pending.Stopwatch.Elapsed.TotalMilliseconds;
                _diagnostics.Record("query.response.rejected", transactionId: pending.TransactionId,
                    frame: $"{message};", expectedResponse: pending.ExpectedPrefix,
                    direction: "RX", sentUtc: pending.SentUtc, responseUtc: responseUtc,
                    responseWaitMilliseconds: responseWaitMilliseconds,
                    durationMilliseconds: responseWaitMilliseconds, matchResult: "rejected",
                    reason: "Radio returned the CAT rejection marker.",
                    critical: !(pending.ClassifyRejected && pending.Command == "SF0;"),
                    source: "radio", inheritOperationContext: false);
                if (pending.AllowRejected)
                    pending.Response = message;
                else if (pending.ClassifyRejected)
                    pending.Error = new CatCommandRejectedException(pending.Command);
                else
                    pending.Error = new InvalidDataException($"Radio odrzuciło polecenie CAT {pending.Command}");
                _activeQuery = null;
                return;
            }

            if (message.StartsWith(pending.ExpectedPrefix, StringComparison.OrdinalIgnoreCase))
            {
                var responseUtc = DateTimeOffset.UtcNow;
                _diagnostics.Record("query.response.matched", transactionId: pending.TransactionId,
                    frame: $"{message};", expectedResponse: pending.ExpectedPrefix,
                    direction: "RX", sentUtc: pending.SentUtc, responseUtc: responseUtc,
                    responseWaitMilliseconds: pending.Stopwatch.Elapsed.TotalMilliseconds,
                    durationMilliseconds: pending.Stopwatch.Elapsed.TotalMilliseconds, matchResult: "matched",
                    source: "radio", inheritOperationContext: false);
                pending.Response = message;
                _activeQuery = null;
                // Dispatch selected query responses in wire order with unsolicited frames.
                if (pending.DispatchResponse?.Invoke(message) == true)
                {
                    DispatchAutoInformation(message);
                }
                return;
            }

            var unmatchedResponseUtc = DateTimeOffset.UtcNow;
            var unmatchedResponseWaitMilliseconds = pending.Stopwatch.Elapsed.TotalMilliseconds;
            _diagnostics.Record("query.response.unmatched", transactionId: pending.TransactionId,
                frame: $"{message};", expectedResponse: pending.ExpectedPrefix,
                direction: "RX", sentUtc: pending.SentUtc, responseUtc: unmatchedResponseUtc,
                responseWaitMilliseconds: unmatchedResponseWaitMilliseconds, matchResult: "unmatched",
                reason: "Frame did not match the active query; dispatched as unsolicited CAT information.",
                source: "radio", inheritOperationContext: false);
        }
        else
        {
            _diagnostics.Record("autoinformation.dispatched", frame: $"{message};",
                reason: _resynchronizationRequired
                    ? "No active query; this may be a late response while synchronization is required."
                    : "No active query; dispatched as unsolicited radio information.",
                source: "radio", inheritOperationContext: false);
        }

        DispatchAutoInformation(message);
    }

    private void DispatchAutoInformation(string message)
    {
        if (message.Length >= 3 && message.StartsWith("RM", StringComparison.OrdinalIgnoreCase)
            && message[2] is '4' or '5' or '6')
        {
            if (_meterDiagnosticsEnabled)
                _diagnostics.Record("meter.ignored", frame: $"{message};", source: "radio",
                    reason: "Unsolicited transmit meter frame; polling has priority.", inheritOperationContext: false);
            return;
        }
        AutoInformationReceived?.Invoke(message);
    }

    private ICatSerialTransport GetOpenPort()
    {
        while (_activeQuery is not null || (_frequencyConfirmation is not null
            && _frequencyConfirmationOwner != Environment.CurrentManagedThreadId))
        {
            Monitor.Wait(_sync, 1100);
        }
        if (_serialPort?.IsOpen != true)
        {
            throw new InvalidOperationException("Connect to the radio before sending CAT commands.");
        }

        return _serialPort;
    }

    public void Disconnect(string reason = "requested")
    {
        lock (_lifecycleSync)
            DisconnectCore(reason);
    }

    private void DisconnectCore(string reason)
    {
        ICatSerialTransport? serialPort;
        bool disableAutoInformation;
        lock (_sync)
        {
            if (_serialPort is null)
            {
                if (_sessionId is not null)
                {
                    var unexpectedWithoutPort = reason is not ("user initiated" or "application shutdown"
                        or "reconnect requested" or "connection attempt failed");
                    _diagnostics.Record(unexpectedWithoutPort ? "connection.unexpected_disconnect" : "connection.disconnected",
                        reason: reason, critical: unexpectedWithoutPort);
                    _sessionId = null;
                    _diagnostics.SetSession(null);
                }
                if (_activeQuery is not null)
                {
                    _activeQuery.Error = new InvalidOperationException("CAT connection was closed.");
                    _activeQuery = null;
                    Monitor.PulseAll(_sync);
                }
                return;
            }

            serialPort = _serialPort;
            _serialPort = null;
            var unexpected = reason is not ("user initiated" or "application shutdown"
                or "reconnect requested" or "connection attempt failed");
            _diagnostics.Record(unexpected ? "connection.unexpected_disconnect" : "connection.disconnected",
                reason: reason, critical: unexpected);
            if (_activeQuery is not null)
            {
                _activeQuery.Error = new InvalidOperationException("CAT connection was closed.");
                _activeQuery = null;
                Monitor.PulseAll(_sync);
            }
            serialPort.DataReceived -= _dataReceivedHandler;
            _dataReceivedHandler = null;
            disableAutoInformation = _autoInformationEnabled;
            _autoInformationEnabled = false;
        }

        try
        {
            if (disableAutoInformation && serialPort.IsOpen)
            {
                WriteFrame(serialPort, "AI0;");
            }
        }
        finally
        {
            serialPort.Dispose();
            _sessionId = null;
            _diagnostics.SetSession(null);
        }
    }

    public void Dispose()
    {
        try
        {
            Disconnect("application shutdown");
        }
        finally
        {
            _diagnostics.Dispose();
        }
    }
}
