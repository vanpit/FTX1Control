using System;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Media;

namespace FTX1Control.Views;

// Three retained, per-pixel-alpha strips. No surface behind the plots, no Avalonia
// invalidations. WS_EX_LAYERED + WS_EX_TRANSPARENT passes input across processes.
internal sealed class GamingGlow(bool top) : IDisposable
{
    private readonly Strip _left = new(), _right = new(), _edge = new();
    private byte[] _mask = [];
    private readonly int[] _palette = new int[256];
    private int[] _row = [];
    private (int Width, int Height, int A, int B, int C, int Step, int Radius) _shape;
    private Color _color;
    internal nint EdgeHandle => _edge.Handle;
    internal int BufferBytes => _mask.Length + 4 * (_row.Length + _palette.Length)
        + _left.Bytes + _right.Bytes + _edge.Bytes;
    internal int Generations { get; private set; }

    internal void Update(nint panel, PixelPoint origin, int width, int height, int slide, int crop,
        int radius, bool clipSlide, int[] outline, Color color, int intensity)
    {
        int visible = height - Math.Abs(slide);
        if (visible <= 0 || intensity == 0) { Hide(); return; }
        // Read the same physical vertices used by SetWindowRgn, relative to the
        // moving left edge. Once cropped straight, expansion only moves the ends.
        int a = outline[14] - crop, b = outline[12] - crop, c = outline[10] - crop;
        int step = Math.Abs(outline[15] - outline[1]);
        int end = c + radius;
        int middle = width - 2 * (crop + c);
        bool changed = _shape != (width, height, a, b, c, step, radius);
        if (changed)
        {
            if (!_left.Ensure(end, height + radius) || !_right.Ensure(end, height + radius)
                || !_edge.Ensure(width, radius)) { Hide(); return; }
            if (_row.Length < width) _row = new int[width];
            int count = end * (height + radius);
            if (_mask.Length < count) _mask = new byte[count];
            BuildMask(_mask, height, radius, a, b, c, step);
            _shape = (width, height, a, b, c, step, radius);
            Generations++;
        }
        bool repaint = changed || _color != color;
        if (repaint)
        {
            _color = color;
            Tint(_palette, color);
            for (int y = 0; y < height + radius; y++)
            {
                int line = top ? y : height + radius - y - 1;
                for (int x = 0; x < end; x++) _row[x] = _palette[_mask[y * end + x]];
                _left.Write(line, _row, end);
                Array.Reverse(_row, 0, end);
                _right.Write(line, _row, end);
            }
            for (int y = 0; y < radius; y++)
            {
                Array.Fill(_row, _palette[Distance(y + .5, radius)], 0, width);
                _edge.Write(top ? y : radius - y - 1, _row, width);
            }
        }

        // Clip the slide at the monitor boundary, even with another screen above/below.
        int x0 = origin.X + crop - radius;
        int y0 = top ? origin.Y : origin.Y + height - visible - radius;
        byte opacity = (byte)Math.Round(255 * intensity / 100d * Math.Min(1, visible / (double)radius));
        // Unless another monitor would expose the hidden portion, the compositor
        // can move all three cached surfaces together without uploading pixels.
        int sideY = top && !clipSlide ? y0 + slide : y0;
        int sideHeight = (clipSlide ? visible : height) + radius;
        int sourceY = top && clipSlide ? -slide : 0;
        int edgeY = top ? y0 + visible : y0;
        if (!repaint && _left.Matches(end, sideHeight, sourceY, opacity)
            && _right.Matches(end, sideHeight, sourceY, opacity) && _edge.Matches(middle, radius, 0, opacity))
        {
            nint batch = BeginDeferWindowPos(3);
            batch = _left.Move(batch, x0, sideY);
            batch = _right.Move(batch, x0 + end + middle, sideY);
            batch = _edge.Move(batch, x0 + end, edgeY);
            if (batch != 0 && EndDeferWindowPos(batch)) return;
        }
        _left.Show(panel, x0, sideY, end, sideHeight, sourceY, opacity);
        _right.Show(panel, x0 + end + middle, sideY, end, sideHeight, sourceY, opacity);
        _edge.Show(panel, x0 + end, edgeY, middle, radius, 0, opacity);
    }

    private static byte Distance(double distance, int radius) =>
        (byte)Math.Min(255, Math.Round(distance * 255 / radius));

    // One mirrored end, in physical pixels. 255 also masks the entire interior.
    internal static void BuildMask(Span<byte> mask, int h, int r, int a, int b, int c, int step)
    {
        static double Squared(double x, double y, double dx, double dy)
        {
            double t = Math.Clamp((x * dx + y * dy) / (dx * dx + dy * dy), 0, 1);
            x -= dx * t;
            y -= dy * t;
            return x * x + y * y;
        }
        int i = 0;
        for (double y = .5; y < h + r; y++)
        {
            double boundary = y < step ? a * y / step : b + (c - b) * (y - step) / (h - step);
            for (double x = .5 - r; x < c; x++)
            {
                if (y < h && x >= boundary) { mask[i++] = 255; continue; }
                double d = Math.Min(Squared(x, y, a, step), Squared(x - b, y - step, c - b, h - step));
                if (b > a) d = Math.Min(d, Squared(x - a, y - step, b - a, 0));
                mask[i++] = Distance(Math.Sqrt(d), r);
            }
        }
    }

