using System;
using System.Buffers;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using Avalonia;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using FTX1Control.Services;

namespace FTX1Control.Views;

internal sealed record WaterfallRenderRequest(
    IReadOnlyList<OsdWaterfallLine> History, PanoramaRange Range, int Width, int Height,
    SdrWaterfallLevels.RenderSnapshot Levels, int LinesPerSecond, long Version,
    PanoramaSpectrumFrame? Spectrum = null, double SpectrumWidth = 0, double SpectrumHeight = 0,
    bool AbsoluteScale = false, SdrRasterDiagnostic? Diagnostic = null);

// Spectrum points are leased only until the presentation callback returns.
internal sealed record WaterfallRenderedFrame(
    WaterfallRenderRequest Request, WriteableBitmap Bitmap, Point[]? Spectrum,
    long Started, long Finished, long Copied, long AllocatedBytes);

// Each instance owns one persistent raster thread. Only completed, immutable images cross to UI.
internal sealed class WaterfallRenderer : IDisposable
{
    private readonly object _gate = new();
    private readonly AutoResetEvent _wake = new(false);
    private SdrConnectWaterfallRasterCache _cache = new();
    private bool? _sdrConnect;
    private readonly Stack<WriteableBitmap> _spares = new();
    private readonly Action<WaterfallRenderedFrame> _present;
    private readonly Thread _thread;
    private WaterfallRenderRequest? _pending;
    private WaterfallRenderedFrame? _ready;
    private bool _presentationQueued;
    private bool _stopped;
    private byte[] _rgbaRow = [];
    private long _completedFrames;
    internal long CompletedFrames => Interlocked.Read(ref _completedFrames);
    internal double LastRasterMilliseconds { get; private set; }
    internal double LastCopyMilliseconds { get; private set; }
    internal long LastAllocatedBytes { get; private set; }

    internal WaterfallRenderer(string name, Action<WaterfallRenderedFrame> present)
    {
        _present = present;
        _thread = new Thread(Run) { IsBackground = true, Name = name };
        _thread.Start();
    }

    internal void Submit(WaterfallRenderRequest request)
    {
        lock (_gate)
        {
            if (_stopped)
                return;
            // Dropping presentations must not drop committed lines needed by temporal smoothing.
            if (_pending is { } previous && previous.History.Count > 0 && request.History.Count > 0
                && previous.History[^1].Generation == request.History[^1].Generation
                && previous.History[^1].StreamId == request.History[^1].StreamId
                && previous.History[0].Identity < request.History[0].Identity
                && request.History[0].Identity > 0)
            {
                List<OsdWaterfallLine>? merged = null;
                foreach (var line in previous.History)
                {
                    if (!line.IsPending && line.Identity < request.History[0].Identity)
                        (merged ??= []).Add(line);
                }
                if (merged is not null)
                {
                    merged.AddRange(request.History);
                    request = request with { History = merged };
                }
            }
            _pending = request;
            _wake.Set();
        }
    }

    internal void Recycle(WriteableBitmap bitmap)
    {
        lock (_gate)
        {
            if (_stopped)
                bitmap.Dispose();
            else
                _spares.Push(bitmap);
        }
    }

    private void Run()
    {
        try
        {
            while (true)
            {
                _wake.WaitOne();
                WaterfallRenderRequest? request;
                lock (_gate)
                {
                    if (_stopped)
                        return;
                    request = _pending;
                    _pending = null;
                }
                if (request is null)
                    continue;
                var allocated = GC.GetAllocatedBytesForCurrentThread();
                var started = Stopwatch.GetTimestamp();
                var sdrConnect = request.Levels.Settings is not null;
                if (_sdrConnect != sdrConnect)
                {
                    _cache = new SdrConnectWaterfallRasterCache();
                    _sdrConnect = sdrConnect;
                }
                var pixels = request.Levels.Settings is { } settings
                    ? _cache.Render(request.History, request.Range, request.Width, request.Height,
                        request.Levels.Palette, settings, request.Levels.ResetRevision, request.LinesPerSecond)
                    : _cache.Render(request.History, request.Range,
                        request.Width, request.Height, request.Levels.Palette, false);
                Point[]? geometry = null;
                if (request.Spectrum is { } spectrum)
                {
                    var samples = HamBandPanorama.MaxResample(spectrum, request.Range, request.Width);
                    geometry = ArrayPool<Point>.Shared.Rent(samples.Length);
                    for (var i = 0; i < samples.Length; i++)
                    {
                        geometry[i] = new Point(request.SpectrumWidth * i / Math.Max(1, samples.Length - 1d),
                            request.SpectrumHeight * (1 - request.Levels.Intensities[samples[i]] / 255d));
                    }
                }
                var finished = Stopwatch.GetTimestamp();
                var bitmap = TakeBitmap(request.Width, request.Height);
                try
                {
                    CopyPixels(bitmap, pixels, request.Width, request.Height);
                }
                catch
                {
                    bitmap.Dispose();
                    throw;
                }
                var copied = Stopwatch.GetTimestamp();
                var result = new WaterfallRenderedFrame(request, bitmap, geometry, started, finished,
                    copied, GC.GetAllocatedBytesForCurrentThread() - allocated);
                bool post;
                lock (_gate)
                {
                    if (_stopped)
                    {
                        bitmap.Dispose();
                        ReturnSpectrum(result);
                        return;
                    }
                    if (_ready is { } old)
                    {
                        _spares.Push(old.Bitmap);
                        ReturnSpectrum(old);
                    }
                    _ready = result;
                    Interlocked.Increment(ref _completedFrames);
                    post = !_presentationQueued;
                    _presentationQueued = true;
                }
                if (post)
                    Dispatcher.UIThread.Post(Present, DispatcherPriority.Render);
            }
        }
        catch (Exception exception)
        {
            Trace.TraceError($"Waterfall renderer '{_thread.Name}' failed: {exception}");
            Dispatcher.UIThread.Post(() => throw new InvalidOperationException(
                $"Waterfall renderer '{_thread.Name}' failed.", exception));
        }
    }

