using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Nectar.WinUI.Windows;

/// <summary>
/// Bounded, click-through (WS_EX_TRANSPARENT | WS_EX_NOACTIVATE) Win32 layered overlay
/// that presents a sculptural monochrome-obsidian glass reveal around the target iPhone Link
/// frame: a critically-damped EaseOutQuint frosted-obsidian veil with a whisper-thin 1px
/// platinum specular hairline and calm top-edge luminance breathe while mirroring starts,
/// then crossfading seamlessly into the live window.
/// Allocates zero resources when idle and disposes all GDI/HWND handles immediately on exit.
/// </summary>
public sealed class PerimeterTraceOverlay : IDisposable
{
    private const string WindowClassName = "NectarPerimeterTraceOverlayClass";
    private const uint WS_POPUP = 0x80000000;
    private const uint WS_EX_TRANSPARENT = 0x00000020;
    private const uint WS_EX_TOOLWINDOW = 0x00000080;
    private const uint WS_EX_TOPMOST = 0x00000008;
    private const uint WS_EX_LAYERED = 0x00080000;
    private const uint WS_EX_NOACTIVATE = 0x08000000;
    private const int SW_SHOWNOACTIVATE = 4;
    private const uint ULW_ALPHA = 0x00000002;
    private const byte AC_SRC_OVER = 0x00;
    private const byte AC_SRC_ALPHA = 0x01;
    private const uint BI_RGB = 0;
    private const uint DIB_RGB_COLORS = 0;
    private const int MarginPx = 20;

    private delegate IntPtr WndProcDelegate(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);
    private static readonly WndProcDelegate PinnedWndProc = OverlayWndProc;
    private static bool _classRegistered;
    private static readonly object ClassLock = new();

    private readonly int _winX;
    private readonly int _winY;
    private readonly int _winW;
    private readonly int _winH;
    private readonly float _startCx;
    private readonly float _startCy;
    private readonly float _startW;
    private readonly float _startH;
    private readonly float _endCx;
    private readonly float _endCy;
    private readonly float _endW;
    private readonly float _endH;
    private readonly float _endR;
    private readonly float _diCx;
    private readonly float _diCy;
    private readonly float _diW;
    private readonly float _diH;
    private readonly float _scale;

    private const uint WM_CLOSE = 0x0010;
    private const int SW_HIDE = 0;

    private readonly object _nativeSync = new();
    private readonly byte[] _pixels;
    private IntPtr _hwnd;
    private IntPtr _screenDc;
    private IntPtr _memDc;
    private IntPtr _hBitmap;
    private IntPtr _oldBitmap;
    private IntPtr _dibBits;
    private int _ownerThreadId;

    private readonly CancellationTokenSource _cts = new();
    private volatile int _phase; // 0 = notch blob -> Dynamic Island + perimeter trace, 1 = smooth handoff, 2 = abort fade
    private long _phaseStartTick;
    private Task? _renderLoopTask;
    private int _disposed;

