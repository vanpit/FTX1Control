using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using FTX1Control.Services;
using FTX1Control.Views;

internal static class WaterfallRenderingChecks
{
    private const BindingFlags Fields = BindingFlags.Instance | BindingFlags.NonPublic;
    private static readonly PanoramaRange Range = new(7_000_000, 7_200_000, "40 m");
    private static readonly SdrConnectWaterfallSettings Settings = new(false)
    {
        FrequencySmoothingPercent = 0, TemporalSmoothingPercent = 80
    };

    internal static void Run()
    {
        CheckSnapshots();
        CheckMailboxAndOwnership();
        CheckNonBlockingRendererShutdown();
        CheckImmediatePresentationAndFreeze();
        CheckSourceCadence();
        CheckOverlaysAndResize();
        CheckMouseSnapshotsAndLifecycle();
        CheckRepeatedWindowLifecycle();
        CheckCoalescedHistory();
        MeasureWideRasters();
        Console.WriteLine("Waterfall worker, history, buffer ownership, overlay cache, resize and mouse lifecycle checks passed.");
    }

    private static T Field<T>(object instance, string name) =>
        (T)instance.GetType().GetField(name, Fields)!.GetValue(instance)!;

    private static void Assert(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }

    private sealed class BlockingHistory(OsdWaterfallLine line) : IReadOnlyList<OsdWaterfallLine>, IDisposable
    {
        internal readonly ManualResetEventSlim Started = new();
        internal readonly ManualResetEventSlim Release = new();
        public int Count
        {
            get
            {
                Started.Set();
                Release.Wait();
                return 1;
            }
        }
        public OsdWaterfallLine this[int index] => index == 0 ? line : throw new ArgumentOutOfRangeException(nameof(index));
        public IEnumerator<OsdWaterfallLine> GetEnumerator() => ((IEnumerable<OsdWaterfallLine>)new[] { line }).GetEnumerator();
        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
        public void Dispose() { Started.Dispose(); Release.Dispose(); }
    }

    private static void CheckNonBlockingRendererShutdown()
    {
        using var history = new BlockingHistory(Line(1));
        using var renderer = new WaterfallRenderer("Blocked raster check", frame => frame.Bitmap.Dispose());
        var thread = Field<Thread>(renderer, "_thread");
        renderer.Submit(new WaterfallRenderRequest(history, Range, 64, 2,
            Levels().CaptureRenderSnapshot(), 20, 1));
        Assert(history.Started.Wait(TimeSpan.FromSeconds(5)), "Raster worker did not start.");
        var dispose = Task.Run(renderer.Dispose);
        try
        {
            Assert(dispose.Wait(TimeSpan.FromSeconds(1)), "Disposal waited for a blocked raster worker.");
        }
        finally
        {
            history.Release.Set();
            Assert(dispose.Wait(TimeSpan.FromSeconds(5)), "Renderer disposal did not finish.");
        }
        Wait(() => !thread.IsAlive, pump: false);
        Dispatcher.UIThread.RunJobs();
    }

