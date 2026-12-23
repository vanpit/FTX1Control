using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Ports;
using System.Linq;
using System.Security;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace FTX1Control.Services;

internal sealed class CallsignSerialConnection : IDisposable
{
    private const string ExpectedDeviceId = "TANG-HDMI-RADIO-TERM";
    private const int DeviceIdResponseLength = 25;
    private const int DeviceIdReadTimeoutMilliseconds = 1000;
    private const int DeviceIdAttempts = 3;
    private const int WaterfallAudioFallbackMilliseconds = 5000;
    private static readonly byte[] ExpectedDeviceIdBytes = Encoding.ASCII.GetBytes(ExpectedDeviceId);

    private readonly object _sync = new();
    private readonly object _monitorSync = new();
    private readonly AutoResetEvent _changed = new(false);
    private readonly Task _worker;
    private readonly Timer _watchdog;
    private readonly TimeSpan _operationTimeout;
    private readonly TimeSpan _healthCheckInterval;
    private readonly Func<long> _hdmiTimestamp;
    private CatDiagnosticsService? _diagnostics;
    private string? _operation;
    private long _operationStarted;
    private bool _operationStalled;
    private bool _connectionReported;
    private bool _hasConnected;
    private string _reportedError = string.Empty;
    private string? _portName;
    private int _baudRate = 115200;
    private string? _callsign = "--";
    private int? _frequencyHz;
    private string? _frequencyText = "-- MHz";
    private CallsignColors _colors = CallsignColors.White;
    private FrequencyColor _frequencyColor = FrequencyColor.Default;
    private string? _alertText;
    private FrequencyColor _alertColor = new(0xFF, 0x00, 0x00);
    private bool _alertBlinking;
    private bool _clearAlertRequested;
    private bool _resendRequested;
    private bool _suspended;
    private bool? _radioConnected;
    private long _radioDisconnectedTimestamp;
    private long _hdmiAutoOffDeadline;
    private int _hdmiAutoOffMinutes;
    private bool _hdmiEnabled = true;
    private bool _hdmiCommandPending;
    private string _hdmiCommandReason = "startup";
    private bool _clearDisplayPending;
    private long _displayGeneration;
    private long _displayResumedTimestamp;
    private FpgaSpectrumConfiguration? _spectrumConfiguration;
    private bool _spectrumTransmitting;
    private int _spectrumConfigurationVersion;
    private PendingSpectrumFrame? _pendingSpectrumFrame;
    private HdmiWaterfallConfiguration? _waterfallConfiguration;
    private PendingWaterfallFrame? _pendingWaterfallFrame;
    private SdrWaterfallLevels? _waterfallLevels;
    private HdmiStatusPanelSettings? _statusPanelSettings;
    private HdmiStatusPanelSnapshot? _statusPanelSnapshot;
    private bool _disposed;
    private static int _waterfallRangeIdSequence = unchecked((int)Environment.TickCount);

    private readonly record struct PendingSpectrumFrame(float[] Samples, int SampleRate, long Timestamp, int ConfigurationVersion);
    private readonly record struct PendingWaterfallFrame(FtxSpectrumFrame Frame, long Timestamp, byte[]? IntensitySnapshot);

    public event Action<string>? ErrorChanged;
    public event Action<bool>? ConnectionStateChanged;
    public event Action<string>? DiagnosticsError;

