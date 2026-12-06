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

internal readonly record struct AudioCaptureSnapshot(
    AudioCaptureState State,
    long LastPcmTimestamp,
    long LastFftTimestamp,
    long SessionStartedTimestamp,
    long SessionId);

internal readonly record struct AudioCapturePresentation(
    string Status,
    TimeSpan PcmAge,
    TimeSpan FftAge,
    double SpectrumOpacity);

internal sealed class AudioSpectrumService : IDisposable
{
    public const int FFTSize = 4096;
    internal static readonly TimeSpan MissingPcmThreshold = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan ReconnectWithoutPcmThreshold = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan ReconnectRetryInterval = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan FullSpectrumFreshness = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan SpectrumFadeDuration = TimeSpan.FromSeconds(2);
    private readonly object _gate = new();
    private readonly object _analysisGate = new();
    private readonly Timer _reconnectTimer;
    private readonly float[] _fftInput = new float[FFTSize];
    private readonly float[] _fftOutput = new float[FFTSize * 2];
    private readonly float[] _window = new float[FFTSize];
    private readonly float[] _smoothed = new float[FFTSize / 2];
    private readonly RingBuffer<float> _ring = new(FFTSize * 2);
    private readonly SpectrumGainProcessor _spectrumGainProcessor = new();
    private SpectrumGainConfiguration _spectrumGainConfiguration = new();
    private WasapiCapture? _capture;
    private string? _deviceId;
    private string _deviceName = string.Empty;
    private string _formatName = "unknown";
    private int _channels = 1;
    private int _sampleRate = 48000;
    private int _selectedChannel;
    private volatile bool _disposed;
    private AudioCaptureState _state = AudioCaptureState.NotConfigured;
    private long _lastPcmTimestamp;
    private long _lastFftTimestamp;
    private long _sessionStartedTimestamp;
    private long _sessionId;
    private long _lastProcessingDelayLogTimestamp;
    private long _lastReconnectTimestamp;
    private long _lastStateLogTimestamp;
    private long _lastCaptureFailureLogTimestamp;
    private long _lastBufferResetLogTimestamp;
    private long _bufferResetCount;

    public event Action<float[], int>? SpectrumUpdated;
    public event Action<AudioCaptureState, string>? StateChanged;
    public event Action<int>? AvailableChannelsChanged;

    internal void SetSpectrumGain(SpectrumGainMode mode, int manualGainDb, int autoMaxGainDb) =>
        Volatile.Write(ref _spectrumGainConfiguration,
            new SpectrumGainConfiguration(mode, manualGainDb, autoMaxGainDb));

    public AudioCaptureSnapshot GetSnapshot() => new(
        _state,
        Interlocked.Read(ref _lastPcmTimestamp),
        Interlocked.Read(ref _lastFftTimestamp),
        Interlocked.Read(ref _sessionStartedTimestamp),
        Interlocked.Read(ref _sessionId));

    internal static AudioCapturePresentation EvaluatePresentation(
        AudioCaptureSnapshot snapshot, long nowTimestamp)
    {
        var pcmTimestamp = snapshot.LastPcmTimestamp != 0
            ? snapshot.LastPcmTimestamp
            : snapshot.SessionStartedTimestamp;
        var pcmAge = pcmTimestamp == 0
            ? TimeSpan.MaxValue
            : Stopwatch.GetElapsedTime(pcmTimestamp, nowTimestamp);
        var fftAge = snapshot.LastFftTimestamp == 0
            ? TimeSpan.MaxValue
            : Stopwatch.GetElapsedTime(snapshot.LastFftTimestamp, nowTimestamp);
        var status = snapshot.State switch
        {
            AudioCaptureState.NotConfigured => "Brak urządzenia audio",
            AudioCaptureState.Initializing => "Inicjalizacja audio",
            AudioCaptureState.DeviceUnavailable => "Urządzenie audio niedostępne",
            AudioCaptureState.CaptureError => "Błąd przechwytywania audio",
            AudioCaptureState.Stopped => "Przechwytywanie audio zatrzymane",
            AudioCaptureState.Active when pcmAge >= MissingPcmThreshold => "Brak sygnału audio",
            AudioCaptureState.Active => string.Empty,
            _ => "Oczekiwanie na audio"
        };
        var opacity = fftAge <= FullSpectrumFreshness
            ? 1d
            : Math.Clamp(1d - (fftAge.TotalSeconds - FullSpectrumFreshness.TotalSeconds)
                / SpectrumFadeDuration.TotalSeconds, 0d, 1d);
        return new AudioCapturePresentation(status, pcmAge, fftAge, opacity);
    }

