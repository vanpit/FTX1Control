using System;
using System.Collections.Generic;
using FTX1Control.Views;

internal static class OsdPresentationChecks
{
    internal static void CheckEnvironment()
    {
        var value = Environment.GetEnvironmentVariable("FTX1_OSD_FREEZE");
        var expected = string.IsNullOrEmpty(value) ? OsdFreezeMode.None
            : Enum.Parse<OsdFreezeMode>(value, true);
        foreach (var stream in new[] { OsdFreezeMode.Panorama, OsdFreezeMode.Rf, OsdFreezeMode.Audio })
            Assert(OsdPresentationFreeze.IsFrozen(stream) == ((expected & stream) != 0),
                $"FTX1_OSD_FREEZE={value} was not applied to {stream}.");
        Console.WriteLine($"OSD environment freeze mode {value ?? "(unset)"} passed.");
    }

    internal static void Run()
    {
        var changes = new List<OsdFreezeMode>();
        void Changed(OsdFreezeMode mode) => changes.Add(mode);
        OsdPresentationFreeze.SetFreeze(OsdFreezeMode.None);
        OsdPresentationFreeze.Changed += Changed;
        try
        {
            OsdPresentationFreeze.SetFreeze(OsdFreezeMode.All);
            Assert(OsdPresentationFreeze.IsFrozen(OsdFreezeMode.Panorama)
                && OsdPresentationFreeze.IsFrozen(OsdFreezeMode.Rf)
                && OsdPresentationFreeze.IsFrozen(OsdFreezeMode.Audio), "All did not freeze every stream.");
            OsdPresentationFreeze.SetFreeze(OsdFreezeMode.Rf);
            Assert(!OsdPresentationFreeze.IsFrozen(OsdFreezeMode.Panorama)
                && OsdPresentationFreeze.IsFrozen(OsdFreezeMode.Rf)
                && !OsdPresentationFreeze.IsFrozen(OsdFreezeMode.Audio), "Individual freeze modes interfere.");
            OsdPresentationFreeze.SetFreeze(OsdFreezeMode.Rf);
            OsdPresentationFreeze.SetFreeze(OsdFreezeMode.Panorama | OsdFreezeMode.Audio);
            Assert(changes.Count == 3, "Freeze changes were duplicated or omitted.");
        }
        finally
        {
            OsdPresentationFreeze.Changed -= Changed;
            OsdPresentationFreeze.SetFreeze(OsdFreezeMode.None);
        }
        Console.WriteLine("OSD independent freeze mode checks passed.");
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
