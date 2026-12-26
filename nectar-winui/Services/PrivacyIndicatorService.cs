using System.Runtime.InteropServices;
using Microsoft.Win32;
using Nectar.WinUI.Interop;

namespace Nectar.WinUI.Services;

public sealed record PrivacyIndicatorState(bool MicActive, string? MicApp, bool CamActive, string? CamApp);

/// <summary>
/// Event-driven macOS-style Microphone (orange) and Camera (green) active-use detector.
/// Uses kernel RegNotifyChangeKeyValue + WaitForMultipleObjects with ZERO polling timers,
/// 0% idle CPU, and 0 B/s idle disk I/O.
/// </summary>
public sealed class PrivacyIndicatorService : IDisposable
{
    private const string MicSubKey = @"Software\Microsoft\Windows\CurrentVersion\CapabilityAccessManager\ConsentStore\microphone";
    private const string CamSubKey = @"Software\Microsoft\Windows\CurrentVersion\CapabilityAccessManager\ConsentStore\webcam";

    private readonly ManualResetEvent _stopEvent = new(false);
    private Thread? _watchThread;
    private volatile bool _disposed;

    public PrivacyIndicatorState Current { get; private set; } = new(false, null, false, null);
    public event EventHandler<PrivacyIndicatorState>? StateChanged;

    public void Initialize()
    {
        if (_watchThread is not null || _disposed) return;

        // Initial snapshot off UI thread + start kernel-blocking registry watcher
        _watchThread = new Thread(WatchLoop)
        {
            Name = "Nectar.PrivacyWatcher",
            IsBackground = true
        };
        _watchThread.Start();
    }

    private void WatchLoop()
    {
        RefreshAndNotify();

        IntPtr hMicKey = IntPtr.Zero;
        IntPtr hCamKey = IntPtr.Zero;
        using var micEvent = new AutoResetEvent(false);
        using var camEvent = new AutoResetEvent(false);

        try
        {
            _ = RegOpenKeyExW(HKEY_CURRENT_USER, MicSubKey, 0, KEY_NOTIFY | KEY_READ, out hMicKey);
            _ = RegOpenKeyExW(HKEY_CURRENT_USER, CamSubKey, 0, KEY_NOTIFY | KEY_READ, out hCamKey);

            var waitHandles = new WaitHandle[] { _stopEvent, micEvent, camEvent };

            while (!_disposed)
            {
                bool armedAny = false;
                if (hMicKey != IntPtr.Zero)
                {
                    int rc = RegNotifyChangeKeyValue(
                        hMicKey,
                        bWatchSubtree: true,
                        dwNotifyFilter: REG_NOTIFY_CHANGE_LAST_SET | REG_NOTIFY_CHANGE_NAME,
                        hEvent: micEvent.SafeWaitHandle.DangerousGetHandle(),
                        fAsynchronous: true);
                    if (rc == 0) armedAny = true;
                }

                if (hCamKey != IntPtr.Zero)
                {
                    int rc = RegNotifyChangeKeyValue(
                        hCamKey,
                        bWatchSubtree: true,
                        dwNotifyFilter: REG_NOTIFY_CHANGE_LAST_SET | REG_NOTIFY_CHANGE_NAME,
                        hEvent: camEvent.SafeWaitHandle.DangerousGetHandle(),
                        fAsynchronous: true);
                    if (rc == 0) armedAny = true;
                }

                if (!armedAny)
                {
                    // Registry keys unavailable on this host; sleep until shutdown (zero CPU)
                    _stopEvent.WaitOne();
                    break;
                }

                int signaled = WaitHandle.WaitAny(waitHandles);
                if (signaled == 0 || _disposed) break; // _stopEvent

                // Short coalesce so rapid open/close bursts produce 1 clean update
                if (_stopEvent.WaitOne(120)) break;
                RefreshAndNotify();
            }
        }
        catch (Exception ex)
        {
            Win32InteropHelper.Log($"PrivacyIndicatorService.WatchLoop error: {ex.Message}");
        }
        finally
        {
            if (hMicKey != IntPtr.Zero) _ = RegCloseKey(hMicKey);
            if (hCamKey != IntPtr.Zero) _ = RegCloseKey(hCamKey);
        }
    }

