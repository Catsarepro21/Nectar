using System.Diagnostics;
using System.Runtime.InteropServices;
using Nectar.WinUI.Interop;

namespace Nectar.WinUI.Services;

public sealed class IPhoneLinkService : IDisposable
{
    private const int SwRestore = 9;
    private const int SwMinimize = 6;
    private const double TopCropDip = 46.0;
    private const double BottomCropDip = 52.0;
    private const double CornerRadiusDip = 38.0;
    private const double HoverEdgeDip = 22.0;
    private const double RiseDistanceDip = 44.0;
    private const int TreeScopeDescendants = 4;
    private const int UiaInvokePatternId = 10000;

    private string _customPath = string.Empty;
    private bool _autoClickStartMirroring = true;
    private CancellationTokenSource? _chromeMonitorCts;
    private IntPtr _monitoredHwnd = IntPtr.Zero;
    private bool _isCropped;

    public string CustomPath
    {
        get => _customPath;
        set => _customPath = (value ?? string.Empty).Trim();
    }

    public bool AutoClickStartMirroring
    {
        get => _autoClickStartMirroring;
        set => _autoClickStartMirroring = value;
    }

    public string? FindExecutable()
    {
        if (!string.IsNullOrWhiteSpace(_customPath) && File.Exists(_customPath))
        {
            return _customPath;
        }

        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

        string[] candidates =
        [
            Path.Combine(localAppData, "Programs", "iPhone Link", "iPhone Link.exe"),
            Path.Combine(localAppData, "Programs", "iphone-link", "iPhone Link.exe"),
            Path.Combine(localAppData, "iPhone Link", "iPhone Link.exe"),
            Path.Combine(programFiles, "iPhone Link", "iPhone Link.exe"),
            Path.Combine(userProfile, "Desktop", "iPhone Link.exe"),
            Path.Combine(userProfile, "Desktop", "iPhone Link", "iPhone Link.exe"),
            Path.Combine(userProfile, "Downloads", "iPhone Link.exe"),
            Path.Combine(userProfile, "Downloads", "iPhone Link", "iPhone Link.exe"),
        ];

        return candidates.FirstOrDefault(File.Exists);
    }

    public async Task<(bool Ok, string Status)> LaunchOrConnectAsync()
    {
        try
        {
            var running = FindRunningProcess();
            IntPtr hwnd = running is not null ? ResolveWindowHandle(running) : IntPtr.Zero;

            // Toggle dismiss if already visible & foregrounded (or unminimized on screen)
            if (hwnd != IntPtr.Zero &&
                Win32InteropHelper.IsWindowVisible(hwnd) &&
                !Win32InteropHelper.IsIconic(hwnd) &&
                Win32InteropHelper.GetForegroundWindow() == hwnd)
            {
                StopChromeMonitor();
                await AnimateSlideOutAndMinimizeAsync(hwnd);
                return (true, "iPhone Link hidden");
            }

            bool launchedNew = false;
            if (running is null)
            {
                string? exe = FindExecutable();
                if (exe is null)
                {
                    return (false, "iPhone Link.exe not found (set path in Settings)");
                }

                var psi = new ProcessStartInfo(exe)
                {
                    UseShellExecute = true,
                    WorkingDirectory = Path.GetDirectoryName(exe) ?? string.Empty
                };
                Process.Start(psi);
                launchedNew = true;
            }

            // Bounded wait (<= 2.2s) for the main window HWND to become ready
            var deadline = DateTimeOffset.UtcNow.AddMilliseconds(2200);
            while (hwnd == IntPtr.Zero && DateTimeOffset.UtcNow < deadline)
            {
                await Task.Delay(75);
                var p = FindRunningProcess();
                if (p is not null) hwnd = ResolveWindowHandle(p);
            }

            if (hwnd == IntPtr.Zero)
            {
                return (true, launchedNew ? "Launching iPhone Link..." : "iPhone Link starting...");
            }

            await AnimateSpringEntranceAsync(hwnd);
            ApplyBezelLessCrop(hwnd);
            StartChromeHoverMonitor(hwnd);

            if (_autoClickStartMirroring)
            {
                IntPtr capturedHwnd = hwnd;
                _ = Task.Run(() => TryAutoStartMirroringBoundedAsync(capturedHwnd));
            }

            return (true, launchedNew ? "iPhone Link launched" : "iPhone Link ready");
        }
        catch (Exception ex)
        {
            return (false, $"Launch failed: {ex.Message}");
        }
    }

