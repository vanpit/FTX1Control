using System;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Input.Raw;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using FTX1Control.Services;
using FTX1Control.ViewModels;
using FTX1Control.Views;

internal static class PanoramaSsbMarkerChecks
{
    private static SsbDetection Detection(long frequency) =>
        new(frequency, SsbMode.Lsb, 1, 10, 2500, DateTime.UtcNow, DateTime.UtcNow);

    internal static void Run()
    {
        var transparent = EncoderOsdWindow.WsExTransparentStyle;
        Assert((HamBandPanoramaWindow.GetPanoramaExtendedStyle(0, false) & transparent) != 0
            && (HamBandPanoramaWindow.GetPanoramaExtendedStyle(0, true) & transparent) == 0,
            "The panorama did not switch between click-through and marker cursor styles.");
        var range = new PanoramaRange(7_000_000, 7_200_000, "40 m");
        Assert(PanoramaSsbMarkers.Position(7_050_000, range, 800) == 200,
            "The detection frequency was mapped incorrectly.");
        Assert(PanoramaSsbMarkers.Label(3_712_500) == "3.7125"
            && PanoramaSsbMarkers.Label(14_212_300) == "14.2123", "Labels lost 100 Hz precision.");

        var layout = new PanoramaSsbMarkers();
        var detections = new[] { Detection(7_000_000), Detection(7_001_000), Detection(7_002_000),
            Detection(7_003_000), Detection(7_200_000), Detection(7_201_000) };
        var markers = layout.Layout(detections, range, 800, 23, 7_003_000, null);
        Assert(markers.Length == 5 && markers.Single(m => m.Active).Label is not null,
            "The active detection was hidden or an out-of-range detection was included.");
        Assert(markers.Any(m => m.Label is null), "Crowded labels were not hidden.");
        foreach (var marker in markers.Where(m => m.Label is not null))
        {
            var label = marker.Label!.Value;
            Assert(label.Left >= 0 && label.Right <= 800 && marker.Level is >= 0 and < 3,
                "A label escaped the panorama or the three allowed levels.");
            Assert(!markers.Any(other => other.Detection != marker.Detection && other.Level == marker.Level
                && other.Label is { } rect && label.Intersects(rect)), "Labels overlap on the same level.");
        }

        var repeated = layout.Layout(detections, range, 800, 23, 7_003_000, null);
        Assert(markers.Select(m => (m.Detection.FrequencyHz, m.Level))
            .SequenceEqual(repeated.Select(m => (m.Detection.FrequencyHz, m.Level))),
            "Stable detections jumped between levels.");
        var hidden = markers.First(m => m.Label is null);
        var hover = layout.Layout(detections, range, 800, 23, 7_003_000,
            (hidden.Detection.FrequencyHz, hidden.Detection.Mode));
        Assert(hover.Single(m => m.Detection == hidden.Detection).Label is not null
            && hover.Single(m => m.Active).Label is not null, "Hovered or active label lost priority.");
        Assert(PanoramaSsbMarkers.HitTest(markers, new Point(hidden.X, 70), 23, 73)?.Detection == hidden.Detection,
            "A hidden label left its frequency marker unclickable.");
        Assert(PanoramaSsbMarkers.HitTest(markers, new Point(500, 90), 23, 80) is null,
            "Hit testing captured an unrelated position or the waterfall.");

        var control = new HamBandPanoramaControl();
        var window = new Window { Width = 800, Height = 172, Content = control,
            WindowDecorations = WindowDecorations.None };
        try
        {
            window.Show();
            window.UpdateLayout();
            var frame = new PanoramaSpectrumFrame(6_900_000, 20_000, new byte[20]);
            var levels = new SdrWaterfallLevels(true);
            var target = Detection(7_050_100);
            control.Update(7_100_000, frame, [], levels, true, default);
            var baseline = Capture(window, control);
            control.SetSsbDetections([target]);
            control.SetSsbActiveFrequency(7_050_100);
            var marked = Capture(window, control);
            var spectrumBottom = (int)Math.Ceiling(23 + (control.Bounds.Height - 43) * 0.45);
            Assert(!baseline.Pixels.Take(spectrumBottom * marked.RowBytes).SequenceEqual(
                marked.Pixels.Take(spectrumBottom * marked.RowBytes)), "SSB marker did not render on the spectrum.");
            Assert(baseline.Pixels.Skip(spectrumBottom * marked.RowBytes).SequenceEqual(
                marked.Pixels.Skip(spectrumBottom * marked.RowBytes)), "SSB marker leaked into the waterfall.");
            var lowerDetection = Detection(7_060_100);
            control.SetSsbDetections([target, lowerDetection]);
            var layeredMarkers = new PanoramaSsbMarkers().Layout(
                [target, lowerDetection], range, control.Bounds.Width, 23, target.FrequencyHz, null);
            var lowerMarker = layeredMarkers.Single(marker => marker.Detection == lowerDetection);
            Assert(lowerMarker.Level > 0 && lowerMarker.Label is not null,
                "The overlapping marker did not receive a lower label level.");
            var layered = Capture(window, control);
            var lowerLabel = lowerMarker.Label!.Value;
            Assert(!HasOrangePixel(layered.Pixels, layered.RowBytes, lowerMarker.X, 23,
                (int)Math.Floor(lowerLabel.Y)),
                "The lower marker line extended above its label.");
            control.Update(lowerDetection.FrequencyHz, frame, [], levels, true, default);
            var selected = Capture(window, control);
            Assert(!HasCursorPixel(selected.Pixels, selected.RowBytes, lowerMarker.X, 23,
                (int)Math.Floor(lowerLabel.Y)),
                "The selected frequency cursor extended above its lower label.");
            Assert(HasCursorPixel(selected.Pixels, selected.RowBytes, lowerMarker.X, spectrumBottom + 2, spectrumBottom + 15),
                "The selected frequency cursor disappeared from the waterfall.");
            control.SetSsbActiveFrequency(lowerDetection.FrequencyHz);
            var activeSelected = Capture(window, control);
            Assert(!HasCursorPixel(activeSelected.Pixels, activeSelected.RowBytes, lowerMarker.X, 23,
                (int)Math.Floor(lowerLabel.Y)),
                "The active selected frequency cursor extended above its lower label.");
            control.SetSsbDetections([]);
            var withoutMarkers = Capture(window, control);
            Assert(HasCursorPixel(withoutMarkers.Pixels, withoutMarkers.RowBytes, lowerMarker.X, 23, 35),
                "The selected frequency cursor was shortened without a matching label.");
            control.Update(7_100_000, frame, [], levels, true, default);
            control.SetSsbActiveFrequency(target.FrequencyHz);
            control.SetSsbDetections([target]);
            var point = new Point(PanoramaSsbMarkers.Position(target.FrequencyHz, range, control.Bounds.Width), 30);
            Assert(control.HitTestSsb(point) is { Active: true }, "Confirmed VFO was not highlighted.");
            var previousLanguage = LanguageService.IsEnglish ? 1 : 0;
            try
            {
                foreach (var language in new[] { 0, 1 })
                {
                    LanguageService.SetLanguage(language, savePreference: false);
                    control.UpdateTooltip(point);
                    var tooltip = ToolTip.GetTip(control) as string;
                    Assert(tooltip is not null && tooltip.Contains("7,050,100 Hz") && tooltip.Contains("LSB")
                        && tooltip.Contains(language == 0 ? "Kliknij, aby dostroić" : "Click to tune"),
                        "The marker tooltip lost its precise frequency, sideband or translation.");
                }
            }
            finally { LanguageService.SetLanguage(previousLanguage, savePreference: false); control.ClearHover(); }
            control.SetSsbActiveFrequency(7_050_200);
            Assert(control.HitTestSsb(point) is { Active: false }, "VFO changes did not update highlighting.");
            long tuned = 0;
            long rx2 = 0;
            var bubbledLeft = 0;
            control.SsbTuneRequested += (frequency, _) => tuned = frequency;
            control.Rx2TuneRequested += frequency => rx2 = frequency;
            window.AddHandler(InputElement.PointerPressedEvent, (_, e) =>
            {
                if (e.GetCurrentPoint(window).Properties.IsLeftButtonPressed)
                    bubbledLeft++;
            }, RoutingStrategies.Bubble);
            window.MouseDown(point, MouseButton.Left, RawInputModifiers.None);
            window.MouseUp(point, MouseButton.Left, RawInputModifiers.None);
            Assert(tuned == target.FrequencyHz && bubbledLeft == 0,
                "Marker click lost precision or propagated to normal tuning.");
            window.MouseDown(point, MouseButton.Right, RawInputModifiers.None);
            window.MouseUp(point, MouseButton.Right, RawInputModifiers.None);
            Assert(rx2 != 0, "A marker intercepted the right-click RX2 path.");
            window.MouseDown(new Point(700, 60), MouseButton.Left, RawInputModifiers.None);
            window.MouseUp(new Point(700, 60), MouseButton.Left, RawInputModifiers.None);
            Assert(bubbledLeft == 1, "A left click outside markers was intercepted.");
            control.SetSsbDetections([]);
            Assert(control.HitTestSsb(point) is null, "Disabled detection left a marker.");
            control.SetSsbDetections([target]);
            control.Update(7_100_000, null, [], levels, true, default);
            Assert(control.HitTestSsb(point) is null, "Lost SDR data left a marker.");
        }
        finally { window.Close(); }
    }

