using System.Diagnostics;
using System.Runtime.InteropServices;
using Nectar.WinUI.Interop;
using Nectar.WinUI.Windows;

namespace Nectar.WinUI.Services;

public enum NotchHotkeyPreset
{
    AltShiftN = 0,
    CtrlAltN = 1,
    AltShiftSpace = 2,
    Disabled = 3
}

public enum SpotlightHotkeyPreset
{
    AltSpace = 0,
    CtrlAltSpace = 1,
    AltShiftP = 2,
    Disabled = 3
}

public sealed class AltTabHookService : IDisposable
{
    private readonly object _hookLock = new();
    private volatile bool _shutdown;
    private const uint WmQuit = 0x0012;
    private IntPtr _hookId = IntPtr.Zero;
    private Win32InteropHelper.LowLevelKeyboardProc? _proc;
    private GCHandle _procPin;
    private Thread? _hookThread;
    private uint _hookThreadId;
    private readonly AltTabKeyPairState _tabKeyPair = new();
    private AltTabWindow? _window;
    private Microsoft.UI.Dispatching.DispatcherQueue? _ui;
    private volatile bool _isEnabled = true;
    private bool _holdingH, _repeatDown, _peekDown, _moveDown;
    private volatile bool _switcherVisible;
    private long _switcherSessionId;
    private volatile bool _winKeyDownAlone;
    private volatile bool _winKeyHeld;
    private long _lastNotchToggleTick;
    private long _lastSpotlightToggleTick;

    public event EventHandler? BareWinKeyTapped;
    public event EventHandler<(string KeyName, bool IsOn)>? LockKeyToggled;
    public event EventHandler<int>? HardwareVolumeKeyPressed;
    public event EventHandler? NotchToggleHotkeyPressed;
    public event EventHandler? SpotlightHotkeyPressed;

    private bool _sessionSuspended;
    private bool _replaceWinKey = true;

    public NotchHotkeyPreset NotchHotkeyPreset { get; set; } = NotchHotkeyPreset.AltShiftN;
    public SpotlightHotkeyPreset SpotlightHotkeyPreset { get; set; } = SpotlightHotkeyPreset.Disabled;
    public bool ReplaceWinKeyWithSpotlight
    {
        get => !_sessionSuspended && _replaceWinKey;
        set => _replaceWinKey = value;
    }
    public bool InterceptVolumeKeys { get; set; } = true;

    internal bool PersistedIsEnabled => _isEnabled;
    internal bool PersistedReplaceWinKeyWithSpotlight => _replaceWinKey;

    public bool IsEnabled
    {
        get => !_sessionSuspended && _isEnabled;
        set
        {
            if (_isEnabled == value) return;
            _isEnabled = value;
            // Keep hook alive for Win tap / Caps-Num HUD / Hardware Volume keys; only Alt+Tab interception respects _isEnabled
            if (!_isEnabled && _switcherVisible)
            {
                _switcherVisible = false;
                _window?.CancelAndHide();
            }
        }
    }

    public void Initialize(Microsoft.UI.Dispatching.DispatcherQueue ui, bool enabledByDefault = true)
    {
        _ui = ui;
        _isEnabled = enabledByDefault;
        lock (_hookLock)
        {
            if (!_shutdown) InstallHook();
        }
    }

    // The low-level keyboard callback must return promptly. Construct the surface
    // and run each command on the owning UI queue in input order.
    private void QueueSwitcher(Action<AltTabWindow> command, bool create = false, long sessionId = 0)
    {
        if (_ui?.TryEnqueue(() =>
        {
            if (_shutdown || !_isEnabled || App.GamingMode.IsActive) return;
            try
            {
                if (create) _window ??= new AltTabWindow();
                if (_window is { } window) command(window);
            }
            catch (Exception ex)
            {
                NotifyHidden(sessionId);
                Win32InteropHelper.Log($"Switcher request failed: {ex.Message}");
            }
        }) != true) NotifyHidden(sessionId);
    }

#if CI_SMOKE || DEBUG
    internal bool SurfaceCreated => _window is not null;
    internal AltTabWindow? SmokeSurface => _window;
    internal void OpenForSmoke() => QueueSwitcher(w => w.ShowAndCycle(1), create: true);
#endif

