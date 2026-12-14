using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace FTX1Control.Services;

public sealed record SdrConnectAudioOutputOption(string Id, string Name);

internal enum SdrConnectRx2MuteReason
{
    None,
    WaitingForIq,
    OutsideIqRange,
    Transmitting,
    Disconnected,
    AudioDeviceUnavailable
}

internal readonly record struct SdrConnectRx2Snapshot(
    bool Active,
    long FrequencyHz,
    SdrConnectMode Mode,
    SdrConnectRx2MuteReason MuteReason,
    string DeviceName,
    long CenterFrequencyHz,
    uint InputSampleRateHz,
    int OutputSampleRateHz,
    int BufferedSamples,
    long Underruns,
    long Overruns,
    double Volume);

internal sealed class SdrConnectRx2Receiver : IDisposable
{
    internal const int OutputSampleRateHz = 48_000;
    private const int AudioBufferCapacitySamples = OutputSampleRateHz / 10;
    private const double SampleEdgeMargin = 0.10;
    private readonly object _gate = new();
    private readonly BlockingCollection<IqPacket> _packets = new(2);
    private readonly CancellationTokenSource _dispose = new();
    private readonly Task _worker;
    private readonly BoundedPcmWaveProvider _audioBuffer = new(AudioBufferCapacitySamples);
    private SdrConnectRx2Dsp? _dsp;
    private WasapiOut? _audioOutput;
    private MMDevice? _audioDevice;
    private bool _active;
    private bool _connected;
    private bool _started;
    private bool _transmitting;
    private bool _inRange;
    private long _frequencyHz;
    private long _centerFrequencyHz;
    private uint _inputSampleRateHz;
    private SdrConnectMode _mode;
    private string _deviceId = "";
    private string _deviceName = "";
    private double _volume = 0.75;
    private long _overruns;
    private int _configurationVersion;
    private int _audioConfigurationVersion;
    private int _audioVersion = -1;
    private bool _audioUnavailable;
    private SdrConnectRx2MuteReason _muteReason = SdrConnectRx2MuteReason.WaitingForIq;
    private bool _disposed;

    internal event Action? StateChanged;

    internal SdrConnectRx2Receiver() => _worker = Task.Run(ProcessPacketsAsync);

