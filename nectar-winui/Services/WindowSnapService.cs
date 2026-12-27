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
    Maximize = 9,
    Center70 = 10,
    LeftThird = 11,
    CenterThird = 12,
    RightThird = 13,
    LeftTwoThirds = 14,
    RightTwoThirds = 15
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
        int thirdW = (w - (g * 4)) / 3;
        int rightThirdW = w - (g * 4) - (thirdW * 2);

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
            SnapLayout.Center70 => ComputeCentered(workLeft, workTop, w, h, 0.70, 0.80),
            SnapLayout.LeftThird => new SnapRect(workLeft + g, workTop + g, thirdW, fullH),
            SnapLayout.CenterThird => new SnapRect(workLeft + g + thirdW + g, workTop + g, thirdW, fullH),
            SnapLayout.RightThird => new SnapRect(workLeft + g + (thirdW * 2) + (g * 2), workTop + g, rightThirdW, fullH),
            SnapLayout.LeftTwoThirds => new SnapRect(workLeft + g, workTop + g, (thirdW * 2) + g, fullH),
            SnapLayout.RightTwoThirds => new SnapRect(workLeft + g + thirdW + g, workTop + g, thirdW + g + rightThirdW, fullH),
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

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(nint hwnd,out uint pid);

    private static Action BeforeMove(nint handle)
    {
        if(!GetWindowRectNative(handle,out var r))return ()=>{};
        GetWindowThreadProcessId(handle,out uint owner);
        bool zoom=IsZoomedNative(handle), minimized=IsIconicNative(handle);
        return ()=>ChangeHistory.Session.Add("window position",()=>{
            if(!IsWindow(handle)||GetWindowThreadProcessId(handle,out uint pid)==0||pid!=owner)return false;
            if(minimized||zoom)
            {
                ShowWindowNative(handle,zoom?SW_MAXIMIZE:6);
                return true;
            }
            if(IsZoomedNative(handle)||IsIconicNative(handle))ShowWindowNative(handle,SW_RESTORE);
            return SetWindowPosNative(handle,0,r.Left,r.Top,r.Right-r.Left,r.Bottom-r.Top,SWP_NOZORDER|0x10);
        });
    }

    public static bool SnapWindow(IntPtr hwnd, SnapLayout layout, int gapPx = DefaultGapPx)
    {
        if (hwnd == IntPtr.Zero || !IsWindow(hwnd)) return false;
        var remember=BeforeMove(hwnd);

        if (layout == SnapLayout.Maximize)
        {
            bool maxed = ShowWindowNative(hwnd, SW_MAXIMIZE);
            if (maxed) {remember(); SetForegroundWindowNative(hwnd);}
            return maxed;
        }

        IntPtr hMon = MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST);
        var mi = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
        if (hMon == IntPtr.Zero || !GetMonitorInfoW(hMon, ref mi)) return false;

        var target = ComputeTargetRect(layout, mi.rcWork.Left, mi.rcWork.Top, mi.rcWork.Right, mi.rcWork.Bottom, gapPx);

        // Restore first only if maximized/minimized so SetWindowPos takes effect cleanly
        if (IsIconicNative(hwnd) || IsZoomedNative(hwnd))
        {
            ShowWindowNative(hwnd, SW_RESTORE);
        }
        var (inL, inT, inR, inB) = GetInvisibleBorderInsets(hwnd);
        bool ok = SetWindowPosNative(
            hwnd,
            IntPtr.Zero,
            target.X - inL,
            target.Y - inT,
            target.Width + inL + inR,
            target.Height + inT + inB,
            SWP_NOZORDER | SWP_SHOWWINDOW);
        if (ok) {remember(); SetForegroundWindowNative(hwnd);}
        return ok;
    }

    public static bool ApplyVectorSnap(IntPtr hwnd, VectorSnapDirection direction, int cycleIndex = 0, int gapPx = DefaultGapPx)
    {
        var layout = VectorSnapEngine.ResolveSnapLayout(direction, cycleIndex);
        return SnapWindow(hwnd, layout, gapPx);
    }

    public static bool MoveWindowToNextMonitor(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero || !IsWindow(hwnd)) return false;
        var remember=BeforeMove(hwnd);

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

        if (IsIconicNative(hwnd) || IsZoomedNative(hwnd))
        {
            ShowWindowNative(hwnd, SW_RESTORE);
        }

        if (!GetWindowRectNative(hwnd, out var winRect)) return false;

        var target = ComputeNextMonitorRect(
            new SnapRect(winRect.Left, winRect.Top, winRect.Right - winRect.Left, winRect.Bottom - winRect.Top),
            new SnapRect(src.Left, src.Top, src.Right - src.Left, src.Bottom - src.Top),
            new SnapRect(dst.Left, dst.Top, dst.Right - dst.Left, dst.Bottom - dst.Top));

        var (inL, inT, inR, inB) = GetInvisibleBorderInsets(hwnd);
        bool ok = SetWindowPosNative(
            hwnd,
            IntPtr.Zero,
            target.X - inL,
            target.Y - inT,
            target.Width + inL + inR,
            target.Height + inT + inB,
            SWP_NOZORDER | SWP_SHOWWINDOW);
        if (ok) {remember(); SetForegroundWindowNative(hwnd);}
        return ok;
    }

    public static SnapRect ComputeNextMonitorRect(
        SnapRect winRect,
        SnapRect srcWork,
        SnapRect dstWork,
        double srcScale = 1.0,
        double dstScale = 1.0)
    {
        int srcW = Math.Max(1, srcWork.Width);
        int srcH = Math.Max(1, srcWork.Height);
        int dstW = Math.Max(100, dstWork.Width);
        int dstH = Math.Max(100, dstWork.Height);
        double dpiRatio = (srcScale > 0.1 && dstScale > 0.1) ? (dstScale / srcScale) : 1.0;

        double relX = Math.Clamp((winRect.X - srcWork.X) / (double)srcW, 0.0, 0.85);
        double relY = Math.Clamp((winRect.Y - srcWork.Y) / (double)srcH, 0.0, 0.85);

        int maxW = Math.Max(100, dstW - 16);
        int maxH = Math.Max(100, dstH - 16);
        int scaledW = (int)Math.Round(winRect.Width * dpiRatio);
        int scaledH = (int)Math.Round(winRect.Height * dpiRatio);
        int newW = Math.Clamp(scaledW, Math.Min(320, maxW), maxW);
        int newH = Math.Clamp(scaledH, Math.Min(240, maxH), maxH);

        int maxX = Math.Max(dstWork.X, dstWork.X + dstW - newW);
        int maxY = Math.Max(dstWork.Y, dstWork.Y + dstH - newH);
        int newX = Math.Clamp(dstWork.X + (int)Math.Round(relX * dstW), dstWork.X, maxX);
        int newY = Math.Clamp(dstWork.Y + (int)Math.Round(relY * dstH), dstWork.Y, maxY);
        return new SnapRect(newX, newY, newW, newH);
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

    [DllImport("user32.dll", EntryPoint = "IsIconic")]
    private static extern bool IsIconicNative(IntPtr hWnd);

    [DllImport("user32.dll", EntryPoint = "IsZoomed")]
    private static extern bool IsZoomedNative(IntPtr hWnd);

    [DllImport("user32.dll", EntryPoint = "SetWindowPos", SetLastError = true)]
    private static extern bool SetWindowPosNative(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

    [DllImport("user32.dll", EntryPoint = "SetForegroundWindow")]
    private static extern bool SetForegroundWindowNative(IntPtr hWnd);
}
