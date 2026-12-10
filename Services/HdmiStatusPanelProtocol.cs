using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Text;

namespace FTX1Control.Services;

public enum HdmiStatusLayoutMode
{
    Equal = 0,
    Fitted = 1
}

public readonly record struct HdmiStatusColor(byte R, byte G, byte B)
{
    public static HdmiStatusColor LightGray => new(200, 200, 200);
    public static HdmiStatusColor Cyan => new(64, 128, 255);
    public static HdmiStatusColor Green => new(64, 255, 64);
    public static HdmiStatusColor SMeterAboveS9 => new(74, 222, 128);
    public static HdmiStatusColor Inactive => new(128, 128, 128);
}

internal sealed record HdmiStatusPanelSettings(
    bool Enabled = false,
    int FieldCount = 5,
    string[]? ParameterIds = null,
    bool AutoScale = true,
    bool AutoShortenLabels = true,
    int LabelScale = 2,
    int ValueScale = 4,
    int LeftMargin = 16,
    int RightMargin = 16,
    int TopMargin = 16,
    int VerticalGap = 8,
    int HorizontalGap = 16,
    HdmiStatusLayoutMode LayoutMode = HdmiStatusLayoutMode.Equal,
    HdmiStatusColor? LabelColor = null,
    HdmiStatusColor? ValueColor = null,
    HdmiStatusColor? ActiveColor = null,
    HdmiStatusColor? InactiveColor = null,
    HdmiStatusColor? ModeColor = null);

public readonly record struct HdmiStatusValue(
    string Text,
    bool Available,
    bool? Active = null,
    HdmiStatusColor? Color = null);

internal sealed class HdmiStatusSMeterPeakWindow
{
    private readonly LinkedList<(int Value, long Timestamp)> _samples = new();
    private static readonly long WindowTicks = 2 * Stopwatch.Frequency;

    public int? Peak => _samples.First?.Value.Value;
    public long? NextExpiration => _samples.First is { } first
        ? first.Value.Timestamp + WindowTicks
        : null;

    public int? GetPeak(long timestamp)
    {
        for (var sample = _samples.First; sample is not null; sample = sample.Next)
        {
            if (timestamp - sample.Value.Timestamp < WindowTicks)
                return sample.Value.Value;
        }
        return null;
    }

    public void Observe(int value, long timestamp)
    {
        Expire(timestamp);
        while (_samples.Last is { } last && last.Value.Value <= value)
            _samples.RemoveLast();
        _samples.AddLast((value, timestamp));
    }

    public void Expire(long timestamp)
    {
        while (_samples.First is { } first && timestamp - first.Value.Timestamp >= WindowTicks)
            _samples.RemoveFirst();
    }

    public void Clear() => _samples.Clear();
}

public sealed record HdmiStatusPanelSnapshot(
    string? TxPower,
    string? Mode,
    bool DnrEnabled,
    int? DnrLevel,
    bool ProcessorEnabled,
    int? ProcessorLevel,
    int? MicrophoneGain,
    decimal? DLevel,
    int? NoiseBlankerLevel,
    int? MainRfGain,
    int? SubRfGain,
    int? MainSquelch,
    int? SubSquelch,
    int? WidthHz,
    int? ShiftHz,
    bool? NotchEnabled,
    int? NotchHz,
    bool? ContourEnabled,
    int? ContourHz,
    bool Split,
    decimal? Temperature,
    decimal? Vdd,
    string? SMeter = null,
    int? SMeterRaw = null);

public sealed record HdmiStatusParameter(
    string Id,
    string Name,
    string FullLabel,
    string ShortLabel,
    int MaxValueLength,
    Func<HdmiStatusPanelSnapshot, HdmiStatusValue> GetValue,
    bool IsActiveState = false);

internal sealed record HdmiStatusTextObject(
    int Id,
    int X,
    int Y,
    int Scale,
    HdmiStatusColor Color,
    string Text);

internal sealed record HdmiStatusLayout(
    int LabelScale,
    int ValueScale,
    IReadOnlyList<HdmiStatusTextObject> Objects,
    bool Valid,
    string? Error);

