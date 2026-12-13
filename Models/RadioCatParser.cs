using System;
using System.Globalization;

namespace FTX1Control.Models;

internal static class RadioCatParser
{
    internal static string? GetModeDisplay(char modeCode) =>
        char.ToUpperInvariant(modeCode) switch
        {
            '1' => "LSB",
            '2' => "USB",
            '3' => "CW-U",
            '4' => "FM",
            '5' => "AM",
            '6' => "RTTY-L",
            '7' => "CW-L",
            '8' => "DATA-L",
            '9' => "RTTY-U",
            'A' => "DATA-FM",
            'B' => "FM-N",
            'C' => "DATA-U",
            'D' => "AM-N",
            'E' => "PSK",
            'F' => "DATA-FM-N",
            'H' => "C4FM-DN",
            'I' => "C4FM-VW",
            _ => null
        };

    internal static bool TryParseVfoMode(string message, out int vfo, out string modeDisplay)
    {
        vfo = -1;
        modeDisplay = string.Empty;
        if (message.Length != 4
            || !message.StartsWith("MD", StringComparison.OrdinalIgnoreCase)
            || message[2] is not ('0' or '1')
            || GetModeDisplay(message[3]) is not string display)
            return false;

        vfo = message[2] - '0';
        modeDisplay = display;
        return true;
    }

    internal static bool TryParseVfoInformation(
        string message, out int vfo, out int frequencyHz, out char modeCode, out bool? isMemory)
    {
        vfo = -1;
        frequencyHz = 0;
        modeCode = '\0';
        isMemory = null;
        if (message.Length != 29
            || (!message.StartsWith("IF", StringComparison.OrdinalIgnoreCase)
                && !message.StartsWith("OI", StringComparison.OrdinalIgnoreCase))
            || message[16] is not ('+' or '-')
            || !int.TryParse(message.AsSpan(7, 9), NumberStyles.None, CultureInfo.InvariantCulture, out frequencyHz)
            || GetModeDisplay(message[23]) is null
            || (message[24] is not ('0' or '1')
                && !(message.StartsWith("IF", StringComparison.OrdinalIgnoreCase)
                    && char.ToUpperInvariant(message[24]) == 'P')))
            return false;

        vfo = message.StartsWith("IF", StringComparison.OrdinalIgnoreCase) ? 0 : 1;
        modeCode = char.ToUpperInvariant(message[23]);
        isMemory = message[24] switch
        {
            '0' => false,
            '1' => true,
            _ => null
        };
        return true;
    }
}
