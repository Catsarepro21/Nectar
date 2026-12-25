using System.Diagnostics;
using System.Net.Http;
using System.Text.Json;
using Nectar.WinUI.Interop;
using Nectar.WinUI.Windows;

namespace Nectar.WinUI.Services;

public sealed record PhoneLinkStateSnapshot(
    bool ExecutableFound,
    string? ExecutablePath,
    bool IsRunning,
    bool IsPairedOrDetected,
    string DeviceName,
    string Transport,
    string StatusLabel,
    int? BatteryPercent);

public sealed class IPhoneLinkService : IDisposable
{
    private const int SwRestore = 9;
    private const int SwMinimize = 6;
    private const double RiseDistanceDip = 36.0;
    private const double DefaultPhoneWidthDip = 346.0;
    private const double DefaultPhoneHeightDip = 760.0;
    private const int LaunchTimeoutMs = 8500;
    private const int MinTraceSweepMs = 380;

    private static readonly HttpClient LocalApiClient = new()
    {
        Timeout = TimeSpan.FromMilliseconds(650)
    };

    private string _customPath = string.Empty;
    private bool _autoClickStartMirroring = true;
    private PerimeterTraceOverlay? _activeOverlay;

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
            Path.Combine(userProfile, "bin", "iPhone Link.exe"),
            Path.Combine(userProfile, "bin", "iphone-link.exe"),
            Path.Combine(localAppData, "Programs", "iphone-link", "iphone-link.exe"),
            Path.Combine(userProfile, "Desktop", "iphone-link.exe"),
            Path.Combine(userProfile, "Downloads", "iphone-link.exe"),
            Path.Combine(userProfile, "Downloads", "iphone-link-phone-only.exe"),
        ];

        return candidates.FirstOrDefault(File.Exists);
    }

    /// <summary>
    /// On-demand state probe for the Notch Phone tab (never runs in background -> 0% idle CPU / 0 B/s idle disk I/O).
    /// Queries iPhone Link's local headless API if running, falling back cleanly to process & executable detection.
    /// </summary>
    public async Task<PhoneLinkStateSnapshot> ProbePhoneStateAsync()
    {
        string? exe = FindExecutable();
        using var running = FindRunningProcess();
        bool isRunning = running is not null;

        if (isRunning)
        {
            var live = await TryQueryLocalStatusApiAsync(exe);
            if (live is not null)
            {
                return live;
            }

            return new PhoneLinkStateSnapshot(
                ExecutableFound: exe is not null,
                ExecutablePath: exe,
                IsRunning: true,
                IsPairedOrDetected: true,
                DeviceName: "iPhone",
                Transport: "Active",
                StatusLabel: "Mirroring ready",
                BatteryPercent: null);
        }

        // Check if paired Wi-Fi state exists beside the executable (read-only on tab open)
        bool hasSavedPairing = false;
        string savedDeviceName = "iPhone";
        string savedTransport = "USB / Wi-Fi";
        if (exe is not null)
        {
            try
            {
                string? dir = Path.GetDirectoryName(exe);
                if (!string.IsNullOrEmpty(dir))
                {
                    string wifiStatePath = Path.Combine(dir, "wifi_state.json");
                    if (File.Exists(wifiStatePath))
                    {
                        using var doc = JsonDocument.Parse(await File.ReadAllTextAsync(wifiStatePath));
                        var root = doc.RootElement;
                        if (root.TryGetProperty("device_name", out var dn) && dn.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(dn.GetString()))
                        {
                            savedDeviceName = dn.GetString()!;
                            hasSavedPairing = true;
                            savedTransport = "Wi-Fi Paired";
                        }
                        else if (root.TryGetProperty("udid", out var udid) && udid.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(udid.GetString()))
                        {
                            hasSavedPairing = true;
                            savedTransport = "Wi-Fi Paired";
                        }
                    }
                    else if (Directory.EnumerateFiles(dir, "*.pairrecord").Any())
                    {
                        hasSavedPairing = true;
                        savedTransport = "USB Paired";
                    }
                }
            }
            catch { }
        }

        return new PhoneLinkStateSnapshot(
            ExecutableFound: exe is not null,
            ExecutablePath: exe,
            IsRunning: false,
            IsPairedOrDetected: hasSavedPairing,
            DeviceName: savedDeviceName,
            Transport: exe is null ? "Not Installed" : savedTransport,
            StatusLabel: exe is null ? "Select iPhone Link.exe below" : (hasSavedPairing ? "Paired · Ready to mirror" : "Ready to launch"),
            BatteryPercent: null);
    }

    private static async Task<PhoneLinkStateSnapshot?> TryQueryLocalStatusApiAsync(string? exe)
    {
        try
        {
            using var resp = await LocalApiClient.GetAsync("http://127.0.0.1:8765/api/status");
            if (!resp.IsSuccessStatusCode) return null;

            string json = await resp.Content.ReadAsStringAsync();
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            string deviceName = "iPhone";
            string transport = "USB / Wi-Fi";
            bool detected = false;
            int? battery = null;

            if (root.TryGetProperty("devices", out var devs) && devs.ValueKind == JsonValueKind.Array && devs.GetArrayLength() > 0)
            {
                var first = devs[0];
                detected = true;
                if (first.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(n.GetString()))
                    deviceName = n.GetString()!;
                else if (first.TryGetProperty("model", out var m) && m.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(m.GetString()))
                    deviceName = m.GetString()!;

                if (first.TryGetProperty("transport", out var tr) && tr.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(tr.GetString()))
                    transport = tr.GetString()!.Equals("wifi", StringComparison.OrdinalIgnoreCase) ? "Wi-Fi" : "USB";

                if (first.TryGetProperty("battery", out var bat) && bat.TryGetInt32(out int bv) && bv >= 0 && bv <= 100)
                    battery = bv;
                else if (first.TryGetProperty("batteryLevel", out var batL) && batL.TryGetInt32(out int blv) && blv >= 0 && blv <= 100)
                    battery = blv;
            }

            if (root.TryGetProperty("battery", out var rootBat) && rootBat.TryGetInt32(out int rbv) && rbv >= 0 && rbv <= 100)
                battery ??= rbv;

            string phase = root.TryGetProperty("phase", out var ph) && ph.ValueKind == JsonValueKind.String
                ? ph.GetString() ?? "idle"
                : "idle";

            string statusLabel = phase switch
            {
                "running" => "Mirroring active",
                "starting" => "Connecting...",
                _ => detected ? "Connected · Ready" : "Scanning for iPhone..."
            };

            return new PhoneLinkStateSnapshot(
                ExecutableFound: exe is not null,
                ExecutablePath: exe,
                IsRunning: true,
                IsPairedOrDetected: detected,
                DeviceName: deviceName,
                Transport: transport,
                StatusLabel: statusLabel,
                BatteryPercent: battery);
        }
        catch
        {
            return null;
        }
    }

    public static (int Left, int Top, int Width, int Height, double Scale) ComputeTargetPhoneRect(IntPtr anchorHwnd)
    {
        var mon = Win32InteropHelper.GetPrimaryMonitorInfo(anchorHwnd);
        double scale = anchorHwnd != IntPtr.Zero ? Win32InteropHelper.GetScaleFactor(anchorHwnd) : 1.0;
        if (scale < 0.75 || scale > 4.0) scale = 1.0;

        int w = (int)Math.Round(DefaultPhoneWidthDip * scale);
        int h = (int)Math.Round(DefaultPhoneHeightDip * scale);
        int workH = Math.Max(400, mon.rcWork.Bottom - mon.rcWork.Top);
        if (h > workH - (int)Math.Round(120.0 * scale))
        {
            h = Math.Max(520, workH - (int)Math.Round(120.0 * scale));
        }

        int rightPadPx = (int)Math.Round(20.0 * scale);
        int dockGapPx = (int)Math.Round(84.0 * scale);
        int left = mon.rcWork.Right - w - rightPadPx;
        int top = Math.Max(mon.rcWork.Top + (int)Math.Round(42.0 * scale), mon.rcWork.Bottom - h - dockGapPx);
        return (left, top, w, h, scale);
    }

    public async Task<(bool Ok, string Status)> LaunchOrConnectAsync(
        int notchAnchorX = 0,
        int notchAnchorY = 0,
        IntPtr anchorHwnd = default)
    {
        PerimeterTraceOverlay? overlay = null;
        try
        {
            using var running = FindRunningProcess();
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

            var target = ComputeTargetPhoneRect(anchorHwnd != IntPtr.Zero ? anchorHwnd : hwnd);
            bool launchedNew = false;
            using var startedHolder = new ProcessDisposableHolder();
            string? exe = null;

            if (running is null)
            {
                exe = FindExecutable();
                if (exe is null)
                {
                    return (false, "iPhone Link.exe not found — set path in Phone tab");
                }
            }

            // Start bounded click-through Perimeter Trace overlay from Notch anchor to target phone frame
            if (notchAnchorX > 0 && notchAnchorY > 0)
            {
                DisposeActiveOverlay();
                overlay = new PerimeterTraceOverlay(
                    notchAnchorX,
                    notchAnchorY,
                    target.Left,
                    target.Top,
                    target.Width,
                    target.Height,
                    target.Scale);
                if (overlay.Start())
                {
                    _activeOverlay = overlay;
                }
                else
                {
                    overlay.Dispose();
                    overlay = null;
                }
            }

            var traceSw = Stopwatch.StartNew();

            if (running is null && exe is not null)
            {
                string launchArgs = BuildLaunchArguments(_autoClickStartMirroring, phoneOnly: true);
                startedHolder.Replace(StartProcessSafe(exe, launchArgs));
                launchedNew = true;
            }
            else if (running is not null && _autoClickStartMirroring)
            {
                _ = TryTriggerLocalMirrorStartAsync();
            }

            // Bounded wait (<= 8.5s) for the main window HWND to become ready, with clean fallback if CLI flags unsupported
            bool retriedWithoutFlags = false;
            var deadline = DateTimeOffset.UtcNow.AddMilliseconds(LaunchTimeoutMs);
            while (hwnd == IntPtr.Zero && DateTimeOffset.UtcNow < deadline)
            {
                await Task.Delay(70);

                if (launchedNew && !retriedWithoutFlags && startedHolder.Current is not null && exe is not null)
                {
                    try
                    {
                        if (startedHolder.Current.HasExited && startedHolder.Current.ExitCode != 0 && traceSw.ElapsedMilliseconds < 1800)
                        {
                            retriedWithoutFlags = true;
                            startedHolder.Replace(StartProcessSafe(exe, string.Empty));
                            continue;
                        }
                    }
                    catch { }
                }

                using var p = FindRunningProcess();
                if (p is not null) hwnd = ResolveWindowHandle(p);
            }

            if (hwnd == IntPtr.Zero)
            {
                if (overlay is not null)
                {
                    await overlay.AbortFadeOutAsync();
                    _activeOverlay = null;
                }
                return (false, "Timed out waiting for iPhone Link — check path or unlock iPhone");
            }

            // Let the symmetric perimeter trace complete its initial sweep before flashing into the window
            int remainingSweep = MinTraceSweepMs - (int)traceSw.ElapsedMilliseconds;
            if (overlay is not null && remainingSweep > 0)
            {
                await Task.Delay(remainingSweep);
            }

            if (launchedNew && _autoClickStartMirroring)
            {
                _ = TryTriggerLocalMirrorStartAsync();
            }

            Task handoffTask = overlay is not null ? overlay.CompleteHandoffAsync() : Task.CompletedTask;
            await AnimateSpringEntranceAsync(hwnd, target.Left, target.Top);
            await handoffTask;
            _activeOverlay = null;

            return (true, launchedNew ? "iPhone Link mirroring" : "iPhone Link ready");
        }
        catch (Exception ex)
        {
            if (overlay is not null)
            {
                try { await overlay.AbortFadeOutAsync(); } catch { overlay.Dispose(); }
                _activeOverlay = null;
            }
            return (false, $"Launch failed: {ex.Message}");
        }
    }

    private sealed class ProcessDisposableHolder : IDisposable
    {
        public Process? Current { get; private set; }
        public void Replace(Process? next)
        {
            try { Current?.Dispose(); } catch { }
            Current = next;
        }
        public void Dispose() => Replace(null);
    }

    public static string BuildLaunchArguments(bool autoMirror, bool phoneOnly = true)
    {
        if (phoneOnly && autoMirror) return "--phone-only --auto-mirror --frameless";
        if (phoneOnly) return "--phone-only --frameless";
        return autoMirror ? "--auto-mirror --frameless" : "--frameless";
    }

    private static async Task TryTriggerLocalMirrorStartAsync()
    {
        try
        {
            using var content = new StringContent("{\"phoneOnly\":true}", System.Text.Encoding.UTF8, "application/json");
            using var _ = await LocalApiClient.PostAsync("http://127.0.0.1:8765/api/mirror/start", content);
        }
        catch { }
    }

    private static Process? StartProcessSafe(string exe, string arguments)
    {
        var psi = new ProcessStartInfo(exe)
        {
            Arguments = arguments,
            UseShellExecute = true,
            WorkingDirectory = Path.GetDirectoryName(exe) ?? string.Empty
        };
        return Process.Start(psi);
    }

    private static Process? FindRunningProcess()
    {
        foreach (var name in new[] { "iPhone Link", "iphone-link-v4", "iphone-link", "iPhoneLink" })
        {
            try
            {
                var procs = Process.GetProcessesByName(name);
                if (procs.Length > 0)
                {
                    for (int i = 1; i < procs.Length; i++) procs[i].Dispose();
                    return procs[0];
                }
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

    private static async Task AnimateSpringEntranceAsync(IntPtr hwnd, int targetX, int targetY)
    {
        try
        {
            if (Win32InteropHelper.IsIconic(hwnd))
            {
                Win32InteropHelper.ShowWindow(hwnd, SwRestore);
            }

            double scale = Win32InteropHelper.GetScaleFactor(hwnd);
            if (!Win32InteropHelper.GetWindowRect(hwnd, out var rect))
            {
                Win32InteropHelper.ShowWindow(hwnd, SwRestore);
                Win32InteropHelper.SetForegroundWindow(hwnd);
                return;
            }

            int w = Math.Max(300, rect.Width);
            int h = Math.Max(520, rect.Height);
            int risePx = (int)Math.Round(RiseDistanceDip * scale);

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

            while (sw.ElapsedMilliseconds < 260 && Win32InteropHelper.IsWindow(hwnd))
            {
                await Task.Delay(12);
                long nowMs = sw.ElapsedMilliseconds;
                double dt = Math.Clamp((nowMs - lastMs) / 1000.0, 0.004, 0.033);
                lastMs = nowMs;

                StepSpring(ref curY, ref velY, targetY, omega, dt);
                double p = Math.Clamp(nowMs / 210.0, 0.0, 1.0);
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

    private void DisposeActiveOverlay()
    {
        var ov = Interlocked.Exchange(ref _activeOverlay, null);
        ov?.Dispose();
    }

    public void Dispose()
    {
        DisposeActiveOverlay();
    }
}
