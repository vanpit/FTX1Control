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
    int DataTimeoutMilliseconds,
    int FrequencySmoothingPercent = 15,
    int TemporalSmoothingPercent = 20);

internal static class FpgaWaterfallProtocol
{
    internal const int SampleCount = 1152;
    internal const int FullSdrRange = 0;
    internal static readonly int[] WidthOptionsHz =
        [FullSdrRange, 5_000, 10_000, 20_000, 25_000, 50_000, 100_000, 200_000, 500_000];

    internal static byte[] CreateDisplayEnableFrame(bool enabled) =>
        CallsignSerialConnection.CreateCommandFrame(0x15, new[] { enabled ? (byte)1 : (byte)0 });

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

internal sealed class TxMatrixWaterfall
{
    private const string Message = "PTT ON - TX IN PROGRESS";
    private const int GlyphWidth = 5;
    private const int GlyphHeight = 7;
    private const int TextScale = 6;
    private const int RainScale = 2;
    private const int RainCellHeight = 16;
    private const int MessagePeriod = 90;
    // The FPGA palette maps low values to blue and 128-191 to blue-green/green.
    private const byte TextIntensity = 172;
    private static readonly string GlyphCharacters = "ABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789- ";
    private static readonly byte[][] Glyphs =
    [
        [14, 17, 17, 31, 17, 17, 17], [30, 17, 17, 30, 17, 17, 30],
        [15, 16, 16, 16, 16, 16, 15], [30, 17, 17, 17, 17, 17, 30],
        [31, 16, 16, 30, 16, 16, 31], [31, 16, 16, 30, 16, 16, 16],
        [14, 17, 16, 23, 17, 17, 15], [17, 17, 17, 31, 17, 17, 17],
        [14, 4, 4, 4, 4, 4, 14], [7, 2, 2, 2, 18, 18, 12],
        [17, 18, 20, 24, 20, 18, 17], [16, 16, 16, 16, 16, 16, 31],
        [17, 27, 21, 21, 17, 17, 17], [17, 25, 21, 19, 17, 17, 17],
        [14, 17, 17, 17, 17, 17, 14], [30, 17, 17, 30, 16, 16, 16],
        [14, 17, 17, 17, 21, 18, 13], [30, 17, 17, 30, 20, 18, 17],
        [15, 16, 16, 14, 1, 1, 30], [31, 4, 4, 4, 4, 4, 4],
        [17, 17, 17, 17, 17, 17, 14], [17, 17, 17, 17, 17, 10, 4],
        [17, 17, 17, 21, 21, 21, 10], [17, 17, 10, 4, 10, 17, 17],
        [17, 17, 10, 4, 4, 4, 4], [31, 1, 2, 4, 8, 16, 31],
        [14, 17, 19, 21, 25, 17, 14], [4, 12, 4, 4, 4, 4, 14],
        [14, 17, 1, 2, 4, 8, 31], [30, 1, 1, 14, 1, 1, 30],
        [2, 6, 10, 18, 31, 2, 2], [31, 16, 16, 30, 1, 1, 30],
        [14, 16, 16, 30, 17, 17, 14], [31, 1, 2, 4, 8, 8, 8],
        [14, 17, 17, 14, 17, 17, 14], [14, 17, 17, 15, 1, 1, 14],
        [0, 0, 0, 31, 0, 0, 0], [0, 0, 0, 0, 0, 0, 0]
    ];
    private static readonly byte[][] MessageRows = CreateMessageRows();
    private readonly Random _random;
    private readonly RainColumn[] _columns;
    private uint _line;

    private sealed class RainColumn(int x)
    {
        internal readonly int X = x;
        internal readonly ushort[] Masks = new ushort[8 * RainCellHeight + 112];
        internal readonly byte[] Intensities = new byte[8 * RainCellHeight + 112];
        internal int Length;
        internal int Position;
    }

    internal TxMatrixWaterfall() : this(Random.Shared.Next()) { }

    internal TxMatrixWaterfall(int seed)
    {
        _random = new Random(seed);
        var columns = new System.Collections.Generic.List<RainColumn>();
        for (var x = _random.Next(2, 18); x + GlyphWidth * RainScale < FpgaWaterfallProtocol.SampleCount;
            x += _random.Next(20, 31))
        {
            var column = new RainColumn(x);
            PrepareColumn(column);
            column.Position = _random.Next(column.Length);
            columns.Add(column);
        }
        _columns = columns.ToArray();
    }