    public AudioSpectrumService()
    {
        _reconnectTimer = new Timer(OnReconnectTimer, null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        for (var i = 0; i < FFTSize; i++)
            _window[i] = 0.5f - 0.5f * (float)Math.Cos(2 * Math.PI * i / (FFTSize - 1));
        Trace.TraceInformation("AudioSpectrum: audio capture and FFT service created.");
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
        catch (Exception exception) when (exception is InvalidOperationException or Win32Exception
            or System.Runtime.InteropServices.COMException)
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
            ResetAnalysisBuffers("device change");
            Interlocked.Exchange(ref _lastPcmTimestamp, 0);
            Interlocked.Exchange(ref _lastFftTimestamp, 0);
            Interlocked.Exchange(ref _sessionStartedTimestamp, 0);
            Interlocked.Exchange(ref _lastReconnectTimestamp, 0);
            if (!string.IsNullOrWhiteSpace(deviceId))
                StartCapture(deviceId);
            else
            {
                _reconnectTimer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
                AvailableChannelsChanged?.Invoke(2);
                SetState(AudioCaptureState.NotConfigured, "No audio input device configured.");
            }
        }
    }

    public void SetChannel(int channel)
    {
        var normalized = channel == 1 ? 1 : 0;
        lock (_analysisGate)
        {
            if (Volatile.Read(ref _selectedChannel) == normalized)
                return;
            Volatile.Write(ref _selectedChannel, normalized);
            _ring.Clear();
            Array.Clear(_fftInput, 0, _fftInput.Length);
            Array.Clear(_fftOutput, 0, _fftOutput.Length);
            Array.Clear(_smoothed, 0, _smoothed.Length);
            _spectrumGainProcessor.Reset();
            Interlocked.Exchange(ref _lastPcmTimestamp, 0);
            Interlocked.Exchange(ref _lastFftTimestamp, 0);
        }
        var resetCount = Interlocked.Increment(ref _bufferResetCount);
        var effectiveChannel = _channels == 1
            ? "Mono"
            : (normalized == 1 ? "Right (R)" : "Left (L)");
        Trace.TraceInformation(
            $"AudioSpectrum: channel changed; device='{_deviceName}'; format={_formatName}; "
            + $"sampleRate={_sampleRate}; channels={_channels}; "
            + $"selectedChannel={effectiveChannel}; "
            + $"resetCount={resetCount}; session={_sessionId}");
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
            AvailableChannelsChanged?.Invoke(_channels);
            _capture.StartRecording();
            Interlocked.CompareExchange(ref _sessionStartedTimestamp, Stopwatch.GetTimestamp(), 0);
            Interlocked.Increment(ref _sessionId);
            _reconnectTimer.Change(TimeSpan.FromSeconds(1), Timeout.InfiniteTimeSpan);
            var formatName = _capture.WaveFormat.Encoding == WaveFormatEncoding.IeeeFloat
                ? $"IEEE Float {_capture.WaveFormat.BitsPerSample}-bit"
                : $"PCM {_capture.WaveFormat.BitsPerSample}-bit";
            _deviceName = device.FriendlyName;
            _formatName = formatName;
            var effectiveChannel = _channels == 1 ? "Mono" : (Volatile.Read(ref _selectedChannel) == 1 ? "Right (R)" : "Left (L)");
            Trace.TraceInformation(
                $"AudioSpectrum: capture started; device='{_deviceName}'; format={formatName}; "
                + $"sampleRate={_sampleRate}; channels={_channels}; selectedChannel={effectiveChannel}; deviceId={deviceId}");
            SetState(AudioCaptureState.Active,
                $"Audio capture active: {_sampleRate} Hz, {_channels} channel(s), device={deviceId}");
        }
        catch (Exception exception) when (exception is IOException or InvalidOperationException
            or UnauthorizedAccessException or Win32Exception or System.Runtime.InteropServices.COMException)
        {
            StopCapture();
            AvailableChannelsChanged?.Invoke(2);
            if (TryMarkLog(ref _lastCaptureFailureLogTimestamp, TimeSpan.FromSeconds(10)))
                Trace.TraceError($"Unable to start audio capture: {exception}");
            SetState(AudioCaptureState.DeviceUnavailable,
                $"Audio input unavailable: {exception.Message}");
            ScheduleReconnect();
        }
    }

    private void OnRecordingStopped(object? sender, StoppedEventArgs e)
    {
        if (_disposed || !ReferenceEquals(sender, _capture))
            return;
        if (e.Exception is not null)
        {
            Trace.TraceError($"Audio capture stopped: {e.Exception}");
            SetState(AudioCaptureState.CaptureError, $"Capture stopped: {e.Exception.Message}");
        }
        else
            SetState(AudioCaptureState.Stopped, "Audio capture stopped unexpectedly.");
        ScheduleReconnect();
    }

    private void OnReconnectTimer(object? state)
    {
        lock (_gate)
        {
            if (_disposed || string.IsNullOrWhiteSpace(_deviceId))
                return;

            if (_state == AudioCaptureState.Active)
            {
                var lastPcm = Interlocked.Read(ref _lastPcmTimestamp);
                var start = lastPcm != 0 ? lastPcm : Interlocked.Read(ref _sessionStartedTimestamp);
                var now = Stopwatch.GetTimestamp();
                var lastReconnect = Interlocked.Read(ref _lastReconnectTimestamp);
                if (start == 0 || Stopwatch.GetElapsedTime(start) < ReconnectWithoutPcmThreshold
                    || (lastReconnect != 0
                        && Stopwatch.GetElapsedTime(lastReconnect, now) < ReconnectWithoutPcmThreshold))
                {
                    _reconnectTimer.Change(TimeSpan.FromSeconds(1), Timeout.InfiniteTimeSpan);
                    return;
                }
                Trace.TraceWarning(
                    $"AudioSpectrum: no PCM received for {Stopwatch.GetElapsedTime(start).TotalMilliseconds:0} ms; reconnecting session {_sessionId}.");
            }
            else if (_state is not (AudioCaptureState.DeviceUnavailable or AudioCaptureState.CaptureError or AudioCaptureState.Stopped))
            {
                return;
            }

            if (_capture is not null)
            {
                var capture = _capture;
                _capture = null;
                DisposeCapture(capture, stopRecording: true);
            }
            ResetAnalysisBuffers("capture reconnect");
            Interlocked.Exchange(ref _lastReconnectTimestamp, Stopwatch.GetTimestamp());
            SetState(AudioCaptureState.Stopped, "Restarting audio capture session.");
            StartCapture(_deviceId);
        }
    }

    private void ScheduleReconnect()
    {
        if (_disposed)
            return;
        try
        {
            _reconnectTimer.Change(ReconnectRetryInterval, Timeout.InfiniteTimeSpan);
        }
        catch (ObjectDisposedException) when (_disposed)
        {
        }
    }

    private void OnDataAvailable(object? sender, WaveInEventArgs e)
    {
        if (_disposed || e.BytesRecorded == 0 || sender is not WasapiCapture capture
            || !ReferenceEquals(capture, _capture))
            return;

        var processingStarted = Stopwatch.GetTimestamp();
        lock (_analysisGate)
        {
            if (!ReferenceEquals(capture, _capture))
                return;
            ProcessPcmBuffer(e, capture.WaveFormat);
        }
        var processingDuration = Stopwatch.GetElapsedTime(processingStarted);
        var now = Stopwatch.GetTimestamp();
        var lastLog = Interlocked.Read(ref _lastProcessingDelayLogTimestamp);
        if (processingDuration >= TimeSpan.FromMilliseconds(100)
            && (lastLog == 0 || Stopwatch.GetElapsedTime(lastLog, now) >= TimeSpan.FromSeconds(5))
            && Interlocked.CompareExchange(ref _lastProcessingDelayLogTimestamp, now, lastLog) == lastLog)
        {
            Trace.TraceWarning(
                $"AudioSpectrum: delayed audio processing ({processingDuration.TotalMilliseconds:0} ms); session={_sessionId}");
        }
    }

    private void ProcessPcmBuffer(WaveInEventArgs e, WaveFormat format)
    {
        var hasCompleteSample = false;
        var channels = Math.Max(1, format.Channels);
        var selectedChannel = channels == 1 ? 0 : (Volatile.Read(ref _selectedChannel) == 1 ? 1 : 0);
        foreach (var sample in ExtractChannelSamples(e.Buffer, e.BytesRecorded, format, selectedChannel))
        {
            _ring.Add(sample);
            hasCompleteSample = true;
        }

        if (!hasCompleteSample)
            return;

        Interlocked.Exchange(ref _lastPcmTimestamp, Stopwatch.GetTimestamp());
        if (_ring.Count < FFTSize)
            return;

        _ring.CopyLatest(_fftInput, FFTSize);
        ComputeSpectrum();
    }

    internal static IReadOnlyList<float> ExtractChannelSamples(
        byte[] buffer, int bytesRecorded, WaveFormat format, int selectedChannel)
    {
        var channels = Math.Max(1, format.Channels);
        selectedChannel = channels == 1 ? 0 : Math.Clamp(selectedChannel, 0, channels - 1);
        var samples = new List<float>(Math.Max(1, bytesRecorded / Math.Max(1, format.BlockAlign)));
        if (format is { Encoding: WaveFormatEncoding.IeeeFloat })
        {
            var frameBytes = format.BlockAlign > 0 ? format.BlockAlign : channels * 4;
            var channelOffset = selectedChannel * 4;
            for (var offset = 0; offset + channelOffset + 4 <= bytesRecorded; offset += frameBytes)
            {
                if (offset + frameBytes > bytesRecorded)
                    break;
                samples.Add(BitConverter.ToSingle(buffer, offset + channelOffset));
            }
        }
        else
        {
            var bits = format.BitsPerSample;
            var bytesPerSample = Math.Max(2, bits / 8);
            if (bits == 8)
                bytesPerSample = 1;
            var frameBytes = format.BlockAlign > 0 ? format.BlockAlign : bytesPerSample * channels;
            for (var offset = 0; offset + frameBytes <= bytesRecorded; offset += frameBytes)
            {
                var index = offset + selectedChannel * bytesPerSample;
                if (index + bytesPerSample > offset + frameBytes)
                    break;
                float sample;
                if (bytesPerSample == 1)
                    sample = (buffer[index] - 128) / 128f;
                else if (bytesPerSample == 2)
                    sample = BitConverter.ToInt16(buffer, index) / 32768f;
                else if (bytesPerSample == 3)
                {
                    var value = buffer[index]
                        | (buffer[index + 1] << 8)
                        | (buffer[index + 2] << 16);
                    if ((value & 0x800000) != 0)
                        value |= unchecked((int)0xff000000);
                    sample = value / 8388608f;
                }
                else
                    sample = BitConverter.ToInt32(buffer, index) / 2147483648f;
                samples.Add(sample);
            }
        }
        return samples;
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
        var timestamp = Stopwatch.GetTimestamp();
        _spectrumGainProcessor.Apply(
            spectrum, Volatile.Read(ref _spectrumGainConfiguration), timestamp);
        Interlocked.Exchange(ref _lastFftTimestamp, timestamp);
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
        var changed = _state != state;
        _state = state;
        if (changed)
        {
            if (TryMarkLog(ref _lastStateLogTimestamp, TimeSpan.FromSeconds(5)))
                Trace.TraceInformation($"AudioSpectrum: state={state}; {message}; session={_sessionId}");
            StateChanged?.Invoke(state, message);
        }
    }

    private void ResetAnalysisBuffers(string reason)
    {
        lock (_analysisGate)
        {
            _ring.Clear();
            Array.Clear(_fftInput, 0, _fftInput.Length);
            Array.Clear(_fftOutput, 0, _fftOutput.Length);
            Array.Clear(_smoothed, 0, _smoothed.Length);
            _spectrumGainProcessor.Reset();
        }
        var resetCount = Interlocked.Increment(ref _bufferResetCount);
        if (TryMarkLog(ref _lastBufferResetLogTimestamp, TimeSpan.FromSeconds(5)))
            Trace.TraceInformation(
                $"AudioSpectrum: analysis buffers reset ({reason}); resetCount={resetCount}; session={_sessionId}");
    }

    private static bool TryMarkLog(ref long timestamp, TimeSpan interval)
    {
        var now = Stopwatch.GetTimestamp();
        while (true)
        {
            var previous = Interlocked.Read(ref timestamp);
            if (previous != 0 && Stopwatch.GetElapsedTime(previous, now) < interval)
                return false;
            if (Interlocked.CompareExchange(ref timestamp, now, previous) == previous)
                return true;
        }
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
        var capture = _capture;
        _capture = null;
        DisposeCapture(capture, stopRecording: true);
        Trace.TraceInformation($"AudioSpectrum: capture session stopped; session={_sessionId}");
        SetState(AudioCaptureState.Stopped, "Audio capture stopped.");
    }

    private void DisposeCapture(WasapiCapture capture, bool stopRecording)
    {
        capture.DataAvailable -= OnDataAvailable;
        capture.RecordingStopped -= OnRecordingStopped;
        if (stopRecording)
        {
            try
            {
                capture.StopRecording();
            }
            catch (Exception exception) when (exception is IOException or InvalidOperationException
                or Win32Exception or System.Runtime.InteropServices.COMException)
            {
                Trace.TraceError($"Unable to stop the previous audio capture session cleanly: {exception}");
            }
        }
        try
        {
            capture.Dispose();
        }
        catch (Exception exception) when (exception is IOException or InvalidOperationException
            or Win32Exception or System.Runtime.InteropServices.COMException)
        {
            Trace.TraceError($"Unable to dispose the previous audio capture session cleanly: {exception}");
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            _reconnectTimer.Dispose();
            StopCapture();
            Trace.TraceInformation($"AudioSpectrum: service disposed; session={_sessionId}");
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

        public void Clear()
        {
            Array.Clear(_data, 0, _data.Length);
            _count = 0;
            _head = 0;
        }
    }
}
