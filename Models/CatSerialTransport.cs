using System;
using System.IO.Ports;

namespace FTX1Control.Models;

internal interface ICatSerialTransport : IDisposable
{
    bool IsOpen { get; }
    int ReadTimeout { get; }
    event Action? DataReceived;
    void Open();
    string ReadExisting();
    void Write(string frame);
}

internal sealed class CatSerialTransport : ICatSerialTransport
{
    private readonly SerialPort _port;

    internal CatSerialTransport(string portName, int baudRate)
    {
        _port = new SerialPort(portName, baudRate, Parity.None, 8, StopBits.One)
        {
            Handshake = Handshake.None,
            DtrEnable = false,
            RtsEnable = false,
            ReadTimeout = 1000,
            WriteTimeout = 1000
        };
        _port.DataReceived += OnDataReceived;
    }

    public bool IsOpen => _port.IsOpen;
    public int ReadTimeout => _port.ReadTimeout;
    public event Action? DataReceived;
    public void Open() => _port.Open();
    public string ReadExisting() => _port.ReadExisting();
    public void Write(string frame) => _port.Write(frame);
    public void Dispose()
    {
        _port.DataReceived -= OnDataReceived;
        _port.Dispose();
    }

    private void OnDataReceived(object sender, SerialDataReceivedEventArgs args) => DataReceived?.Invoke();
}
