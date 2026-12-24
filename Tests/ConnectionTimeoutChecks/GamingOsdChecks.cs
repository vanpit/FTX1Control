using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using FTX1Control.Services;
using FTX1Control.ViewModels;
using FTX1Control.Views;

internal static class GamingOsdChecks
{
    private static void Check(bool value, string label)
    {
        if (!value) throw new InvalidOperationException(label);
    }

    private static bool _native;
    private static void Pump(int ms)
    {
        using var cancellation = new CancellationTokenSource(ms);
        Dispatcher.UIThread.MainLoop(cancellation.Token);
        if (!_native) AvaloniaHeadlessPlatform.ForceRenderTimerTick(1);
    }

    internal static void Run(Func<EncoderTuningSettingsStore, MainViewModel> create, bool native = false)
    {
        _native = native;
        bool foreground = false, auto = false;
        using (var detector = new GamingFullscreen(active => auto = active, false, () => foreground))
        {
            foreground = true;
            detector.Check();
            Pump(340);
            Check(auto, "fullscreen entry");
            foreground = false;
            detector.Check();
            Pump(50);
            foreground = true;
            detector.Check();
            Pump(300);
            Check(auto, "transient Alt+Tab");
            foreground = false;
            detector.Check();
            Pump(350);
            Check(!auto, "fullscreen exit");
        }
        var target = new PixelRect(0, 0, 7680, 2160);
        Check(GamingFullscreen.Covers(new(-2, -1, 7682, 2162), target, 3)
            && !GamingFullscreen.Covers(new(0, 0, 7680, 2100), target, 3)
            && !GamingFullscreen.Covers(new(-7680, 0, 7680, 2160), target, 3), "fullscreen bounds");
        foreach (var scale in new[] { 1, 1.25, 1.5, 2 })
        {
            var top = GamingPanel.Dimensions(true, 0, target, scale);
            var bottom = GamingPanel.Dimensions(false, 0, target, scale);
            Check(top.Width * scale is >= 4600 and <= 5000 && bottom.Width * scale is >= 3200 and <= 3700, "G9 sizing");
        }
        foreach (var width in new[] { 1920, 2560, 3840 })
        {
            var panel = GamingPanel.Dimensions(false, 0, new(0, 0, width, 1080), 1.5);
            Check(panel.Width <= width / 1.5 && panel.Height >= 120, "responsive sizing");
        }
        foreach (var hz in new[] { 7000000, 7135000, 7199999 })
        {
            var (band, zoom) = EncoderOsdService.GamingRanges(hz, 20000, 6990000, 7250000);
            Check(band.StartHz == 7000000 && band.EndHz == 7200000 && zoom.StartHz >= band.StartHz
                && zoom.EndHz <= band.EndHz && zoom.EndHz - zoom.StartHz == 20000, "band edge " + hz);
        }
        var store = new EncoderTuningSettingsStore(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString(), "settings.json"));
        var profile = Path.GetTempFileName();
        try
        {
            File.WriteAllText(profile, """{"SsbSeekModifiers":7,"PinOsdShortcut":20486}""");
            var old = new EncoderTuningSettingsStore(profile).Load();
            Check((int)old.SsbSeekModifiers == 7 && (int)old.PinOsdShortcut == 20486
                && old.BandSelectModifiers == EncoderModifiers.None && old.HudPinShortcut == EncoderModifiers.None,
                "legacy bindings take precedence");
        }
        finally { File.Delete(profile); }
        var model = create(store);
        Check(model.GamingOsdMode == 0, "default");
        model.GamingOsdMode = 2;
        model.EncoderOsdEnabled = true;
        model.TransmitOsdEnabled = true;
        model.Dispose();
        model = create(store);
        Check(model.GamingOsdMode == 2, "reload");
        var tune = new EncoderOsdContent("VFO", new("7.135 000", "MHz", EncoderOsdValueKind.Frequency), 1,
            FrequencyHz: 7135000, ModeCode: '1', IsTuning: true, Filters: new(2400, 150, true, 1200, true, 1800));
        var af = new EncoderOsdContent("Volume", new("42", "%", EncoderOsdValueKind.Percentage), 2, EncoderAction: "MainVolume");
        foreach (var function in RadioEncoderFunctions.All)
        {
            var key = function.Id;
            var filter = key.StartsWith("filter.", StringComparison.Ordinal);
            var kind = key switch
            {
                "nb.level" or "dnr.level" or "proc.level" or "amc.level" => EncoderOsdValueKind.Level,
                "dLevel" => EncoderOsdValueKind.Decibels,
                "clar.offset" => EncoderOsdValueKind.Offset,
                "tx.power" => EncoderOsdValueKind.Power,
                "pinnedFrequency.select" => EncoderOsdValueKind.PinnedFrequency,
                "clar.mode" or "agc.mode" => EncoderOsdValueKind.Level,
                _ => EncoderOsdValueKind.Percentage
            };
            var content = tune with
            {
                IsFilterOverride = filter,
                EncoderOverrideFunction = key,
                FunctionName = function.ShortName,
                Value = new("5", "", kind)
            };
            var row = GamingReadout.Parameter(content, 100);
            Check(row.Name.Length > 0 && row.Value.Length > 0, "row " + key);
            if (key is not ("pinnedFrequency.select" or "clar.mode" or "agc.mode"))
                Check(row.Ratio is >= 0 and <= 1, "range " + key);
            if (key is "nb.level" or "dnr.level") Check(row.Ratio == .5, "NB and DNR range");
        }
        if (!native)
        {
            model.TuningOsdDurationSeconds = 1;
            using var shortcuts = new EncoderOsdService(model);
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
            object? Read(string field) => typeof(EncoderOsdService).GetField(field, flags)!.GetValue(shortcuts);
            void Key(int key, bool down) => EncoderKeyboardStateTracker.UpdateKeyState(key, down);
            void Toggle()
            {
                Key(0xA2, true); Key(0xA4, true); Key(0x50, true); Key(0x50, true);
                Key(0x50, false); Key(0xA4, false); Key(0xA2, false);
                Pump(320);
            }
            Toggle();
            var shown = (GamingHud)Read("_hud")!;
            Check(shown.Top.IsVisible && shown.Bottom.IsVisible && shown.VisibilityPin.Pinned, "hidden shortcut / repeat");
            Toggle();
            Check(!shown.VisibilityPin.Pinned && (long)Read("_idleDeadlineTimestamp")! > Stopwatch.GetTimestamp(), "shortcut unpin");
            Toggle();
            typeof(EncoderOsdService).GetMethod("Show", flags)!.Invoke(shortcuts, [af]);
            Pump(1250);
            Check(shown.Top.IsVisible && shown.Bottom.IsVisible && shown.VisibilityPin.Pinned, "pinned adjustment past timeout");
            model.IsTransmitting = true;
            Pump(100);
            model.IsTransmitting = false;
            Pump(model.TransmitOsdPostTxMilliseconds + 300);
            Check(shown.Top.IsVisible && shown.Bottom.IsVisible && shown.VisibilityPin.Pinned
                && Read("_idleDeadlineTimestamp") is 0L, "pinned TX/RX");
            Key(27, true); Key(27, false); Pump(400);
            Check(!shown.Top.IsVisible && !shown.Bottom.IsVisible && Read("_tuningOsdPinned") is false, "ESC clears pin");
            typeof(MainViewModel).GetField("_encoderOsdSequence", flags)!.SetValue(model, af.Sequence + 1);
            typeof(EncoderOsdService).GetMethod("Show", flags)!.Invoke(shortcuts, [af with { Sequence = af.Sequence + 1 }]);
            Check(!shown.Top.IsVisible && shown.Bottom.IsVisible, "compact before pin");
            Toggle();
            Check(shown.Top.IsVisible && shown.Bottom.IsVisible && shown.VisibilityPin.Pinned, "compact shortcut");
            Key(27, true); Key(27, false); Pump(350);
            var input = typeof(MainViewModel).GetMethod("OnEncoderInputAtTimestamp", flags)!;
            void Turn() => input.Invoke(model, [model.TuningEncoderDivider, 50, Stopwatch.GetTimestamp(), true, true, true, false, false]);
            Turn(); Pump(350); Turn(); Pump(30);
            Check(shown.Top.IsVisible && shown.Bottom.IsVisible && !shown.Animating && shown.Bands.Selecting
                && Read("_idleDeadlineTimestamp") is 0L, "band HUD hold");
            typeof(MainViewModel).GetMethod("UpdateEncoderDial", flags)!.Invoke(model, [EncoderModifiers.None, false]);
            Check(!shown.Bands.Selecting && (long)Read("_idleDeadlineTimestamp")! > Stopwatch.GetTimestamp(), "band HUD release");
            Pump(1450);
            Check(!shown.Top.IsVisible && !shown.Bottom.IsVisible, "released HUD timed out");
            model.TuningOsdDurationSeconds = 10;
        }
        using (var service = new EncoderOsdService(model))
        {
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
            object? Read(string field) => typeof(EncoderOsdService).GetField(field, flags)!.GetValue(service);
            void Call(string method, params object[] args) => typeof(EncoderOsdService).GetMethod(method, flags)!.Invoke(service, args);
            Call("Show", tune with { RefreshOnly = true });
            Check(Read("_hud") == null, "CAT refresh opened HUD");
            Call("Show", tune with
            {
                IsFilterOverride = true,
                ActiveFilterParameter = "filter.width",
                EncoderOverrideFunction = "filter.width"
            });
            Check(Read("_hud") is GamingHud { Top.IsVisible: false, Radio.Data.Value: "2400 Hz" }, "compact filter");
            Call("Show", af);
            var hud = (GamingHud)Read("_hud")!;
            Check(!hud.Top.IsVisible && hud.Bottom.IsVisible && hud.Radio.Data?.Name == "AF MAIN", "compact");
            Call("Show", tune with { Sequence = 3 });
            Pump(300);
            Check(hud.Top.IsVisible && hud.Bottom.IsVisible && !hud.Animating,
                $"full {hud.Top.IsVisible} {hud.Top.Progress} {hud.Bottom.Progress} {hud.Animating}");
            Call("Show", af with { Sequence = 4, EncoderAction = "SubVolume" });
            Check(hud.Radio.Data?.Name == "AF SUB" && Read("_smallWindow") == null, "AF SUB");
            model.IsTransmitting = true;
            Check(hud.Radio.Data?.Tx == true && hud.Top.IsVisible, "full TX");
            Call("Show", af with { Sequence = 5 });
            Call("HideSmallWindow");
            Check(hud.Radio.Data?.Tx == true, "TX priority");
            Call("HideNow");
            Pump(450);

            Check(!hud.Top.IsVisible && hud.Bottom.IsVisible, "compact TX");
            Call("AntennaRequested");
            Check(hud.Radio.Data?.Tune == true, "ANT TUNE");
            model.IsTransmitting = false;
            Pump(model.TransmitOsdPostTxMilliseconds + 280);
            Check(!hud.Bottom.IsVisible, "post TX");
            for (int i = 0; i < 5; i++)
            {
                Call("Show", tune with { Sequence = 6 + i });
                Pump(45);
                Call("HideNow");
                Pump(45);
            }
            Call("Show", tune with { Sequence = 12 });
            Pump(300);
            Check(hud.Top.Progress == 1 && hud.Bottom.Progress == 1, "reversal");
            void ClickPin()
            {
                if (native) { Call("OnTuningOsdPinRequested"); return; }
                var point = hud.VisibilityPin.TranslatePoint(new Point(hud.VisibilityPin.Bounds.Width / 2,
                    hud.VisibilityPin.Bounds.Height / 2), hud.Top)!.Value;
                hud.Top.MouseDown(point, Avalonia.Input.MouseButton.Left);
                hud.Top.MouseUp(point, Avalonia.Input.MouseButton.Left);
                hud.Top.MouseMove(new Point(-20, -20));
            }
            ClickPin();
            Check(Read("_idleDeadlineTimestamp") is 0L && hud.Radio.Data?.Pinned == true, "pin");
            ClickPin();
            Check(!hud.VisibilityPin.Pinned && ((long)Read("_idleDeadlineTimestamp")! > Stopwatch.GetTimestamp()
                || hud.Inside && Read("_cursorPausedIdleTimer") is true), "unpin and resume standard hover timeout");
            Call("Show", tune with
            {
                Sequence = 13,
                IsFilterOverride = true,
                ActiveFilterParameter = "filter.shift",
                EncoderOverrideFunction = "filter.shift"
            });
            Check(hud.Dsp.Active == "filter.shift" && hud.Top.IsVisible, "integrated DSP");
            Call("Show", tune with { Sequence = 14, FilterOverrideEnded = true });
            Check(hud.Dsp.Active == null && hud.Top.IsVisible, "restore DSP");
            if (!native) Call("HideNow");
            model.GamingOsdMode = 0;
            Check(Read("_hud") == null && !hud.Animating && (!native || Read("_window") is Window { IsVisible: true }), "classic migration");
            model.GamingOsdMode = 2;
            if (native) Check(Read("_window") is Window { IsVisible: false } && Read("_hud") is GamingHud, "return to gaming");
        }
        model.Dispose();