    internal static IReadOnlyList<SdrConnectAudioOutputOption> EnumerateAudioOutputs()
    {
        var result = new System.Collections.Generic.List<SdrConnectAudioOutputOption>
        {
            new("", LanguageService.IsEnglish ? "System default" : "Domyślne urządzenie systemowe")
        };
        if (!OperatingSystem.IsWindows())
            return result;

        try
        {
            using var enumerator = new MMDeviceEnumerator();
            foreach (var device in enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active))
            {
                using (device)
                    result.Add(new SdrConnectAudioOutputOption(device.ID, device.FriendlyName));
            }
        }
        catch (Exception exception) when (exception is InvalidOperationException
            or System.ComponentModel.Win32Exception or COMException)
        {
            Trace.TraceError($"Unable to enumerate RX2 audio output devices: {exception}");
        }
        return result;
    }

    internal SdrConnectRx2Snapshot Snapshot
    {
        get
        {
            lock (_gate)
                return new SdrConnectRx2Snapshot(_active, _frequencyHz, _mode, _muteReason,
                    _deviceName, _centerFrequencyHz, _inputSampleRateHz, OutputSampleRateHz,
                    _audioBuffer.BufferedSamples, _audioBuffer.Underruns,
                    Interlocked.Read(ref _overruns) + _audioBuffer.Overruns, _volume);
        }
    }

    internal void Start(long frequencyHz, SdrConnectMode mode, string deviceId, double volume)
    {
        if (frequencyHz <= 0)
            throw new ArgumentOutOfRangeException(nameof(frequencyHz));
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var retuned = !_active || _frequencyHz != frequencyHz || _mode != mode;
            _active = true;
            _frequencyHz = frequencyHz;
            _mode = mode;
            _deviceId = deviceId ?? "";
            _volume = Math.Clamp(volume, 0, 1);
            if (retuned)
            {
                _dsp = null;
                _audioBuffer.ResetFade();
                _audioBuffer.Clear();
                DrainPackets();
            }
            _inRange = IsFrequencyInRange(_frequencyHz, _centerFrequencyHz, _inputSampleRateHz);
            SetMuteReasonLocked(GetMuteReason());
            _audioBuffer.SetMuted(_muteReason != SdrConnectRx2MuteReason.None);
            if (retuned)
                _configurationVersion++;
            WakeWorker();
        }
        StateChanged?.Invoke();
    }

    internal void SetAudioSettings(string deviceId, double volume)
    {
        lock (_gate)
        {
            if (_disposed)
                return;
            var normalizedDevice = deviceId ?? "";
            var normalizedVolume = Math.Clamp(volume, 0, 1);
            if (_deviceId == normalizedDevice && Math.Abs(_volume - normalizedVolume) < 0.0001)
                return;
            var deviceChanged = _deviceId != normalizedDevice;
            _deviceId = normalizedDevice;
            _volume = normalizedVolume;
            if (deviceChanged)
            {
                _audioBuffer.Clear();
                _configurationVersion++;
                _audioConfigurationVersion++;
                _audioUnavailable = false;
                WakeWorker();
            }
        }
        StateChanged?.Invoke();
    }

    internal void RefreshAudioOutput()
    {
        lock (_gate)
        {
            if (_disposed || !_active)
                return;
            _audioUnavailable = false;
            _audioVersion = -1;
            _audioConfigurationVersion++;
            _audioBuffer.Clear();
            _audioBuffer.ResetFade();
            WakeWorker();
        }
        StateChanged?.Invoke();
    }

    internal void UpdateSourceState(bool enabled, bool connected, bool started, bool transmitting,
        long centerFrequencyHz, uint sampleRateHz)
    {
        lock (_gate)
        {
            if (_disposed)
                return;
            if (!enabled)
            {
                var wasActive = _active;
                StopLocked();
                if (wasActive)
                    StateChanged?.Invoke();
                return;
            }

            var geometryChanged = _centerFrequencyHz != centerFrequencyHz || _inputSampleRateHz != sampleRateHz;
            var changed = _connected != connected || _started != started || _transmitting != transmitting
                || geometryChanged;
            _connected = connected;
            _started = started;
            _transmitting = transmitting;
            _centerFrequencyHz = centerFrequencyHz;
            _inputSampleRateHz = sampleRateHz;
            _inRange = IsFrequencyInRange(_frequencyHz, centerFrequencyHz, sampleRateHz);
            var previousMute = _muteReason;
            SetMuteReasonLocked(GetMuteReason());
            _audioBuffer.SetMuted(_muteReason != SdrConnectRx2MuteReason.None);
            if (changed)
            {
                if (geometryChanged)
                {
                    _dsp = null;
                    _audioBuffer.Clear();
                    _audioBuffer.ResetFade();
                }
                _configurationVersion++;
                WakeWorker();
            }
            if (previousMute != _muteReason)
                StateChanged?.Invoke();
        }
    }

    internal void SubmitIq(ReadOnlySpan<byte> iq, long centerFrequencyHz, uint sampleRateHz)
    {
        if (iq.Length == 0 || iq.Length % 4 != 0)
            return;
        lock (_gate)
        {
            if (!_active || _disposed || !_connected || !_started || _transmitting)
                return;
            if (_centerFrequencyHz != centerFrequencyHz || _inputSampleRateHz != sampleRateHz)
            {
                _dsp = null;
                _configurationVersion++;
                DrainPackets();
                _audioBuffer.Clear();
                _audioBuffer.ResetFade();
            }
            _centerFrequencyHz = centerFrequencyHz;
            _inputSampleRateHz = sampleRateHz;
            _inRange = IsFrequencyInRange(_frequencyHz, centerFrequencyHz, sampleRateHz);
            SetMuteReasonLocked(GetMuteReason());
            _audioBuffer.SetMuted(_muteReason != SdrConnectRx2MuteReason.None);
            if (!_inRange)
            {
                WakeWorker();
                return;
            }
            var packet = new IqPacket(iq.ToArray(), centerFrequencyHz, sampleRateHz,
                _frequencyHz, _mode, _configurationVersion);
            if (!_packets.TryAdd(packet))
            {
                if (_packets.TryTake(out _))
                    Interlocked.Increment(ref _overruns);
                if (!_packets.TryAdd(packet))
                    Interlocked.Increment(ref _overruns);
            }
        }
    }

    internal void Stop()
    {
        lock (_gate)
        {
            StopLocked();
        }
        StateChanged?.Invoke();
    }

    private void StopLocked()
    {
        if (!_active)
            return;
        _active = false;
        _frequencyHz = 0;
        _dsp = null;
        SetMuteReasonLocked(SdrConnectRx2MuteReason.WaitingForIq);
        _audioBuffer.SetMuted(true);
        DrainPackets();
        _configurationVersion++;
        _audioConfigurationVersion++;
        WakeWorker();
    }

    private SdrConnectRx2MuteReason GetMuteReason()
    {
        if (!_active)
            return SdrConnectRx2MuteReason.WaitingForIq;
        if (_transmitting)
            return SdrConnectRx2MuteReason.Transmitting;
        if (!_connected || !_started)
            return SdrConnectRx2MuteReason.Disconnected;
        if (!_inRange)
            return SdrConnectRx2MuteReason.OutsideIqRange;
        if (_audioUnavailable)
            return SdrConnectRx2MuteReason.AudioDeviceUnavailable;
        return SdrConnectRx2MuteReason.None;
    }

    private void SetMuteReasonLocked(SdrConnectRx2MuteReason reason)
    {
        if (_muteReason == reason)
            return;
        _muteReason = reason;
        if (reason == SdrConnectRx2MuteReason.None)
        {
            _audioBuffer.Clear();
            _audioBuffer.ResetFade();
        }
        _audioBuffer.SetMuted(reason != SdrConnectRx2MuteReason.None);
    }

    internal static bool IsFrequencyInRange(long frequencyHz, long centerFrequencyHz, uint sampleRateHz)
    {
        if (frequencyHz <= 0 || centerFrequencyHz <= 0 || sampleRateHz == 0)
            return false;
        var halfBandwidthHz = SdrConnectRx2Dsp.FilterBandwidthHz / 2d;
        var usableHalfRate = sampleRateHz * (0.5 - SampleEdgeMargin);
        return Math.Abs((double)frequencyHz - centerFrequencyHz) + halfBandwidthHz <= usableHalfRate;
    }

    private async Task ProcessPacketsAsync()
    {
        var outputSamples = new short[16_384];
        var token = _dispose.Token;
        try
        {
            foreach (var packet in _packets.GetConsumingEnumerable(token))
            {
                try
                {
                    if (packet.Payload.Length == 0)
                    {
                        EnsureAudioOutput();
                        continue;
                    }

                    EnsureAudioOutput();
                    SdrConnectRx2Dsp? dsp;
                    double volume;
                    bool canProcess;
                    lock (_gate)
                    {
                        canProcess = _active && _muteReason == SdrConnectRx2MuteReason.None
                            && packet.ConfigurationVersion == _configurationVersion
                            && packet.FrequencyHz == _frequencyHz && packet.Mode == _mode
                            && _audioOutput is not null;
                        if (!canProcess)
                            continue;
                        if (_dsp is null || _dsp.CenterFrequencyHz != packet.CenterFrequencyHz
                            || _dsp.InputSampleRateHz != packet.SampleRateHz
                            || _dsp.FrequencyHz != packet.FrequencyHz || _dsp.Mode != packet.Mode)
                            _dsp = new SdrConnectRx2Dsp(packet.CenterFrequencyHz, packet.SampleRateHz,
                                packet.FrequencyHz, packet.Mode);
                        dsp = _dsp;
                        volume = _volume;
                    }
                    var written = dsp.Process(packet.Payload, outputSamples, volume);
                    lock (_gate)
                    {
                        if (_active && _muteReason == SdrConnectRx2MuteReason.None
                            && packet.ConfigurationVersion == _configurationVersion)
                            _audioBuffer.Write(outputSamples, written);
                    }
                }
                catch (Exception exception) when (exception is InvalidOperationException
                    or COMException or ArgumentException)
                {
                    Trace.TraceError($"RX2 audio processing failed: {exception}");
                    int unavailableVersion;
                    lock (_gate)
                    {
                        SetMuteReasonLocked(SdrConnectRx2MuteReason.AudioDeviceUnavailable);
                        _audioUnavailable = true;
                        unavailableVersion = _audioConfigurationVersion;
                    }
                    CloseAudioOutput();
                    lock (_gate)
                    {
                        if (_audioConfigurationVersion == unavailableVersion && _audioUnavailable)
                            _audioVersion = unavailableVersion;
                    }
                    StateChanged?.Invoke();
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        finally
        {
            CloseAudioOutput();
        }
    }

    private void EnsureAudioOutput()
    {
        string deviceId;
        int version;
        bool active;
        WasapiOut? output = null;
        MMDevice? device = null;
        lock (_gate)
        {
            version = _audioConfigurationVersion;
            deviceId = _deviceId;
            active = _active;
            if (active && _audioVersion == version
                && (_audioOutput is not null || _audioUnavailable))
                return;
        }

        CloseAudioOutput();
        if (!active)
            return;
        try
        {
            var provider = _audioBuffer;
            if (string.IsNullOrEmpty(deviceId))
            {
                output = new WasapiOut(AudioClientShareMode.Shared, true, 50);
            }
            else
            {
                using var enumerator = new MMDeviceEnumerator();
                device = enumerator.GetDevice(deviceId);
                output = new WasapiOut(device, AudioClientShareMode.Shared, true, 50);
            }
            output.Init(provider);
            output.Play();
            lock (_gate)
            {
                if (!_active || version != _audioConfigurationVersion)
                    return;
                _deviceName = device is null
                    ? LanguageService.IsEnglish ? "System default" : "Domyślne urządzenie systemowe"
                    : device.FriendlyName;
                _audioDevice = device;
                device = null;
                _audioOutput = output;
                output = null;
                _audioVersion = version;
                _audioUnavailable = false;
                if (_muteReason == SdrConnectRx2MuteReason.AudioDeviceUnavailable)
                    SetMuteReasonLocked(GetMuteReason());
            }
            StateChanged?.Invoke();
        }
        catch (Exception exception) when (exception is InvalidOperationException
            or COMException or ArgumentException or System.ComponentModel.Win32Exception
            or PlatformNotSupportedException)
        {
            lock (_gate)
            {
                _audioVersion = version;
                _audioUnavailable = true;
                _deviceName = deviceId;
                SetMuteReasonLocked(SdrConnectRx2MuteReason.AudioDeviceUnavailable);
            }
            Trace.TraceWarning($"RX2 audio output unavailable for endpoint '{deviceId}': {exception.Message}");
            StateChanged?.Invoke();
        }
        finally
        {
            try { output?.Dispose(); }
            catch (Exception exception) when (exception is InvalidOperationException or COMException)
            { Trace.TraceWarning($"RX2 WASAPI cleanup failed: {exception.Message}"); }
            device?.Dispose();
        }
    }

    private void CloseAudioOutput()
    {
        WasapiOut? output;
        MMDevice? device;
        lock (_gate)
        {
            output = _audioOutput;
            device = _audioDevice;
            _audioOutput = null;
            _audioDevice = null;
            _audioVersion = -1;
        }
        if (output is not null)
        {
            try { output.Stop(); }
            catch (Exception exception) when (exception is InvalidOperationException or COMException)
            { Trace.TraceWarning($"RX2 WASAPI stop failed: {exception.Message}"); }
            try { output.Dispose(); }
            catch (Exception exception) when (exception is InvalidOperationException or COMException)
            { Trace.TraceWarning($"RX2 WASAPI disposal failed: {exception.Message}"); }
        }
        device?.Dispose();
    }

    private void WakeWorker()
    {
        if (_packets.IsAddingCompleted || _disposed)
            return;
        if (!_packets.TryAdd(IqPacket.Wake))
        {
            if (_packets.TryTake(out _))
                _packets.TryAdd(IqPacket.Wake);
        }
    }

    private void DrainPackets()
    {
        while (_packets.TryTake(out _)) { }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
                return;
            _disposed = true;
            _active = false;
            _frequencyHz = 0;
            _audioBuffer.Clear();
        }
        _packets.CompleteAdding();
        _dispose.Cancel();
        try { _worker.GetAwaiter().GetResult(); }
        catch (OperationCanceledException) { }
        _packets.Dispose();
        _dispose.Dispose();
    }

    private sealed record IqPacket(byte[] Payload, long CenterFrequencyHz, uint SampleRateHz,
        long FrequencyHz, SdrConnectMode Mode, int ConfigurationVersion)
    {
        internal static IqPacket Wake { get; } = new([], 0, 0, 0, SdrConnectMode.Usb, -1);
    }

    private sealed class BoundedPcmWaveProvider(int capacitySamples) : IWaveProvider
    {
        private readonly object _gate = new();
        private readonly short[] _samples = new short[capacitySamples];
        private int _read;
        private int _write;
        private int _count;
        private bool _muted;
        private double _gain = 1;
        private long _underruns;
        private long _overruns;

        public WaveFormat WaveFormat { get; } = new(OutputSampleRateHz, 16, 1);
        internal long Underruns => Interlocked.Read(ref _underruns);
        internal long Overruns => Interlocked.Read(ref _overruns);
        internal int BufferedSamples { get { lock (_gate) return _count; } }

        public int Read(byte[] buffer, int offset, int count)
        {
            if (count < 0 || offset < 0 || offset + count > buffer.Length)
                throw new ArgumentOutOfRangeException(nameof(count));
            Array.Clear(buffer, offset, count);
            var requested = count / 2;
            lock (_gate)
            {
                var available = Math.Min(requested, _count);
                for (var i = 0; i < available; i++)
                {
                    var targetGain = _muted ? 0 : 1;
                    _gain += Math.Clamp(targetGain - _gain, -0.02, 0.02);
                    var sample = (short)Math.Clamp((int)Math.Round(_samples[_read] * _gain),
                        short.MinValue, short.MaxValue);
                    BinaryPrimitives.WriteInt16LittleEndian(buffer.AsSpan(offset + i * 2, 2), sample);
                    if (++_read == _samples.Length)
                        _read = 0;
                }
                for (var i = available; i < requested; i++)
                {
                    var targetGain = _muted ? 0 : 1;
                    _gain += Math.Clamp(targetGain - _gain, -0.02, 0.02);
                }
                _count -= available;
                if (available < requested)
                    Interlocked.Increment(ref _underruns);
            }
            return count;
        }

        internal void Write(short[] samples, int count)
        {
            if (count <= 0)
                return;
            lock (_gate)
            {
                if (count >= _samples.Length)
                {
                    Interlocked.Increment(ref _overruns);
                    samples.AsSpan(count - _samples.Length, _samples.Length).CopyTo(_samples);
                    _read = 0;
                    _write = 0;
                    _count = _samples.Length;
                    return;
                }
                var excess = Math.Max(0, _count + count - _samples.Length);
                if (excess > 0)
                    Interlocked.Increment(ref _overruns);
                _read = (_read + excess) % _samples.Length;
                _count -= excess;
                if (_count == 0 && !_muted)
                    _gain = 0;
                var first = Math.Min(count, _samples.Length - _write);
                Array.Copy(samples, 0, _samples, _write, first);
                if (first < count)
                    Array.Copy(samples, first, _samples, 0, count - first);
                _write = (_write + count) % _samples.Length;
                _count += count;
            }
        }

        internal void Clear()
        {
            lock (_gate)
            {
                _read = _write = _count = 0;
            }
        }

        internal void SetMuted(bool muted)
        {
            lock (_gate)
                _muted = muted;
        }

        internal void ResetFade()
        {
            lock (_gate)
                _gain = 0;
        }
    }
}

internal sealed class SdrConnectRx2Dsp
{
    internal const int FilterBandwidthHz = 2700;
    internal const int FilterLowCutoffHz = 300;
    private const int ChannelSampleRateHz = 62_500;
    private const int AudioBasebandSampleRateHz = 12_500;
    private const int ChannelFilterTaps = 301;
    private readonly ComplexDecimator[] _decimators;
    private readonly float[] _channelReal = new float[ChannelFilterTaps];
    private readonly float[] _channelImaginary = new float[ChannelFilterTaps];
    private readonly float[] _channelRingReal = new float[ChannelFilterTaps];
    private readonly float[] _channelRingImaginary = new float[ChannelFilterTaps];
    private int _channelWriteIndex;
    private int _channelDecimationPhase;
    private double _ncoCos = 1;
    private double _ncoSin;
    private readonly double _ncoStepCos;
    private readonly double _ncoStepSin;
    private int _ncoNormalizationCounter;
    private double _agcEnvelope;
    private double _resamplePosition;
    private long _inputSampleIndex;
    private float _previousAudio;

    internal long CenterFrequencyHz { get; }
    internal uint InputSampleRateHz { get; }
    internal long FrequencyHz { get; }
    internal SdrConnectMode Mode { get; }
    internal double OffsetHz => FrequencyHz - CenterFrequencyHz;

    internal SdrConnectRx2Dsp(long centerFrequencyHz, uint inputSampleRateHz, long frequencyHz,
        SdrConnectMode mode)
    {
        if (!SdrConnectRx2Receiver.IsFrequencyInRange(frequencyHz, centerFrequencyHz, inputSampleRateHz))
            throw new ArgumentOutOfRangeException(nameof(frequencyHz));
        CenterFrequencyHz = centerFrequencyHz;
        InputSampleRateHz = inputSampleRateHz;
        FrequencyHz = frequencyHz;
        Mode = mode;
        var ratio = Math.Max(1, (int)Math.Round(inputSampleRateHz / (double)ChannelSampleRateHz));
        if ((ratio & (ratio - 1)) != 0 || inputSampleRateHz % ratio != 0)
            throw new ArgumentOutOfRangeException(nameof(inputSampleRateHz), "Unsupported SDRconnect IQ sample rate.");
        var stages = (int)Math.Log2(ratio);
        _decimators = new ComplexDecimator[stages];
        for (var i = 0; i < stages; i++)
            _decimators[i] = new ComplexDecimator();
        var ncoStep = -2 * Math.PI * OffsetHz / inputSampleRateHz;
        _ncoStepCos = Math.Cos(ncoStep);
        _ncoStepSin = Math.Sin(ncoStep);
        BuildChannelFilter(mode);
    }

    internal int Process(ReadOnlySpan<byte> iq, Span<short> output, double volume)
    {
        if (iq.Length % 4 != 0)
            throw new ArgumentException("IQ data must contain interleaved I/Q int16 samples.", nameof(iq));
        var outputCount = 0;
        for (var i = 0; i < iq.Length; i += 4)
        {
            var inPhase = System.Buffers.Binary.BinaryPrimitives.ReadInt16LittleEndian(iq.Slice(i, 2)) / 32768f;
            var quadrature = System.Buffers.Binary.BinaryPrimitives.ReadInt16LittleEndian(iq.Slice(i + 2, 2)) / 32768f;
            var cosine = _ncoCos;
            var sine = _ncoSin;
            _ncoCos = cosine * _ncoStepCos - sine * _ncoStepSin;
            _ncoSin = sine * _ncoStepCos + cosine * _ncoStepSin;
            if (++_ncoNormalizationCounter == 4096)
            {
                _ncoNormalizationCounter = 0;
                var magnitude = Math.Sqrt(_ncoCos * _ncoCos + _ncoSin * _ncoSin);
                _ncoCos /= magnitude;
                _ncoSin /= magnitude;
            }
            var real = (float)(inPhase * cosine - quadrature * sine);
            var imaginary = (float)(inPhase * sine + quadrature * cosine);

            var emitted = true;
            foreach (var decimator in _decimators)
            {
                if (!decimator.Process(real, imaginary, out real, out imaginary))
                {
                    emitted = false;
                    break;
                }
            }
            if (!emitted)
                continue;

            _channelRingReal[_channelWriteIndex] = real;
            _channelRingImaginary[_channelWriteIndex] = imaginary;
            _channelWriteIndex = (_channelWriteIndex + 1) % ChannelFilterTaps;
            if (++_channelDecimationPhase != 5)
                continue;
            _channelDecimationPhase = 0;
            var filteredReal = 0d;
            var filteredImaginary = 0d;
            var ringIndex = _channelWriteIndex - 1;
            if (ringIndex < 0) ringIndex += ChannelFilterTaps;
            for (var tap = 0; tap < ChannelFilterTaps; tap++)
            {
                var inputIndex = ringIndex - tap;
                if (inputIndex < 0) inputIndex += ChannelFilterTaps;
                var sampleReal = _channelRingReal[inputIndex];
                var sampleImaginary = _channelRingImaginary[inputIndex];
                filteredReal += _channelReal[tap] * sampleReal - _channelImaginary[tap] * sampleImaginary;
                filteredImaginary += _channelReal[tap] * sampleImaginary + _channelImaginary[tap] * sampleReal;
            }
            var audio = (float)filteredReal;
            _agcEnvelope += (Math.Abs(audio) > _agcEnvelope ? 0.02 : 0.0002)
                * (Math.Abs(audio) - _agcEnvelope);
            var gain = Math.Clamp(0.22 / Math.Max(_agcEnvelope, 0.004), 0.1, 25);
            audio = (float)Math.Clamp(audio * gain * volume, -0.98, 0.98);
            WriteResampledAudio(audio, output, ref outputCount);
            _previousAudio = audio;
        }
        return outputCount;
    }

    private void WriteResampledAudio(float current, Span<short> output, ref int outputCount)
    {
        var inputIndex = _inputSampleIndex++;
        var outputStep = AudioBasebandSampleRateHz / (double)SdrConnectRx2Receiver.OutputSampleRateHz;
        while (_resamplePosition <= inputIndex)
        {
            if (outputCount >= output.Length)
                return;
            var fraction = inputIndex <= 0 ? 1 : Math.Clamp(_resamplePosition - (inputIndex - 1), 0, 1);
            var interpolated = inputIndex <= 0
                ? current
                : _previousAudio + (current - _previousAudio) * (float)fraction;
            output[outputCount++] = (short)Math.Clamp((int)Math.Round(interpolated * short.MaxValue), short.MinValue, short.MaxValue);
            _resamplePosition += outputStep;
        }
    }

    private void BuildChannelFilter(SdrConnectMode mode)
    {
        var lowHz = (double)FilterLowCutoffHz;
        var highHz = lowHz + FilterBandwidthHz;
        var centerHz = (lowHz + highHz) / 2;
        var halfBandwidthHz = (highHz - lowHz) / 2;
        var direction = mode == SdrConnectMode.Usb ? 1 : -1;
        double sum = 0;
        for (var i = 0; i < ChannelFilterTaps; i++)
        {
            var offset = i - (ChannelFilterTaps - 1) / 2d;
            var lowpass = 2 * halfBandwidthHz / ChannelSampleRateHz
                * Sinc(2 * halfBandwidthHz * offset / ChannelSampleRateHz);
            var window = 0.42 - 0.5 * Math.Cos(2 * Math.PI * i / (ChannelFilterTaps - 1))
                + 0.08 * Math.Cos(4 * Math.PI * i / (ChannelFilterTaps - 1));
            var angle = direction * 2 * Math.PI * centerHz * offset / ChannelSampleRateHz;
            _channelReal[i] = (float)(lowpass * window * Math.Cos(angle));
            _channelImaginary[i] = (float)(lowpass * window * Math.Sin(angle));
            sum += lowpass * window;
        }
        if (sum == 0)
            throw new InvalidOperationException("RX2 channel filter has zero gain.");
        var gain = 1 / sum;
        for (var i = 0; i < ChannelFilterTaps; i++)
        {
            _channelReal[i] *= (float)gain;
            _channelImaginary[i] *= (float)gain;
        }
    }

    private static double Sinc(double value) => Math.Abs(value) < 1e-12
        ? 1 : Math.Sin(Math.PI * value) / (Math.PI * value);

    private sealed class ComplexDecimator
    {
        private const int Taps = 31;
        private readonly float[] _coefficients = CreateCoefficients();
        private readonly float[] _real = new float[Taps];
        private readonly float[] _imaginary = new float[Taps];
        private int _write;
        private bool _decimate;

        internal bool Process(float real, float imaginary, out float outputReal, out float outputImaginary)
        {
            _real[_write] = real;
            _imaginary[_write] = imaginary;
            _write = (_write + 1) % Taps;
            _decimate = !_decimate;
            if (!_decimate)
            {
                outputReal = outputImaginary = 0;
                return false;
            }
            double sumReal = 0;
            double sumImaginary = 0;
            var index = _write - 1;
            if (index < 0) index += Taps;
            for (var i = 0; i < Taps; i++)
            {
                var sample = index - i;
                if (sample < 0) sample += Taps;
                sumReal += _coefficients[i] * _real[sample];
                sumImaginary += _coefficients[i] * _imaginary[sample];
            }
            outputReal = (float)sumReal;
            outputImaginary = (float)sumImaginary;
            return true;
        }

        private static float[] CreateCoefficients()
        {
            var result = new float[Taps];
            var middle = (Taps - 1) / 2;
            double sum = 0;
            for (var i = 0; i < Taps; i++)
            {
                var offset = i - middle;
                var ideal = offset == 0 ? 0.5 : Math.Sin(Math.PI * 0.5 * offset) / (Math.PI * offset);
                var window = 0.54 - 0.46 * Math.Cos(2 * Math.PI * i / (Taps - 1));
                result[i] = (float)(ideal * window);
                sum += result[i];
            }
            for (var i = 0; i < Taps; i++)
                result[i] /= (float)sum;
            return result;
        }
    }
}
