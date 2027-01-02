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
    private const double DefaultPhoneWidthDip = 346.0;
    private const double DefaultPhoneHeightDip = 760.0;
    private const int LaunchTimeoutMs = 8500;

    private static readonly HttpClient LocalApiClient = new()
    {
        Timeout = TimeSpan.FromMilliseconds(650)
    };

    private string _customPath = string.Empty;
    private bool _autoClickStartMirroring = true;
    private readonly CancellationTokenSource _lifetime = new();
    private CancellationTokenSource? _phaseCancellation;
    private Task<(bool Ok, string Status)>? _transition;
    private PhoneCloakLease? _ownedCloak;
    private IntPtr _activePhone;
    private bool _busy, _wantVisible, _disposed;
    public bool IsConnecting => _busy && _wantVisible;
    public bool IsTransitioning => _busy;
    public bool IsMirroringVisible => _activePhone != IntPtr.Zero &&
        Win32InteropHelper.IsWindow(_activePhone) && Win32InteropHelper.IsWindowVisible(_activePhone) &&
        !Win32InteropHelper.IsIconic(_activePhone);
    public event Action? TransitionChanged;

    private void PublishTransition()
    {
        try { TransitionChanged?.Invoke(); } catch { }
    }

    private static bool AllowProxy() => PhoneHandoffMath.UseProxy(
        DisplayMotionHelper.IsReducedMotionEnabled(), App.GamingMode.IsActive);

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

        int workW = Math.Max(1, mon.rcWork.Width);
        int workH = Math.Max(1, mon.rcWork.Height);
        int w = Math.Clamp((int)Math.Round(DefaultPhoneWidthDip * scale), 1, workW);
        int gap = (int)Math.Round(84 * scale);
        int h = Math.Clamp((int)Math.Round(DefaultPhoneHeightDip * scale), 1, Math.Max(1, workH - gap));
        int left = Math.Clamp(mon.rcWork.Right - w - (int)Math.Round(20 * scale), mon.rcWork.Left, mon.rcWork.Right - w);
        int top = Math.Clamp(mon.rcWork.Bottom - h - gap, mon.rcWork.Top, mon.rcWork.Bottom - h);
        return (left, top, w, h, scale);
    }

    // Invoked on the shell dispatcher. Rapid toggles change intent, never start a second
    // launch worker or create competing proxy windows.
    public Task<(bool Ok, string Status)> LaunchOrConnectAsync(IntPtr anchorHwnd = default, PhoneRect? triggerRect = null)
    {
        if (_disposed) return Task.FromResult((false, "Phone service closed"));
        if (_busy && _transition is not null)
        {
            _wantVisible = !_wantVisible;
            _phaseCancellation?.Cancel();
            PublishTransition();
            return _transition;
        }
        using var running = FindRunningProcess();
        IntPtr hwnd = running is not null ? ResolveWindowHandle(running) : IntPtr.Zero;
        if (IsMirroringVisible) hwnd = _activePhone;
        _wantVisible = !(hwnd != IntPtr.Zero && Win32InteropHelper.IsWindowVisible(hwnd) &&
            !Win32InteropHelper.IsIconic(hwnd) &&
            (hwnd == _activePhone || Win32InteropHelper.GetForegroundWindow() == hwnd));
        _busy = true;
        if (_wantVisible && hwnd != IntPtr.Zero && _autoClickStartMirroring && running is not null)
            _ = TryTriggerLocalMirrorStartAsync();
        PublishTransition();
        _transition = RunHandoffAsync(hwnd, anchorHwnd, triggerRect);
        return _transition;
    }

    private async Task<(bool Ok, string Status)> RunHandoffAsync(IntPtr hwnd, IntPtr anchorHwnd, PhoneRect? triggerRect)
    {
        PhoneTransitionWindow? proxy = null;
        Task<IntPtr>? windowTask = null;
        bool staged = false, proxyFailed = false;
        var native = ComputeTargetPhoneRect(anchorHwnd != IntPtr.Zero ? anchorHwnd : hwnd);
        var target = new PhoneRect(native.Left, native.Top, native.Width, native.Height);
        var monitor = Win32InteropHelper.GetPrimaryMonitorInfo(anchorHwnd != IntPtr.Zero ? anchorHwnd : hwnd);
        var work = ToRect(monitor.rcWork);
        var trigger = triggerRect is { Valid: true } actual ? actual :
            new PhoneRect(work.Left + work.Width / 2 - 18, work.Top, 36, 30);
        var anchor = PhoneHandoffMath.NearAnchor(trigger, target, work);

        void CloseProxy()
        {
            try { proxy?.TearDown(); } catch { }
            proxy = null;
        }
        void ReleaseCloak() => Interlocked.Exchange(ref _ownedCloak, null)?.Dispose();
        bool TryCloak()
        {
            if (_disposed) return false;
            if (_ownedCloak is not null) return true;
            if (Win32InteropHelper.IsWindowCloaked(hwnd)) return false;
            IntPtr ownedWindow = hwnd;
            Win32InteropHelper.GetWindowThreadProcessId(ownedWindow, out uint ownerPid);
            var lease = new PhoneCloakLease(cloak =>
            {
                if (!Win32InteropHelper.IsWindow(ownedWindow)) return !cloak;
                Win32InteropHelper.GetWindowThreadProcessId(ownedWindow, out uint currentPid);
                if (ownerPid != currentPid || ownerPid == 0) return !cloak;
                int value = cloak ? 1 : 0;
                return Win32InteropHelper.DwmSetWindowAttribute(ownedWindow, Win32InteropHelper.DWMWA_CLOAK, ref value, sizeof(int)) == 0;
            });
            _ownedCloak = lease;
            if (lease.TryAcquire() && !_disposed) return true;
            ReleaseCloak();
            return false;
        }
        void Stage()
        {
            if (staged) return;
            if (Win32InteropHelper.IsIconic(hwnd)) Win32InteropHelper.ShowWindow(hwnd, SwRestore);
            else if (!Win32InteropHelper.IsWindowVisible(hwnd)) Win32InteropHelper.ShowWindow(hwnd, Win32InteropHelper.SW_SHOWNOACTIVATE);
            // The source HWND moves exactly once per show, never as part of the flight.
            Win32InteropHelper.SetWindowPos(hwnd, IntPtr.Zero, target.Left, target.Top, 0, 0,
                Win32InteropHelper.SWP_NOSIZE | Win32InteropHelper.SWP_NOZORDER | Win32InteropHelper.SWP_NOACTIVATE | Win32InteropHelper.SWP_SHOWWINDOW);
            staged = true;
            if (Win32InteropHelper.GetWindowRect(hwnd, out var actualRect) && ToRect(actualRect).Valid)
                target = ToRect(actualRect);
            anchor = PhoneHandoffMath.NearAnchor(trigger, target, work);
        }
        void Complete(bool visible)
        {
            if (visible)
            {
                ReleaseCloak();
                DockService.FocusWindow(hwnd);
                _activePhone = hwnd;
            }
            else
            {
                if (hwnd != IntPtr.Zero) Win32InteropHelper.ShowWindow(hwnd, SwMinimize);
                ReleaseCloak(); // minimize before uncloak, so the hidden window never flashes
                _activePhone = IntPtr.Zero;
            }
            try { Win32InteropHelper.DwmFlush(); } catch { }
            CloseProxy();
        }

        try
        {
            while (!_disposed)
            {
                bool show = _wantVisible;
                bool animated = AllowProxy() && !proxyFailed;
                using var phase = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
                _phaseCancellation = phase;
                var ct = phase.Token;
                Task? glide = null;
                try
                {
                    if (show)
                    {
                        if (hwnd == IntPtr.Zero)
                        {
                            if (windowTask is null)
                            {
                                if (FindExecutable() is null)
                                    return (false, "iPhone Link.exe not found — configure it in the Phone tab");
                                windowTask = WaitForPhoneWindowAsync(_lifetime.Token);
                            }
                            if (animated && proxy is null)
                            {
                                proxy = new PhoneTransitionWindow();
                                proxy.ShowAt(anchor, connecting: true);
                            }
                            if (animated && proxy is not null) glide = proxy.GlideAsync(target, false, ct);
                            hwnd = await windowTask.WaitAsync(ct);
                            if (hwnd == IntPtr.Zero) return (false, "Timed out waiting for iPhone Link — check path or unlock iPhone");
                        }

                        // A running source must be cloaked before restore/position. If DWM
                        // rejects it, fall back without hiding the source or flashing a proxy.
                        if (animated && AllowProxy())
                        {
                            if (!TryCloak()) throw new InvalidOperationException("DWM cloak unavailable");
                            Stage();
                            if (glide is not null) { await glide; glide = null; }
                            if (proxy is null)
                            {
                                proxy = new PhoneTransitionWindow();
                                proxy.ShowAt(anchor, connecting: true);
                            }
                            if (!proxy.BindThumbnail(hwnd, immediatelyVisible: false))
                                throw new InvalidOperationException("DWM thumbnail unavailable");
                            await proxy.GlideAsync(target, false, ct);
                            await proxy.RevealThumbnailAsync(ct);
                        }
                        else
                        {
                            ReleaseCloak();
                            CloseProxy();
                            Stage();
                        }
                        ct.ThrowIfCancellationRequested();
                        if (!Win32InteropHelper.IsWindow(hwnd)) return (false, "iPhone Link window closed");
                        Complete(true);
                        return (true, "iPhone Link mirroring");
                    }

                    // Reversal while the executable is still starting: retract the proxy
                    // immediately, then intercept the eventual HWND within the original deadline.
                    if (hwnd == IntPtr.Zero && windowTask is not null)
                    {
                        if (proxy is not null && animated) await proxy.GlideAsync(anchor, true, ct);
                        CloseProxy();
                        hwnd = await windowTask.WaitAsync(ct);
                    }
                    if (hwnd != IntPtr.Zero && animated && AllowProxy())
                    {
                        if (Win32InteropHelper.GetWindowRect(hwnd, out var real) && ToRect(real).Valid)
                        {
                            target = ToRect(real);
                            anchor = PhoneHandoffMath.NearAnchor(trigger, target, work);
                        }
                        if (proxy is null)
                        {
                            proxy = new PhoneTransitionWindow();
                            proxy.ShowAt(target, connecting: false);
                        }
                        if (!proxy.BindThumbnail(hwnd, immediatelyVisible: true) || !TryCloak())
                            throw new InvalidOperationException("DWM dismiss unavailable");
                        await proxy.GlideAsync(anchor, true, ct);
                    }
                    ct.ThrowIfCancellationRequested();
                    Complete(false);
                    return (true, "iPhone Link hidden");
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    // Keep the same proxy and its last rendered rect for the reverse.
                }
                catch (Exception) when (animated)
                {
                    proxyFailed = true;
                    // DWM may not expose a thumbnail for protected/cloaked surfaces.
                    // Continue with the native uncloaked path, never leave a blank proxy.
                    ReleaseCloak();
                    CloseProxy();
                }
                finally
                {
                    phase.Cancel();
                    if (glide is not null) { try { await glide; } catch { } }
                    _phaseCancellation = null;
                }
            }
            return (false, "Phone service closed");
        }
        catch (OperationCanceledException) { return (false, "Phone transition cancelled"); }
        catch (Exception ex) { return (false, $"Launch failed: {ex.Message}"); }
        finally
        {
            ReleaseCloak();
            CloseProxy();
            _busy = false;
            PublishTransition();
        }
    }

    private static PhoneRect ToRect(Win32InteropHelper.RECT rect) => new(rect.Left, rect.Top, rect.Width, rect.Height);

    private async Task<IntPtr> WaitForPhoneWindowAsync(CancellationToken ct)
    {
        using var running = FindRunningProcess();
        using var started = new ProcessDisposableHolder();
        string? exe = null;
        bool launchedNew = running is null;
        var clock = Stopwatch.StartNew();
        if (launchedNew)
        {
            exe = FindExecutable();
            if (exe is null) return IntPtr.Zero;
            started.Replace(StartProcessSafe(exe, BuildLaunchArguments(_autoClickStartMirroring, phoneOnly: true)));
        }
        else if (_autoClickStartMirroring) _ = TryTriggerLocalMirrorStartAsync();

        bool retried = false;
        while (clock.ElapsedMilliseconds < LaunchTimeoutMs)
        {
            ct.ThrowIfCancellationRequested();
            if (!retried && exe is not null && started.Current is not null)
            {
                try
                {
                    if (started.Current.HasExited && started.Current.ExitCode != 0 && clock.ElapsedMilliseconds < 1800)
                    {
                        retried = true;
                        started.Replace(StartProcessSafe(exe, string.Empty));
                    }
                }
                catch { }
            }
            using var p = FindRunningProcess();
            IntPtr hwnd = p is not null ? ResolveWindowHandle(p) : IntPtr.Zero;
            if (hwnd == IntPtr.Zero && started.Current is not null) hwnd = ResolveWindowHandle(started.Current);
            if (hwnd != IntPtr.Zero)
            {
                if (launchedNew && _autoClickStartMirroring && _wantVisible) _ = TryTriggerLocalMirrorStartAsync();
                return hwnd;
            }
            await Task.Delay(70, ct);
        }
        return IntPtr.Zero;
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
        foreach (var name in new[] { "iPhone Link", "iphone-link-v4", "iphone-link", "iPhoneLink", "iphone-link-phone-only" })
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

    public void Dispose()
    {
        _disposed = true;
        try { _lifetime.Cancel(); } catch { }
        Interlocked.Exchange(ref _ownedCloak, null)?.Dispose();
    }
}
