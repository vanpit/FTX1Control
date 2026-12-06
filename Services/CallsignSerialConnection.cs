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
    private static readonly byte[] ExpectedDeviceIdBytes = Encoding.ASCII.GetBytes(ExpectedDeviceId);

    private readonly object _sync = new();
    private readonly AutoResetEvent _changed = new(false);
    private readonly Task _worker;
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
    private FpgaSpectrumConfiguration? _spectrumConfiguration;
    private bool _spectrumTransmitting;
    private int _spectrumConfigurationVersion;
    private PendingSpectrumFrame? _pendingSpectrumFrame;
    private bool _disposed;

    private readonly record struct PendingSpectrumFrame(float[] Samples, int SampleRate, long Timestamp, int ConfigurationVersion);

    public event Action<string>? ErrorChanged;
    public event Action<bool>? ConnectionStateChanged;

    public CallsignSerialConnection() => _worker = Task.Run(Run);

    public void Update(string? portName, int baudRate, string? callsign, int? frequencyHz,
        CallsignColors? colors = null, FrequencyColor? frequencyColor = null, string? frequencyText = null,
        FpgaSpectrumConfiguration? spectrumConfiguration = null, bool isTransmitting = false)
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
            _changed.Set();
        }
    }

    public void SubmitSpectrum(float[] samples, int sampleRate, long timestamp)
    {
        lock (_sync)
        {
            if (_disposed || _spectrumConfiguration?.Enabled != true || _baudRate != 3000000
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

    private long _skippedSpectrumFrameCount;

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
            port.DiscardInBuffer();
            port.Write(request, 0, request.Length);

            byte[] response;
            try
            {
                response = ReadDeviceIdResponse(port);
            }
            catch (TimeoutException exception) when (attempt < DeviceIdAttempts)
            {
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
                throw new InvalidDataException("Nieprawidłowa odpowiedź identyfikacyjna terminala.");
            }

            if (response[^1] != CalculateCrc(response.AsSpan(1, response.Length - 2)))
            {
                throw new InvalidDataException("Nieprawidłowa suma kontrolna odpowiedzi identyfikacyjnej terminala.");
            }

            if (!response.AsSpan(4, ExpectedDeviceIdBytes.Length).SequenceEqual(ExpectedDeviceIdBytes))
            {
                var actualDeviceId = Encoding.ASCII.GetString(response, 4, ExpectedDeviceIdBytes.Length);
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
                throw new TimeoutException("Timed out while reading the terminal ID response.");
            }

            port.ReadTimeout = remainingMilliseconds;
            bytesRead += port.Read(response, bytesRead, response.Length - bytesRead);
        }

        return response;
    }

    private void Run()
    {
        SerialPort? port = null;
        bool isConnected = false;
        string? lastSent = null;
        string? lastSentFrequencyText = null;
        CallsignColors? lastSentColors = null;
        FrequencyColor? lastSentFrequencyColor = null;
        string? lastSentAlertText = null;
        FrequencyColor? lastSentAlertColor = null;
        bool? lastSentAlertBlinking = null;
        bool clearSent = false;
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
                bool resendRequested;
                bool spectrumTransmitting;
                FpgaSpectrumConfiguration? spectrumConfiguration;
                PendingSpectrumFrame? pendingSpectrumFrame;
                int spectrumConfigurationVersion;
                lock (_sync)
                {
                    shuttingDown = _disposed;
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
                    spectrumConfigurationVersion = _spectrumConfigurationVersion;
                }
                if (shuttingDown) clearSent = false;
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
                }

                string error = string.Empty;
                var spectrumWait = TimeSpan.FromSeconds(2);
                try
                {
                    if (port is not null && (!port.IsOpen || !string.Equals(portName, port.PortName, StringComparison.OrdinalIgnoreCase) || baudRate != port.BaudRate
                        || !SerialPort.GetPortNames().Contains(port.PortName, StringComparer.OrdinalIgnoreCase)))
                    {
                        port.Dispose();
                        port = null;
                        SetConnectionState(ref isConnected, false);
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
                        clearSent = false;
                    }

                    if (portName is not null && port is null)
                    {
                        if (!SerialPort.GetPortNames().Contains(portName, StringComparer.OrdinalIgnoreCase))
                        {
                            error = $"Port wyświetlacza jest niedostępny: {portName}";
                        }
                        else
                        {
                            try
                            {
                                port = new SerialPort(portName, baudRate, Parity.None, 8, StopBits.One)
                                {
                                    ReadTimeout = DeviceIdReadTimeoutMilliseconds,
                                    WriteTimeout = 1000
                                };
                                port.Open();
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
                            VerifyDeviceIdentity(port);
                            SetConnectionState(ref isConnected, true);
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
                            clearSent = false;
                        }
                    }

                    if (port is not null && shuttingDown)
                    {
                        if (!clearSent)
                        {
                            var frame = CreateFrame(0x03, string.Empty);
                            port.Write(frame, 0, frame.Length);
                            clearSent = true;
                            lastSentFrequencyColor = FrequencyColor.Default;
                        }
                        lastSent = null;
                        lastSentFrequencyText = null;
                        lastSentColors = null;
                    }
                    else if (port is not null && callsign is not null)
                    {
                        clearSent = false;
                        byte[]? frame;
                        var normalized = string.Empty;
                        try
                        {
                            normalized = NormalizeCallsign(callsign);
                            frame = CreateFrame(0x01, normalized);
                        }
                        catch (ArgumentException)
                        {
                            frame = null;
                            error = "Znak wyświetlacza musi mieć od 1 do 16 znaków: A-Z, 0-9, / lub -.";
                        }
                        if (frame is not null && lastSent != normalized)
                        {
                            port.Write(frame, 0, frame.Length);
                            lastSent = normalized;
                            lastSentColors = CallsignColors.White;
                        }
                        if (frame is not null && lastSentColors != colors)
                        {
                            var colorFrame = CreateColorFrame(normalized, colors);
                            port.Write(colorFrame, 0, colorFrame.Length);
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
                        port.Write(frame, 0, frame.Length);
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
                        port.Write(frame, 0, frame.Length);
                        lastSentFrequencyColor = frequencyColor;
                    }

                    if (port is not null && alertText is not null)
                    {
                        if (lastSentAlertText != alertText)
                        {
                            var frame = CreateAlertFrame(alertText);
                            port.Write(frame, 0, frame.Length);
                            lastSentAlertText = alertText;
                        }
                        if (lastSentAlertColor != alertColor || lastSentAlertBlinking != alertBlinking)
                        {
                            var frame = CreateAlertStyleFrame(alertColor, alertBlinking);
                            port.Write(frame, 0, frame.Length);
                            lastSentAlertColor = alertColor;
                            lastSentAlertBlinking = alertBlinking;
                        }
                    }
                    else if (port is not null && !shuttingDown && clearAlertRequested)
                    {
                        var frame = CreateClearAlertFrame();
                        port.Write(frame, 0, frame.Length);
                        lock (_sync)
                        {
                            if (_alertText is null) _clearAlertRequested = false;
                        }
                        lastSentAlertText = null;
                        lastSentAlertColor = null;
                        lastSentAlertBlinking = null;
                    }

                    if (port is not null && !shuttingDown && spectrumConfiguration is not null)
                    {
                        if (!Equals(lastSpectrumConfiguration, spectrumConfiguration))
                        {
                            if (spectrumConfiguration.Enabled && baudRate == 3000000)
                            {
                                foreach (var frame in FpgaSpectrumProtocol.CreateConfigurationFrames(spectrumConfiguration))
                                {
                                    port.Write(frame, 0, frame.Length);
                                    spectrumBytesSent += frame.Length;
                                }
                                Trace.TraceInformation(
                                    $"FPGA spectrum configuration sent: range={spectrumConfiguration.RangeLowHz}-{spectrumConfiguration.RangeHighHz} Hz; "
                                    + $"filters refreshed; enabled={spectrumConfiguration.Enabled}.");
                            }
                            lastSpectrumConfiguration = spectrumConfiguration;
                        }

                        if (!spectrumConfiguration.Enabled && lastSpectrumEnabledSent != false)
                        {
                            var frame = FpgaSpectrumProtocol.CreateAsciiFrame(0x0A, new byte[] { 0 });
                            port.Write(frame, 0, frame.Length);
                            spectrumBytesSent += frame.Length;
                            Trace.TraceInformation("FPGA spectrum visibility disabled.");
                        }
                        else if (spectrumConfiguration.Enabled && lastSpectrumEnabledSent != true
                            && lastSpectrumConfiguration == spectrumConfiguration)
                        {
                            Trace.TraceInformation("FPGA spectrum visibility enabled.");
                        }
                        lastSpectrumEnabledSent = spectrumConfiguration.Enabled;

                        if (spectrumConfiguration.Enabled && lastSpectrumTransmittingState != spectrumTransmitting)
                        {
                            Trace.TraceInformation(spectrumTransmitting
                                ? "FPGA spectrum transmission paused: radio is transmitting."
                                : "FPGA spectrum transmission resumed: radio is receiving.");
                            lastSpectrumTransmittingState = spectrumTransmitting;
                        }

                        if (spectrumConfiguration.Enabled && baudRate == 3000000 && !spectrumTransmitting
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
                                            spectrumConfiguration.RangeLowHz, spectrumConfiguration.RangeHighHz);
                                        var packet = FpgaSpectrumProtocol.CreateSpectrumPacket(amplitudes, spectrumSequence);
                                        spectrumFramesGenerated++;
                                        port.Write(packet, 0, packet.Length);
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

                        if (spectrumConfiguration.Enabled && baudRate == 3000000)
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
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
                    or InvalidOperationException or InvalidDataException or SecurityException or TimeoutException
                    or ArgumentException)
                {
                    error = $"Błąd portu wyświetlacza: {exception.Message}";
                    port?.Dispose();
                    port = null;
                    SetConnectionState(ref isConnected, false);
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
                    lock (_sync)
                        DropPendingSpectrumFrame();
                    clearSent = false;
                }

                if (error != lastError)
                {
                    if (error.Length > 0) Trace.TraceError(error);
                    lastError = error;
                    ErrorChanged?.Invoke(error);
                }
                if (shuttingDown) break;
                _changed.WaitOne(spectrumWait);
            }
        }
        finally
        {
            port?.Dispose();
            SetConnectionState(ref isConnected, false);
        }
    }

    private void SetConnectionState(ref bool isConnected, bool value)
    {
        if (isConnected == value) return;
        isConnected = value;
        ConnectionStateChanged?.Invoke(value);
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed) return;
            _disposed = true;
            _changed.Set();
        }
        _worker.GetAwaiter().GetResult();
        _changed.Dispose();
    }
}
