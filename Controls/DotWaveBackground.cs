using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Zapret2UI.Controls;

/// <summary>
/// Animated perspective wave of white dots behind the main window.
///
/// <para><b>How a frame is drawn.</b> The 1344 dots are stamped into one <see cref="WriteableBitmap"/>
/// here, and WPF only ever sees that single image. Handing WPF the dots one by one was what made the
/// wave expensive — measured on a 240 Hz display (2026-12-13, i5-10400F, RTX 3050):
/// <c>DrawEllipse</c> per dot, uncapped on the GPU: 103 % of a core (WPF tessellates every anti-aliased
/// ellipse on the CPU, every frame); a pre-rendered bitmap per dot at 60 fps: 45 %, nearly all of it on
/// WPF's render thread, which pays a fixed cost per primitive. One bitmap is one primitive.</para>
///
/// <para>Dots land on quarter-pixel positions (pre-computed coverage masks for each sub-pixel offset),
/// so slow motion does not step from pixel to pixel. Pacing follows the render clock
/// (<see cref="RenderingEventArgs.RenderingTime"/>), so the phase advances by exactly the time between
/// presented frames.</para>
///
/// <para>Frame rate: at most 60 fps on the GPU — Rendering fires at the display rate, 144–240 Hz on
/// gaming monitors, and a slow wave gains nothing above 60 — and 30 fps when the window is drawn in
/// software (<see cref="Throttled"/>), where each frame re-rasterises the whole window on the CPU.</para>
/// </summary>
public sealed class DotWaveBackground : FrameworkElement
{
    private const int Cols = 48;
    private const int Rows = 28;

    private double _phase;

    // UI-thread only: every caller (lite mode, game mode, window activation) runs on the dispatcher.
    private static readonly List<DotWaveBackground> Instances = new();
    private static bool _globalPaused;

    /// <summary>Global pause switch (game mode) — no frames at all while set.</summary>
    public static bool IsPaused
    {
        get => _globalPaused;
        set
        {
            if (_globalPaused == value) return;
            _globalPaused = value;
            foreach (var inst in Instances.ToArray()) inst.UpdateAnimation();
            PausedChanged?.Invoke();
        }
    }

    /// <summary>Raised after <see cref="IsPaused"/> changes. The main window re-decides its render mode on
    /// it (a paused wave needs no GPU) — and must unsubscribe when it closes: this is a static event.</summary>
    public static event Action? PausedChanged;

    /// <summary>Set while the window is drawn in software: frames are then capped at 30 fps, because each
    /// one re-rasterises the whole window on the CPU.</summary>
    public static bool Throttled { get; set; } = true;

    private static readonly TimeSpan ThrottledInterval = TimeSpan.FromMilliseconds(1000.0 / 30);
    /// <summary>60 fps, with 1 ms of slack so a 60 Hz display does not drop every other frame.</summary>
    private static readonly TimeSpan GpuInterval = TimeSpan.FromMilliseconds(1000.0 / 60 - 1);

    private bool _suspended;

    /// <summary>Per-instance stop, for a minimised window: it stays IsVisible, but nobody sees it.</summary>
    public bool IsSuspended
    {
        get => _suspended;
        set
        {
            if (_suspended == value) return;
            _suspended = value;
            UpdateAnimation();
        }
    }

    public DotWaveBackground()
    {
        IsHitTestVisible = false;
        Loaded += (_, _) =>
        {
            if (!Instances.Contains(this)) Instances.Add(this);
            UpdateAnimation();
        };
        Unloaded += (_, _) =>
        {
            Instances.Remove(this);
            StopAnimation();
        };
        IsVisibleChanged += (_, _) => UpdateAnimation();
    }

    private bool _animating;
    private TimeSpan _lastTick;

    private void UpdateAnimation()
    {
        if (!_globalPaused && !_suspended && IsVisible && IsLoaded) StartAnimation();
        else StopAnimation();
    }

    private void StartAnimation()
    {
        if (_animating) return;
        _animating = true;
        _lastTick = TimeSpan.Zero;   // the first tick only takes the time, so a resume does not jump
        CompositionTarget.Rendering += OnRendering;
        DrawFrame();
    }

    private void StopAnimation()
    {
        if (!_animating) return;
        _animating = false;
        CompositionTarget.Rendering -= OnRendering;
        // Lite mode, the tray: give the frame buffer back (a few MB). A paused or minimised wave that
        // is still on screen keeps its last frame as a still.
        if (!IsVisible || !IsLoaded) ReleaseBitmap();
    }