    internal static void Wait(Func<bool> done, bool pump = true)
    {
        var deadline = Stopwatch.StartNew();
        if (pump && !done())
        {
            var frame = new DispatcherFrame();
            var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1) };
            timer.Tick += (_, _) =>
            {
                if (done() || deadline.Elapsed.TotalSeconds > 10)
                {
                    timer.Stop();
                    frame.Continue = false;
                }
            };
            timer.Start();
            Dispatcher.UIThread.PushFrame(frame);
            if (!done())
                throw new TimeoutException("Waterfall check timed out.");
            return;
        }
        while (!done())
        {
            if (deadline.Elapsed.TotalSeconds > 10)
                throw new TimeoutException("Waterfall check timed out.");
            Thread.Sleep(1);
        }
    }

    private static OsdWaterfallLine Line(long identity, int bins = 64) => new(
        [new PanoramaSpectrumFrame(Range.StartHz, (Range.EndHz - Range.StartHz) / bins,
            Enumerable.Repeat((byte)(identity % 200 + 30), bins).ToArray())],
        identity, 1, 1, Stopwatch.Frequency + identity * Stopwatch.Frequency / 20);

    private static SdrWaterfallLevels Levels()
    {
        var levels = new SdrWaterfallLevels(true);
        levels.ConfigureSdrConnect(Settings);
        return levels;
    }

    private static byte[] Read(WriteableBitmap bitmap)
    {
        using var buffer = bitmap.Lock();
        var bytes = new byte[bitmap.PixelSize.Width * bitmap.PixelSize.Height * 4];
        for (var y = 0; y < bitmap.PixelSize.Height; y++)
            Marshal.Copy(buffer.Address + y * buffer.RowBytes, bytes, y * bitmap.PixelSize.Width * 4,
                bitmap.PixelSize.Width * 4);
        if (buffer.Format == Avalonia.Platform.PixelFormat.Rgba8888)
            for (var i = 0; i < bytes.Length; i += 4)
                (bytes[i], bytes[i + 2]) = (bytes[i + 2], bytes[i]);
        return bytes;
    }

    internal static byte[] ReadRfPixels(Control control) => Read(Field<WriteableBitmap>(control, "_bitmap"));

    internal static void InstallRfBitmap(Control control, byte[] pixels, int width, int height)
    {
        var bitmap = new WriteableBitmap(new PixelSize(width, height), new Vector(96, 96),
            Avalonia.Platform.PixelFormat.Bgra8888, Avalonia.Platform.AlphaFormat.Opaque);
        using (var buffer = bitmap.Lock())
            for (var y = 0; y < height; y++)
                Marshal.Copy(pixels, y * width * 4, buffer.Address + y * buffer.RowBytes, width * 4);
        Field<WriteableBitmap?>(control, "_bitmap")?.Dispose();
        typeof(RfSpectrumControl).GetField("_bitmap", Fields)!.SetValue(control, bitmap);
        typeof(RfSpectrumControl).GetField("_hasRenderedBitmap", Fields)!.SetValue(control, true);
        typeof(RfSpectrumControl).GetField("_dirty", Fields)!.SetValue(control, false);
    }

    internal static void WaitForRf(Control control)
    {
        var center = Field<double>(control, "_viewportCenterHz");
        var width = Field<double>(control, "_viewportWidthHz");
        Wait(() => ((RfSpectrumControl)control).HasRenderedViewport(center, width));
    }

    internal static void ReleaseRf(Control control)
    {
        Field<WaterfallRenderer?>(control, "_renderer")?.Dispose();
        Field<WriteableBitmap?>(control, "_bitmap")?.Dispose();
    }

    private static void CheckSnapshots()
    {
        var history = new OsdWaterfallHistory(20);
        var frame = new FtxSpectrumFrame(1, 1, 1, 1, 0, 7_100_000, 64, 64,
            Enumerable.Repeat((byte)30, 64).ToArray(), true);
        history.Add(frame, Stopwatch.Frequency);
        var first = history.GetSnapshot();
        Assert(ReferenceEquals(first, history.GetSnapshot()), "Unchanged history was cloned again.");
        history.Add(frame with { SpectrumData = Enumerable.Repeat((byte)90, 64).ToArray() },
            Stopwatch.Frequency + 1);
        var second = history.GetSnapshot();
        Assert(first[^1].Frames[0].SpectrumData[0] == 30
            && second[^1].Frames[0].SpectrumData[0] == 90, "A published pending row was mutated.");
        history.Clear();
        Assert(history.GetSnapshot().Count == 0 && second.Count == 1, "Clearing history mutated a snapshot.");
        var levels = Levels();
        var settings = levels.CaptureRenderSnapshot();
        var old = (byte[])settings.Intensities.Clone();
        Assert(ReferenceEquals(settings, levels.CaptureRenderSnapshot()), "Unchanged levels were copied again.");
        var oldMinimum = levels.MinimumDb;
        levels.ConfigureSdrConnect(Settings, 15);
        Assert(levels.MinimumDb == oldMinimum - 15,
            "The active OSD brightness correction did not adjust the waterfall limits.");
        Assert(settings.Intensities.SequenceEqual(old)
            && !ReferenceEquals(settings, levels.CaptureRenderSnapshot()), "Published levels were mutated.");

        var cache = new SdrConnectWaterfallRasterCache();
        uint[] palette = Enumerable.Range(0, 256).Select(i => 0xff000000u | (uint)i).ToArray();
        var line = Line(1);
        cache.Render([line], Range, 64, 2, palette);
        var changed = palette.Select(color => color ^ 0x00ffffff).ToArray();
        Assert(cache.Render([line], Range, 64, 2, changed).SequenceEqual(
            HamBandPanorama.SdrConnectWaterfallPixels([line], Range, 64, 2, changed)),
            "Changing a palette reused stale colored rows.");
        Assert(cache.Render([line], Range, 64, 2, palette, false).SequenceEqual(
            HamBandPanorama.WaterfallPixels([line], Range, 64, 2, palette)),
            "SDRuno row caching changed max aggregation.");
    }

    private static void CheckCoalescedHistory()
    {
        var widths = new[] { 1920, 3840, 7680 };
        var rates = new[] { 30, 40, 60 };
        var speeds = new[] { 20, 40, 60 };
        var palette = Enumerable.Range(0, 256).Select(i => 0xff000000u | (uint)i).ToArray();
        foreach (var sdrConnect in new[] { false, true })
        foreach (var rate in rates)
        foreach (var speed in speeds)
        foreach (var width in widths)
        {
            var history = new OsdWaterfallHistory(speed);
            var full = new SdrConnectWaterfallRasterCache();
            var coalesced = new SdrConnectWaterfallRasterCache();
            byte[]? expected = null;
            byte[]? actual = null;
            for (var i = 0; i < rate; i++)
            {
                var frame = new FtxSpectrumFrame(1, 1, (uint)i, 1, 0, 7_100_000, 64, 64,
                    Enumerable.Repeat((byte)(30 + i % 200), 64).ToArray(), true);
                history.Add(frame, Stopwatch.Frequency + i * Stopwatch.Frequency / rate);
                var lines = history.GetSnapshot();
                expected = sdrConnect
                    ? full.Render(lines, Range, width, 8, palette, Settings, 0, speed)
                    : full.Render(lines, Range, width, 8, palette, false);
                if (i % 2 == 0 || i == rate - 1)
                    actual = sdrConnect
                        ? coalesced.Render(lines, Range, width, 8, palette, Settings, 0, speed)
                        : coalesced.Render(lines, Range, width, 8, palette, false);
            }
            Assert(expected!.SequenceEqual(actual!),
                $"Coalescing lost history: SDRconnect={sdrConnect}, rate={rate}, speed={speed}, width={width}.");
        }
    }

    private static void CheckMailboxAndOwnership()
    {
        var uiThread = Environment.CurrentManagedThreadId;
        var levels = Levels().CaptureRenderSnapshot();
        WaterfallRenderedFrame? current = null;
        var presentations = 0;
        using var renderer = new WaterfallRenderer("Mailbox check", frame =>
        {
            Assert(Environment.CurrentManagedThreadId == uiThread, "Presentation escaped the UI thread.");
            current = frame;
            presentations++;
        });
        var gate = Field<object>(renderer, "_gate");
        lock (gate)
        {
            for (var i = 1; i <= 100; i++)
                renderer.Submit(new WaterfallRenderRequest([Line(i)], Range, 64, 2, levels, 20, i));
        }
        Wait(() => renderer.CompletedFrames == 1, pump: false);
        Assert(presentations == 0, "Rasterization waited for, or ran on, UI.");
        Wait(() => current is not null);
        Assert(presentations == 1 && current!.Request.Version == 100
            && current.Request.History.Count == 100, "Latest-wins lost smoothing input or queued stale presentations.");
        var all = Enumerable.Range(1, 100).Select(i => Line(i)).ToArray();
        var expected = new SdrConnectWaterfallRasterCache().Render(all, Range, 64, 2, levels.Palette,
            levels.Settings, levels.ResetRevision, 20);
        Assert(Read(current!.Bitmap).SequenceEqual(expected), "Coalescing changed temporal smoothing.");
        var first = current.Bitmap;
        var frozen = Read(first);
        renderer.Submit(new WaterfallRenderRequest([.. all, Line(101)], Range, 64, 2, levels, 20, 101));
        Wait(() => renderer.CompletedFrames == 2, pump: false);
        renderer.Submit(new WaterfallRenderRequest([.. all, Line(101), Line(102)], Range, 64, 2, levels, 20, 102));
        Wait(() => renderer.CompletedFrames == 3, pump: false);
        Assert(Read(first).SequenceEqual(frozen), "A worker overwrote the displayed buffer.");
        Wait(() => current.Request.Version == 102);
        Assert(presentations == 2, "Unpresented completed frames accumulated in Dispatcher.");
        renderer.Recycle(first);
        renderer.Recycle(current.Bitmap);
        current = null;

        using var other = new WaterfallRenderer("Parallel check", frame => frame.Bitmap.Dispose());
        var firstThread = Field<Thread>(renderer, "_thread");
        var secondThread = Field<Thread>(other, "_thread");
        Assert(firstThread.ManagedThreadId != secondThread.ManagedThreadId
            && firstThread.ManagedThreadId != uiThread && secondThread.ManagedThreadId != uiThread,
            "Both waterfalls share a raster thread or rasterize on UI.");
        other.Submit(new WaterfallRenderRequest(all, Range, 128, 16, levels, 20, 1));
        Wait(() => other.CompletedFrames > 0);
    }

    private static void CheckImmediatePresentationAndFreeze()
    {
        var presented = new List<long>();
        WaterfallRenderer? renderer = null;
        try
        {
            OsdPresentationFreeze.SetFreeze(OsdFreezeMode.None);
            renderer = new WaterfallRenderer("Immediate presentation check", frame =>
            {
                presented.Add(frame.Request.Version);
                renderer!.Recycle(frame.Bitmap);
            }, OsdStream.Rf);
            var thread = Field<Thread>(renderer, "_thread");
            void SubmitAndWait(int version)
            {
                renderer.Submit(new WaterfallRenderRequest([Line(version)], Range, 64, 2,
                    Levels().CaptureRenderSnapshot(), 20, version));
                Wait(() => renderer.CompletedFrames >= version
                    && (thread.ThreadState & System.Threading.ThreadState.WaitSleepJoin) != 0, pump: false);
            }

            SubmitAndWait(1);
            Dispatcher.UIThread.RunJobs();
            Assert(presented.SequenceEqual(new long[] { 1 }),
                "A completed raster was not published directly by the dispatcher.");
            SubmitAndWait(2);
            Dispatcher.UIThread.RunJobs();
            Assert(presented.SequenceEqual(new long[] { 1, 2 }),
                "A subsequent raster waited for a presentation clock.");

            OsdPresentationFreeze.SetFreeze(OsdFreezeMode.Rf);
            SubmitAndWait(3);
            Dispatcher.UIThread.RunJobs();
            Assert(presented.Count == 2, "A frozen frame was published.");
            SubmitAndWait(4);
            Dispatcher.UIThread.RunJobs();
            Assert(presented.Count == 2, "A replacement frame escaped the freeze.");
            OsdPresentationFreeze.SetFreeze(OsdFreezeMode.None);
            Dispatcher.UIThread.RunJobs();
            Assert(presented.SequenceEqual(new long[] { 1, 2, 4 }),
                "Resuming did not publish exactly the latest completed frame.");

            OsdPresentationFreeze.SetFreeze(OsdFreezeMode.Rf);
            SubmitAndWait(5);
            Dispatcher.UIThread.RunJobs();
            OsdPresentationFreeze.SetFreeze(OsdFreezeMode.None);
            OsdPresentationFreeze.SetFreeze(OsdFreezeMode.Rf);
            Dispatcher.UIThread.RunJobs();
            Assert(presented.Count == 3, "A re-frozen queued frame was published.");
            OsdPresentationFreeze.SetFreeze(OsdFreezeMode.None);
            Dispatcher.UIThread.RunJobs();
            Assert(presented.SequenceEqual(new long[] { 1, 2, 4, 5 }),
                "A re-frozen frame was lost or replayed.");

            OsdPresentationFreeze.SetFreeze(OsdFreezeMode.Rf);
            SubmitAndWait(6);
            Dispatcher.UIThread.RunJobs();
            renderer.Dispose();
            OsdPresentationFreeze.SetFreeze(OsdFreezeMode.None);
            Dispatcher.UIThread.RunJobs();
            Wait(() => !thread.IsAlive, pump: false);
            Assert(presented.Count == 4, "A disposed renderer published a held frame.");
        }
        finally
        {
            OsdPresentationFreeze.SetFreeze(OsdFreezeMode.None);
            renderer?.Dispose();
        }
    }

    private static void CheckSourceCadence()
    {
        var control = new RfSpectrumControl();
        var window = new Window { Width = 900, Height = 240, Content = control };
        try
        {
            var history = new[] { Line(1), Line(2) };
            window.Show();
            window.UpdateLayout();
            var otherLevels = new SdrWaterfallLevels();
            control.UpdateWaterfall([], history, 7_100_000, 200_000, true, otherLevels);
            Wait(() => control.HasRenderedViewport(7_100_000, 200_000));
            control.UpdateWaterfall([], [.. history, Line(3)], 7_100_000, 200_000, true, otherLevels);
            Assert(Field<bool>(control, "_dirty") && Field<DispatcherTimer>(control, "_renderTimer").IsEnabled,
                "The original non-SDRconnect raster timer was not retained.");
            typeof(RfSpectrumControl).GetMethod("OnRenderTimerTick", Fields)!
                .Invoke(control, new object?[] { null, EventArgs.Empty });
            Assert(!Field<bool>(control, "_dirty"), "The RF timer did not submit the latest data.");

            var connectLevels = Levels();
            control.UpdateWaterfall([], history, 7_100_000, 200_000, true, connectLevels);
            Assert(!Field<bool>(control, "_dirty") && !Field<DispatcherTimer>(control, "_renderTimer").IsEnabled,
                "SDRconnect did not submit immediately or left the old timer running.");
            control.UpdateWaterfall([], [.. history, Line(4)], 7_100_000, 200_000, true, connectLevels);
            Assert(!Field<bool>(control, "_dirty"), "A subsequent SDRconnect frame waited for a timer.");
        }
        finally { window.Close(); }
    }

    private static void CheckOverlaysAndResize()
    {
        var control = new HamBandPanoramaControl();
        var history = new[] { Line(1, 512), Line(2, 512) };
        var frame = history[^1].Frames[0];
        var levels = Levels();
        var window = new Window
        {
            Width = 3840, Height = 172, Content = control, WindowDecorations = WindowDecorations.None
        };
        try
        {
            window.Show();
            window.UpdateLayout();
            control.Update(7_100_000, frame, history, levels, true, default);
            ForceRender(control);
            Wait(() => Field<WriteableBitmap?>(control, "_bitmap") is not null);
            var renderer = Field<WaterfallRenderer>(control, "_renderer");
            var count = renderer.CompletedFrames;
            var requested = Field<WaterfallRenderRequest>(control, "_lastRequest");
            for (var i = 0; i < 50; i++)
            {
                control.Update(7_100_000 + i * 10, frame, history, levels, true, default);
                control.SetSsbActiveFrequency(7_100_000 + i * 10);
                ForceRender(control);
            }
            Assert(ReferenceEquals(requested, Field<WaterfallRenderRequest>(control, "_lastRequest"))
                && renderer.CompletedFrames == count, "VFO/overlay changes rerasterized unchanged data.");
            OsdPresentationFreeze.SetFreeze(OsdFreezeMode.Panorama);
            var frozenBitmap = Field<WriteableBitmap>(control, "_bitmap");
            history = [.. history, Line(3, 512)];
            frame = history[^1].Frames[0];
            control.Update(7_100_000, frame, history, levels, true, default);
            Assert(ReferenceEquals(requested, Field<WaterfallRenderRequest>(control, "_lastRequest")),
                "Panorama submitted a raster before the original Render path.");
            ForceRender(control);
            Wait(() => renderer.CompletedFrames > count);
            Assert(ReferenceEquals(frozenBitmap, Field<WriteableBitmap>(control, "_bitmap")),
                "A frozen panorama published a new bitmap.");
            OsdPresentationFreeze.SetFreeze(OsdFreezeMode.None);
            Wait(() => !ReferenceEquals(frozenBitmap, Field<WriteableBitmap>(control, "_bitmap")));
            requested = Field<WaterfallRenderRequest>(control, "_lastRequest");
            Assert(requested.History[^1].Identity == history[^1].Identity,
                "Resuming the panorama did not use the latest history.");
            window.Width = 1920;
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            ForceRender(control);
            Wait(() => Field<WaterfallRenderRequest>(control, "_lastRequest").Width != requested.Width);
            var resized = Field<WaterfallRenderRequest>(control, "_lastRequest");
            Assert(resized.Width != requested.Width, "Resize did not invalidate raster dimensions.");
            Wait(() => Field<WriteableBitmap>(control, "_bitmap").PixelSize.Width == resized.Width);
            var beforeSource = renderer.CompletedFrames;
            control.Update(7_100_000, frame, history, new SdrWaterfallLevels(), true, default);
            ForceRender(control);
            Wait(() => Field<WaterfallRenderRequest>(control, "_lastRequest").Version != resized.Version);
            var source = Field<WaterfallRenderRequest>(control, "_lastRequest");
            Assert(source.Version != resized.Version && source.Levels.Settings is null,
                "Changing SDR source did not invalidate the cache.");
            Wait(() => renderer.CompletedFrames > beforeSource);
            window.Hide();
            Dispatcher.UIThread.RunJobs();
            var hiddenRequest = Field<WaterfallRenderRequest>(control, "_lastRequest");
            var hiddenCount = renderer.CompletedFrames;
            var hiddenHistory = history.Append(Line(4, 512)).ToArray();
            control.Update(7_100_000, hiddenHistory[^1].Frames[0], hiddenHistory,
                new SdrWaterfallLevels(), true, default);
            ForceRender(control);
            var pause = Stopwatch.StartNew();
            Wait(() => pause.ElapsedMilliseconds >= 80);
            Assert(ReferenceEquals(hiddenRequest, Field<WaterfallRenderRequest>(control, "_lastRequest")),
                "A hidden panorama submitted raster work.");
            Assert(renderer.CompletedFrames == hiddenCount, "A hidden panorama continued rasterizing.");
            window.Show();
            ForceRender(control);
            Wait(() => renderer.CompletedFrames > hiddenCount);
        }
        finally { OsdPresentationFreeze.SetFreeze(OsdFreezeMode.None); window.Close(); }
        Assert(Field<WaterfallRenderer?>(control, "_renderer") is null, "Closing a control retained its worker.");

        var rf = new RfSpectrumControl();
        var rfWindow = new Window { Width = 900, Height = 240, Content = rf };
        try
        {
            rfWindow.Show();
            rfWindow.UpdateLayout();
            rf.UpdateWaterfall([], history, 7_100_000, 200_000, true, levels);
            Wait(() => rf.HasRenderedViewport(7_100_000, 200_000));
            var rfRenderer = Field<WaterfallRenderer>(rf, "_renderer");
            var oldCount = rfRenderer.CompletedFrames;
            OsdPresentationFreeze.SetFreeze(OsdFreezeMode.Rf);
            var frozenBitmap = Field<WriteableBitmap>(rf, "_bitmap");
            var nextHistory = history.Append(Line(4, 512)).ToArray();
            rf.UpdateWaterfall([], nextHistory, 7_099_000, 200_000, true, levels);
            Wait(() => rfRenderer.CompletedFrames > oldCount);
            Assert(ReferenceEquals(frozenBitmap, Field<WriteableBitmap>(rf, "_bitmap"))
                && rf.HasRenderedViewport(7_100_000, 200_000),
                "A frozen RF waterfall published a new bitmap.");
            OsdPresentationFreeze.SetFreeze(OsdFreezeMode.None);
            Wait(() => !ReferenceEquals(frozenBitmap, Field<WriteableBitmap>(rf, "_bitmap"))
                && rf.HasRenderedViewport(7_099_000, 200_000));
            history = nextHistory;
            rf.UpdateWaterfall([], history, 7_100_000, 200_000, true, levels);
            Wait(() => rf.HasRenderedViewport(7_100_000, 200_000));
            oldCount = rfRenderer.CompletedFrames;
            rf.UpdateWaterfall([], history, 7_100_000, 200_000, true, levels);
            rf.SetPassbandHighlightIntensity(25);
            ForceRender(rf);
            Assert(rfRenderer.CompletedFrames == oldCount && !Field<bool>(rf, "_dirty"),
                "RF overlay changes scheduled a new raster.");
            var beforeWaiting = rfRenderer.CompletedFrames;
            rf.UpdateWaterfall([], history, 7_000_000, 100_000, true, levels);
            typeof(RfSpectrumControl).GetMethod("OnRenderTimerTick", Fields)!
                .Invoke(rf, new object?[] { null, EventArgs.Empty });
            rf.UpdateWaitingForData(7_000_000, 100_000);
            Wait(() => rfRenderer.CompletedFrames > beforeWaiting, pump: false);
            Dispatcher.UIThread.RunJobs();
            Assert(!rf.HasRenderedViewport(7_100_000, 200_000), "Waiting state retained a valid old viewport.");
            Assert(!Field<bool>(rf, "_hasRenderedBitmap"), "A stale in-flight frame escaped the waiting state.");
        }
        finally { OsdPresentationFreeze.SetFreeze(OsdFreezeMode.None); rfWindow.Close(); }
        Assert(Field<WaterfallRenderer?>(rf, "_renderer") is null, "RF control retained a worker after closing.");
    }

    private static void ForceRender(Control control)
    {
        using var target = new RenderTargetBitmap(new PixelSize(
            Math.Max(1, (int)control.Bounds.Width), Math.Max(1, (int)control.Bounds.Height)));
        target.Render(control);
    }

    private static void CheckMouseSnapshotsAndLifecycle()
    {
        var detection = new SsbDetection(7_100_000, SsbMode.Lsb, 1, 10, 2500, DateTime.UtcNow, DateTime.UtcNow);
        var markers = new PanoramaSsbMarkers().Layout([detection], Range, 800, 23, null, null);
        var snapshot = new PanoramaMouseSnapshot(new PixelRect(-10000, -10000, 826, 172),
            1, 800, 154, markers, Range, true, default);
        Assert(snapshot.Hit(new Point(400, 40))?.Detection.FrequencyHz == detection.FrequencyHz
            && snapshot.Hit(new Point(400, 130)) is null
            && snapshot.CanTune(new Point(100, 100)) && !snapshot.CanTune(new Point(100, 0)),
            "Mouse snapshot changed SSB/RX2 hit testing.");
        for (var i = 0; i < 3; i++)
        {
            var hook = new PanoramaMouseHook(snapshot, _ => { }, (_, _, _) => { });
            var thread = Field<Thread>(hook, "_thread");
            hook.Update(snapshot);
            Wait(() => Field<int>(hook, "_refreshQueued") == 0, pump: false);
            Assert(thread.IsAlive && thread.ManagedThreadId != Environment.CurrentManagedThreadId,
                "Mouse hook did not service messages while UI was blocked.");
            hook.Dispose();
            Assert(!thread.IsAlive, "Mouse hook thread leaked after disposal.");
            Dispatcher.UIThread.RunJobs();
        }
    }

    private static void CheckRepeatedWindowLifecycle()
    {
        var levels = Levels();
        var history = new[] { Line(1), Line(2) };
        for (var i = 0; i < 3; i++)
        {
            var control = new RfSpectrumControl();
            var container = new Border { Child = control };
            var window = new Window { Width = 900, Height = 240, Content = container };
            window.Show();
            window.UpdateLayout();
            control.UpdateWaterfall([], history, 7_100_000, 200_000, true, levels);
            Wait(() => control.HasRenderedViewport(7_100_000, 200_000));
            var renderer = Field<WaterfallRenderer>(control, "_renderer");
            var thread = Field<Thread>(renderer, "_thread");
            if (i == 0)
            {
                container.IsVisible = false;
                var count = renderer.CompletedFrames;
                control.UpdateWaterfall([], [.. history, Line(3)], 7_100_000, 200_000, true, levels);
                var pause = Stopwatch.StartNew();
                Wait(() => pause.ElapsedMilliseconds >= 80);
                Assert(renderer.CompletedFrames == count, "A hidden RF waterfall continued rasterizing.");
                container.IsVisible = true;
                window.UpdateLayout();
                control.UpdateWaterfall([], [.. history, Line(4)], 7_100_000, 200_000, true, levels);
                Wait(() => renderer.CompletedFrames > count);
            }
            if (i == 2)
            {
                control.UpdateWaterfall([], [.. history, Line(4)], 7_100_000, 200_000, true, levels);
                typeof(RfSpectrumControl).GetMethod("OnRenderTimerTick", Fields)!
                    .Invoke(control, new object?[] { null, EventArgs.Empty });
            }
            window.Close();
            Assert(Field<WaterfallRenderer?>(control, "_renderer") is null,
                "Closing OSD retained the raster renderer.");
            Wait(() => !thread.IsAlive, pump: false);
            Dispatcher.UIThread.RunJobs();
            Assert(!thread.IsAlive,
                "Repeated OSD closing retained a raster worker.");
        }

        var tuning = new Window();
        var panorama = new HamBandPanoramaWindow();
        try
        {
            tuning.Show();
            tuning.UpdateLayout();
            panorama.Show();
            var getScreen = typeof(HamBandPanoramaWindow).GetMethod("GetTuningScreen", Fields)!;
            getScreen.Invoke(panorama, new object[] { tuning });
            Assert(!Field<bool>(panorama, "_screenDirty"), "The panorama did not cache its screen.");
            typeof(HamBandPanoramaWindow).GetMethod("OnScreenChanged", Fields)!
                .Invoke(panorama, new object?[] { null, EventArgs.Empty });
            Assert(Field<bool>(panorama, "_screenDirty"), "A screen change did not invalidate the cache.");
            getScreen.Invoke(panorama, new object[] { tuning });
            Assert(!Field<bool>(panorama, "_screenDirty"), "The screen cache was not refreshed.");
        }
        finally { panorama.Close(); tuning.Close(); }
        Assert(Field<Screens?>(panorama, "_trackedScreens") is null,
            "The closed panorama retained screen event subscriptions.");
    }

    private static void MeasureWideRasters()
    {
        foreach (var width in new[] { 3840, 7680 })
        {
            foreach (var connect in new[] { false, true })
            {
                var levels = connect ? Levels() : new SdrWaterfallLevels();
                var snapshot = levels.CaptureRenderSnapshot();
                var history = Enumerable.Range(1, 128).Select(i => Line(i, 8192)).ToArray();
                var advancing = new List<OsdWaterfallLine[]>();
                var next = history;
                for (var i = 0; i < 20; i++)
                {
                    next = [.. next.Skip(1), Line(129 + i, 8192)];
                    advancing.Add(next);
                }
                var cache = new SdrConnectWaterfallRasterCache();
                byte[] Baseline(OsdWaterfallLine[] rows) => connect
                    ? cache.Render(rows, Range, width, 64, snapshot.Palette, levels, 20)
                    : HamBandPanorama.WaterfallPixels(rows, Range, width, 64, snapshot.Palette);
                Baseline(history);
                var beforeBytes = GC.GetAllocatedBytesForCurrentThread();
                var before = Stopwatch.StartNew();
                foreach (var rows in advancing)
                    Baseline(rows);
                var baselineMs = before.Elapsed.TotalMilliseconds / 20;
                var baselineBytes = (GC.GetAllocatedBytesForCurrentThread() - beforeBytes) / 20;
                WaterfallRenderedFrame? ready = null;
                WaterfallRenderer? renderer = null;
                using var lifetime = renderer = new WaterfallRenderer("Measurement", result =>
                {
                    if (ready is not null)
                        renderer!.Recycle(ready.Bitmap);
                    ready = result;
                });
                var request = new WaterfallRenderRequest(history, Range, width, 64, snapshot, 20, 1);
                renderer.Submit(request);
                Wait(() => ready is not null);
                long submitTicks = 0;
                double rasterMs = 0, copyMs = 0;
                long workerBytes = 0;
                foreach (var rows in advancing)
                {
                    var update = request with { History = rows };
                    var completed = renderer.CompletedFrames;
                    var started = Stopwatch.GetTimestamp();
                    renderer.Submit(update);
                    submitTicks += Stopwatch.GetTimestamp() - started;
                    Wait(() => renderer.CompletedFrames > completed, pump: false);
                    Dispatcher.UIThread.RunJobs();
                    rasterMs += renderer.LastRasterMilliseconds;
                    copyMs += renderer.LastCopyMilliseconds;
                    workerBytes += renderer.LastAllocatedBytes;
                }
                var submitMs = submitTicks * 1000d / Stopwatch.Frequency / 20;
                Dispatcher.UIThread.RunJobs();
                Console.WriteLine($"SYNTHETIC advancing rows { (connect ? "SDRconnect" : "SDRuno") } {width}x64: "
                    + $"old-sync-raster={baselineMs:F3}ms/{baselineBytes}B "
                    + $"UI-submit={submitMs:F4}ms worker-raster={rasterMs / 20:F3}ms "
                    + $"worker-copy={copyMs / 20:F3}ms worker-alloc={workerBytes / 20}B");
                Assert(Read(ready!.Bitmap).SequenceEqual(Baseline(advancing[^1])),
                    "Background raster differs from the original synchronous path.");
                renderer.Recycle(ready!.Bitmap);
                ready = null;
            }
        }
    }
}
