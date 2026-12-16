using System.Diagnostics;
using System.Runtime.InteropServices;
using Nectar.WinUI.Interop;
using Nectar.WinUI.Windows;

namespace Nectar.WinUI.Services;

public sealed class AltTabHookService : IDisposable
{
    private IntPtr _hookId = IntPtr.Zero;
    private Win32InteropHelper.LowLevelKeyboardProc? _proc;
    private GCHandle _procPin;
    private AltTabWindow? _window;
    private bool _isEnabled = true;
    private bool _switcherVisible;

    public bool IsEnabled
    {
        get => _isEnabled;
        set
        {
            if (_isEnabled == value) return;
            _isEnabled = value;
            if (_isEnabled) InstallHook();
            else UninstallHook();
        }
    }

    public void Initialize(AltTabWindow window, bool enabledByDefault = true)
    {
        _window = window;
        _isEnabled = enabledByDefault;
        if (_isEnabled)
        {
            InstallHook();
        }
    }

    private void InstallHook()
    {
        if (_hookId != IntPtr.Zero) return;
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
            _hookId = Win32InteropHelper.SetWindowsHookExW(Win32InteropHelper.WH_KEYBOARD_LL, _proc, hMod, 0);
            if (_hookId == IntPtr.Zero && _procPin.IsAllocated)
            {
                _procPin.Free();
            }
        }
        catch (Exception ex)
        {
            Win32InteropHelper.Log($"AltTabHookService.InstallHook failed: {ex}");
        }
    }

    private void UninstallHook()
    {
        if (_hookId != IntPtr.Zero)
        {
            _ = Win32InteropHelper.UnhookWindowsHookEx(_hookId);
            _hookId = IntPtr.Zero;
        }
        if (_procPin.IsAllocated)
        {
            _procPin.Free();
        }
        _proc = null;
        _switcherVisible = false;
    }

    private IntPtr HookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0 && _isEnabled && _window is not null)
        {
            int msg = wParam.ToInt32();
            var info = Marshal.PtrToStructure<Win32InteropHelper.KBDLLHOOKSTRUCT>(lParam);
            int vk = (int)info.vkCode;
            bool altDown = (info.flags & 0x20) != 0 || (Win32InteropHelper.GetAsyncKeyState(Win32InteropHelper.VK_MENU) & 0x8000) != 0;

            if ((msg == Win32InteropHelper.WM_SYSKEYDOWN || msg == Win32InteropHelper.WM_KEYDOWN) && vk == Win32InteropHelper.VK_TAB && altDown)
            {
                bool shiftDown = (Win32InteropHelper.GetAsyncKeyState(Win32InteropHelper.VK_SHIFT) & 0x8000) != 0;
                int delta = shiftDown ? -1 : 1;
                if (!_switcherVisible)
                {
                    _switcherVisible = true;
                    _window.ShowAndCycle(delta);
                }
                else
                {
                    _window.CycleSelection(delta);
                }
                return (IntPtr)1;
            }

            if (_switcherVisible)
            {
                if ((msg == Win32InteropHelper.WM_KEYUP || msg == Win32InteropHelper.WM_SYSKEYUP) &&
                    (vk == Win32InteropHelper.VK_MENU || vk == Win32InteropHelper.VK_LMENU || vk == Win32InteropHelper.VK_RMENU))
                {
                    _switcherVisible = false;
                    _window.CommitAndHide();
                }
                else if ((msg == Win32InteropHelper.WM_KEYDOWN || msg == Win32InteropHelper.WM_SYSKEYDOWN) && vk == Win32InteropHelper.VK_ESCAPE)
                {
                    _switcherVisible = false;
                    _window.CancelAndHide();
                    return (IntPtr)1;
                }
                else if ((msg == Win32InteropHelper.WM_KEYDOWN || msg == Win32InteropHelper.WM_SYSKEYDOWN) && vk == Win32InteropHelper.VK_LEFT)
                {
                    _window.CycleSelection(-1);
                    return (IntPtr)1;
                }
                else if ((msg == Win32InteropHelper.WM_KEYDOWN || msg == Win32InteropHelper.WM_SYSKEYDOWN) && vk == Win32InteropHelper.VK_RIGHT)
                {
                    _window.CycleSelection(1);
                    return (IntPtr)1;
                }
            }
        }

        return Win32InteropHelper.CallNextHookEx(_hookId, nCode, wParam, lParam);
    }

    public void NotifyHidden() => _switcherVisible = false;

    public void Dispose() => UninstallHook();
}
