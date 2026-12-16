using System.Diagnostics;
using System.Management;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Text;
using Nectar.WinUI.Interop;
using Windows.Devices.Radios;

namespace Nectar.WinUI.Services;

public sealed record BatteryInfo(bool HasBattery, int Percent, bool IsCharging);

public sealed class SystemControlService
{
    private const string RunSubKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string StartupValueName = "NectarWinUI";

    private static readonly Guid ClsidMMDeviceEnumerator = new("BCDE0395-E52F-467C-8E3D-C4579291692E");
    private static readonly Guid IidIAudioEndpointVolume = new("5CDF2C82-841E-4546-9722-0CF74078229A");

    public bool IsBrightnessSupported { get; private set; } = true;

    public bool IsNetworkAvailable() => NetworkInterface.GetIsNetworkAvailable();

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
        }
        catch { }
        IsBrightnessSupported = false;
        return 80;
    }

    public bool SetBrightnessPercent(int percent)
    {
        try
        {
            byte target = (byte)Math.Clamp(percent, 0, 100);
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
        IsBrightnessSupported = false;
        return false;
    }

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
            enumerator.GetDefaultAudioEndpoint(0, 1, out device);
            if (device is null) return null;
            Guid iid = IidIAudioEndpointVolume;
            device.Activate(ref iid, 23, IntPtr.Zero, out object obj);
            return obj as IAudioEndpointVolume;
        }
        catch { return null; }
        finally
        {
            if (device is not null) Marshal.ReleaseComObject(device);
            if (enumerator is not null) Marshal.ReleaseComObject(enumerator);
        }
    }

    [ComImport]
    [Guid("A95664D2-9614-4F35-A746-DE8DB63617E6")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceEnumerator
    {
        int EnumAudioEndpoints(int dataFlow, int dwStateMask, out IntPtr ppDevices);
        int GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice ppDevice);
    }

    [ComImport]
    [Guid("D666063F-1587-4E43-81F1-B948E807363F")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDevice
    {
        int Activate(ref Guid iid, int dwClsCtx, IntPtr pActivationParams, [MarshalAs(UnmanagedType.IUnknown)] out object ppInterface);
    }

    [ComImport]
    [Guid("5CDF2C82-841E-4546-9722-0CF74078229A")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioEndpointVolume
    {
        int RegisterControlChangeNotify(IntPtr pNotify);
        int UnregisterControlChangeNotify(IntPtr pNotify);
        int GetChannelCount(out uint pnChannelCount);
        int SetMasterVolumeLevel(float fLevelDB, ref Guid pguidEventContext);
        int SetMasterVolumeLevelScalar(float fLevel, ref Guid pguidEventContext);
        int GetMasterVolumeLevel(out float pfLevelDB);
        int GetMasterVolumeLevelScalar(out float pfLevel);
        int SetChannelVolumeLevel(uint nChannel, float fLevelDB, ref Guid pguidEventContext);
        int SetChannelVolumeLevelScalar(uint nChannel, float fLevel, ref Guid pguidEventContext);
        int GetChannelVolumeLevel(uint nChannel, out float pfLevelDB);
        int GetChannelVolumeLevelScalar(uint nChannel, out float pfLevel);
        int SetMute([MarshalAs(UnmanagedType.Bool)] bool bMute, ref Guid pguidEventContext);
        int GetMute([MarshalAs(UnmanagedType.Bool)] out bool pbMute);
    }
}
