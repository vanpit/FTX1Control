namespace FTX1Control.Services;

internal static class ReceiverReference
{
    // USB routing: left = MAIN, right = SUB. Do not infer it from TX VFO.
    internal static int? ReceiveHz(int channel, int? main, int? sub, int? clarMode, int? offset)
    {
        var dial = channel switch { 0 => main, 1 => sub, _ => null };
        return clarMode switch { 0 or 2 => dial, 1 or 3 => dial + offset, _ => null };
    }
}
