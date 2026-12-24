using System;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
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

internal static class PanoramaSsbMarkerChecks
{
    private static SsbDetection Detection(long frequency) =>
        new(frequency, SsbMode.Lsb, 1, 10, 2500, DateTime.UtcNow, DateTime.UtcNow);

    internal static void MeasureRedraws()
    {
        const int iterations = 200;
        var control = new HamBandPanoramaControl();
        var content = CreateLayeredContent(control, out var markerLayer);
        var window = new Window
        {
            Width = 1600, Height = 172, Content = content, WindowDecorations = WindowDecorations.None
        };
        try
        {
            window.Show();
            window.UpdateLayout();
            var frame = new PanoramaSpectrumFrame(6_900_000, 20_000, new byte[20]);
            var levels = new SdrWaterfallLevels(true);
            control.Update(7_100_000, frame, [], levels, false, default);
            var detections = Enumerable.Range(0, 40).Select(i => Detection(7_001_000 + i * 4_900))
                .Concat([Detection(7_300_000)]).ToArray();
            control.SetSsbDetections(detections);
            Capture(window, control);
            var markerRenders = markerLayer.RenderCount;
            var field = typeof(HamBandPanoramaControl).GetField("_markers", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var bitmapField = typeof(HamBandPanoramaControl).GetField("_bitmap", BindingFlags.Instance | BindingFlags.NonPublic)!;
            WaterfallRenderingChecks.Wait(() => bitmapField.GetValue(control) is not null);
            control.InvalidateVisual();
            using var target = new RenderTargetBitmap(new PixelSize(1600, 172));
            target.Render(control);
            var intervals = new double[iterations - 1];
            long previous = 0;
            var rebuilds = 0;
            for (var i = 0; i < iterations; i++)
            {
                var previousMarkers = field.GetValue(control);
                var updated = detections.Select(d => d with
                {
                    LastDetectedUtc = d.LastDetectedUtc.AddMilliseconds(i + 1),
                    EstimatedFrequencyHz = d.FrequencyHz + i,
                    StandardCarrierBeforeRasterHz = d.FrequencyHz + i,
                    HarmonicEstimate = new(d.FrequencyHz + i / 2d, HarmonicLockState.Locked, 85,
                        HarmonicReason.None, HarmonicSpectrumSource.LocalIqFft, 16),
                    CarrierSource = i % 2 == 0 ? SsbCarrierSource.Harmonic : SsbCarrierSource.Standard
                }).ToArray();
                control.Update(7_100_000, frame, new OsdWaterfallLine[0], levels, false, default);
                control.SetSsbDetections(updated);
                control.GetMouseSnapshot(new PixelRect(0, 0, 1600, 172), 1);
                if (!ReferenceEquals(previousMarkers, field.GetValue(control)))
                    rebuilds++;
                control.InvalidateVisual();
                target.Render(control);
                var now = Stopwatch.GetTimestamp();
                if (previous != 0)
                    intervals[i - 1] = Stopwatch.GetElapsedTime(previous, now).TotalMilliseconds;
                previous = now;
            }
            Assert(markerLayer.RenderCount == markerRenders,
                "Spectrum and waterfall renders also rendered the independent SSB marker layer.");
            Array.Sort(intervals);
            Console.WriteLine($"Panorama headless: iterations={iterations} layout_rebuilds={rebuilds} "
                + $"render_intervals_ms avg={intervals.Average():F3} p95={intervals[(int)Math.Ceiling(intervals.Length * 0.95) - 1]:F3} "
                + $"p99={intervals[(int)Math.Ceiling(intervals.Length * 0.99) - 1]:F3} max={intervals[^1]:F3}");
        }
        finally { window.Close(); }
    }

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
        var content = CreateLayeredContent(control, out _);
        var window = new Window { Width = 800, Height = 172, Content = content,
            WindowDecorations = WindowDecorations.None };
        try
        {
            window.Show();
            window.UpdateLayout();
            var frame = new PanoramaSpectrumFrame(6_900_000, 20_000, new byte[20]);
            var levels = new SdrWaterfallLevels(true);
            var target = Detection(7_050_100);
            control.Update(7_100_000, frame, [], levels, true, default);
            CheckStableMarkerUpdates(control);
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
            control.SsbTuneRequested += (frequency, _) => tuned = frequency;
            control.Rx2TuneRequested += frequency => rx2 = frequency;
            Assert(control.TryHandleSsbTune(point) && tuned == target.FrequencyHz,
                "Marker click lost its precise frequency.");
            Assert(control.TryHandleRx2Tune(point) && rx2 != 0,
                "A marker intercepted the right-click RX2 path.");
            Assert(!control.TryHandleSsbTune(new Point(700, 60))
                && control.TryHandleRx2Tune(new Point(700, 60)),
                "A click outside the marker was handled as an SSB marker.");
            control.SetSsbDetections([]);
            Assert(control.HitTestSsb(point) is null, "Disabled detection left a marker.");
            control.SetSsbDetections([target]);
            control.Update(7_100_000, null, [], levels, true, default);
            Assert(control.HitTestSsb(point) is null, "Lost SDR data left a marker.");
        }
        finally { window.Close(); }

        CheckHarmonicMarker();
    }