    public PerimeterTraceOverlay(
        int notchAnchorX,
        int notchAnchorY,
        int targetLeft,
        int targetTop,
        int targetWidth,
        int targetHeight,
        double dpiScale)
    {
        _scale = (float)Math.Clamp(dpiScale, 1.0, 3.0);
        _endW = Math.Max(32f, targetWidth);
        _endH = Math.Max(32f, targetHeight);
        _endR = Math.Min(_endW * 0.14f, 34f * _scale);

        _startW = Math.Clamp(164f * _scale, 96f, _endW * 0.85f);
        _startH = Math.Clamp(28f * _scale, 20f, _endH * 0.25f);

        // Target iPhone Dynamic Island geometry seated at top-center inside the phone bezel
        _diW = Math.Clamp(_endW * 0.27f, 54f, 96f * _scale);
        _diH = Math.Clamp(20f * _scale, 16f, 26f * _scale);
        float diWorldX = targetLeft + _endW * 0.5f;
        float diWorldY = targetTop + Math.Clamp(26f * _scale, 18f, _endH * 0.12f);

        float startLeft = notchAnchorX - _startW * 0.5f;
        float startTop = notchAnchorY;
        float minLeft = MathF.Min(startLeft, targetLeft) - MarginPx;
        float minTop = MathF.Min(startTop, targetTop) - MarginPx;
        float maxRight = MathF.Max(startLeft + _startW, targetLeft + _endW) + MarginPx;
        float maxBottom = MathF.Max(startTop + _startH, targetTop + _endH) + MarginPx;

        _winX = (int)MathF.Floor(minLeft);
        _winY = (int)MathF.Floor(minTop);
        _winW = Math.Clamp((int)MathF.Ceiling(maxRight - minLeft), 64, 2400);
        _winH = Math.Clamp((int)MathF.Ceiling(maxBottom - minTop), 64, 1800);

        _startCx = notchAnchorX - _winX;
        _startCy = notchAnchorY + _startH * 0.5f - _winY;
        _endCx = targetLeft + _endW * 0.5f - _winX;
        _endCy = targetTop + _endH * 0.5f - _winY;
        _diCx = diWorldX - _winX;
        _diCy = diWorldY - _winY;
        _pixels = new byte[_winW * _winH * 4];
    }

    public bool Start()
    {
        if (Volatile.Read(ref _disposed) != 0) return false;
        if (!CreateOverlayWindow()) return false;

        _renderLoopTask = Task.Run(() => RunRenderLoopAsync(_cts.Token));
        return true;
    }

    public async Task CompleteHandoffAsync()
    {
        if (Volatile.Read(ref _disposed) != 0 || _hwnd == IntPtr.Zero) return;
        _phaseStartTick = Stopwatch.GetTimestamp();
        _phase = 1; // Calm obsidian crossfade into live window
        if (_renderLoopTask is not null)
        {
            try { await _renderLoopTask.WaitAsync(TimeSpan.FromMilliseconds(360)); } catch { }
        }
        Dispose();
    }

    public async Task AbortFadeOutAsync()
    {
        if (Volatile.Read(ref _disposed) != 0 || _hwnd == IntPtr.Zero) return;
        _phaseStartTick = Stopwatch.GetTimestamp();
        _phase = 2; // Clean fade-out on timeout/failure
        if (_renderLoopTask is not null)
        {
            try { await _renderLoopTask.WaitAsync(TimeSpan.FromMilliseconds(260)); } catch { }
        }
        Dispose();
    }

    private bool CreateOverlayWindow()
    {
        try
        {
            EnsureWindowClassRegistered();
            uint exStyle = WS_EX_LAYERED | WS_EX_TRANSPARENT | WS_EX_NOACTIVATE | WS_EX_TOPMOST | WS_EX_TOOLWINDOW;
            _hwnd = CreateWindowExW(
                exStyle,
                WindowClassName,
                string.Empty,
                WS_POPUP,
                _winX,
                _winY,
                _winW,
                _winH,
                IntPtr.Zero,
                IntPtr.Zero,
                GetModuleHandleW(null),
                IntPtr.Zero);

            if (_hwnd == IntPtr.Zero) return false;
            _ownerThreadId = Environment.CurrentManagedThreadId;

            _screenDc = GetDC(IntPtr.Zero);
            if (_screenDc == IntPtr.Zero) return false;

            _memDc = CreateCompatibleDC(_screenDc);
            if (_memDc == IntPtr.Zero) return false;

            var bmi = new BITMAPINFO
            {
                bmiHeader = new BITMAPINFOHEADER
                {
                    biSize = (uint)Marshal.SizeOf<BITMAPINFOHEADER>(),
                    biWidth = _winW,
                    biHeight = -_winH,
                    biPlanes = 1,
                    biBitCount = 32,
                    biCompression = BI_RGB
                }
            };

            _hBitmap = CreateDIBSection(_screenDc, ref bmi, DIB_RGB_COLORS, out _dibBits, IntPtr.Zero, 0);
            if (_hBitmap == IntPtr.Zero || _dibBits == IntPtr.Zero) return false;

            _oldBitmap = SelectObject(_memDc, _hBitmap);
            ShowWindow(_hwnd, SW_SHOWNOACTIVATE);
            return true;
        }
        catch
        {
            CleanupNativeResources();
            return false;
        }
    }

