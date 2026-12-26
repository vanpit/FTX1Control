using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.LogicalTree;
using Avalonia.Media;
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

    [System.Runtime.InteropServices.DllImport("user32")]
    private static extern bool IsWindowVisible(nint window);

    internal static void CheckGlow()
    {
        _native = true;
        var mask = new byte[135 * 246];
        GamingGlow.BuildMask(mask, 216, 30, 26, 49, 105, 80);
        Check(mask[80 * 135 + 65] < 10 && mask[79 * 135 + 65] == 255, "step");
        Check(mask[215 * 135] == 255 && mask[^1] >= 250, "falloff");
        var palette = new int[256];
        foreach (var brush in new[] { GamingArt.Lime, GamingArt.Red, GamingArt.Amber })
        {
            var color = ((Avalonia.Media.ISolidColorBrush)brush).Color;
            GamingGlow.Tint(palette, color);
            Check(palette[255] == 0, "transparent interior");
            foreach (int background in new[] { 0, 255 })
            {
                double Composite(int i, int shift) => background + .35 *
                    (((palette[i] >> shift) & 255) - background * (palette[i] >>> 24) / 255d);
                int dominant = color.G == 255 ? 8 : 16;
                Check(Composite(0, dominant) > Composite(0, 0) && Composite(255, dominant) == background,
                    "accent on light/dark");
                if (background == 0)
                    Check(Composite(0, dominant) is > 48 and < 54 && Composite(128, dominant) is > 12 and < 17,
                        "default opacity");
            }
        }

        using var hud = new GamingHud();
        var rx = new GamingReadout("7.135", "LSB", "S9", .6, "AF", "40%", .4, false, false, false,
            new("60 W", "1.1", "40%", .6, .1, .4, false, false, false), "", false);
        var tx = rx with { Tx = true };
        var tune = rx with { Tune = true };
        hud.Present(true, rx);
        Pump(500);
        var top = hud.Top;
        var bottom = hud.Bottom;
        void Verify(GamingPanel panel, bool upper)
        {
            nint edge = panel.Glow!.EdgeHandle;
            Check(IsWindowVisible(edge), "visible layered edge");
            var size = PixelSize.FromSize(panel.ClientSize, panel.RenderScaling);
            var point = new OsdNativeChecks.Point(panel.Position.X + size.Width / 2,
                panel.Position.Y + (upper ? size.Height + 3 : -3));
            var hit = OsdNativeChecks.WindowFromPoint(point);
            OsdNativeChecks.GetWindowThreadProcessId(hit, out uint pid);
            Check(hit != 0 && hit != edge && pid != 0 && pid != Environment.ProcessId, "cross-process halo hit test");
            point = new OsdNativeChecks.Point(panel.Position.X + size.Width / 2, panel.Position.Y + size.Height / 2);
            hit = OsdNativeChecks.WindowFromPoint(point);
            OsdNativeChecks.GetWindowThreadProcessId(hit, out pid);
            Check(hit != 0 && pid != 0 && pid != Environment.ProcessId, "cross-process panel hit test");
        }
        Verify(top, true);
        Verify(bottom, false);
        int builds = bottom.Glow!.Generations;
        foreach (var data in new[] { tx, tune, rx })
        {
            hud.Present(true, data);
            Pump(70);
            Check(bottom.Shell.Accent == data.Accent && top.Shell.Accent == GamingArt.Lime
                && bottom.Glow.Generations == builds, "independent accents / cached mask");
        }
        Console.WriteLine($"Screen: {top.Screens.Primary!.Bounds}; buffers: {top.Glow!.BufferBytes + bottom.Glow.BufferBytes} B");
        void Measure(int intensity)
        {
            hud.GlowIntensity = intensity;
            var alternate = rx with { Frequency = "7.136" };
            for (int i = 0; i < 200; i++) hud.Present(true, i % 2 == 0 ? alternate : rx);
            int start = bottom.Glow?.Generations ?? 0;
            var watch = Stopwatch.StartNew();
            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 10000; i++) hud.Present(true, i % 2 == 0 ? alternate : rx);
            long bytes = GC.GetAllocatedBytesForCurrentThread() - before;
            Console.WriteLine($"{intensity}%: 10k submissions {watch.Elapsed.TotalMilliseconds:F2} ms, {bytes} B");
            using var target = new RenderTargetBitmap(PixelSize.FromSize(bottom.ClientSize, bottom.RenderScaling),
                new Vector(96, 96) * bottom.RenderScaling);
            target.Render(bottom.Shell);
            watch.Restart();
            before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 50; i++) target.Render(bottom.Shell);
            bytes = GC.GetAllocatedBytesForCurrentThread() - before;
            Console.WriteLine($"offscreen bottom shell: {watch.Elapsed.TotalMilliseconds / 50:F3} ms, {bytes / 50} B");
            watch.Restart();
            before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 1; i <= 100; i++) { top.Move(i / 100d); bottom.Move(i / 100d); }
            bytes = GC.GetAllocatedBytesForCurrentThread() - before;
            Console.WriteLine($"pair slide submission: {watch.Elapsed.TotalMilliseconds / 100:F3} ms, {bytes / 100} B");
            Check((bottom.Glow?.Generations ?? 0) == start, "no regeneration on data or slide");
        }
        Measure(0);
        Measure(35);
        Measure(0);
        Measure(35);
        builds = bottom.Glow!.Generations;
        hud.SetTheme(GamingTheme.NeonGlass, 30, 80);
        hud.Activity();
        Pump(230);
        Check(bottom.Glass.Opacity == .8 && bottom.Glow.Generations == builds, "glass reuses halo");
        Verify(top, true);
        Verify(bottom, false);
        Measure(35);
        foreach (var data in new[] { rx, tx, tune })
        {
            hud.Present(false, data);
            Pump(350);
            Check(!IsWindowVisible(top.Glow!.EdgeHandle) && bottom.Shell.Accent == data.Accent, "compact");
            Verify(bottom, false);
        }
        hud.Present(false, null);
        Pump(300);
        Check(!IsWindowVisible(bottom.Glow!.EdgeHandle), "hidden");
        Console.WriteLine("Gaming glow checks passed.");
    }

    private static bool _native;
    private static void Pump(int ms)
    {
        using var cancellation = new CancellationTokenSource(ms);
        Dispatcher.UIThread.MainLoop(cancellation.Token);
        if (!_native) AvaloniaHeadlessPlatform.ForceRenderTimerTick(1);
    }

    internal static void Run(Func<EncoderTuningSettingsStore, MainViewModel> create, bool native = false, bool metersOnly = false)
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
            detector.Pause(true);
            Pump(400);
            Check(auto, "editor cancelled pending Auto exit");
            detector.Pause(false);
            Pump(350);
            Check(!auto, "Auto resumed after editing");
            foreground = true;
            detector.Check();
            Pump(350);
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
            Check(old.EscapeHidesOsd, "Escape hides OSD by default in existing profiles");
            Check((int)old.SsbSeekModifiers == 7 && (int)old.PinOsdShortcut == 20486
                && old.BandSelectModifiers == EncoderModifiers.None && old.HudPinShortcut == EncoderModifiers.None,
                "legacy bindings take precedence");
        }
        finally { File.Delete(profile); }
        var model = create(store);
        Check(model.GamingOsdMode == 0 && model.GamingGlowIntensity == 35, "default");
        Check(model.GamingColorScheme == 0 && model.GamingIdleOpacity == 30 && model.GamingActiveOpacity == 80, "theme defaults");
        var settings = new OsdSettingsView { DataContext = model };
        var escapeHidesOsd = settings.FindControl<CheckBox>("EscapeHidesOsdCheckBox")!;
        Check(escapeHidesOsd.IsChecked == true, "Escape checkbox defaults to checked");
        escapeHidesOsd.IsChecked = false;
        Check(!model.EscapeHidesOsd, "Escape checkbox updates the setting");
        var scheme = settings.GetLogicalDescendants().OfType<ComboBox>()
            .Single(c => c.Items.OfType<ComboBoxItem>().Any(item => item.Content as string == "Neon Glass"));
        var opacity = settings.GetLogicalDescendants().OfType<Slider>()
            .Where(s => s.Minimum == 10 && s.Maximum == 100 && s.TickFrequency == 5).ToArray();
        Check(scheme.SelectedIndex == 0 && opacity.Length == 2, "scheme and opacity controls");
        model.GamingOsdMode = 1;
        scheme.SelectedIndex = 1;
        Check(model.GamingGlassEnabled && model.GamingEnabled && opacity[0].Value == 30 && opacity[1].Value == 80, "Auto settings");
        opacity[0].Value = 10;
        opacity[1].Value = 100;
        settings.DataContext = null;
        model.GamingGlowIntensity = 53;
        model.GamingOsdMode = 2;
        model.EncoderOsdEnabled = true;
        model.TransmitOsdEnabled = true;
        model.Dispose();
        model = create(store);
        Check(!model.EscapeHidesOsd, "Escape checkbox setting persists");
        model.EscapeHidesOsd = true;
        Check(model.GamingOsdMode == 2 && model.GamingGlowIntensity == 53, "reload");
        Check(model.GamingGlassEnabled && model.GamingIdleOpacity == 10 && model.GamingActiveOpacity == 100, "reload glass");
        model.GamingColorScheme = 0;
        model.GamingIdleOpacity = 30;
        model.GamingActiveOpacity = 80;
        model.GamingGlowIntensity = 35;
        var tune = new EncoderOsdContent("VFO", new("7.135 000", "MHz", EncoderOsdValueKind.Frequency), 1,
            FrequencyHz: 7135000, ModeCode: '1', IsTuning: true, Filters: new(2400, 150, true, 1200, true, 1800));
        var af = new EncoderOsdContent("Volume", new("42", "%", EncoderOsdValueKind.Percentage), 2, EncoderAction: "MainVolume");
        if (metersOnly)
        {
            model.GamingColorScheme = 1;
            using (var service = new EncoderOsdService(model))
            {
                const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
                typeof(EncoderOsdService).GetMethod("Show", flags)!.Invoke(service, [tune]);
                Pump(300);
                var hud = (GamingHud)typeof(EncoderOsdService).GetField("_hud", flags)!.GetValue(service)!;
                model.IsTransmitting = true;
                Check(hud.Top.IsVisible && hud.Radio.Data?.Tx == true, "full TX");
                CheckMeters(model, hud);
                typeof(EncoderOsdService).GetMethod("HideNow", flags)!.Invoke(service, null);
                Pump(450);
                Check(!hud.Top.IsVisible && hud.Bottom.IsVisible && !hud.Radio.AdjustmentOnly, "compact TX");
                CheckMeters(model, hud);
                var last = hud.Radio.Data!.Meters;
                typeof(MainViewModel).GetMethod("SetTransmitState", flags)!.Invoke(model, [false]);
                typeof(EncoderOsdService).GetMethod("RefreshGaming", flags)!.Invoke(service, null);
                Check(model.SwrMeterValue == null && model.IsSwrProgramAlarm
                    && hud.Radio.Data.PostTx && hud.Radio.Data.Meters == last, "post TX summary");
                model.IsTransmitting = true;
                Check(!hud.Radio.Data.PostTx && hud.Radio.Data.Meters.SwrRatio == null, "new TX without sample");
                model.IsTransmitting = false;
                Pump(model.TransmitOsdPostTxMilliseconds + 300);
                Check(!hud.Bottom.IsVisible, "post TX expires");
            }
            model.Dispose();
            Console.WriteLine("Gaming TX meters passed (full and compact).");
            return;
        }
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
            var modelSequence = typeof(MainViewModel).GetField("_encoderOsdSequence", flags)!;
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
            modelSequence.SetValue(model, af.Sequence);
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
            Check(!shown.Top.IsVisible && !shown.Bottom.IsVisible && Read("_tuningOsdPinned") is true, "ESC hides without unpinning");
            model.RequestTuningOsd();
            Pump(1250);
            Check(shown.Top.IsVisible && shown.Bottom.IsVisible && shown.VisibilityPin.Pinned
                && shown.Radio.Data?.Pinned == true && Read("_idleDeadlineTimestamp") is 0L, "reopened HUD stays pinned past timeout");
            Toggle();
            Check(!shown.VisibilityPin.Pinned && (long)Read("_idleDeadlineTimestamp")! > Stopwatch.GetTimestamp(), "explicit unpin after reopening");
            Key(27, true); Key(27, false); Pump(400);
            var compactSequence = (long)Read("_lastSequence")! + 1;
            modelSequence.SetValue(model, compactSequence);
            typeof(EncoderOsdService).GetMethod("Show", flags)!.Invoke(shortcuts, [af with { Sequence = compactSequence }]);
            Check(!shown.Top.IsVisible && shown.Bottom.IsVisible, "compact before pin");
            Toggle();
            Check(shown.Top.IsVisible && shown.Bottom.IsVisible && shown.VisibilityPin.Pinned, "compact shortcut");
            Toggle();
            Key(27, true); Key(27, false); Pump(350);
            var input = typeof(MainViewModel).GetMethod("OnEncoderInputAtTimestamp", flags)!;
            void Turn() => input.Invoke(model, [model.EncoderResolutionDivider, 50, Stopwatch.GetTimestamp(), true, true, true, false, false]);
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
            model.GamingGlowIntensity = 0;
            Check(hud.Top.Glow == null && hud.Bottom.Glow == null, "live glow off");
            model.GamingGlowIntensity = 35;
            if (native) Check(hud.Top.Glow != null && hud.Bottom.Glow != null, "live glow on");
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
            if (!native)
            {
                model.GamingColorScheme = 1;
                Check(hud.Top.Glass.IsVisible && hud.Top.Glass.Opacity == .3 && hud.Bottom.Glass.Opacity == .3, "pinned idle");
                model.GamingIdleOpacity = 40;
                Check(hud.Bottom.Glass.Opacity == .4, "live idle");
                Call("Show", tune with { Sequence = 12, RefreshOnly = true });
                hud.Top.MouseMove(new Point(130, 45));
                Pump(180);
                Check(hud.Top.Glass.Opacity == .4, "hover and CAT refresh remain idle");
                Call("Show", tune with { Sequence = 13 });
                Pump(75);
                double rising = hud.Top.Glass.Opacity;
                Check(rising > .4 && rising < .8 && rising == hud.Bottom.Glass.Opacity, "synced rise");
                for (int i = 0; i < 10; i++) { hud.Activity(); Pump(15); }
                Check(hud.Top.Glass.Opacity == .8, "successive pulses do not restart fade");
                model.GamingActiveOpacity = 90;
                Check(hud.Top.Glass.Opacity == .9, "live active");
                Pump(2230);
                double falling = hud.Top.Glass.Opacity;
                Check(falling > .4 && falling < .9, "return");
                hud.Activity();
                Check(hud.Bottom.Glass.Opacity == falling, "reverse from current value");
                Pump(210);
                Check(hud.Top.Glass.Opacity == .9, "reversal completed");
                Pump(2500);
                Check(hud.VisibilityPin.Pinned && hud.Top.Glass.Opacity == .4, "pinned return");
                model.GamingIdleOpacity = 30;
                model.GamingActiveOpacity = 80;
            }
            CheckEditor(hud, service, model);
            Check(hud.Top.IsVisible && hud.VisibilityPin.Pinned && hud.Bottom.Progress == 1, "preserve pinned HUD");
            ClickPin();
            Check(!hud.VisibilityPin.Pinned && ((long)Read("_idleDeadlineTimestamp")! > Stopwatch.GetTimestamp()
                || hud.Inside && Read("_cursorPausedIdleTimer") is true), "unpin and resume standard hover timeout");
            Call("Show", tune with
            {
                Sequence = 14,
                IsFilterOverride = true,
                ActiveFilterParameter = "filter.shift",
                EncoderOverrideFunction = "filter.shift"
            });
            Check(hud.Dsp.Active == "filter.shift" && hud.Top.IsVisible, "integrated DSP");
            Call("Show", tune with { Sequence = 15, FilterOverrideEnded = true });
            Check(hud.Dsp.Active == null && hud.Top.IsVisible, "restore DSP");
            if (!native)
            {
                model.TuningOsdDurationSeconds = 1;
                var fullscreen = true;
                auto = true;
                using var detector = new GamingFullscreen(active => auto = active, true, () => fullscreen);
                var field = typeof(EncoderOsdService).GetField("_fullscreen", flags)!;
                field.SetValue(service, detector);
                Call("Show", tune with { Sequence = 16 });
                Call("OpenGamingPin", "SP");
                hud.BeginEditing();
                hud.Bottom.KeyTextInput("5");
                fullscreen = false;
                detector.Check();
                Pump(1300);
                Check(auto && !hud.Animating && hud.Top.IsVisible && hud.PinPad.Draft == "SP5"
                    && !((DispatcherTimer)Read("_idleTimer")!).IsEnabled, "Auto and timeout suspended");
                hud.Bottom.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
                Pump(400);
                Check(!auto && hud.Top.IsVisible && hud.PinPad.Draft == null, "Auto and visibility restored");
                field.SetValue(service, null);
                Pump(1100);
                Check(!hud.Top.IsVisible && !hud.Bottom.IsVisible, "unpinned HUD expired");
                Call("Show", af with { Sequence = 17 });
                Pump(300);
                Call("OpenGamingPin", "");
                hud.BeginEditing();
                Pump(2200);
                Check(!hud.Top.IsVisible && hud.Bottom.IsVisible && hud.PinPad.Editing, "compact editor");
                hud.PinPad.Cancel();
                Pump(300);
                Check(hud.Bottom.IsVisible && !hud.Top.IsVisible && hud.Radio.Data?.Name == "AF MAIN",
                    "restore previous compact adjustment");
                Call("HideNow");
            }
            model.GamingOsdMode = 0;
            Check(Read("_hud") == null && !hud.Animating && (!native || Read("_window") is Window { IsVisible: true }), "classic migration");
            model.GamingOsdMode = 2;
            if (native) Check(Read("_window") is Window { IsVisible: false } && Read("_hud") is GamingHud, "return to gaming");
        }
        model.Dispose();

        if (!native) Capture(tune);
        Console.WriteLine("Gaming OSD checks passed.");
    }

    private static void CheckMeters(MainViewModel model, GamingHud hud)
    {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        void Call(string method, params object[] args) =>
            typeof(MainViewModel).GetMethod(method, flags)!.Invoke(model, args);
        void Cat(string frame) => Call("ApplyAutoInformation", frame);
        GamingTxMeters Current() => hud.Radio.Data!.Meters;

        Cat("RM6003000");
        Call("ClearSwrAlarm");
        // No dispatcher pump between frames: the 50 ms timer cannot rescue a missed update.
        foreach (var (raw, expected) in new[] { (3, 1.0), (94, 1.8), (175, 3.0) })
        {
            for (int i = 0; i < 3; i++)
            {
                Cat($"RM6{raw:000}000");
                var m = Current();
                Check(m.Swr == $"{expected:0.0}:1" && m.SwrRatio == (model.SwrMeterValue - 1) / 2
                    && m.Warning == (expected > 1.5) && m.Critical == (expected > 2)
                    && !m.AlarmHeld, "stable SWR " + raw);
            }
        }
        Cat("RM6003000");
        Call("ClearSwrAlarm");
        Check(!Current().AlarmHeld, "alarm expired");
        Cat("RM6175000");
        Check(Current() is { Critical: true, SwrRatio: 1 } && model.IsSwrProgramAlarm, "brief spike");
        Cat("RM6003000");
        Check(Current() is { AlarmHeld: true, Critical: false, SwrRatio: 0 }
            && Current().SwrLabel == "SWR " + model.SwrReading, "live reading during alarm tail");

        Pump(80);
        using var rendered = hud.Bottom.CaptureRenderedFrame() ?? throw new Exception("No TX bitmap");
        Check(rendered.PixelSize.Width > 0 && rendered.PixelSize.Height > 0, "TX frame rendered");
        Cat("RM6094000");
        var swr = Current().SwrRatio;
        foreach (var raw in new[] { 180, 5, 120, 0 })
        {
            Cat($"RM5{raw:000}000");
            Check(Current().Power == model.PowerOutputReading
                && Current().PoRatio == model.PowerOutputMeterValue / model.PowerOutputMeterMaximum
                && Current().SwrRatio == swr, "SSB PO " + raw);
            Cat($"RM4{raw:000}000");
            Check(Current().Alc == model.AlcReading && Current().AlcRatio == model.AlcMeterValue / 100
                && Current().SwrRatio == swr, "SSB ALC " + raw);
        }
        Call("ClearTransmitMeterReadings");
        Check(Current() is { Swr: "—", SwrRatio: null, PoRatio: null, AlcRatio: null, AlarmHeld: true },
            "missing meters and held warning");
        Cat("RM6175000");
        Check(Current() is { Critical: true, AlarmHeld: false, SwrRatio: 1 }, "measurement restored");
    }

    private static void CheckEditor(GamingHud hud, EncoderOsdService service, MainViewModel model)
    {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        model.IsConnected = true;
        model.TransmitVfo = 0;
        typeof(MainViewModel).GetProperty("_mainFrequencyHz", flags)!.SetValue(model, 7135000);
        typeof(MainViewModel).GetProperty("_mainModeCode", flags)!.SetValue(model, '1');
        var pad = hud.PinPad;
        var panel = hud.Bottom;
        void Open(string text)
        {
            typeof(EncoderOsdService).GetMethod("OpenGamingPin", flags)!.Invoke(service, [text]);
            Pump(80);
            Check(pad.IsVisible && !pad.Editing && !panel.Focusable && !panel.ShowActivated, "passive pad");
        }
        if (_native)
        {
            var other = new Window { Width = 200, Height = 100, Title = "HUD switch test" };
            try
            {
                var previous = OsdNativeChecks.GetForegroundWindow();
                void WaitForFocus(nint hwnd)
                {
                    var timer = Stopwatch.StartNew();
                    while (OsdNativeChecks.GetForegroundWindow() != hwnd && timer.ElapsedMilliseconds < 750) Pump(10);
                }
                var bottom = panel.TryGetPlatformHandle()!.Handle;
                long Style() => OsdNativeChecks.GetWindowLongPtr(bottom, -20).ToInt64();
                Open("SP");
                Check(OsdNativeChecks.GetForegroundWindow() == previous && (Style() & 0x08000020) == 0x08000000, $"passive HWND {previous} -> {OsdNativeChecks.GetForegroundWindow()}, style {Style():X}");
                hud.BeginEditing();
                WaitForFocus(bottom);
                Check(OsdNativeChecks.GetForegroundWindow() == bottom && OsdNativeChecks.GetFocus() == bottom && pad.Editor.IsFocused && (Style() & 0x08000020) == 0,
                    $"native editor focus: expected {bottom}, foreground {OsdNativeChecks.GetForegroundWindow()}, style {Style():X}, focus {pad.Editor.IsFocused}");
                pad.Cancel();
                WaitForFocus(previous);
                Check(OsdNativeChecks.GetForegroundWindow() == previous && !panel.Focusable && (Style() & 0x08000020) == 0x08000020,
                    $"restore game foreground: expected {previous}, actual {OsdNativeChecks.GetForegroundWindow()}, HUD {bottom}, focusable {panel.Focusable}, style {Style():X}");
                Open("AB");
                hud.BeginEditing();
                WaitForFocus(bottom);
                Check(pad.Editing && pad.Editor.IsFocused, "reopen physical editor");
                other.Show();
                other.Activate();
                WaitForFocus(other.TryGetPlatformHandle()!.Handle);
                Pump(30);
                Check(!pad.Editing && pad.Draft == "AB", "external switch preserves draft");
                pad.Cancel();
                Pump(80);
                Check(OsdNativeChecks.GetForegroundWindow() == other.TryGetPlatformHandle()!.Handle, "no focus theft");
            }
            finally { other.Close(); }
            return;
        }

        void Click(double x, double y)
        {
            var point = pad.TranslatePoint(new Point(x * pad.Bounds.Width, y * pad.Bounds.Height), panel)!.Value;
            panel.MouseDown(point, MouseButton.Left);
            panel.MouseUp(point, MouseButton.Left);
            Pump(40);
        }
        void Press(Key key, RawInputModifiers mods = RawInputModifiers.None)
        {
            panel.KeyPress(key, mods, PhysicalKey.None, null);
            panel.KeyRelease(key, mods, PhysicalKey.None, null);
            Dispatcher.UIThread.RunJobs();
        }
        void Type(string value) { panel.KeyTextInput(value); Dispatcher.UIThread.RunJobs(); }
        Open("");
        Click(.05, .5);
        Check(pad.Draft == "A" && !panel.Focusable, "pointer only");
        Click(.7, .1);
        Check(pad.Editing && pad.Editor.IsFocused && pad.Draft == "A", "field click");
        Type("b!c/5");
        Check(pad.Draft == "ABC/5", "normalize physical input: " + pad.Draft);
        Pump(80);
        using (var preview = panel.CaptureRenderedFrame()!)
            preview.Save(Path.Combine(Path.GetTempPath(), "gaming-callsign.png"), PngBitmapEncoderOptions.Default);
        Press(Key.Home); Press(Key.Right); Press(Key.Delete); Press(Key.End); Press(Key.Back);
        Check(pad.Draft == "AC/", "navigation/delete");
        Click(.15, .3);
        Check(pad.Draft == "AC/2" && pad.Editor.IsFocused, "virtual after physical");
        Press(Key.Left);
        Click(.75, .9);
        Type("z");
        Check(pad.Draft == "ACZ2", "mixed caret editing: " + pad.Draft);
        Press(Key.A, RawInputModifiers.Control);
        Press(Key.C, RawInputModifiers.Control);
        Press(Key.X, RawInputModifiers.Control);
        Check(pad.Draft == "", "cut");
        Press(Key.V, RawInputModifiers.Control);
        Check(pad.Draft == "ACZ2", "paste");
        Press(Key.A, RawInputModifiers.Control);
        panel.Clipboard!.SetTextAsync("sp!1abc/p").GetAwaiter().GetResult();
        Press(Key.V, RawInputModifiers.Control);
        Check(pad.Draft == "SP1ABC/P", "normalize pasted text");
        Press(Key.A, RawInputModifiers.Control);
        Type("12345678901234567");
        Check(pad.Draft == "1234567890123456", "length limit");
        var raw = (System.Collections.Generic.List<(int, bool, int)>)typeof(EncoderKeyboardStateTracker)
            .GetField("PendingRawKeys", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;
        raw.Add((27, true, 1));
        raw.Add((27, false, 2));
        Press(Key.Escape);
        Pump(300);
        Check(pad.Draft == null && !panel.Focusable && hud.Top.IsVisible && hud.VisibilityPin.Pinned
            && model.MainPinnedFrequencies.Count == 0, "escape consumed once");
        Open("SP1");
        Click(.7, .1);
        Press(Key.Enter);
        Check(pad.Draft == null && model.MainPinnedFrequencies.Any(pin => pin.CallSign == "SP1"), "keyboard commit");
        Open("ABC");
        Click(.7, .1);
        Click(.85, .9);
        Check(pad.Draft == null && model.MainPinnedFrequencies.All(pin => pin.CallSign != "ABC"), "mouse cancel");
        Open("SP2");
        Click(.95, .9);
        Check(pad.Draft == null && model.MainPinnedFrequencies.Any(pin => pin.CallSign == "SP2"), "mouse commit");
        panel.MouseMove(new Point(-20, -20));
    }

    private static void Capture(EncoderOsdContent tune)
    {
        var dir = Environment.GetEnvironmentVariable("FTX_GAMING_PREVIEWS") ??
            Path.Combine(Path.GetTempPath(), "FTX1Control-Gaming");
        Directory.CreateDirectory(dir);
        using var hud = new GamingHud();
        var rx = new GamingReadout("7.135 000", "LSB", "S9+10", .62, "AF MAIN", "42 %", .42, false, false, false,
            new("68 W", "1.3", "52 %", .68, .15, .52, false, false, false), "SET 80 W   PEAK 74 W   00:17", false);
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
        hud.SetTheme(GamingTheme.NeonGlass, 30, 80);
        void GlassPair(string state)
        {
            Pump(200);
            Pair("glass-" + state);
            // The headless framebuffer is marked opaque even though it contains alpha.
            // Decode the paired PNG before compositing the two reference backgrounds.
            using var frame = new Bitmap(Path.Combine(dir, $"glass-{state}.png"));
            var pixel = System.Runtime.InteropServices.Marshal.AllocHGlobal(4);
            try
            {
                frame.CopyPixels(new PixelRect(115, 7, 1, 1), pixel, 4, 4);
                int alpha = System.Runtime.InteropServices.Marshal.ReadByte(pixel, 3);
                Check(Math.Abs(alpha - (state == "idle" ? 76 : 204)) <= 1, $"glass alpha: {alpha}");
            }
            finally { System.Runtime.InteropServices.Marshal.FreeHGlobal(pixel); }
            foreach (var (suffix, start, end) in new[] { ("light", "#FFE6CB", "#98C7DA"), ("dark", "#0A2532", "#432036") })
            {
                using var preview = new RenderTargetBitmap(frame.PixelSize);
                var backdrop = new LinearGradientBrush
                {
                    EndPoint = new RelativePoint(1, 0, RelativeUnit.Relative),
                    GradientStops = [new(Color.Parse(start), 0), new(Color.Parse(end), 1)]
                };
                using (var dc = preview.CreateDrawingContext())
                {
                    dc.DrawRectangle(backdrop, null, new Rect(preview.Size));
                    dc.DrawImage(frame, new Rect(preview.Size));
                }
                preview.Save(Path.Combine(dir, $"glass-{state}-{suffix}.png"), PngBitmapEncoderOptions.Default);
            }
        }
        GlassPair("idle");
        hud.Activity();
        GlassPair("active");
        hud.SetTheme(GamingTheme.Classic, 30, 80);
        Pump(120);
        Pair("classic-restored");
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
        hud.SetTheme(GamingTheme.NeonGlass, 30, 80);
        Check(hud.Bottom.Glass.Opacity == .85, "compact TX floor");
        hud.UpdateMeters(tx.Meters with { Critical = true });
        Pump(220);
        Check(hud.Bottom.Glass.Opacity == .95, "live SWR floor");
        hud.SetTheme(GamingTheme.NeonGlass, 30, 100);
        Check(hud.Bottom.Glass.Opacity == 1, "alarm never reduces active opacity");
        hud.SetTheme(GamingTheme.NeonGlass, 30, 80);
        hud.Present(false, rx with { Tune = true });
        Pump(230);
        Check(hud.Bottom.Glass.Opacity == .8 && hud.Bottom.Shell.Accent == GamingArt.Amber, "compact tune");
        Save(hud.Bottom, "glass-tune");
        hud.Present(false, rx);
        Pump(280);
        Check(hud.Bottom.Glass.Opacity == .8, "compact adjustment");
        Save(hud.Bottom, "glass-volume");
        hud.Present(false, null);
        Pump(320);
        hud.Activity();
        hud.Present(true, rx);
        Check(hud.Top.Glass.Opacity == .8 && hud.Bottom.Glass.Opacity == .8, "active on first frame");
        hud.SetTheme(GamingTheme.NeonGlass, 55, 55);
        hud.Activity();
        Check(hud.Top.Glass.Opacity == .55, "equal settings");
        hud.Present(false, null);
        Pump(320);
        var renderer = typeof(HamBandPanoramaControl).GetField("_renderer", BindingFlags.NonPublic | BindingFlags.Instance)!;
        Check(renderer.GetValue(hud.Full.Plot) == null && renderer.GetValue(hud.Zoom.Plot) == null,
            "compact HUD retained an RF renderer");
        Console.WriteLine(dir);
    }
}
