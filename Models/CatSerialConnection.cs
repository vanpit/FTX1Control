using System.IO.Ports;
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Globalization;
using System.Diagnostics;
using System.Threading;

namespace FTX1Control.Models;

public sealed class UnsupportedRadioException : Exception
{
    public UnsupportedRadioException(string identification)
        : base($"Nieprawidłowy identyfikator radia: {identification}; Oczekiwano ID0840.")
    {
    }
}

public readonly record struct CatCommunicationSnapshot(
    DateTimeOffset LastValidMessageUtc,
    DateTimeOffset LastValidQueryResponseUtc,
    int ConsecutiveTimeoutCount,
    int PortErrorCount,
    int QueueLength);

public sealed class CatSerialConnection : IDisposable
{
    private SerialPort? _serialPort;

    private readonly object _sync = new();
    private readonly object _receiveSync = new();
    private readonly StringBuilder _receiveBuffer = new();
    private bool _autoInformationEnabled;
    private PendingQuery? _activeQuery;
    private int _consecutiveTimeoutCount;
    private int _portErrorCount;
    private DateTimeOffset _lastValidMessageUtc;
    private DateTimeOffset _lastValidQueryResponseUtc;
    private DateTimeOffset _lateResponseGuardUntilUtc;

    private sealed class PendingQuery
    {
        public required string Command { get; init; }
        public required string ExpectedPrefix { get; init; }
        public bool AllowRejected { get; init; }
        public Func<string, bool>? DispatchResponse { get; init; }
        public string? Response { get; set; }
        public Exception? Error { get; set; }
        public Stopwatch Stopwatch { get; } = Stopwatch.StartNew();
    }

    public event Action<string>? AutoInformationReceived;
    public event Action<Exception>? AutoInformationError;
    public event Action<string>? CatFrameLogged;

