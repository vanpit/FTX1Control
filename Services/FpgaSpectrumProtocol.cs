using System;
using System.Globalization;
using System.Linq;

namespace FTX1Control.Services;

internal sealed record ReceiverFilterOsdState(
    int? WidthHz = null,
    int? ShiftHz = null,
    bool? NotchEnabled = null,
    int? NotchHz = null,
    bool? ContourEnabled = null,
    int? ContourHz = null,
    decimal? ContourLevelDb = null,
    int? ContourWidthCode = null);

internal sealed record FpgaSpectrumConfiguration(
    int? SourceVfo,
    char? ModeCode,
    bool Enabled,
    int RangeLowHz,
    int RangeHighHz,
    bool PassbandEnabled,
    int PassbandLeft,
    int PassbandRight,
    bool NotchEnabled,
    int NotchPosition,
    int NotchRight,
    bool ContourEnabled,
    int ContourPosition,
    int ContourWidth,
    string WidthText,
    string ShiftText,
    string NotchText,
    string ContourText);

internal static class SpectrumFilterMapping
{
    internal static int GetFrequencyRangeHz(char? modeCode) => modeCode switch
    {
        '1' or '2' or '8' or '9' or 'C' or 'E' => 4000,
        '3' or '7' or '6' or 'A' or 'B' or 'D' or 'F' => 6000,
        '4' or '5' => 8000,
        _ => 4000
    };

    internal static (double LeftHz, double RightHz)? GetPassband(
        ReceiverFilterOsdState? filters, char? modeCode)
    {
        if (filters?.WidthHz is not int widthHz || widthHz <= 0)
            return null;

        var profile = GetPassbandProfile(modeCode);
        var baseCenterHz = profile.BaseCenterHz;
        var shiftHz = (double)(filters.ShiftHz ?? 0);
        var lowCutWithoutShiftHz = Math.Max(0d, baseCenterHz - widthHz / 2d);
        var highCutWithoutShiftHz = lowCutWithoutShiftHz + widthHz;
        var previousGraphicShiftHz = profile.ReverseShift ? -shiftHz : shiftHz;
        var effectiveShiftHz = -previousGraphicShiftHz;
        return (lowCutWithoutShiftHz + effectiveShiftHz, highCutWithoutShiftHz + effectiveShiftHz);
    }

    internal static (double LeftHz, double RightHz)? GetRfPassbandOffsets(
        ReceiverFilterOsdState? filters, char? modeCode)
    {
        var passband = GetPassband(filters, modeCode);
        if (passband is not { } band)
            return null;

        var profile = GetPassbandProfile(modeCode);
        if (profile.RfDirection < 0)
            return (-band.RightHz, -band.LeftHz);
        if (profile.RfDirection > 0)
            return band;

        var halfWidthHz = (filters!.WidthHz ?? 0) / 2d;
        return (band.LeftHz - halfWidthHz, band.RightHz - halfWidthHz);
    }

    internal static (double LeftHz, double RightHz)? GetVisiblePassband(
        ReceiverFilterOsdState? filters, char? modeCode)
    {
        var passband = GetPassband(filters, modeCode);
        if (passband is not { } actualPassband)
            return null;

        var rangeHz = GetFrequencyRangeHz(modeCode);
        var leftHz = Math.Max(0d, actualPassband.LeftHz);
        var rightHz = Math.Min(rangeHz, actualPassband.RightHz);
        return rightHz > leftHz ? (leftHz, rightHz) : null;
    }

    internal static int FrequencyToPoint(double frequencyHz, int lowHz, int highHz)
    {
        if (highHz <= lowHz)
            throw new ArgumentOutOfRangeException(nameof(highHz));

        var normalized = Math.Clamp((frequencyHz - lowHz) / (highHz - lowHz), 0d, 1d);
        return (int)Math.Round(normalized * 1023d, MidpointRounding.AwayFromZero);
    }

