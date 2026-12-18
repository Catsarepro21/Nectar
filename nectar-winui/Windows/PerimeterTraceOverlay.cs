using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Nectar.WinUI.Windows;

/// <summary>
/// Bounded, click-through (WS_EX_TRANSPARENT | WS_EX_NOACTIVATE) Win32 layered overlay
/// that draws a hairline beam descending from the Notch anchor, splitting symmetrically
/// around the target iPhone rounded-rectangle perimeter, pulsing while mirroring starts,
/// and flashing/fading seamlessly into the frameless iPhone Link window.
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
    private const int MarginPx = 24;

    private delegate IntPtr WndProcDelegate(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);
    private static readonly WndProcDelegate PinnedWndProc = OverlayWndProc;
    private static bool _classRegistered;
    private static readonly object ClassLock = new();

    private readonly int _winX;
    private readonly int _winY;
    private readonly int _winW;
    private readonly int _winH;
    private readonly float _cornerRadiusPx;
    private readonly float _scale;

    private readonly List<Pt> _stemPoints;
    private readonly float[] _stemCumLen;
    private readonly float _stemTotalLen;

    private readonly List<Pt> _leftPoints;
    private readonly float[] _leftCumLen;
    private readonly List<Pt> _rightPoints;
    private readonly float[] _rightCumLen;
    private readonly float _halfPerimLen;

    private readonly byte[] _pixels;
    private IntPtr _hwnd;
    private IntPtr _screenDc;
    private IntPtr _memDc;
    private IntPtr _hBitmap;
    private IntPtr _oldBitmap;
    private IntPtr _dibBits;

    private readonly CancellationTokenSource _cts = new();
    private volatile int _phase; // 0 = tracing/pulsing, 1 = flash-handoff, 2 = abort-fade
    private long _phaseStartTick;
    private Task? _renderLoopTask;
    private bool _disposed;

    private readonly struct Pt(float x, float y)
    {
        public readonly float X = x;
        public readonly float Y = y;
    }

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
        _cornerRadiusPx = Math.Min(targetWidth * 0.14f, 32f * _scale);

        int minX = Math.Min(notchAnchorX, targetLeft) - MarginPx;
        int minY = Math.Min(notchAnchorY, targetTop) - MarginPx;
        int maxX = Math.Max(notchAnchorX, targetLeft + targetWidth) + MarginPx;
        int maxY = Math.Max(notchAnchorY, targetTop + targetHeight) + MarginPx;

        _winX = minX;
        _winY = minY;
        _winW = Math.Clamp(maxX - minX, 64, 2400);
        _winH = Math.Clamp(maxY - minY, 64, 1800);
        _pixels = new byte[_winW * _winH * 4];

        float ax = notchAnchorX - _winX;
        float ay = notchAnchorY - _winY;
        float rx = targetLeft - _winX;
        float ry = targetTop - _winY;
        float rw = targetWidth;
        float rh = targetHeight;
        float topCenterX = rx + rw * 0.5f;
        float topCenterY = ry;

        // Smooth cubic Bezier stem from Notch bottom center to top center of phone frame
        _stemPoints = BuildCubicBezier(
            new Pt(ax, ay),
            new Pt(ax, ay + Math.Max(42f * _scale, (topCenterY - ay) * 0.45f)),
            new Pt(topCenterX, topCenterY - Math.Max(36f * _scale, (topCenterY - ay) * 0.35f)),
            new Pt(topCenterX, topCenterY),
            56);
        (_stemCumLen, _stemTotalLen) = ComputeCumulativeLengths(_stemPoints);

        // Symmetric left and right rounded-rectangle perimeter halves (top-center -> bottom-center)
        _leftPoints = BuildHalfRoundedRect(rx, ry, rw, rh, _cornerRadiusPx, goRight: false);
        _rightPoints = BuildHalfRoundedRect(rx, ry, rw, rh, _cornerRadiusPx, goRight: true);
        (_leftCumLen, float leftLen) = ComputeCumulativeLengths(_leftPoints);
        (_rightCumLen, float rightLen) = ComputeCumulativeLengths(_rightPoints);
        _halfPerimLen = Math.Max(1f, (leftLen + rightLen) * 0.5f);
    }

    public bool Start()
    {
        if (_disposed) return false;
        if (!CreateOverlayWindow()) return false;

        _renderLoopTask = Task.Run(() => RunRenderLoopAsync(_cts.Token));
        return true;
    }

    public async Task CompleteHandoffAsync()
    {
        if (_disposed || _hwnd == IntPtr.Zero) return;
        _phaseStartTick = Stopwatch.GetTimestamp();
        _phase = 1; // Flash + fade into frameless iPhone Link window
        if (_renderLoopTask is not null)
        {
            try { await _renderLoopTask.WaitAsync(TimeSpan.FromMilliseconds(450)); } catch { }
        }
        Dispose();
    }

    public async Task AbortFadeOutAsync()
    {
        if (_disposed || _hwnd == IntPtr.Zero) return;
        _phaseStartTick = Stopwatch.GetTimestamp();
        _phase = 2; // Clean fade-out on timeout/failure
        if (_renderLoopTask is not null)
        {
            try { await _renderLoopTask.WaitAsync(TimeSpan.FromMilliseconds(320)); } catch { }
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
                    biHeight = -_winH, // top-down DIB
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
                    RenderTraceAndPulse(elapsedMs);
                }
                else if (mode == 1)
                {
                    if (phaseMs >= 240.0)
                    {
                        PresentFrame();
                        break;
                    }
                    RenderHandoffFlash(phaseMs);
                }
                else
                {
                    if (phaseMs >= 160.0)
                    {
                        PresentFrame();
                        break;
                    }
                    float fade = (float)Math.Clamp(1.0 - phaseMs / 160.0, 0.0, 1.0);
                    RenderPerimeterSolid(0.55f * fade, 96, 165, 250, 1.8f * _scale);
                }

                PresentFrame();
                await Task.Delay(14, ct);
            }
        }
        catch (OperationCanceledException) { }
        catch { }
    }

    private void RenderTraceAndPulse(double elapsedMs)
    {
        float coreRadius = 1.15f * _scale;
        float glowRadius = 3.6f * _scale;

        // 0..140ms: Stem drops from Notch anchor to phone top-center
        float stemProgress = (float)Math.Clamp(elapsedMs / 140.0, 0.0, 1.0);
        float stemEased = EaseOutCubic(stemProgress);

        // Stem gently fades out once perimeter completes (420..820ms)
        float stemFade = elapsedMs <= 420.0
            ? 1.0f
            : (float)Math.Clamp(1.0 - (elapsedMs - 420.0) / 400.0, 0.0, 1.0);

        if (stemFade > 0.01f && stemEased > 0.01f)
        {
            DrawPolylineRange(_stemPoints, _stemCumLen, 0f, _stemTotalLen * stemEased,
                0.78f * stemFade, 147, 197, 253, coreRadius, glowRadius);
        }

        // 130..410ms: Hairline splits symmetrically around left & right rounded-rectangle halves
        if (elapsedMs > 130.0)
        {
            float splitT = (float)Math.Clamp((elapsedMs - 130.0) / 280.0, 0.0, 1.0);
            float splitEased = EaseOutCubic(splitT);
            float drawLen = _halfPerimLen * splitEased;

            float pulseAlpha = splitT < 1.0f
                ? 0.82f
                : 0.48f + 0.18f * (float)Math.Sin((elapsedMs - 410.0) * 0.0055);

            DrawPolylineRange(_leftPoints, _leftCumLen, 0f, drawLen,
                pulseAlpha, 96, 165, 250, coreRadius, glowRadius);
            DrawPolylineRange(_rightPoints, _rightCumLen, 0f, drawLen,
                pulseAlpha, 96, 165, 250, coreRadius, glowRadius);

            // Leading symmetric sparks while tracing, then subtle orbiting loading pulse once traced
            if (splitT < 1.0f)
            {
                float headStart = Math.Max(0f, drawLen - 52f * _scale);
                DrawPolylineRange(_leftPoints, _leftCumLen, headStart, drawLen,
                    0.95f, 224, 242, 254, coreRadius * 1.15f, glowRadius * 1.25f);
                DrawPolylineRange(_rightPoints, _rightCumLen, headStart, drawLen,
                    0.95f, 224, 242, 254, coreRadius * 1.15f, glowRadius * 1.25f);
            }
            else
            {
                float cycle = (float)(((elapsedMs - 410.0) % 1350.0) / 1350.0);
                float cometLen = _halfPerimLen * 0.24f;
                float cometEnd = cycle * (_halfPerimLen + cometLen);
                float cometStart = Math.Max(0f, cometEnd - cometLen);
                float clampedEnd = Math.Min(_halfPerimLen, cometEnd);
                if (clampedEnd > cometStart)
                {
                    DrawPolylineRange(_leftPoints, _leftCumLen, cometStart, clampedEnd,
                        0.92f, 224, 242, 254, coreRadius * 1.1f, glowRadius * 1.35f);
                    DrawPolylineRange(_rightPoints, _rightCumLen, cometStart, clampedEnd,
                        0.92f, 224, 242, 254, coreRadius * 1.1f, glowRadius * 1.35f);
                }
            }
        }
    }

    private void RenderHandoffFlash(double phaseMs)
    {
        float coreRadius = 1.45f * _scale;
        float glowRadius = 5.2f * _scale;

        if (phaseMs < 75.0)
        {
            float t = (float)(phaseMs / 75.0);
            float alpha = 0.72f + 0.28f * t;
            RenderPerimeterSolid(alpha, 232, 244, 255, coreRadius, glowRadius);
        }
        else
        {
            float t = (float)Math.Clamp((phaseMs - 75.0) / 165.0, 0.0, 1.0);
            float alpha = (1.0f - t) * (1.0f - t);
            RenderPerimeterSolid(alpha, 191, 219, 254, coreRadius, glowRadius * (1.0f + 0.35f * t));
        }
    }

    private void RenderPerimeterSolid(float alpha, byte r, byte g, byte b, float coreRadius, float glowRadius = 0f)
    {
        float gRad = glowRadius > 0f ? glowRadius : coreRadius * 2.8f;
        DrawPolylineRange(_leftPoints, _leftCumLen, 0f, _halfPerimLen, alpha, r, g, b, coreRadius, gRad);
        DrawPolylineRange(_rightPoints, _rightCumLen, 0f, _halfPerimLen, alpha, r, g, b, coreRadius, gRad);
    }

    private void DrawPolylineRange(
        List<Pt> pts,
        float[] cumLen,
        float startLen,
        float endLen,
        float alpha,
        byte r,
        byte g,
        byte b,
        float coreRadius,
        float glowRadius)
    {
        if (alpha <= 0.005f || endLen <= startLen || pts.Count < 2) return;

        for (int i = 0; i < pts.Count - 1; i++)
        {
            float s0 = cumLen[i];
            float s1 = cumLen[i + 1];
            if (s1 <= startLen || s0 >= endLen) continue;

            float segLen = Math.Max(0.0001f, s1 - s0);
            float t0 = Math.Clamp((startLen - s0) / segLen, 0f, 1f);
            float t1 = Math.Clamp((endLen - s0) / segLen, 0f, 1f);

            float x0 = pts[i].X + (pts[i + 1].X - pts[i].X) * t0;
            float y0 = pts[i].Y + (pts[i + 1].Y - pts[i].Y) * t0;
            float x1 = pts[i].X + (pts[i + 1].X - pts[i].X) * t1;
            float y1 = pts[i].Y + (pts[i + 1].Y - pts[i].Y) * t1;

            StampSegment(x0, y0, x1, y1, alpha, r, g, b, coreRadius, glowRadius);
        }
    }

    private void StampSegment(
        float x0, float y0, float x1, float y1,
        float alpha, byte r, byte g, byte b,
        float coreRadius, float glowRadius)
    {
        int pad = (int)Math.Ceiling(glowRadius) + 1;
        int minX = Math.Max(0, (int)Math.Floor(Math.Min(x0, x1)) - pad);
        int maxX = Math.Min(_winW - 1, (int)Math.Ceiling(Math.Max(x0, x1)) + pad);
        int minY = Math.Max(0, (int)Math.Floor(Math.Min(y0, y1)) - pad);
        int maxY = Math.Min(_winH - 1, (int)Math.Ceiling(Math.Max(y0, y1)) + pad);

        float dx = x1 - x0;
        float dy = y1 - y0;
        float lenSq = dx * dx + dy * dy;

        for (int y = minY; y <= maxY; y++)
        {
            int rowOffset = y * _winW * 4;
            for (int x = minX; x <= maxX; x++)
            {
                float proj = lenSq > 0.0001f
                    ? Math.Clamp(((x - x0) * dx + (y - y0) * dy) / lenSq, 0f, 1f)
                    : 0f;
                float cx = x0 + proj * dx;
                float cy = y0 + proj * dy;
                float dist = MathF.Sqrt((x - cx) * (x - cx) + (y - cy) * (y - cy));
                if (dist >= glowRadius) continue;

                float intensity;
                if (dist <= coreRadius)
                {
                    intensity = 1.0f;
                }
                else
                {
                    float gT = 1.0f - (dist - coreRadius) / Math.Max(0.1f, glowRadius - coreRadius);
                    intensity = gT * gT * 0.42f;
                }

                float a = Math.Clamp(alpha * intensity, 0f, 1f);
                int idx = rowOffset + x * 4;

                // Additive premultiplied BGRA blend (clamped cleanly to 255)
                int addA = (int)MathF.Round(a * 255f);
                int addB = (int)MathF.Round(b * a);
                int addG = (int)MathF.Round(g * a);
                int addR = (int)MathF.Round(r * a);

                int newA = Math.Min(255, _pixels[idx + 3] + addA);
                int newB = Math.Min(newA, _pixels[idx + 0] + addB);
                int newG = Math.Min(newA, _pixels[idx + 1] + addG);
                int newR = Math.Min(newA, _pixels[idx + 2] + addR);

                _pixels[idx + 0] = (byte)newB;
                _pixels[idx + 1] = (byte)newG;
                _pixels[idx + 2] = (byte)newR;
                _pixels[idx + 3] = (byte)newA;
            }
        }
    }

    private void PresentFrame()
    {
        if (_hwnd == IntPtr.Zero || _dibBits == IntPtr.Zero || _memDc == IntPtr.Zero) return;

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

    private static List<Pt> BuildCubicBezier(Pt p0, Pt p1, Pt p2, Pt p3, int steps)
    {
        var list = new List<Pt>(steps + 1);
        for (int i = 0; i <= steps; i++)
        {
            float t = (float)i / steps;
            float u = 1f - t;
            float x = u * u * u * p0.X + 3f * u * u * t * p1.X + 3f * u * t * t * p2.X + t * t * t * p3.X;
            float y = u * u * u * p0.Y + 3f * u * u * t * p1.Y + 3f * u * t * t * p2.Y + t * t * t * p3.Y;
            list.Add(new Pt(x, y));
        }
        return list;
    }

    private static List<Pt> BuildHalfRoundedRect(float x, float y, float w, float h, float r, bool goRight)
    {
        r = Math.Clamp(r, 4f, Math.Min(w, h) * 0.45f);
        var pts = new List<Pt>(120);
        float midX = x + w * 0.5f;
        const int lineSteps = 14;
        const int arcSteps = 18;
        const int vertSteps = 32;

        if (goRight)
        {
            // Top-center -> top-right tangent
            AddLine(pts, midX, y, x + w - r, y, lineSteps, includeStart: true);
            // Top-right corner arc (-90 deg -> 0 deg)
            AddArc(pts, x + w - r, y + r, r, -MathF.PI * 0.5f, 0f, arcSteps);
            // Right vertical edge
            AddLine(pts, x + w, y + r, x + w, y + h - r, vertSteps, includeStart: false);
            // Bottom-right corner arc (0 deg -> +90 deg)
            AddArc(pts, x + w - r, y + h - r, r, 0f, MathF.PI * 0.5f, arcSteps);
            // Bottom-right tangent -> bottom-center
            AddLine(pts, x + w - r, y + h, midX, y + h, lineSteps, includeStart: false);
        }
        else
        {
            // Top-center -> top-left tangent
            AddLine(pts, midX, y, x + r, y, lineSteps, includeStart: true);
            // Top-left corner arc (-90 deg -> -180 deg)
            AddArc(pts, x + r, y + r, r, -MathF.PI * 0.5f, -MathF.PI, arcSteps);
            // Left vertical edge
            AddLine(pts, x, y + r, x, y + h - r, vertSteps, includeStart: false);
            // Bottom-left corner arc (180 deg -> +90 deg)
            AddArc(pts, x + r, y + h - r, r, MathF.PI, MathF.PI * 0.5f, arcSteps);
            // Bottom-left tangent -> bottom-center
            AddLine(pts, x + r, y + h, midX, y + h, lineSteps, includeStart: false);
        }

        return pts;
    }

    private static void AddLine(List<Pt> pts, float x0, float y0, float x1, float y1, int steps, bool includeStart)
    {
        int start = includeStart ? 0 : 1;
        for (int i = start; i <= steps; i++)
        {
            float t = (float)i / steps;
            pts.Add(new Pt(x0 + (x1 - x0) * t, y0 + (y1 - y0) * t));
        }
    }

    private static void AddArc(List<Pt> pts, float cx, float cy, float r, float startRad, float endRad, int steps)
    {
        for (int i = 1; i <= steps; i++)
        {
            float t = (float)i / steps;
            float a = startRad + (endRad - startRad) * t;
            pts.Add(new Pt(cx + MathF.Cos(a) * r, cy + MathF.Sin(a) * r));
        }
    }

    private static (float[] CumLen, float TotalLen) ComputeCumulativeLengths(List<Pt> pts)
    {
        var cum = new float[pts.Count];
        float total = 0f;
        for (int i = 1; i < pts.Count; i++)
        {
            float dx = pts[i].X - pts[i - 1].X;
            float dy = pts[i].Y - pts[i - 1].Y;
            total += MathF.Sqrt(dx * dx + dy * dy);
            cum[i] = total;
        }
        return (cum, total);
    }

    private static float EaseOutCubic(float t) => 1f - MathF.Pow(1f - Math.Clamp(t, 0f, 1f), 3f);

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
        return DefWindowProcW(hwnd, msg, wParam, lParam);
    }

    private void CleanupNativeResources()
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
            DestroyWindow(_hwnd);
            _hwnd = IntPtr.Zero;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _cts.Cancel(); } catch { }
        try { _renderLoopTask?.Wait(200); } catch { }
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