        if (!native) Capture(tune);
        Console.WriteLine("Gaming OSD checks passed.");
    }

    private static void Capture(EncoderOsdContent tune)
    {
        var dir = Environment.GetEnvironmentVariable("FTX_GAMING_PREVIEWS") ??
            Path.Combine(Path.GetTempPath(), "FTX1Control-Gaming");
        Directory.CreateDirectory(dir);
        using var hud = new GamingHud();
        var rx = new GamingReadout("7.135 000", "LSB", "S9+10", .62, "AF MAIN", "42 %", .42, false, false, false,
            "68 W", "1.3", "52 %", "SET 80 W   PEAK 74 W   00:17", .68, .1, .52, false, false);
        var tx = rx with { Tx = true, Name = "TX POWER", Value = "80 W", Ratio = .8 };
        hud.Bands.Active = "40 m";
        hud.Dsp.Filters = tune.Filters;
        hud.Audio.UpdateOverlay('1', tune.Filters);
        var random = new Random(17);
        hud.Audio.UpdateSpectrum(Enumerable.Range(0, 2048).Select(i =>
            (float)(-86 + random.Next(21) + 42 * Math.Exp(-Math.Pow((i - 95) / 60d, 2)))).ToArray(), 48000);
        hud.Present(true, rx);
        var pins = new[] { new PinnedFrequencyViewModel(7074000, '1', "LSB", () => { }, _ => { }, "SP1ABC") };
        var levels = new SdrWaterfallLevels();
        PanoramaSpectrumFrame Frame() => new(7000000, 25, Enumerable.Range(0, 8000).Select(i =>
            (byte)(62 + random.Next(21) + (i % (415 + i / 800 * 37) < 64 || i is > 5300 and < 5400
                ? random.Next(68) : 0))).ToArray());
        var lines = Enumerable.Range(1, 80).Select(i => new OsdWaterfallLine([Frame()], i)).ToArray();
        var (band, zoom) = EncoderOsdService.GamingRanges(7135000, 20000, 7000000, 7200000);
        foreach (var view in new[] { hud.Full, hud.Zoom })
        {
            var range = view == hud.Full ? band : zoom;
            view.Plot.ChangeRange(range);
            view.Plot.Update(7135000, Frame(), lines, levels, false, default);
            view.Plot.SetSsbDetections([new(7138000, SsbMode.Lsb, 1, 10, 2500, DateTime.UtcNow, DateTime.UtcNow)]);
            view.Overlay.Update(range, view == hud.Full ? zoom : null, 7135000, tune, pins);
        }
        void Save(Window window, string name)
        {
            using var bitmap = window.CaptureRenderedFrame() ?? throw new Exception("No bitmap");
            bitmap.Save(Path.Combine(dir, name + ".png"), PngBitmapEncoderOptions.Default);
        }
        Pump(500);
        var marker = new SsbDetection(7138000, SsbMode.Lsb, 1, 10, 2500, DateTime.UtcNow, DateTime.UtcNow);
        SsbDetection[] one = [marker], two = [marker with { FrequencyHz = 7139000 }];
        var watch = Stopwatch.StartNew();
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 1000; i++)
        {
            var list = i % 2 == 0 ? one : two;
            hud.Full.Plot.SetSsbDetections(list);
            hud.Zoom.Plot.SetSsbDetections(list);
        }
        var bytes = GC.GetAllocatedBytesForCurrentThread() - before;
        Console.WriteLine($"1000 paired marker submissions: {watch.Elapsed.TotalMilliseconds:F2} ms, {bytes} B (no painting)");
        Pump(120);
        void Pair(string name)
        {
            using var upper = hud.Top.CaptureRenderedFrame()!;
            using var lower = hud.Bottom.CaptureRenderedFrame()!;
            int w = Math.Max(upper.PixelSize.Width, lower.PixelSize.Width);
            using var preview = new RenderTargetBitmap(new PixelSize(w, upper.PixelSize.Height + lower.PixelSize.Height + 40));
            using (var dc = preview.CreateDrawingContext())
            {
                dc.DrawImage(upper, new Rect((w - upper.Size.Width) / 2, 0, upper.Size.Width, upper.Size.Height));
                dc.DrawImage(lower, new Rect((w - lower.Size.Width) / 2, upper.Size.Height + 40, lower.Size.Width, lower.Size.Height));
            }
            preview.Save(Path.Combine(dir, name + ".png"), PngBitmapEncoderOptions.Default);
        }
        Pair("full-rx");
        Save(hud.Top, "panorama");
        Save(hud.Bottom, "rx");
        hud.Bands.Selecting = true;
        hud.Bands.InvalidateVisual();
        hud.Present(true, rx with { Pinned = true });
        Pump(120);
        Save(hud.Top, "band-select-pinned");
        hud.Bands.Selecting = false;
        hud.Bands.InvalidateVisual();
        hud.Present(true, tx);
        Pump(300);
        Pair("full-tx");
        Save(hud.Bottom, "tx");
        hud.Present(false, rx);
        Pump(300);
        Save(hud.Bottom, "volume");
        hud.Present(false, tx);
        Pump(300);
        Save(hud.Bottom, "compact-tx");
        var renderer = typeof(HamBandPanoramaControl).GetField("_renderer", BindingFlags.NonPublic | BindingFlags.Instance)!;
        Check(renderer.GetValue(hud.Full.Plot) == null && renderer.GetValue(hud.Zoom.Plot) == null,
            "compact HUD retained an RF renderer");
        Console.WriteLine(dir);
    }
}
