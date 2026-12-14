using System;
using System.Collections.Generic;
using FTX1Control.Models;

namespace FTX1Control.Services;

internal sealed class IsolatedCatTransport(bool scriptedConnection = false) : ICatSerialTransport
{
    private readonly object _sync = new();
    private readonly List<string> _writes = new();
    private string _input = string.Empty;
    private string _mainFrequency = "FA014074000;";
    private string _subFrequency = "FB007100000;";
    private volatile bool _isOpen;

    public bool IsOpen => _isOpen;
    public int ReadTimeout => 1000;
    public event Action? DataReceived;
    internal string? SuppressedResponseFor { get; set; }
    internal Func<string, string?>? ResponseOverride { get; set; }

    public void Open() => _isOpen = true;
    public void Dispose() => _isOpen = false;
    public void Write(string frame)
    {
        string? response;
        lock (_sync)
        {
            _writes.Add(frame);
            if (!scriptedConnection) return;
            if (frame == SuppressedResponseFor) return;
            response = ResponseOverride?.Invoke(frame) ?? frame switch
            {
                "ID;" => "ID0840;",
                "MS;" => "MS00;",
                "RI0;" => "RI00000000;",
                "FA;" => _mainFrequency,
                "FB;" => _subFrequency,
                "FT;" => "FT0;",
                "MD0;" => "MD02;",
                "MD1;" => "MD17;",
                "VM0;" => "VM000;",
                "VM1;" => "VM100;",
                "AG0;" => "AG0000;",
                "AG1;" => "AG1000;",
                "ST;" => "ST0;",
                "AI1;" or "AI0;" => null,
                _ when frame.Length == 12 && (frame.StartsWith("FA", StringComparison.Ordinal)
                    || frame.StartsWith("FB", StringComparison.Ordinal)) && frame[^1] == ';'
                    && int.TryParse(frame.AsSpan(2, 9), out _) => null,
                _ => "?;"
            };
        }
        if (response is not null) Inject(response);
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
        lock (_sync)
        {
            if (scriptedConnection)
            {
                foreach (var frame in frames.Split(';'))
                {
                    if (frame.Length != 11 || !int.TryParse(frame.AsSpan(2, 9), out _)) continue;
                    if (frame.StartsWith("FA", StringComparison.Ordinal)) _mainFrequency = frame + ";";
                    else if (frame.StartsWith("FB", StringComparison.Ordinal)) _subFrequency = frame + ";";
                }
            }
            _input += frames;
        }
        DataReceived?.Invoke();
    }

    internal string[] GetWrites()
    {
        lock (_sync) return _writes.ToArray();
    }
}