    internal static void Tint(Span<int> palette, Color color)
    {
        for (int i = 0; i < 256; i++)
        {
            double t = 1 - i / 255d;
            double neon = .57 * Math.Pow(t, 1.8);
            double shadow = .28 * t * t * t * (1 - neon);
            int alpha = (int)Math.Round(255 * (neon + shadow));
            palette[i] = alpha << 24 | (int)Math.Round(color.R * neon) << 16
                | (int)Math.Round(color.G * neon) << 8 | (int)Math.Round(color.B * neon);
        }
    }

    internal void Hide() { _left.Hide(); _right.Hide(); _edge.Hide(); }
    public void Dispose() { _left.Dispose(); _right.Dispose(); _edge.Dispose(); }

    private sealed class Strip : IDisposable
    {
        private nint _window, _dc, _bitmap, _bits, _old;
        private int _width, _height;
        private bool _visible;
        private (int Width, int Height, int SourceY, byte Opacity) _shown;
        internal bool Matches(int w, int h, int sourceY, byte opacity) =>
            _visible && _shown == (w, h, sourceY, opacity);

        internal nint Move(nint batch, int x, int y) => batch == 0 ? 0 :
            DeferWindowPos(batch, _window, 0, x, y, 0, 0, 0x15); // no resize, z-order or activation

        internal nint Handle => _window;
        internal int Bytes => _width * _height * 4;

        internal bool Ensure(int width, int height)
        {
            if (_bitmap != 0 && width <= _width && height <= _height) return true;
            if (_window == 0)
            {
                const uint layered = 0x80000, transparent = 0x20, tool = 0x80, topmost = 8, noActivate = 0x08000000;
                _window = CreateWindowExW(layered | transparent | tool | topmost | noActivate, "STATIC", null,
                    0x80000000, 0, 0, 0, 0, 0, 0, 0, 0);
                if (_window == 0) return false;
            }
            if (_dc == 0) _dc = CreateCompatibleDC(0);
            if (_dc == 0) return false;
            var header = new Header { Size = 40, Width = width, Height = -height, Planes = 1, Depth = 32 };
            nint bitmap = CreateDIBSection(_dc, ref header, 0, out var bits, 0, 0);
            if (bitmap == 0) return false;
            var previous = SelectObject(_dc, bitmap);
            if (previous == 0) { DeleteObject(bitmap); return false; }
            if (_bitmap == 0) _old = previous;
            else DeleteObject(_bitmap);
            (_bitmap, _bits, _width, _height) = (bitmap, bits, width, height);
            return true;
        }

        internal void Write(int y, int[] row, int width) => Marshal.Copy(row, 0, _bits + y * _width * 4, width);

        internal void Show(nint panel, int x, int y, int w, int h, int sourceY, byte opacity)
        {
            var dest = new Pair(x, y);
            var size = new Pair(w, h);
            var source = new Pair(0, sourceY);
            // AC_SRC_OVER, SourceConstantAlpha, AC_SRC_ALPHA; premultiplied BGRA.
            int blend = (1 << 24) | (opacity << 16);
            if (!UpdateLayeredWindow(_window, 0, ref dest, ref size, _dc, ref source, 0, ref blend, 2))
            {
                Hide();
                return;
            }
            _shown = (w, h, sourceY, opacity);
            if (!_visible)
                _visible = SetWindowPos(_window, panel, 0, 0, 0, 0, 0x53); // show behind panel, no activation
        }

        internal void Hide()
        {
            if (_visible) ShowWindow(_window, 0);
            _visible = false;
        }

        public void Dispose()
        {
            if (_window != 0) DestroyWindow(_window);
            if (_bitmap != 0) { SelectObject(_dc, _old); DeleteObject(_bitmap); }
            if (_dc != 0) DeleteDC(_dc);
            _window = _bitmap = _dc = 0;
            _visible = false;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Header
    {
        public int Size, Width, Height;
        public short Planes, Depth;
        public int Compression, Bytes, X, Y, Used, Important;
    }
    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct Pair(int X, int Y);

    [DllImport("user32", CharSet = CharSet.Unicode)]
    private static extern nint CreateWindowExW(uint ex, string cls, string? title, uint style, int x, int y,
        int w, int h, nint parent, nint menu, nint instance, nint param);
    [DllImport("user32")] private static extern bool UpdateLayeredWindow(nint hwnd, nint dst, ref Pair point,
        ref Pair size, nint dc, ref Pair source, int key, ref int blend, int flags);
    [DllImport("user32")] private static extern nint BeginDeferWindowPos(int count);
    [DllImport("user32")] private static extern nint DeferWindowPos(nint batch, nint hwnd, nint after,
        int x, int y, int w, int h, uint flags);
    [DllImport("user32")] private static extern bool EndDeferWindowPos(nint batch);
    [DllImport("user32")] private static extern bool SetWindowPos(nint hwnd, nint after, int x, int y, int w, int h, uint flags);
    [DllImport("user32")] private static extern bool ShowWindow(nint hwnd, int command);
    [DllImport("user32")] private static extern bool DestroyWindow(nint hwnd);
    [DllImport("gdi32")] private static extern nint CreateCompatibleDC(nint dc);
    [DllImport("gdi32")] private static extern nint CreateDIBSection(nint dc, ref Header header, int usage, out nint bits, nint section, int offset);
    [DllImport("gdi32")] private static extern nint SelectObject(nint dc, nint obj);
    [DllImport("gdi32")] private static extern bool DeleteObject(nint obj);
    [DllImport("gdi32")] private static extern bool DeleteDC(nint dc);
}
