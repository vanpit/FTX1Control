using HidSharp;
using System;
using System.Buffers.Binary;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace FTX1Control.Services;

internal sealed class RotaryEncoderConnection : IDisposable
{
    private const int ReportLength = 64;
    private static int _nextRequestId = Random.Shared.Next(1, ushort.MaxValue);
    private readonly CancellationTokenSource _cancellation = new();
    private readonly Action<int> _onMotion;
    private readonly Action<bool> _onAvailabilityChanged;
    private readonly Func<int> _getResolutionDivider;

    public RotaryEncoderConnection(Action<int> onMotion, Action<bool> onAvailabilityChanged,
        Func<int> getResolutionDivider)
    {
        _onMotion = onMotion;
        _onAvailabilityChanged = onAvailabilityChanged;
        _getResolutionDivider = getResolutionDivider;
        _ = Task.Run(() => MonitorAsync(_cancellation.Token));
    }

    internal static bool TryReadMotion(byte[] report, int count, out int steps)
    {
        steps = 0;
        if (count < 23 || count > report.Length || report[0] != 0x01 || report[22] != 0)
        {
            return false;
        }

        steps = BinaryPrimitives.ReadInt32LittleEndian(report.AsSpan(7, 4));
        return steps != 0;
    }

    private async Task MonitorAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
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
                            _getResolutionDivider);
                    }
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception) when (exception is IOException or InvalidDataException or UnauthorizedAccessException or InvalidOperationException or TimeoutException)
            {
                if (!cancellationToken.IsCancellationRequested)
                {
                    Trace.TraceError($"Rotary encoder connection failed: {exception}");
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
        Action<int> onMotion, Action<bool> onAvailabilityChanged, Func<int> getResolutionDivider)
    {
        var divider = getResolutionDivider();
        var available = ConfigureDivider(stream, report, cancellationToken, divider) == 0;
        onAvailabilityChanged(available);
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                var requestedDivider = getResolutionDivider();
                if (requestedDivider != divider)
                {
                    if (available)
                    {
                        available = false;
                        onAvailabilityChanged(false);
                    }
                    var profile = ConfigureDivider(stream, report, cancellationToken, requestedDivider);
                    divider = requestedDivider;
                    available = profile == 0;
                    if (available) onAvailabilityChanged(true);
                }
                try
                {
                    var count = stream.Read(report, 0, report.Length);
                    if (count == 0)
                    {
                        throw new IOException("The rotary encoder HID stream closed.");
                    }
                    if (TryReadProfile(report, count, out var profile))
                    {
                        var newAvailability = profile == 0;
                        if (available != newAvailability)
                        {
                            available = newAvailability;
                            onAvailabilityChanged(available);
                        }
                    }
                    if (TryReadMotion(report, count, out var steps))
                    {
                        onMotion(steps);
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

    internal static byte ConfigureDivider(Stream stream, byte[] inputReport, CancellationToken cancellationToken,
        int resolutionDivider)
    {
        if (resolutionDivider is < 10 or > 1000)
            throw new ArgumentOutOfRangeException(nameof(resolutionDivider));
        var config = SendCommand(stream, inputReport, 0x02, Array.Empty<byte>(), cancellationToken);
        if (config.Length != 16 || BinaryPrimitives.ReadUInt16LittleEndian(config.AsSpan(0, 2)) != 1 || config[15] > 1)
        {
            throw new InvalidDataException("The rotary encoder returned an invalid configuration.");
        }

        if (BinaryPrimitives.ReadUInt16LittleEndian(config.AsSpan(4, 2)) == resolutionDivider)
        {
            return config[15];
        }

        var writableConfig = config.AsSpan(4, 12).ToArray();
        BinaryPrimitives.WriteUInt16LittleEndian(writableConfig.AsSpan(0, 2), (ushort)resolutionDivider);
        var response = SendCommand(stream, inputReport, 0x03, writableConfig, cancellationToken);
        if (response.Length != 0)
        {
            throw new InvalidDataException("The rotary encoder returned an invalid SET_CONFIG response.");
        }

        config = SendCommand(stream, inputReport, 0x02, Array.Empty<byte>(), cancellationToken);
        if (config.Length != 16 || BinaryPrimitives.ReadUInt16LittleEndian(config.AsSpan(0, 2)) != 1
            || BinaryPrimitives.ReadUInt16LittleEndian(config.AsSpan(4, 2)) != resolutionDivider || config[15] > 1)
        {
            throw new InvalidDataException("The rotary encoder did not apply the resolution divider.");
        }
        return config[15];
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
