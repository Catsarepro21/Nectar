using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Win32;
using Nectar.WinUI.Interop;
using Windows.UI.Notifications;
using Windows.UI.Notifications.Management;

namespace Nectar.WinUI.Services;

public sealed record ToastItem(
    uint Id,
    string AppName,
    string AppUserModelId,
    string Title,
    string Body,
    DateTimeOffset CreationTime);

public sealed class NotificationService : IDisposable
{
    private const string PushNotifSubkey = @"Software\Microsoft\Windows\CurrentVersion\PushNotifications";
    private const string PushToastValueName = "ToastEnabled";
    private const string ToastSettingsSubkey = @"Software\Microsoft\Windows\CurrentVersion\Notifications\Settings";
    private const string GlobalToastsValueName = "NOC_GLOBAL_SETTING_TOASTS_ENABLED";
    private const nuint BlueBubblesCopyDataId = 0x42424E54;

    private readonly object _sync = new();
    private readonly HashSet<uint> _seenIds = [];
    private readonly Queue<uint> _seenOrder = new();
    private int _refreshInFlight;
    private readonly List<IntPtr> _cloakedToastHwnds = [];
    private UserNotificationListener? _listener;
    private bool _listenerWired;
    private bool _suppressNativeToasts;
    private int? _originalToastEnabledValue;
    private bool _modifiedRegistry;

    private Win32InteropHelper.WinEventDelegate? _toastShowProc;
    private GCHandle _toastShowPin;
    private IntPtr _toastShowHook = IntPtr.Zero;


    /// <summary>
    /// Extracts a 4-8 digit OTP / 2FA code from message/notification text while avoiding
    /// phone numbers, order numbers, hex colors, and calendar years. Strictly in-RAM.
    /// </summary>
    public static string? TryExtractOtpCode(string? text) => OtpCodeExtractor.TryExtract(text);

    public UserNotificationListenerAccessStatus AccessStatus { get; private set; } = UserNotificationListenerAccessStatus.Unspecified;
    public bool IsSupported => AccessStatus == UserNotificationListenerAccessStatus.Allowed;
    public bool SuppressNativeToasts => _suppressNativeToasts;
    public string StatusMessage { get; private set; } = "Notification access not granted";
    public IReadOnlyList<ToastItem> Items { get; private set; } = [];

    public event EventHandler? NotificationsChanged;
    public event EventHandler<ToastItem>? NewToastArrived;
    public event EventHandler<bool>? SuppressNativeToastsChanged;

