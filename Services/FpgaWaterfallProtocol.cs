using System;
using System.Globalization;
using System.Linq;
using System.Text;

namespace FTX1Control.Services;

public enum HdmiBottomPanelMode
{
    AudioSpectrum,
    SdrWaterfall
}

internal readonly record struct SdrWaterfallRange(long LowHz, long HighHz)
{
    internal long WidthHz => HighHz - LowHz;
}

internal sealed record HdmiWaterfallConfiguration(
    HdmiBottomPanelMode Mode,
    int FramesPerSecond,
    int WidthHz,
    long? ReceiveFrequencyHz,
    char? ModeCode,
    ReceiverFilterOsdState? Filters,
    bool ShowCenterLine,
    bool ShowBoundaryLines,
    int HighlightIntensityPercent,
    int DataTimeoutMilliseconds);

internal static class FpgaWaterfallProtocol
{
    internal const int SampleCount = 1152;
    internal const int FullSdrRange = 0;
    internal static readonly int[] WidthOptionsHz =
        [FullSdrRange, 5_000, 10_000, 20_000, 25_000, 50_000, 100_000, 200_000, 500_000];

    internal static byte[] CreateDisplayModeFrame(HdmiBottomPanelMode mode) =>
        CallsignSerialConnection.CreateCommandFrame(0x10,
            new[] { mode == HdmiBottomPanelMode.SdrWaterfall ? (byte)1 : (byte)0 });

    internal static byte[] CreateOverlayFrame(byte flags, byte strength, int center, int left, int right)
    {
        if ((flags & 0xF0) != 0)
            throw new ArgumentOutOfRangeException(nameof(flags));
        Span<byte> payload = stackalloc byte[14];
        payload[0] = flags;
        payload[1] = strength;
        WriteInt32LittleEndian(payload, 2, center);
        WriteInt32LittleEndian(payload, 6, left);
        WriteInt32LittleEndian(payload, 10, right);
        return CallsignSerialConnection.CreateCommandFrame(0x11, payload);
    }

    internal static byte[] CreateScaleFrame(uint rangeId, string left, string middle, string right)
    {
        Span<byte> payload = stackalloc byte[55];
        WriteUInt32LittleEndian(payload, 0, rangeId);
        var labels = new[] { left, middle, right };
        for (var index = 0; index < labels.Length; index++)
        {
            var label = labels[index];
            if (label.Length > 16 || label.Any(character => !IsSupportedLabelCharacter(character)))
                throw new ArgumentException("Scale labels must contain at most 16 supported ASCII characters.");
            var offset = 4 + 17 * index;
            payload[offset] = (byte)label.Length;
            payload.Slice(offset + 1, 16).Fill((byte)' ');
            Encoding.ASCII.GetBytes(label.AsSpan(), payload.Slice(offset + 1, label.Length));
        }
        return CallsignSerialConnection.CreateCommandFrame(0x12, payload);
    }

    internal static byte[] CreateClearFrame() =>
        CallsignSerialConnection.CreateCommandFrame(0x13, ReadOnlySpan<byte>.Empty);

    internal static byte[] CreateLineFrame(ushort sequence, uint rangeId, ReadOnlySpan<byte> samples)
    {
        if (samples.Length != SampleCount)
            throw new ArgumentException("Waterfall lines must contain exactly 1152 samples.", nameof(samples));

        const int payloadLength = 1158;
        const int packetLength = 1166;
        var packet = new byte[packetLength];
        packet[0] = 0x01;
        packet[1] = 0x11;
        WriteUInt16LittleEndian(packet, 2, payloadLength);
        WriteUInt16LittleEndian(packet, 4, sequence);
        WriteUInt32LittleEndian(packet, 6, rangeId);
        WriteUInt16LittleEndian(packet, 10, SampleCount);
        samples.CopyTo(packet.AsSpan(12, SampleCount));
        var crc = FpgaSpectrumProtocol.CalculateCrc16(packet.AsSpan(0, packetLength - 2));
        WriteUInt16LittleEndian(packet, packetLength - 2, crc);

        var encoded = FpgaSpectrumProtocol.CobsEncode(packet);
        var frame = new byte[encoded.Length + 2];
        encoded.CopyTo(frame, 1);
        return frame;
    }

