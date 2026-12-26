using System.Diagnostics;
using System.Management;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using Nectar.WinUI.Interop;
using Windows.Devices.Radios;

namespace Nectar.WinUI.Services;

public sealed record BatteryInfo(bool HasBattery, int Percent, bool IsCharging);
public sealed record AudioOutputDevice(string Id, string Name, bool IsDefault);
public sealed record SystemMetrics(int CpuPercent, int RamPercent);

public sealed class SystemControlService
{
    private const string RunSubKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string StartupValueName = "NectarWinUI";

    private static readonly Guid ClsidMMDeviceEnumerator = new("BCDE0395-E52F-467C-8E3D-C4579291692E");
    private static readonly Guid IidIAudioEndpointVolume = new("5CDF2C82-841E-4546-9722-0CF74078229A");

    private volatile bool _isBrightnessSupported = true;
    private volatile bool _wmiBacklightUnsupported;
    private readonly object _cpuSync = new();

    public bool IsBrightnessSupported
    {
        get => _isBrightnessSupported;
        private set => _isBrightnessSupported = value;
    }

    public bool IsNetworkAvailable() => NetworkInterface.GetIsNetworkAvailable();

    public bool LockWorkstation()
    {
        try { return LockWorkStationNative(); }
        catch { return false; }
    }

    [DllImport("user32.dll", EntryPoint = "LockWorkStation", SetLastError = true)]
    private static extern bool LockWorkStationNative();

    public BatteryInfo GetBatteryInfo()
    {
        if (Win32InteropHelper.GetSystemPowerStatus(out var status))
        {
            bool noBattery = (status.BatteryFlag & 128) != 0 || status.BatteryLifePercent == 255;
            if (!noBattery)
            {
                bool charging = status.ACLineStatus == 1 || (status.BatteryFlag & 8) != 0;
                return new BatteryInfo(true, Math.Clamp((int)status.BatteryLifePercent, 0, 100), charging);
            }
        }
        return new BatteryInfo(false, 100, false);
    }

    public async Task<(bool Available, bool IsOn)> GetRadioStateAsync(RadioKind kind)
    {
        try
        {
            var access = await Radio.RequestAccessAsync();
            if (access != RadioAccessStatus.Allowed) return (false, false);
            var radios = await Radio.GetRadiosAsync();
            var target = radios.FirstOrDefault(r => r.Kind == kind);
            if (target is null) return (false, false);
            return (true, target.State == RadioState.On);
        }
        catch
        {
            return (false, false);
        }
    }

    public async Task<bool> ToggleRadioOrOpenSettingsAsync(RadioKind kind)
    {
        try
        {
            var access = await Radio.RequestAccessAsync();
            if (access == RadioAccessStatus.Allowed)
            {
                var radios = await Radio.GetRadiosAsync();
                var target = radios.FirstOrDefault(r => r.Kind == kind);
                if (target is not null)
                {
                    RadioState next = target.State == RadioState.On ? RadioState.Off : RadioState.On;
                    var res = await target.SetStateAsync(next);
                    if (res == RadioAccessStatus.Allowed) return next == RadioState.On;
                }
            }
        }
        catch { }

        // Safe fallback to Windows Settings URI if radio control is restricted
        string uri = kind == RadioKind.Bluetooth ? "ms-settings:bluetooth" : "ms-settings:network-wifi";
        try
        {
            Process.Start(new ProcessStartInfo { FileName = uri, UseShellExecute = true });
        }
        catch { }
        return false;
    }

    public bool GetLaunchOnStartup()
    {
        if (Win32InteropHelper.RegOpenKeyExW(Win32InteropHelper.HKEY_CURRENT_USER, RunSubKey, 0, Win32InteropHelper.KEY_QUERY_VALUE, out IntPtr hKey) != 0)
            return false;
        try
        {
            uint size = 0;
            return Win32InteropHelper.RegQueryValueExW(hKey, StartupValueName, IntPtr.Zero, out _, IntPtr.Zero, ref size) == 0 && size > 0;
        }
        finally
        {
            _ = Win32InteropHelper.RegCloseKey(hKey);
        }
    }