    private async Task RunRenderLoopAsync(CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        try
        {
            while (!ct.IsCancellationRequested && _hwnd != IntPtr.Zero)
            {
                double elapsedMs = sw.Elapsed.TotalMilliseconds;
                int mode = _phase;
                double phaseMs = mode == 0
                    ? elapsedMs
                    : (Stopwatch.GetTimestamp() - _phaseStartTick) * 1000.0 / Stopwatch.Frequency;

                Array.Clear(_pixels, 0, _pixels.Length);

                if (mode == 0)
                {
                    // Stage 1 (0..460ms): Glassmorphic blob detaches from Notch and glides along arc into iPhone's Dynamic Island
                    float moveRaw = (float)Math.Clamp(elapsedMs / 460.0, 0.0, 1.0);
                    float moveT = EaseInOutQuint(moveRaw);
                    (float bx, float by, float tx, float ty) = EvalBlobArc(moveT);
                    float flightPulse = MathF.Sin(moveT * MathF.PI); // peaks mid-flight for liquid metaball tail

                    float blobW = Lerp(_startW, _diW, EaseOutQuart(moveRaw)) + 16f * _scale * flightPulse;
                    float blobH = Lerp(_startH, _diH, EaseOutQuart(moveRaw)) - 3f * _scale * flightPulse;
                    float tailStrength = flightPulse * (1f - Math.Clamp((moveRaw - 0.72f) / 0.28f, 0f, 1f));
                    float blobAlpha = 0.88f;

                    // Stage 2 (300..780ms): Dual symmetrical platinum perimeter trace radiates out from above Dynamic Island
                    float traceRaw = (float)Math.Clamp((elapsedMs - 300.0) / 480.0, 0.0, 1.0);
                    float traceProgress = EaseOutQuart(traceRaw);
                    float fillProgress = EaseOutCubic((float)Math.Clamp((elapsedMs - 360.0) / 420.0, 0.0, 1.0));

                    float breathe = elapsedMs <= 780.0
                        ? 1f
                        : 0.78f + 0.22f * MathF.Sin((float)((elapsedMs - 780.0) * 0.0032));
                    float shimmerPhase = elapsedMs <= 780.0 ? -1f : (float)(((elapsedMs - 780.0) % 2200.0) / 2200.0);

                    if (traceProgress > 0.001f)
                    {
                        RenderPerimeterFrame(
                            _endCx, _endCy, _endW, _endH, _endR,
                            traceProgress,
                            fillAlpha: 0.28f * fillProgress,
                            rimAlpha: 0.52f * breathe,
                            shimmerPhase);
                    }

                    RenderGlassBlob(bx, by, blobW, blobH, tx, ty, tailStrength, blobAlpha, rimAlpha: 0.62f * breathe);
                }
                else if (mode == 1)
                {
                    if (phaseMs >= 240.0)
                    {
                        PresentFrame();
                        break;
                    }
                    float t = EaseOutCubic((float)Math.Clamp(phaseMs / 240.0, 0.0, 1.0));
                    float fade = 1f - t;
                    float settle = 1f + 0.005f * t;
                    RenderPerimeterFrame(
                        _endCx, _endCy, _endW * settle, _endH * settle, _endR * settle,
                        traceProgress: 1f,
                        fillAlpha: 0.24f * fade,
                        rimAlpha: 0.54f * fade,
                        shimmerPhase: -1f);
                    RenderGlassBlob(_diCx, _diCy, _diW, _diH, 1f, 0f, 0f, blobAlpha: 0.85f * fade, rimAlpha: 0.50f * fade);
                }
                else
                {
                    if (phaseMs >= 180.0)
                    {
                        PresentFrame();
                        break;
                    }
                    float fade = 1f - EaseOutCubic((float)Math.Clamp(phaseMs / 180.0, 0.0, 1.0));
                    RenderPerimeterFrame(_endCx, _endCy, _endW, _endH, _endR, 1f, 0.22f * fade, 0.36f * fade, -1f);
                    RenderGlassBlob(_diCx, _diCy, _diW, _diH, 1f, 0f, 0f, 0.72f * fade, 0.36f * fade);
                }

                PresentFrame();
                await Task.Delay(16, ct);
            }
        }
        catch (OperationCanceledException) { }
        catch { }
    }