    private static (int BaseCenterHz, bool ReverseShift, int RfDirection) GetPassbandProfile(char? modeCode) =>
        modeCode switch
        {
            '1' or '8' => (1500, true, -1),
            '2' or 'C' or 'E' => (1500, false, 1),
            '3' => (700, false, 1),
            '7' => (700, true, -1),
            '6' => (2125, true, -1),
            '9' => (2125, false, 1),
            '4' or '5' or 'A' or 'B' or 'D' or 'F' => (0, false, 0),
            _ => (1500, false, 1)
        };
}

internal static class FpgaSpectrumProtocol
{
    internal const int PointCount = 1024;
    internal const int DefaultFramesPerSecond = 30;
    private const byte ProtocolVersion = 0x01;
    private const byte SpectrumPacketType = 0x01;
    private const int SpectrumFrameBytes = 1 + 1 + 2 + 2 + PointCount + 2;

    internal static byte[] CreateSpectrumPacket(ReadOnlySpan<byte> amplitudes, ushort sequence)
    {
        if (amplitudes.Length != PointCount)
            throw new ArgumentException("Spectrum payload must contain exactly 1024 amplitudes.", nameof(amplitudes));

        var decoded = new byte[SpectrumFrameBytes];
        decoded[0] = ProtocolVersion;
        decoded[1] = SpectrumPacketType;
        decoded[2] = 0x00;
        decoded[3] = 0x04;
        decoded[4] = (byte)sequence;
        decoded[5] = (byte)(sequence >> 8);
        amplitudes.CopyTo(decoded.AsSpan(6, PointCount));
        var crc = CalculateCrc16(decoded.AsSpan(0, SpectrumFrameBytes - 2));
        decoded[^2] = (byte)crc;
        decoded[^1] = (byte)(crc >> 8);

        var encoded = CobsEncode(decoded);
        var framed = new byte[encoded.Length + 2];
        encoded.CopyTo(framed, 1);
        return framed;
    }

    internal static byte[] CreateAsciiFrame(byte command, ReadOnlySpan<byte> payload)
    {
        if (payload.Length > 255)
            throw new ArgumentOutOfRangeException(nameof(payload));

        return CallsignSerialConnection.CreateCommandFrame(command, payload);
    }

    internal static byte[] CreateRangeFrame(int lowHz, int highHz)
    {
        if (lowHz is < 0 or > ushort.MaxValue || highHz is < 1 or > ushort.MaxValue || highHz <= lowHz)
            throw new ArgumentOutOfRangeException(nameof(highHz));
        Span<byte> payload = stackalloc byte[4];
        WriteUInt16LittleEndian(payload, 0, lowHz);
        WriteUInt16LittleEndian(payload, 2, highHz);
        return CreateAsciiFrame(0x0B, payload);
    }

    internal static byte[][] CreateConfigurationFrames(FpgaSpectrumConfiguration config)
    {
        var frames = new byte[6][];
        frames[0] = CreateRangeFrame(config.RangeLowHz, config.RangeHighHz);
        frames[1] = CreateFilterFrame(0x0C, config.PassbandEnabled, config.PassbandLeft, config.PassbandRight);
        frames[2] = CreateFilterFrame(0x0D, config.NotchEnabled, config.NotchPosition, config.NotchRight);
        frames[3] = CreateFilterFrame(0x0E, config.ContourEnabled, config.ContourPosition, config.ContourWidth);
        frames[4] = CreateFilterTextFrame(config.WidthText, config.ShiftText, config.NotchText, config.ContourText);
        frames[5] = CreateAsciiFrame(0x0A, new[] { config.Enabled ? (byte)1 : (byte)0 });
        return frames;
    }