    public void SetLaunchOnStartup(bool enabled)
    {
        if (Win32InteropHelper.RegOpenKeyExW(Win32InteropHelper.HKEY_CURRENT_USER, RunSubKey, 0, Win32InteropHelper.KEY_SET_VALUE, out IntPtr hKey) != 0)
            return;
        try
        {
            if (enabled)
            {
                string exePath = Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, "Nectar.exe");
                byte[] data = Encoding.Unicode.GetBytes($"\"{exePath}\"\0");
                _ = Win32InteropHelper.RegSetValueExW(hKey, StartupValueName, 0, Win32InteropHelper.REG_SZ, data, (uint)data.Length);
            }
            else
            {
                _ = Win32InteropHelper.RegDeleteValueW(hKey, StartupValueName);
            }
        }
        finally
        {
            _ = Win32InteropHelper.RegCloseKey(hKey);
        }
    }

    public int GetVolumePercent()
    {
        var ep = GetEndpointVolume();
        if (ep is null) return 50;
        try
        {
            ep.GetMasterVolumeLevelScalar(out float level);
            return Math.Clamp((int)Math.Round(level * 100f), 0, 100);
        }
        catch { return 50; }
        finally { Marshal.ReleaseComObject(ep); }
    }

    public void SetVolumePercent(int percent)
    {
        var ep = GetEndpointVolume();
        if (ep is null) return;
        try
        {
            float scalar = Math.Clamp(percent, 0, 100) / 100f;
            Guid ctx = Guid.Empty;
            ep.SetMasterVolumeLevelScalar(scalar, ref ctx);
        }
        catch { }
        finally { Marshal.ReleaseComObject(ep); }
    }

    public bool GetMuted()
    {
        var ep = GetEndpointVolume();
        if (ep is null) return false;
        try
        {
            ep.GetMute(out bool muted);
            return muted;
        }
        catch { return false; }
        finally { Marshal.ReleaseComObject(ep); }
    }

    public bool GetMicMuted()
    {
        IAudioEndpointVolume? ep = null;
        try
        {
            ep = GetCaptureEndpointVolume();
            if (ep is null) return false;
            return ep.GetMute(out bool muted) == 0 && muted;
        }
        catch { return false; }
        finally
        {
            if (ep is not null && Marshal.IsComObject(ep)) Marshal.ReleaseComObject(ep);
        }
    }

    public bool SetMicMuted(bool muted)
    {
        IAudioEndpointVolume? ep = null;
        try
        {
            ep = GetCaptureEndpointVolume();
            if (ep is null) return false;
            Guid ctx = Guid.Empty;
            return ep.SetMute(muted, ref ctx) == 0;
        }
        catch { return false; }
        finally
        {
            if (ep is not null && Marshal.IsComObject(ep)) Marshal.ReleaseComObject(ep);
        }
    }

    public bool ToggleMicMuted()
    {
        bool next = !GetMicMuted();
        SetMicMuted(next);
        return next;
    }

    private static IAudioEndpointVolume? GetCaptureEndpointVolume()
    {
        IMMDeviceEnumerator? enumerator = null;
        IMMDevice? device = null;
        try
        {
            var type = Type.GetTypeFromCLSID(ClsidMMDeviceEnumerator);
            if (type is null) return null;
            enumerator = Activator.CreateInstance(type) as IMMDeviceEnumerator;
            if (enumerator is null) return null;

            // dataFlow = 1 (eCapture / Microphone), role = 2 (eCommunications) fallback to 0 (eConsole)
            if (enumerator.GetDefaultAudioEndpoint(1, 2, out device) != 0 || device is null)
            {
                if (enumerator.GetDefaultAudioEndpoint(1, 0, out device) != 0 || device is null)
                    return null;
            }
            Guid iid = IidIAudioEndpointVolume;
            int hr = device.Activate(ref iid, 23, IntPtr.Zero, out object obj);
            if (hr != 0)
            {
                if (obj is not null && Marshal.IsComObject(obj)) Marshal.ReleaseComObject(obj);
                return null;
            }
            if (obj is IAudioEndpointVolume endpoint) return endpoint;
            if (obj is not null && Marshal.IsComObject(obj)) Marshal.ReleaseComObject(obj);
            return null;
        }
        catch { return null; }
        finally
        {
            if (device is not null && Marshal.IsComObject(device)) Marshal.ReleaseComObject(device);
            if (enumerator is not null && Marshal.IsComObject(enumerator)) Marshal.ReleaseComObject(enumerator);
        }
    }

    private static readonly Guid PowerPlanSaver = new("a1841308-3541-4fab-bc81-f71556f20b4a");
    private static readonly Guid PowerPlanBalanced = new("381b4222-f694-41f0-9685-ff5bb260df2e");
    private static readonly Guid PowerPlanHighPerf = new("8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c");

    public string GetActivePowerPlanName()
    {
        IntPtr pGuid = IntPtr.Zero;
        try
        {
            if (PowerGetActiveScheme(IntPtr.Zero, out pGuid) != 0 || pGuid == IntPtr.Zero)
                return "Balanced";
            var g = Marshal.PtrToStructure<Guid>(pGuid);
            if (g == PowerPlanSaver) return "Saver";
            if (g == PowerPlanHighPerf) return "High Perf";
            return "Balanced";
        }
        catch { return "Balanced"; }
        finally
        {
            if (pGuid != IntPtr.Zero) _ = LocalFree(pGuid);
        }
    }

    public string CyclePowerPlan()
    {
        string current = GetActivePowerPlanName();
        Guid nextGuid = current switch
        {
            "Balanced" => PowerPlanHighPerf,
            "High Perf" => PowerPlanSaver,
            _ => PowerPlanBalanced
        };
        try
        {
            int rc = PowerSetActiveScheme(IntPtr.Zero, ref nextGuid);
            if (rc != 0 && nextGuid == PowerPlanHighPerf)
            {
                // Some Modern Standby laptops omit High Performance; fall back cleanly to Saver/Balanced
                Guid fallback = PowerPlanSaver;
                _ = PowerSetActiveScheme(IntPtr.Zero, ref fallback);
            }
        }
        catch { }
        return GetActivePowerPlanName();
    }

    [DllImport("powrprof.dll")]
    private static extern uint PowerGetActiveScheme(IntPtr UserRootPowerKey, out IntPtr ActivePolicyGuid);

    [DllImport("powrprof.dll")]
    private static extern int PowerSetActiveScheme(IntPtr UserRootPowerKey, ref Guid SchemeGuid);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr hMem);

    public void SetMuted(bool muted)
    {
        var ep = GetEndpointVolume();
        if (ep is null) return;
        try
        {
            Guid ctx = Guid.Empty;
            ep.SetMute(muted, ref ctx);
        }
        catch { }
        finally { Marshal.ReleaseComObject(ep); }
    }

    public int GetBrightnessPercent()
    {
        // 1. Try laptop WMI backlight first (cached skip on desktops where WMI backlight is unsupported)
        if (!_wmiBacklightUnsupported)
        {
            try
            {
                using var searcher = new ManagementObjectSearcher(@"root\WMI", "SELECT CurrentBrightness FROM WmiMonitorBrightness");
                using var results = searcher.Get();
                foreach (ManagementObject obj in results)
                {
                    using (obj)
                    {
                        IsBrightnessSupported = true;
                        return Convert.ToInt32(obj["CurrentBrightness"]);
                    }
                }
                _wmiBacklightUnsupported = true;
            }
            catch
            {
                _wmiBacklightUnsupported = true;
            }
        }

        // 2. Fall back to desktop monitor DDC/CI (dxva2.dll)
        if (TryGetDdcBrightness(out int ddcPercent))
        {
            IsBrightnessSupported = true;
            return ddcPercent;
        }

        IsBrightnessSupported = false;
        return 80;
    }


    private ulong _prevIdleTime;
    private ulong _prevKernelTime;
    private ulong _prevUserTime;
    private bool _hasPrevTimes;

    public SystemMetrics GetSystemMetrics()
    {
        int cpu = 0;
        int ram = 0;
        try
        {
            var mem = new Win32InteropHelper.MEMORYSTATUSEX
            {
                dwLength = (uint)Marshal.SizeOf<Win32InteropHelper.MEMORYSTATUSEX>()
            };
            if (Win32InteropHelper.GlobalMemoryStatusEx(ref mem))
            {
                ram = (int)Math.Clamp(mem.dwMemoryLoad, 0, 100);
            }

            if (Win32InteropHelper.GetSystemTimes(out var idle, out var kernel, out var user))
            {
                ulong i = idle.ToUInt64();
                ulong k = kernel.ToUInt64();
                ulong u = user.ToUInt64();
                lock (_cpuSync)
                {
                    if (_hasPrevTimes && i >= _prevIdleTime && k >= _prevKernelTime && u >= _prevUserTime)
                    {
                        ulong di = i - _prevIdleTime;
                        ulong dk = k - _prevKernelTime;
                        ulong du = u - _prevUserTime;
                        ulong total = dk + du;
                        if (total > 0 && total >= di)
                        {
                            cpu = (int)Math.Clamp(Math.Round(((total - di) * 100.0) / total), 0, 100);
                        }
                    }
                    _prevIdleTime = i;
                    _prevKernelTime = k;
                    _prevUserTime = u;
                    _hasPrevTimes = true;
                }
            }
        }
        catch { }

        return new SystemMetrics(cpu, ram);
    }

    public IReadOnlyList<AudioOutputDevice> GetAudioOutputDevices()
    {
        var list = new List<AudioOutputDevice>();
        IMMDeviceEnumerator? enumerator = null;
        IMMDeviceCollection? col = null;
        try
        {
            var enumType = Type.GetTypeFromCLSID(ClsidMMDeviceEnumerator);
            if (enumType is null) return list;
            enumerator = Activator.CreateInstance(enumType) as IMMDeviceEnumerator;
            if (enumerator is null) return list;

            string? defaultId = null;
            IMMDevice? defDev = null;
            try
            {
                if (enumerator.GetDefaultAudioEndpoint(0, 0, out defDev) == 0 && defDev is not null)
                {
                    if (defDev.GetId(out string id) == 0) defaultId = id;
                }
            }
            catch { }
            finally
            {
                if (defDev is not null) Marshal.ReleaseComObject(defDev);
            }

            if (enumerator.EnumAudioEndpoints(0, 1, out col) == 0 && col is not null)
            {
                if (col.GetCount(out uint count) == 0)
                {
                    for (uint i = 0; i < count; i++)
                    {
                        if (col.Item(i, out var dev) != 0 || dev is null) continue;
                        try
                        {
                            if (dev.GetId(out string id) != 0 || string.IsNullOrWhiteSpace(id)) continue;
                            string name = TryReadDeviceFriendlyName(dev) ?? "Audio Output";
                            list.Add(new AudioOutputDevice(id, name, string.Equals(id, defaultId, StringComparison.OrdinalIgnoreCase)));
                        }
                        catch { }
                        finally
                        {
                            Marshal.ReleaseComObject(dev);
                        }
                    }
                }
            }
        }
        catch { }
        finally
        {
            if (col is not null) Marshal.ReleaseComObject(col);
            if (enumerator is not null) Marshal.ReleaseComObject(enumerator);
        }
        return list;
    }

    public bool SetDefaultAudioOutputDevice(string deviceId)
    {
        if (string.IsNullOrWhiteSpace(deviceId)) return false;
        object? obj = null;
        try
        {
            var policyType = Type.GetTypeFromCLSID(new Guid("870af99c-171d-4f9e-af0d-e63df40c2bc9"));
            if (policyType is null) return false;
            obj = Activator.CreateInstance(policyType);
            if (obj is null) return false;

            if (obj is IPolicyConfig policyWin10)
            {
                int hrConsole = policyWin10.SetDefaultEndpoint(deviceId, 0);
                _ = policyWin10.SetDefaultEndpoint(deviceId, 1);
                _ = policyWin10.SetDefaultEndpoint(deviceId, 2);
                return hrConsole == 0;
            }
            if (obj is IPolicyConfigVista policyVista)
            {
                int hrConsole = policyVista.SetDefaultEndpoint(deviceId, 0);
                _ = policyVista.SetDefaultEndpoint(deviceId, 1);
                _ = policyVista.SetDefaultEndpoint(deviceId, 2);
                return hrConsole == 0;
            }
        }
        catch { }
        finally
        {
            if (obj is not null)
            {
                try { Marshal.ReleaseComObject(obj); } catch { }
            }
        }
        return false;
    }

    [DllImport("ole32.dll")]
    private static extern int PropVariantClear(ref PROPVARIANT pvar);

    private static string? TryReadDeviceFriendlyName(IMMDevice dev)
    {
        IPropertyStore? store = null;
        try
        {
            if (dev.OpenPropertyStore(0, out store) == 0 && store is not null)
            {
                // PKEY_Device_FriendlyName = {a45c254e-df1c-4efd-8020-67d146a850e0}, pid 14
                var key = new PROPERTYKEY { fmtid = new Guid("a45c254e-df1c-4efd-8020-67d146a850e0"), pid = 14 };
                if (store.GetValue(ref key, out var pv) == 0)
                {
                    try
                    {
                        if (pv.vt == 31 && pv.pwszVal != IntPtr.Zero)
                        {
                            return Marshal.PtrToStringUni(pv.pwszVal);
                        }
                    }
                    finally
                    {
                        _ = PropVariantClear(ref pv);
                    }
                }
            }
        }
        catch { }
        finally
        {
            if (store is not null) Marshal.ReleaseComObject(store);
        }
        return null;
    }

    public bool SetBrightnessPercent(int percent)
    {
        int clamped = Math.Clamp(percent, 0, 100);
        if (!_wmiBacklightUnsupported)
        try
        {
            byte target = (byte)clamped;
            using var searcher = new ManagementObjectSearcher(@"root\WMI", "SELECT * FROM WmiMonitorBrightnessMethods");
            using var results = searcher.Get();
            foreach (ManagementObject obj in results)
            {
                using (obj)
                {
                    obj.InvokeMethod("WmiSetBrightness", new object[] { 1u, target });
                    IsBrightnessSupported = true;
                    return true;
                }
            }
        }
        catch { }

        if (TrySetDdcBrightness(clamped))
        {
            IsBrightnessSupported = true;
            return true;
        }

        IsBrightnessSupported = false;
        return false;
    }

    private static bool TryGetDdcBrightness(out int percent)
    {
        percent = 80;
        try
        {
            IntPtr hMon = MonitorFromPoint(new Win32InteropHelper.POINT { X = 0, Y = 0 }, Win32InteropHelper.MONITOR_DEFAULTTOPRIMARY);
            if (hMon == IntPtr.Zero) return false;
            if (!GetNumberOfPhysicalMonitorsFromHMONITOR(hMon, out uint count) || count == 0) return false;

            var monitors = new PHYSICAL_MONITOR[count];
            if (!GetPhysicalMonitorsFromHMONITOR(hMon, count, monitors)) return false;
            try
            {
                foreach (var m in monitors)
                {
                    if (m.hPhysicalMonitor != IntPtr.Zero &&
                        GetMonitorBrightness(m.hPhysicalMonitor, out uint min, out uint cur, out uint max) &&
                        max > min)
                    {
                        percent = (int)Math.Clamp(Math.Round(((cur - min) * 100.0) / (max - min)), 0, 100);
                        return true;
                    }
                }
            }
            finally
            {
                _ = DestroyPhysicalMonitors(count, monitors);
            }
        }
        catch { }
        return false;
    }

    private static bool TrySetDdcBrightness(int percent)
    {
        try
        {
            IntPtr hMon = MonitorFromPoint(new Win32InteropHelper.POINT { X = 0, Y = 0 }, Win32InteropHelper.MONITOR_DEFAULTTOPRIMARY);
            if (hMon == IntPtr.Zero) return false;
            if (!GetNumberOfPhysicalMonitorsFromHMONITOR(hMon, out uint count) || count == 0) return false;

            var monitors = new PHYSICAL_MONITOR[count];
            if (!GetPhysicalMonitorsFromHMONITOR(hMon, count, monitors)) return false;
            try
            {
                bool anyOk = false;
                foreach (var m in monitors)
                {
                    if (m.hPhysicalMonitor != IntPtr.Zero &&
                        GetMonitorBrightness(m.hPhysicalMonitor, out uint min, out _, out uint max) &&
                        max > min)
                    {
                        uint target = min + (uint)Math.Round(((max - min) * Math.Clamp(percent, 0, 100)) / 100.0);
                        if (SetMonitorBrightness(m.hPhysicalMonitor, target)) anyOk = true;
                    }
                }
                return anyOk;
            }
            finally
            {
                _ = DestroyPhysicalMonitors(count, monitors);
            }
        }
        catch { }
        return false;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct PHYSICAL_MONITOR
    {
        public IntPtr hPhysicalMonitor;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string szPhysicalMonitorDescription;
    }

    private static readonly Guid PowerSchemeBalanced = new("381b4222-f694-41f0-9685-ff5bb260df2e");
    private static readonly Guid PowerSchemeHighPerf = new("8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c");
    private static readonly Guid PowerSchemePowerSaver = new("a1841308-3541-4fab-bc81-f71556f20b4a");

    [StructLayout(LayoutKind.Sequential)]
    private struct CURSOR_POINT { public int X; public int Y; }

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out CURSOR_POINT lpPoint);

    [DllImport("user32.dll")]
    private static extern IntPtr GetDC(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);

    [DllImport("gdi32.dll")]
    private static extern uint GetPixel(IntPtr hdc, int nXPos, int nYPos);

    public (bool Ok, string Hex, string Message) SampleCursorColorHex()
    {
        IntPtr hdc = IntPtr.Zero;
        try
        {
            if (!GetCursorPos(out var pt))
                return (false, string.Empty, "Could not read cursor position");
            hdc = GetDC(IntPtr.Zero);
            if (hdc == IntPtr.Zero)
                return (false, string.Empty, "Could not acquire desktop DC");
            uint pixel = GetPixel(hdc, pt.X, pt.Y);
            if (pixel == 0xFFFFFFFF)
                return (false, string.Empty, "Pixel outside display bounds");
            byte r = (byte)(pixel & 0xFF);
            byte g = (byte)((pixel >> 8) & 0xFF);
            byte b = (byte)((pixel >> 16) & 0xFF);
            string hex = $"#{r:X2}{g:X2}{b:X2}";
            return (true, hex, $"{hex} · rgb({r}, {g}, {b}) at ({pt.X}, {pt.Y})");
        }
        catch (Exception ex)
        {
            return (false, string.Empty, $"Color picker failed: {ex.Message}");
        }
        finally
        {
            if (hdc != IntPtr.Zero) ReleaseDC(IntPtr.Zero, hdc);
        }
    }

    public (bool Ok, string Message) SetPowerPlan(string plan)
    {
        try
        {
            (Guid guid, string label) = (plan ?? string.Empty).Trim().ToLowerInvariant() switch
            {
                "high" or "performance" or "high performance" => (PowerSchemeHighPerf, "High Performance"),
                "saver" or "power saver" or "eco" => (PowerSchemePowerSaver, "Power Saver"),
                _ => (PowerSchemeBalanced, "Balanced")
            };
            int res = PowerSetActiveScheme(IntPtr.Zero, ref guid);
            return res == 0
                ? (true, $"Power Plan: {label}")
                : (false, $"Power plan unavailable (0x{res:X})");
        }
        catch (Exception ex)
        {
            return (false, $"Power plan failed: {ex.Message}");
        }
    }

    public (bool Ok, bool IsDark) ToggleWindowsDarkMode()
    {
        try
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(
                @"SOFTWARE\Microsoft\Windows\CurrentVersion\Themes\Personalize", writable: true);
            if (key is null) return (false, true);
            int cur = key.GetValue("AppsUseLightTheme") is int v ? v : 0;
            int next = cur == 0 ? 1 : 0;
            key.SetValue("AppsUseLightTheme", next, Microsoft.Win32.RegistryValueKind.DWord);
            key.SetValue("SystemUsesLightTheme", next, Microsoft.Win32.RegistryValueKind.DWord);
            return (true, next == 0);
        }
        catch
        {
            return (false, true);
        }
    }

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromPoint(Win32InteropHelper.POINT pt, uint dwFlags);

    [DllImport("dxva2.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNumberOfPhysicalMonitorsFromHMONITOR(IntPtr hMonitor, out uint pdwNumberOfPhysicalMonitors);

    [DllImport("dxva2.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetPhysicalMonitorsFromHMONITOR(IntPtr hMonitor, uint dwPhysicalMonitorArraySize, [Out] PHYSICAL_MONITOR[] pPhysicalMonitorArray);

    [DllImport("dxva2.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorBrightness(IntPtr hMonitor, out uint pdwMinimumBrightness, out uint pdwCurrentBrightness, out uint pdwMaximumBrightness);

    [DllImport("dxva2.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetMonitorBrightness(IntPtr hMonitor, uint dwNewBrightness);

    [DllImport("dxva2.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyPhysicalMonitors(uint dwPhysicalMonitorArraySize, [In] PHYSICAL_MONITOR[] pPhysicalMonitorArray);

    private static IAudioEndpointVolume? GetEndpointVolume()
    {
        IMMDeviceEnumerator? enumerator = null;
        IMMDevice? device = null;
        try
        {
            Type? type = Type.GetTypeFromCLSID(ClsidMMDeviceEnumerator);
            if (type is null) return null;
            enumerator = Activator.CreateInstance(type) as IMMDeviceEnumerator;
            if (enumerator is null) return null;
            if (enumerator.GetDefaultAudioEndpoint(0, 1, out device) != 0 || device is null) return null;
            Guid iid = IidIAudioEndpointVolume;
            int hr = device.Activate(ref iid, 23, IntPtr.Zero, out object obj);
            if (hr != 0)
            {
                if (obj is not null && Marshal.IsComObject(obj)) Marshal.ReleaseComObject(obj);
                return null;
            }
            if (obj is IAudioEndpointVolume endpoint) return endpoint;
            if (obj is not null && Marshal.IsComObject(obj)) Marshal.ReleaseComObject(obj);
            return null;
        }
        catch { return null; }
        finally
        {
            if (device is not null) Marshal.ReleaseComObject(device);
            if (enumerator is not null) Marshal.ReleaseComObject(enumerator);
        }
    }

    public string? GetPrimaryLocalIpAddress()
    {
        try
        {
            string? fallback = null;
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up) continue;
                if (nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;

                var props = nic.GetIPProperties();
                bool hasGateway = props.GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork);
                foreach (var uni in props.UnicastAddresses)
                {
                    if (uni.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                    string ip = uni.Address.ToString();
                    if (ip.StartsWith("169.254.", StringComparison.Ordinal)) continue;
                    if (hasGateway) return ip;
                    fallback ??= ip;
                }
            }
            return fallback;
        }
        catch
        {
            return null;
        }
    }

    public bool ToggleWindowsAppTheme()
    {
        try
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", writable: true);
            if (key is null) return false;
            int current = Convert.ToInt32(key.GetValue("AppsUseLightTheme", 0));
            int next = current == 0 ? 1 : 0;
            key.SetValue("AppsUseLightTheme", next, Microsoft.Win32.RegistryValueKind.DWord);
            key.SetValue("SystemUsesLightTheme", next, Microsoft.Win32.RegistryValueKind.DWord);
            _ = SendMessageTimeoutW(new IntPtr(0xFFFF), 0x001A, IntPtr.Zero, "ImmersiveColorSet", 0x0002, 1000, out _);
            return next == 1;
        }
        catch
        {
            return false;
        }
    }

    public void RestartExplorer()
    {
        try
        {
            var procs = Process.GetProcessesByName("explorer");
            foreach (var p in procs)
            {
                try
                {
                    p.Kill();
                    p.WaitForExit(3000);
                }
                catch { }
                finally { p.Dispose(); }
            }

            Thread.Sleep(400);
            var after = Process.GetProcessesByName("explorer");
            bool running = after.Length > 0;
            foreach (var p in after) p.Dispose();
            if (!running)
            {
                using var _ = Process.Start(new ProcessStartInfo("explorer.exe") { UseShellExecute = true });
            }
        }
        catch { }
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr SendMessageTimeoutW(
        IntPtr hWnd, uint Msg, IntPtr wParam, string lParam, uint fuFlags, uint uTimeout, out IntPtr lpdwResult);

    [ComImport]
    [Guid("A95664D2-9614-4F35-A746-DE8DB63617E6")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceEnumerator
    {
        [PreserveSig] int EnumAudioEndpoints(int dataFlow, int dwStateMask, out IMMDeviceCollection ppDevices);
        [PreserveSig] int GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice ppDevice);
    }

    [ComImport]
    [Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceCollection
    {
        [PreserveSig] int GetCount(out uint pcDevices);
        [PreserveSig] int Item(uint nDevice, out IMMDevice ppDevice);
    }

    [ComImport]
    [Guid("D666063F-1587-4E43-81F1-B948E807363F")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDevice
    {
        [PreserveSig] int Activate(ref Guid iid, int dwClsCtx, IntPtr pActivationParams, [MarshalAs(UnmanagedType.IUnknown)] out object ppInterface);
        [PreserveSig] int OpenPropertyStore(int stgmAccess, out IPropertyStore ppProperties);
        [PreserveSig] int GetId([MarshalAs(UnmanagedType.LPWStr)] out string ppstrId);
        [PreserveSig] int GetState(out uint pdwState);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PROPERTYKEY
    {
        public Guid fmtid;
        public uint pid;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PROPVARIANT
    {
        public ushort vt;
        public ushort wReserved1;
        public ushort wReserved2;
        public ushort wReserved3;
        public IntPtr pwszVal;
        public IntPtr extra;
    }

    [ComImport]
    [Guid("886d8eeb-8cf2-4446-8d02-cdba1dbdcf99")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPropertyStore
    {
        [PreserveSig] int GetCount(out uint cProps);
        [PreserveSig] int GetAt(uint iProp, out PROPERTYKEY pkey);
        [PreserveSig] int GetValue(ref PROPERTYKEY key, out PROPVARIANT pv);
    }

    // Windows 7/10/11 IPolicyConfig (exact vtable order with ResetDeviceFormat at slot 5)
    [ComImport]
    [Guid("f8679f50-850a-41cf-9c72-430f290290c8")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPolicyConfig
    {
        [PreserveSig] int GetMixFormat([MarshalAs(UnmanagedType.LPWStr)] string pszDeviceName, IntPtr ppFormat);
        [PreserveSig] int GetDeviceFormat([MarshalAs(UnmanagedType.LPWStr)] string pszDeviceName, int bDefault, IntPtr ppFormat);
        [PreserveSig] int ResetDeviceFormat([MarshalAs(UnmanagedType.LPWStr)] string pszDeviceName);
        [PreserveSig] int SetDeviceFormat([MarshalAs(UnmanagedType.LPWStr)] string pszDeviceName, IntPtr pEndpointFormat, IntPtr mixFormat);
        [PreserveSig] int GetProcessingPeriod([MarshalAs(UnmanagedType.LPWStr)] string pszDeviceName, int bDefault, IntPtr pmftDefaultPeriod, IntPtr pmftMinimumPeriod);
        [PreserveSig] int SetProcessingPeriod([MarshalAs(UnmanagedType.LPWStr)] string pszDeviceName, IntPtr pmftPeriod);
        [PreserveSig] int GetShareMode([MarshalAs(UnmanagedType.LPWStr)] string pszDeviceName, IntPtr pMode);
        [PreserveSig] int SetShareMode([MarshalAs(UnmanagedType.LPWStr)] string pszDeviceName, IntPtr mode);
        [PreserveSig] int GetPropertyValue([MarshalAs(UnmanagedType.LPWStr)] string pszDeviceName, int bFxStore, IntPtr key, IntPtr pv);
        [PreserveSig] int SetPropertyValue([MarshalAs(UnmanagedType.LPWStr)] string pszDeviceName, int bFxStore, IntPtr key, IntPtr pv);
        [PreserveSig] int SetDefaultEndpoint([MarshalAs(UnmanagedType.LPWStr)] string pszDeviceName, int role);
        [PreserveSig] int SetEndpointVisibility([MarshalAs(UnmanagedType.LPWStr)] string pszDeviceName, int bVisible);
    }

    // Vista fallback IPolicyConfigVista (no ResetDeviceFormat slot)
    [ComImport]
    [Guid("568b9108-44bf-40b4-9006-86afe5b5a620")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPolicyConfigVista
    {
        [PreserveSig] int GetMixFormat([MarshalAs(UnmanagedType.LPWStr)] string pszDeviceName, IntPtr ppFormat);
        [PreserveSig] int GetDeviceFormat([MarshalAs(UnmanagedType.LPWStr)] string pszDeviceName, int bDefault, IntPtr ppFormat);
        [PreserveSig] int SetDeviceFormat([MarshalAs(UnmanagedType.LPWStr)] string pszDeviceName, IntPtr pEndpointFormat, IntPtr mixFormat);
        [PreserveSig] int GetProcessingPeriod([MarshalAs(UnmanagedType.LPWStr)] string pszDeviceName, int bDefault, IntPtr pmftDefaultPeriod, IntPtr pmftMinimumPeriod);
        [PreserveSig] int SetProcessingPeriod([MarshalAs(UnmanagedType.LPWStr)] string pszDeviceName, IntPtr pmftPeriod);
        [PreserveSig] int GetShareMode([MarshalAs(UnmanagedType.LPWStr)] string pszDeviceName, IntPtr pMode);
        [PreserveSig] int SetShareMode([MarshalAs(UnmanagedType.LPWStr)] string pszDeviceName, IntPtr mode);
        [PreserveSig] int GetPropertyValue([MarshalAs(UnmanagedType.LPWStr)] string pszDeviceName, int bFxStore, IntPtr key, IntPtr pv);
        [PreserveSig] int SetPropertyValue([MarshalAs(UnmanagedType.LPWStr)] string pszDeviceName, int bFxStore, IntPtr key, IntPtr pv);
        [PreserveSig] int SetDefaultEndpoint([MarshalAs(UnmanagedType.LPWStr)] string pszDeviceName, int role);
        [PreserveSig] int SetEndpointVisibility([MarshalAs(UnmanagedType.LPWStr)] string pszDeviceName, int bVisible);
    }

    [ComImport]
    [Guid("5CDF2C82-841E-4546-9722-0CF74078229A")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioEndpointVolume
    {
        [PreserveSig] int RegisterControlChangeNotify(IntPtr pNotify);
        [PreserveSig] int UnregisterControlChangeNotify(IntPtr pNotify);
        [PreserveSig] int GetChannelCount(out uint pnChannelCount);
        [PreserveSig] int SetMasterVolumeLevel(float fLevelDB, ref Guid pguidEventContext);
        [PreserveSig] int SetMasterVolumeLevelScalar(float fLevel, ref Guid pguidEventContext);
        [PreserveSig] int GetMasterVolumeLevel(out float pfLevelDB);
        [PreserveSig] int GetMasterVolumeLevelScalar(out float pfLevel);
        [PreserveSig] int SetChannelVolumeLevel(uint nChannel, float fLevelDB, ref Guid pguidEventContext);
        [PreserveSig] int SetChannelVolumeLevelScalar(uint nChannel, float fLevel, ref Guid pguidEventContext);
        [PreserveSig] int GetChannelVolumeLevel(uint nChannel, out float pfLevelDB);
        [PreserveSig] int GetChannelVolumeLevelScalar(uint nChannel, out float pfLevel);
        [PreserveSig] int SetMute([MarshalAs(UnmanagedType.Bool)] bool bMute, ref Guid pguidEventContext);
        [PreserveSig] int GetMute([MarshalAs(UnmanagedType.Bool)] out bool pbMute);
    }
}