    /// <summary>
    /// Evaluates a smooth cubic Bezier glide from the top Nectar Notch to the iPhone Dynamic Island,
    /// returning position (x, y) and normalized travel tangent (tx, ty).
    /// </summary>
    private (float X, float Y, float Tx, float Ty) EvalBlobArc(float t)
    {
        float p0x = _startCx, p0y = _startCy;
        float p3x = _diCx, p3y = _diCy;
        float dx = p3x - p0x;
        float dy = p3y - p0y;
        float p1x = p0x + dx * 0.42f;
        float p1y = p0y + MathF.Max(18f * _scale, dy * 0.12f);
        float p2x = p0x + dx * 0.88f;
        float p2y = p3y - MathF.Min(26f * _scale, MathF.Abs(dy) * 0.25f);

        float u = 1f - t;
        float uu = u * u;
        float tt = t * t;
        float x = uu * u * p0x + 3f * uu * t * p1x + 3f * u * tt * p2x + tt * t * p3x;
        float y = uu * u * p0y + 3f * uu * t * p1y + 3f * u * tt * p2y + tt * t * p3y;

        float dtx = 3f * uu * (p1x - p0x) + 6f * u * t * (p2x - p1x) + 3f * tt * (p3x - p2x);
        float dty = 3f * uu * (p1y - p0y) + 6f * u * t * (p2y - p1y) + 3f * tt * (p3y - p2y);
        float len = MathF.Sqrt(dtx * dtx + dty * dty);
        if (len < 0.001f) return (x, y, 1f, 0f);
        return (x, y, dtx / len, dty / len);
    }