    private WriteableBitmap TakeBitmap(int width, int height)
    {
        lock (_gate)
        {
            while (_spares.TryPop(out var bitmap))
            {
                if (bitmap.PixelSize == new PixelSize(width, height))
                    return bitmap;
                bitmap.Dispose();
            }
        }
        return new WriteableBitmap(new PixelSize(width, height), new Vector(96, 96),
            PixelFormat.Bgra8888, AlphaFormat.Opaque);
    }

    private void CopyPixels(WriteableBitmap bitmap, byte[] pixels, int width, int height)
    {
        using var buffer = bitmap.Lock();
        var rowBytes = width * 4;
        if (buffer.Size != new PixelSize(width, height) || buffer.RowBytes < rowBytes
            || (buffer.Format != PixelFormat.Bgra8888 && buffer.Format != PixelFormat.Rgba8888))
            throw new InvalidOperationException("Unexpected waterfall framebuffer format or dimensions.");
        if (buffer.Format == PixelFormat.Bgra8888 && buffer.RowBytes == rowBytes)
        {
            Marshal.Copy(pixels, 0, buffer.Address, rowBytes * height);
            return;
        }
        var rgba = buffer.Format == PixelFormat.Rgba8888;
        if (rgba && _rgbaRow.Length != rowBytes)
            _rgbaRow = new byte[rowBytes];
        for (var y = 0; y < height; y++)
        {
            var offset = y * rowBytes;
            if (rgba)
                for (var x = 0; x < rowBytes; x += 4)
                {
                    _rgbaRow[x] = pixels[offset + x + 2];
                    _rgbaRow[x + 1] = pixels[offset + x + 1];
                    _rgbaRow[x + 2] = pixels[offset + x];
                    _rgbaRow[x + 3] = pixels[offset + x + 3];
                }
            Marshal.Copy(rgba ? _rgbaRow : pixels, rgba ? 0 : offset,
                buffer.Address + y * buffer.RowBytes, rowBytes);
        }
    }

    private void Present()
    {
        WaterfallRenderedFrame? frame;
        lock (_gate)
        {
            frame = _ready;
            _ready = null;
            _presentationQueued = false;
        }
        if (frame is null)
            return;
        LastRasterMilliseconds = Stopwatch.GetElapsedTime(frame.Started, frame.Finished).TotalMilliseconds;
        LastCopyMilliseconds = Stopwatch.GetElapsedTime(frame.Finished, frame.Copied).TotalMilliseconds;
        LastAllocatedBytes = frame.AllocatedBytes;
        var started = Stopwatch.GetTimestamp();
        try
        {
            _present(frame);
        }
        finally
        {
            ReturnSpectrum(frame);
        }
        SdrTimingDiagnostics.RendererPresented(_thread.Name!, frame.Started, frame.Finished,
            frame.Copied, started, Stopwatch.GetTimestamp(), frame.AllocatedBytes);
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_stopped)
                return;
            _stopped = true;
            _pending = null;
            _wake.Set();
        }
        _thread.Join();
        lock (_gate)
        {
            if (_ready is { } ready)
            {
                ready.Bitmap.Dispose();
                ReturnSpectrum(ready);
            }
            _ready = null;
            while (_spares.TryPop(out var bitmap))
                bitmap.Dispose();
        }
        _wake.Dispose();
    }

    private static void ReturnSpectrum(WaterfallRenderedFrame frame)
    {
        if (frame.Spectrum is { } points)
            ArrayPool<Point>.Shared.Return(points);
    }
}
