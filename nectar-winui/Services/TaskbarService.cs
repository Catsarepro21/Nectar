using System.Runtime.InteropServices;
using Nectar.WinUI.Interop;

namespace Nectar.WinUI.Services;

public sealed class TaskbarService
{
    private const int EmergencyHotkeyId = 0x4E54; // 'NT'
    private const uint VkT = 0x54;

    private readonly object _sync = new();
    private bool _hideTaskbar = true;
    private bool _hotkeyStarted;

    public event EventHandler<bool>? HideTaskbarChanged;

    public bool HideTaskbar
    {
        get => _hideTaskbar;
        set
        {
            if (_hideTaskbar == value) return;
            _hideTaskbar = value;
            if (_hideTaskbar) Hide();
            else Restore();
            HideTaskbarChanged?.Invoke(this, _hideTaskbar);
        }
    }

    public void Initialize(bool hideByDefault = true)
    {
        StartEmergencyHotkeyListener();
        _hideTaskbar = hideByDefault;
        if (_hideTaskbar)
        {
            Hide();
        }
    }

    public void Hide()
    {
        lock (_sync)
        {
            SetTaskbarsVisible(false);
        }
    }

    public void Restore()
    {
        lock (_sync)
        {
            SetTaskbarsVisible(true);
        }
    }

    public void EmergencyRestore()
    {
        _hideTaskbar = false;
        Restore();
        HideTaskbarChanged?.Invoke(this, false);
    }

    /// <summary>
    /// Opens or closes Windows' real system tray overflow popup (Discord, Steam, background tray icons)
    /// and positions it cleanly above Nectar's chevron button without leaving Shell_TrayWnd stranded visible.
    /// </summary>
    public async Task ToggleWindowsTrayOverflowAsync(int chevronScreenX, int dockTopPx)
    {
        await Task.Run(async () =>
        {
            try
            {
                // 1. If Windows' overflow popup is already visible, dismiss it cleanly
                IntPtr existingOverflow = FindOverflowWindow();
                if (existingOverflow != IntPtr.Zero && Win32InteropHelper.IsWindowVisible(existingOverflow))
                {
                    _ = Win32InteropHelper.ShowWindow(existingOverflow, Win32InteropHelper.SW_HIDE);
                    return;
                }

                IntPtr shellTray = Win32InteropHelper.FindWindowW("Shell_TrayWnd", null);
                if (shellTray == IntPtr.Zero) return;

                bool triggered = false;

                // 2. Classic / Win10 / ExplorerPatcher path: TrayNotifyWnd -> Button -> BM_CLICK
                IntPtr trayNotify = Win32InteropHelper.FindWindowExW(shellTray, IntPtr.Zero, "TrayNotifyWnd", null);
                if (trayNotify != IntPtr.Zero)
                {
                    IntPtr chevronBtn = Win32InteropHelper.FindWindowExW(trayNotify, IntPtr.Zero, "Button", null);
                    if (chevronBtn != IntPtr.Zero)
                    {
                        _ = Win32InteropHelper.SendMessageTimeoutW(
                            chevronBtn, Win32InteropHelper.BM_CLICK, IntPtr.Zero, IntPtr.Zero,
                            Win32InteropHelper.SMTO_ABORTIFHUNG, 200, out _);
                        triggered = true;
                    }
                }

                // 3. Windows 11 XAML Taskbar path: invoke the Show Hidden Icons button via UI Automation
                if (!triggered)
                {
                    triggered = TryInvokeWin11OverflowButtonViaUia(shellTray);
                }

                // Wait briefly for Windows to show the overflow island, then position it right above Nectar's ^ button
                for (int i = 0; i < 10; i++)
                {
                    IntPtr overflow = FindOverflowWindow();
                    if (overflow != IntPtr.Zero && Win32InteropHelper.IsWindowVisible(overflow))
                    {
                        PositionOverflowAboveChevron(overflow, chevronScreenX, dockTopPx);
                        break;
                    }
                    await Task.Delay(25);
                }

                // Guarantee Shell_TrayWnd does not remain stranded visible when Nectar hides it
                if (_hideTaskbar)
                {
                    Hide();
                }
            }
            catch (Exception ex)
            {
                Win32InteropHelper.Log($"TaskbarService.ToggleWindowsTrayOverflowAsync error: {ex.Message}");
            }
        });
    }

