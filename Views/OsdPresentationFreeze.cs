using System;
using System.Diagnostics;
using Avalonia.Threading;

namespace FTX1Control.Views;

[Flags]
internal enum OsdFreezeMode { None = 0, Panorama = 1, Rf = 2, Audio = 4, All = Panorama | Rf | Audio }

internal static class OsdPresentationFreeze
{
    private static OsdFreezeMode _mode = ReadFreezeMode();

    internal static event Action<OsdFreezeMode>? Changed;

    internal static bool IsFrozen(OsdFreezeMode stream) => (_mode & stream) != 0;

    internal static void SetFreeze(OsdFreezeMode mode)
    {
        Dispatcher.UIThread.VerifyAccess();
        if (_mode == mode)
            return;
        _mode = mode;
        Changed?.Invoke(mode);
    }

    private static OsdFreezeMode ReadFreezeMode()
    {
        var value = Environment.GetEnvironmentVariable("FTX1_OSD_FREEZE");
        if (string.IsNullOrWhiteSpace(value))
            return OsdFreezeMode.None;
        if (Enum.TryParse<OsdFreezeMode>(value, true, out var mode) && (mode & ~OsdFreezeMode.All) == 0)
            return mode;
        Trace.TraceError($"Invalid FTX1_OSD_FREEZE value '{value}'. Expected None, All, Panorama, Rf or Audio.");
        return OsdFreezeMode.None;
    }
}