internal static class HdmiStatusPanelCatalog
{
    internal const int SMeterS9MaximumRaw = 125;

    private static readonly IReadOnlyList<HdmiStatusParameter> Parameters =
    [
        new("tx-power", "TX power", "TX POWER", "PWR", 6,
            s => new(s.TxPower is { Length: > 0 } text ? text : "--", s.TxPower is not null)),
        new("mode", "Mode", "MODE", "MODE", 3,
            s => new(s.Mode is { Length: > 0 } text ? text : "--", s.Mode is not null, null,
                HdmiStatusColor.Green)),
        new("s-meter", "S-METER", "S-METER", "S-METER", 5,
            s => new(FormatSMeterReading(s.SMeter), s.SMeter is not null, null,
                s.SMeterRaw is > SMeterS9MaximumRaw ? HdmiStatusColor.SMeterAboveS9 : null)),
        new("dnr", "Digital noise reduction", "DNR", "DNR", 2,
            s => s.DnrEnabled ? new(s.DnrLevel is int level ? level.ToString(CultureInfo.InvariantCulture) : "--",
                s.DnrLevel is not null, true) : new("OFF", true, false)),
        new("proc", "Speech processor", "PROC", "PROC", 3,
            s => s.ProcessorEnabled ? new(s.ProcessorLevel is int level ? level.ToString(CultureInfo.InvariantCulture) : "--",
                s.ProcessorLevel is not null, true) : new("OFF", true, false), true),
        new("mic-gain", "Microphone gain", "MIC GAIN", "MIC", 3,
            s => new(s.MicrophoneGain is int level ? level.ToString(CultureInfo.InvariantCulture) : "--",
                s.MicrophoneGain is not null)),
        new("d-level", "D level", "D-LEVEL", "D LVL", 7,
            s => new(s.DLevel is decimal level ? level.ToString("+0.0;-0.0;+0.0", CultureInfo.InvariantCulture) + " dB" : "--",
                s.DLevel is not null)),
        new("nb", "Noise blanker", "NB", "NB", 3,
            s => s.NoiseBlankerLevel is int level && level > 0
                ? new(level.ToString(CultureInfo.InvariantCulture), true, true)
                : new("OFF", s.NoiseBlankerLevel is not null, false), true),
        new("rf-gain-main", "RF gain MAIN", "RF GAIN MAIN", "RF M", 3,
            s => new(s.MainRfGain is int level ? level.ToString(CultureInfo.InvariantCulture) : "--", s.MainRfGain is not null)),
        new("rf-gain-sub", "RF gain SUB", "RF GAIN SUB", "RF S", 3,
            s => new(s.SubRfGain is int level ? level.ToString(CultureInfo.InvariantCulture) : "--", s.SubRfGain is not null)),
        new("squelch-main", "Squelch MAIN", "SQUELCH MAIN", "SQL M", 3,
            s => new(s.MainSquelch is int level ? level.ToString(CultureInfo.InvariantCulture) : "--", s.MainSquelch is not null)),
        new("squelch-sub", "Squelch SUB", "SQUELCH SUB", "SQL S", 3,
            s => new(s.SubSquelch is int level ? level.ToString(CultureInfo.InvariantCulture) : "--", s.SubSquelch is not null)),
        new("width", "Filter width", "WIDTH", "WIDTH", 5,
            s => new(s.WidthHz is int hz ? hz.ToString(CultureInfo.InvariantCulture) + " Hz" : "--", s.WidthHz is not null)),
        new("shift", "Filter shift", "SHIFT", "SHIFT", 6,
            s => new(s.ShiftHz is int hz ? (hz >= 0 ? "+" : "") + hz.ToString(CultureInfo.InvariantCulture) + " Hz" : "--", s.ShiftHz is not null)),
        new("notch", "Notch", "NOTCH", "NOTCH", 4,
            s => s.NotchEnabled == true
                ? new(s.NotchHz is int hz ? hz.ToString(CultureInfo.InvariantCulture) + " Hz" : "--", s.NotchHz is not null, true)
                : new("OFF", s.NotchEnabled is not null, false), true),
        new("contour", "Contour", "CONTOUR", "CONT", 4,
            s => s.ContourEnabled == true
                ? new(s.ContourHz is int hz ? hz.ToString(CultureInfo.InvariantCulture) + " Hz" : "--", s.ContourHz is not null, true)
                : new("OFF", s.ContourEnabled is not null, false), true),
        new("split", "Split", "SPLIT", "SPLIT", 3,
            s => new(s.Split ? "ON" : "OFF", true, s.Split), true),
        new("temp", "Temperature", "TEMP", "TEMP", 6,
            s => new(s.Temperature is decimal value ? value.ToString("0.0", CultureInfo.InvariantCulture) + " C" : "--", s.Temperature is not null)),
        new("vdd", "Supply voltage", "VDD", "VDD", 6,
            s => new(s.Vdd is decimal value ? value.ToString("0.0", CultureInfo.InvariantCulture) + " V" : "--", s.Vdd is not null))
    ];