    internal static byte[] CreateFilterFrame(byte command, bool enabled, int first, int second)
    {
        if (command is not (0x0C or 0x0D or 0x0E))
            throw new ArgumentOutOfRangeException(nameof(command));
        if (first is < 0 or > 1023 || second is < 0 or > 1023)
            throw new ArgumentOutOfRangeException(nameof(first));

        Span<byte> payload = stackalloc byte[5];
        payload[0] = enabled ? (byte)1 : (byte)0;
        WriteUInt16LittleEndian(payload, 1, first);
        WriteUInt16LittleEndian(payload, 3, second);
        return CreateAsciiFrame(command, payload);
    }

    internal static byte[] CreateFilterTextFrame(
        string width, string shift, string notch, string contour)
    {
        var payload = new byte[68];
        var values = new[] { width, shift, notch, contour };
        for (var block = 0; block < values.Length; block++)
        {
            var value = values[block] ?? "N/A";
            if (value.Any(character => character is < ' ' or > '~'))
                throw new ArgumentException("Filter text must contain printable ASCII only.");
            var bytes = System.Text.Encoding.ASCII.GetBytes(value);
            var length = Math.Min(bytes.Length, 16);
            var offset = block * 17;
            payload[offset] = (byte)length;
            payload.AsSpan(offset + 1, 16).Fill((byte)' ');
            bytes.AsSpan(0, length).CopyTo(payload.AsSpan(offset + 1, 16));
        }
        return CreateAsciiFrame(0x0F, payload);
    }

    internal static byte[] ResampleSpectrum(ReadOnlySpan<float> dbSamples, int sampleRate, int lowHz, int highHz)
    {
        if (dbSamples.IsEmpty)
            throw new ArgumentException("No FFT data is available.", nameof(dbSamples));
        if (sampleRate <= 0 || lowHz < 0 || highHz <= lowHz)
            throw new ArgumentOutOfRangeException(nameof(highHz));

        var output = new byte[PointCount];
        var binHz = (double)sampleRate / (2d * dbSamples.Length);
        for (var point = 0; point < PointCount; point++)
        {
            var targetHz = lowHz + (double)(highHz - lowHz) * point / (PointCount - 1);
            double db;
            if (targetHz > sampleRate / 2d)
            {
                db = -100d;
            }
            else
            {
                var bin = targetHz / binHz;
                if (highHz - lowHz >= binHz * (PointCount - 1))
                {
                    var start = Math.Clamp((int)Math.Floor(bin), 0, dbSamples.Length - 1);
                    var endHz = lowHz + (double)(highHz - lowHz) * (point + 1) / (PointCount - 1);
                    var end = Math.Clamp((int)Math.Ceiling(endHz / binHz), start + 1, dbSamples.Length);
                    db = double.NegativeInfinity;
                    for (var index = start; index < end; index++)
                        db = Math.Max(db, SanitizeDb(dbSamples[index]));
                }
                else
                {
                    var lower = Math.Clamp((int)Math.Floor(bin), 0, dbSamples.Length - 1);
                    var upper = Math.Min(lower + 1, dbSamples.Length - 1);
                    var fraction = Math.Clamp(bin - lower, 0d, 1d);
                    var lowDb = SanitizeDb(dbSamples[lower]);
                    var highDbValue = SanitizeDb(dbSamples[upper]);
                    db = lowDb + (highDbValue - lowDb) * fraction;
                }
            }

            var normalized = Math.Clamp((db + 100d) / 100d, 0d, 1d);
            output[point] = (byte)Math.Clamp(
                (int)Math.Round(normalized * byte.MaxValue, MidpointRounding.AwayFromZero), 0, byte.MaxValue);
        }
        return output;
    }

    internal static ushort CalculateCrc16(ReadOnlySpan<byte> data)
    {
        ushort crc = 0xffff;
        foreach (var value in data)
        {
            crc ^= (ushort)(value << 8);
            for (var bit = 0; bit < 8; bit++)
                crc = (crc & 0x8000) != 0
                    ? (ushort)((crc << 1) ^ 0x1021)
                    : (ushort)(crc << 1);
        }
        return crc;
    }

