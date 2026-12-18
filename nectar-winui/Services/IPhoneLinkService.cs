using System.Diagnostics;
using Nectar.WinUI.Interop;

namespace Nectar.WinUI.Services;

public sealed class IPhoneLinkService : IDisposable
{
    private const int SwRestore = 9;
    private const int SwMinimize = 6;
    private const double RiseDistanceDip = 44.0;

    private string _customPath = string.Empty;
    private bool _autoClickStartMirroring = true;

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
            Path.Combine(programFiles, "iPhone Link", "iPhone Link.exe"),
            Path.Combine(programFiles, "iPhone Link", "iphone-link-v4.exe"),
            Path.Combine(localAppData, "Programs", "iPhone Link", "iPhone Link.exe"),
            Path.Combine(localAppData, "Programs", "iPhone Link", "iphone-link-v4.exe"),
            Path.Combine(localAppData, "Programs", "iphone-link", "iPhone Link.exe"),
            Path.Combine(localAppData, "Programs", "iphone-link", "iphone-link-v4.exe"),
            Path.Combine(localAppData, "iPhone Link", "iPhone Link.exe"),
            Path.Combine(localAppData, "iPhone Link", "iphone-link-v4.exe"),
            Path.Combine(userProfile, "Desktop", "iPhone Link.exe"),
            Path.Combine(userProfile, "Desktop", "iphone-link-v4.exe"),
            Path.Combine(userProfile, "Desktop", "iPhone Link", "iPhone Link.exe"),
            Path.Combine(userProfile, "Desktop", "iPhone Link", "iphone-link-v4.exe"),
            Path.Combine(userProfile, "Downloads", "iPhone Link.exe"),
            Path.Combine(userProfile, "Downloads", "iphone-link-v4.exe"),
            Path.Combine(userProfile, "Downloads", "iPhone Link", "iPhone Link.exe"),
            Path.Combine(userProfile, "Downloads", "iPhone Link", "iphone-link-v4.exe"),
        ];

        return candidates.FirstOrDefault(File.Exists);
    }

    public async Task<(bool Ok, string Status)> LaunchOrConnectAsync()
    {
        try
        {
            var running = FindRunningProcess();
            IntPtr hwnd = running is not null ? ResolveWindowHandle(running) : IntPtr.Zero;

            // Toggle dismiss if already visible & foregrounded
            if (hwnd != IntPtr.Zero &&
                Win32InteropHelper.IsWindowVisible(hwnd) &&
                !Win32InteropHelper.IsIconic(hwnd) &&
                Win32InteropHelper.GetForegroundWindow() == hwnd)
            {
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

                string launchArgs = _autoClickStartMirroring
                    ? "--auto-mirror --frameless"
                    : "--frameless";

                var psi = new ProcessStartInfo(exe)
                {
                    Arguments = launchArgs,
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
            return (true, launchedNew ? "iPhone Link launched" : "iPhone Link ready");
        }
        catch (Exception ex)
        {
            return (false, $"Launch failed: {ex.Message}");
        }
    }

    private static Process? FindRunningProcess()
    {
        foreach (var name in new[] { "iPhone Link", "iphone-link-v4", "iphone-link", "iPhoneLink" })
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

                // Remove WS_EX_LAYERED after settle so DirectComposition video playback has zero compositor overhead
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
    }
}