    public static IReadOnlyList<HdmiStatusParameter> All => Parameters;
    public static HdmiStatusParameter? Find(string id) =>
        Parameters.FirstOrDefault(parameter => parameter.Id == id);

    public static IReadOnlyList<string> DefaultIds => ["tx-power", "mode", "dnr", "proc", "mic-gain"];

    private static string FormatSMeterReading(string? reading) => reading switch
    {
        null or "--" => "--",
        _ when reading.StartsWith("S9+", StringComparison.Ordinal) =>
            reading[2..].Replace(" ", string.Empty).ToUpperInvariant(),
        _ => reading
    };
}

internal static class HdmiStatusPanelLayout
{
    private const int LeftSafe = 16;
    private const int TopSafe = 16;
    private const int RightSafe = 1040;
    private const int BottomSafe = 208;
    private static readonly int[] Scales = [8, 6, 4, 3, 2, 1];

    public static HdmiStatusLayout Calculate(HdmiStatusPanelSettings settings,
        IReadOnlyList<HdmiStatusParameter> fields, HdmiStatusPanelSnapshot snapshot)
    {
        if (fields.Count is < 1 or > 8)
            return new(1, 1, [], false, "Liczba pol panelu musi byc od 1 do 8.");
        if (settings.LeftMargin < 0 || settings.RightMargin < 0 || settings.TopMargin < 0
            || settings.VerticalGap < 0 || settings.HorizontalGap < 0)
            return new(1, 1, [], false, "Marginesy i odstepy nie moga byc ujemne.");

        var availableLeft = LeftSafe + settings.LeftMargin;
        var availableRight = RightSafe - settings.RightMargin;
        var availableWidth = availableRight - availableLeft;
        var top = TopSafe + settings.TopMargin;
        if (availableWidth <= 0 || top >= BottomSafe)
            return new(1, 1, [], false, "Marginesy wykluczaja obszar panelu.");

        var widths = new double[fields.Count];
        if (settings.LayoutMode == HdmiStatusLayoutMode.Fitted)
        {
            for (var i = 0; i < fields.Count; i++)
            {
                var labelLength = settings.AutoShortenLabels
                    ? fields[i].FullLabel.Length
                    : fields[i].FullLabel.Length;
                widths[i] = Math.Max(labelLength, fields[i].MaxValueLength);
            }
            var sum = widths.Sum();
            var gapTotal = settings.HorizontalGap * (fields.Count - 1);
            var availableForFields = availableWidth - gapTotal;
            if (availableForFields <= 0)
                return new(1, 1, [], false, "Minimalny odstep poziomy jest za duzy.");
            var extra = availableForFields - sum * 4;
            if (extra < 0)
                extra = 0;
            for (var i = 0; i < widths.Length; i++)
                widths[i] = widths[i] * 4 + extra / widths.Length;
        }
        else
        {
            var equal = (availableWidth - settings.HorizontalGap * (fields.Count - 1)) / (double)fields.Count;
            for (var i = 0; i < widths.Length; i++) widths[i] = equal;
        }

        if (widths.Any(width => width < 1))
            return new(1, 1, [], false, "Pola nie mieszczą się w dostępnym obszarze.");

        int labelScale;
        int valueScale;
        if (settings.AutoScale)
        {
            valueScale = 1;
            labelScale = 1;
            foreach (var candidateValue in Scales)
            {
                foreach (var candidateLabel in Scales.Where(scale => scale <= candidateValue))
                {
                    var fits = fields.Select((field, index) =>
                    {
                        var label = settings.AutoShortenLabels
                            ? GetAutoLabel(field, candidateLabel, candidateValue)
                            : field.FullLabel;
                        var value = field.Id == "s-meter"
                            ? "+60DB"
                            : NormalizeValue(field.GetValue(snapshot).Text);
                        var labelWidth = 6 * candidateLabel * label.Length;
                        var valueWidth = 6 * candidateValue * value.Length;
                        return labelWidth <= widths[index] && valueWidth <= widths[index];
                    }).All(fits => fits);
                    var verticalFits = top + 7 * candidateLabel + settings.VerticalGap + 7 * candidateValue <= BottomSafe;
                    if (fits && verticalFits)
                    {
                        if (candidateValue > valueScale || (candidateValue == valueScale && candidateLabel > labelScale))
                        {
                            valueScale = candidateValue;
                            labelScale = candidateLabel;
                        }
                    }
                }
            }
        }
        else
        {
            if (!Scales.Contains(settings.LabelScale) || !Scales.Contains(settings.ValueScale)
                || settings.LabelScale > settings.ValueScale)
                return new(1, 1, [], false, "Nieobsługiwana skala czcionki.");
            labelScale = settings.LabelScale;
            valueScale = settings.ValueScale;
        }

        var objects = new List<HdmiStatusTextObject>(fields.Count * 2);
        var x = availableLeft;
        for (var i = 0; i < fields.Count; i++)
        {
            var field = fields[i];
            var value = NormalizeValue(field.GetValue(snapshot).Text);
            var label = settings.AutoShortenLabels
                ? GetAutoLabel(field, labelScale, valueScale)
                : field.FullLabel;
            var fieldWidth = (int)Math.Round(widths[i]);
            var labelWidth = 6 * labelScale * label.Length;
            var valueWidth = 6 * valueScale * value.Length;
            var labelX = x + (fieldWidth - labelWidth) / 2;
            var valueX = x + (fieldWidth - valueWidth) / 2;
            if (labelX < availableLeft || valueX < availableLeft
                || labelX + labelWidth > availableRight || valueX + valueWidth > availableRight
                || top + 7 * labelScale + settings.VerticalGap + 7 * valueScale > BottomSafe)
                return new(labelScale, valueScale, [], false,
                    "Reczna skala lub marginesy uniemożliwiają poprawne rozmieszczenie panelu.");

            var valueState = field.GetValue(snapshot);
            var valueColor = valueState.Color ?? (
                valueState.Active is true ? settings.ActiveColor ?? HdmiStatusColor.Green
                : valueState.Active is false ? settings.InactiveColor ?? HdmiStatusColor.Inactive
                : settings.ValueColor ?? HdmiStatusColor.Cyan);
            objects.Add(new HdmiStatusTextObject(i * 2, labelX, top, labelScale,
                settings.LabelColor ?? HdmiStatusColor.LightGray, label));
            objects.Add(new HdmiStatusTextObject(i * 2 + 1, valueX,
                top + 7 * labelScale + settings.VerticalGap, valueScale, valueColor, value));
            x += fieldWidth + settings.HorizontalGap;
        }
        return new(labelScale, valueScale, objects, true, null);
    }