    internal static byte[] CobsEncode(ReadOnlySpan<byte> data)
    {
        var output = new byte[data.Length + (data.Length / 254) + 1];
        var codeIndex = 0;
        var writeIndex = 1;
        byte code = 1;
        foreach (var value in data)
        {
            if (value == 0)
            {
                output[codeIndex] = code;
                codeIndex = writeIndex++;
                code = 1;
            }
            else
            {
                output[writeIndex++] = value;
                code++;
                if (code == 0xff)
                {
                    output[codeIndex] = code;
                    codeIndex = writeIndex++;
                    code = 1;
                }
            }
        }
        output[codeIndex] = code;
        Array.Resize(ref output, writeIndex);
        return output;
    }

    internal static FpgaSpectrumConfiguration CreateConfiguration(
        bool enabled, char? modeCode, ReceiverFilterOsdState? filters, int? sourceVfo = null)
    {
        var rangeHz = SpectrumFilterMapping.GetFrequencyRangeHz(modeCode);
        var passband = SpectrumFilterMapping.GetVisiblePassband(filters, modeCode);
        var passbandEnabled = passband.HasValue;
        var passbandLeft = passbandEnabled
            ? SpectrumFilterMapping.FrequencyToPoint(passband!.Value.LeftHz, 0, rangeHz)
            : 0;
        var passbandRight = passbandEnabled
            ? SpectrumFilterMapping.FrequencyToPoint(passband!.Value.RightHz, 0, rangeHz)
            : 0;

        var notchValid = filters?.NotchEnabled == true
            && filters.NotchHz is int notchHz && notchHz is >= 0 && notchHz <= rangeHz;
        var notchPosition = notchValid
            ? SpectrumFilterMapping.FrequencyToPoint(filters!.NotchHz!.Value, 0, rangeHz)
            : 0;
        var notchRight = notchValid ? Math.Min(1023, notchPosition + 4) : 0;

        var contourValid = filters?.ContourEnabled == true
            && filters.ContourHz is int contourHz && contourHz is >= 0 && contourHz <= rangeHz;
        var contourPosition = contourValid
            ? SpectrumFilterMapping.FrequencyToPoint(filters!.ContourHz!.Value, 0, rangeHz)
            : 0;
        var contourWidth = contourValid ? 64 : 0;

        return new FpgaSpectrumConfiguration(
            sourceVfo, modeCode, enabled, 0, rangeHz, passbandEnabled, passbandLeft, passbandRight,
            notchValid, notchPosition, notchRight, contourValid, contourPosition, contourWidth,
            FormatWidth(filters?.WidthHz),
            filters?.ShiftHz is int shiftHz ? FormatShift(shiftHz) : "N/A",
            FormatEnabledFrequency(filters?.NotchEnabled, filters?.NotchHz),
            FormatEnabledFrequency(filters?.ContourEnabled, filters?.ContourHz));
    }

    private static double SanitizeDb(float value) =>
        float.IsFinite(value) ? Math.Clamp(value, -100f, 0f) : -100d;

    private static string FormatWidth(int? widthHz)
    {
        if (widthHz is not int width)
            return "N/A";
        return width >= 1000
            ? (width / 1000d).ToString("0.0", CultureInfo.InvariantCulture) + " kHz"
            : width.ToString(CultureInfo.InvariantCulture) + " Hz";
    }

    private static string FormatShift(int shiftHz) =>
        (shiftHz > 0 ? "+" : string.Empty) + shiftHz.ToString(CultureInfo.InvariantCulture) + " Hz";

    private static string FormatEnabledFrequency(bool? enabled, int? frequencyHz) => enabled switch
    {
        false => "OFF",
        true when frequencyHz is int frequency =>
            frequency.ToString(CultureInfo.InvariantCulture) + " Hz",
        true => "N/A",
        _ => "N/A"
    };

    private static void WriteUInt16LittleEndian(Span<byte> destination, int offset, int value)
    {
        destination[offset] = (byte)value;
        destination[offset + 1] = (byte)(value >> 8);
    }
}