    /// <summary>
    /// Emergency recovery: completely unregisters Nectar's global WH_KEYBOARD_LL hook
    /// and disables all global keyboard interception so native Windows behavior is restored.
    /// </summary>
    /// <summary>
    /// Emergency recovery for the current session: releases the global WH_KEYBOARD_LL hook
    /// and disables live interception without overwriting the user's persisted hotkey/switcher settings.
    /// </summary>
    public void EmergencySuspendForSession()
    {
        _sessionSuspended = true;
        StopIntercepting();
        UninstallHook();
        _ui?.TryEnqueue(() => _window?.CancelAndHide());
        ExplorerTools.Stop();
        MagneticEdges.Enable(false);
        Nectar.WinUI.Windows.SaveDrop.Configure(false);
    }

    public void EmergencyDisableAllHooks()
    {
        StopIntercepting();
        _isEnabled = false;
        ReplaceWinKeyWithSpotlight = false;
        InterceptVolumeKeys = false;
        NotchHotkeyPreset = NotchHotkeyPreset.Disabled;
        SpotlightHotkeyPreset = SpotlightHotkeyPreset.Disabled;
        UninstallHook();
        _ui?.TryEnqueue(() => _window?.CancelAndHide());
        ExplorerTools.Stop();
        MagneticEdges.Enable(false);
        Nectar.WinUI.Windows.SaveDrop.Configure(false);
    }

    internal void StopIntercepting() => _shutdown = true;
    internal bool InterceptionStopped => _shutdown;
    internal bool HookInstalled => _hookId != IntPtr.Zero;

    private void InstallHook()
    {
        if (_hookThread is not null || _hookId != IntPtr.Zero) return;
        try
        {
            using var ready = new ManualResetEventSlim(false);
            var thread = new Thread(() => RunHookMessagePump(ready))
            {
                IsBackground = true,
                Name = "Nectar.KeyboardHook",
                Priority = ThreadPriority.AboveNormal
            };
            _hookThread = thread;
            thread.Start();
            ready.Wait(TimeSpan.FromSeconds(2));
        }
        catch (Exception ex)
        {
            _hookThread = null;
            Win32InteropHelper.Log($"AltTabHookService.InstallHook failed: {ex}");
        }
    }

    /// <summary>
    /// Hosts WH_KEYBOARD_LL on a dedicated background native message-pump thread so WinUI
    /// XAML layout or window creation can never stall past LowLevelHooksTimeout (~300 ms).
    /// </summary>
    private void RunHookMessagePump(ManualResetEventSlim ready)
    {
        _hookThreadId = Win32InteropHelper.GetCurrentThreadId();
        IntPtr localHook = IntPtr.Zero;
        try
        {
            _proc = HookCallback;
            if (!_procPin.IsAllocated)
            {
                _procPin = GCHandle.Alloc(_proc);
            }
            using var curProcess = Process.GetCurrentProcess();
            using var curModule = curProcess.MainModule;
            IntPtr hMod = Win32InteropHelper.GetModuleHandleW(curModule?.ModuleName);
            localHook = Win32InteropHelper.SetWindowsHookExW(Win32InteropHelper.WH_KEYBOARD_LL, _proc, hMod, 0);
            _hookId = localHook;
            if (localHook == IntPtr.Zero)
            {
                if (_procPin.IsAllocated) _procPin.Free();
                _proc = null;
                ready.Set();
                return;
            }
            ready.Set();

            // Pure native Win32 message loop — keeps WH_KEYBOARD_LL responsive in < 0.1 ms.
            while (!_shutdown && Win32InteropHelper.GetMessageW(out _, IntPtr.Zero, 0, 0) > 0)
            {
            }
        }
        catch (Exception ex)
        {
            ready.Set();
            Win32InteropHelper.Log($"AltTabHookService.RunHookMessagePump error: {ex.Message}");
        }
        finally
        {
            bool unhooked = true;
            if (localHook != IntPtr.Zero)
            {
                unhooked = Win32InteropHelper.UnhookWindowsHookEx(localHook);
                if (unhooked) _hookId = IntPtr.Zero;
            }
            if (unhooked && _procPin.IsAllocated)
            {
                _procPin.Free();
                _proc = null;
            }
            _hookThreadId = 0;
            _hookThread = null;
            _switcherVisible = false;
            _tabKeyPair.Reset();
            DesktopTools.Holding = false;
            _winKeyDownAlone = false;
            _winKeyHeld = false;
        }
    }