    private static string NormalizeValue(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "--";
        var printable = new string(text.Where(character => character is >= ' ' and <= '~').ToArray()).Trim();
        return printable.Length == 0 ? "--" : printable.Length <= 16 ? printable : printable[..16];
    }

    private static string GetAutoLabel(HdmiStatusParameter field, int labelScale, int valueScale)
    {
        if (field.FullLabel.Length <= 8 || 6 * labelScale * field.FullLabel.Length <= 160)
            return field.FullLabel;
        return field.ShortLabel;
    }
}

internal static class HdmiStatusPanelProtocol
{
    private const byte ProtocolVersion = 0x01;
    private const byte MessageType = 0x20;
    private const byte PanelFormatVersion = 0x01;

    public static byte[] CreateFrame(IReadOnlyList<HdmiStatusTextObject> objects,
        bool visible, ushort sequence)
    {
        if (objects.Count > 16)
            throw new ArgumentOutOfRangeException(nameof(objects));
        var payload = new byte[4 + 27 * objects.Count];
        payload[0] = PanelFormatVersion;
        payload[1] = visible ? (byte)1 : (byte)0;
        payload[2] = (byte)objects.Count;
        payload[3] = 0;

        var rectangles = new List<(int X, int Y, int Right, int Bottom)>();
        var objectIds = new HashSet<int>();
        for (var i = 0; i < objects.Count; i++)
        {
            var item = objects[i];
            if (!objectIds.Add(item.Id) || item.Id is < 0 or > 15)
                throw new ArgumentOutOfRangeException(nameof(objects));
            if (item.X is < 0 or > 1279 || item.Y is < 0 or > 719)
                throw new ArgumentOutOfRangeException(nameof(objects));
            if (item.Scale is not (1 or 2 or 3 or 4 or 6 or 8))
                throw new ArgumentOutOfRangeException(nameof(objects));
            var text = Encoding.ASCII.GetBytes(NormalizeText(item.Text));
            if (text.Length > 16 || text.Any(character => character is < 0x20 or > 0x7E))
                throw new ArgumentException("Status text must contain printable ASCII.", nameof(objects));
            var right = item.X + 6 * item.Scale * text.Length;
            var bottom = item.Y + 7 * item.Scale;
            for (var j = 0; j < rectangles.Count; j++)
            {
                var (x, y, existingRight, existingBottom) = rectangles[j];
                if (item.X < existingRight && x < right && item.Y < existingBottom && y < bottom)
                    throw new InvalidOperationException("Status text rectangles overlap.");
            }
            if (text.Length > 0) rectangles.Add((item.X, item.Y, right, bottom));

            var offset = 4 + i * 27;
            payload[offset] = (byte)item.Id;
            payload[offset + 1] = (byte)item.X;
            payload[offset + 2] = (byte)(item.X >> 8);
            payload[offset + 3] = (byte)item.Y;
            payload[offset + 4] = (byte)(item.Y >> 8);
            payload[offset + 5] = (byte)item.Scale;
            payload[offset + 6] = item.Color.R;
            payload[offset + 7] = item.Color.G;
            payload[offset + 8] = item.Color.B;
            payload[offset + 9] = 1;
            payload[offset + 10] = (byte)text.Length;
            text.CopyTo(payload, offset + 11);
            for (var padding = offset + 11 + text.Length; padding < offset + 27; padding++)
                payload[padding] = (byte)' ';
        }

        var packet = new byte[8 + payload.Length];
        packet[0] = ProtocolVersion;
        packet[1] = MessageType;
        packet[2] = (byte)payload.Length;
        packet[3] = (byte)(payload.Length >> 8);
        packet[4] = (byte)sequence;
        packet[5] = (byte)(sequence >> 8);
        payload.CopyTo(packet, 6);
        var crc = FpgaSpectrumProtocol.CalculateCrc16(packet.AsSpan(0, packet.Length - 2));
        packet[^2] = (byte)crc;
        packet[^1] = (byte)(crc >> 8);

        var encoded = FpgaSpectrumProtocol.CobsEncode(packet);
        var frame = new byte[encoded.Length + 2];
        frame[0] = 0;
        encoded.CopyTo(frame, 1);
        frame[^1] = 0;
        return frame;
    }

    private static string NormalizeText(string text)
    {
        var normalized = new string(text.Where(character => character is >= ' ' and <= '~').ToArray());
        return normalized.Length <= 16 ? normalized : normalized[..16];
    }
}