    internal static int ToQ16_16(double position)
    {
        var scaled = Math.Round(position * 65536d, MidpointRounding.AwayFromZero);
        return (int)Math.Clamp(scaled, int.MinValue, int.MaxValue);
    }

    internal static string FormatFrequencyLabel(long frequencyHz) =>
        (frequencyHz / 1_000_000d).ToString("0.000", CultureInfo.InvariantCulture) + " MHz";

    private static bool IsSupportedLabelCharacter(char character) =>
        character is >= 'A' and <= 'Z'
            or >= 'a' and <= 'z'
            or >= '0' and <= '9'
            or ' ' or '.' or ',' or '+' or '-' or '/';

    private static void WriteUInt16LittleEndian(Span<byte> destination, int offset, int value)
    {
        destination[offset] = (byte)value;
        destination[offset + 1] = (byte)(value >> 8);
    }

    private static void WriteUInt32LittleEndian(Span<byte> destination, int offset, uint value)
    {
        destination[offset] = (byte)value;
        destination[offset + 1] = (byte)(value >> 8);
        destination[offset + 2] = (byte)(value >> 16);
        destination[offset + 3] = (byte)(value >> 24);
    }

    private static void WriteUInt32LittleEndian(byte[] destination, int offset, uint value) =>
        WriteUInt32LittleEndian(destination.AsSpan(), offset, value);

    private static void WriteUInt16LittleEndian(byte[] destination, int offset, int value) =>
        WriteUInt16LittleEndian(destination.AsSpan(), offset, value);

    private static void WriteInt32LittleEndian(Span<byte> destination, int offset, int value) =>
        WriteUInt32LittleEndian(destination, offset, unchecked((uint)value));
}

internal sealed class TxWaterfallText
{
    private const string Message = "PTT ON - TX IN PROGRESS";
    private const int PixelScale = 6;
    private const int GlyphWidth = 5;
    private const int GlyphHeight = 7;
    private const int LineSpacing = 48;
    private readonly byte[][] _rows = CreateRows();
    private int _line;

    internal void NextLine(Span<byte> output)
    {
        if (output.Length != FpgaWaterfallProtocol.SampleCount)
            throw new ArgumentException("Waterfall output must contain exactly 1152 samples.", nameof(output));

        var row = _line % (GlyphHeight * PixelScale + LineSpacing);
        output.Clear();
        if (row < GlyphHeight * PixelScale)
            _rows[GlyphHeight - 1 - row / PixelScale].CopyTo(output);
        _line = (_line + 1) % (GlyphHeight * PixelScale + LineSpacing);
    }

    private static byte[][] CreateRows()
    {
        var rows = Enumerable.Range(0, GlyphHeight)
            .Select(_ => new byte[FpgaWaterfallProtocol.SampleCount]).ToArray();
        var start = (FpgaWaterfallProtocol.SampleCount - Message.Length * (GlyphWidth + 1) * PixelScale) / 2;
        for (var character = 0; character < Message.Length; character++)
        {
            var glyph = Message[character] switch
            {
                'P' => new[] { 30, 17, 17, 30, 16, 16, 16 },
                'T' => new[] { 31, 4, 4, 4, 4, 4, 4 },
                'O' => new[] { 14, 17, 17, 17, 17, 17, 14 },
                'N' => new[] { 17, 25, 21, 19, 17, 17, 17 },
                '-' => new[] { 0, 0, 0, 31, 0, 0, 0 },
                'X' => new[] { 17, 17, 10, 4, 10, 17, 17 },
                'I' => new[] { 14, 4, 4, 4, 4, 4, 14 },
                'R' => new[] { 30, 17, 17, 30, 20, 18, 17 },
                'G' => new[] { 14, 17, 16, 23, 17, 17, 15 },
                'E' => new[] { 31, 16, 16, 30, 16, 16, 31 },
                'S' => new[] { 15, 16, 16, 14, 1, 1, 30 },
                ' ' => new int[GlyphHeight],
                _ => throw new InvalidOperationException("Unsupported TX waterfall character.")
            };
            for (var y = 0; y < GlyphHeight; y++)
                for (var x = 0; x < GlyphWidth; x++)
                    if ((glyph[y] & (1 << (GlyphWidth - 1 - x))) != 0)
                        rows[y].AsSpan(start + (character * (GlyphWidth + 1) + x) * PixelScale, PixelScale)
                            .Fill(byte.MaxValue);
        }
        return rows;
    }
}