    public async Task InitializeAsync()
    {
        try
        {
            _listener = UserNotificationListener.Current;
            AccessStatus = _listener.GetAccessStatus();

            if (AccessStatus == UserNotificationListenerAccessStatus.Allowed)
            {
                WireListener();
                StatusMessage = "Connected to Windows notifications";
                await RefreshAsync(raisePopupsForNew: false);
            }
            else
            {
                StatusMessage = AccessStatus == UserNotificationListenerAccessStatus.Denied
                    ? "Notification access denied — enable in Windows Privacy Settings"
                    : "Grant notification access to receive live alerts in the Notch";
                NotificationsChanged?.Invoke(this, EventArgs.Empty);
            }
        }
        catch
        {
            AccessStatus = UserNotificationListenerAccessStatus.Denied;
            StatusMessage = "Grant notification access or enable in Windows Privacy Settings";
            NotificationsChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    public async Task<UserNotificationListenerAccessStatus> RequestAccessAsync()
    {
        try
        {
            _listener ??= UserNotificationListener.Current;
            AccessStatus = await _listener.RequestAccessAsync();
            if (AccessStatus == UserNotificationListenerAccessStatus.Allowed)
            {
                WireListener();
                StatusMessage = "Connected to Windows notifications";
                await RefreshAsync(raisePopupsForNew: false);
            }
            else
            {
                StatusMessage = "Notification access denied — open Windows Privacy Settings";
                NotificationsChanged?.Invoke(this, EventArgs.Empty);
            }
        }
        catch
        {
            AccessStatus = UserNotificationListenerAccessStatus.Denied;
            StatusMessage = "Open Windows Privacy Settings to allow notification access";
            NotificationsChanged?.Invoke(this, EventArgs.Empty);
        }
        return AccessStatus;
    }

    public static void OpenPrivacySettings()
    {
        try
        {
            using var _ = Process.Start(new ProcessStartInfo("ms-settings:privacy-notifications") { UseShellExecute = true });
        }
        catch { }
    }

    private void WireListener()
    {
        if (_listener is null || _listenerWired) return;
        _listenerWired = true;
        _listener.NotificationChanged += OnNotificationChanged;
    }

    private void OnNotificationChanged(UserNotificationListener sender, UserNotificationChangedEventArgs args)
    {
        if (_suppressNativeToasts) CloakExistingNativeToasts();
        _ = RefreshAsync(raisePopupsForNew: true);
    }

    public async Task RefreshAsync(bool raisePopupsForNew = false)
    {
        if (_listener is null || !IsSupported) return;
        if (Interlocked.Exchange(ref _refreshInFlight, 1) != 0) return;
        try
        {
            var raw = await _listener.GetNotificationsAsync(NotificationKinds.Toast);
            var list = new List<ToastItem>();
            ToastItem? newestArrived = null;

            foreach (var n in raw.OrderByDescending(x => x.CreationTime).Take(16))
            {
                string appName = n.AppInfo?.DisplayInfo?.DisplayName ?? "Windows";
                string aumid = n.AppInfo?.AppUserModelId ?? string.Empty;
                var binding = n.Notification?.Visual?.GetBinding(KnownNotificationBindings.ToastGeneric);
                var texts = binding?.GetTextElements()?.Select(t => t.Text).Where(t => !string.IsNullOrWhiteSpace(t)).ToList() ?? [];
                string title = texts.Count > 0 ? texts[0] : appName;
                string body = texts.Count > 1 ? string.Join(" ", texts.Skip(1)) : string.Empty;
                var item = new ToastItem(n.Id, appName, aumid, title, body, n.CreationTime);
                list.Add(item);

                lock (_sync)
                {
                    if (_seenIds.Add(n.Id))
                    {
                        _seenOrder.Enqueue(n.Id);
                        while (_seenOrder.Count > 512)
                        {
                            _seenIds.Remove(_seenOrder.Dequeue());
                        }
                        if (raisePopupsForNew && newestArrived is null)
                        {
                            newestArrived = item;
                        }
                    }
                }
            }

            Items = list;
            NotificationsChanged?.Invoke(this, EventArgs.Empty);

            if (newestArrived is not null && !App.GamingMode.IsActive)
            {
                NewToastArrived?.Invoke(this, newestArrived);
            }
        }
        catch { }
        finally
        {
            Interlocked.Exchange(ref _refreshInFlight, 0);
        }
    }

    public void Dismiss(uint id)
    {
        try
        {
            if (_listener is not null && IsSupported)
            {
                _listener.RemoveNotification(id);
            }
            Items = Items.Where(i => i.Id != id).ToList();
            NotificationsChanged?.Invoke(this, EventArgs.Empty);
        }
        catch { }
    }

    public void ClearAll()
    {
        try
        {
            if (_listener is not null && IsSupported)
            {
                foreach (var item in Items.ToList())
                {
                    try { _listener.RemoveNotification(item.Id); } catch { }
                }
            }
            Items = [];
            NotificationsChanged?.Invoke(this, EventArgs.Empty);
        }
        catch { }
    }

    public void ActivateToast(ToastItem item)
    {
        try
        {
            // BlueBubbles WM_COPYDATA activation support (0x42424e54)
            bool isBlueBubbles = item.AppName.Contains("BlueBubbles", StringComparison.OrdinalIgnoreCase)
                                 || item.AppUserModelId.Contains("BlueBubbles", StringComparison.OrdinalIgnoreCase);
            if (isBlueBubbles && TryActivateBlueBubbles(chatGuid: string.Empty, messageGuid: string.Empty))
            {
                return;
            }

            if (!string.IsNullOrWhiteSpace(item.AppUserModelId))
            {
                Process.Start(new ProcessStartInfo("explorer.exe", $"shell:AppsFolder\\{item.AppUserModelId.Trim()}")
                {
                    UseShellExecute = true
                });
            }
        }
        catch { }
    }

    public static bool TryActivateBlueBubbles(string chatGuid, string messageGuid)
    {
        try
        {
            IntPtr bbHwnd = IntPtr.Zero;
            uint bbPid = 0;
            uint selfPid = (uint)Environment.ProcessId;

            Win32InteropHelper.EnumWindowsProc enumProc = (hwnd, lParam) =>
            {
                _ = Win32InteropHelper.GetWindowThreadProcessId(hwnd, out uint pid);
                if (pid == 0 || pid == selfPid) return true;

                var cls = new StringBuilder(128);
                _ = Win32InteropHelper.GetClassNameW(hwnd, cls, cls.Capacity);
                if (!cls.ToString().Equals("FLUTTER_RUNNER_WIN32_WINDOW", StringComparison.Ordinal))
                    return true;

                var title = new StringBuilder(128);
                _ = Win32InteropHelper.GetWindowTextW(hwnd, title, title.Capacity);
                string procName = Win32InteropHelper.GetWindowProcessName(hwnd);
                if (procName == "bluebubbles.exe" || title.ToString().Equals("BlueBubbles", StringComparison.OrdinalIgnoreCase))
                {
                    bbHwnd = hwnd;
                    bbPid = pid;
                    return false;
                }
                return true;
            };

            Win32InteropHelper.EnumWindows(enumProc, IntPtr.Zero);
            GC.KeepAlive(enumProc);

            if (bbHwnd == IntPtr.Zero) return false;
            if (bbPid != 0) _ = Win32InteropHelper.AllowSetForegroundWindow(bbPid);

            if (!string.IsNullOrWhiteSpace(chatGuid))
            {
                var payloadObj = new Dictionary<string, object>
                {
                    ["v"] = 1,
                    ["c"] = chatGuid.Trim(),
                    ["a"] = Array.Empty<object>()
                };
                if (!string.IsNullOrWhiteSpace(messageGuid))
                {
                    payloadObj["m"] = messageGuid.Trim();
                }

                string json = JsonSerializer.Serialize(payloadObj);
                string b64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(json))
                    .Replace('+', '-').Replace('/', '_').TrimEnd('=');
                string payload = $"dm:{b64}\0";
                byte[] utf16Bytes = Encoding.Unicode.GetBytes(payload);

                IntPtr unmanaged = Marshal.AllocHGlobal(utf16Bytes.Length);
                try
                {
                    Marshal.Copy(utf16Bytes, 0, unmanaged, utf16Bytes.Length);
                    var cds = new Win32InteropHelper.COPYDATASTRUCT
                    {
                        dwData = unchecked((IntPtr)(long)BlueBubblesCopyDataId),
                        cbData = utf16Bytes.Length,
                        lpData = unmanaged
                    };
                    IntPtr cdsPtr = Marshal.AllocHGlobal(Marshal.SizeOf<Win32InteropHelper.COPYDATASTRUCT>());
                    try
                    {
                        Marshal.StructureToPtr(cds, cdsPtr, false);
                        IntPtr sent = Win32InteropHelper.SendMessageTimeoutW(
                            bbHwnd,
                            Win32InteropHelper.WM_COPYDATA,
                            IntPtr.Zero,
                            cdsPtr,
                            Win32InteropHelper.SMTO_ABORTIFHUNG,
                            3000,
                            out _);
                        if (sent == IntPtr.Zero) return false;
                    }
                    finally
                    {
                        Marshal.FreeHGlobal(cdsPtr);
                    }
                }
                finally
                {
                    Marshal.FreeHGlobal(unmanaged);
                }
            }

            DockService.FocusWindow(bbHwnd);
            return true;
        }
        catch
        {
            return false;
        }
    }

    public void SetSuppressNativeToasts(bool enabled)
    {
        lock (_sync)
        {
            if (_suppressNativeToasts == enabled) return;
            _suppressNativeToasts = enabled;
        }

        if (enabled)
        {
            ApplyRegistryToastSuppression(true);
            InstallToastCloakHook();
            CloakExistingNativeToasts();
        }
        else
        {
            UninstallToastCloakHook();
            UncloakNativeToasts();
            ApplyRegistryToastSuppression(false);
        }

        SuppressNativeToastsChanged?.Invoke(this, enabled);
    }

    private void ApplyRegistryToastSuppression(bool suppress)
    {
        try
        {
            if (suppress)
            {
                using var pushKey = Registry.CurrentUser.CreateSubKey(PushNotifSubkey, writable: true);
                if (pushKey is not null)
                {
                    if (!_modifiedRegistry)
                    {
                        object? existing = pushKey.GetValue(PushToastValueName);
                        _originalToastEnabledValue = existing is int i ? i : 1;
                    }
                    pushKey.SetValue(PushToastValueName, 0, RegistryValueKind.DWord);
                    _modifiedRegistry = true;
                }

                // Keep NOC_GLOBAL_SETTING_TOASTS_ENABLED = 1 so UserNotificationListener keeps receiving toasts
                using var globalKey = Registry.CurrentUser.CreateSubKey(ToastSettingsSubkey, writable: true);
                globalKey?.SetValue(GlobalToastsValueName, 1, RegistryValueKind.DWord);
            }
            else if (_modifiedRegistry)
            {
                using var pushKey = Registry.CurrentUser.CreateSubKey(PushNotifSubkey, writable: true);
                pushKey?.SetValue(PushToastValueName, _originalToastEnabledValue ?? 1, RegistryValueKind.DWord);
                _modifiedRegistry = false;
            }
        }
        catch { }
    }

    private void InstallToastCloakHook()
    {
        if (_toastShowHook != IntPtr.Zero) return;
        try
        {
            _toastShowProc = OnToastWinEvent;
            if (!_toastShowPin.IsAllocated)
            {
                _toastShowPin = GCHandle.Alloc(_toastShowProc);
            }
            _toastShowHook = Win32InteropHelper.SetWinEventHook(
                Win32InteropHelper.EVENT_OBJECT_SHOW,
                Win32InteropHelper.EVENT_OBJECT_SHOW,
                IntPtr.Zero, _toastShowProc, 0, 0,
                Win32InteropHelper.WINEVENT_OUTOFCONTEXT | Win32InteropHelper.WINEVENT_SKIPOWNPROCESS);
            if (_toastShowHook == IntPtr.Zero && _toastShowPin.IsAllocated)
            {
                _toastShowPin.Free();
                _toastShowProc = null;
            }
        }
        catch
        {
            if (_toastShowHook == IntPtr.Zero && _toastShowPin.IsAllocated)
            {
                _toastShowPin.Free();
                _toastShowProc = null;
            }
        }
    }

    private void UninstallToastCloakHook()
    {
        if (_toastShowHook != IntPtr.Zero)
        {
            _ = Win32InteropHelper.UnhookWinEvent(_toastShowHook);
            _toastShowHook = IntPtr.Zero;
        }
        if (_toastShowPin.IsAllocated)
        {
            _toastShowPin.Free();
        }
        _toastShowProc = null;
    }

    private void OnToastWinEvent(IntPtr hWinEventHook, uint eventType, IntPtr hwnd, int idObject, int idChild, uint dwEventThread, uint dwmsEventTime)
    {
        if (!_suppressNativeToasts || idObject != 0 || hwnd == IntPtr.Zero) return;
        TryCloakNativeToastWindow(hwnd);
    }

    private void CloakExistingNativeToasts()
    {
        if (!_suppressNativeToasts) return;
        try
        {
            Win32InteropHelper.EnumWindowsProc cb = (hwnd, _) =>
            {
                if (Win32InteropHelper.IsWindowVisible(hwnd))
                {
                    TryCloakNativeToastWindow(hwnd);
                }
                return true;
            };
            Win32InteropHelper.EnumWindows(cb, IntPtr.Zero);
            GC.KeepAlive(cb);
        }
        catch { }
    }

    private void TryCloakNativeToastWindow(IntPtr hwnd)
    {
        try
        {
            if (!IsNativeToastWindow(hwnd)) return;
            int cloak = 1;
            if (Win32InteropHelper.DwmSetWindowAttribute(hwnd, Win32InteropHelper.DWMWA_CLOAK, ref cloak, sizeof(int)) == 0)
            {
                lock (_sync)
                {
                    if (!_cloakedToastHwnds.Contains(hwnd))
                    {
                        if (_cloakedToastHwnds.Count >= 32) _cloakedToastHwnds.RemoveAt(0);
                        _cloakedToastHwnds.Add(hwnd);
                    }
                }
            }
        }
        catch { }
    }

    private static bool IsNativeToastWindow(IntPtr hwnd)
    {
        string procName = Win32InteropHelper.GetWindowProcessName(hwnd);
        if (procName != "shellexperiencehost.exe") return false;

        var titleSb = new StringBuilder(128);
        _ = Win32InteropHelper.GetWindowTextW(hwnd, titleSb, titleSb.Capacity);
        string title = titleSb.ToString();
        if (title.Equals("New notification", StringComparison.OrdinalIgnoreCase)) return true;

        if (Win32InteropHelper.GetWindowRect(hwnd, out var rect))
        {
            int w = rect.Right - rect.Left;
            int h = rect.Bottom - rect.Top;
            if (w is >= 260 and <= 480 && h is >= 60 and <= 340 && !string.IsNullOrEmpty(title))
            {
                return true;
            }
        }
        return false;
    }

    private void UncloakNativeToasts()
    {
        List<IntPtr> hwnds;
        lock (_sync)
        {
            hwnds = [.. _cloakedToastHwnds];
            _cloakedToastHwnds.Clear();
        }
        int uncloak = 0;
        foreach (var hwnd in hwnds)
        {
            if (hwnd == IntPtr.Zero) continue;
            try
            {
                _ = Win32InteropHelper.DwmSetWindowAttribute(hwnd, Win32InteropHelper.DWMWA_CLOAK, ref uncloak, sizeof(int));
            }
            catch { }
        }
    }

    public void Dispose()
    {
        _suppressNativeToasts = false;
        if (_listener is not null && _listenerWired)
        {
            try { _listener.NotificationChanged -= OnNotificationChanged; } catch { }
            _listenerWired = false;
        }
        UninstallToastCloakHook();
        UncloakNativeToasts();
        ApplyRegistryToastSuppression(false);
    }
}
