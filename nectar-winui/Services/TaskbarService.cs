using Nectar.WinUI.Interop;

namespace Nectar.WinUI.Services;

public sealed class TaskbarService
{
    private const int EmergencyHotkeyId = 0x4E54; // 'NT'
    private const uint VkT = 0x54;

    private readonly object _sync = new();
    private bool _hideTaskbar = true;
    private bool _isHidden;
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
            _isHidden = true;
        }
    }

    public void Restore()
    {
        lock (_sync)
        {
            SetTaskbarsVisible(true);
            _isHidden = false;
        }
    }

    public void EmergencyRestore()
    {
        _hideTaskbar = false;
        Restore();
        HideTaskbarChanged?.Invoke(this, false);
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
}
