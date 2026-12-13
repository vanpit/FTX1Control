using HidSharp;
using System;
using System.Buffers.Binary;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace FTX1Control.Services;

internal readonly record struct EncoderMotion(int RawDelta, int Multiplier, long Timestamp);

internal enum RotaryEncoderConnectionState
{
    Connecting,
    Connected,
    Disconnected
}

internal sealed class RotaryEncoderConnection : IDisposable
{
    private const int ReportLength = 64;
    private static int _nextRequestId = Random.Shared.Next(1, ushort.MaxValue);
    private readonly CancellationTokenSource _cancellation = new();
    private readonly Action<EncoderMotion> _onMotion;
    private readonly Action<bool> _onAvailabilityChanged;
    private readonly Action<RotaryEncoderConnectionState> _onConnectionStateChanged;

    public RotaryEncoderConnection(Action<EncoderMotion> onMotion, Action<bool> onAvailabilityChanged,
        Action<RotaryEncoderConnectionState> onConnectionStateChanged)
    {
        _onMotion = onMotion;
        _onAvailabilityChanged = onAvailabilityChanged;
        _onConnectionStateChanged = onConnectionStateChanged;
        _ = Task.Run(() => MonitorAsync(_cancellation.Token));
    }

    internal static bool TryReadMotion(byte[] report, int count, out int steps)
    {
        steps = 0;
        if (count < 23 || count > report.Length || report[0] != 0x01 || report[22] != 0)
        {
            return false;
        }

        steps = BinaryPrimitives.ReadInt32LittleEndian(report.AsSpan(3, 4));
        return steps != 0;
    }