    private static Process? FindRunningProcess()
    {
        foreach (var name in new[] { "iPhone Link", "iphone-link", "iPhoneLink" })
        {
            try
            {
                var procs = Process.GetProcessesByName(name);
                if (procs.Length > 0) return procs[0];
            }
            catch { }
        }
        return null;
    }

    private static IntPtr ResolveWindowHandle(Process proc)
    {
        try
        {
            proc.Refresh();
            if (proc.MainWindowHandle != IntPtr.Zero) return proc.MainWindowHandle;
        }
        catch { }
        return IntPtr.Zero;
    }

    private static async Task AnimateSpringEntranceAsync(IntPtr hwnd)
    {
        try
        {
            if (Win32InteropHelper.IsIconic(hwnd))
            {
                Win32InteropHelper.ShowWindow(hwnd, SwRestore);
            }

            var mon = Win32InteropHelper.GetPrimaryMonitorInfo(hwnd);
            double scale = Win32InteropHelper.GetScaleFactor(hwnd);
            if (!Win32InteropHelper.GetWindowRect(hwnd, out var rect))
            {
                Win32InteropHelper.ShowWindow(hwnd, SwRestore);
                Win32InteropHelper.SetForegroundWindow(hwnd);
                return;
            }

            int w = Math.Max(300, rect.Width);
            int h = Math.Max(520, rect.Height);
            int rightPadPx = (int)Math.Round(20.0 * scale);
            int dockGapPx = (int)Math.Round(84.0 * scale);
            int risePx = (int)Math.Round(RiseDistanceDip * scale);

            int targetX = mon.rcWork.Right - w - rightPadPx;
            int targetY = Math.Max(mon.rcWork.Top + 42, mon.rcWork.Bottom - h - dockGapPx);

            long origEx = Win32InteropHelper.GetWindowLongPtr(hwnd, Win32InteropHelper.GWL_EXSTYLE).ToInt64();
            bool hadLayered = (origEx & Win32InteropHelper.WS_EX_LAYERED) != 0;
            if (!hadLayered)
            {
                Win32InteropHelper.SetWindowLongPtr(hwnd, Win32InteropHelper.GWL_EXSTYLE, new IntPtr(origEx | Win32InteropHelper.WS_EX_LAYERED));
            }

            Win32InteropHelper.SetLayeredWindowAttributes(hwnd, 0, 0, Win32InteropHelper.LWA_ALPHA);
            Win32InteropHelper.SetWindowPos(
                hwnd,
                IntPtr.Zero,
                targetX,
                targetY + risePx,
                w,
                h,
                Win32InteropHelper.SWP_NOZORDER | Win32InteropHelper.SWP_SHOWWINDOW);
            Win32InteropHelper.SetForegroundWindow(hwnd);

            double curY = targetY + risePx;
            double velY = 0;
            const double omega = 19.0;
            var sw = Stopwatch.StartNew();
            long lastMs = 0;

            while (sw.ElapsedMilliseconds < 270 && Win32InteropHelper.IsWindow(hwnd))
            {
                await Task.Delay(12);
                long nowMs = sw.ElapsedMilliseconds;
                double dt = Math.Clamp((nowMs - lastMs) / 1000.0, 0.004, 0.033);
                lastMs = nowMs;

                StepSpring(ref curY, ref velY, targetY, omega, dt);
                double p = Math.Clamp(nowMs / 220.0, 0.0, 1.0);
                byte alpha = (byte)Math.Clamp((int)Math.Round(255.0 * (1.0 - Math.Pow(1.0 - p, 3.0))), 0, 255);

                Win32InteropHelper.SetWindowPos(
                    hwnd,
                    IntPtr.Zero,
                    targetX,
                    (int)Math.Round(curY),
                    0,
                    0,
                    Win32InteropHelper.SWP_NOSIZE | Win32InteropHelper.SWP_NOZORDER | Win32InteropHelper.SWP_NOACTIVATE);
                Win32InteropHelper.SetLayeredWindowAttributes(hwnd, 0, alpha, Win32InteropHelper.LWA_ALPHA);
            }

            if (Win32InteropHelper.IsWindow(hwnd))
            {
                Win32InteropHelper.SetWindowPos(
                    hwnd,
                    IntPtr.Zero,
                    targetX,
                    targetY,
                    0,
                    0,
                    Win32InteropHelper.SWP_NOSIZE | Win32InteropHelper.SWP_NOZORDER | Win32InteropHelper.SWP_NOACTIVATE);
                Win32InteropHelper.SetLayeredWindowAttributes(hwnd, 0, 255, Win32InteropHelper.LWA_ALPHA);

                // Remove WS_EX_LAYERED after settle so video playback has zero compositor overhead
                if (!hadLayered)
                {
                    long curEx = Win32InteropHelper.GetWindowLongPtr(hwnd, Win32InteropHelper.GWL_EXSTYLE).ToInt64();
                    Win32InteropHelper.SetWindowLongPtr(hwnd, Win32InteropHelper.GWL_EXSTYLE, new IntPtr(curEx & ~Win32InteropHelper.WS_EX_LAYERED));
                }
            }
        }
        catch { }
    }

