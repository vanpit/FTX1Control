using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.ComponentModel;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace FTX1Control.Services;

public sealed record AudioInputDeviceOption(string Id, string Name);

internal enum AudioCaptureState
{
    NotConfigured,
    Initializing,
    Active,
    DeviceUnavailable,
    CaptureError,
    Stopped
}

internal sealed class AudioSpectrumService : IDisposable
{
    public const int FFTSize = 4096;
    private readonly object _gate = new();
    private readonly float[] _fftInput = new float[FFTSize];
    private readonly float[] _fftOutput = new float[FFTSize * 2];
    private readonly float[] _window = new float[FFTSize];
    private readonly float[] _smoothed = new float[FFTSize / 2];
    private readonly RingBuffer<float> _ring = new(FFTSize * 2);
    private WasapiCapture? _capture;
    private string? _deviceId;
    private int _channels = 1;
    private int _sampleRate = 48000;
    private bool _disposed;
    private AudioCaptureState _state = AudioCaptureState.NotConfigured;

    public event Action<float[], int>? SpectrumUpdated;
    public event Action<string>? ErrorChanged;

    public AudioSpectrumService()
    {
        for (var i = 0; i < FFTSize; i++)
            _window[i] = 0.5f - 0.5f * (float)Math.Cos(2 * Math.PI * i / (FFTSize - 1));
    }