    internal static void CheckHarmonicMarker()
    {
        const long center = 7_100_000;
        const ushort size = 2048;
        const uint rate = 24_000;
        const double carrier = center - 23;
        var spacing = (double)rate / size;
        var power = new double[size];
        var captured = 0L;
        var gate = new object();
        using var worker = new SsbDetectionWorker { HarmonicSpectrumReader = Read };
        var settings = new HarmonicAnalysisSettings();
        worker.ConfigureDetector(new SsbDetectorOptions(CarrierOffsetHz: 120, FrequencyRasterHz: 1000),
            diagnostics: false);
        worker.Configure(true, SsbMode.Lsb, 100, false, 2000);
        worker.ConfigureHarmonics(settings);
        SsbDetection? locked = null;
        FtxSpectrumFrame frame = default;
        var identity = new SsbFrameIdentityTracker();
        var random = new Random(842);
        var timeout = Stopwatch.StartNew();
        for (uint sequence = 1; timeout.Elapsed.TotalSeconds < 6; sequence++)
        {
            var bytes = new byte[size];
            var pitch = 98 + (sequence / 3 % 21) * 4.7;
            lock (gate)
            {
                for (var i = 0; i < size; i++)
                {
                    var offset = carrier - (center + (i - size / 2) * spacing);
                    var harmonic = Math.Round(offset / pitch) * pitch;
                    var peak = Math.Exp(-Math.Pow((offset - harmonic) / spacing, 2));
                    var envelope = Math.Exp(-Math.Pow((offset - 1300 - 480 * Math.Sin(sequence * .14)) / 800, 2));
                    power[i] = 0.00001 + (offset is >= 285 and <= 2850 ? peak * (0.25 + 0.72 * envelope) : 0);
                    var band = offset is >= 420 and <= 2890 ? 28 + 2 * Math.Sin(offset / 260 + sequence * .7) : 0;
                    bytes[i] = (byte)Math.Round((40 + band + 3 * random.NextDouble()) * 255 / 128);
                }
                captured = HarmonicCarrierEstimator.TimeTicks();
            }
            frame = new FtxSpectrumFrame(1, 1, sequence, 1, 0, center, rate, size, bytes, true)
                { HasSdrConnectIqFft = true };
            worker.SubmitIdentified(frame, identity.Observe(frame), DateTime.UtcNow, fromSdrConnect: true);
            Thread.Sleep(35);
            locked = worker.GetSnapshot().SingleOrDefault(d => d.CarrierSource == SsbCarrierSource.Harmonic);
            if (locked is not null)
                break;
        }
        Assert(locked is not null && locked.FrequencyHz == center
            && Math.Abs(locked.SelectedCarrierBeforeRasterHz!.Value - carrier) < 3,
            "The live worker did not produce the expected off-raster HCE estimate.");

        var rf = new RfSpectrumControl();
        var panorama = new HamBandPanoramaControl();
        var window = new Window { Width = 900, Height = 150, Content = rf, WindowDecorations = WindowDecorations.None };
        var panoramaWindow = new Window { Width = 900, Height = 172,
            Content = CreateLayeredContent(panorama, out _), WindowDecorations = WindowDecorations.None };
        try
        {
            window.Show();
            window.UpdateLayout();
            panoramaWindow.Show();
            panoramaWindow.UpdateLayout();
            var levels = new SdrWaterfallLevels();
            rf.Update([frame], center, 2500, true, levels);
            WaterfallRenderingChecks.Wait(() => rf.HasRenderedViewport(center, 2500));
            rf.SetSsbDetections([locked!], 120);
            var (hcePixels, rowBytes) = Capture(window, rf);
            var x = 8 + (rf.Bounds.Width - 16) * RfSpectrumControl.SsbMarkerPosition(
                locked!.FrequencyHz, center, 2500)
                + (rf.Bounds.Width - 16) * (locked.SelectedCarrierBeforeRasterHz!.Value - locked.FrequencyHz) / 2500;
            Assert(HasViolet(hcePixels, rowBytes, x, 20, 100), "HCE line did not render violet at its RF position.");
            Assert(Math.Abs(SsbMarkerFrequency.Difference(locked, locked.SelectedCarrierBeforeRasterHz.Value) - 23) < 3,
                "HCE label used the wrong frequency difference or sign.");

            var panoramaFrame = new PanoramaSpectrumFrame(6_900_000, 20_000, new byte[20]);
            panorama.Update(center, panoramaFrame, [], levels, false, default);
            panorama.SetSsbDetections([locked], 120);
            var bounds = new PixelRect(0, 0, 900, 172);
            var point = panorama.GetMouseSnapshot(bounds, 1).Markers.Single().Label!.Value.Center;
            panorama.UpdateTooltip(point);
            var oldMarkers = panorama.GetMouseSnapshot(bounds, 1).Markers;
            Assert((ToolTip.GetTip(panorama) as string)?.Contains("(HCE)") == true,
                "Panorama tooltip did not show the actual carrier source.");

            worker.ConfigureHarmonics(settings with { CorrectCarrier = false });
            var standard = worker.GetSnapshot().Single();
            Assert(standard.FrequencyHz == locked.FrequencyHz, "Fixture requires an unchanged raster frequency.");
            // Turning tuning correction off need not invalidate an independent diagnostic RF lock.
            rf.SetSsbDetections([standard with { HarmonicEstimate = null, HarmonicValidUntilTicks = 0 }], 120);
            var (standardPixels, _) = Capture(window, rf);
            Assert(!HasViolet(standardPixels, rowBytes, x, 20, 100),
                "A same-raster fallback left the violet HCE line on screen.");
            Assert(!panorama.SetSsbDetections([standard], 120)
                && ReferenceEquals(oldMarkers, panorama.GetMouseSnapshot(bounds, 1).Markers)
                && (ToolTip.GetTip(panorama) as string)?.Contains("(HCE)") == false,
                "Same-raster fallback did not refresh the open tooltip independently of marker geometry.");

            var now = HarmonicCarrierEstimator.TimeTicks();
            var plain = standard with { HarmonicEstimate = null, HarmonicValidUntilTicks = 0,
                StandardCarrierBeforeRasterHz = null, EstimatedFrequencyHz = 0 };
            rf.SetSsbDetections([plain], shadowsEnabled: false);
            var (baseline, _) = Capture(window, rf);
            rf.SetSsbDetections([plain]);
            Assert(baseline.SequenceEqual(Capture(window, rf).Pixels), "Missing carrier invented a label.");
            foreach (int diff in new[] { 0, 72 })
            foreach (var ink in Enum.GetValues<CarrierInk>())
            {
                var hz = center - diff;
                var row = plain with { StandardCarrierBeforeRasterHz = hz };
                if (ink is CarrierInk.Rf or CarrierInk.Agreement)
                    row = row with { HarmonicEstimate = locked.HarmonicEstimate!.Value with { CarrierHz = hz },
                        HarmonicValidUntilTicks = now + 5 * TimeSpan.TicksPerSecond };
                var audio = ink is CarrierInk.Audio or CarrierInk.Agreement
                    ? new AudioMarkers(new(row, hz, now), default, 20, 5) : default;
                rf.SetSsbDetections([row], audio: audio);
                var pixels = Capture(window, rf).Pixels;
                bool ColorAt(int i)
                {
                    int b = pixels[i], g = pixels[i+1], r = pixels[i+2];
                    return ink switch
                    {
                        CarrierInk.Rf => b > 150 && r > g + 25 && b > r + 25,
                        CarrierInk.Audio => b > 150 && g > r + 55 && b > g + 25,
                        CarrierInk.Agreement => g > 145 && g > b + 40 && b > r + 22,
                        _ => r > 135 && Math.Abs(g-r) < 20 && Math.Abs(b-r) < 20
                    };
                }
                bool label = false, tip = false, line = false;
                for (int y = 7; y < 100; y++)
                for (int col = 410; col < 520; col++)
                {
                    int idx = y * rowBytes + col * 4;
                    if (pixels.AsSpan(idx, 4).SequenceEqual(baseline.AsSpan(idx, 4))) continue;
                    if (diff == 0 && (y < 14 || y > 36))
                        throw new Exception($"Extra zero-offset line or tip: {ink} at {col},{y}");
                    if (!ColorAt(idx)) continue;
                    if (y is >= 15 and < 34 && col > 453) label = true;
                    if (y < 14) tip = true;
                    if (y > 40) line = true;
                }
                Assert(label && (diff == 0 || (tip && line)), $"Marker {ink}/{diff}: label={label}, tip={tip}, line={line}");
            }
            rf.SetSsbDetections([locked], shadowsEnabled: false);
            Assert(baseline.SequenceEqual(Capture(window, rf).Pixels), "Global shadow option left a visible marker.");
        }
        finally
        {
            panoramaWindow.Close();
            window.Close();
        }

        bool Read(FtxSpectrumFrame input, Span<double> values, Span<float> iq, out long timestamp)
        {
            lock (gate)
            {
                power.AsSpan().CopyTo(values);
                timestamp = captured;
                return true;
            }
        }
    }