    /// <summary>
    /// Renders a liquid monochrome glassmorphic blob (smooth-min capsule + trailing droplet)
    /// that transforms seamlessly into the iPhone's Dynamic Island pill.
    /// </summary>
    private void RenderGlassBlob(
        float cx,
        float cy,
        float width,
        float height,
        float tx,
        float ty,
        float tailStrength,
        float blobAlpha,
        float rimAlpha)
    {
        if (blobAlpha <= 0.002f && rimAlpha <= 0.002f) return;

        float hw = width * 0.5f;
        float hh = height * 0.5f;
        float r = hh;
        float tailDist = (16f * _scale + hw * 0.45f) * tailStrength;
        float tailR = hh * 0.72f * tailStrength;
        float tailX = cx - tx * tailDist;
        float tailY = cy - ty * tailDist;
        float smoothK = 14f * _scale * tailStrength;

        float borderW = 1.25f * _scale;
        float glowSpread = 7f * _scale;

        float padX = hw + tailDist + glowSpread + 4f;
        float padY = hh + tailDist + glowSpread + 4f;
        int minX = Math.Max(0, (int)MathF.Floor(cx - padX));
        int maxX = Math.Min(_winW - 1, (int)MathF.Ceiling(cx + padX));
        int minY = Math.Max(0, (int)MathF.Floor(cy - padY));
        int maxY = Math.Min(_winH - 1, (int)MathF.Ceiling(cy + padY));

        float bx = MathF.Max(0f, hw - r);

        for (int y = minY; y <= maxY; y++)
        {
            float py = y - cy;
            float ay = MathF.Abs(py);
            int rowOffset = y * _winW * 4;

            for (int x = minX; x <= maxX; x++)
            {
                float px = x - cx;
                float ax = MathF.Abs(px) - bx;
                float ox = MathF.Max(ax, 0f);
                float dPill = MathF.Sqrt(ox * ox + ay * ay) + MathF.Min(MathF.Max(ax, ay - r), 0f) - r;

                float sdf = dPill;
                if (tailStrength > 0.02f && tailR > 1f)
                {
                    float dtx = x - tailX;
                    float dty = y - tailY;
                    float dTail = MathF.Sqrt(dtx * dtx + dty * dty) - tailR;
                    sdf = SmoothMin(dPill, dTail, smoothK);
                }

                if (sdf > glowSpread) continue;

                float a = 0f;
                float cr = 0f, cg = 0f, cb = 0f;

                if (sdf < 0.5f)
                {
                    float cov = Math.Clamp(0.5f - sdf, 0f, 1f);
                    // Frosted obsidian glass core with subtle upper specular sheen
                    float sheen = Math.Clamp(1f - (py + hh) / MathF.Max(1f, height * 0.7f), 0f, 1f);
                    float glassBoost = 16f * sheen * sheen * (0.35f + 0.65f * tailStrength);
                    float fa = blobAlpha * cov;
                    cr = (11f + glassBoost) * fa;
                    cg = (13f + glassBoost) * fa;
                    cb = (18f + glassBoost * 1.1f) * fa;
                    a = fa;
                }
                else
                {
                    float st = 1f - sdf / glowSpread;
                    a = st * st * 0.22f * blobAlpha;
                }

                float rimDist = MathF.Abs(sdf + borderW * 0.5f);
                if (rimDist < borderW)
                {
                    float rimCov = 1f - rimDist / borderW;
                    float topLit = Math.Clamp(0.45f + 0.55f * (1f - (py + hh) / MathF.Max(1f, height)), 0f, 1f);
                    float ra = Math.Clamp(rimAlpha * topLit * rimCov, 0f, 0.94f);
                    float invRa = 1f - ra;
                    cr = 240f * ra + cr * invRa;
                    cg = 243f * ra + cg * invRa;
                    cb = 248f * ra + cb * invRa;
                    a = ra + a * invRa;
                }

                if (a <= 0.002f) continue;

                int idx = rowOffset + x * 4;
                BlendPixelOver(idx, cr, cg, cb, a);
            }
        }
    }