    internal void NextLine(Span<byte> output)
    {
        if (output.Length != FpgaWaterfallProtocol.SampleCount)
            throw new ArgumentException("Waterfall output must contain exactly 1152 samples.", nameof(output));

        for (var x = 0; x < output.Length; x++)
        {
            var noise = unchecked((uint)x * 0x9E3779B9u + _line * 0x85EBCA6Bu);
            noise ^= noise >> 16;
            noise *= 0x7FEB352Du;
            noise ^= noise >> 15;
            output[x] = (byte)(6 + noise % 17);
        }
        foreach (var column in _columns)
        {
            var mask = column.Masks[column.Position];
            var intensity = column.Intensities[column.Position];
            for (var x = 0; x < GlyphWidth * RainScale; x++)
                if ((mask & (1 << x)) != 0)
                    output[column.X + x] = intensity;
            if (++column.Position == column.Length)
                PrepareColumn(column);
        }

        var row = (int)(_line % MessagePeriod);
        if (row < GlyphHeight * TextScale)
        {
            var mask = MessageRows[GlyphHeight - 1 - row / TextScale];
            for (var x = 0; x < mask.Length; x++)
                if (mask[x] != 0)
                    output[x] = TextIntensity;
        }
        _line++;
    }

    private void PrepareColumn(RainColumn column)
    {
        Array.Clear(column.Masks);
        Array.Clear(column.Intensities);
        var characterCount = _random.Next(3, 9);
        var gap = _random.Next(32, 113);
        var peak = _random.Next(128, 149);
        column.Length = characterCount * RainCellHeight + gap;
        column.Position = 0;
        for (var character = 0; character < characterCount; character++)
        {
            var glyph = Glyphs[_random.Next(36)];
            var intensity = (byte)(68 + (peak - 68) * (character + 1) / characterCount);
            for (var row = 0; row < GlyphHeight * RainScale; row++)
            {
                var bits = glyph[GlyphHeight - 1 - row / RainScale];
                ushort mask = 0;
                for (var x = 0; x < GlyphWidth; x++)
                    if ((bits & (1 << (GlyphWidth - 1 - x))) != 0)
                        mask |= (ushort)(3 << (x * RainScale));
                var offset = character * RainCellHeight + row;
                column.Masks[offset] = mask;
                column.Intensities[offset] = intensity;
            }
        }
    }

    private static byte[][] CreateMessageRows()
    {
        var rows = Enumerable.Range(0, GlyphHeight)
            .Select(_ => new byte[FpgaWaterfallProtocol.SampleCount]).ToArray();
        var start = (FpgaWaterfallProtocol.SampleCount - Message.Length * (GlyphWidth + 1) * TextScale) / 2;
        for (var character = 0; character < Message.Length; character++)
        {
            var glyph = Glyphs[GlyphCharacters.IndexOf(Message[character])];
            for (var y = 0; y < GlyphHeight; y++)
                for (var x = 0; x < GlyphWidth; x++)
                    if ((glyph[y] & (1 << (GlyphWidth - 1 - x))) != 0)
                        rows[y].AsSpan(start + (character * (GlyphWidth + 1) + x) * TextScale, TextScale)
                            .Fill(1);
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
        SdrWaterfallLevels levels, Span<byte> output, byte[]? intensitySnapshot = null)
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
                long sum = intensitySnapshot is null ? 0 : intensitySnapshot[data[start]];
                var normalizedMaximum = intensitySnapshot is null ? (byte)0 : intensitySnapshot[data[start]];
                for (var bin = start + 1; bin < end; bin++)
                {
                    maximum = Math.Max(maximum, data[bin]);
                    if (intensitySnapshot is not null)
                    {
                        var normalized = intensitySnapshot[data[bin]];
                        sum += normalized;
                        normalizedMaximum = Math.Max(normalizedMaximum, normalized);
                    }
                }
                if (intensitySnapshot is not null)
                {
                    output[x] = SdrWaterfallLevels.NoisePreservingIntensity(sum, end - start, normalizedMaximum);
                    continue;
                }
                intensity = maximum;
            }
            else
            {
                var position = ((frequency0 + frequency1) / 2d - sourceLowHz) / binWidthHz - 0.5d;
                var lower = Math.Clamp((int)Math.Floor(position), 0, data.Length - 1);
                var upper = Math.Min(lower + 1, data.Length - 1);
                var fraction = Math.Clamp(position - lower, 0d, 1d);
                if (intensitySnapshot is not null)
                {
                    var normalized = intensitySnapshot[data[lower]]
                        + (intensitySnapshot[data[upper]] - intensitySnapshot[data[lower]]) * fraction;
                    output[x] = (byte)Math.Clamp((int)Math.Round(normalized, MidpointRounding.AwayFromZero), 0, 255);
                    continue;
                }
                intensity = data[lower] + (data[upper] - data[lower]) * fraction;
            }
            var value = (byte)Math.Clamp((int)Math.Round(intensity, MidpointRounding.AwayFromZero), 0, 255);
            output[x] = intensitySnapshot is null ? levels.NormalizeIntensity(value) : intensitySnapshot[value];
        }
    }
}
