using System;
using System.Buffers.Binary;

namespace FTX1Control.Services;

internal readonly record struct FtxSpectrumFrame(
    ushort ProtocolVersion,
    ushort Flags,
    uint SequenceNumber,
    uint StreamId,
    ulong TimestampUs,
    ulong CenterFrequencyHz,
    uint SampleRateHz,
    ushort FftSize,
    byte[] SpectrumData,
    bool FrequencyTrusted)
{
    internal SdrFrameTiming? DiagnosticTiming { get; init; }
    internal double BinSpacingHz => SampleRateHz / (double)FftSize;
    internal double FirstBinCenterHz => (double)CenterFrequencyHz - (SpectrumData.Length / 2) * BinSpacingHz;
    internal double LowerEdgeHz => FirstBinCenterHz - BinSpacingHz / 2;
    internal double UpperEdgeHz => FirstBinCenterHz + (SpectrumData.Length - 0.5) * BinSpacingHz;
}

internal static class FtxSpectrumProtocol
{
    public const uint HeaderSize = 40;
    private static readonly byte[] Magic = [(byte)'F', (byte)'T', (byte)'X', (byte)'S'];

    public static bool TryParse(byte[] datagram, out FtxSpectrumFrame frame) =>
        TryParse(datagram.AsSpan(), out frame);

    public static bool TryParse(ReadOnlySpan<byte> datagram, out FtxSpectrumFrame frame)
    {
        frame = default;
        if (datagram.Length < HeaderSize
            || !datagram[..4].SequenceEqual(Magic))
            return false;

        var protocolVersion = BinaryPrimitives.ReadUInt16LittleEndian(datagram[4..]);
        var flags = BinaryPrimitives.ReadUInt16LittleEndian(datagram[6..]);
        var sequenceNumber = BinaryPrimitives.ReadUInt32LittleEndian(datagram[8..]);
        var streamId = BinaryPrimitives.ReadUInt32LittleEndian(datagram[12..]);
        var timestampUs = BinaryPrimitives.ReadUInt64LittleEndian(datagram[16..]);
        var centerFrequencyHz = BinaryPrimitives.ReadUInt64LittleEndian(datagram[24..]);
        var sampleRateHz = BinaryPrimitives.ReadUInt32LittleEndian(datagram[32..]);
        var fftSize = BinaryPrimitives.ReadUInt16LittleEndian(datagram[36..]);
        var binCount = BinaryPrimitives.ReadUInt16LittleEndian(datagram[38..]);

        if (protocolVersion != 1
            || datagram.Length != HeaderSize + binCount
            || sampleRateHz == 0
            || fftSize == 0
            || binCount == 0
            || centerFrequencyHz == 0)
            return false;

        var spectrum = datagram.Slice((int)HeaderSize, binCount).ToArray();
        frame = new FtxSpectrumFrame(
            protocolVersion,
            flags,
            sequenceNumber,
            streamId,
            timestampUs,
            centerFrequencyHz,
            sampleRateHz,
            fftSize,
            spectrum,
            (flags & 0x0001) != 0);
        return true;
    }
}