    private async Task MonitorAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            _onConnectionStateChanged(RotaryEncoderConnectionState.Connecting);
            try
            {
                var device = DeviceList.Local.GetHidDevices(0x1209, 0x0002)
                    .FirstOrDefault(candidate => candidate.GetReportDescriptor().OutputReports
                        .Any(report => report.ReportID == 0x04));
                if (device is not null)
                {
                    if (!device.TryOpen(out var stream))
                    {
                        throw new IOException("Unable to open the rotary encoder HID collection.");
                    }

                    using (stream)
                    {
                        stream.ReadTimeout = 500;
                        var report = new byte[Math.Max(ReportLength, device.GetMaxInputReportLength())];
                        ProcessStream(stream, report, cancellationToken, _onMotion, _onAvailabilityChanged,
                            _onConnectionStateChanged);
                    }
                }
                else
                {
                    _onConnectionStateChanged(RotaryEncoderConnectionState.Disconnected);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                _onConnectionStateChanged(RotaryEncoderConnectionState.Disconnected);
                break;
            }
            catch (Exception exception) when (exception is IOException or InvalidDataException or UnauthorizedAccessException or InvalidOperationException or TimeoutException)
            {
                if (!cancellationToken.IsCancellationRequested)
                {
                    Trace.TraceError($"Rotary encoder connection failed: {exception}");
                    _onConnectionStateChanged(RotaryEncoderConnectionState.Disconnected);
                }
            }

            try
            {
                await Task.Delay(TimeSpan.FromSeconds(2), cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
        }
    }

    internal static void ProcessStream(Stream stream, byte[] report, CancellationToken cancellationToken,
        Action<EncoderMotion> onMotion, Action<bool> onAvailabilityChanged,
        Action<RotaryEncoderConnectionState>? onConnectionStateChanged = null)
    {
        var (profile, accelerationEnabled, accelerationFactor) = ReadConfiguration(stream, report, cancellationToken);
        onConnectionStateChanged?.Invoke(RotaryEncoderConnectionState.Connected);
        var available = profile == 0;
        onAvailabilityChanged(available);
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                try
                {
                    var count = stream.Read(report, 0, report.Length);
                    if (count == 0)
                    {
                        throw new IOException("The rotary encoder HID stream closed.");
                    }
                    if (TryReadProfile(report, count, out var updatedProfile))
                    {
                        var newAvailability = updatedProfile == 0;
                        if (available != newAvailability)
                        {
                            available = newAvailability;
                            onAvailabilityChanged(available);
                        }
                    }
                    if (TryReadMotion(report, count, out var steps))
                    {
                        var speed = BinaryPrimitives.ReadUInt16LittleEndian(report.AsSpan(19, 2));
                        var multiplier = accelerationEnabled && speed >= 600 ? accelerationFactor : 1;
                        onMotion(new EncoderMotion(steps, multiplier, Stopwatch.GetTimestamp()));
                    }
                }
                catch (TimeoutException)
                {
                }
            }
        }
        finally
        {
            if (available) onAvailabilityChanged(false);
            onConnectionStateChanged?.Invoke(RotaryEncoderConnectionState.Disconnected);
        }
    }

    internal static bool TryReadProfile(byte[] report, int count, out byte profile)
    {
        profile = 0;
        if (count < 4 || count > report.Length || report[0] != 0x03 || report[3] != 0x80)
            return false;

        if (count < ReportLength || BinaryPrimitives.ReadUInt16LittleEndian(report.AsSpan(1, 2)) != 1
            || report[4] != 0
            || BinaryPrimitives.ReadUInt16LittleEndian(report.AsSpan(5, 2)) != 0
            || report[7] != 2 || report[8] > 1
            || Crc8(report.AsSpan(1, 62)) != report[63])
        {
            throw new InvalidDataException("The rotary encoder returned an invalid profile notification.");
        }

        profile = report[8];
        return true;
    }

    internal static (byte Profile, bool AccelerationEnabled, int AccelerationFactor) ReadConfiguration(
        Stream stream, byte[] inputReport, CancellationToken cancellationToken)
    {
        var config = SendCommand(stream, inputReport, 0x02, Array.Empty<byte>(), cancellationToken);
        if (config.Length != 16 || BinaryPrimitives.ReadUInt16LittleEndian(config.AsSpan(0, 2)) != 1
            || config[11] > 1 || config[12] is < 1 or > 8 || config[15] > 1)
        {
            throw new InvalidDataException("The rotary encoder returned an invalid configuration.");
        }
        return (config[15], config[11] != 0, config[12]);
    }

    private static byte[] SendCommand(Stream stream, byte[] inputReport, byte command, byte[] payload,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var requestId = unchecked((ushort)Interlocked.Increment(ref _nextRequestId));
        var request = new byte[ReportLength];
        request[0] = 0x04;
        BinaryPrimitives.WriteUInt16LittleEndian(request.AsSpan(1, 2), 1);
        request[3] = command;
        BinaryPrimitives.WriteUInt16LittleEndian(request.AsSpan(4, 2), requestId);
        request[6] = (byte)payload.Length;
        payload.CopyTo(request, 7);
        request[63] = Crc8(request.AsSpan(1, 62));
        stream.Write(request, 0, request.Length);

        var timeout = Stopwatch.StartNew();
        while (timeout.Elapsed < TimeSpan.FromSeconds(3))
        {
            cancellationToken.ThrowIfCancellationRequested();
            int count;
            try
            {
                count = stream.Read(inputReport, 0, inputReport.Length);
            }
            catch (TimeoutException)
            {
                continue;
            }

            if (count == 0)
            {
                throw new IOException("The rotary encoder HID stream closed.");
            }
            if (count < ReportLength || inputReport[0] != 0x03
                || inputReport[3] != command
                || BinaryPrimitives.ReadUInt16LittleEndian(inputReport.AsSpan(5, 2)) != requestId)
            {
                continue;
            }
            if (BinaryPrimitives.ReadUInt16LittleEndian(inputReport.AsSpan(1, 2)) != 1
                || Crc8(inputReport.AsSpan(1, 62)) != inputReport[63]
                || inputReport[7] > 55)
            {
                throw new InvalidDataException("The rotary encoder returned an invalid command response.");
            }
            if (inputReport[4] != 0)
            {
                throw new InvalidOperationException($"Rotary encoder command 0x{command:X2} failed with status {inputReport[4]}.");
            }
            return inputReport.AsSpan(8, inputReport[7]).ToArray();
        }

        throw new TimeoutException($"Rotary encoder command 0x{command:X2} timed out.");
    }

    private static byte Crc8(ReadOnlySpan<byte> bytes)
    {
        byte crc = 0;
        foreach (var value in bytes)
        {
            crc ^= value;
            for (var bit = 0; bit < 8; bit++)
            {
                crc = (crc & 0x80) != 0 ? (byte)((crc << 1) ^ 0x07) : (byte)(crc << 1);
            }
        }
        return crc;
    }

    public void Dispose() => _cancellation.Cancel();
}
