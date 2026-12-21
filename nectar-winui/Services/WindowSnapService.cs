using System.Runtime.InteropServices;

namespace Nectar.WinUI.Services;

public enum SnapLayout
{
    LeftHalf = 0,
    RightHalf = 1,
    TopHalf = 2,
    BottomHalf = 3,
    TopLeft = 4,
    TopRight = 5,
    BottomLeft = 6,
    BottomRight = 7,
    CenterLarge = 8,
    Maximize = 9
}

public readonly record struct SnapRect(int X, int Y, int Width, int Height);

/// <summary>
/// Demand-driven macOS Rectangle/Magnet-style window snapping & multi-monitor mover.
/// Zero background timers, zero polling, zero handle leaks.
/// </summary>
public static class WindowSnapService
{
    public const int DefaultGapPx = 8;

    public static SnapRect ComputeTargetRect(
        SnapLayout layout,
        int workLeft,
        int workTop,
        int workRight,
        int workBottom,
        int gapPx = DefaultGapPx)
    {
        int w = Math.Max(100, workRight - workLeft);
        int h = Math.Max(100, workBottom - workTop);
        int g = Math.Clamp(gapPx, 0, 32);

        int halfW = (w - (g * 3)) / 2;
        int halfH = (h - (g * 3)) / 2;
        int fullW = w - (g * 2);
        int fullH = h - (g * 2);

        return layout switch
        {
            SnapLayout.LeftHalf => new SnapRect(workLeft + g, workTop + g, halfW, fullH),
            SnapLayout.RightHalf => new SnapRect(workLeft + g + halfW + g, workTop + g, w - (g * 3) - halfW, fullH),
            SnapLayout.TopHalf => new SnapRect(workLeft + g, workTop + g, fullW, halfH),
            SnapLayout.BottomHalf => new SnapRect(workLeft + g, workTop + g + halfH + g, fullW, h - (g * 3) - halfH),
            SnapLayout.TopLeft => new SnapRect(workLeft + g, workTop + g, halfW, halfH),
            SnapLayout.TopRight => new SnapRect(workLeft + g + halfW + g, workTop + g, w - (g * 3) - halfW, halfH),
            SnapLayout.BottomLeft => new SnapRect(workLeft + g, workTop + g + halfH + g, halfW, h - (g * 3) - halfH),
            SnapLayout.BottomRight => new SnapRect(workLeft + g + halfW + g, workTop + g + halfH + g, w - (g * 3) - halfW, h - (g * 3) - halfH),
            SnapLayout.CenterLarge => ComputeCentered(workLeft, workTop, w, h, 0.76, 0.84),
            SnapLayout.Maximize => new SnapRect(workLeft, workTop, w, h),
            _ => new SnapRect(workLeft + g, workTop + g, fullW, fullH)
        };
    }

    private static SnapRect ComputeCentered(int workLeft, int workTop, int workW, int workH, double widthRatio, double heightRatio)
    {
        int cw = Math.Max(480, (int)Math.Round(workW * widthRatio));
        int ch = Math.Max(360, (int)Math.Round(workH * heightRatio));
        int cx = workLeft + (workW - cw) / 2;
        int cy = workTop + (workH - ch) / 2;
        return new SnapRect(cx, cy, cw, ch);
    }

    public static bool SnapWindow(IntPtr hwnd, SnapLayout layout, int gapPx = DefaultGapPx)
    {
        if (hwnd == IntPtr.Zero || !IsWindow(hwnd)) return false;

        if (layout == SnapLayout.Maximize)
        {
            ShowWindowNative(hwnd, SW_MAXIMIZE);
            SetForegroundWindowNative(hwnd);
            return true;
        }

        IntPtr hMon = MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST);
        var mi = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
        if (hMon == IntPtr.Zero || !GetMonitorInfoW(hMon, ref mi)) return false;

        var target = ComputeTargetRect(layout, mi.rcWork.Left, mi.rcWork.Top, mi.rcWork.Right, mi.rcWork.Bottom, gapPx);