    private static IntPtr FindOverflowWindow()
    {
        IntPtr win11 = Win32InteropHelper.FindWindowW("TopLevelWindowForOverflowXamlIsland", null);
        if (win11 != IntPtr.Zero) return win11;
        return Win32InteropHelper.FindWindowW("NotifyIconOverflowWindow", null);
    }

    private static void PositionOverflowAboveChevron(IntPtr overflowHwnd, int chevronScreenX, int dockTopPx)
    {
        if (!Win32InteropHelper.GetWindowRect(overflowHwnd, out var rect)) return;
        int w = rect.Width;
        int h = rect.Height;
        if (w <= 0 || h <= 0) return;

        var monitor = Win32InteropHelper.GetPrimaryMonitorInfo(overflowHwnd);
        int targetX = Math.Clamp(chevronScreenX - (w / 2), monitor.rcMonitor.Left + 8, monitor.rcMonitor.Right - w - 8);
        int targetY = Math.Max(monitor.rcMonitor.Top + 8, dockTopPx - h - 10);

        _ = Win32InteropHelper.SetWindowPos(
            overflowHwnd,
            Win32InteropHelper.HWND_TOPMOST,
            targetX,
            targetY,
            0,
            0,
            Win32InteropHelper.SWP_NOSIZE | Win32InteropHelper.SWP_SHOWWINDOW);
    }

    private static bool TryInvokeWin11OverflowButtonViaUia(IntPtr shellTrayHwnd)
    {
        IUIAutomation? uia = null;
        IUIAutomationElement? root = null;
        IUIAutomationCondition? cond = null;
        IUIAutomationElement? target = null;
        try
        {
            var uiaType = Type.GetTypeFromCLSID(new Guid("FF48DBA4-60EF-4201-AA87-54103EEF594E"));
            if (uiaType is null) return false;
            uia = Activator.CreateInstance(uiaType) as IUIAutomation;
            if (uia is null) return false;

            if (uia.ElementFromHandle(shellTrayHwnd, out root) != 0 || root is null) return false;

            // UIA_AutomationIdPropertyId = 30011, Win11 overflow chevron AutomationId = "SystemTrayIcon"
            if (uia.CreatePropertyCondition(30011, "SystemTrayIcon", out cond) == 0 && cond is not null)
            {
                // TreeScope_Descendants = 4
                if (root.FindFirst(4, cond, out target) == 0 && target is not null)
                {
                    // UIA_InvokePatternId = 10000
                    if (target.GetCurrentPattern(10000, out object? patternObj) == 0 && patternObj is IUIAutomationInvokePattern invoker)
                    {
                        try
                        {
                            return invoker.Invoke() == 0;
                        }
                        finally
                        {
                            Marshal.ReleaseComObject(invoker);
                        }
                    }
                }
            }
        }
        catch { }
        finally
        {
            if (target is not null) Marshal.ReleaseComObject(target);
            if (cond is not null) Marshal.ReleaseComObject(cond);
            if (root is not null) Marshal.ReleaseComObject(root);
            if (uia is not null) Marshal.ReleaseComObject(uia);
        }
        return false;
    }

    private static void SetTaskbarsVisible(bool visible)
    {
        int cmd = visible ? Win32InteropHelper.SW_SHOWNA : Win32InteropHelper.SW_HIDE;

        IntPtr primary = Win32InteropHelper.FindWindowW("Shell_TrayWnd", null);
        if (primary != IntPtr.Zero)
        {
            _ = Win32InteropHelper.ShowWindow(primary, cmd);
        }

        IntPtr secondary = IntPtr.Zero;
        while (true)
        {
            secondary = Win32InteropHelper.FindWindowExW(IntPtr.Zero, secondary, "Shell_SecondaryTrayWnd", null);
            if (secondary == IntPtr.Zero) break;
            _ = Win32InteropHelper.ShowWindow(secondary, cmd);
        }
    }