    public static IReadOnlyList<AudioInputDeviceOption> EnumerateDevices()
    {
        if (!OperatingSystem.IsWindows())
            return Array.Empty<AudioInputDeviceOption>();

        var devices = new List<AudioInputDeviceOption>();
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            foreach (var device in enumerator.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active))
                devices.Add(new AudioInputDeviceOption(device.ID, device.FriendlyName));
        }
        catch (Exception exception) when (exception is InvalidOperationException or Win32Exception)
        {
            Trace.TraceError($"Unable to enumerate audio capture devices: {exception}");
        }
        return devices;
    }

    public void SetDevice(string? deviceId)
    {
        lock (_gate)
        {
            if (string.Equals(_deviceId, deviceId, StringComparison.Ordinal))
                return;
            StopCapture();
            _deviceId = deviceId;
            if (!string.IsNullOrWhiteSpace(deviceId))
                StartCapture(deviceId);
            else
                SetState(AudioCaptureState.NotConfigured, "No audio input device configured.");
        }
    }

    private void StartCapture(string deviceId)
    {
        try
        {
            SetState(AudioCaptureState.Initializing, "Initializing audio input.");
            using var enumerator = new MMDeviceEnumerator();
            var device = enumerator.GetDevice(deviceId);
            _capture = new WasapiCapture(device);
            _capture.DataAvailable += OnDataAvailable;
            _capture.RecordingStopped += OnRecordingStopped;
            _channels = Math.Max(1, _capture.WaveFormat.Channels);
            _sampleRate = _capture.WaveFormat.SampleRate;
            _capture.StartRecording();
            SetState(AudioCaptureState.Active,
                $"Audio capture active: {_sampleRate} Hz, {_channels} channel(s), device={deviceId}");
            ErrorChanged?.Invoke(string.Empty);
        }
        catch (Exception exception) when (exception is IOException or InvalidOperationException or UnauthorizedAccessException or Win32Exception)
        {
            StopCapture();
            Trace.TraceError($"Unable to start audio capture: {exception}");
            SetState(AudioCaptureState.DeviceUnavailable,
                $"Audio input unavailable: {exception.Message}");
            ErrorChanged?.Invoke(exception.Message);
        }
    }

    private void OnRecordingStopped(object? sender, StoppedEventArgs e)
    {
        if (e.Exception is not null)
        {
            Trace.TraceError($"Audio capture stopped: {e.Exception}");
            SetState(AudioCaptureState.CaptureError, $"Capture stopped: {e.Exception.Message}");
            ErrorChanged?.Invoke(e.Exception.Message);
        }
    }

    private void OnDataAvailable(object? sender, WaveInEventArgs e)
    {
        if (_disposed || e.BytesRecorded == 0)
            return;

        var format = _capture?.WaveFormat;
        if (format is { Encoding: WaveFormatEncoding.IeeeFloat })
        {
            var floatChannels = Math.Max(1, format.Channels);
            var sampleCount = e.BytesRecorded / 4;
            if (floatChannels == 1)
            {
                for (var i = 0; i < sampleCount; i++)
                    _ring.Add(BitConverter.ToSingle(e.Buffer, i * 4));
            }
            else
            {
                for (var i = 0; i + floatChannels <= sampleCount; i += floatChannels)
                {
                    var sum = 0f;
                    for (var channel = 0; channel < floatChannels; channel++)
                        sum += BitConverter.ToSingle(e.Buffer, (i + channel) * 4);
                    _ring.Add(sum / floatChannels);
                }
            }
        }
        else
        {
            var bits = format?.BitsPerSample ?? 16;
            var bytesPerSample = Math.Max(2, bits / 8);
            var frameBytes = bytesPerSample * _channels;
            for (var offset = 0; offset + frameBytes <= e.BytesRecorded; offset += frameBytes)
            {
                var sum = 0f;
                for (var channel = 0; channel < _channels; channel++)
                {
                    var index = offset + channel * bytesPerSample;
                    if (bytesPerSample == 2)
                        sum += BitConverter.ToInt16(e.Buffer, index) / 32768f;
                    else if (bytesPerSample == 3)
                    {
                        var value = e.Buffer[index]
                            | (e.Buffer[index + 1] << 8)
                            | (e.Buffer[index + 2] << 16);
                        if ((value & 0x800000) != 0)
                            value |= unchecked((int)0xff000000);
                        sum += value / 8388608f;
                    }
                    else
                        sum += BitConverter.ToInt32(e.Buffer, index) / 2147483648f;
                }
                _ring.Add(sum / _channels);
            }
        }

        if (_ring.Count < FFTSize)
            return;

        _ring.CopyLatest(_fftInput, FFTSize);
        ComputeSpectrum();
    }

    private void ComputeSpectrum()
    {
        Array.Clear(_fftOutput, 0, _fftOutput.Length);
        for (var i = 0; i < FFTSize; i++)
            _fftOutput[2 * i] = _fftInput[i] * _window[i];

        var spectrum = new float[FFTSize / 2];
        FFT(_fftOutput);
        for (var i = 0; i < spectrum.Length; i++)
        {
            var real = _fftOutput[2 * i];
            var imag = _fftOutput[2 * i + 1];
            var magnitude = (float)Math.Sqrt(real * real + imag * imag) / FFTSize;
            var db = 20f * (float)Math.Log10(Math.Max(magnitude, 0.00001f));
            db = Math.Clamp(db, -100f, 0f);
            _smoothed[i] = _smoothed[i] * 0.72f + db * 0.28f;
            spectrum[i] = _smoothed[i];
        }
        SpectrumUpdated?.Invoke(spectrum, _sampleRate);
    }

    private static void FFT(float[] a)
    {
        var points = a.Length / 2;
        var j = 0;
        for (var i = 1; i < points; i++)
        {
            var bit = points / 2;
            while ((j & bit) != 0)
            {
                j ^= bit;
                bit >>= 1;
            }
            j ^= bit;
            if (i < j)
            {
                (a[2 * i], a[2 * j]) = (a[2 * j], a[2 * i]);
                (a[2 * i + 1], a[2 * j + 1]) = (a[2 * j + 1], a[2 * i + 1]);
            }
        }

        for (var length = 2; length <= points; length <<= 1)
        {
            var angle = -2 * Math.PI / length;
            var wLengthReal = (float)Math.Cos(angle);
            var wLengthImag = (float)Math.Sin(angle);
            for (var i = 0; i < points; i += length)
            {
                var wReal = 1f;
                var wImag = 0f;
                for (var k = 0; k < length / 2; k++)
                {
                    var evenIndex = 2 * (i + k);
                    var oddIndex = 2 * (i + k + length / 2);
                    var oddReal = a[oddIndex] * wReal - a[oddIndex + 1] * wImag;
                    var oddImag = a[oddIndex] * wImag + a[oddIndex + 1] * wReal;
                    var evenReal = a[evenIndex];
                    var evenImag = a[evenIndex + 1];
                    a[evenIndex] = evenReal + oddReal;
                    a[evenIndex + 1] = evenImag + oddImag;
                    a[oddIndex] = evenReal - oddReal;
                    a[oddIndex + 1] = evenImag - oddImag;
                    wReal = wLengthReal * wReal - wLengthImag * wImag;
                    wImag = wLengthReal * wImag + wLengthImag * wReal;
                }
            }
        }
    }

    private void SetState(AudioCaptureState state, string message)
    {
        _state = state;
        Trace.TraceInformation($"AudioSpectrum: state={state}; {message}");
        if (state is AudioCaptureState.DeviceUnavailable or AudioCaptureState.CaptureError)
            ErrorChanged?.Invoke(message);
    }

    private void StopCapture()
    {
        if (_capture is null)
        {
            SetState(string.IsNullOrWhiteSpace(_deviceId)
                ? AudioCaptureState.NotConfigured
                : AudioCaptureState.Stopped, "Audio capture stopped.");
            return;
        }
        _capture.DataAvailable -= OnDataAvailable;
        _capture.RecordingStopped -= OnRecordingStopped;
        _capture.StopRecording();
        _capture.Dispose();
        _capture = null;
        SetState(AudioCaptureState.Stopped, "Audio capture stopped.");
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            StopCapture();
        }
    }

    private sealed class RingBuffer<T>
    {
        private readonly T[] _data;
        private int _count;
        private int _head;

        public RingBuffer(int capacity) => _data = new T[capacity];
        public int Count => _count;

        public void Add(T value)
        {
            _data[_head] = value;
            _head = (_head + 1) % _data.Length;
            if (_count < _data.Length)
                _count++;
        }

        public void CopyLatest(T[] destination, int count)
        {
            var start = (_head - count + _data.Length) % _data.Length;
            for (var i = 0; i < count; i++)
                destination[i] = _data[(start + i) % _data.Length];
        }
    }
}