    /// <summary>
    /// Renders the progressive dual-arc platinum perimeter trace + translucent obsidian glass veil
    /// radiating symmetrically from top-center around the iPhone frame.
    /// </summary>
    private void RenderPerimeterFrame(
        float cx,
        float cy,
        float width,
        float height,
        float cornerRadius,
        float traceProgress,
        float fillAlpha,
        float rimAlpha,
        float shimmerPhase)
    {
        float hw = width * 0.5f;
        float hh = height * 0.5f;
        float r = Math.Clamp(cornerRadius, 6f, Math.Min(hw, hh));

        float borderWidth = 1.25f * _scale;
        float shadowSpread = 6.0f * _scale;

        int minX = Math.Max(0, (int)MathF.Floor(cx - hw - shadowSpread - 2f));
        int maxX = Math.Min(_winW - 1, (int)MathF.Ceiling(cx + hw + shadowSpread + 2f));
        int minY = Math.Max(0, (int)MathF.Floor(cy - hh - shadowSpread - 2f));
        int maxY = Math.Min(_winH - 1, (int)MathF.Ceiling(cy + hh + shadowSpread + 2f));

        float bx = hw - r;
        float by = hh - r;
        float l1 = bx;
        float l2 = 0.5f * MathF.PI * r;
        float l3 = 2f * by;
        float l4 = l2;
        float lTotal = MathF.Max(1f, l1 + l2 + l3 + l4 + l1);

        float shimmerX = shimmerPhase >= 0f ? (cx - hw) + width * shimmerPhase : -9999f;
        float shimmerHalfW = Math.Max(28f * _scale, hw * 0.45f);

        for (int y = minY; y <= maxY; y++)
        {
            float py = y - cy;
            float ay = MathF.Abs(py) - by;
            float topFactor = Math.Clamp(1f - (y - (cy - hh)) / Math.Max(1f, hh * 1.4f), 0f, 1f);
            int rowOffset = y * _winW * 4;

            for (int x = minX; x <= maxX; x++)
            {
                float px = x - cx;
                float absX = MathF.Abs(px);
                float ax = absX - bx;

                float ox = MathF.Max(ax, 0f);
                float oy = MathF.Max(ay, 0f);
                float outside = MathF.Sqrt(ox * ox + oy * oy);
                float inside = MathF.Min(MathF.Max(ax, ay), 0f);
                float sdf = outside + inside - r;

                if (sdf > shadowSpread) continue;

                float a = 0f;
                float cr = 0f, cg = 0f, cb = 0f;

                if (sdf < 0.5f && fillAlpha > 0.002f)
                {
                    float innerCov = Math.Clamp(0.5f - sdf, 0f, 1f);
                    float fa = fillAlpha * innerCov;
                    cr = 10f * fa;
                    cg = 12f * fa;
                    cb = 16f * fa;
                    a = fa;
                }
                else if (sdf >= 0.5f && fillAlpha > 0.002f)
                {
                    float st = 1f - sdf / shadowSpread;
                    a = st * st * 0.18f * Math.Clamp(fillAlpha / 0.26f, 0f, 1f);
                }

                float rimDist = MathF.Abs(sdf + borderWidth * 0.5f);
                if (rimDist < borderWidth)
                {
                    // Symmetric perimeter arc coordinate u in [0=top-center .. 1=bottom-center]
                    float s;
                    if (py < -by)
                    {
                        s = absX <= bx
                            ? absX
                            : l1 + MathF.Atan2(absX - bx, -(py + by)) * r;
                    }
                    else if (py <= by)
                    {
                        s = l1 + l2 + (py + by);
                    }
                    else
                    {
                        s = absX > bx
                            ? l1 + l2 + l3 + MathF.Atan2(py - by, absX - bx) * r
                            : l1 + l2 + l3 + l4 + (bx - absX);
                    }
                    float u = s / lTotal;

                    if (u <= traceProgress + 0.025f)
                    {
                        float rimCov = 1f - rimDist / borderWidth;
                        float traceMask = traceProgress >= 0.999f
                            ? 1f
                            : Math.Clamp((traceProgress + 0.025f - u) / 0.025f, 0f, 1f);
                        float tipDist = MathF.Abs(u - traceProgress);
                        float tipGlow = traceProgress < 0.98f ? MathF.Exp(-(tipDist * tipDist) / 0.0025f) * 0.55f : 0f;
                        float topLit = 0.55f + 0.45f * topFactor;

                        float glint = 0f;
                        if (shimmerPhase >= 0f && py < -hh * 0.65f)
                        {
                            float dx = MathF.Abs(x - shimmerX);
                            if (dx < shimmerHalfW)
                            {
                                float gt = 1f - dx / shimmerHalfW;
                                glint = gt * gt * 0.42f;
                            }
                        }

                        float ra = Math.Clamp((rimAlpha * topLit + glint + tipGlow) * rimCov * traceMask, 0f, 0.96f);
                        float invRa = 1f - ra;
                        cr = 238f * ra + cr * invRa;
                        cg = 241f * ra + cg * invRa;
                        cb = 246f * ra + cb * invRa;
                        a = ra + a * invRa;
                    }
                }

                if (a <= 0.002f) continue;

                int idx = rowOffset + x * 4;
                BlendPixelOver(idx, cr, cg, cb, a);
            }
        }
    }