    private static (byte[] Pixels, int RowBytes) Capture(Window window, Control control)
    {
        control.InvalidateVisual();
        Dispatcher.UIThread.RunJobs();
        using var rendered = window.CaptureRenderedFrame()
            ?? throw new InvalidOperationException("The panorama did not render.");
        using var bitmap = new WriteableBitmap(rendered.PixelSize, new Vector(96, 96),
            PixelFormat.Bgra8888, AlphaFormat.Premul);
        using var buffer = bitmap.Lock();
        rendered.CopyPixels(buffer);
        var pixels = new byte[buffer.RowBytes * rendered.PixelSize.Height];
        Marshal.Copy(buffer.Address, pixels, 0, pixels.Length);
        return (pixels, buffer.RowBytes);
    }

    private static bool HasOrangePixel(byte[] pixels, int rowBytes, double centerX, int top, int bottom)
    {
        var left = Math.Max(0, (int)Math.Floor(centerX) - 2);
        var right = Math.Min(rowBytes / 4 - 1, (int)Math.Ceiling(centerX) + 2);
        for (var y = top; y < bottom; y++)
        for (var x = left; x <= right; x++)
        {
            var offset = y * rowBytes + x * 4;
            if (pixels[offset + 2] > 150 && pixels[offset + 1] > 80 && pixels[offset] < 160)
                return true;
        }
        return false;
    }

