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
    private string? _callsign;
    private int? _frequencyHz;
    private bool _resendRequested;
    private bool _disposed;

    public event Action<string>? ErrorChanged;
    public event Action<bool>? ConnectionStateChanged;

    public CallsignSerialConnection() => _worker = Task.Run(Run);

    public void Update(string? portName, int baudRate, string? callsign, int? frequencyHz)
    {
        lock (_sync)
        {
            if (_disposed) return;
            _portName = portName;
            _baudRate = baudRate;
            _callsign = callsign;
            _frequencyHz = frequencyHz;
            _changed.Set();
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

    internal static byte[] CreateFrame(string callsign)
    {
        var text = callsign.Trim().ToUpperInvariant();
        if (text.Length is < 1 or > 16 || text.Any(c =>
            !((c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') || c is '/' or '-')))
        {
            throw new ArgumentException("Callsign must contain 1–16 ASCII letters, digits, / or -.", nameof(callsign));
        }

        return CreateFrame(0x01, text);
    }

    internal static byte[] CreateFrequencyFrame(int frequencyHz)
    {
        if (frequencyHz < 0) throw new ArgumentOutOfRangeException(nameof(frequencyHz));
        var text = (frequencyHz / 1_000_000m).ToString("0.000###", CultureInfo.InvariantCulture) + " MHz";
        return CreateFrame(0x02, text);
    }

    internal static byte[] CreateDeviceIdRequestFrame() => CreateFrame(0x04, string.Empty);

    private static byte[] CreateFrame(byte command, string text)
    {
        var payload = Encoding.ASCII.GetBytes(text);
        var frame = new byte[payload.Length + 5];
        frame[0] = 0xA5;
        frame[1] = 0x01;
        frame[2] = command;
        frame[3] = (byte)payload.Length;
        payload.CopyTo(frame, 4);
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
        int? lastSentFrequencyHz = null;
        bool clearSent = false;
        string lastError = string.Empty;
        try
        {
            while (true)
            {
                string? portName;
                string? callsign;
                int? frequencyHz;
                int baudRate;
                bool shuttingDown;
                bool resendRequested;
                lock (_sync)
                {
                    shuttingDown = _disposed;
                    portName = _portName;
                    baudRate = _baudRate;
                    callsign = shuttingDown ? null : _callsign;
                    frequencyHz = shuttingDown ? null : _frequencyHz;
                    resendRequested = _resendRequested;
                    _resendRequested = false;
                }
                if (shuttingDown) clearSent = false;
                if (resendRequested)
                {
                    lastSent = null;
                    lastSentFrequencyHz = null;
                }

                string error = string.Empty;
                try
                {
                    if (port is not null && (!port.IsOpen || !string.Equals(portName, port.PortName, StringComparison.OrdinalIgnoreCase) || baudRate != port.BaudRate
                        || !SerialPort.GetPortNames().Contains(port.PortName, StringComparer.OrdinalIgnoreCase)))
                    {
                        port.Dispose();
                        port = null;
                        SetConnectionState(ref isConnected, false);
                        lastSent = null;
                        lastSentFrequencyHz = null;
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
                            port = new SerialPort(portName, baudRate, Parity.None, 8, StopBits.One)
                            {
                                ReadTimeout = DeviceIdReadTimeoutMilliseconds,
                                WriteTimeout = 1000
                            };
                            port.Open();
                            VerifyDeviceIdentity(port);
                            SetConnectionState(ref isConnected, true);
                            lastSent = null;
                            lastSentFrequencyHz = null;
                            clearSent = false;
                        }
                    }

                    if (port is not null && string.IsNullOrWhiteSpace(callsign))
                    {
                        if (!clearSent)
                        {
                            var frame = CreateFrame(0x03, string.Empty);
                            port.Write(frame, 0, frame.Length);
                            clearSent = true;
                        }
                        lastSent = null;
                        lastSentFrequencyHz = null;
                    }
                    else if (port is not null && callsign is not null)
                    {
                        clearSent = false;
                        byte[]? frame;
                        try
                        {
                            frame = CreateFrame(callsign);
                        }
                        catch (ArgumentException)
                        {
                            frame = null;
                            error = "Znak wyświetlacza musi mieć od 1 do 16 znaków: A-Z, 0-9, / lub -.";
                        }
                        var normalized = callsign.Trim().ToUpperInvariant();
                        if (frame is not null && lastSent != normalized)
                        {
                            port.Write(frame, 0, frame.Length);
                            lastSent = normalized;
                        }
                    }
                    else
                    {
                        lastSent = null;
                    }

                    if (port is not null && !string.IsNullOrWhiteSpace(callsign)
                        && frequencyHz is int frequency && frequency != lastSentFrequencyHz)
                    {
                        var frame = CreateFrequencyFrame(frequency);
                        port.Write(frame, 0, frame.Length);
                        lastSentFrequencyHz = frequency;
                    }
                    else if (port is null || frequencyHz is null)
                    {
                        lastSentFrequencyHz = null;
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
                    lastSentFrequencyHz = null;
                    clearSent = false;
                }

                if (error != lastError)
                {
                    if (error.Length > 0) Trace.TraceError(error);
                    lastError = error;
                    ErrorChanged?.Invoke(error);
                }
                if (shuttingDown) break;
                _changed.WaitOne(TimeSpan.FromSeconds(2));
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