    private void RefreshAndNotify()
    {
        try
        {
            string? micApp = FindActiveConsentApp(MicSubKey);
            string? camApp = FindActiveConsentApp(CamSubKey);
            var next = new PrivacyIndicatorState(micApp is not null, micApp, camApp is not null, camApp);
            if (next != Current)
            {
                Current = next;
                StateChanged?.Invoke(this, next);
            }
        }
        catch { }
    }

    private static string? FindActiveConsentApp(string rootSubKey)
    {
        using var root = Registry.CurrentUser.OpenSubKey(rootSubKey);
        if (root is null) return null;

        // 1. Direct UWP/MSIX app subkeys
        foreach (string subName in root.GetSubKeyNames())
        {
            if (subName.Equals("NonPackaged", StringComparison.OrdinalIgnoreCase)) continue;
            using var sub = root.OpenSubKey(subName);
            if (IsActiveConsentEntry(sub))
            {
                return FormatAppDisplayName(subName, isNonPackaged: false);
            }
        }

        // 2. Classic Win32 / NonPackaged apps (Discord, OBS, Chrome, Zoom, etc.)
        using var nonPackaged = root.OpenSubKey("NonPackaged");
        if (nonPackaged is not null)
        {
            foreach (string subName in nonPackaged.GetSubKeyNames())
            {
                using var sub = nonPackaged.OpenSubKey(subName);
                if (IsActiveConsentEntry(sub))
                {
                    return FormatAppDisplayName(subName, isNonPackaged: true);
                }
            }
        }

        return null;
    }

    private static bool IsActiveConsentEntry(RegistryKey? key)
    {
        if (key is null) return false;
        object? startObj = key.GetValue("LastUsedTimeStart");
        object? stopObj = key.GetValue("LastUsedTimeStop");
        if (startObj is long start && stopObj is long stop)
        {
            return start > 0 && stop == 0;
        }
        return false;
    }

    public static string FormatAppDisplayName(string rawSubKeyName, bool isNonPackaged)
    {
        if (string.IsNullOrWhiteSpace(rawSubKeyName)) return "App";

        if (isNonPackaged)
        {
            // NonPackaged uses '#' as path separator (e.g. C:#Users#...#Discord.exe)
            string normalized = rawSubKeyName.Replace('#', '\\');
            string file = Path.GetFileNameWithoutExtension(normalized);
            return string.IsNullOrWhiteSpace(file) ? "Desktop App" : file;
        }

        // Packaged UWP name like "Microsoft.WindowsSoundRecorder_8wekyb3d8bbwe"
        int underscore = rawSubKeyName.IndexOf('_');
        string head = underscore > 0 ? rawSubKeyName[..underscore] : rawSubKeyName;
        int lastDot = head.LastIndexOf('.');
        return lastDot >= 0 && lastDot < head.Length - 1 ? head[(lastDot + 1)..] : head;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _stopEvent.Set(); } catch { }
        bool exited = true;
        try { exited = _watchThread is null || _watchThread.Join(500); } catch { exited = false; }
        if (exited)
        {
            _stopEvent.Dispose();
        }
    }

    private static readonly IntPtr HKEY_CURRENT_USER = new(unchecked((int)0x80000001));
    private const int KEY_READ = 0x20019;
    private const int KEY_NOTIFY = 0x0010;
    private const uint REG_NOTIFY_CHANGE_NAME = 0x00000001;
    private const uint REG_NOTIFY_CHANGE_LAST_SET = 0x00000004;

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int RegOpenKeyExW(IntPtr hKey, string lpSubKey, uint ulOptions, int samDesired, out IntPtr phkResult);

    [DllImport("advapi32.dll")]
    private static extern int RegNotifyChangeKeyValue(IntPtr hKey, bool bWatchSubtree, uint dwNotifyFilter, IntPtr hEvent, bool fAsynchronous);

    [DllImport("advapi32.dll")]
    private static extern int RegCloseKey(IntPtr hKey);
}