    private static bool HasCursorPixel(byte[] pixels, int rowBytes, double centerX, int top, int bottom)
    {
        var left = Math.Max(0, (int)Math.Floor(centerX) - 1);
        var right = Math.Min(rowBytes / 4 - 1, (int)Math.Ceiling(centerX) + 1);
        for (var y = top; y < bottom; y++)
        for (var x = left; x <= right; x++)
        {
            var offset = y * rowBytes + x * 4;
            if (pixels[offset + 2] > 200 && pixels[offset + 1] > 180 && pixels[offset] < 130)
                return true;
        }
        return false;
    }

    internal static void CheckExactTuning(MainViewModel model, CancellationTokenSource connection)
    {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var type = typeof(MainViewModel);
        type.GetProperty("_catOperationsCancellation", flags)!.SetValue(model, connection);
        var state = type.GetField("_radioTuningState", flags)!.GetValue(model)!;
        state.GetType().GetMethod("BeginRadioConfirmations", flags)!
            .Invoke(state, new object?[] { connection, false, 0, 7_100_000, 14_200_000, '1', '2' });
        type.GetProperty("_mainFrequencyHz", flags)!.SetValue(model, 7_100_000);
        type.GetProperty("_mainModeCode", flags)!.SetValue(model, '1');
        model.IsConnected = true;
        model.TransmitVfo = 0;
        model.SdrSpectrumEnabled = true;
        model.SdrSsbDetectionEnabled = true;
        var written = 0;
        type.GetField("_setAndReadFrequency", flags)!.SetValue(model,
            new Func<int, int, int>((_, frequency) => { Interlocked.Exchange(ref written, frequency); return frequency; }));
        const int target = 7_050_123;
        Assert(model.TryTuneSsbDetectionFrequency(target, '1'), "The detection tuning request was rejected.");
        for (var i = 0; i < 300 && Volatile.Read(ref written) == 0; i++)
        {
            Dispatcher.UIThread.RunJobs();
            Thread.Sleep(10);
        }
        Assert(written == target && model.MainModeCode == '1',
            "Detection tuning rounded the frequency or changed the radio mode.");
        connection.Cancel();
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