internal sealed class SdrWaterfallPresenter
{
    private SdrWaterfallRange? _stableRange;

    internal bool TrySelectRange(FtxSpectrumFrame frame, long radioFrequencyHz, int requestedWidthHz,
        out SdrWaterfallRange range)
    {
        range = default;
        if (frame.SpectrumData.Length == 0 || frame.SampleRateHz == 0 || frame.FftSize == 0
            || requestedWidthHz < 0)
            return false;

        var binWidthHz = frame.SampleRateHz / (double)frame.FftSize;
        var sourceWidthHz = frame.SpectrumData.Length * binWidthHz;
        var exactSourceLowHz = (double)frame.CenterFrequencyHz - sourceWidthHz / 2d;
        var exactSourceHighHz = exactSourceLowHz + sourceWidthHz;
        var sourceLowHz = Math.Ceiling(exactSourceLowHz);
        var sourceHighHz = Math.Floor(exactSourceHighHz);
        if (radioFrequencyHz < exactSourceLowHz || radioFrequencyHz > exactSourceHighHz
            || sourceHighHz <= sourceLowHz)
            return false;

        var widthHz = requestedWidthHz == FpgaWaterfallProtocol.FullSdrRange
            ? sourceHighHz - sourceLowHz
            : Math.Min(requestedWidthHz, sourceHighHz - sourceLowHz);
        if (widthHz < 1)
            return false;

        if (_stableRange is { } previous
            && Math.Abs(previous.WidthHz - widthHz) < 1
            && previous.LowHz >= sourceLowHz
            && previous.HighHz <= sourceHighHz
            && radioFrequencyHz >= previous.LowHz + widthHz * 0.15
            && radioFrequencyHz <= previous.HighHz - widthHz * 0.15)
        {
            range = previous;
            return true;
        }

        var low = Math.Clamp(radioFrequencyHz - widthHz / 2d, sourceLowHz, sourceHighHz - widthHz);
        var high = low + widthHz;
        range = new SdrWaterfallRange(
            (long)Math.Round(low, MidpointRounding.AwayFromZero),
            (long)Math.Round(high, MidpointRounding.AwayFromZero));
        if (range.HighHz <= range.LowHz)
            return false;
        _stableRange = range;
        return true;
    }

    internal static bool CoversRange(FtxSpectrumFrame frame, SdrWaterfallRange range)
    {
        if (frame.SpectrumData.Length == 0 || frame.SampleRateHz == 0 || frame.FftSize == 0)
            return false;
        var sourceWidthHz = frame.SpectrumData.Length * (double)frame.SampleRateHz / frame.FftSize;
        var sourceLowHz = frame.CenterFrequencyHz - sourceWidthHz / 2d;
        var sourceHighHz = sourceLowHz + sourceWidthHz;
        return range.LowHz >= Math.Ceiling(sourceLowHz)
            && range.HighHz <= Math.Floor(sourceHighHz);
    }

