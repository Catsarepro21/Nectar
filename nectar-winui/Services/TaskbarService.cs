using System.Runtime.InteropServices;
using System.Text;
using Nectar.WinUI.Interop;

namespace Nectar.WinUI.Services;

public sealed class TaskbarService : IDisposable
{
    private const int EmergencyHotkeyId = 0x4E54; // 'NT'
    private const uint VkT = 0x54;

    private readonly object _sync = new();
    private volatile bool _hideTaskbar;
    private volatile bool _recoveryAvailable;
    private int _overflowActive;
    private EventWaitHandle? _recoveryStop;
    private System.Diagnostics.Process? _watcher;
    private Microsoft.UI.Dispatching.DispatcherQueue? _dispatcher;
    private bool _hotkeyStarted;
    private int _suppressTaskbarRehide;

    private Win32InteropHelper.WinEventDelegate? _trayEventProc;
    private GCHandle _trayEventPin;
    private IntPtr _trayShowHook = IntPtr.Zero;
    private IntPtr _trayUncloakHook = IntPtr.Zero;
    private IntPtr _primaryTrayHwnd = IntPtr.Zero;
    private uint _hookedExplorerPid;
    private bool _explorerRecoverySubscribed;

    public event EventHandler<bool>? HideTaskbarChanged;
    public bool RecoveryAvailable => _recoveryAvailable && File.Exists(Path.Combine(AppContext.BaseDirectory, "Restore-Taskbar.exe"));
#if CI_SMOKE || DEBUG
    internal int GuardGeneration { get; private set; }
    internal bool SendEmergencyTestMessage() => _recoveryAvailable && Win32InteropHelper.PostThreadMessageW(
        _hotkeyThreadId, Win32InteropHelper.WM_HOTKEY, (IntPtr)EmergencyHotkeyId, IntPtr.Zero);
#endif

    public bool HideTaskbar
    {
        get => _hideTaskbar;
        set
        {
            if (value && _hotkeyStarted && !_recoveryAvailable) return;
            if (_hideTaskbar == value) return;
            _hideTaskbar = value;
            if (!_hotkeyStarted) return; // Loading settings before the recovery handler exists.
            if (_hideTaskbar) Hide();
            else Restore();
            HideTaskbarChanged?.Invoke(this, _hideTaskbar);
        }
    }

    public void Initialize(bool hideByDefault = false)
    {
        _dispatcher = Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread();
        StartEmergencyHotkeyListener();
        if (!_explorerRecoverySubscribed)
        {
            _explorerRecoverySubscribed = true;
            App.GamingMode.ForegroundWindowChanged += OnForegroundWindowChanged;
        }
        _hideTaskbar = hideByDefault && _recoveryAvailable;
        if (_hideTaskbar)
        {
            Hide();
        }
    }

    private void OnForegroundWindowChanged(object? sender, IntPtr _) => EnsureTrayGuardHealthy();

    /// <summary>
    /// Event-driven recovery after explorer.exe restarts: if Shell_TrayWnd has a new HWND
    /// or explorer PID, re-installs the WinEvent hooks and re-hides the taskbar.
    /// </summary>
    public void EnsureTrayGuardHealthy(bool force = false)
    {
        if (!_hideTaskbar) return;
        if (_dispatcher is { HasThreadAccess: false } dispatcher)
        {
            dispatcher.TryEnqueue(() => EnsureTrayGuardHealthy(force));
            return;
        }
        if (!_hideTaskbar || Volatile.Read(ref _suppressTaskbarRehide) != 0) return;
        IntPtr currentTray = Win32InteropHelper.FindWindowW("Shell_TrayWnd", null);
        if (currentTray == IntPtr.Zero) return;
        _ = Win32InteropHelper.GetWindowThreadProcessId(currentTray, out uint currentPid);
        if (currentPid == 0) return;

        bool needsRehook;
        lock (_sync)
        {
            if (!_hideTaskbar) return;
            needsRehook = force || currentTray != _primaryTrayHwnd
                || currentPid != _hookedExplorerPid
                || _trayShowHook == IntPtr.Zero
                || !Win32InteropHelper.IsWindow(_primaryTrayHwnd);
            if (!needsRehook) return;

            UninstallTrayVisibilityGuard();
            SetTaskbarsVisible(false);
            InstallTrayVisibilityGuard();
        }
        Win32InteropHelper.Log($"TaskbarService recovered tray visibility guard after Explorer restart (PID {currentPid}).");
    }