    public CatCommunicationSnapshot GetCommunicationSnapshot()
    {
        lock (_sync)
        {
            return new(
                _lastValidMessageUtc,
                _lastValidQueryResponseUtc,
                Volatile.Read(ref _consecutiveTimeoutCount),
                Volatile.Read(ref _portErrorCount),
                _activeQuery is null ? 0 : 1);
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

    public void Connect(string portName, int baudRate)
    {
        Disconnect();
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
        }

        var serialPort = new SerialPort(portName, baudRate, Parity.None, 8, StopBits.One)
        {
            Handshake = Handshake.None,
            DtrEnable = false,
            RtsEnable = false,
            ReadTimeout = 1000,
            WriteTimeout = 1000
        };

        try
        {
            serialPort.Open();
            serialPort.DataReceived += OnDataReceived;
            _serialPort = serialPort;
        }
        catch
        {
            serialPort.Dispose();
            throw;
        }
    }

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

    public (int MainFrequencyHz, int SubFrequencyHz, bool IsTransmitting) ReadRadioState()
    {
        lock (_sync)
        {
            var status = Query("RI0;");
            if (status.Length != 10 || !status.StartsWith("RI0", StringComparison.OrdinalIgnoreCase)
                || !int.TryParse(status.AsSpan(3, 7), out _)
                || status[5] is not ('0' or '1' or '2'))
            {
                throw new InvalidDataException($"Unexpected CAT radio status response: {status};");
            }

            var mainFrequency = ReadFrequency("FA");
            var subFrequency = ReadFrequency("FB");
            var isTransmitting = status[5] == '1';
            return (mainFrequency, subFrequency, isTransmitting);
        }
    }

    public int ReadTransmitVfo()
    {
        lock (_sync)
        {
            var response = Query("FT;");
            if (response.Length != 3
                || !response.StartsWith("FT", StringComparison.OrdinalIgnoreCase)
                || response[2] is not ('0' or '1'))
            {
                throw new InvalidDataException($"Unexpected CAT transmit VFO response: {response};");
            }

            return response[2] - '0';
        }
    }

    public (char Main, char Sub) ReadVfoModes()
    {
        lock (_sync)
        {
            return (ReadVfoMode("MD0"), ReadVfoMode("MD1"));
        }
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

    public (int Watts, Dictionary<int, int> Limits, string? Warning) ReadRfPowerSettings()
    {
        lock (_sync)
        {
            var response = Query("PC;");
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
                    response = Query($"{command};");
                    if (!TryParseRfPowerLimit(response, out var responseItem, out var limit) || responseItem != item)
                    {
                        throw new InvalidDataException($"Nieoczekiwana odpowiedź: {response};");
                    }

                    limits.Add(item, limit);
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
            LogFrame("TX", command);
            serialPort.Write(command);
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
            LogFrame("TX", command);
            serialPort.Write(command);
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
            LogFrame("TX", command);
            serialPort.Write(command);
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
            LogFrame("TX", command);
            serialPort.Write(command);
            return ReadSplitState();
        }
    }

    public void SwapMainSub()
    {
        lock (_sync)
        {
            var serialPort = GetOpenPort();
            LogFrame("TX", "SV;");
            serialPort.Write("SV;");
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

    public void RequestDLevel()
    {
        lock (_sync)
        {
            DispatchAutoInformation(Query("SS04;"));
        }
    }

    public void RequestProcessorLevel()
    {
        lock (_sync)
        {
            var response = Query("PL;", dispatchResponse: message => TryParseProcessorLevel(message, out _));
            if (!TryParseProcessorLevel(response, out _))
                throw new InvalidDataException($"Nieoczekiwana odpowiedź CAT poziomu PROC: {response};");
        }
    }

    public void RequestProcessorEnabled()
    {
        lock (_sync)
        {
            var response = Query("PR0;", dispatchResponse: message => TryParseProcessorEnabled(message, out _));
            if (!TryParseProcessorEnabled(response, out _))
                throw new InvalidDataException($"Nieoczekiwana odpowiedź CAT stanu PROC: {response};");
        }
    }

    public static bool TryParseProcessorLevel(string response, out int level)
    {
        level = 0;
        return response.Length == 5
            && response.StartsWith("PL", StringComparison.OrdinalIgnoreCase)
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

    public void SetProcessorLevel(int level)
    {
        if (level is < 0 or > 100)
            throw new ArgumentOutOfRangeException(nameof(level), "PROC level must be between 0 and 100.");

        lock (_sync)
        {
            var serialPort = GetOpenPort();
            var command = level == 0 ? "PR00;" : $"PL{level:D3};";
            LogFrame("TX", command);
            serialPort.Write(command);
            if (level == 0)
            {
                var response = Query("PL;", dispatchResponse: message => TryParseProcessorLevel(message, out _));
                if (!TryParseProcessorLevel(response, out var actualLevel) || actualLevel != 0)
                    throw new InvalidDataException($"Nie udało się wyłączyć PROC, odpowiedź CAT poziomu: {response};");
            }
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

    public int? ReadFuncKnobFunction()
    {
        lock (_sync)
        {
            var response = Query("SF0;", allowRejected: true);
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
            LogFrame("TX", frame);
            serialPort.Write(frame);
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

    public int ReadTuningSpeed()
    {
        lock (_sync)
        {
            var response = Query("FN;");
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
            LogFrame("TX", frame);
            serialPort.Write(frame);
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
            LogFrame("TX", frame);
            serialPort.Write(frame);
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
            LogFrame("TX", command);
            serialPort.Write(command);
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

    public bool ReadPeakMeterDetector()
    {
        lock (_sync)
        {
            var response = Query("EX030513;");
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
            LogFrame("TX", command);
            serialPort.Write(command);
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
            LogFrame("TX", "AC103;");
            serialPort.Write("AC103;");
        }
    }

    public void PowerOff()
    {
        lock (_sync)
        {
            var serialPort = GetOpenPort();
            LogFrame("TX", "PS0;");
            serialPort.Write("PS0;");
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

    public void EnableAutoInformation()
    {
        lock (_sync)
        {
            var serialPort = GetOpenPort();
            _autoInformationEnabled = true;
            LogFrame("TX", "AI1;");
            serialPort.Write("AI1;");
        }
    }

    public void RequestTransmitMeterReading(int meterCode, CancellationToken cancellationToken)
    {
        if (meterCode is not (4 or 5 or 6))
        {
            throw new ArgumentOutOfRangeException(nameof(meterCode));
        }

        lock (_sync)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var response = Query($"RM{meterCode};");
            if (!TryGetTransmitMeterCode(response, out var responseCode) || responseCode != meterCode)
            {
                throw new InvalidDataException($"Unexpected CAT meter response: {response};");
            }

            AutoInformationReceived?.Invoke(response);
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
            LogFrame("TX", command);
            serialPort.Write(command);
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
            LogFrame("TX", command);
            serialPort.Write(command);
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
            WriteFrequency(GetOpenPort(), vfo, frequencyHz);
            return ReadFrequency(vfo == 0 ? "FA" : "FB");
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

        modeCode = char.ToUpperInvariant(modeCode);
        if (modeCode is not (>= '1' and <= '9') and not (>= 'A' and <= 'F') and not ('H' or 'I'))
        {
            throw new ArgumentOutOfRangeException(nameof(modeCode), "Unsupported CAT mode code.");
        }

        lock (_sync)
        {
            var serialPort = GetOpenPort();
            var modeCommand = $"MD{vfo}{modeCode};";
            WriteFrequency(serialPort, vfo, frequencyHz);
            LogFrame("TX", modeCommand);
            serialPort.Write(modeCommand);
        }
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
            SetFrequencyAndMode(vfo, frequencyHz, modeCode);
            return ReadFrequency(vfo == 0 ? "FA" : "FB");
        }
    }

    private void WriteFrequency(SerialPort serialPort, int vfo, int frequencyHz)
    {
        var command = $"{(vfo == 0 ? "FA" : "FB")}{frequencyHz:D9};";
        LogFrame("TX", command);
        serialPort.Write(command);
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

    private char ReadVfoMode(string command)
    {
        var response = Query($"{command};");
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

    private void OnDataReceived(object sender, SerialDataReceivedEventArgs eventArgs)
    {
        try
        {
            lock (_sync)
            {
                var serialPort = _serialPort;
                if (serialPort?.IsOpen != true)
                {
                    return;
                }

                var data = serialPort.ReadExisting();
                if (data.Length == 0)
                {
                    return;
                }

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
            AutoInformationError?.Invoke(exception);
        }
    }

    private string Query(string command, bool allowRejected = false, Func<string, bool>? dispatchResponse = null)
    {
        lock (_sync)
        {
            var serialPort = GetOpenPort();
            while (_activeQuery is not null)
            {
                Monitor.Wait(_sync, 1100);
            }

            var pending = new PendingQuery
            {
                Command = command,
                ExpectedPrefix = command.TrimEnd(';'),
                AllowRejected = allowRejected,
                DispatchResponse = dispatchResponse
            };
            _activeQuery = pending;
            var timeoutMilliseconds = serialPort.ReadTimeout;

            LogFrame("TX", command);
            try
            {
                serialPort.Write(command);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
                or InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                Interlocked.Increment(ref _portErrorCount);
                _activeQuery = null;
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
                    Interlocked.Increment(ref _consecutiveTimeoutCount);
                    _lateResponseGuardUntilUtc = DateTimeOffset.UtcNow.AddMilliseconds(250);
                    Monitor.PulseAll(_sync);
                    LogFrame("RX", $"TIMEOUT expected={pending.ExpectedPrefix}; elapsed={pending.Stopwatch.ElapsedMilliseconds}ms;");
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
            return pending.Response;
        }
    }

    private void LogFrame(string direction, string frame) =>
        CatFrameLogged?.Invoke($"[{direction}] {frame}");

    private void DispatchReceivedFrame(string message)
    {
        _lastValidMessageUtc = DateTimeOffset.UtcNow;

        var pending = _activeQuery;
        if (pending is not null)
        {
            if (message == "?")
            {
                if (pending.AllowRejected)
                {
                    pending.Response = message;
                }
                else
                {
                    pending.Error = new InvalidDataException($"Radio odrzuciło polecenie CAT {pending.Command}");
                }
                _activeQuery = null;
                return;
            }

            var guardActive = DateTimeOffset.UtcNow < _lateResponseGuardUntilUtc;
            if (!guardActive && message.StartsWith(pending.ExpectedPrefix, StringComparison.OrdinalIgnoreCase))
            {
                pending.Response = message;
                _activeQuery = null;
                // Dispatch selected query responses in wire order with unsolicited frames.
                if (pending.DispatchResponse?.Invoke(message) == true)
                {
                    DispatchAutoInformation(message);
                }
                return;
            }
        }

        DispatchAutoInformation(message);
    }

    private void DispatchAutoInformation(string message)
    {
        if (!TryGetTransmitMeterCode(message, out _))
        {
            AutoInformationReceived?.Invoke(message);
        }
    }

    private static bool TryGetTransmitMeterCode(string message, out int meterCode)
    {
        meterCode = 0;
        if (message.Length != 9
            || !message.StartsWith("RM", StringComparison.OrdinalIgnoreCase)
            || !int.TryParse(message.AsSpan(2, 1), out meterCode)
            || meterCode is not (4 or 5 or 6)
            || !int.TryParse(message.AsSpan(3, 3), out var value)
            || !int.TryParse(message.AsSpan(6, 3), out _)
            || value is < 0 or > 255)
        {
            return false;
        }

        return true;
    }

    private SerialPort GetOpenPort()
    {
        while (_activeQuery is not null)
        {
            Monitor.Wait(_sync, 1100);
        }
        if (_serialPort?.IsOpen != true)
        {
            throw new InvalidOperationException("Connect to the radio before sending CAT commands.");
        }

        return _serialPort;
    }

    public void Disconnect()
    {
        lock (_sync)
        {
            if (_serialPort is null)
            {
                return;
            }

            var serialPort = _serialPort;
            _serialPort = null;
            serialPort.DataReceived -= OnDataReceived;
            var disableAutoInformation = _autoInformationEnabled;
            _autoInformationEnabled = false;

            try
            {
                if (disableAutoInformation && serialPort.IsOpen)
                {
                    LogFrame("TX", "AI0;");
                    serialPort.Write("AI0;");
                }
            }
            finally
            {
                serialPort.Dispose();
            }
        }
    }

    public void Dispose() => Disconnect();
}