    private void BlendPixelOver(int idx, float srcR, float srcG, float srcB, float srcA)
    {
        float dstB = _pixels[idx + 0];
        float dstG = _pixels[idx + 1];
        float dstR = _pixels[idx + 2];
        float dstA = _pixels[idx + 3] / 255f;

        float invA = 1f - srcA;
        float outA = Math.Clamp(srcA + dstA * invA, 0f, 1f);
        byte ba = (byte)Math.Clamp((int)MathF.Round(outA * 255f), 0, 255);
        _pixels[idx + 0] = (byte)Math.Clamp((int)MathF.Round(srcB + dstB * invA), 0, ba);
        _pixels[idx + 1] = (byte)Math.Clamp((int)MathF.Round(srcG + dstG * invA), 0, ba);
        _pixels[idx + 2] = (byte)Math.Clamp((int)MathF.Round(srcR + dstR * invA), 0, ba);
        _pixels[idx + 3] = ba;
    }

    private void PresentFrame()
    {
        lock (_nativeSync)
        {
            if (Volatile.Read(ref _disposed) != 0 || _hwnd == IntPtr.Zero || _dibBits == IntPtr.Zero || _memDc == IntPtr.Zero) return;

            Marshal.Copy(_pixels, 0, _dibBits, _pixels.Length);

            var dstPos = new POINT { X = _winX, Y = _winY };
            var size = new SIZE { CX = _winW, CY = _winH };
            var srcPos = new POINT { X = 0, Y = 0 };
            var blend = new BLENDFUNCTION
            {
                BlendOp = AC_SRC_OVER,
                BlendFlags = 0,
                SourceConstantAlpha = 255,
                AlphaFormat = AC_SRC_ALPHA
            };

            UpdateLayeredWindow(_hwnd, _screenDc, ref dstPos, ref size, _memDc, ref srcPos, 0, ref blend, ULW_ALPHA);
        }
    }

    private static float SmoothMin(float a, float b, float k)
    {
        if (k <= 0.001f) return MathF.Min(a, b);
        float h = Math.Clamp(0.5f + 0.5f * (b - a) / k, 0f, 1f);
        return Lerp(b, a, h) - k * h * (1f - h);
    }

    private static float Lerp(float a, float b, float t) => a + (b - a) * t;
    private static float EaseOutCubic(float t) => 1f - MathF.Pow(1f - Math.Clamp(t, 0f, 1f), 3f);
    private static float EaseOutQuart(float t) => 1f - MathF.Pow(1f - Math.Clamp(t, 0f, 1f), 4f);
    private static float EaseInOutQuint(float t)
    {
        t = Math.Clamp(t, 0f, 1f);
        return t < 0.5f ? 16f * t * t * t * t * t : 1f - MathF.Pow(-2f * t + 2f, 5f) * 0.5f;
    }

    private static void EnsureWindowClassRegistered()
    {
        lock (ClassLock)
        {
            if (_classRegistered) return;
            var wc = new WNDCLASSEXW
            {
                cbSize = (uint)Marshal.SizeOf<WNDCLASSEXW>(),
                lpfnWndProc = Marshal.GetFunctionPointerForDelegate(PinnedWndProc),
                hInstance = GetModuleHandleW(null),
                lpszClassName = WindowClassName
            };
            RegisterClassExW(ref wc);
            _classRegistered = true;
        }
    }