    private void StartEmergencyHotkeyListener()
    {
        if (_hotkeyStarted) return;
        _hotkeyStarted = true;

        var thread = new Thread(() =>
        {
            uint modifiers = Win32InteropHelper.MOD_CONTROL | Win32InteropHelper.MOD_ALT | Win32InteropHelper.MOD_SHIFT;
            if (!Win32InteropHelper.RegisterHotKey(IntPtr.Zero, EmergencyHotkeyId, modifiers, VkT))
            {
                return;
            }

            try
            {
                while (Win32InteropHelper.GetMessageW(out var msg, IntPtr.Zero, 0, 0) > 0)
                {
                    if (msg.message == Win32InteropHelper.WM_HOTKEY && msg.wParam.ToInt32() == EmergencyHotkeyId)
                    {
                        EmergencyRestore();
                    }
                }
            }
            finally
            {
                _ = Win32InteropHelper.UnregisterHotKey(IntPtr.Zero, EmergencyHotkeyId);
            }
        })
        {
            IsBackground = true,
            Name = "Nectar.TaskbarEmergencyHotkey"
        };
        thread.Start();
    }

    [ComImport]
    [Guid("30CBE57D-D9D0-452A-AB13-7AC5AC4825EE")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IUIAutomation
    {
        [PreserveSig] int CompareElements(IntPtr el1, IntPtr el2, out int areSame);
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
        [PreserveSig] int CreateFalseCondition(out IUIAutomationCondition newCondition);
        [PreserveSig] int CreatePropertyCondition(int propertyId, [MarshalAs(UnmanagedType.Struct)] object value, out IUIAutomationCondition newCondition);
    }

    [ComImport]
    [Guid("D22108AA-8AC5-49A5-837B-37BBB3D7591E")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IUIAutomationElement
    {
        [PreserveSig] int SetFocus();
        [PreserveSig] int GetRuntimeId(out IntPtr runtimeId);
        [PreserveSig] int FindFirst(int scope, IUIAutomationCondition condition, out IUIAutomationElement found);
        [PreserveSig] int FindAll(int scope, IUIAutomationCondition condition, out IntPtr found);
        [PreserveSig] int FindFirstBuildCache(int scope, IUIAutomationCondition condition, IntPtr cacheRequest, out IUIAutomationElement found);
        [PreserveSig] int FindAllBuildCache(int scope, IUIAutomationCondition condition, IntPtr cacheRequest, out IntPtr found);
        [PreserveSig] int BuildUpdatedCache(IntPtr cacheRequest, out IUIAutomationElement updatedElement);
        [PreserveSig] int GetCurrentPropertyValue(int propertyId, [MarshalAs(UnmanagedType.Struct)] out object retVal);
        [PreserveSig] int GetCurrentPropertyValueEx(int propertyId, int ignoreDefaultValue, [MarshalAs(UnmanagedType.Struct)] out object retVal);
        [PreserveSig] int GetCachedPropertyValue(int propertyId, [MarshalAs(UnmanagedType.Struct)] out object retVal);
        [PreserveSig] int GetCachedPropertyValueEx(int propertyId, int ignoreDefaultValue, [MarshalAs(UnmanagedType.Struct)] out object retVal);
        [PreserveSig] int GetCurrentPatternAs(int patternId, ref Guid riid, out IntPtr patternObject);
        [PreserveSig] int GetCachedPatternAs(int patternId, ref Guid riid, out IntPtr patternObject);
        [PreserveSig] int GetCurrentPattern(int patternId, [MarshalAs(UnmanagedType.IUnknown)] out object patternObject);
    }

    [ComImport]
    [Guid("352FFBA8-0973-437C-A61F-F64CAFD81DF9")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IUIAutomationCondition { }

    [ComImport]
    [Guid("FB377FBE-8EA6-46D5-9C73-6499642D3059")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IUIAutomationInvokePattern
    {
        [PreserveSig] int Invoke();
    }
}
