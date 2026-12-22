using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace System.IO.Ports;

public enum Parity { None }
public enum StopBits { One }
public enum Handshake { None }
public delegate void SerialDataReceivedEventHandler(object sender, SerialDataReceivedEventArgs args);
public sealed class SerialDataReceivedEventArgs : EventArgs;

public sealed class SerialPort : IDisposable
{
    private readonly object _gate = new();
    private readonly List<string> _writes = new();
    private string _input = string.Empty;
    private readonly Queue<byte> _byteInput = new();

    public SerialPort(string name, int rate, Parity parity, int bits, StopBits stopBits)
    {
        PortName = name;
        BaudRate = rate;
        Parity = parity;
        DataBits = bits;
        StopBits = stopBits;
        BaseStream = new RecordingStream(() => LifecycleEvent?.Invoke("flush"));
        Last = this;
    }
    public static SerialPort Last { get; private set; } = null!;
    public static string[] AvailablePorts { get; set; } = Array.Empty<string>();
    public static int? RejectedBaudRate { get; set; }
    public static byte[]? DeviceIdResponse { get; set; } =
        new byte[] { 0xA5, 0x01, 0x84, 0x14, 0x54, 0x41, 0x4E, 0x47, 0x2D, 0x48, 0x44, 0x4D, 0x49, 0x2D, 0x52, 0x41, 0x44, 0x49, 0x4F, 0x2D, 0x54, 0x45, 0x52, 0x4D, 0xD0 };
    public static string[] GetPortNames() => AvailablePorts;
    public string PortName { get; }
    public int BaudRate { get; }
    public Parity Parity { get; }
    public int DataBits { get; }
    public StopBits StopBits { get; }
    public Handshake Handshake { get; set; }
    public bool DtrEnable { get; set; }
    public bool RtsEnable { get; set; }
    public int ReadTimeout { get; set; }
    public int WriteTimeout { get; set; }
    public Stream BaseStream { get; }
    public bool IsOpen { get; private set; }
    public Action<string>? AfterWrite { get; set; }
    public Action<string, string>? TraceEvent { get; set; }
    public Action<byte[]>? BeforeByteWrite { get; set; }
    public Action<string>? LifecycleEvent { get; set; }
    private readonly List<byte[]> _byteWrites = new();
    public byte[][] ByteWrites
    {
        get
        {
            lock (_gate)
                return _byteWrites.Where(frame => frame.Length < 5
                    || frame[0] != 0xA5 || frame[2] != 0x15).ToArray();
        }
    }
    public byte[][] AllByteWrites
    {
        get { lock (_gate) return _byteWrites.ToArray(); }
    }
    public event SerialDataReceivedEventHandler? DataReceived;

    public void Open()
    {
        if (BaudRate == RejectedBaudRate)
            throw new ArgumentOutOfRangeException(nameof(BaudRate), "The driver rejected this baud rate.");
        IsOpen = true;
    }
    public void Dispose()
    {
        LifecycleEvent?.Invoke("close");
        IsOpen = false;
        BaseStream.Dispose();
    }

    public void Write(string value)
    {
        lock (_gate)
        {
            _writes.Add(value);
            TraceEvent?.Invoke("write", value);
        }
        AfterWrite?.Invoke(value);
    }

    public void Write(byte[] buffer, int offset, int count)
    {
        var bytes = new byte[count];
        Array.Copy(buffer, offset, bytes, 0, count);
        BeforeByteWrite?.Invoke(bytes);
        lock (_gate)
        {
            _byteWrites.Add(bytes);
        }
        LifecycleEvent?.Invoke("write");

        if (bytes.SequenceEqual(new byte[] { 0xA5, 0x01, 0x04, 0x00, 0x3F })
            && DeviceIdResponse is byte[] response)
        {
            Inject(response);
        }
    }

    sealed class RecordingStream(Action onFlush) : MemoryStream
    {
        public override void Flush()
        {
            onFlush();
            base.Flush();
        }
    }

    public void LoseConnection() => IsOpen = false;

    public void DiscardInBuffer()
    {
        lock (_gate) _byteInput.Clear();
    }

    public int Read(byte[] buffer, int offset, int count)
    {
        lock (_gate)
        {
            while (_byteInput.Count == 0)
            {
                if (!Monitor.Wait(_gate, ReadTimeout)) throw new TimeoutException();
            }

            var bytesRead = Math.Min(count, _byteInput.Count);
            for (var i = 0; i < bytesRead; i++) buffer[offset + i] = _byteInput.Dequeue();
            return bytesRead;
        }
    }

    private void Inject(byte[] bytes)
    {
        lock (_gate)
        {
            foreach (var value in bytes) _byteInput.Enqueue(value);
            Monitor.PulseAll(_gate);
        }
    }

    public string[] Writes
    {
        get { lock (_gate) return _writes.ToArray(); }
    }

    public string ReadExisting()
    {
        lock (_gate)
        {
            var value = _input;
            _input = string.Empty;
            return value;
        }
    }

    public string ReadTo(string separator)
    {
        lock (_gate)
        {
            while (!_input.Contains(separator))
            {
                if (!Monitor.Wait(_gate, ReadTimeout))
                {
                    throw new TimeoutException();
                }
            }

            var index = _input.IndexOf(separator, StringComparison.Ordinal);
            var value = _input[..index];
            _input = _input[(index + separator.Length)..];
            return value;
        }
    }

    public Task Inject(string value)
    {
        lock (_gate)
        {
            TraceEvent?.Invoke("inject", value);
            _input += value;
            Monitor.PulseAll(_gate);
        }

        return Task.Run(() => DataReceived?.Invoke(this, new SerialDataReceivedEventArgs()));
    }
}