        // Restore first if maximized/minimized so SetWindowPos takes effect cleanly
        ShowWindowNative(hwnd, SW_RESTORE);
        var (inL, inT, inR, inB) = GetInvisibleBorderInsets(hwnd);
        bool ok = SetWindowPosNative(
            hwnd,
            IntPtr.Zero,
            target.X - inL,
            target.Y - inT,
            target.Width + inL + inR,
            target.Height + inT + inB,
            SWP_NOZORDER | SWP_SHOWWINDOW);
        SetForegroundWindowNative(hwnd);
        return ok;
    }

    public static bool MoveWindowToNextMonitor(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero || !IsWindow(hwnd)) return false;

        var monitors = new List<(IntPtr Handle, RECT Work)>();
        IntPtr currentMon = MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST);

        MonitorEnumProc callback = (IntPtr hMon, IntPtr hdc, ref RECT lprc, IntPtr data) =>
        {
            var info = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
            if (GetMonitorInfoW(hMon, ref info))
            {
                monitors.Add((hMon, info.rcWork));
            }
            return true;
        };

        EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, callback, IntPtr.Zero);
        GC.KeepAlive(callback);

        if (monitors.Count < 2) return false;

        // Sort spatially left-to-right, then top-to-bottom for predictable multi-monitor cycling
        monitors.Sort((a, b) =>
        {
            int cmp = a.Work.Left.CompareTo(b.Work.Left);
            return cmp != 0 ? cmp : a.Work.Top.CompareTo(b.Work.Top);
        });

        int currentIndex = monitors.FindIndex(m => m.Handle == currentMon);
        if (currentIndex < 0) return false;

        var src = monitors[currentIndex].Work;
        var dst = monitors[(currentIndex + 1) % monitors.Count].Work;

        if (!GetWindowRectNative(hwnd, out var winRect)) return false;

        int srcW = Math.Max(1, src.Right - src.Left);
        int srcH = Math.Max(1, src.Bottom - src.Top);
        int dstW = Math.Max(1, dst.Right - dst.Left);
        int dstH = Math.Max(1, dst.Bottom - dst.Top);

        double relX = Math.Clamp((winRect.Left - src.Left) / (double)srcW, 0.0, 0.85);
        double relY = Math.Clamp((winRect.Top - src.Top) / (double)srcH, 0.0, 0.85);
        int newW = Math.Min(dstW - 16, Math.Max(320, winRect.Right - winRect.Left));
        int newH = Math.Min(dstH - 16, Math.Max(240, winRect.Bottom - winRect.Top));
        int newX = Math.Clamp(dst.Left + (int)Math.Round(relX * dstW), dst.Left, dst.Right - newW);
        int newY = Math.Clamp(dst.Top + (int)Math.Round(relY * dstH), dst.Top, dst.Bottom - newH);

        ShowWindowNative(hwnd, SW_RESTORE);
        bool ok = SetWindowPosNative(hwnd, IntPtr.Zero, newX, newY, newW, newH, SWP_NOZORDER | SWP_SHOWWINDOW);
        SetForegroundWindowNative(hwnd);
        return ok;
    }

    private const uint MONITOR_DEFAULTTONEAREST = 2;
    private const int SW_MAXIMIZE = 3;
    private const int SW_RESTORE = 9;
    private const uint SWP_NOZORDER = 0x0004;
    private const uint SWP_SHOWWINDOW = 0x0040;
    private const int DWMWA_EXTENDED_FRAME_BOUNDS = 9;

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(IntPtr hwnd, int dwAttribute, out RECT pvAttribute, int cbAttribute);

    private static (int Left, int Top, int Right, int Bottom) GetInvisibleBorderInsets(IntPtr hwnd)
    {
        if (GetWindowRectNative(hwnd, out var wr) &&
            DwmGetWindowAttribute(hwnd, DWMWA_EXTENDED_FRAME_BOUNDS, out var ext, Marshal.SizeOf<RECT>()) == 0)
        {
            int left = Math.Max(0, ext.Left - wr.Left);
            int top = Math.Max(0, ext.Top - wr.Top);
            int right = Math.Max(0, wr.Right - ext.Right);
            int bottom = Math.Max(0, wr.Bottom - ext.Bottom);
            if (left <= 24 && top <= 24 && right <= 24 && bottom <= 24)
            {
                return (left, top, right, bottom);
            }
        }
        return (0, 0, 0, 0);
    }

    private delegate bool MonitorEnumProc(IntPtr hMonitor, IntPtr hdcMonitor, ref RECT lprcMonitor, IntPtr dwData);

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MONITORINFO
    {
        public int cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
    }

    [DllImport("user32.dll")]
    private static extern bool IsWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool GetMonitorInfoW(IntPtr hMonitor, ref MONITORINFO lpmi);

    [DllImport("user32.dll")]
    private static extern bool EnumDisplayMonitors(IntPtr hdc, IntPtr lprcClip, MonitorEnumProc lpfnEnum, IntPtr dwData);

    [DllImport("user32.dll", EntryPoint = "GetWindowRect")]
    private static extern bool GetWindowRectNative(IntPtr hWnd, out RECT lpRect);

    [DllImport("user32.dll", EntryPoint = "ShowWindow")]
    private static extern bool ShowWindowNative(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll", EntryPoint = "SetWindowPos")]
    private static extern bool SetWindowPosNative(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

    [DllImport("user32.dll", EntryPoint = "SetForegroundWindow")]
    private static extern bool SetForegroundWindowNative(IntPtr hWnd);
}