    // Only run the small, event-driven helper while Nectar owns taskbar visibility.
    private bool StartRecovery()
    {
        if (_watcher is { HasExited: false }) return true;
        StopRecovery();
        try
        {
            string id = Guid.NewGuid().ToString("N");
            string name = @"Local\Nectar.Recovery." + id;
            _recoveryStop = new EventWaitHandle(false, EventResetMode.ManualReset, name);
            using var ready = new EventWaitHandle(false, EventResetMode.ManualReset, name + ".Ready");
            var start = new System.Diagnostics.ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, "Restore-Taskbar.exe"))
            {
                UseShellExecute = false,
                Arguments = $"{Environment.ProcessId} {id}"
            };
            _watcher = System.Diagnostics.Process.Start(start);
            if (_watcher != null && ready.WaitOne(1500) && !_watcher.HasExited)
            {
                _watcher.Exited += OnRecoveryExited;
                _watcher.EnableRaisingEvents = true;
                return true;
            }
        }
        catch (Exception ex) { Win32InteropHelper.Log($"Taskbar recovery unavailable: {ex.Message}"); }
        StopRecovery();
        return false;
    }

    private void OnRecoveryExited(object? sender, EventArgs args) =>
        _dispatcher?.TryEnqueue(() =>
        {
            if (ReferenceEquals(sender, _watcher) && _hideTaskbar) HideTaskbar = false;
        });

    private void StopRecovery()
    {
        if (_watcher is not null) _watcher.Exited -= OnRecoveryExited;
        _recoveryStop?.Set();
        _recoveryStop?.Dispose();
        _recoveryStop = null;
        _watcher?.Dispose();
        _watcher = null;
    }

    private void Hide()
    {
        lock (_sync)
        {
            if (!_hideTaskbar || !_recoveryAvailable || !StartRecovery())
            {
                _hideTaskbar = false;
                Restore();
                return;
            }
            SetTaskbarsVisible(false);
            InstallTrayVisibilityGuard();
        }
    }

    public void Restore()
    {
        lock (_sync)
        {
            UninstallTrayVisibilityGuard();
            SetTaskbarsVisible(true);
            StopRecovery();
        }
    }

    public void EmergencyRestore()
    {
        // The hotkey listener has its own message loop. Release input immediately, even
        // if the XAML thread is busy. Only the owning thread may tear down its timers.
        _hideTaskbar = false;
        App.AltTabHook.StopIntercepting();
        if (_dispatcher is { HasThreadAccess: false } dispatcher)
        {
            SetTaskbarsVisible(true);
            dispatcher.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.High, FinishEmergencyRestore);
            return;
        }
        FinishEmergencyRestore();
    }

    private void FinishEmergencyRestore()
    {
        _hideTaskbar = false;
        Restore();
        try { App.AltTabHook.EmergencySuspendForSession(); }
        finally
        {
            // Persist ONLY HideTaskbar = false; never wipe AltTab/WinKey/hotkey presets on disk.
            App.Settings.SaveToDisk();
            HideTaskbarChanged?.Invoke(this, false);
        }
    }

    private void InstallTrayVisibilityGuard()
    {
        if (_trayShowHook != IntPtr.Zero) return;
        try
        {
            IntPtr primary = Win32InteropHelper.FindWindowW("Shell_TrayWnd", null);
            if (primary == IntPtr.Zero) return;
            _primaryTrayHwnd = primary;
            _ = Win32InteropHelper.GetWindowThreadProcessId(primary, out uint explorerPid);
            if (explorerPid == 0) return;
            _hookedExplorerPid = explorerPid;
#if CI_SMOKE || DEBUG
            GuardGeneration++;
#endif

            _trayEventProc = OnExplorerTrayEvent;
            if (!_trayEventPin.IsAllocated)
            {
                _trayEventPin = GCHandle.Alloc(_trayEventProc);
            }

            // Scoped strictly to explorer.exe PID: zero timer polling, zero idle CPU
            _trayShowHook = Win32InteropHelper.SetWinEventHook(
                Win32InteropHelper.EVENT_OBJECT_SHOW,
                Win32InteropHelper.EVENT_OBJECT_SHOW,
                IntPtr.Zero, _trayEventProc, explorerPid, 0,
                Win32InteropHelper.WINEVENT_OUTOFCONTEXT);

            _trayUncloakHook = Win32InteropHelper.SetWinEventHook(
                Win32InteropHelper.EVENT_OBJECT_UNCLOAKED,
                Win32InteropHelper.EVENT_OBJECT_UNCLOAKED,
                IntPtr.Zero, _trayEventProc, explorerPid, 0,
                Win32InteropHelper.WINEVENT_OUTOFCONTEXT);

            if (_trayShowHook == IntPtr.Zero && _trayUncloakHook == IntPtr.Zero && _trayEventPin.IsAllocated)
            {
                _trayEventPin.Free();
                _trayEventProc = null;
            }
        }
        catch (Exception ex)
        {
            if (_trayShowHook == IntPtr.Zero && _trayUncloakHook == IntPtr.Zero && _trayEventPin.IsAllocated)
            {
                _trayEventPin.Free();
                _trayEventProc = null;
            }
            Win32InteropHelper.Log($"TaskbarService.InstallTrayVisibilityGuard error: {ex.Message}");
        }
    }

    private void UninstallTrayVisibilityGuard()
    {
        if (_trayShowHook != IntPtr.Zero)
        {
            _ = Win32InteropHelper.UnhookWinEvent(_trayShowHook);
            _trayShowHook = IntPtr.Zero;
        }
        if (_trayUncloakHook != IntPtr.Zero)
        {
            _ = Win32InteropHelper.UnhookWinEvent(_trayUncloakHook);
            _trayUncloakHook = IntPtr.Zero;
        }
        if (_trayEventPin.IsAllocated)
        {
            _trayEventPin.Free();
        }
        _trayEventProc = null;
        _hookedExplorerPid = 0;
    }

    private void OnExplorerTrayEvent(
        IntPtr hWinEventHook, uint eventType, IntPtr hwnd, int idObject, int idChild, uint dwEventThread, uint dwmsEventTime)
    {
        if (idObject != 0 || idChild != 0 || hwnd == IntPtr.Zero) return;
        if (!_hideTaskbar || Volatile.Read(ref _suppressTaskbarRehide) != 0) return;

        if (hwnd == _primaryTrayHwnd)
        {
            _ = Win32InteropHelper.ShowWindow(hwnd, Win32InteropHelper.SW_HIDE);
            return;
        }

        var sb = new StringBuilder(64);
        if (Win32InteropHelper.GetClassNameW(hwnd, sb, sb.Capacity) > 0)
        {
            string cls = sb.ToString();
            if (cls == "Shell_TrayWnd" || cls == "Shell_SecondaryTrayWnd")
            {
                if (cls == "Shell_TrayWnd") _primaryTrayHwnd = hwnd;
                _ = Win32InteropHelper.ShowWindow(hwnd, Win32InteropHelper.SW_HIDE);
            }
        }
    }

    /// <summary>
    /// Opens or closes Windows' real system tray overflow popup (Discord, Steam, background tray icons)
    /// by temporarily showing Shell_TrayWnd and invoking the chevron without cloaking Explorer.
    /// Returns true if Windows' overflow was shown/dismissed, false if fallback flyout should open.
    /// </summary>
    public async Task<bool> ToggleWindowsTrayOverflowAsync(int chevronScreenX, int dockTopPx)
    {
        if (Interlocked.Exchange(ref _overflowActive, 1) != 0) return true;
        try { return await Task.Run(async () =>
        {
            IntPtr shellTray = IntPtr.Zero;
            try
            {
                // 1. If Windows' overflow popup is already visible, dismiss it cleanly
                IntPtr existingOverflow = FindOverflowWindow();
                if (existingOverflow != IntPtr.Zero && Win32InteropHelper.IsWindowVisible(existingOverflow))
                {
                    _ = Win32InteropHelper.ShowWindow(existingOverflow, Win32InteropHelper.SW_HIDE);
                    return true;
                }

                shellTray = Win32InteropHelper.FindWindowW("Shell_TrayWnd", null);
                if (shellTray == IntPtr.Zero) return false;

                Volatile.Write(ref _suppressTaskbarRehide, 1);

                // Never cloak Explorer's taskbar: a killed process cannot undo a DWM cloak.
                _ = Win32InteropHelper.ShowWindow(shellTray, Win32InteropHelper.SW_SHOWNA);

                bool triggered = TryInvokeWin11OverflowButtonViaUia(shellTray);

                if (!triggered)
                {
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
                }

                if (!triggered)
                {
                    SendWinBThenSpace();
                }

                // Poll every 20ms up to 450ms for TopLevelWindowForOverflowXamlIsland / NotifyIconOverflowWindow
                for (int i = 0; i < 23; i++)
                {
                    IntPtr overflow = FindOverflowWindow();
                    if (overflow != IntPtr.Zero && Win32InteropHelper.IsWindowVisible(overflow))
                    {
                        PositionOverflowAboveChevron(overflow, chevronScreenX, dockTopPx);
                        return true;
                    }
                    await Task.Delay(20);
                }

                return false;
            }
            catch (Exception ex)
            {
                Win32InteropHelper.Log($"TaskbarService.ToggleWindowsTrayOverflowAsync error: {ex.Message}");
                return false;
            }
            finally
            {
                if (shellTray != IntPtr.Zero)
                {
                    if (_hideTaskbar)
                    {
                        _ = Win32InteropHelper.ShowWindow(shellTray, Win32InteropHelper.SW_HIDE);
                    }
                }
                Volatile.Write(ref _suppressTaskbarRehide, 0);
            }
        }); }
        finally { Volatile.Write(ref _overflowActive, 0); }
    }

    private static void SendWinBThenSpace()
    {
        try
        {
            int size = Marshal.SizeOf<Win32InteropHelper.INPUT>();
            var winB = new Win32InteropHelper.INPUT[]
            {
                new() { type = Win32InteropHelper.INPUT_KEYBOARD, u = new() { ki = new() { wVk = Win32InteropHelper.VK_LWIN } } },
                new() { type = Win32InteropHelper.INPUT_KEYBOARD, u = new() { ki = new() { wVk = Win32InteropHelper.VK_B } } },
                new() { type = Win32InteropHelper.INPUT_KEYBOARD, u = new() { ki = new() { wVk = Win32InteropHelper.VK_B, dwFlags = Win32InteropHelper.KEYEVENTF_KEYUP } } },
                new() { type = Win32InteropHelper.INPUT_KEYBOARD, u = new() { ki = new() { wVk = Win32InteropHelper.VK_LWIN, dwFlags = Win32InteropHelper.KEYEVENTF_KEYUP } } },
            };
            _ = Win32InteropHelper.SendInput((uint)winB.Length, winB, size);
            Thread.Sleep(50);
            var space = new Win32InteropHelper.INPUT[]
            {
                new() { type = Win32InteropHelper.INPUT_KEYBOARD, u = new() { ki = new() { wVk = Win32InteropHelper.VK_SPACE } } },
                new() { type = Win32InteropHelper.INPUT_KEYBOARD, u = new() { ki = new() { wVk = Win32InteropHelper.VK_SPACE, dwFlags = Win32InteropHelper.KEYEVENTF_KEYUP } } },
            };
            _ = Win32InteropHelper.SendInput((uint)space.Length, space, size);
        }
        catch { }
    }

    public bool IsTrayOverflowVisible()
    {
        IntPtr overflow = FindOverflowWindow();
        return overflow != IntPtr.Zero && Win32InteropHelper.IsWindowVisible(overflow);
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
        try
        {
            var uiaType = Type.GetTypeFromCLSID(new Guid("FF48DBA4-60EF-4201-AA87-54103EEF594E"));
            if (uiaType is null) return false;
            uia = Activator.CreateInstance(uiaType) as IUIAutomation;
            if (uia is null) return false;

            if (uia.ElementFromHandle(shellTrayHwnd, out root) != 0 || root is null) return false;

            // Try AutomationId="SystemTrayIcon" first, then Name="Show Hidden Icons"
            if (TryFindAndInvoke(uia, root, 30011, "SystemTrayIcon")) return true;
            if (TryFindAndInvoke(uia, root, 30005, "Show Hidden Icons")) return true;
        }
        catch { }
        finally
        {
            if (root is not null) Marshal.ReleaseComObject(root);
            if (uia is not null) Marshal.ReleaseComObject(uia);
        }
        return false;
    }

    private static bool TryFindAndInvoke(IUIAutomation uia, IUIAutomationElement root, int propId, string propVal)
    {
        IUIAutomationCondition? cond = null;
        IUIAutomationElement? target = null;
        try
        {
            if (uia.CreatePropertyCondition(propId, propVal, out cond) == 0 && cond is not null)
            {
                if (root.FindFirst(4, cond, out target) == 0 && target is not null)
                {
                    if (target.GetCurrentPattern(10000, out object? patternObj) == 0 && patternObj is not null)
                    {
                        try
                        {
                            if (patternObj is IUIAutomationInvokePattern invoker)
                            {
                                return invoker.Invoke() == 0;
                            }
                        }
                        finally
                        {
                            if (Marshal.IsComObject(patternObj)) Marshal.ReleaseComObject(patternObj);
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
        }
        return false;
    }

    private static void SetTaskbarsVisible(bool visible)
    {
        int cmd = visible ? Win32InteropHelper.SW_SHOWNA : Win32InteropHelper.SW_HIDE;

        IntPtr primary = Win32InteropHelper.FindWindowW("Shell_TrayWnd", null);
        if (primary != IntPtr.Zero)
        {
            if (visible)
            {
                int uncloak = 0;
                _ = Win32InteropHelper.DwmSetWindowAttribute(primary, Win32InteropHelper.DWMWA_CLOAK, ref uncloak, sizeof(int));
            }
            _ = Win32InteropHelper.ShowWindow(primary, cmd);
        }

        IntPtr secondary = IntPtr.Zero;
        while (true)
        {
            secondary = Win32InteropHelper.FindWindowExW(IntPtr.Zero, secondary, "Shell_SecondaryTrayWnd", null);
            if (secondary == IntPtr.Zero) break;
            if (visible)
            {
                int uncloak = 0;
                _ = Win32InteropHelper.DwmSetWindowAttribute(secondary, Win32InteropHelper.DWMWA_CLOAK, ref uncloak, sizeof(int));
            }
            _ = Win32InteropHelper.ShowWindow(secondary, cmd);
        }
    }

    private uint _hotkeyThreadId;

    private void StartEmergencyHotkeyListener()
    {
        if (_hotkeyStarted) return;
        _hotkeyStarted = true;

        var registered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            _hotkeyThreadId = Win32InteropHelper.GetCurrentThreadId();
            uint modifiers = Win32InteropHelper.MOD_CONTROL | Win32InteropHelper.MOD_ALT | Win32InteropHelper.MOD_SHIFT;
            if (!Win32InteropHelper.RegisterHotKey(IntPtr.Zero, EmergencyHotkeyId, modifiers, VkT))
            {
                _hotkeyThreadId = 0;
                registered.TrySetResult(false);
                return;
            }
            registered.TrySetResult(true);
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
                _recoveryAvailable = false;
                _hotkeyThreadId = 0;
                _ = Win32InteropHelper.UnregisterHotKey(IntPtr.Zero, EmergencyHotkeyId);
                if (_hideTaskbar) EmergencyRestore();
            }
        })
        {
            IsBackground = true,
            Name = "Nectar.TaskbarEmergencyHotkey"
        };
        thread.Start();
        _recoveryAvailable = registered.Task.Wait(1000) && registered.Task.Result;
        if (!_recoveryAvailable)
            Win32InteropHelper.Log("Emergency hotkey unavailable. Keeping the Windows taskbar visible.");
    }

    public void Dispose()
    {
        _hideTaskbar = false;
        Restore();
        if (_explorerRecoverySubscribed)
        {
            _explorerRecoverySubscribed = false;
            App.GamingMode.ForegroundWindowChanged -= OnForegroundWindowChanged;
        }
        uint tid = _hotkeyThreadId;
        if (tid != 0)
        {
            _ = Win32InteropHelper.PostThreadMessageW(tid, Win32InteropHelper.WM_QUIT, IntPtr.Zero, IntPtr.Zero);
            _hotkeyThreadId = 0;
        }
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