    private void UninstallHook()
    {
        Thread? threadToJoin;
        uint tid;
        lock (_hookLock)
        {
            _shutdown = true;
            threadToJoin = _hookThread;
            tid = _hookThreadId;
        }

        if (tid != 0)
        {
            _ = Win32InteropHelper.PostThreadMessageW(tid, WmQuit, IntPtr.Zero, IntPtr.Zero);
        }

        if (threadToJoin is not null && Thread.CurrentThread != threadToJoin)
        {
            try { threadToJoin.Join(TimeSpan.FromMilliseconds(500)); } catch { }
        }

        _switcherVisible = false;
        _tabKeyPair.Reset();
        DesktopTools.Holding = false;
        _winKeyDownAlone = false;
        _winKeyHeld = false;
    }

    private IntPtr HookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        try
        {
            if (_shutdown || App.GamingMode.IsActive)
            {
                _winKeyHeld = _winKeyDownAlone = false;
                if (_switcherVisible)
                {
                    _switcherVisible = false;
                    _window?.CancelAndHide();
                }
                return Win32InteropHelper.CallNextHookEx(_hookId, nCode, wParam, lParam);
            }
            if (nCode >= 0)
            {
            int msg = wParam.ToInt32();
            var info = Marshal.PtrToStructure<Win32InteropHelper.KBDLLHOOKSTRUCT>(lParam);
            int vk = (int)info.vkCode;
            bool isKeyDown = msg == Win32InteropHelper.WM_KEYDOWN || msg == Win32InteropHelper.WM_SYSKEYDOWN;
            bool isKeyUp = msg == Win32InteropHelper.WM_KEYUP || msg == Win32InteropHelper.WM_SYSKEYUP;

            if (vk == 0x20 && ExplorerTools.Space && !_switcherVisible && isKeyDown && !App.GamingMode.IsActive &&
                (Win32InteropHelper.GetAsyncKeyState(0x10) & 0x8000) == 0 &&
                (Win32InteropHelper.GetAsyncKeyState(0x11) & 0x8000) == 0 &&
                (Win32InteropHelper.GetAsyncKeyState(0x12) & 0x8000) == 0 &&
                (Win32InteropHelper.GetAsyncKeyState(0x5B) & 0x8000) == 0 &&
                (Win32InteropHelper.GetAsyncKeyState(0x5C) & 0x8000) == 0)
            {
                if (!_peekDown)
                {
                    _peekDown = true;
                    ThreadPool.QueueUserWorkItem(_ => ExplorerTools.Peek());
                }
            }
            else if (vk == 0x20 && isKeyUp)
            {
                _peekDown = false;
            }
            if (vk == 0x79 && (_moveDown || (ExplorerTools.Drag && isKeyDown && !App.GamingMode.IsActive &&
                (Win32InteropHelper.GetAsyncKeyState(0x11) & 0x8000) != 0 && (Win32InteropHelper.GetAsyncKeyState(0x12) & 0x8000) != 0)))
            {
                if (!_moveDown) _ui?.TryEnqueue(() => ExplorerTools.BeginMove());
                _moveDown = !isKeyUp;
                return (IntPtr)1;
            }
            if (vk == 0x48 && (_holdingH || (_isEnabled && _switcherVisible && isKeyDown)))
            {
                if (isKeyDown && !_holdingH) QueueSwitcher(w => w.ToggleSelectedApp());
                _holdingH = !isKeyUp;
                return (IntPtr)1;
            }
            if (vk == 0x78 && (_repeatDown || (DesktopTools.RepeatEnabled && isKeyDown && !App.GamingMode.IsActive
                && (Win32InteropHelper.GetAsyncKeyState(0x11) & 0x8000) != 0 && (Win32InteropHelper.GetAsyncKeyState(0x12) & 0x8000) != 0)))
            {
                if (isKeyDown && !_repeatDown) _ui?.TryEnqueue(() => DesktopTools.Repeat());
                _repeatDown = !isKeyUp;
                return (IntPtr)1;
            }
            if (vk == 0x77 && DesktopTools.InkEnabled) // F8
            {
                if (isKeyUp && DesktopTools.Holding)
                {
                    DesktopTools.Holding = false;
                    return (IntPtr)1;
                }
                if (isKeyDown && (Win32InteropHelper.GetAsyncKeyState(Win32InteropHelper.VK_CONTROL) & 0x8000) != 0
                    && (Win32InteropHelper.GetAsyncKeyState(Win32InteropHelper.VK_MENU) & 0x8000) != 0)
                {
                    if (!DesktopTools.Holding)
                    {
                        DesktopTools.Holding = true;
                        _ui?.TryEnqueue(() => DesktopTools.Ink());
                    }
                    return (IntPtr)1;
                }
            }
            // 1. Bare Win key tap detection (reveals Dock or opens Spotlight without stuck Win modifier)
            if (vk == Win32InteropHelper.VK_NONAME)
            {
                // Harmless synthetic mask key used to cancel Start Menu cleanly — never alter Win-key tracking
            }
            else if (vk == Win32InteropHelper.VK_LWIN || vk == Win32InteropHelper.VK_RWIN)
            {
                if (isKeyDown)
                {
                    if (!_winKeyHeld)
                    {
                        _winKeyHeld = true;
                        _winKeyDownAlone = true;
                    }
                }
                else if (isKeyUp)
                {
                    _winKeyHeld = false;
                    if (_winKeyDownAlone)
                    {
                        _winKeyDownAlone = false;
                        if (ReplaceWinKeyWithSpotlight && !App.GamingMode.IsActive)
                        {
                            // Inject synthetic VK_NONAME mask key BEFORE letting real Win key-up pass through.
                            // This cancels the Start Menu cleanly while ensuring Windows releases the Win modifier.
                            Win32InteropHelper.SendMaskKeyToCancelStart();
                            ThreadPool.QueueUserWorkItem(_ => SpotlightHotkeyPressed?.Invoke(this, EventArgs.Empty));
                        }
                        else
                        {
                            ThreadPool.QueueUserWorkItem(_ => BareWinKeyTapped?.Invoke(this, EventArgs.Empty));
                        }
                    }
                }
            }
            else if (isKeyDown && _winKeyDownAlone)
            {
                _winKeyDownAlone = false;
            }

            // 2. Caps Lock / Num Lock HUD (zero polling, off-hook thread)
            if (isKeyDown && (vk == Win32InteropHelper.VK_CAPITAL || vk == Win32InteropHelper.VK_NUMLOCK))
            {
                int capturedVk = vk;
                string keyName = vk == Win32InteropHelper.VK_CAPITAL ? "Caps Lock" : "Num Lock";
                // Toggle state flips immediately after this keydown is processed; read on UI/dispatcher thread when available
                // so GetKeyState queries a thread with a live message queue instead of a thread-pool worker.
                var dq = _ui;
                if (dq is not null)
                {
                    _ = Task.Run(async () =>
                    {
                        await Task.Delay(25);
                        dq.TryEnqueue(() =>
                        {
                            bool isOn = (Win32InteropHelper.GetKeyState(capturedVk) & 0x0001) != 0;
                            LockKeyToggled?.Invoke(this, (keyName, isOn));
                        });
                    });
                }
            }

            // 3. Hardware Volume Keys -> Obsidian Volume Flyout (suppress legacy OSD when enabled)
            if (InterceptVolumeKeys && isKeyDown && (vk == Win32InteropHelper.VK_VOLUME_UP || vk == Win32InteropHelper.VK_VOLUME_DOWN || vk == Win32InteropHelper.VK_VOLUME_MUTE))
            {
                int capturedVk = vk;
                ThreadPool.QueueUserWorkItem(_ => HardwareVolumeKeyPressed?.Invoke(this, capturedVk));
                return (IntPtr)1;
            }

            // 3b. Conflict-Free Global Notch Toggle Hotkey (never uses Ctrl+Shift+Space / 1Password)
            if (NotchHotkeyPreset != NotchHotkeyPreset.Disabled && isKeyDown && !App.GamingMode.IsActive)
            {
                bool ctrlDown = (Win32InteropHelper.GetAsyncKeyState(Win32InteropHelper.VK_CONTROL) & 0x8000) != 0;
                bool shiftDown = (Win32InteropHelper.GetAsyncKeyState(Win32InteropHelper.VK_SHIFT) & 0x8000) != 0;
                bool altHeld = ((info.flags & 0x20) != 0) ||
                    ((Win32InteropHelper.GetAsyncKeyState(Win32InteropHelper.VK_MENU) & 0x8000) != 0);

                bool matched = NotchHotkeyPreset switch
                {
                    NotchHotkeyPreset.AltShiftN => vk == Win32InteropHelper.VK_N && altHeld && shiftDown && !ctrlDown,
                    NotchHotkeyPreset.CtrlAltN => vk == Win32InteropHelper.VK_N && ctrlDown && altHeld && !shiftDown,
                    NotchHotkeyPreset.AltShiftSpace => vk == Win32InteropHelper.VK_SPACE && altHeld && shiftDown && !ctrlDown,
                    _ => false
                };

                if (matched)
                {
                    long now = Environment.TickCount64;
                    if (now - Volatile.Read(ref _lastNotchToggleTick) >= 250)
                    {
                        Volatile.Write(ref _lastNotchToggleTick, now);
                        ThreadPool.QueueUserWorkItem(_ => NotchToggleHotkeyPressed?.Invoke(this, EventArgs.Empty));
                    }
                    return (IntPtr)1;
                }
            }

            // 3c. Global Spotlight Command Palette Hotkey (Alt+Space default; never uses Ctrl+Shift+Space / 1Password)
            if (SpotlightHotkeyPreset != SpotlightHotkeyPreset.Disabled && isKeyDown && !App.GamingMode.IsActive)
            {
                bool ctrlDown = (Win32InteropHelper.GetAsyncKeyState(Win32InteropHelper.VK_CONTROL) & 0x8000) != 0;
                bool shiftDown = (Win32InteropHelper.GetAsyncKeyState(Win32InteropHelper.VK_SHIFT) & 0x8000) != 0;
                bool altHeld = (info.flags & 0x20) != 0 || (Win32InteropHelper.GetAsyncKeyState(Win32InteropHelper.VK_MENU) & 0x8000) != 0;

                bool spotMatched = SpotlightHotkeyPreset switch
                {
                    SpotlightHotkeyPreset.AltSpace => vk == Win32InteropHelper.VK_SPACE && altHeld && !ctrlDown && !shiftDown,
                    SpotlightHotkeyPreset.CtrlAltSpace => vk == Win32InteropHelper.VK_SPACE && ctrlDown && altHeld && !shiftDown,
                    SpotlightHotkeyPreset.AltShiftP => vk == Win32InteropHelper.VK_P && altHeld && shiftDown && !ctrlDown,
                    _ => false
                };

                if (spotMatched)
                {
                    long now = Environment.TickCount64;
                    if (now - Volatile.Read(ref _lastSpotlightToggleTick) >= 250)
                    {
                        Volatile.Write(ref _lastSpotlightToggleTick, now);
                        ThreadPool.QueueUserWorkItem(_ => SpotlightHotkeyPressed?.Invoke(this, EventArgs.Empty));
                    }
                    return (IntPtr)1;
                }
            }

            // 3d. Global Window Snap Hotkeys (Ctrl+Alt+Left/Right/Up/Down/C; never touches Ctrl+Shift+Space)
            if (App.Settings.EnableWindowSnapHotkeys && isKeyDown && !App.GamingMode.IsActive)
            {
                bool ctrlDown = (Win32InteropHelper.GetAsyncKeyState(Win32InteropHelper.VK_CONTROL) & 0x8000) != 0;
                bool shiftDown = (Win32InteropHelper.GetAsyncKeyState(Win32InteropHelper.VK_SHIFT) & 0x8000) != 0;
                bool altHeld = (info.flags & 0x20) != 0 || (Win32InteropHelper.GetAsyncKeyState(Win32InteropHelper.VK_MENU) & 0x8000) != 0;

                if (ctrlDown && altHeld && !shiftDown)
                {
                    SnapLayout? snap = vk switch
                    {
                        Win32InteropHelper.VK_LEFT => SnapLayout.LeftHalf,
                        Win32InteropHelper.VK_RIGHT => SnapLayout.RightHalf,
                        Win32InteropHelper.VK_UP => SnapLayout.Maximize,
                        Win32InteropHelper.VK_DOWN => SnapLayout.BottomHalf,
                        Win32InteropHelper.VK_C => SnapLayout.CenterLarge,
                        _ => null
                    };

                    if (snap is { } layout)
                    {
                        ThreadPool.QueueUserWorkItem(_ =>
                        {
                            IntPtr fg = Win32InteropHelper.GetForegroundWindow();
                            if (fg != IntPtr.Zero) WindowSnapService.SnapWindow(fg, layout);
                        });
                        return (IntPtr)1;
                    }
                }
            }

            // 4. Kinetic Orbit Alt+Tab interception (complete key-pair swallow + VK_NONAME Alt masking)
            if (_isEnabled && _ui is not null)
            {
                bool altDown = (info.flags & 0x20) != 0 || (Win32InteropHelper.GetAsyncKeyState(Win32InteropHelper.VK_MENU) & 0x8000) != 0;
                bool ctrlDown = (Win32InteropHelper.GetAsyncKeyState(Win32InteropHelper.VK_CONTROL) & 0x8000) != 0;

                if (vk == Win32InteropHelper.VK_TAB &&
                    _tabKeyPair.ShouldSwallowTab(isKeyDown, isKeyUp, altDown, ctrlDown, _switcherVisible))
                {
                    if (isKeyDown)
                    {
                        bool shiftDown = (Win32InteropHelper.GetAsyncKeyState(Win32InteropHelper.VK_SHIFT) & 0x8000) != 0;
                        int delta = shiftDown ? -1 : 1;
                        if (!_switcherVisible)
                        {
                            _switcherVisible = true;
                            // Send harmless VK_NONAME (0xFC) mask key so stock Windows switcher and app menu bars never trigger on Alt release.
                            ThreadPool.QueueUserWorkItem(_ => Win32InteropHelper.SendMaskKeyToCancelStart());
                            long sid = Interlocked.Increment(ref _switcherSessionId);
                            QueueSwitcher(w => w.ShowAndCycle(delta, sid), create: true, sessionId: sid);
                        }
                        else
                        {
                            QueueSwitcher(w => w.CycleSelection(delta));
                        }
                    }
                    return (IntPtr)1;
                }

                if (_switcherVisible)
                {
                    if (isKeyUp && (vk == Win32InteropHelper.VK_MENU || vk == Win32InteropHelper.VK_LMENU || vk == Win32InteropHelper.VK_RMENU))
                    {
                        bool lAltDown = (Win32InteropHelper.GetAsyncKeyState(Win32InteropHelper.VK_LMENU) & 0x8000) != 0;
                        bool rAltDown = (Win32InteropHelper.GetAsyncKeyState(Win32InteropHelper.VK_RMENU) & 0x8000) != 0;
                        if (SwitcherRelease.ShouldCommit(vk, lAltDown, rAltDown))
                        {
                            _switcherVisible = false;
                            _tabKeyPair.Reset();
                            Win32InteropHelper.SendMaskKeyToCancelStart();
                            long commitSession = Volatile.Read(ref _switcherSessionId);
                            QueueSwitcher(w => w.CommitAndHide(commitSession));
                        }
                    }
                    else if (isKeyDown)
                    {
                        if (!altDown)
                        {
                            // Alt keyup was lost (e.g. UAC / elevated window); recover cleanly without swallowing user keys
                            _switcherVisible = false;
                            long commitSession = Volatile.Read(ref _switcherSessionId);
                            QueueSwitcher(w => w.CommitAndHide(commitSession));
                        }
                        else if (vk == Win32InteropHelper.VK_ESCAPE)
                        {
                            _switcherVisible = false;
                            QueueSwitcher(w => w.CancelAndHide());
                            return (IntPtr)1;
                        }
                        else if (vk == Win32InteropHelper.VK_RETURN)
                        {
                            _switcherVisible = false;
                            long commitSession = Volatile.Read(ref _switcherSessionId);
                            QueueSwitcher(w => w.CommitAndHide(commitSession));
                            return (IntPtr)1;
                        }
                        else if (vk == Win32InteropHelper.VK_LEFT || vk == Win32InteropHelper.VK_UP)
                        {
                            QueueSwitcher(w => w.CycleSelection(-1));
                            return (IntPtr)1;
                        }
                        else if (vk == Win32InteropHelper.VK_RIGHT || vk == Win32InteropHelper.VK_DOWN)
                        {
                            QueueSwitcher(w => w.CycleSelection(1));
                            return (IntPtr)1;
                        }
                    }
                }
            }
        }

        }
        catch (Exception ex)
        {
            Win32InteropHelper.Log($"AltTabHookService.HookCallback error: {ex.Message}");
        }

        return Win32InteropHelper.CallNextHookEx(_hookId, nCode, wParam, lParam);
    }

    public void NotifyHidden(long sessionId = 0)
    {
        if (sessionId == 0 || sessionId == Volatile.Read(ref _switcherSessionId))
        {
            _switcherVisible = false;
            _tabKeyPair.Reset();
        }
    }

    public void Dispose() => UninstallHook();
}