    public CallsignSerialConnection(TimeSpan? operationTimeout = null, TimeSpan? watchdogInterval = null,
        TimeSpan? healthCheckInterval = null, Func<long>? hdmiTimestamp = null)
    {
        _operationTimeout = operationTimeout ?? TimeSpan.FromSeconds(10);
        _healthCheckInterval = healthCheckInterval ?? TimeSpan.FromSeconds(30);
        _hdmiTimestamp = hdmiTimestamp ?? Stopwatch.GetTimestamp;
        var interval = watchdogInterval ?? TimeSpan.FromSeconds(1);
        _watchdog = new Timer(CheckOperation, null, interval, interval);
        _worker = Task.Run(() =>
        {
            try { RunSupervised(); }
            finally
            {
                _watchdog.Dispose();
                _diagnostics?.Dispose();
                _changed.Dispose();
            }
        });
        _ = _worker.ContinueWith(worker =>
            FpgaLcdLog.Shared.Record("ERROR", "worker.terminated", worker.Exception!.ToString()),
            CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
    }

    public void EnableDiagnostics(string folder)
    {
        Directory.CreateDirectory(folder);
        var diagnostics = new CatDiagnosticsService(defaultLogsFolder: folder);
        diagnostics.StorageError += OnDiagnosticsStorageError;
        diagnostics.SetContinuousLogFolder(folder);
        _diagnostics = diagnostics;
    }

    private void OnDiagnosticsStorageError(Exception exception)
    {
        Trace.TraceError($"Unable to write FPGA terminal diagnostics: {exception}");
        DiagnosticsError?.Invoke($"Nie można zapisać dziennika terminala FPGA: {exception.Message}");
    }

    private void RecordDiagnostic(string name, string? reason = null, bool critical = false,
        double? durationMilliseconds = null) =>
        _diagnostics?.Record("fpga." + name, reason: reason, critical: critical, durationMilliseconds: durationMilliseconds,
            source: "FPGA terminal", inheritOperationContext: false);

    private void PublishError(string error)
    {
        lock (_monitorSync)
        {
            if (_reportedError == error) return;
            _reportedError = error;
            if (error.Length > 0) Trace.TraceError(error);
            ErrorChanged?.Invoke(error);
        }
    }

    private void CheckOperation(object? state)
    {
        lock (_monitorSync)
        {
            if (_operation is null || _operationStalled
                || Stopwatch.GetElapsedTime(_operationStarted) < _operationTimeout) return;
            _operationStalled = true;
            var message = $"Operacja portu terminala FPGA trwa zbyt długo: {_operation}. Uruchom aplikację ponownie, jeśli problem nie ustąpi.";
            FpgaLcdLog.Shared.Record("WARNING", "operation.timeout",
                $"operacja={_operation}; limit={_operationTimeout.TotalMilliseconds:F0} ms; {message}");
            RecordDiagnostic("operation.stalled", message, critical: true);
            SetConnectionState(false);
            PublishError(message);
        }
    }

    private void MonitorOperation(string operation, Action action, byte[]? frame = null)
    {
        bool wasConnected;
        lock (_monitorSync)
        {
            wasConnected = _connectionReported;
            _operation = operation;
            _operationStarted = Stopwatch.GetTimestamp();
            _operationStalled = false;
        }
        var completed = false;
        try
        {
            action();
            completed = true;
        }
        catch (Exception exception)
        {
            var frameInfo = frame is null ? "" : frame[0] == 0xA5 && frame.Length >= 3
                ? $"; typ=0x{frame[2]:X2}; długość={frame.Length}"
                : $"; typ=COBS; długość={frame.Length}";
            FpgaLcdLog.Shared.Record("ERROR", "operation." + operation,
                $"operacja={operation}{frameInfo}; wyjątek={exception}",
                operation + "|" + exception.GetType().FullName + "|" + exception.Message + frameInfo);
            throw;
        }
        finally
        {
            lock (_monitorSync)
            {
                if (_operationStalled)
                {
                    RecordDiagnostic("operation.resumed", operation);
                    FpgaLcdLog.Shared.Record("INFO", "operation.resumed", $"operacja={operation}; zakończona={completed}");
                    if (completed && wasConnected) SetConnectionState(true);
                }
                _operation = null;
                _operationStalled = false;
            }
        }
    }

    private void RunSupervised()
    {
        while (true)
        {
            try
            {
                Run();
                return;
            }
            catch (Exception exception)
            {
                FpgaLcdLog.Shared.Record("ERROR", "worker.failed", exception.ToString());
                RecordDiagnostic("worker.failed", exception.ToString(), critical: true);
                PublishError($"Błąd obsługi terminala FPGA: {exception.Message}");
                lock (_sync)
                    if (_disposed) return;
                Thread.Sleep(TimeSpan.FromSeconds(2));
            }
        }
    }

    public void Update(string? portName, int baudRate, string? callsign, int? frequencyHz,
        CallsignColors? colors = null, FrequencyColor? frequencyColor = null, string? frequencyText = null,
        FpgaSpectrumConfiguration? spectrumConfiguration = null, bool isTransmitting = false,
        HdmiWaterfallConfiguration? waterfallConfiguration = null,
        HdmiStatusPanelSettings? statusPanelSettings = null,
        HdmiStatusPanelSnapshot? statusPanelSnapshot = null)
    {
        lock (_sync)
        {
            if (_disposed) return;
            var displayConnectionChanged = !string.Equals(_portName, portName, StringComparison.OrdinalIgnoreCase)
                || _baudRate != baudRate;
            if (displayConnectionChanged)
            {
                _spectrumConfigurationVersion++;
                DropPendingSpectrumFrame();
            }
            _portName = portName;
            _baudRate = baudRate;
            _callsign = string.IsNullOrWhiteSpace(callsign) ? "--" : callsign;
            _frequencyHz = frequencyHz;
            _frequencyText = frequencyText ?? (frequencyHz is null ? "-- MHz" : null);
            _colors = colors ?? CallsignColors.White;
            _frequencyColor = frequencyColor ?? FrequencyColor.Default;
            if (spectrumConfiguration is not null && !Equals(_spectrumConfiguration, spectrumConfiguration))
            {
                _spectrumConfiguration = spectrumConfiguration;
                _spectrumConfigurationVersion++;
                DropPendingSpectrumFrame();
            }
            if (_spectrumTransmitting != isTransmitting)
            {
                _spectrumTransmitting = isTransmitting;
                if (isTransmitting)
                    DropPendingSpectrumFrame();
            }
            if (waterfallConfiguration is not null)
            {
                _waterfallConfiguration = waterfallConfiguration;
                if (waterfallConfiguration.Mode == HdmiBottomPanelMode.SdrWaterfall)
                    DropPendingSpectrumFrame();
            }
            if (!Equals(_statusPanelSettings, statusPanelSettings)
                || !Equals(_statusPanelSnapshot, statusPanelSnapshot))
            {
                _statusPanelSettings = statusPanelSettings;
                _statusPanelSnapshot = statusPanelSnapshot;
            }
            _changed.Set();
        }
    }

    public void SetHdmiAutoOffMinutes(int minutes)
    {
        if (minutes is < 0 or > 60)
            throw new ArgumentOutOfRangeException(nameof(minutes));

        lock (_sync)
        {
            if (_disposed) return;
            if (_hdmiAutoOffMinutes == minutes)
                return;

            if (_hdmiAutoOffDeadline != 0)
                FpgaLcdLog.Shared.Record("INFO", "hdmi.countdown.cancelled",
                    $"powód=zmiana ustawienia; pozostało={_hdmiAutoOffMinutes} min");
            _hdmiAutoOffMinutes = minutes;
            _hdmiAutoOffDeadline = 0;
            if (_radioConnected == false && minutes > 0)
            {
                _hdmiAutoOffDeadline = GetHdmiAutoOffDeadline(_radioDisconnectedTimestamp, minutes);
                var elapsed = Stopwatch.GetElapsedTime(_radioDisconnectedTimestamp, _hdmiTimestamp());
                FpgaLcdLog.Shared.Record("INFO", "hdmi.countdown.started",
                    $"czas={minutes} min; upłynęło={elapsed.TotalSeconds:F0} s; powód=zmiana ustawienia");
                if (_hdmiTimestamp() < _hdmiAutoOffDeadline)
                    SetHdmiStateLocked(true, "wydłużenie czasu wygaszania");
            }

            RefreshHdmiAutoOffLocked(_hdmiTimestamp());
            if (minutes == 0)
                SetHdmiStateLocked(true, "ustawienie 0");
            _changed.Set();
        }
    }

    public void SetRadioConnected(bool connected)
    {
        lock (_sync)
        {
            if (_disposed) return;
            var now = _hdmiTimestamp();
            if (_radioConnected == connected)
            {
                RefreshHdmiAutoOffLocked(now);
                _changed.Set();
                return;
            }

            if (connected)
            {
                if (_hdmiAutoOffDeadline != 0)
                    FpgaLcdLog.Shared.Record("INFO", "hdmi.countdown.cancelled",
                        "powód=połączono z FTX-1");
                _hdmiAutoOffDeadline = 0;
                _radioConnected = true;
                SetHdmiStateLocked(true, "połączono z FTX-1");
            }
            else
            {
                _radioConnected = false;
                _radioDisconnectedTimestamp = now;
                _hdmiAutoOffDeadline = 0;
                if (_hdmiAutoOffMinutes > 0)
                {
                    _hdmiAutoOffDeadline = GetHdmiAutoOffDeadline(now, _hdmiAutoOffMinutes);
                    FpgaLcdLog.Shared.Record("INFO", "hdmi.countdown.started",
                        $"czas={_hdmiAutoOffMinutes} min; powód=brak połączenia z FTX-1");
                }
                SetHdmiStateLocked(true, "rozłączono z FTX-1");
            }
            _changed.Set();
        }
    }

    private static long GetHdmiAutoOffDeadline(long disconnectedAt, int minutes) =>
        disconnectedAt + (long)(minutes * 60d * Stopwatch.Frequency);

    private void RefreshHdmiAutoOffLocked(long now)
    {
        if (_radioConnected != false || _hdmiAutoOffDeadline == 0 || now < _hdmiAutoOffDeadline)
            return;

        _hdmiAutoOffDeadline = 0;
        FpgaLcdLog.Shared.Record("INFO", "hdmi.auto_off",
            $"czas={_hdmiAutoOffMinutes} min; powód=ciągły brak połączenia z FTX-1");
        SetHdmiStateLocked(false, "automatyczne wygaszenie");
    }

    private void SetHdmiStateLocked(bool enabled, string reason)
    {
        if (_hdmiEnabled == enabled) return;
        _hdmiEnabled = enabled;
        _hdmiCommandPending = true;
        _hdmiCommandReason = reason;
        FpgaLcdLog.Shared.Record("INFO", "hdmi.requested_state",
            $"stan={(enabled ? "ON" : "OFF")}; powód={reason}");
    }

    private void RequestHdmiStateResend(string reason)
    {
        lock (_sync)
        {
            if (_disposed) return;
            _hdmiCommandPending = true;
            _hdmiCommandReason = reason;
        }
    }

    private void SendHdmiState(SerialPort target, bool force, bool allowShutdown, bool flush)
    {
        bool enabled;
        string reason;
        lock (_sync)
        {
            RefreshHdmiAutoOffLocked(_hdmiTimestamp());
            if ((!force && !_hdmiCommandPending) || (_disposed && !allowShutdown))
                return;
            enabled = _disposed ? false : _hdmiEnabled;
            reason = allowShutdown ? "zamykanie aplikacji" : _hdmiCommandReason;
        }

        var frame = FpgaWaterfallProtocol.CreateDisplayEnableFrame(enabled);
        try
        {
            MonitorOperation(enabled ? "HDMI ON" : "HDMI OFF", () =>
            {
                target.Write(frame, 0, frame.Length);
                if (flush) target.BaseStream.Flush();
            }, frame);
        }
        catch (Exception exception)
        {
            FpgaLcdLog.Shared.Record("ERROR", "hdmi.send.failed",
                $"stan={(enabled ? "ON" : "OFF")}; powód={reason}; port={target.PortName}; wyjątek={exception}");
            throw;
        }

        if (!string.Equals(reason, "okresowa kontrola identyfikacji", StringComparison.Ordinal))
            FpgaLcdLog.Shared.Record("INFO", "hdmi.sent",
                $"stan={(enabled ? "ON" : "OFF")}; powód={reason}");
        lock (_sync)
            if (_hdmiEnabled == enabled)
                _hdmiCommandPending = false;
    }

    public void SubmitSpectrum(float[] samples, int sampleRate, long timestamp)
    {
        lock (_sync)
        {
            if (_disposed || _suspended || timestamp < _displayResumedTimestamp
                || _spectrumConfiguration?.Enabled != true || _baudRate != 3000000
                || _spectrumTransmitting || samples.Length == 0)
                return;
            if (_pendingSpectrumFrame is not null)
                Interlocked.Increment(ref _skippedSpectrumFrameCount);
            _pendingSpectrumFrame = new PendingSpectrumFrame(
                samples, sampleRate, timestamp, _spectrumConfigurationVersion);
            _changed.Set();
        }
    }

    public void InvalidateSpectrumFrame()
    {
        lock (_sync)
            DropPendingSpectrumFrame();
    }

    public void SubmitWaterfallFrame(FtxSpectrumFrame? frame, SdrWaterfallLevels levels,
        long receivedTimestamp = 0, byte[]? intensitySnapshot = null)
    {
        if (frame is not { FrequencyTrusted: true } current || current.SpectrumData.Length == 0)
            return;
        lock (_sync)
        {
            if (_disposed || _suspended
                || receivedTimestamp != 0 && receivedTimestamp < _displayResumedTimestamp)
                return;
            _waterfallLevels = levels;
            if (_pendingWaterfallFrame is { } previous
                && previous.Frame.StreamId == current.StreamId
                && previous.Frame.SequenceNumber == current.SequenceNumber)
                return;
            if (_pendingWaterfallFrame is not null)
                Interlocked.Increment(ref _skippedWaterfallFrameCount);
            _pendingWaterfallFrame = new PendingWaterfallFrame(
                current, receivedTimestamp == 0 ? Stopwatch.GetTimestamp() : receivedTimestamp,
                levels.IsSdrConnect ? intensitySnapshot ?? levels.GetIntensitySnapshot() : null);
            _changed.Set();
        }
    }

    private long _skippedSpectrumFrameCount;
    private long _skippedWaterfallFrameCount;

    private static uint NextWaterfallRangeId()
    {
        var value = unchecked((uint)Interlocked.Increment(ref _waterfallRangeIdSequence));
        if (value != 0)
            return value;
        return unchecked((uint)Interlocked.Increment(ref _waterfallRangeIdSequence));
    }

    private void DropPendingSpectrumFrame()
    {
        if (_pendingSpectrumFrame is not null)
        {
            _pendingSpectrumFrame = null;
            Interlocked.Increment(ref _skippedSpectrumFrameCount);
        }
    }

    public void RequestResend()
    {
        lock (_sync)
        {
            if (_disposed) return;
            _resendRequested = true;
            _changed.Set();
        }
    }

    internal bool IsSuspended
    {
        get { lock (_sync) return _suspended; }
    }

    public void SetSuspended(bool suspended)
    {
        lock (_sync)
        {
            if (_disposed || _suspended == suspended) return;
            _suspended = suspended;
            _displayGeneration++;
            _resendRequested = true;
            if (suspended)
            {
                _clearDisplayPending = true;
                DropPendingSpectrumFrame();
                _pendingWaterfallFrame = null;
            }
            else
            {
                _displayResumedTimestamp = Stopwatch.GetTimestamp();
                DropPendingSpectrumFrame();
                _pendingWaterfallFrame = null;
                _resendRequested = true;
            }
            _changed.Set();
        }
    }

    public void SetAlert(string text, FrequencyColor color, bool blinking)
    {
        ValidateAlertText(text);
        lock (_sync)
        {
            if (_disposed) return;
            _alertText = text;
            _alertColor = color;
            _alertBlinking = blinking;
            _clearAlertRequested = false;
            _changed.Set();
        }
    }

    public void ClearAlert()
    {
        lock (_sync)
        {
            if (_disposed) return;
            _alertText = null;
            _clearAlertRequested = true;
            _changed.Set();
        }
    }

    private static string NormalizeCallsign(string callsign)
    {
        var text = callsign.Trim().ToUpperInvariant();
        if (text.Length is < 1 or > 16 || text.Any(c =>
            !((c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') || c is '/' or '-')))
        {
            throw new ArgumentException("Callsign must contain 1–16 ASCII letters, digits, / or -.", nameof(callsign));
        }

        return text;
    }

    internal static byte[] CreateFrame(string callsign) => CreateFrame(0x01, NormalizeCallsign(callsign));

    internal static byte[] CreateFrequencyFrame(int frequencyHz)
    {
        if (frequencyHz < 0) throw new ArgumentOutOfRangeException(nameof(frequencyHz));
        var text = (frequencyHz / 1_000_000m).ToString("0.000###", CultureInfo.InvariantCulture) + " MHz";
        return CreateFrequencyTextFrame(text);
    }

    internal static byte[] CreateFrequencyTextFrame(string text)
    {
        if (text.Length is < 1 or > 255 || text.Any(c => c is < ' ' or > '~'))
            throw new ArgumentException("Frequency text must contain 1–255 printable ASCII characters.", nameof(text));
        return CreateFrame(0x02, text);
    }

    internal static byte[] CreateAlertFrame(string text)
    {
        ValidateAlertText(text);
        return CreateFrame(0x07, text);
    }

    internal static byte[] CreateAlertStyleFrame(FrequencyColor color, bool blinking) =>
        CreateFrame(0x08, new byte[] { color.Red, color.Green, color.Blue, blinking ? (byte)0x01 : (byte)0x00 });

    internal static byte[] CreateClearAlertFrame() => CreateFrame(0x09, string.Empty);

    internal static byte[] CreateClearAllFrame() => CreateFrame(0x14, string.Empty);

    internal static byte[] CreateDeviceIdRequestFrame() => CreateFrame(0x04, string.Empty);
    internal static byte[] CreateFrequencyColorFrame(FrequencyColor color) =>
        CreateFrame(0x06, new byte[] { color.Red, color.Green, color.Blue });

    internal static byte[] CreateColorFrame(string callsign, CallsignColors colors)
    {
        var text = NormalizeCallsign(callsign);
        var payload = new byte[text.Length];
        var firstLetter = text.IndexOfAny("ABCDEFGHIJKLMNOPQRSTUVWXYZ".ToCharArray());
        var firstDigit = firstLetter < 0
            ? -1
            : text.IndexOfAny("0123456789".ToCharArray(), firstLetter + 1);
        var endOfDigits = firstDigit;
        if (firstDigit >= 0)
        {
            while (endOfDigits < text.Length && text[endOfDigits] is >= '0' and <= '9') endOfDigits++;
        }
        for (var i = 0; i < payload.Length; i++)
            payload[i] = firstDigit < 0 || i < firstDigit ? colors.Prefix : i < endOfDigits ? colors.Digits : colors.Suffix;
        return CreateFrame(0x05, payload);
    }

    private static void ValidateAlertText(string text)
    {
        if (text.Length is < 1 or > 16 || text.Any(c =>
            !((c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9')
                || c is '.' or ',' or '+' or '-' or '/' or ' ')))
        {
            throw new ArgumentException("Alert text must contain 1–16 ASCII letters, digits, or frequency punctuation.", nameof(text));
        }
    }

    private static byte[] CreateFrame(byte command, string text) => CreateFrame(command, Encoding.ASCII.GetBytes(text));

    private static byte[] CreateFrame(byte command, byte[] payload) => CreateCommandFrame(command, payload);

    internal static byte[] CreateCommandFrame(byte command, ReadOnlySpan<byte> payload)
    {
        var frame = new byte[payload.Length + 5];
        frame[0] = 0xA5;
        frame[1] = 0x01;
        frame[2] = command;
        frame[3] = (byte)payload.Length;
        payload.CopyTo(frame.AsSpan(4));
        frame[^1] = CalculateCrc(frame.AsSpan(1, frame.Length - 2));
        return frame;
    }

    private static byte CalculateCrc(ReadOnlySpan<byte> bytes)
    {
        byte crc = 0;
        foreach (var value in bytes)
        {
            crc ^= value;
            for (var bit = 0; bit < 8; bit++)
                crc = (byte)((crc & 0x80) != 0 ? (crc << 1) ^ 0x07 : crc << 1);
        }

        return crc;
    }

    private static void VerifyDeviceIdentity(SerialPort port)
    {
        var request = CreateDeviceIdRequestFrame();
        for (var attempt = 1; attempt <= DeviceIdAttempts; attempt++)
        {
            try
            {
                port.DiscardInBuffer();
                port.Write(request, 0, request.Length);
            }
            catch (Exception exception)
            {
                FpgaLcdLog.Shared.Record("ERROR", "identity.request.failed",
                    $"port={port.PortName}; próba={attempt}/{DeviceIdAttempts}; typ=0x04; długość={request.Length}; wyjątek={exception}");
                throw;
            }

            byte[] response;
            try
            {
                response = ReadDeviceIdResponse(port);
            }
            catch (TimeoutException exception) when (attempt < DeviceIdAttempts)
            {
                FpgaLcdLog.Shared.Record("WARNING", "identity.timeout",
                    $"port={port.PortName}; próba={attempt}/{DeviceIdAttempts}; limit={DeviceIdReadTimeoutMilliseconds} ms; {exception.Message}",
                    "identity.timeout|" + port.PortName);
                Trace.TraceWarning($"No terminal ID response on attempt {attempt}: {exception.Message}");
                continue;
            }
            catch (TimeoutException exception)
            {
                throw new TimeoutException("Brak odpowiedzi na zapytanie o identyfikator terminala.", exception);
            }

            if (response[0] != 0xA5 || response[1] != 0x01 || response[2] != 0x84
                || response[3] != ExpectedDeviceIdBytes.Length)
            {
                FpgaLcdLog.Shared.Record("ERROR", "identity.invalid.header",
                    $"port={port.PortName}; długość={response.Length}; nagłówek={Convert.ToHexString(response.AsSpan(0, 4))}");
                throw new InvalidDataException("Nieprawidłowa odpowiedź identyfikacyjna terminala.");
            }

            if (response[^1] != CalculateCrc(response.AsSpan(1, response.Length - 2)))
            {
                FpgaLcdLog.Shared.Record("ERROR", "identity.invalid.crc",
                    $"port={port.PortName}; długość={response.Length}; otrzymano=0x{response[^1]:X2}; oczekiwano=0x{CalculateCrc(response.AsSpan(1, response.Length - 2)):X2}");
                throw new InvalidDataException("Nieprawidłowa suma kontrolna odpowiedzi identyfikacyjnej terminala.");
            }

            if (!response.AsSpan(4, ExpectedDeviceIdBytes.Length).SequenceEqual(ExpectedDeviceIdBytes))
            {
                var actualDeviceId = Encoding.ASCII.GetString(response, 4, ExpectedDeviceIdBytes.Length);
                FpgaLcdLog.Shared.Record("ERROR", "identity.invalid.device",
                    $"port={port.PortName}; długość={response.Length}; otrzymano={actualDeviceId}; oczekiwano={ExpectedDeviceId}");
                throw new InvalidDataException(
                    $"Nieprawidłowy identyfikator terminala: {actualDeviceId}; oczekiwano {ExpectedDeviceId}.");
            }

            return;
        }
    }

    private static byte[] ReadDeviceIdResponse(SerialPort port)
    {
        var response = new byte[DeviceIdResponseLength];
        var stopwatch = Stopwatch.StartNew();
        var bytesRead = 0;
        while (bytesRead < response.Length)
        {
            var remainingMilliseconds = DeviceIdReadTimeoutMilliseconds - (int)stopwatch.ElapsedMilliseconds;
            if (remainingMilliseconds <= 0)
            {
                FpgaLcdLog.Shared.Record("WARNING", "identity.read.timeout",
                    $"port={port.PortName}; odebrano={bytesRead}/{response.Length}; limit={DeviceIdReadTimeoutMilliseconds} ms");
                throw new TimeoutException("Timed out while reading the terminal ID response.");
            }

            port.ReadTimeout = remainingMilliseconds;
            try
            {
                var count = port.Read(response, bytesRead, response.Length - bytesRead);
                if (count == 0) throw new IOException("Port terminala zakończył odczyt.");
                bytesRead += count;
            }
            catch (TimeoutException)
            {
                FpgaLcdLog.Shared.Record("WARNING", "identity.read.timeout",
                    $"port={port.PortName}; odebrano={bytesRead}/{response.Length}; limit={DeviceIdReadTimeoutMilliseconds} ms");
                throw;
            }
            catch (Exception exception)
            {
                FpgaLcdLog.Shared.Record("ERROR", "identity.read.failed",
                    $"port={port.PortName}; odebrano={bytesRead}/{response.Length}; wyjątek={exception}");
                throw;
            }
        }

        return response;
    }

    private void Run()
    {
        SerialPort? port = null;
        string? lastSent = null;
        string? lastSentFrequencyText = null;
        CallsignColors? lastSentColors = null;
        FrequencyColor? lastSentFrequencyColor = null;
        string? lastSentAlertText = null;
        FrequencyColor? lastSentAlertColor = null;
        bool? lastSentAlertBlinking = null;
        string lastError = string.Empty;
        FpgaSpectrumConfiguration? lastSpectrumConfiguration = null;
        bool? lastSpectrumEnabledSent = null;
        bool? lastSpectrumTransmittingState = null;
        ushort spectrumSequence = 0;
        long lastSpectrumSentTimestamp = 0;
        long spectrumFramesGenerated = 0;
        long spectrumFramesSent = 0;
        long spectrumBytesSent = 0;
        long spectrumStatsTimestamp = Stopwatch.GetTimestamp();
        long spectrumStatsFrameCount = 0;
        ushort statusSequence = 0;
        long lastStatusSentTimestamp = 0;
        byte[]? lastStatusFrameSent = null;
        var waterfallPresenter = new SdrWaterfallPresenter();
        var waterfallSmoother = new SdrConnectWaterfallSmoother();
        var waterfallSamples = new byte[FpgaWaterfallProtocol.SampleCount];
        SdrWaterfallRange? lastWaterfallRange = null;
        SdrWaterfallRange? pendingWaterfallRange = null;
        long pendingWaterfallRangeTimestamp = 0;
        long waterfallLinesReadyTimestamp = 0;
        long lastWaterfallSentTimestamp = 0;
        uint waterfallRangeId = 0;
        ushort waterfallSequence = 0;
        byte[]? lastWaterfallOverlay = null;
        HdmiBottomPanelMode? lastDisplayModeSent = null;
        bool resendDisplayMode = false;
        bool waterfallLossCleared = false;
        long waterfallInvalidSince = 0;
        bool hasSentWaterfallFrame = false;
        uint lastWaterfallStreamId = 0;
        uint lastWaterfallSequence = 0;
        bool? lastWaterfallTransmitting = null;
        TxMatrixWaterfall? txWaterfall = null;
        bool suspendedDisplayCleared = false;
        long displayGeneration = 0;
        long nextConnectionAttempt = 0;
        long nextHealthCheck = 0;
        long lastAttemptLogged = 0;
        string? retryPortName = null;
        int retryBaudRate = 0;
        bool connectionVerified = false;

        void WriteDisplay(SerialPort target, byte[] frame)
        {
            lock (_sync)
            {
                if (_disposed || _suspended || _displayGeneration != displayGeneration)
                    throw new DisplayStateChangedException();
            }
            MonitorOperation("zapis", () => target.Write(frame, 0, frame.Length), frame);
        }

        void ClosePort()
        {
            var closing = port;
            if (closing is null) return;
            var wasVerified = connectionVerified;
            connectionVerified = false;
            var started = Stopwatch.GetTimestamp();
            long lastFailureLogged = 0;
            if (wasVerified) RecordDiagnostic("close.started", $"port={closing.PortName}");
            while (true)
            {
                try
                {
                    MonitorOperation("zamykanie", closing.Dispose);
                    port = null;
                    if (wasVerified) RecordDiagnostic("close.completed", $"port={closing.PortName}",
                        durationMilliseconds: Stopwatch.GetElapsedTime(started).TotalMilliseconds);
                    return;
                }
                catch (Exception exception)
                {
                    FpgaLcdLog.Shared.Record("ERROR", "cleanup.failed",
                        $"port={closing.PortName}; wyjątek={exception}");
                    var now = Stopwatch.GetTimestamp();
                    if (lastFailureLogged == 0 || Stopwatch.GetElapsedTime(lastFailureLogged, now) >= TimeSpan.FromSeconds(30))
                    {
                        RecordDiagnostic("cleanup.failed", exception.ToString(), critical: true);
                        lastFailureLogged = now;
                    }
                    PublishError("Nie można bezpiecznie zwolnić portu terminala FPGA; ponawianie.");
                    lock (_sync)
                        if (_disposed) return;
                    Thread.Sleep(TimeSpan.FromSeconds(2));
                }
            }
        }

        void ResetWaterfallState()
        {
            waterfallPresenter = new SdrWaterfallPresenter();
            waterfallSmoother.Reset();
            lastWaterfallRange = null;
            pendingWaterfallRange = null;
            pendingWaterfallRangeTimestamp = 0;
            waterfallLinesReadyTimestamp = 0;
            lastWaterfallSentTimestamp = 0;
            waterfallRangeId = 0;
            waterfallSequence = 0;
            lastWaterfallOverlay = null;
            lastDisplayModeSent = null;
            resendDisplayMode = false;
            waterfallLossCleared = false;
            waterfallInvalidSince = 0;
            hasSentWaterfallFrame = false;
            lastWaterfallStreamId = 0;
            lastWaterfallSequence = 0;
            lastWaterfallTransmitting = null;
            txWaterfall = null;
        }

        try
        {
            while (true)
            {
                string? portName;
                string? callsign;
                int? frequencyHz;
                string? frequencyText;
                string? alertText;
                int baudRate;
                CallsignColors colors;
                FrequencyColor frequencyColor;
                FrequencyColor alertColor;
                bool alertBlinking;
                bool clearAlertRequested;
                bool shuttingDown;
                bool suspended;
                bool clearDisplayPending;
                bool resendRequested;
                bool spectrumTransmitting;
                FpgaSpectrumConfiguration? spectrumConfiguration;
                PendingSpectrumFrame? pendingSpectrumFrame;
                HdmiWaterfallConfiguration? waterfallConfiguration;
                PendingWaterfallFrame? pendingWaterfallFrame;
                SdrWaterfallLevels? waterfallLevels;
                HdmiStatusPanelSettings? statusPanelSettings;
                HdmiStatusPanelSnapshot? statusPanelSnapshot;
                int spectrumConfigurationVersion;
                long hdmiAutoOffDeadline;
                lock (_sync)
                {
                    RefreshHdmiAutoOffLocked(_hdmiTimestamp());
                    shuttingDown = _disposed;
                    suspended = _suspended;
                    clearDisplayPending = _clearDisplayPending;
                    displayGeneration = _displayGeneration;
                    portName = _portName;
                    baudRate = _baudRate;
                    callsign = shuttingDown ? null : _callsign;
                    frequencyHz = shuttingDown ? null : _frequencyHz;
                    frequencyText = shuttingDown ? null : _frequencyText;
                    alertText = shuttingDown ? null : _alertText;
                    colors = _colors;
                    frequencyColor = _frequencyColor;
                    alertColor = _alertColor;
                    alertBlinking = _alertBlinking;
                    clearAlertRequested = _clearAlertRequested;
                    resendRequested = _resendRequested;
                    _resendRequested = false;
                    spectrumTransmitting = _spectrumTransmitting;
                    spectrumConfiguration = shuttingDown ? null : _spectrumConfiguration;
                    pendingSpectrumFrame = _pendingSpectrumFrame;
                    waterfallConfiguration = shuttingDown ? null : _waterfallConfiguration;
                    pendingWaterfallFrame = _pendingWaterfallFrame;
                    waterfallLevels = _waterfallLevels;
                    spectrumConfigurationVersion = _spectrumConfigurationVersion;
                    statusPanelSettings = shuttingDown ? null : _statusPanelSettings;
                    statusPanelSnapshot = shuttingDown ? null : _statusPanelSnapshot;
                    hdmiAutoOffDeadline = _hdmiAutoOffDeadline;
                }
                if (resendRequested)
                {
                    lastSent = null;
                    lastSentFrequencyText = null;
                    lastSentColors = null;
                    lastSentFrequencyColor = null;
                    lastSentAlertText = null;
                    lastSentAlertColor = null;
                    lastSentAlertBlinking = null;
                    lastSpectrumConfiguration = null;
                    lastSpectrumEnabledSent = null;
                    lastSpectrumTransmittingState = null;
                    lastStatusFrameSent = null;
                    lastStatusSentTimestamp = 0;
                    ResetWaterfallState();
                }

                string error = string.Empty;
                var spectrumWait = TimeSpan.FromSeconds(2);
                var statusWait = TimeSpan.FromSeconds(2);
                var retryWait = TimeSpan.FromSeconds(2);
                try
                {
                    if (port is not null && (!port.IsOpen || (!shuttingDown
                        && (!string.Equals(portName, port.PortName, StringComparison.OrdinalIgnoreCase) || baudRate != port.BaudRate))))
                    {
                        if (connectionVerified && !shuttingDown
                            && string.Equals(portName, port.PortName, StringComparison.OrdinalIgnoreCase)
                            && baudRate == port.BaudRate)
                            FpgaLcdLog.Shared.Record("WARNING", "connection.lost",
                                $"port={port.PortName}; port został zamknięty");
                        SetConnectionState(false);
                        ClosePort();
                        suspendedDisplayCleared = false;
                        lastSent = null;
                        lastSentFrequencyText = null;
                        lastSentColors = null;
                        lastSentFrequencyColor = null;
                        lastSentAlertText = null;
                        lastSentAlertColor = null;
                        lastSentAlertBlinking = null;
                        lastSpectrumConfiguration = null;
                        lastSpectrumEnabledSent = null;
                        lastSpectrumTransmittingState = null;
                        lastStatusFrameSent = null;
                        lastStatusSentTimestamp = 0;
                        ResetWaterfallState();
                    }

                    if (!shuttingDown && portName is not null && port is null)
                    {
                        if (!string.Equals(retryPortName, portName, StringComparison.OrdinalIgnoreCase)
                            || retryBaudRate != baudRate)
                        {
                            retryPortName = portName;
                            retryBaudRate = baudRate;
                            nextConnectionAttempt = 0;
                        }
                        var now = Stopwatch.GetTimestamp();
                        if (nextConnectionAttempt != 0 && now < nextConnectionAttempt)
                        {
                            error = lastError;
                            retryWait = TimeSpan.FromSeconds(
                                (nextConnectionAttempt - now) / (double)Stopwatch.Frequency);
                        }
                        else if (!SerialPort.GetPortNames().Contains(portName, StringComparer.OrdinalIgnoreCase))
                        {
                            error = $"Port wyświetlacza jest niedostępny: {portName}";
                            FpgaLcdLog.Shared.Record("INFO", "connection.attempt",
                                $"port={portName}; baud={baudRate}; ponowienie={_hasConnected || lastError.Length > 0}");
                            FpgaLcdLog.Shared.Record("WARNING", "connection.unavailable", $"port={portName}; {error}");
                            nextConnectionAttempt = now + Stopwatch.Frequency / 2;
                            retryWait = TimeSpan.FromMilliseconds(500);
                        }
                        else
                        {
                            FpgaLcdLog.Shared.Record("INFO", "connection.attempt",
                                $"port={portName}; baud={baudRate}; ponowienie={_hasConnected || lastError.Length > 0}");
                            var logAttempt = lastAttemptLogged == 0
                                || Stopwatch.GetElapsedTime(lastAttemptLogged, now) >= TimeSpan.FromSeconds(30);
                            if (logAttempt)
                            {
                                RecordDiagnostic("connection.attempt", $"port={portName}; baud={baudRate}");
                                lastAttemptLogged = now;
                            }
                            try
                            {
                                port = new SerialPort(portName, baudRate, Parity.None, 8, StopBits.One)
                                {
                                    ReadTimeout = DeviceIdReadTimeoutMilliseconds,
                                    WriteTimeout = 1000
                                };
                                MonitorOperation("otwieranie", port.Open);
                            }
                            catch (Exception exception) when (baudRate == 3000000
                                && exception is IOException or UnauthorizedAccessException
                                    or InvalidOperationException or ArgumentException
                                    or System.ComponentModel.Win32Exception)
                            {
                                throw new InvalidOperationException(
                                    $"Nie można otworzyć portu wyświetlacza przy 3000000 baud; sterownik może nie obsługiwać tej prędkości. {exception.Message}",
                                    exception);
                            }
                            if (logAttempt) RecordDiagnostic("connection.identifying", $"port={portName}");
                            MonitorOperation("identyfikacja", () => VerifyDeviceIdentity(port));
                            lock (_sync)
                                if (_disposed) continue;
                            connectionVerified = true;
                            FpgaLcdLog.Shared.Record("INFO", _hasConnected ? "connection.restored" : "connection.connected",
                                $"port={portName}; baud={baudRate}; czas={Stopwatch.GetElapsedTime(now).TotalMilliseconds:F0} ms",
                                coalesce: false);
                            _hasConnected = true;
                            RecordDiagnostic("connection.connected", $"port={portName}; baud={baudRate}",
                                durationMilliseconds: Stopwatch.GetElapsedTime(now).TotalMilliseconds);
                            nextConnectionAttempt = 0;
                            nextHealthCheck = Stopwatch.GetTimestamp() + (long)(_healthCheckInterval.TotalSeconds * Stopwatch.Frequency);
                            lastAttemptLogged = 0;
                            suspendedDisplayCleared = false;
                            if (alertText is null) clearAlertRequested = true;
                            SetConnectionState(true);
                            RequestHdmiStateResend("połączenie FPGA");
                            lastSent = null;
                            lastSentFrequencyText = null;
                            lastSentColors = null;
                            lastSentFrequencyColor = null;
                            lastSentAlertText = null;
                            lastSentAlertColor = null;
                            lastSentAlertBlinking = null;
                            lastSpectrumConfiguration = null;
                            lastSpectrumEnabledSent = null;
                            lastSpectrumTransmittingState = null;
                            lastStatusFrameSent = null;
                            lastStatusSentTimestamp = 0;
                            ResetWaterfallState();
                        }
                    }

                    if (port is not null && connectionVerified && !shuttingDown
                        && Stopwatch.GetTimestamp() >= nextHealthCheck)
                    {
                        MonitorOperation("kontrola identyfikacji", () => VerifyDeviceIdentity(port));
                        nextHealthCheck = Stopwatch.GetTimestamp() + (long)(_healthCheckInterval.TotalSeconds * Stopwatch.Frequency);
                        RequestHdmiStateResend("okresowa kontrola identyfikacji");
                        SendHdmiState(port, force: false, allowShutdown: false, flush: false);
                        if (!suspended)
                        {
                            lastSent = null;
                            lastSentFrequencyText = null;
                            lastSentColors = null;
                            lastSentFrequencyColor = null;
                            lastSentAlertText = null;
                            lastSentAlertColor = null;
                            lastSentAlertBlinking = null;
                            if (alertText is null) clearAlertRequested = true;
                            lastSpectrumConfiguration = null;
                            lastSpectrumEnabledSent = null;
                            lastSpectrumTransmittingState = null;
                            lastStatusFrameSent = null;
                            lastStatusSentTimestamp = 0;
                            if (baudRate == 3000000 && waterfallConfiguration is not null)
                            {
                                if (lastWaterfallRange is { } range)
                                    WriteDisplay(port, SdrWaterfallPresenter.CreateScaleFrame(waterfallRangeId, range));
                                else if (spectrumTransmitting && txWaterfall is not null)
                                    WriteDisplay(port, FpgaWaterfallProtocol.CreateScaleFrame(waterfallRangeId, "", "", ""));
                                if (lastWaterfallOverlay is not null)
                                    WriteDisplay(port, lastWaterfallOverlay);
                                else if (spectrumTransmitting && txWaterfall is not null)
                                    WriteDisplay(port, FpgaWaterfallProtocol.CreateOverlayFrame(0, 0, 0, 0, 0));
                                resendDisplayMode = true;
                            }
                        }
                    }

                    if (port is not null && connectionVerified && !shuttingDown)
                        SendHdmiState(port, force: false, allowShutdown: false, flush: false);

                    if (port is not null && (clearDisplayPending || suspended && !suspendedDisplayCleared) && !shuttingDown)
                    {
                        var frame = port.BaudRate == 3000000
                            ? CreateClearAllFrame()
                            : CreateFrame(0x03, string.Empty);
                        MonitorOperation("czyszczenie", () =>
                        {
                            port.Write(frame, 0, frame.Length);
                            port.BaseStream.Flush();
                        }, frame);
                        suspendedDisplayCleared = true;
                        lock (_sync)
                        {
                            if (_displayGeneration == displayGeneration)
                                _clearDisplayPending = false;
                        }
                        continue;
                    }
                    if (port is not null && suspended && !shuttingDown)
                    {
                        if (lastError.Length > 0)
                        {
                            lastError = string.Empty;
                            PublishError(lastError);
                        }
                        _changed.WaitOne(TimeSpan.FromSeconds(2));
                        continue;
                    }
                    suspendedDisplayCleared = false;

                    if (port is not null && shuttingDown)
                    {
                        var frame = port.BaudRate == 3000000
                            ? CreateClearAllFrame()
                            : CreateFrame(0x03, string.Empty);
                        MonitorOperation("czyszczenie", () =>
                        {
                            port.Write(frame, 0, frame.Length);
                            port.BaseStream.Flush();
                        }, frame);
                        SendHdmiState(port, force: true, allowShutdown: true, flush: true);
                        break;
                    }
                    else if (port is not null && callsign is not null)
                    {
                        byte[]? frame;
                        var normalized = string.Empty;
                        try
                        {
                            normalized = NormalizeCallsign(callsign);
                            frame = CreateFrame(0x01, normalized);
                        }
                        catch (ArgumentException exception)
                        {
                            frame = null;
                            error = "Znak wyświetlacza musi mieć od 1 do 16 znaków: A-Z, 0-9, / lub -.";
                            FpgaLcdLog.Shared.Record("WARNING", "validation.callsign",
                                $"{error} wyjątek={exception.Message}");
                        }
                        if (frame is not null && lastSent != normalized)
                        {
                            WriteDisplay(port, frame);
                            lastSent = normalized;
                            lastSentColors = CallsignColors.White;
                        }
                        if (frame is not null && lastSentColors != colors)
                        {
                            var colorFrame = CreateColorFrame(normalized, colors);
                            WriteDisplay(port, colorFrame);
                            lastSentColors = colors;
                        }
                    }
                    else
                    {
                        lastSent = null;
                    }

                    var displayFrequency = frequencyText ?? (frequencyHz is int frequency
                        ? (frequency / 1_000_000m).ToString("0.000###", CultureInfo.InvariantCulture) + " MHz"
                        : null);
                    if (port is not null && !string.IsNullOrWhiteSpace(callsign)
                        && displayFrequency is not null && displayFrequency != lastSentFrequencyText)
                    {
                        var frame = CreateFrequencyTextFrame(displayFrequency);
                        WriteDisplay(port, frame);
                        lastSentFrequencyText = displayFrequency;
                    }
                    else if (port is null || displayFrequency is null)
                    {
                        lastSentFrequencyText = null;
                    }

                    if (port is not null && !string.IsNullOrWhiteSpace(callsign) && displayFrequency is not null
                        && lastSentFrequencyColor != frequencyColor)
                    {
                        var frame = CreateFrequencyColorFrame(frequencyColor);
                        WriteDisplay(port, frame);
                        lastSentFrequencyColor = frequencyColor;
                    }

                    if (port is not null && !shuttingDown && baudRate == 3000000)
                    {
                        var statusSettings = statusPanelSettings ?? new HdmiStatusPanelSettings();
                        var snapshot = statusPanelSnapshot ?? new HdmiStatusPanelSnapshot(
                            null, null, false, null, false, null, null, null, null,
                            null, null, null, null, null, null, null, null, null,
                            null, false, null, null);
                        var ids = statusSettings.ParameterIds is { Length: > 0 }
                            ? statusSettings.ParameterIds
                            : HdmiStatusPanelCatalog.DefaultIds.ToArray();
                        var fields = ids
                            .Select(HdmiStatusPanelCatalog.Find)
                            .Where(parameter => parameter is not null)
                            .Select(parameter => parameter!)
                            .Take(Math.Clamp(statusSettings.FieldCount, 1, 8))
                            .ToList();
                        var layout = HdmiStatusPanelLayout.Calculate(statusSettings, fields, snapshot);
                        if (layout.Valid)
                        {
                            var now = Stopwatch.GetTimestamp();
                            var comparisonFrame = HdmiStatusPanelProtocol.CreateFrame(
                                statusSettings.Enabled ? layout.Objects : Array.Empty<HdmiStatusTextObject>(),
                                statusSettings.Enabled,
                                0);
                            var changed = lastStatusFrameSent is null || !comparisonFrame.AsSpan().SequenceEqual(lastStatusFrameSent);
                            var pacingElapsed = Stopwatch.GetElapsedTime(lastStatusSentTimestamp, now);
                            if (changed || pacingElapsed >= TimeSpan.FromSeconds(2))
                            {
                                if (pacingElapsed >= TimeSpan.FromMilliseconds(100)
                                    || lastStatusSentTimestamp == 0)
                                {
                                    var frame = HdmiStatusPanelProtocol.CreateFrame(
                                        statusSettings.Enabled ? layout.Objects : Array.Empty<HdmiStatusTextObject>(),
                                        statusSettings.Enabled, statusSequence);
                                    WriteDisplay(port, frame);
                                    lastStatusFrameSent = comparisonFrame;
                                    lastStatusSentTimestamp = now;
                                    statusSequence = (ushort)((statusSequence + 1) & 0xFFFF);
                                }
                                else
                                {
                                    statusWait = TimeSpan.FromMilliseconds(100) - pacingElapsed;
                                }
                            }
                        }
                    }

                    if (port is not null && alertText is not null)
                    {
                        if (lastSentAlertText != alertText)
                        {
                            var frame = CreateAlertFrame(alertText);
                            WriteDisplay(port, frame);
                            lastSentAlertText = alertText;
                        }
                        if (lastSentAlertColor != alertColor || lastSentAlertBlinking != alertBlinking)
                        {
                            var frame = CreateAlertStyleFrame(alertColor, alertBlinking);
                            WriteDisplay(port, frame);
                            lastSentAlertColor = alertColor;
                            lastSentAlertBlinking = alertBlinking;
                        }
                    }
                    else if (port is not null && !shuttingDown && clearAlertRequested)
                    {
                        var frame = CreateClearAlertFrame();
                        WriteDisplay(port, frame);
                        lock (_sync)
                        {
                            if (_alertText is null) _clearAlertRequested = false;
                        }
                        lastSentAlertText = null;
                        lastSentAlertColor = null;
                        lastSentAlertBlinking = null;
                    }

                    var effectivePanelMode = HdmiBottomPanelMode.AudioSpectrum;
                    PendingWaterfallFrame? waterfallFrameToSend = null;
                    SdrWaterfallRange? waterfallLineRange = null;
                    uint waterfallLineRangeId = 0;
                    if (port is not null && !shuttingDown && baudRate == 3000000
                        && waterfallConfiguration is not null)
                    {
                        var now = Stopwatch.GetTimestamp();
                        var resumingWaterfallAfterTx = lastWaterfallTransmitting == true && !spectrumTransmitting;
                        if (lastWaterfallTransmitting != spectrumTransmitting)
                        {
                            if (lastWaterfallTransmitting is not null || spectrumTransmitting)
                            {
                                var clearFrame = FpgaWaterfallProtocol.CreateClearFrame();
                                WriteDisplay(port, clearFrame);
                                spectrumBytesSent += clearFrame.Length;
                                ResetWaterfallState();
                            }
                            lastWaterfallTransmitting = spectrumTransmitting;
                            if (spectrumTransmitting)
                            {
                                txWaterfall = new TxMatrixWaterfall();
                                waterfallRangeId = NextWaterfallRangeId();
                                var scaleFrame = FpgaWaterfallProtocol.CreateScaleFrame(waterfallRangeId, "", "", "");
                                WriteDisplay(port, scaleFrame);
                                var disabledOverlay = FpgaWaterfallProtocol.CreateOverlayFrame(0, 0, 0, 0, 0);
                                WriteDisplay(port, disabledOverlay);
                                spectrumBytesSent += scaleFrame.Length + disabledOverlay.Length;
                                waterfallLinesReadyTimestamp = now + Stopwatch.Frequency / 10;
                            }
                        }
                        var wantsWaterfall = !spectrumTransmitting
                            && waterfallConfiguration.Mode == HdmiBottomPanelMode.SdrWaterfall;
                        if (spectrumTransmitting)
                            effectivePanelMode = HdmiBottomPanelMode.SdrWaterfall;
                        var inputFrame = pendingWaterfallFrame;
                        SdrWaterfallRange? candidateRange = null;
                        var hasFreshSourceFrame = inputFrame is { } sourceFrame
                            && sourceFrame.Frame.FrequencyTrusted
                            && Stopwatch.GetElapsedTime(sourceFrame.Timestamp, now)
                                <= TimeSpan.FromMilliseconds(waterfallConfiguration.DataTimeoutMilliseconds);
                        if (wantsWaterfall
                            && hasFreshSourceFrame
                            && inputFrame is { } candidate
                            && waterfallConfiguration.ReceiveFrequencyHz is long receiveFrequencyHz
                            && candidate.Frame.FrequencyTrusted
                            && waterfallPresenter.TrySelectRange(candidate.Frame, receiveFrequencyHz,
                                waterfallConfiguration.WidthHz, out var selectedRange))
                        {
                            candidateRange = selectedRange;
                            waterfallInvalidSince = 0;
                            waterfallLossCleared = false;
                        }
                        var rangeTransition = wantsWaterfall && hasFreshSourceFrame
                            && waterfallConfiguration.ReceiveFrequencyHz is not null
                            && candidateRange is null;
                        if (wantsWaterfall && candidateRange is null)
                        {
                            if (waterfallInvalidSince == 0)
                            {
                                waterfallInvalidSince = rangeTransition ? now : inputFrame?.Timestamp ?? now;
                                waterfallSmoother.Reset();
                            }
                            pendingWaterfallRange = null;
                            pendingWaterfallRangeTimestamp = 0;
                        }

                        if (candidateRange is { } desiredRange)
                        {
                            if (lastWaterfallRange != desiredRange)
                            {
                                if (pendingWaterfallRange != desiredRange)
                                {
                                    pendingWaterfallRange = desiredRange;
                                    pendingWaterfallRangeTimestamp = resumingWaterfallAfterTx
                                        ? now - Stopwatch.Frequency / 10
                                        : now;
                                }
                                if (Stopwatch.GetElapsedTime(pendingWaterfallRangeTimestamp, now)
                                    >= TimeSpan.FromMilliseconds(100))
                                {
                                    waterfallRangeId = NextWaterfallRangeId();
                                    var scaleFrame = SdrWaterfallPresenter.CreateScaleFrame(
                                        waterfallRangeId, desiredRange);
                                    WriteDisplay(port, scaleFrame);
                                    spectrumBytesSent += scaleFrame.Length;
                                    lastWaterfallRange = desiredRange;
                                    pendingWaterfallRange = null;
                                    waterfallLinesReadyTimestamp = now + Stopwatch.Frequency / 10;
                                    lastWaterfallOverlay = null;
                                }
                            }
                            else
                            {
                                pendingWaterfallRange = null;
                                pendingWaterfallRangeTimestamp = 0;
                            }

                            if (lastWaterfallRange == desiredRange
                                && pendingWaterfallRange is null
                                && now >= waterfallLinesReadyTimestamp)
                            {
                                var overlayFrame = SdrWaterfallPresenter.CreateOverlayFrame(
                                    waterfallConfiguration, desiredRange);
                                if (lastWaterfallOverlay is null
                                    || !lastWaterfallOverlay.AsSpan().SequenceEqual(overlayFrame))
                                {
                                    WriteDisplay(port, overlayFrame);
                                    spectrumBytesSent += overlayFrame.Length;
                                    lastWaterfallOverlay = overlayFrame;
                                }
                                effectivePanelMode = HdmiBottomPanelMode.SdrWaterfall;
                            }
                            else
                            {
                                if (lastDisplayModeSent == HdmiBottomPanelMode.SdrWaterfall
                                    || (resumingWaterfallAfterTx && lastWaterfallRange == desiredRange))
                                    effectivePanelMode = HdmiBottomPanelMode.SdrWaterfall;
                                if (lastWaterfallOverlay is not null)
                                {
                                    var disabledOverlay = FpgaWaterfallProtocol.CreateOverlayFrame(0, 0, 0, 0, 0);
                                    if (!lastWaterfallOverlay.AsSpan().SequenceEqual(disabledOverlay))
                                    {
                                        WriteDisplay(port, disabledOverlay);
                                        spectrumBytesSent += disabledOverlay.Length;
                                        lastWaterfallOverlay = disabledOverlay;
                                    }
                                }
                            }
                        }
                        else if (wantsWaterfall && lastWaterfallOverlay is not null)
                        {
                            var disabledOverlay = FpgaWaterfallProtocol.CreateOverlayFrame(0, 0, 0, 0, 0);
                            if (!lastWaterfallOverlay.AsSpan().SequenceEqual(disabledOverlay))
                            {
                                WriteDisplay(port, disabledOverlay);
                                spectrumBytesSent += disabledOverlay.Length;
                                lastWaterfallOverlay = disabledOverlay;
                            }
                        }

                        if (wantsWaterfall && waterfallInvalidSince != 0)
                        {
                            var invalidFor = Stopwatch.GetElapsedTime(waterfallInvalidSince, now);
                            var timeout = TimeSpan.FromMilliseconds(WaterfallAudioFallbackMilliseconds);
                            var clearAfter = rangeTransition
                                ? timeout
                                : TimeSpan.FromMilliseconds(Math.Min(500,
                                    waterfallConfiguration.DataTimeoutMilliseconds));
                            if (!waterfallLossCleared && lastWaterfallRange is not null
                                && invalidFor >= clearAfter)
                            {
                                var noNewWaterfallFrame = false;
                                lock (_sync)
                                {
                                    var currentFrame = _pendingWaterfallFrame;
                                    noNewWaterfallFrame = Equals(_waterfallConfiguration, waterfallConfiguration)
                                        && (inputFrame is null
                                            ? currentFrame is null
                                            : currentFrame is { } latest
                                                && latest.Frame.StreamId == inputFrame.Value.Frame.StreamId
                                                && latest.Frame.SequenceNumber == inputFrame.Value.Frame.SequenceNumber);
                                }
                                if (noNewWaterfallFrame)
                                {
                                    var clearFrame = FpgaWaterfallProtocol.CreateClearFrame();
                                    WriteDisplay(port, clearFrame);
                                    spectrumBytesSent += clearFrame.Length;
                                    waterfallLossCleared = true;
                                }
                            }
                            if (lastDisplayModeSent == HdmiBottomPanelMode.SdrWaterfall
                                && invalidFor < timeout)
                                effectivePanelMode = HdmiBottomPanelMode.SdrWaterfall;
                        }

                        if (lastDisplayModeSent != effectivePanelMode || resendDisplayMode)
                        {
                            var modeChangeIsCurrent = false;
                            lock (_sync)
                            {
                                modeChangeIsCurrent = Equals(_waterfallConfiguration, waterfallConfiguration)
                                    && _spectrumTransmitting == spectrumTransmitting;
                                if (modeChangeIsCurrent && wantsWaterfall
                                    && effectivePanelMode == HdmiBottomPanelMode.AudioSpectrum)
                                {
                                    modeChangeIsCurrent = inputFrame is null
                                        ? _pendingWaterfallFrame is null
                                        : _pendingWaterfallFrame is { } latest
                                            && latest.Frame.StreamId == inputFrame.Value.Frame.StreamId
                                            && latest.Frame.SequenceNumber == inputFrame.Value.Frame.SequenceNumber;
                                }
                            }
                            if (modeChangeIsCurrent)
                            {
                                var modeFrame = FpgaWaterfallProtocol.CreateDisplayModeFrame(effectivePanelMode);
                                WriteDisplay(port, modeFrame);
                                spectrumBytesSent += modeFrame.Length;
                                lastDisplayModeSent = effectivePanelMode;
                                resendDisplayMode = false;
                            }
                            else
                            {
                                effectivePanelMode = lastDisplayModeSent ?? HdmiBottomPanelMode.AudioSpectrum;
                            }
                        }

                        if (spectrumTransmitting && txWaterfall is not null
                            && effectivePanelMode == HdmiBottomPanelMode.SdrWaterfall)
                        {
                            var interval = Stopwatch.Frequency / waterfallConfiguration.FramesPerSecond;
                            var readyAt = Math.Max(waterfallLinesReadyTimestamp,
                                lastWaterfallSentTimestamp == 0 ? 0 : lastWaterfallSentTimestamp + interval);
                            if (now >= readyAt)
                            {
                                bool stillTransmitting;
                                lock (_sync)
                                    stillTransmitting = _spectrumTransmitting;
                                if (stillTransmitting)
                                {
                                    txWaterfall.NextLine(waterfallSamples);
                                    var packet = FpgaWaterfallProtocol.CreateLineFrame(
                                        waterfallSequence++, waterfallRangeId, waterfallSamples);
                                    WriteDisplay(port, packet);
                                    spectrumBytesSent += packet.Length;
                                    lastWaterfallSentTimestamp = Stopwatch.GetTimestamp();
                                }
                            }
                            else
                            {
                                var wait = TimeSpan.FromSeconds((readyAt - now) / (double)Stopwatch.Frequency);
                                if (wait < spectrumWait)
                                    spectrumWait = wait;
                            }
                            if (spectrumWait > TimeSpan.FromSeconds(interval / (double)Stopwatch.Frequency))
                                spectrumWait = TimeSpan.FromSeconds(interval / (double)Stopwatch.Frequency);
                        }

                        if (effectivePanelMode == HdmiBottomPanelMode.SdrWaterfall
                            && candidateRange is { } currentWaterfallRange
                            && lastWaterfallRange == currentWaterfallRange
                            && pendingWaterfallRange is null
                            && now >= waterfallLinesReadyTimestamp
                            && inputFrame is { } line
                            && !spectrumTransmitting
                            && (!hasSentWaterfallFrame
                                || line.Frame.StreamId != lastWaterfallStreamId
                                || line.Frame.SequenceNumber != lastWaterfallSequence))
                        {
                            var frameInterval = Stopwatch.Frequency
                                / waterfallConfiguration.FramesPerSecond;
                            if (lastWaterfallSentTimestamp == 0
                                || now - lastWaterfallSentTimestamp >= frameInterval)
                            {
                                bool currentWaterfallFrame;
                                lock (_sync)
                                {
                                    currentWaterfallFrame = Equals(_waterfallConfiguration, waterfallConfiguration)
                                        && !_spectrumTransmitting
                                        && _pendingWaterfallFrame is { } current
                                        && current.Frame.StreamId == line.Frame.StreamId
                                        && current.Frame.SequenceNumber == line.Frame.SequenceNumber;
                                }
                                if (currentWaterfallFrame)
                                {
                                    waterfallFrameToSend = line;
                                    waterfallLineRange = currentWaterfallRange;
                                    waterfallLineRangeId = waterfallRangeId;
                                }
                            }
                            else
                            {
                                var wait = TimeSpan.FromSeconds(
                                    (frameInterval - (now - lastWaterfallSentTimestamp))
                                    / (double)Stopwatch.Frequency);
                                if (wait < spectrumWait)
                                    spectrumWait = wait;
                            }
                        }

                        var waterfallTimeoutTicks = Math.Max(1L,
                            (long)(WaterfallAudioFallbackMilliseconds * Stopwatch.Frequency / 1000d));
                        var waterfallAgeReference = waterfallInvalidSince != 0
                            ? waterfallInvalidSince
                            : inputFrame?.Timestamp ?? now;
                        if (wantsWaterfall
                            && (effectivePanelMode == HdmiBottomPanelMode.SdrWaterfall
                                || pendingWaterfallRange is not null
                                || waterfallInvalidSince == 0
                                || now - waterfallAgeReference < waterfallTimeoutTicks))
                        {
                            var elapsed = Math.Max(0, now - waterfallAgeReference);
                            var remaining = Math.Max(1L, waterfallTimeoutTicks - elapsed);
                            var wait = TimeSpan.FromSeconds(remaining / (double)Stopwatch.Frequency);
                            if (wait > TimeSpan.FromMilliseconds(50))
                                wait = TimeSpan.FromMilliseconds(50);
                            if (wait < spectrumWait)
                                spectrumWait = wait;
                        }
                    }

                    if (port is not null && !shuttingDown && spectrumConfiguration is not null)
                    {
                        var activeSpectrumConfiguration = spectrumConfiguration with
                        {
                            Enabled = spectrumConfiguration.Enabled
                                && effectivePanelMode == HdmiBottomPanelMode.AudioSpectrum
                        };
                        if (!Equals(lastSpectrumConfiguration, activeSpectrumConfiguration))
                        {
                            if (activeSpectrumConfiguration.Enabled && baudRate == 3000000)
                            {
                                foreach (var frame in FpgaSpectrumProtocol.CreateConfigurationFrames(activeSpectrumConfiguration))
                                {
                                    WriteDisplay(port, frame);
                                    spectrumBytesSent += frame.Length;
                                }
                                Trace.TraceInformation(
                                    $"FPGA spectrum configuration sent: range={activeSpectrumConfiguration.RangeLowHz}-{activeSpectrumConfiguration.RangeHighHz} Hz; "
                                    + $"filters refreshed; enabled={activeSpectrumConfiguration.Enabled}.");
                            }
                            lastSpectrumConfiguration = activeSpectrumConfiguration;
                        }

                        if (!activeSpectrumConfiguration.Enabled && lastSpectrumEnabledSent != false)
                        {
                            var frame = FpgaSpectrumProtocol.CreateAsciiFrame(0x0A, new byte[] { 0 });
                            WriteDisplay(port, frame);
                            spectrumBytesSent += frame.Length;
                            Trace.TraceInformation("FPGA spectrum visibility disabled.");
                        }
                        else if (activeSpectrumConfiguration.Enabled && lastSpectrumEnabledSent != true
                            && lastSpectrumConfiguration == activeSpectrumConfiguration)
                        {
                            Trace.TraceInformation("FPGA spectrum visibility enabled.");
                        }
                        lastSpectrumEnabledSent = activeSpectrumConfiguration.Enabled;

                        if (activeSpectrumConfiguration.Enabled && lastSpectrumTransmittingState != spectrumTransmitting)
                        {
                            Trace.TraceInformation(spectrumTransmitting
                                ? "FPGA spectrum transmission paused: radio is transmitting."
                                : "FPGA spectrum transmission resumed: radio is receiving.");
                            lastSpectrumTransmittingState = spectrumTransmitting;
                        }

                        if (activeSpectrumConfiguration.Enabled && baudRate == 3000000 && !spectrumTransmitting
                            && pendingSpectrumFrame is { } pending)
                        {
                            var now = Stopwatch.GetTimestamp();
                            if (Stopwatch.GetElapsedTime(pending.Timestamp, now) > TimeSpan.FromMilliseconds(500))
                            {
                                lock (_sync)
                                {
                                    if (_pendingSpectrumFrame is { } current && current.Timestamp == pending.Timestamp)
                                        DropPendingSpectrumFrame();
                                }
                            }
                            else
                            {
                                var frameInterval = Stopwatch.Frequency / FpgaSpectrumProtocol.DefaultFramesPerSecond;
                                var elapsedTicks = lastSpectrumSentTimestamp == 0
                                    ? frameInterval
                                    : now - lastSpectrumSentTimestamp;
                                if (elapsedTicks >= frameInterval)
                                {
                                    bool currentFrame;
                                    lock (_sync)
                                    {
                                        currentFrame = _spectrumConfigurationVersion == spectrumConfigurationVersion
                                            && _spectrumConfiguration?.Enabled == true
                                            && !_spectrumTransmitting
                                            && _pendingSpectrumFrame is { } current
                                            && current.Timestamp == pending.Timestamp
                                            && current.ConfigurationVersion == spectrumConfigurationVersion;
                                    }
                                    if (currentFrame)
                                    {
                                        var amplitudes = FpgaSpectrumProtocol.ResampleSpectrum(
                                            pending.Samples, pending.SampleRate,
                                            activeSpectrumConfiguration.RangeLowHz, activeSpectrumConfiguration.RangeHighHz);
                                        var packet = FpgaSpectrumProtocol.CreateSpectrumPacket(amplitudes, spectrumSequence);
                                        spectrumFramesGenerated++;
                                        WriteDisplay(port, packet);
                                        spectrumFramesSent++;
                                        spectrumBytesSent += packet.Length;
                                        spectrumSequence++;
                                        lastSpectrumSentTimestamp = Stopwatch.GetTimestamp();
                                        lock (_sync)
                                        {
                                            if (_pendingSpectrumFrame is { } current
                                                && current.Timestamp == pending.Timestamp)
                                                _pendingSpectrumFrame = null;
                                        }
                                    }

                                }
                                else
                                {
                                    spectrumWait = TimeSpan.FromSeconds(
                                        (frameInterval - elapsedTicks) / (double)Stopwatch.Frequency);
                                }
                            }

                        }

                        if (activeSpectrumConfiguration.Enabled && baudRate == 3000000)
                        {
                            var statsNow = Stopwatch.GetTimestamp();
                            var statsElapsed = Stopwatch.GetElapsedTime(spectrumStatsTimestamp, statsNow);
                            if (statsElapsed >= TimeSpan.FromSeconds(10))
                            {
                                var skipped = Interlocked.Read(ref _skippedSpectrumFrameCount);
                                Trace.TraceInformation(
                                    $"FPGA spectrum TX stats: generated={spectrumFramesGenerated}, sent={spectrumFramesSent}, "
                                    + $"skipped={skipped}, actualFps={(spectrumFramesSent - spectrumStatsFrameCount) / statsElapsed.TotalSeconds:0.0}, "
                                    + $"bytes={spectrumBytesSent}.");
                                spectrumStatsTimestamp = statsNow;
                                spectrumStatsFrameCount = spectrumFramesSent;
                            }
                        }
                    }

                    if (port is not null && waterfallFrameToSend is { } lineToSend
                        && waterfallLineRange is { } lineRange
                        && waterfallLevels is not null)
                    {
                        bool currentWaterfallFrame;
                        lock (_sync)
                        {
                            currentWaterfallFrame = Equals(_waterfallConfiguration, waterfallConfiguration)
                                && _waterfallConfiguration?.Mode == HdmiBottomPanelMode.SdrWaterfall
                                && !_spectrumTransmitting
                                && _pendingWaterfallFrame is { } current
                                && current.Frame.StreamId == lineToSend.Frame.StreamId
                                && current.Frame.SequenceNumber == lineToSend.Frame.SequenceNumber;
                        }
                        if (currentWaterfallFrame)
                        {
                            SdrWaterfallPresenter.Resample(lineToSend.Frame, lineRange,
                                waterfallLevels, waterfallSamples, lineToSend.IntensitySnapshot);
                            if (waterfallLevels.IsSdrConnect && waterfallConfiguration is not null)
                            {
                                var lineIdentity = unchecked((long)(
                                    ((ulong)lineToSend.Frame.StreamId << 32) | lineToSend.Frame.SequenceNumber));
                                waterfallSmoother.ProcessLine(
                                    waterfallSamples, ReadOnlySpan<bool>.Empty,
                                    lineRange.LowHz, lineRange.HighHz, lineToSend.Frame.StreamId, 0,
                                    lineIdentity, lineToSend.Timestamp, waterfallConfiguration.FramesPerSecond,
                                    waterfallConfiguration.FrequencySmoothingPercent,
                                    waterfallConfiguration.TemporalSmoothingPercent, commitLine: true);
                            }
                            else
                                waterfallSmoother.Reset();
                            var packet = FpgaWaterfallProtocol.CreateLineFrame(
                                waterfallSequence, waterfallLineRangeId, waterfallSamples);
                            WriteDisplay(port, packet);
                            spectrumBytesSent += packet.Length;
                            waterfallSequence++;
                            lastWaterfallSentTimestamp = Stopwatch.GetTimestamp();
                            lastWaterfallStreamId = lineToSend.Frame.StreamId;
                            lastWaterfallSequence = lineToSend.Frame.SequenceNumber;
                            hasSentWaterfallFrame = true;
                        }
                    }
                }
                catch (DisplayStateChangedException)
                {
                    continue;
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
                    or InvalidOperationException or InvalidDataException or SecurityException or TimeoutException
                    or ArgumentException)
                {
                    error = $"Błąd portu wyświetlacza: {exception.Message}";
                    if (connectionVerified)
                        FpgaLcdLog.Shared.Record("WARNING", "connection.lost",
                            $"port={port?.PortName}; przyczyna={exception.GetType().Name}: {exception.Message}");
                    FpgaLcdLog.Shared.Record("ERROR", "connection.failed",
                        $"port={portName}; baud={baudRate}; wyjątek={exception}",
                        "connection.failed|" + portName + "|" + exception.GetType().FullName + "|" + exception.Message);
                    if (error != lastError)
                        RecordDiagnostic("connection.failed", exception.ToString(), critical: true);
                    PublishError(error);
                    SetConnectionState(false);
                    ClosePort();
                    nextConnectionAttempt = Stopwatch.GetTimestamp() + Stopwatch.Frequency / 2;
                    retryWait = TimeSpan.FromMilliseconds(500);
                    suspendedDisplayCleared = false;
                    lastSent = null;
                    lastSentFrequencyText = null;
                    lastSentColors = null;
                    lastSentFrequencyColor = null;
                    lastSentAlertText = null;
                    lastSentAlertColor = null;
                    lastSentAlertBlinking = null;
                    lastSpectrumConfiguration = null;
                    lastSpectrumEnabledSent = null;
                    lastSpectrumTransmittingState = null;
                    lastStatusFrameSent = null;
                    lastStatusSentTimestamp = 0;
                    ResetWaterfallState();
                    lock (_sync)
                        DropPendingSpectrumFrame();
                }

                if (error != lastError)
                {
                    if (error.Length > 0)
                        RecordDiagnostic("connection.error", error, critical: true);
                    lastError = error;
                }
                PublishError(error);
                if (shuttingDown) break;
                var nextWait = statusWait < spectrumWait ? statusWait : spectrumWait;
                if (port is not null && connectionVerified && nextHealthCheck != 0)
                {
                    var remaining = Math.Max(0, nextHealthCheck - Stopwatch.GetTimestamp());
                    var healthWait = TimeSpan.FromSeconds(remaining / (double)Stopwatch.Frequency);
                    if (healthWait < nextWait) nextWait = healthWait;
                }
                if (!shuttingDown && hdmiAutoOffDeadline != 0)
                {
                    var remaining = hdmiAutoOffDeadline - _hdmiTimestamp();
                    var autoOffWait = remaining <= 0
                        ? TimeSpan.Zero
                        : TimeSpan.FromSeconds(remaining / (double)Stopwatch.Frequency);
                    if (autoOffWait < nextWait) nextWait = autoOffWait;
                }
                _changed.WaitOne(retryWait < nextWait ? retryWait : nextWait);
            }
        }
        finally
        {
            try { ClosePort(); }
            finally { SetConnectionState(false); }
        }
    }

    private void SetConnectionState(bool value)
    {
        lock (_monitorSync)
        {
            if (_connectionReported == value) return;
            _connectionReported = value;
            ConnectionStateChanged?.Invoke(value);
        }
    }

    private sealed class DisplayStateChangedException : Exception { }
    public void BeginShutdown()
    {
        lock (_sync)
        {
            if (_disposed) return;
            if (_hdmiAutoOffDeadline != 0)
                FpgaLcdLog.Shared.Record("INFO", "hdmi.countdown.cancelled",
                    "powód=zamykanie aplikacji");
            _hdmiAutoOffDeadline = 0;
            _disposed = true;
            if (_hdmiEnabled)
            {
                _hdmiEnabled = false;
                FpgaLcdLog.Shared.Record("INFO", "hdmi.requested_state",
                    "stan=OFF; powód=zamykanie aplikacji");
            }
            _hdmiCommandPending = true;
            _hdmiCommandReason = "zamykanie aplikacji";
            _changed.Set();
        }
    }

    public Task WaitForShutdownAsync(TimeSpan timeout) => _worker.WaitAsync(timeout);

    public void Dispose() => BeginShutdown();
}
