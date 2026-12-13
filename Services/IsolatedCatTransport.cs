using System;
using System.Collections.Generic;
using FTX1Control.Models;

namespace FTX1Control.Services;

internal sealed class IsolatedCatTransport : ICatSerialTransport
{
    private readonly object _sync = new();
    private readonly List<string> _writes = new();
    private string _input = string.Empty;
    private volatile bool _isOpen;

    public bool IsOpen => _isOpen;
    public int ReadTimeout => 1000;
    public event Action? DataReceived;

    public void Open() => _isOpen = true;
    public void Dispose() => _isOpen = false;
    public void Write(string frame)
    {
        lock (_sync) _writes.Add(frame);
    }

    public string ReadExisting()
    {
        lock (_sync)
        {
            var input = _input;
            _input = string.Empty;
            return input;
        }
    }

    internal void Inject(string frames)
    {
        if (!IsOpen) throw new InvalidOperationException("The simulated CAT transport is closed.");
        lock (_sync) _input += frames;
        DataReceived?.Invoke();
    }

    internal string[] GetWrites()
    {
        lock (_sync) return _writes.ToArray();
    }
}