    internal static byte[] CreateOverlayFrame(HdmiWaterfallConfiguration configuration,
        SdrWaterfallRange range)
    {
        var frequency = configuration.ReceiveFrequencyHz ?? 0;
        var passband = SpectrumFilterMapping.GetRfPassbandOffsets(
            configuration.Filters, configuration.ModeCode);
        var flags = (byte)(configuration.ShowCenterLine ? 1 : 0);
        var left = frequency;
        var right = frequency;
        if (passband is { } actualPassband)
        {
            left = frequency + (long)Math.Round(actualPassband.LeftHz, MidpointRounding.AwayFromZero);
            right = frequency + (long)Math.Round(actualPassband.RightHz, MidpointRounding.AwayFromZero);
            if (configuration.ShowBoundaryLines)
                flags |= 0x06;
            if (configuration.HighlightIntensityPercent > 0)
                flags |= 0x08;
        }
        var strength = (byte)Math.Clamp(
            (int)Math.Round(configuration.HighlightIntensityPercent * 255d / 100d,
                MidpointRounding.AwayFromZero), 0, 255);
        return FpgaWaterfallProtocol.CreateOverlayFrame(
            flags,
            strength,
            FpgaWaterfallProtocol.ToQ16_16((frequency - range.LowHz) / (double)range.WidthHz),
            FpgaWaterfallProtocol.ToQ16_16((left - range.LowHz) / (double)range.WidthHz),
            FpgaWaterfallProtocol.ToQ16_16((right - range.LowHz) / (double)range.WidthHz));
    }

    internal static byte[] CreateScaleFrame(uint rangeId, SdrWaterfallRange range) =>
        FpgaWaterfallProtocol.CreateScaleFrame(
            rangeId,
            FpgaWaterfallProtocol.FormatFrequencyLabel(range.LowHz),
            FpgaWaterfallProtocol.FormatFrequencyLabel(range.LowHz + range.WidthHz / 2),
            FpgaWaterfallProtocol.FormatFrequencyLabel(range.HighHz));

    internal static void Resample(FtxSpectrumFrame frame, SdrWaterfallRange range,
        SdrWaterfallLevels levels, Span<byte> output)
    {
        if (output.Length != FpgaWaterfallProtocol.SampleCount)
            throw new ArgumentException("Waterfall output must contain exactly 1152 samples.", nameof(output));
        if (!CoversRange(frame, range))
            throw new ArgumentException("The selected range is outside the source SDR data.", nameof(range));

        var data = frame.SpectrumData;
        var binWidthHz = frame.SampleRateHz / (double)frame.FftSize;
        var sourceWidthHz = data.Length * binWidthHz;
        var sourceLowHz = frame.CenterFrequencyHz - sourceWidthHz / 2d;
        var outputBinWidthHz = range.WidthHz / (double)output.Length;
        for (var x = 0; x < output.Length; x++)
        {
            var frequency0 = range.LowHz + x * outputBinWidthHz;
            var frequency1 = range.LowHz + (x + 1) * outputBinWidthHz;
            double intensity;
            if (outputBinWidthHz >= binWidthHz)
            {
                var start = Math.Clamp((int)Math.Floor((frequency0 - sourceLowHz) / binWidthHz), 0, data.Length - 1);
                var end = Math.Clamp((int)Math.Ceiling((frequency1 - sourceLowHz) / binWidthHz), start + 1, data.Length);
                byte maximum = data[start];
                for (var bin = start + 1; bin < end; bin++)
                    maximum = Math.Max(maximum, data[bin]);
                intensity = maximum;
            }
            else
            {
                var position = ((frequency0 + frequency1) / 2d - sourceLowHz) / binWidthHz - 0.5d;
                var lower = Math.Clamp((int)Math.Floor(position), 0, data.Length - 1);
                var upper = Math.Min(lower + 1, data.Length - 1);
                var fraction = Math.Clamp(position - lower, 0d, 1d);
                intensity = data[lower] + (data[upper] - data[lower]) * fraction;
            }
            output[x] = levels.NormalizeIntensity((byte)Math.Clamp(
                (int)Math.Round(intensity, MidpointRounding.AwayFromZero), 0, 255));
        }
    }
}