    private static bool HasViolet(byte[] pixels, int rowBytes, double centerX, int top, int bottom)
    {
        for (var y = top; y < bottom; y++)
        for (var x = (int)centerX - 2; x <= (int)centerX + 2; x++)
        {
            var offset = y * rowBytes + x * 4;
            if (pixels[offset] > 170 && pixels[offset + 2] > 135
                && pixels[offset] > pixels[offset + 2] + 25 && pixels[offset + 1] < 170)
                return true;
        }
        return false;
    }

    private static void CheckStableMarkerUpdates(HamBandPanoramaControl control)
    {
        var first = Detection(7_020_000) with { EstimatedFrequencyHz = 7_020_100 };
        var second = Detection(7_150_000) with { EstimatedFrequencyHz = 7_150_100 };
        var outside = Detection(7_300_000);
        control.SetSsbDetections([first, second, outside], 10);
        control.SetSsbActiveFrequency(first.FrequencyHz);
        var bounds = new PixelRect(0, 0, 800, 172);
        var initial = control.GetMouseSnapshot(bounds, 1);
        var firstMarker = initial.Markers.Single(marker => marker.Detection.FrequencyHz == first.FrequencyHz);
        var point = firstMarker.Label!.Value.Center;
        control.UpdateTooltip(point);
        var hovered = control.GetMouseSnapshot(bounds, 1);
        var markerTextsField = typeof(HamBandPanoramaControl)
            .GetField("_markerTexts", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var texts = markerTextsField.GetValue(control);
        var interactions = 0;
        void Changed() => interactions++;
        control.InteractionChanged += Changed;
        try
        {
            var updatedFirst = first with { EstimatedFrequencyHz = 7_020_250, MatchScore = 0.25 };
            var updatedSecond = second with { LastActivityUtc = second.LastActivityUtc.AddSeconds(1) };
            var updatedOutside = outside with { FrequencyHz = 7_400_000 };
            Assert(!control.SetSsbDetections([updatedOutside, updatedSecond, updatedFirst], 20),
                "Equivalent visible detections requested a marker layout or mouse update.");
            var unchanged = control.GetMouseSnapshot(bounds, 1);
            Assert(ReferenceEquals(hovered.Markers, unchanged.Markers)
                && ReferenceEquals(texts, markerTextsField.GetValue(control)) && interactions == 0,
                "Equivalent visible detections rebuilt markers, text or interaction areas.");
            var hit = control.HitTestSsb(point);
            Assert(hit is { } latest && ReferenceEquals(latest.Detection, updatedFirst),
                "Cached hit testing returned outdated detection data.");
            Assert((ToolTip.GetTip(control) as string)?.Contains("7020270") == true,
                "The open marker tooltip did not refresh its estimated frequency and carrier offset.");

            control.SetSsbActiveFrequency(7_100_000);
            var inactive = control.GetMouseSnapshot(bounds, 1);
            control.SetSsbActiveFrequency(7_110_000);
            Assert(ReferenceEquals(inactive.Markers, control.GetMouseSnapshot(bounds, 1).Markers),
                "An unrelated active frequency rebuilt marker layout.");

            var duplicate1 = Detection(7_070_000) with { EstimatedFrequencyHz = 7_070_100 };
            var duplicate2 = duplicate1 with { EstimatedFrequencyHz = 7_070_200 };
            control.ClearHover();
            Assert(control.SetSsbDetections([duplicate1, duplicate2]), "New duplicate markers were ignored.");
            var duplicates = control.GetMouseSnapshot(bounds, 1);
            var newer1 = duplicate1 with { EstimatedFrequencyHz = 7_070_300 };
            var newer2 = duplicate2 with { EstimatedFrequencyHz = 7_070_400 };
            Assert(!control.SetSsbDetections([newer1, newer2]),
                "Updated duplicate marker metadata rebuilt the layout.");
            foreach (var marker in duplicates.Markers)
            {
                var duplicateHit = control.HitTestSsb(marker.Label!.Value.Center);
                var expected = marker.SourceOrdinal == 0 ? newer1 : newer2;
                Assert(duplicateHit is { } value && ReferenceEquals(value.Detection, expected),
                    "A duplicate marker lost its corresponding updated detection.");
            }
            var usb = duplicate1 with { Mode = SsbMode.Usb };
            Assert(control.SetSsbDetections([duplicate1, usb]), "Changing a visible sideband was ignored.");
            control.GetMouseSnapshot(bounds, 1);
            Assert(control.SetSsbDetections([usb, duplicate1]),
                "Reordering same-frequency sidebands did not update hit-test priority.");
        }
        finally
        {
            control.InteractionChanged -= Changed;
            control.ClearHover();
            control.SetSsbDetections([]);
            control.SetSsbActiveFrequency(null);
        }
    }

    private static Grid CreateLayeredContent(HamBandPanoramaControl control,
        out HamBandPanoramaMarkerControl markerLayer)
    {
        markerLayer = new HamBandPanoramaMarkerControl(control);
        control.AttachMarkerLayer(markerLayer);
        return new Grid { Children = { control, markerLayer } };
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
