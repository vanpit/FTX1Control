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
    private readonly object _sync = new();
    private readonly AutoResetEvent _changed = new(false);
    private readonly Task _worker;
    private string? _portName;
    private int _baudRate = 115200;
    private string? _callsign;
    private int? _frequencyHz;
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

    private static byte[] CreateFrame(byte command, string text)
    {
        var payload = Encoding.ASCII.GetBytes(text);
        var frame = new byte[payload.Length + 5];
        frame[0] = 0xA5;
        frame[1] = 0x01;
        frame[2] = command;
        frame[3] = (byte)payload.Length;
        payload.CopyTo(frame, 4);
        byte crc = 0;
        for (var i = 1; i < frame.Length - 1; i++)
        {
            crc ^= frame[i];
            for (var bit = 0; bit < 8; bit++)
                crc = (byte)((crc & 0x80) != 0 ? (crc << 1) ^ 0x07 : crc << 1);
        }
        frame[^1] = crc;
        return frame;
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
                lock (_sync)
                {
                    shuttingDown = _disposed;
                    portName = _portName;
                    baudRate = _baudRate;
                    callsign = shuttingDown ? null : _callsign;
                    frequencyHz = shuttingDown ? null : _frequencyHz;
                }
                if (shuttingDown) clearSent = false;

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
                            port = new SerialPort(portName, baudRate, Parity.None, 8, StopBits.One) { WriteTimeout = 1000 };
                            port.Open();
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
                    or InvalidOperationException or SecurityException or TimeoutException or ArgumentException)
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