    private static async Task AnimateSlideOutAndMinimizeAsync(IntPtr hwnd)
    {
        try
        {
            if (!Win32InteropHelper.GetWindowRect(hwnd, out var rect))
            {
                Win32InteropHelper.ShowWindow(hwnd, SwMinimize);
                return;
            }

            double scale = Win32InteropHelper.GetScaleFactor(hwnd);
            int dropPx = (int)Math.Round(RiseDistanceDip * scale);
            long origEx = Win32InteropHelper.GetWindowLongPtr(hwnd, Win32InteropHelper.GWL_EXSTYLE).ToInt64();
            bool hadLayered = (origEx & Win32InteropHelper.WS_EX_LAYERED) != 0;
            if (!hadLayered)
            {
                Win32InteropHelper.SetWindowLongPtr(hwnd, Win32InteropHelper.GWL_EXSTYLE, new IntPtr(origEx | Win32InteropHelper.WS_EX_LAYERED));
            }

            var sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < 200 && Win32InteropHelper.IsWindow(hwnd))
            {
                await Task.Delay(12);
                double t = Math.Clamp(sw.ElapsedMilliseconds / 190.0, 0.0, 1.0);
                double eased = t * t;
                int y = rect.Top + (int)Math.Round(dropPx * eased);
                byte alpha = (byte)Math.Clamp((int)Math.Round(255.0 * (1.0 - eased)), 0, 255);

                Win32InteropHelper.SetWindowPos(
                    hwnd,
                    IntPtr.Zero,
                    rect.Left,
                    y,
                    0,
                    0,
                    Win32InteropHelper.SWP_NOSIZE | Win32InteropHelper.SWP_NOZORDER | Win32InteropHelper.SWP_NOACTIVATE);
                Win32InteropHelper.SetLayeredWindowAttributes(hwnd, 0, alpha, Win32InteropHelper.LWA_ALPHA);
            }

            if (Win32InteropHelper.IsWindow(hwnd))
            {
                Win32InteropHelper.ShowWindow(hwnd, SwMinimize);
                if (!hadLayered)
                {
                    long curEx = Win32InteropHelper.GetWindowLongPtr(hwnd, Win32InteropHelper.GWL_EXSTYLE).ToInt64();
                    Win32InteropHelper.SetWindowLongPtr(hwnd, Win32InteropHelper.GWL_EXSTYLE, new IntPtr(curEx & ~Win32InteropHelper.WS_EX_LAYERED));
                }
            }
        }
        catch { }
    }

    private void ApplyBezelLessCrop(IntPtr hwnd)
    {
        try
        {
            if (!Win32InteropHelper.IsWindow(hwnd) || !Win32InteropHelper.GetWindowRect(hwnd, out var rect)) return;
            double scale = Win32InteropHelper.GetScaleFactor(hwnd);
            int topPx = (int)Math.Round(TopCropDip * scale);
            int bottomPx = (int)Math.Round(BottomCropDip * scale);
            int radiusDiamPx = (int)Math.Round(CornerRadiusDip * 2.0 * scale);

            int w = rect.Width;
            int h = rect.Height;
            if (w <= 120 || h <= topPx + bottomPx + 120) return;

            IntPtr rgn = Win32InteropHelper.CreateRoundRectRgn(0, topPx, w, h - bottomPx, radiusDiamPx, radiusDiamPx);
            if (rgn != IntPtr.Zero)
            {
                Win32InteropHelper.ApplyWindowRegion(hwnd, rgn, redraw: true);
                _isCropped = true;
            }
        }
        catch { }
    }

    private void ClearBezelLessCrop(IntPtr hwnd)
    {
        try
        {
            if (Win32InteropHelper.IsWindow(hwnd))
            {
                Win32InteropHelper.SetWindowRgn(hwnd, IntPtr.Zero, true);
            }
            _isCropped = false;
        }
        catch { }
    }

    private void StartChromeHoverMonitor(IntPtr hwnd)
    {
        StopChromeMonitor();
        _monitoredHwnd = hwnd;
        _chromeMonitorCts = new CancellationTokenSource();
        var ct = _chromeMonitorCts.Token;

        _ = Task.Run(async () =>
        {
            long leftEdgeTick = 0;
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    await Task.Delay(90, ct);
                    if (!Win32InteropHelper.IsWindow(hwnd) ||
                        !Win32InteropHelper.IsWindowVisible(hwnd) ||
                        Win32InteropHelper.IsIconic(hwnd))
                    {
                        // Exit immediately when iPhone Link is closed or minimized -> 0% idle CPU
                        break;
                    }

                    if (!Win32InteropHelper.GetWindowRect(hwnd, out var rect) ||
                        !Win32InteropHelper.GetCursorPos(out var pt))
                    {
                        continue;
                    }

                    bool insideWindow = pt.X >= rect.Left && pt.X <= rect.Right && pt.Y >= rect.Top && pt.Y <= rect.Bottom;
                    double scale = Win32InteropHelper.GetScaleFactor(hwnd);
                    int edgePx = (int)Math.Round(HoverEdgeDip * scale);
                    int topBand = (int)Math.Round((TopCropDip + HoverEdgeDip) * scale);
                    int bottomBand = (int)Math.Round((BottomCropDip + HoverEdgeDip) * scale);

                    bool nearChromeEdge = insideWindow &&
                        ((pt.Y - rect.Top) <= (_isCropped ? topBand : Math.Max(edgePx, topBand)) ||
                         (rect.Bottom - pt.Y) <= (_isCropped ? bottomBand : Math.Max(edgePx, bottomBand)));

                    if (nearChromeEdge)
                    {
                        leftEdgeTick = 0;
                        if (_isCropped)
                        {
                            ClearBezelLessCrop(hwnd);
                        }
                    }
                    else if (!_isCropped)
                    {
                        long now = Stopwatch.GetTimestamp();
                        if (leftEdgeTick == 0)
                        {
                            leftEdgeTick = now;
                        }
                        else if ((now - leftEdgeTick) * 1000.0 / Stopwatch.Frequency >= 450.0)
                        {
                            leftEdgeTick = 0;
                            ApplyBezelLessCrop(hwnd);
                        }
                    }
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch
                {
                    break;
                }
            }
        }, ct);
    }

    private void StopChromeMonitor()
    {
        try
        {
            _chromeMonitorCts?.Cancel();
            _chromeMonitorCts?.Dispose();
        }
        catch { }
        _chromeMonitorCts = null;
        _monitoredHwnd = IntPtr.Zero;
    }

    private static async Task TryAutoStartMirroringBoundedAsync(IntPtr hwnd)
    {
        try
        {
            var deadline = DateTimeOffset.UtcNow.AddMilliseconds(2200);
            while (DateTimeOffset.UtcNow < deadline && Win32InteropHelper.IsWindow(hwnd))
            {
                if (TryInvokeStartMirroringViaUia(hwnd))
                {
                    return;
                }

                if (TryClickBlueMirrorPillFallback(hwnd))
                {
                    return;
                }

                await Task.Delay(300);
            }
        }
        catch { }
    }

    private static bool TryInvokeStartMirroringViaUia(IntPtr hwnd)
    {
        object? uiaObj = null;
        IUIAutomationElement? root = null;
        IUIAutomationCondition? trueCond = null;
        IUIAutomationElementArray? all = null;
        try
        {
            var uiaType = Type.GetTypeFromCLSID(new Guid("FF48DBA4-60EF-4201-AA87-54103EEF594E"));
            if (uiaType is null) return false;
            uiaObj = Activator.CreateInstance(uiaType);
            if (uiaObj is not IUIAutomation uia) return false;

            if (uia.ElementFromHandle(hwnd, out root) != 0 || root is null) return false;
            if (uia.CreateTrueCondition(out trueCond) != 0 || trueCond is null) return false;
            if (root.FindAll(TreeScopeDescendants, trueCond, out all) != 0 || all is null) return false;
            if (all.get_Length(out int count) != 0 || count <= 0) return false;

            int cap = Math.Min(count, 160);
            for (int i = 0; i < cap; i++)
            {
                IUIAutomationElement? el = null;
                object? patObj = null;
                try
                {
                    if (all.GetElement(i, out el) != 0 || el is null) continue;
                    if (el.get_CurrentName(out string? name) == 0 &&
                        !string.IsNullOrWhiteSpace(name) &&
                        name.Contains("Start mirroring", StringComparison.OrdinalIgnoreCase))
                    {
                        if (el.GetCurrentPattern(UiaInvokePatternId, out patObj) == 0 && patObj is IUIAutomationInvokePattern inv)
                        {
                            inv.Invoke();
                            return true;
                        }
                    }
                }
                finally
                {
                    if (patObj is not null) Marshal.ReleaseComObject(patObj);
                    if (el is not null) Marshal.ReleaseComObject(el);
                }
            }
        }
        catch { }
        finally
        {
            if (all is not null) Marshal.ReleaseComObject(all);
            if (trueCond is not null) Marshal.ReleaseComObject(trueCond);
            if (root is not null) Marshal.ReleaseComObject(root);
            if (uiaObj is not null) Marshal.ReleaseComObject(uiaObj);
        }
        return false;
    }

    private static bool TryClickBlueMirrorPillFallback(IntPtr hwnd)
    {
        IntPtr hdc = IntPtr.Zero;
        try
        {
            if (!Win32InteropHelper.GetClientRect(hwnd, out var cr) || cr.Width < 160 || cr.Height < 260)
            {
                return false;
            }

            hdc = Win32InteropHelper.GetDC(hwnd);
            if (hdc == IntPtr.Zero) return false;

            int cx = cr.Width / 2;
            int yStart = (int)(cr.Height * 0.60);
            int yEnd = (int)(cr.Height * 0.68);
            int stepY = Math.Max(4, (yEnd - yStart) / 6);

            for (int y = yStart; y <= yEnd; y += stepY)
            {
                for (int dx = -16; dx <= 16; dx += 8)
                {
                    uint colorRef = Win32InteropHelper.GetPixel(hdc, cx + dx, y);
                    if (colorRef == 0xFFFFFFFF) continue;
                    int r = (int)(colorRef & 0xFF);
                    int b = (int)((colorRef >> 16) & 0xFF);
                    if (b > 180 && r < 60)
                    {
                        IntPtr lParam = new((y << 16) | ((cx + dx) & 0xFFFF));
                        Win32InteropHelper.PostMessageW(hwnd, Win32InteropHelper.WM_LBUTTONDOWN, new IntPtr(1), lParam);
                        Win32InteropHelper.PostMessageW(hwnd, Win32InteropHelper.WM_LBUTTONUP, IntPtr.Zero, lParam);
                        return true;
                    }
                }
            }
        }
        catch { }
        finally
        {
            if (hdc != IntPtr.Zero) Win32InteropHelper.ReleaseDC(hwnd, hdc);
        }
        return false;
    }

    private static void StepSpring(ref double value, ref double velocity, double target, double omega, double dt)
    {
        double f = 1.0 + 2.0 * dt * omega;
        double oo = omega * omega;
        double hoo = dt * oo;
        double hhoo = dt * hoo;
        double detInv = 1.0 / (f + hhoo);
        double detX = f * value + dt * velocity + hhoo * target;
        double detV = velocity + hoo * (target - value);
        value = detX * detInv;
        velocity = detV * detInv;
    }

    public void Dispose()
    {
        IntPtr hwnd = _monitoredHwnd;
        StopChromeMonitor();
        if (hwnd != IntPtr.Zero && _isCropped)
        {
            ClearBezelLessCrop(hwnd);
        }
    }

    [ComImport, Guid("352FFBA8-0973-437C-A61F-F64CAFD81DF9"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IUIAutomationCondition { }

    [ComImport, Guid("FB377FBE-8EA6-46D5-9C73-6499642D3059"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IUIAutomationInvokePattern
    {
        [PreserveSig] int Invoke();
    }

    [ComImport, Guid("14314595-B4BC-4055-95F2-58F2E42C9855"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IUIAutomationElementArray
    {
        [PreserveSig] int get_Length(out int length);
        [PreserveSig] int GetElement(int index, out IUIAutomationElement element);
    }

    [ComImport, Guid("D22108AA-8AC5-49A5-837B-37BBB3D7591E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IUIAutomationElement
    {
        [PreserveSig] int SetFocus();
        [PreserveSig] int GetRuntimeId(out IntPtr runtimeId);
        [PreserveSig] int FindFirst(int scope, IUIAutomationCondition condition, out IUIAutomationElement found);
        [PreserveSig] int FindAll(int scope, IUIAutomationCondition condition, out IUIAutomationElementArray found);
        [PreserveSig] int FindFirstBuildCache(int scope, IUIAutomationCondition condition, IntPtr cacheRequest, out IUIAutomationElement found);
        [PreserveSig] int FindAllBuildCache(int scope, IUIAutomationCondition condition, IntPtr cacheRequest, out IUIAutomationElementArray found);
        [PreserveSig] int BuildUpdatedCache(IntPtr cacheRequest, out IUIAutomationElement updatedElement);
        [PreserveSig] int GetCurrentPropertyValue(int propertyId, out object retVal);
        [PreserveSig] int GetCurrentPropertyValueEx(int propertyId, int ignoreDefaultValue, out object retVal);
        [PreserveSig] int GetCachedPropertyValue(int propertyId, out object retVal);
        [PreserveSig] int GetCachedPropertyValueEx(int propertyId, int ignoreDefaultValue, out object retVal);
        [PreserveSig] int GetCurrentPatternAs(int patternId, ref Guid riid, out IntPtr patternObject);
        [PreserveSig] int GetCachedPatternAs(int patternId, ref Guid riid, out IntPtr patternObject);
        [PreserveSig] int GetCurrentPattern(int patternId, [MarshalAs(UnmanagedType.IUnknown)] out object patternObject);
        [PreserveSig] int GetCachedPattern(int patternId, [MarshalAs(UnmanagedType.IUnknown)] out object patternObject);
        [PreserveSig] int GetCachedParent(out IUIAutomationElement parent);
        [PreserveSig] int GetCachedChildren(out IUIAutomationElementArray children);
        [PreserveSig] int get_CurrentProcessId(out int retVal);
        [PreserveSig] int get_CurrentControlType(out int retVal);
        [PreserveSig] int get_CurrentLocalizedControlType([MarshalAs(UnmanagedType.BStr)] out string retVal);
        [PreserveSig] int get_CurrentName([MarshalAs(UnmanagedType.BStr)] out string retVal);
    }

    [ComImport, Guid("30CBE57D-D9D0-452A-AB13-7AC5AC4825EE"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IUIAutomation
    {
        [PreserveSig] int CompareElements(IUIAutomationElement el1, IUIAutomationElement el2, out int areSame);
        [PreserveSig] int CompareRuntimeIds(IntPtr runtimeId1, IntPtr runtimeId2, out int areSame);
        [PreserveSig] int GetRootElement(out IUIAutomationElement root);
        [PreserveSig] int ElementFromHandle(IntPtr hwnd, out IUIAutomationElement element);
        [PreserveSig] int ElementFromPoint(Win32InteropHelper.POINT pt, out IUIAutomationElement element);
        [PreserveSig] int GetFocusedElement(out IUIAutomationElement element);
        [PreserveSig] int GetRootElementBuildCache(IntPtr cacheRequest, out IUIAutomationElement root);
        [PreserveSig] int ElementFromHandleBuildCache(IntPtr hwnd, IntPtr cacheRequest, out IUIAutomationElement element);
        [PreserveSig] int ElementFromPointBuildCache(Win32InteropHelper.POINT pt, IntPtr cacheRequest, out IUIAutomationElement element);
        [PreserveSig] int GetFocusedElementBuildCache(IntPtr cacheRequest, out IUIAutomationElement element);
        [PreserveSig] int CreateTreeWalker(IUIAutomationCondition pCondition, out IntPtr walker);
        [PreserveSig] int get_ControlViewWalker(out IntPtr walker);
        [PreserveSig] int get_ContentViewWalker(out IntPtr walker);
        [PreserveSig] int get_RawViewWalker(out IntPtr walker);
        [PreserveSig] int get_RawViewCondition(out IUIAutomationCondition condition);
        [PreserveSig] int get_ControlViewCondition(out IUIAutomationCondition condition);
        [PreserveSig] int get_ContentViewCondition(out IUIAutomationCondition condition);
        [PreserveSig] int CreateCacheRequest(out IntPtr cacheRequest);
        [PreserveSig] int CreateTrueCondition(out IUIAutomationCondition newCondition);
    }
}