    private static IntPtr OverlayWndProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        if (msg == WM_CLOSE)
        {
            DestroyWindow(hwnd);
            return IntPtr.Zero;
        }
        return DefWindowProcW(hwnd, msg, wParam, lParam);
    }

    private void CleanupNativeResources()
    {
        lock (_nativeSync)
        {
            if (_oldBitmap != IntPtr.Zero && _memDc != IntPtr.Zero)
            {
                SelectObject(_memDc, _oldBitmap);
                _oldBitmap = IntPtr.Zero;
            }
            if (_hBitmap != IntPtr.Zero)
            {
                DeleteObject(_hBitmap);
                _hBitmap = IntPtr.Zero;
                _dibBits = IntPtr.Zero;
            }
            if (_memDc != IntPtr.Zero)
            {
                DeleteDC(_memDc);
                _memDc = IntPtr.Zero;
            }
            if (_screenDc != IntPtr.Zero)
            {
                ReleaseDC(IntPtr.Zero, _screenDc);
                _screenDc = IntPtr.Zero;
            }
            if (_hwnd != IntPtr.Zero)
            {
                IntPtr hwnd = _hwnd;
                _hwnd = IntPtr.Zero;
                if (Environment.CurrentManagedThreadId == _ownerThreadId)
                {
                    DestroyWindow(hwnd);
                }
                else
                {
                    ShowWindow(hwnd, SW_HIDE);
                    PostMessageW(hwnd, WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
                }
            }
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        try { _cts.Cancel(); } catch { }
        try { _renderLoopTask?.Wait(250); } catch { }
        CleanupNativeResources();
        _cts.Dispose();
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WNDCLASSEXW
    {
        public uint cbSize;
        public uint style;
        public IntPtr lpfnWndProc;
        public int cbClsExtra;
        public int cbWndExtra;
        public IntPtr hInstance;
        public IntPtr hIcon;
        public IntPtr hCursor;
        public IntPtr hbrBackground;
        public string? lpszMenuName;
        public string lpszClassName;
        public IntPtr hIconSm;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X; public int Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct SIZE { public int CX; public int CY; }

    [StructLayout(LayoutKind.Sequential)]
    private struct BLENDFUNCTION
    {
        public byte BlendOp;
        public byte BlendFlags;
        public byte SourceConstantAlpha;
        public byte AlphaFormat;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFOHEADER
    {
        public uint biSize;
        public int biWidth;
        public int biHeight;
        public ushort biPlanes;
        public ushort biBitCount;
        public uint biCompression;
        public uint biSizeImage;
        public int biXPelsPerMeter;
        public int biYPelsPerMeter;
        public uint biClrUsed;
        public uint biClrImportant;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFO
    {
        public BITMAPINFOHEADER bmiHeader;
        public uint bmiColors;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern ushort RegisterClassExW(ref WNDCLASSEXW lpwcx);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateWindowExW(
        uint dwExStyle, string lpClassName, string lpWindowName, uint dwStyle,
        int x, int y, int nWidth, int nHeight,
        IntPtr hWndParent, IntPtr hMenu, IntPtr hInstance, IntPtr lpParam);

    [DllImport("user32.dll")]
    private static extern IntPtr DefWindowProcW(IntPtr hWnd, uint uMsg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyWindow(IntPtr hWnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostMessageW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern IntPtr GetDC(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UpdateLayeredWindow(
        IntPtr hwnd, IntPtr hdcDst, ref POINT pptDst, ref SIZE psize,
        IntPtr hdcSrc, ref POINT pptSrc, uint crKey, ref BLENDFUNCTION pblend, uint dwFlags);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateCompatibleDC(IntPtr hdc);

    [DllImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteDC(IntPtr hdc);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateDIBSection(
        IntPtr hdc, ref BITMAPINFO pbmi, uint iUsage, out IntPtr ppvBits, IntPtr hSection, uint dwOffset);

    [DllImport("gdi32.dll")]
    private static extern IntPtr SelectObject(IntPtr hdc, IntPtr hgdiobj);

    [DllImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteObject(IntPtr hObject);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandleW(string? lpModuleName);
}
