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
    private readonly float _startR;
    private readonly float _endCx;
    private readonly float _endCy;
    private readonly float _endW;
    private readonly float _endH;
    private readonly float _endR;
    private readonly float _scale;

    private readonly byte[] _pixels;
    private IntPtr _hwnd;
    private IntPtr _screenDc;
    private IntPtr _memDc;
    private IntPtr _hBitmap;
    private IntPtr _oldBitmap;
    private IntPtr _dibBits;

    private readonly CancellationTokenSource _cts = new();
    private volatile int _phase; // 0 = obsidian reveal & breathe, 1 = smooth handoff crossfade, 2 = abort fade
    private long _phaseStartTick;
    private Task? _renderLoopTask;
    private bool _disposed;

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
        _startR = _startH * 0.5f;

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
        _pixels = new byte[_winW * _winH * 4];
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
        _phase = 1; // Calm obsidian crossfade into live window
        if (_renderLoopTask is not null)
        {
            try { await _renderLoopTask.WaitAsync(TimeSpan.FromMilliseconds(360)); } catch { }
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
                    // Fluid 480ms Dynamic-Island morph out of the top Nectar Notch into the phone frame
                    float rawT = (float)Math.Clamp(elapsedMs / 480.0, 0.0, 1.0);
                    float posT = EaseOutQuint(rawT);
                    float wT = EaseOutQuint(Math.Clamp(rawT / 0.88f, 0f, 1f));
                    float hT = EaseOutQuart(Math.Clamp((rawT - 0.06f) / 0.94f, 0f, 1f));

                    float cx = Lerp(_startCx, _endCx, posT);
                    float cy = Lerp(_startCy, _endCy, posT);
                    float w = Lerp(_startW, _endW, wT);
                    float h = Lerp(_startH, _endH, hT);
                    float r = Lerp(_startR, _endR, hT);

                    // Start dense obsidian like the notch pill (0.86) and relax into frosted glass (0.30)
                    float fillAlpha = Lerp(0.86f, 0.30f, EaseOutCubic(rawT));
                    float breathe = elapsedMs <= 480.0
                        ? 0.32f + 0.68f * posT
                        : 0.78f + 0.22f * MathF.Sin((float)((elapsedMs - 480.0) * 0.0032));
                    float shimmerPhase = elapsedMs <= 480.0 ? -1f : (float)(((elapsedMs - 480.0) % 2200.0) / 2200.0);

                    RenderObsidianFrame(cx, cy, w, h, r, fillAlpha, rimAlpha: 0.46f * breathe, shimmerPhase);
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
                    RenderObsidianFrame(_endCx, _endCy, _endW * settle, _endH * settle, _endR * settle, fillAlpha: 0.26f * fade, rimAlpha: 0.52f * fade, shimmerPhase: -1f);
                }
                else
                {
                    if (phaseMs >= 180.0)
                    {
                        PresentFrame();
                        break;
                    }
                    float t = EaseOutCubic((float)Math.Clamp(phaseMs / 180.0, 0.0, 1.0));
                    float fade = 1f - t;
                    float cx = Lerp(_endCx, _startCx, t * 0.35f);
                    float cy = Lerp(_endCy, _startCy, t * 0.35f);
                    RenderObsidianFrame(cx, cy, _endW * (1f - 0.08f * t), _endH * (1f - 0.08f * t), _endR, fillAlpha: 0.26f * fade, rimAlpha: 0.38f * fade, shimmerPhase: -1f);
                }

                PresentFrame();
                await Task.Delay(16, ct);
            }
        }
        catch (OperationCanceledException) { }
        catch { }
    }

    /// <summary>
    /// Renders an anti-aliased monochrome obsidian rounded-rectangle veil with a whisper-thin
    /// top-lit platinum specular border using signed distance field (SDF) evaluation.
    /// </summary>
    private void RenderObsidianFrame(float cx, float cy, float width, float height, float cornerRadius, float fillAlpha, float rimAlpha, float shimmerPhase)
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
                float ax = MathF.Abs(px) - bx;

                float ox = MathF.Max(ax, 0f);
                float oy = MathF.Max(ay, 0f);
                float outside = MathF.Sqrt(ox * ox + oy * oy);
                float inside = MathF.Min(MathF.Max(ax, ay), 0f);
                float sdf = outside + inside - r;

                if (sdf > shadowSpread) continue;

                float a = 0f;
                float cr = 0f, cg = 0f, cb = 0f;

                if (sdf < 0.5f)
                {
                    // Soft translucent obsidian glass fill inside the rounded phone frame
                    float innerCov = Math.Clamp(0.5f - sdf, 0f, 1f);
                    float fa = fillAlpha * innerCov;
                    cr = 10f * fa;
                    cg = 12f * fa;
                    cb = 16f * fa;
                    a = fa;
                }
                else
                {
                    // Subtle soft drop shadow outside frame
                    float st = 1f - sdf / shadowSpread;
                    float sa = st * st * 0.18f * (fillAlpha / 0.26f);
                    a = sa;
                }

                // Whisper-thin 1.25px platinum-white specular hairline on perimeter
                float rimDist = MathF.Abs(sdf + borderWidth * 0.5f);
                if (rimDist < borderWidth)
                {
                    float rimCov = 1f - rimDist / borderWidth;
                    float topLit = 0.55f + 0.45f * topFactor;

                    // Subtle travelling monochrome specular glint across the top rim only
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

                    float ra = Math.Clamp((rimAlpha * topLit + glint) * rimCov, 0f, 0.92f);
                    // Premultiplied platinum-silver (238, 241, 246) blended over fill
                    float invRa = 1f - ra;
                    cr = 238f * ra + cr * invRa;
                    cg = 241f * ra + cg * invRa;
                    cb = 246f * ra + cb * invRa;
                    a = ra + a * invRa;
                }

                if (a <= 0.002f) continue;

                int idx = rowOffset + x * 4;
                byte ba = (byte)Math.Clamp((int)MathF.Round(a * 255f), 0, 255);
                _pixels[idx + 0] = (byte)Math.Clamp((int)MathF.Round(cb), 0, ba);
                _pixels[idx + 1] = (byte)Math.Clamp((int)MathF.Round(cg), 0, ba);
                _pixels[idx + 2] = (byte)Math.Clamp((int)MathF.Round(cr), 0, ba);
                _pixels[idx + 3] = ba;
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

    private static float Lerp(float a, float b, float t) => a + (b - a) * t;
    private static float EaseOutCubic(float t) => 1f - MathF.Pow(1f - Math.Clamp(t, 0f, 1f), 3f);
    private static float EaseOutQuart(float t) => 1f - MathF.Pow(1f - Math.Clamp(t, 0f, 1f), 4f);
    private static float EaseOutQuint(float t) => 1f - MathF.Pow(1f - Math.Clamp(t, 0f, 1f), 5f);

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