    private void OnRendering(object? sender, EventArgs e)
    {
        if (e is not RenderingEventArgs re) return;
        TimeSpan now = re.RenderingTime;
        if (_lastTick == TimeSpan.Zero) { _lastTick = now; return; }
        // Rendering can fire more than once per frame; this also applies the frame cap.
        if (now - _lastTick < (Throttled ? ThrottledInterval : GpuInterval)) return;

        double dt = (now - _lastTick).TotalSeconds;
        _lastTick = now;
        if (dt > 0.1) dt = 0.1;   // after a stall, carry on rather than leap

        _phase += dt * 0.92; // smooth wave cycle
        DrawFrame();
    }

    // ---- the frame buffer --------------------------------------------------

    private WriteableBitmap? _bitmap;
    private double _scale = 1;          // device pixels per DIP of this element (DPI × UI zoom)
    private int _top;                   // first buffer row, in device pixels from the element's top

    private void ReleaseBitmap()
    {
        if (_bitmap is null) return;
        _bitmap = null;
        InvalidateVisual();
    }

    protected override void OnRenderSizeChanged(SizeChangedInfo sizeInfo)
    {
        base.OnRenderSizeChanged(sizeInfo);
        if (_bitmap is not null) DrawFrame();
    }

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        if (_bitmap is not null) DrawFrame();
    }

    protected override void OnRender(DrawingContext dc)
    {
        if (_bitmap is null) return;
        double w = _bitmap.PixelWidth / _scale, h = _bitmap.PixelHeight / _scale;
        dc.DrawImage(_bitmap, new Rect(0, _top / _scale, w, h));
    }

    /// <summary>Device pixels per DIP here: the monitor DPI times any zoom (LayoutTransform) above us.</summary>
    private double DeviceScale()
    {
        double s = VisualTreeHelper.GetDpi(this).DpiScaleX;
        if (PresentationSource.FromVisual(this)?.RootVisual is Visual root && !ReferenceEquals(root, this))
        {
            try
            {
                var t = TransformToAncestor(root);
                if (t.TryTransform(new Point(0, 0), out var p0) && t.TryTransform(new Point(1, 0), out var p1))
                    s *= Math.Abs(p1.X - p0.X);
            }
            catch (InvalidOperationException) { /* not connected yet */ }
        }
        return s > 0.1 ? s : 1;
    }

    /// <summary>Compute the dots for the current phase and stamp them into the buffer.</summary>
    private void DrawFrame()
    {
        double w = ActualWidth, h = ActualHeight;
        if (w < 20 || h < 20) return;

        double scale = DeviceScale();
        double cx = w * 0.5;
        double horizonY = h * 0.36;
        double groundHeight = h * 0.62;

        // The dots never rise more than (34+16+7)·depth above their row, so the buffer starts a little
        // above the horizon and the empty top third of the window costs nothing.
        int top = Math.Max(0, (int)Math.Floor((horizonY - 70) * scale));
        int pw = (int)Math.Ceiling(w * scale);
        int ph = (int)Math.Ceiling(h * scale) - top;
        if (pw <= 0 || ph <= 0) return;

        if (_bitmap is null || _bitmap.PixelWidth != pw || _bitmap.PixelHeight != ph
            || _scale != scale || _top != top)
        {
            _scale = scale;
            _top = top;
            _bitmap = new WriteableBitmap(pw, ph, 96 * scale, 96 * scale, PixelFormats.Pbgra32, null);
            InvalidateVisual();   // OnRender places the new bitmap; later frames only change its pixels
        }

        var bmp = _bitmap;
        bmp.Lock();
        try
        {
            unsafe
            {
                uint* buf = (uint*)bmp.BackBuffer;
                int stride = bmp.BackBufferStride / 4;
                new Span<uint>(buf, stride * ph).Clear();

                for (int iz = 0; iz < Rows; iz++)
                {
                    double v = (double)iz / (Rows - 1); // 0 (far horizon) to 1 (near foreground)
                    double depth = 0.20 + v * 0.80;     // perspective depth multiplier
                    double spreadX = w * (0.32 + 0.88 * depth);
                    double radius = 1.0 + 2.3 * depth;
                    DotMask mask = Mask(radius * scale);

                    for (int ix = 0; ix < Cols; ix++)
                    {
                        double u = ((double)ix / (Cols - 1)) - 0.5; // -0.5 to 0.5

                        // Dual harmonic undulating wave function (sine + cosine cross-wave)
                        double w1 = Math.Sin(u * 5.8 + _phase) * Math.Cos(v * 4.4 + _phase * 0.82) * 34.0;
                        double w2 = Math.Sin((u * 1.5 + v) * 4.6 + _phase * 1.15) * 16.0;
                        double w3 = Math.Cos(u * 10.5 - _phase * 0.55) * 7.0;
                        double y3d = w1 + w2 + w3;

                        double sx = cx + u * spreadX;
                        double sy = horizonY + v * groundHeight - (y3d * depth);
                        if (sx < -20 || sx > w + 20 || sy < -20 || sy > h + 20) continue;

                        // Opacity based on depth and wave crest height
                        double crestNorm = (y3d + 45.0) / 90.0;
                        double alphaFactor = Math.Clamp((0.08 + 0.72 * (v * v)) * (0.65 + 0.35 * crestNorm), 0.0, 1.0);
                        int alpha = 12 + (int)(alphaFactor * 195);

                        Stamp(buf, stride, pw, ph, mask, sx * scale, sy * scale - top, alpha);
                    }
                }
            }
            bmp.AddDirtyRect(new Int32Rect(0, 0, pw, ph));
        }
        finally { bmp.Unlock(); }
    }

    /// <summary>Blend one white dot (premultiplied «over») centred at device pixel (px, py).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static unsafe void Stamp(uint* buf, int stride, int pw, int ph, DotMask m, double px, double py, int alpha)
    {
        int fx0 = (int)Math.Floor(px), fy0 = (int)Math.Floor(py);
        int qx = (int)Math.Round((px - fx0) * Sub), qy = (int)Math.Round((py - fy0) * Sub);
        if (qx == Sub) { qx = 0; fx0++; }
        if (qy == Sub) { qy = 0; fy0++; }
        byte[] cov = m.Coverage[qy * Sub + qx];
        int ox = fx0 - m.Half, oy = fy0 - m.Half, n = m.Size;

        for (int y = 0; y < n; y++)
        {
            int by = oy + y;
            if ((uint)by >= (uint)ph) continue;
            uint* row = buf + by * stride;
            int ci = y * n;
            for (int x = 0; x < n; x++)
            {
                int c = cov[ci + x];
                if (c == 0) continue;
                int bx = ox + x;
                if ((uint)bx >= (uint)pw) continue;
                int a = c * alpha / 255;
                int d = (int)(row[bx] & 0xFF);
                uint o = (uint)(a + d * (255 - a) / 255);
                row[bx] = o * 0x01010101u;      // white, premultiplied: B = G = R = A
            }
        }
    }

    // ---- dot masks ---------------------------------------------------------

    private const int Sub = 4;   // sub-pixel positions per axis

    /// <summary>Anti-aliased coverage of one dot size at each quarter-pixel offset.</summary>
    private sealed class DotMask
    {
        public required int Size;          // square side, pixels
        public required int Half;          // centre pixel within the square
        public required byte[][] Coverage; // [qy * Sub + qx][y * Size + x], 0…255
    }

    /// <summary>Masks by radius in quarter pixels; a row's dots share one radius, so about ten of them at
    /// 100 % scale, made on first use. Each is 16 offsets × at most 12×12 bytes.</summary>
    private static readonly Dictionary<int, DotMask> Masks = new();

    private static DotMask Mask(double radiusPx)
    {
        int key = Math.Max(2, (int)Math.Round(radiusPx * 4));
        if (Masks.TryGetValue(key, out var mask)) return mask;

        double rx = key / 4.0, ry = rx * 0.88;
        int half = (int)Math.Ceiling(rx) + 1;
        int size = half * 2 + 2;
        var cov = new byte[Sub * Sub][];
        const int SS = 8;   // 8×8 supersampling per pixel
        for (int qy = 0; qy < Sub; qy++)
        for (int qx = 0; qx < Sub; qx++)
        {
            // Dot centre in mask coordinates: the centre pixel's origin plus the sub-pixel offset.
            double ccx = half + (double)qx / Sub, ccy = half + (double)qy / Sub;
            var c = new byte[size * size];
            for (int y = 0; y < size; y++)
            for (int x = 0; x < size; x++)
            {
                int hits = 0;
                for (int sy = 0; sy < SS; sy++)
                for (int sx = 0; sx < SS; sx++)
                {
                    double dx = (x + (sx + 0.5) / SS - ccx) / rx, dy = (y + (sy + 0.5) / SS - ccy) / ry;
                    if (dx * dx + dy * dy <= 1) hits++;
                }
                c[y * size + x] = (byte)(hits * 255 / (SS * SS));
            }
            cov[qy * Sub + qx] = c;
        }
        mask = new DotMask { Size = size, Half = half, Coverage = cov };
        Masks[key] = mask;
        return mask;
    }
}
