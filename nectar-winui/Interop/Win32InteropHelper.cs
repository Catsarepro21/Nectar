using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace Nectar.WinUI.Interop;

internal static class Win32InteropHelper
{
    public const int GWL_STYLE = -16;
    public const int GWL_EXSTYLE = -20;

    public const long WS_BORDER = 0x00800000L;
    public const long WS_THICKFRAME = 0x00040000L;
    public const long WS_CAPTION = 0x00C00000L;
    public const long WS_DLGFRAME = 0x00400000L;

    public const long WS_EX_TOOLWINDOW = 0x00000080L;
    public const long WS_EX_APPWINDOW = 0x00040000L;
    public const long WS_EX_NOACTIVATE = 0x08000000L;
    public const long WS_EX_LAYERED = 0x00080000L;
    public const uint LWA_ALPHA = 0x00000002;
    public const uint WM_LBUTTONDOWN = 0x0201;
    public const uint WM_LBUTTONUP = 0x0202;

    public static readonly IntPtr HWND_TOPMOST = new(-1);

    public const uint SWP_NOSIZE = 0x0001;
    public const uint SWP_NOMOVE = 0x0002;
    public const uint SWP_NOZORDER = 0x0004;
    public const uint SWP_NOACTIVATE = 0x0010;
    public const uint SWP_FRAMECHANGED = 0x0020;
    public const uint SWP_SHOWWINDOW = 0x0040;

    public const int DWMWA_CLOAK = 13;
    public const int DWMWA_CLOAKED = 14;
    public const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;
    public const int DWMWA_BORDER_COLOR = 34;

    public const int DWMWCP_DONOTROUND = 1;
    public const int DWMWCP_ROUND = 2;
    public const uint DWMWA_COLOR_NONE = 0xFFFFFFFE;

    public const uint DWM_TNP_RECTDESTINATION = 0x00000001;
    public const uint DWM_TNP_OPACITY = 0x00000004;
    public const uint DWM_TNP_VISIBLE = 0x00000008;
    public const uint DWM_TNP_SOURCECLIENTAREAONLY = 0x00000010;

    public const uint MONITOR_DEFAULTTOPRIMARY = 0x00000001;
    public const uint RRF_RT_REG_DWORD = 0x00000010;
    public const uint RRF_RT_REG_SZ = 0x00000002;
    public const uint REG_SZ = 1;
    public const uint KEY_SET_VALUE = 0x0002;
    public const uint KEY_QUERY_VALUE = 0x0001;
    public static readonly IntPtr HKEY_CURRENT_USER = new(unchecked((int)0x80000001));

    public const int SW_HIDE = 0;
    public const int SW_SHOW = 5;
    public const int WINDING = 2;
    public const int SW_SHOWNA = 8;
    public const int SW_SHOWNOACTIVATE = 4;
    public const int SW_MINIMIZE = 6;
    public const int SW_RESTORE = 9;

    public const uint ASFW_ANY = unchecked((uint)-1);
    public const uint BM_CLICK = 0x00F5;

    public const uint GW_OWNER = 4;
    public const uint WM_CLOSE = 0x0010;
    public const uint WM_GETICON = 0x007F;
    public const uint ICON_SMALL = 0;
    public const uint ICON_BIG = 1;
    public const uint ICON_SMALL2 = 2;
    public const int GCLP_HICON = -14;
    public const int GCLP_HICONSM = -34;
    public const uint SMTO_ABORTIFHUNG = 0x0002;

    public const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;
    public const uint SHGFI_ICON = 0x000000100;
    public const uint SHGFI_LARGEICON = 0x000000000;

    public const uint MOD_ALT = 0x0001;
    public const uint MOD_CONTROL = 0x0002;
    public const uint MOD_SHIFT = 0x0004;
    public const uint WM_HOTKEY = 0x0312;

    public const int WH_KEYBOARD_LL = 13;
    public const int WM_KEYDOWN = 0x0100;
    public const int WM_KEYUP = 0x0101;
    public const int WM_SYSKEYDOWN = 0x0104;
    public const int WM_SYSKEYUP = 0x0105;

    public const int VK_TAB = 0x09;
    public const int VK_SHIFT = 0x10;
    public const int VK_CONTROL = 0x11;
    public const int VK_N = 0x4E;
    public const int VK_P = 0x50;
    public const int VK_NONAME = 0xFC;
    public const uint MB_ICONASTERISK = 0x00000040;
    private const uint CRYPTPROTECT_UI_FORBIDDEN = 0x01;
    public const int VK_MENU = 0x12;
    public const int VK_LMENU = 0xA4;
    public const int VK_RMENU = 0xA5;
    public const int VK_ESCAPE = 0x1B;
    public const int VK_LEFT = 0x25;
    public const int VK_RIGHT = 0x27;
    public const int VK_UP = 0x26;
    public const int VK_DOWN = 0x28;
    public const int VK_RETURN = 0x0D;
    public const int VK_C = 0x43;

    public const uint EVENT_SYSTEM_FOREGROUND = 0x0003;
    public const uint EVENT_OBJECT_CREATE = 0x8000;
    public const uint EVENT_OBJECT_DESTROY = 0x8001;
    public const uint EVENT_OBJECT_SHOW = 0x8002;
    public const uint EVENT_OBJECT_HIDE = 0x8003;
    public const uint EVENT_OBJECT_LOCATIONCHANGE = 0x800B;
    public const uint EVENT_OBJECT_NAMECHANGE = 0x800C;
    public const uint EVENT_OBJECT_UNCLOAKED = 0x8018;
    public const uint INPUT_KEYBOARD = 1;
    public const uint KEYEVENTF_KEYUP = 0x0002;
    public const ushort VK_LWIN = 0x5B;
    public const ushort VK_B = 0x42;
    public const ushort VK_SPACE = 0x20;
    public const uint WINEVENT_OUTOFCONTEXT = 0x0000;
    public const uint WINEVENT_SKIPOWNPROCESS = 0x0002;

    public const uint SIID_RECYCLER = 31;
    public const uint SIID_RECYCLERFULL = 32;
    public const uint SHGSI_ICON = 0x000000100;
    public const uint SHGSI_LARGEICON = 0x000000000;
    public const uint SHERB_NOCONFIRMATION = 0x00000001;
    public const uint SHERB_NOPROGRESSUI = 0x00000002;
    public const uint SHERB_NOSOUND = 0x00000004;

    private const long MaxLogBytes = 256 * 1024; // 256 KB cap

    public delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);
    public delegate IntPtr LowLevelKeyboardProc(int nCode, IntPtr wParam, IntPtr lParam);
    public delegate void WinEventDelegate(
        IntPtr hWinEventHook, uint eventType, IntPtr hwnd, int idObject, int idChild, uint dwEventThread, uint dwmsEventTime);

    [StructLayout(LayoutKind.Sequential)]
    public struct POINT
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
        public int Width => Right - Left;
        public int Height => Bottom - Top;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct PSIZE
    {
        public int x;
        public int y;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct MONITORINFO
    {
        public int cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct MARGINS
    {
        public int cxLeftWidth;
        public int cxRightWidth;
        public int cyTopHeight;
        public int cyBottomHeight;
    }

    // Native BOOL fields are 4-byte aligned after the opacity BYTE (48-byte struct).
    [StructLayout(LayoutKind.Sequential)]
    public struct DWM_THUMBNAIL_PROPERTIES
    {
        public uint dwFlags;
        public RECT rcDestination;
        public RECT rcSource;
        public byte opacity;
        [MarshalAs(UnmanagedType.Bool)]
        public bool fVisible;
        [MarshalAs(UnmanagedType.Bool)]
        public bool fSourceClientAreaOnly;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct KBDLLHOOKSTRUCT
    {
        public uint vkCode;
        public uint scanCode;
        public uint flags;
        public uint time;
        public UIntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct SYSTEM_POWER_STATUS
    {
        public byte ACLineStatus;
        public byte BatteryFlag;
        public byte BatteryLifePercent;
        public byte SystemStatusFlag;
        public uint BatteryLifeTime;
        public uint BatteryFullLifeTime;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct MSG
    {
        public IntPtr hwnd;
        public uint message;
        public IntPtr wParam;
        public IntPtr lParam;
        public uint time;
        public POINT pt;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct SHFILEINFO
    {
        public IntPtr hIcon;
        public int iIcon;
        public uint dwAttributes;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string szDisplayName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 80)]
        public string szTypeName;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct ICONINFO
    {
        [MarshalAs(UnmanagedType.Bool)]
        public bool fIcon;
        public int xHotspot;
        public int yHotspot;
        public IntPtr hbmMask;
        public IntPtr hbmColor;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct BITMAP
    {
        public int bmType;
        public int bmWidth;
        public int bmHeight;
        public int bmWidthBytes;
        public ushort bmPlanes;
        public ushort bmBitsPixel;
        public IntPtr bmBits;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct BITMAPINFOHEADER
    {
        public uint biSize;
        public int biWidth;
        public int biHeight;
        public ushort biPlanes;
        public ushort biBitCount;
        public uint biCompression;
        public uint biSizeImage;
        public int biXPelsPerMeter;
        public int biYPelsPerMeter;
        public uint biClrUsed;
        public uint biClrImportant;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct MEMORYSTATUSEX
    {
        public uint dwLength;
        public uint dwMemoryLoad;
        public ulong ullTotalPhys;
        public ulong ullAvailPhys;
        public ulong ullTotalPageFile;
        public ulong ullAvailPageFile;
        public ulong ullTotalVirtual;
        public ulong ullAvailVirtual;
        public ulong ullAvailExtendedVirtual;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct FILETIME
    {
        public uint dwLowDateTime;
        public uint dwHighDateTime;
        public ulong ToUInt64() => ((ulong)dwHighDateTime << 32) | dwLowDateTime;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct SHQUERYRBINFO
    {
        public int cbSize;
        public long i64Size;
        public long i64NumItems;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct SHSTOCKICONINFO
    {
        public uint cbSize;
        public IntPtr hIcon;
        public int iSysImageIndex;
        public int iIcon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string szPath;
    }

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW", SetLastError = true)]
    public static extern IntPtr GetWindowLongPtr(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW", SetLastError = true)]
    public static extern IntPtr SetWindowLongPtr(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

    [DllImport("user32.dll", EntryPoint = "GetClassLongPtrW", SetLastError = true)]
    public static extern IntPtr GetClassLongPtr(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", SetLastError = true)]
    public static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

    [DllImport("user32.dll", SetLastError = true)]
    public static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);

    [DllImport("user32.dll", SetLastError = true)]
    public static extern IntPtr MonitorFromPoint(POINT pt, uint dwFlags);

    [DllImport("user32.dll", SetLastError = true)]
    public static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFO lpmi);

    [DllImport("user32.dll")]
    public static extern uint GetDpiForWindow(IntPtr hwnd);

    [DllImport("gdi32.dll")]
    public static extern IntPtr CreatePolygonRgn(POINT[] lppt, int cPoints, int fnPolyFillMode);

    [DllImport("gdi32.dll")]
    public static extern IntPtr CreateRoundRectRgn(int x1, int y1, int x2, int y2, int cx, int cy);

    [DllImport("gdi32.dll")]
    public static extern IntPtr CreateEllipticRgn(int x1, int y1, int x2, int y2);

    [DllImport("user32.dll")]
    public static extern int SetWindowRgn(IntPtr hWnd, IntPtr hRgn, bool bRedraw);

    [DllImport("user32.dll")]
    public static extern bool GetCursorPos(out POINT lpPoint);

    [DllImport("user32.dll")]
    public static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

    [DllImport("user32.dll")]
    public static extern bool IsZoomed(IntPtr hWnd);

    [DllImport("user32.dll")]
    public static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, bool fAttach);

    [DllImport("user32.dll")]
    public static extern bool AllowSetForegroundWindow(uint dwProcessId);

    [DllImport("user32.dll")]
    public static extern bool BringWindowToTop(IntPtr hWnd);

    [DllImport("kernel32.dll")]
    public static extern uint GetCurrentThreadId();

    [DllImport("user32.dll")]
    public static extern IntPtr SetWinEventHook(
        uint eventMin, uint eventMax, IntPtr hmodWinEventProc, WinEventDelegate lpfnWinEventProc,
        uint idProcess, uint idThread, uint dwFlags);

    [DllImport("user32.dll")]
    public static extern bool UnhookWinEvent(IntPtr hWinEventHook);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX lpBuffer);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool GetSystemTimes(out FILETIME lpIdleTime, out FILETIME lpKernelTime, out FILETIME lpUserTime);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    public static extern int SHQueryRecycleBinW(string? pszRootPath, ref SHQUERYRBINFO pSHQueryRBInfo);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    public static extern int SHEmptyRecycleBinW(IntPtr hwnd, string? pszRootPath, uint dwFlags);

    [DllImport("shell32.dll")]
    public static extern int SHGetStockIconInfo(uint siid, uint uFlags, ref SHSTOCKICONINFO psii);

    [DllImport("dwmapi.dll")]
    public static extern int DwmSetWindowAttribute(IntPtr hwnd, int dwAttribute, ref int pvAttribute, int cbAttribute);

    [DllImport("dwmapi.dll")]
    public static extern int DwmSetWindowAttribute(IntPtr hwnd, int dwAttribute, ref uint pvAttribute, int cbAttribute);

    [DllImport("dwmapi.dll")]
    public static extern int DwmGetWindowAttribute(IntPtr hwnd, int dwAttribute, out int pvAttribute, int cbAttribute);

    [DllImport("dwmapi.dll")]
    public static extern int DwmExtendFrameIntoClientArea(IntPtr hwnd, ref MARGINS pMarInset);

    [DllImport("dwmapi.dll")]
    public static extern int DwmFlush();

    [DllImport("dwmapi.dll")]
    public static extern int DwmRegisterThumbnail(IntPtr dest, IntPtr src, out IntPtr thumb);

    [DllImport("dwmapi.dll")]
    public static extern int DwmUnregisterThumbnail(IntPtr thumb);

    [DllImport("dwmapi.dll")]
    public static extern int DwmUpdateThumbnailProperties(IntPtr hThumbnail, ref DWM_THUMBNAIL_PROPERTIES props);

    [DllImport("dwmapi.dll")]
    public static extern int DwmQueryThumbnailSourceSize(IntPtr thumb, out PSIZE size);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    public static extern int RegGetValueW(
        IntPtr hkey, string? lpSubKey, string? lpValue, uint dwFlags,
        out uint pdwType, out uint pvData, ref uint pcbData);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    public static extern int RegOpenKeyExW(IntPtr hKey, string lpSubKey, uint ulOptions, uint samDesired, out IntPtr phkResult);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    public static extern int RegSetValueExW(IntPtr hKey, string lpValueName, uint Reserved, uint dwType, byte[] lpData, uint cbData);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    public static extern int RegDeleteValueW(IntPtr hKey, string lpValueName);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    public static extern int RegQueryValueExW(IntPtr hKey, string lpValueName, IntPtr lpReserved, out uint lpType, IntPtr lpData, ref uint lpcbData);

    [DllImport("advapi32.dll")]
    public static extern int RegCloseKey(IntPtr hKey);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern IntPtr FindWindowW(string? lpClassName, string? lpWindowName);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern IntPtr FindWindowExW(IntPtr hWndParent, IntPtr hWndChildAfter, string? lpszClass, string? lpszWindow);

    [DllImport("user32.dll")]
    public static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    public static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll")]
    public static extern bool IsIconic(IntPtr hWnd);

    [DllImport("user32.dll")]
    public static extern bool IsWindow(IntPtr hWnd);

    [DllImport("user32.dll", SetLastError = true)]
    public static extern bool SetLayeredWindowAttributes(IntPtr hWnd, uint crKey, byte bAlpha, uint dwFlags);

    [DllImport("user32.dll")]
    public static extern bool GetClientRect(IntPtr hWnd, out RECT lpRect);

    [DllImport("user32.dll")]
    public static extern IntPtr GetDC(IntPtr hWnd);

    [DllImport("user32.dll")]
    public static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);

    [DllImport("gdi32.dll")]
    public static extern uint GetPixel(IntPtr hdc, int nXPos, int nYPos);

    [DllImport("user32.dll")]
    public static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    public static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    public static extern IntPtr GetWindow(IntPtr hWnd, uint uCmd);

    [DllImport("user32.dll")]
    public static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern int GetWindowTextLengthW(IntPtr hWnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern int GetWindowTextW(IntPtr hWnd, StringBuilder lpString, int nMaxCount);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern int GetClassNameW(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);

    [DllImport("user32.dll")]
    public static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll", SetLastError = true)]
    public static extern bool PostMessageW(IntPtr hWnd, uint Msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", SetLastError = true)]
    public static extern IntPtr SendMessageTimeoutW(
        IntPtr hWnd, uint Msg, IntPtr wParam, IntPtr lParam, uint fuFlags, uint uTimeout, out IntPtr lpdwResult);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern IntPtr OpenProcess(uint dwDesiredAccess, bool bInheritHandle, uint dwProcessId);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern bool QueryFullProcessImageNameW(IntPtr hProcess, uint dwFlags, StringBuilder lpExeName, ref uint lpdwSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool CloseHandle(IntPtr hObject);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    public static extern IntPtr GetModuleHandleW(string? lpModuleName);

    [DllImport("kernel32.dll")]
    public static extern bool GetSystemPowerStatus(out SYSTEM_POWER_STATUS lpSystemPowerStatus);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    public static extern uint ExtractIconExW(string lpszFile, int nIconIndex, IntPtr[]? phiconLarge, IntPtr[]? phiconSmall, uint nIcons);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    public static extern IntPtr SHGetFileInfoW(string pszPath, uint dwFileAttributes, ref SHFILEINFO psfi, uint cbFileInfo, uint uFlags);

    [DllImport("user32.dll")]
    public static extern bool GetIconInfo(IntPtr hIcon, out ICONINFO piconinfo);

    [DllImport("user32.dll")]
    public static extern bool DestroyIcon(IntPtr hIcon);

    [DllImport("gdi32.dll")]
    public static extern int GetObjectW(IntPtr hgdiobj, int cbBuffer, out BITMAP lpvObject);

    [DllImport("gdi32.dll")]
    public static extern IntPtr CreateCompatibleDC(IntPtr hdc);

    [DllImport("gdi32.dll")]
    public static extern bool DeleteDC(IntPtr hdc);

    [DllImport("gdi32.dll")]
    public static extern bool DeleteObject(IntPtr ho);

    [DllImport("gdi32.dll")]
    public static extern int GetDIBits(
        IntPtr hdc, IntPtr hbm, uint start, uint cLines, [Out] byte[] lpvBits, ref BITMAPINFOHEADER lpbmi, uint usage);

    [DllImport("user32.dll", SetLastError = true)]
    public static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll", SetLastError = true)]
    public static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    [DllImport("user32.dll")]
    public static extern int GetMessageW(out MSG lpMsg, IntPtr hWnd, uint wMsgFilterMin, uint wMsgFilterMax);

    [StructLayout(LayoutKind.Sequential)]
    public struct INPUT
    {
        public uint type;
        public INPUTUNION u;
    }

    [StructLayout(LayoutKind.Explicit)]
    public struct INPUTUNION
    {
        [FieldOffset(0)] public KEYBDINPUT ki;
        [FieldOffset(0)] public MOUSEINPUT mi;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct KEYBDINPUT
    {
        public ushort wVk;
        public ushort wScan;
        public uint dwFlags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct MOUSEINPUT
    {
        public int dx;
        public int dy;
        public uint mouseData;
        public uint dwFlags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [DllImport("user32.dll", SetLastError = true)]
    public static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);

    /// <summary>
    /// Injects a harmless synthetic VK_NONAME (0xFC) down+up keystroke so Windows cancels
    /// Start Menu activation on bare Win-key release while allowing the real Win key-up
    /// to pass through cleanly without ever leaving the Win modifier stuck.
    /// </summary>
    public static void SendMaskKeyToCancelStart()
    {
        var inputs = new INPUT[2];
        inputs[0].type = INPUT_KEYBOARD;
        inputs[0].u.ki = new KEYBDINPUT { wVk = VK_NONAME, dwFlags = 0 };
        inputs[1].type = INPUT_KEYBOARD;
        inputs[1].u.ki = new KEYBDINPUT { wVk = VK_NONAME, dwFlags = KEYEVENTF_KEYUP };
        _ = SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<INPUT>());
    }

    [DllImport("user32.dll", SetLastError = true)]
    public static extern IntPtr SetWindowsHookExW(int idHook, LowLevelKeyboardProc lpfn, IntPtr hMod, uint dwThreadId);

    [DllImport("user32.dll", SetLastError = true)]
    public static extern bool UnhookWindowsHookEx(IntPtr hhk);

    [DllImport("user32.dll")]
    public static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    public static extern short GetAsyncKeyState(int vKey);

    /// <summary>
    /// Applies a Win32 HRGN to a window and frees the region if SetWindowRgn fails (preventing GDI leaks).
    /// On success, Windows takes ownership of the HRGN.
    /// </summary>
    public static bool ApplyWindowRegion(IntPtr hwnd, IntPtr rgn, bool redraw = true)
    {
        if (rgn == IntPtr.Zero) return false;
        if (SetWindowRgn(hwnd, rgn, redraw) == 0)
        {
            _ = DeleteObject(rgn);
            return false;
        }
        return true;
    }

    /// <summary>
    /// Writes fatal/unhandled error entries to %LOCALAPPDATA%\Nectar\winui.log, capped at 256 KB.
    /// Never call for routine info/debug ticks.
    /// </summary>
    public static void Log(string message)
    {
        try
        {
            string dir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Nectar");
            Directory.CreateDirectory(dir);
            string logPath = Path.Combine(dir, "winui.log");
            if (File.Exists(logPath) && new FileInfo(logPath).Length > MaxLogBytes)
            {
                File.WriteAllText(logPath, string.Empty);
            }
            File.AppendAllText(logPath, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] {message}{Environment.NewLine}");
        }
        catch { }
    }

    public static void ApplyBorderlessOverlayStyles(IntPtr hwnd, int cornerPreference, bool nonActivating = true)
    {
        long style = GetWindowLongPtr(hwnd, GWL_STYLE).ToInt64();
        style &= ~(WS_BORDER | WS_THICKFRAME | WS_CAPTION | WS_DLGFRAME);
        SetWindowLongPtr(hwnd, GWL_STYLE, new IntPtr(style));

        long exStyle = GetWindowLongPtr(hwnd, GWL_EXSTYLE).ToInt64();
        exStyle |= WS_EX_TOOLWINDOW;
        if (nonActivating) exStyle |= WS_EX_NOACTIVATE;
        exStyle &= ~WS_EX_APPWINDOW;
        SetWindowLongPtr(hwnd, GWL_EXSTYLE, new IntPtr(exStyle));

        uint noBorder = DWMWA_COLOR_NONE;
        _ = DwmSetWindowAttribute(hwnd, DWMWA_BORDER_COLOR, ref noBorder, sizeof(uint));

        int pref = cornerPreference;
        _ = DwmSetWindowAttribute(hwnd, DWMWA_WINDOW_CORNER_PREFERENCE, ref pref, sizeof(int));

        ExtendFrameForAcrylic(hwnd);
        _ = SetWindowPos(hwnd, HWND_TOPMOST, 0, 0, 0, 0,
            SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | SWP_FRAMECHANGED);
    }

    public static void ExtendFrameForAcrylic(IntPtr hwnd)
    {
        var margins = new MARGINS { cxLeftWidth = -1, cxRightWidth = -1, cyTopHeight = -1, cyBottomHeight = -1 };
        _ = DwmExtendFrameIntoClientArea(hwnd, ref margins);
    }

    public static MONITORINFO GetPrimaryMonitorInfo(IntPtr hwnd)
    {
        IntPtr monitor = MonitorFromWindow(hwnd, MONITOR_DEFAULTTOPRIMARY);
        return GetMonitorInfoOrFallback(monitor);
    }

    public static MONITORINFO GetMonitorInfoFromPoint(int x, int y)
    {
        IntPtr monitor = MonitorFromPoint(new POINT { X = x, Y = y }, MONITOR_DEFAULTTOPRIMARY);
        return GetMonitorInfoOrFallback(monitor);
    }

    [DllImport("shcore.dll")]
    private static extern int GetDpiForMonitor(IntPtr hmonitor, int dpiType, out uint dpiX, out uint dpiY);

    public static double GetScaleFactorForMonitor(IntPtr hMonitor)
    {
        try
        {
            if (hMonitor != IntPtr.Zero && GetDpiForMonitor(hMonitor, 0 /* MDT_EFFECTIVE_DPI */, out uint dpiX, out _) == 0 && dpiX >= 48)
            {
                return dpiX / 96.0;
            }
        }
        catch { }
        return 1.0;
    }

    public static MONITORINFO GetMonitorInfoFromCursor()
    {
        if (GetCursorPos(out var pt))
        {
            return GetMonitorInfoFromPoint(pt.X, pt.Y);
        }
        return GetPrimaryMonitorInfo(IntPtr.Zero);
    }

    public static (MONITORINFO Monitor, double ScaleFactor) GetMonitorAndScaleFromCursor()
    {
        IntPtr hMon = IntPtr.Zero;
        if (GetCursorPos(out var pt))
        {
            hMon = MonitorFromPoint(new POINT { X = pt.X, Y = pt.Y }, MONITOR_DEFAULTTOPRIMARY);
        }
        if (hMon == IntPtr.Zero)
        {
            hMon = MonitorFromPoint(new POINT { X = 0, Y = 0 }, MONITOR_DEFAULTTOPRIMARY);
        }
        return (GetMonitorInfoOrFallback(hMon), GetScaleFactorForMonitor(hMon));
    }

    private static MONITORINFO GetMonitorInfoOrFallback(IntPtr monitor)
    {
        var info = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
        if (monitor != IntPtr.Zero && GetMonitorInfo(monitor, ref info) &&
            info.rcMonitor.Right > info.rcMonitor.Left &&
            info.rcMonitor.Bottom > info.rcMonitor.Top)
        {
            return info;
        }
        info.rcMonitor = new RECT { Left = 0, Top = 0, Right = 1920, Bottom = 1080 };
        info.rcWork = new RECT { Left = 0, Top = 0, Right = 1920, Bottom = 1040 };
        return info;
    }

    public static double GetScaleFactor(IntPtr hwnd)
    {
        uint dpi = GetDpiForWindow(hwnd);
        return dpi == 0 ? 1.0 : dpi / 96.0;
    }

    public static bool TryReadDwmAccentDword(out uint abgr)
    {
        uint size = sizeof(uint);
        int status = RegGetValueW(
            HKEY_CURRENT_USER, @"Software\Microsoft\Windows\DWM", "AccentColor",
            RRF_RT_REG_DWORD, out _, out abgr, ref size);
        return status == 0;
    }

    public static bool IsWindowCloaked(IntPtr hwnd)
    {
        int hr = DwmGetWindowAttribute(hwnd, DWMWA_CLOAKED, out int cloaked, sizeof(int));
        return hr == 0 && cloaked != 0;
    }

    public static void CloakProcessWindows(string processNameWithoutExt)
    {
        try
        {
            var pids = new HashSet<uint>();
            Process[] procs = Process.GetProcessesByName(processNameWithoutExt);
            try
            {
                foreach (var proc in procs) pids.Add((uint)proc.Id);
            }
            finally
            {
                foreach (var proc in procs) proc.Dispose();
            }
            if (pids.Count == 0) return;
            int cloak = 1;
            EnumWindowsProc cb = (hwnd, lParam) =>
            {
                GetWindowThreadProcessId(hwnd, out uint pid);
                if (pids.Contains(pid))
                {
                    DwmSetWindowAttribute(hwnd, DWMWA_CLOAK, ref cloak, sizeof(int));
                    ShowWindow(hwnd, SW_HIDE);
                }
                return true;
            };
            EnumWindows(cb, IntPtr.Zero);
            GC.KeepAlive(cb);
        }
        catch { }
    }

    public const int VK_CAPITAL = 0x14;
    public const int VK_NUMLOCK = 0x90;
    public const int VK_RWIN = 0x5C;
    public const int VK_VOLUME_MUTE = 0xAD;
    public const int VK_VOLUME_DOWN = 0xAE;
    public const int VK_VOLUME_UP = 0xAF;

    public const uint WM_COPYDATA = 0x004A;

    public const int QUNS_NOT_PRESENT = 1;
    public const int QUNS_BUSY = 2;
    public const int QUNS_RUNNING_D3D_FULL_SCREEN = 3;
    public const int QUNS_PRESENTATION_MODE = 4;
    public const int QUNS_ACCEPTS_NOTIFICATIONS = 5;

    [StructLayout(LayoutKind.Sequential)]
    public struct COPYDATASTRUCT
    {
        public IntPtr dwData;
        public int cbData;
        public IntPtr lpData;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct LASTINPUTINFO
    {
        public uint cbSize;
        public uint dwTime;
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetLastInputInfo(ref LASTINPUTINFO plii);

    public static double GetSystemIdleSeconds()
    {
        try
        {
            var info = new LASTINPUTINFO { cbSize = (uint)Marshal.SizeOf<LASTINPUTINFO>() };
            if (!GetLastInputInfo(ref info)) return 0.0;
            uint elapsedMs = unchecked((uint)Environment.TickCount - info.dwTime);
            return elapsedMs / 1000.0;
        }
        catch
        {
            return 0.0;
        }
    }

    [DllImport("user32.dll")]
    public static extern short GetKeyState(int nVirtKey);

    [DllImport("shell32.dll")]
    public static extern int SHQueryUserNotificationState(out int pquns);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool LockWorkStation();

    [DllImport("powrprof.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool SetSuspendState(
        [MarshalAs(UnmanagedType.Bool)] bool hibernate,
        [MarshalAs(UnmanagedType.Bool)] bool forceCritical,
        [MarshalAs(UnmanagedType.Bool)] bool disableWakeEvent);

    public static string GetWindowProcessName(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return string.Empty;
        _ = GetWindowThreadProcessId(hwnd, out uint pid);
        if (pid == 0) return string.Empty;
        string? path = TryGetProcessPath(pid);
        return string.IsNullOrWhiteSpace(path)
            ? string.Empty
            : Path.GetFileName(path).ToLowerInvariant();
    }

    /// <summary>
    /// Creates a flush-top bezel notch HRGN with concave top-bezel shoulders (earRadiusPx)
    /// and rounded bottom corners (bottomRadiusPx) positioned at (pillLeftPx, 0).
    /// Caller must hand ownership to SetWindowRgn via ApplyWindowRegion.
    /// </summary>
    public static IntPtr CreateNotchRegion(int pillLeftPx, int pillWidthPx, int pillHeightPx, int bottomRadiusPx, int earRadiusPx)
    {
        int ear = Math.Clamp(earRadiusPx, 0, Math.Min(pillWidthPx / 4, pillHeightPx / 2));
        int br = Math.Clamp(bottomRadiusPx, 4, Math.Min((pillWidthPx - ear * 2) / 2, pillHeightPx - ear));
        int x0 = pillLeftPx;
        int x1 = pillLeftPx + pillWidthPx;
        int bodyLeft = x0 + ear;
        int bodyRight = x1 - ear;
        int h = Math.Max(16, pillHeightPx);

        var pts = new List<POINT>(64);
        const int segs = 8;

        // Top-left outer flare point (y = 0)
        pts.Add(new POINT { X = x0, Y = 0 });

        // Left concave bezel shoulder: cubic from (x0, 0) -> (bodyLeft, ear) curving inward
        if (ear > 0)
        {
            for (int i = 1; i <= segs; i++)
            {
                double t = i / (double)segs;
                double u = 1.0 - t;
                // Control points pull toward (bodyLeft, 0) for crisp inverted bezel flare
                double px = u * u * x0 + 2 * u * t * bodyLeft + t * t * bodyLeft;
                double py = u * u * 0 + 2 * u * t * 0 + t * t * ear;
                pts.Add(new POINT { X = (int)Math.Round(px), Y = (int)Math.Round(py) });
            }
        }

        // Left vertical edge down to bottom-left arc start
        pts.Add(new POINT { X = bodyLeft, Y = h - br });

        // Bottom-left rounded corner
        for (int i = 1; i <= segs; i++)
        {
            double angle = Math.PI - (i / (double)segs) * (Math.PI / 2.0); // PI -> PI/2
            int px = (int)Math.Round(bodyLeft + br + Math.Cos(angle) * br);
            int py = (int)Math.Round(h - br + Math.Sin(angle) * br);
            pts.Add(new POINT { X = px, Y = py });
        }

        // Bottom horizontal edge to bottom-right arc start
        pts.Add(new POINT { X = bodyRight - br, Y = h });

        // Bottom-right rounded corner
        for (int i = 1; i <= segs; i++)
        {
            double angle = (Math.PI / 2.0) - (i / (double)segs) * (Math.PI / 2.0); // PI/2 -> 0
            int px = (int)Math.Round(bodyRight - br + Math.Cos(angle) * br);
            int py = (int)Math.Round(h - br + Math.Sin(angle) * br);
            pts.Add(new POINT { X = px, Y = py });
        }

        // Right vertical edge up to right concave shoulder
        pts.Add(new POINT { X = bodyRight, Y = ear });

        // Right concave bezel shoulder: (bodyRight, ear) -> (x1, 0)
        if (ear > 0)
        {
            for (int i = 1; i <= segs; i++)
            {
                double t = i / (double)segs;
                double u = 1.0 - t;
                double px = u * u * bodyRight + 2 * u * t * bodyRight + t * t * x1;
                double py = u * u * ear + 2 * u * t * 0 + t * t * 0;
                pts.Add(new POINT { X = (int)Math.Round(px), Y = (int)Math.Round(py) });
            }
        }
        else
        {
            pts.Add(new POINT { X = x1, Y = 0 });
        }

        return CreatePolygonRgn(pts.ToArray(), pts.Count, 2); // WINDING = 2 (safe for quadratic bezier ear curves)
    }

    public static string? TryGetProcessPath(uint pid)
    {
        IntPtr hProc = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (hProc == IntPtr.Zero) return null;
        try
        {
            var sb = new StringBuilder(1024);
            uint len = (uint)sb.Capacity;
            return QueryFullProcessImageNameW(hProc, 0, sb, ref len) ? sb.ToString() : null;
        }
        finally
        {
            CloseHandle(hProc);
        }
    }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool MessageBeep(uint uType);

    [StructLayout(LayoutKind.Sequential)]
    private struct DATA_BLOB
    {
        public int cbData;
        public IntPtr pbData;
    }

    [DllImport("crypt32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptProtectData(
        ref DATA_BLOB pDataIn,
        string? szDataDescr,
        IntPtr pOptionalEntropy,
        IntPtr pvReserved,
        IntPtr pPromptStruct,
        uint dwFlags,
        out DATA_BLOB pDataOut);

    [DllImport("crypt32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptUnprotectData(
        ref DATA_BLOB pDataIn,
        IntPtr ppszDataDescr,
        IntPtr pOptionalEntropy,
        IntPtr pvReserved,
        IntPtr pPromptStruct,
        uint dwFlags,
        out DATA_BLOB pDataOut);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr LocalFree(IntPtr hMem);

    /// <summary>
    /// Encrypts a short secret string using Windows per-user DPAPI (CryptProtectData).
    /// Returns base64 ciphertext, or null on failure.
    /// </summary>
    public static string? ProtectSecret(string plainText)
    {
        if (string.IsNullOrEmpty(plainText)) return null;
        byte[] raw = Encoding.UTF8.GetBytes(plainText);
        IntPtr inPtr = Marshal.AllocHGlobal(raw.Length);
        try
        {
            Marshal.Copy(raw, 0, inPtr, raw.Length);
            var inBlob = new DATA_BLOB { cbData = raw.Length, pbData = inPtr };
            if (!CryptProtectData(ref inBlob, "Nectar", IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, CRYPTPROTECT_UI_FORBIDDEN, out var outBlob))
            {
                return null;
            }
            try
            {
                byte[] encrypted = new byte[outBlob.cbData];
                Marshal.Copy(outBlob.pbData, encrypted, 0, outBlob.cbData);
                return Convert.ToBase64String(encrypted);
            }
            finally
            {
                if (outBlob.pbData != IntPtr.Zero) LocalFree(outBlob.pbData);
            }
        }
        catch
        {
            return null;
        }
        finally
        {
            Marshal.FreeHGlobal(inPtr);
        }
    }

    public const uint WDA_NONE = 0x00000000;
    public const uint WDA_EXCLUDEFROMCAPTURE = 0x00000011;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowDisplayAffinity(IntPtr hWnd, uint dwAffinity);

    public static void SetExcludeFromCapture(IntPtr hwnd, bool exclude)
    {
        if (hwnd == IntPtr.Zero) return;
        try
        {
            SetWindowDisplayAffinity(hwnd, exclude ? WDA_EXCLUDEFROMCAPTURE : WDA_NONE);
        }
        catch { }
    }

    /// <summary>
    /// Decrypts a base64 DPAPI blob produced by ProtectSecret for the current Windows user.
    /// </summary>
    public static string? UnprotectSecret(string protectedBase64)
    {
        if (string.IsNullOrWhiteSpace(protectedBase64)) return null;
        byte[] encrypted;
        try
        {
            encrypted = Convert.FromBase64String(protectedBase64.Trim());
        }
        catch
        {
            return null;
        }
        if (encrypted.Length == 0) return null;

        IntPtr inPtr = Marshal.AllocHGlobal(encrypted.Length);
        try
        {
            Marshal.Copy(encrypted, 0, inPtr, encrypted.Length);
            var inBlob = new DATA_BLOB { cbData = encrypted.Length, pbData = inPtr };
            if (!CryptUnprotectData(ref inBlob, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, CRYPTPROTECT_UI_FORBIDDEN, out var outBlob))
            {
                return null;
            }
            try
            {
                byte[] plain = new byte[outBlob.cbData];
                Marshal.Copy(outBlob.pbData, plain, 0, outBlob.cbData);
                return Encoding.UTF8.GetString(plain);
            }
            finally
            {
                if (outBlob.pbData != IntPtr.Zero) LocalFree(outBlob.pbData);
            }
        }
        catch
        {
            return null;
        }
        finally
        {
            Marshal.FreeHGlobal(inPtr);
        }
    }

    public const uint WM_QUIT = 0x0012;
    public const uint WM_SETTINGCHANGE = 0x001A;
    public const uint WM_DISPLAYCHANGE = 0x007E;
    public const uint WM_DPICHANGED = 0x02E0;

    [DllImport("user32.dll", SetLastError = true)]
    public static extern bool PostThreadMessageW(uint idThread, uint Msg, IntPtr wParam, IntPtr lParam);

    private delegate IntPtr SubclassProc(IntPtr hWnd, uint uMsg, IntPtr wParam, IntPtr lParam, UIntPtr uIdSubclass, UIntPtr dwRefData);

    [DllImport("comctl32.dll", SetLastError = true)]
    private static extern bool SetWindowSubclass(IntPtr hWnd, SubclassProc pfnSubclass, UIntPtr uIdSubclass, UIntPtr dwRefData);

    [DllImport("comctl32.dll", SetLastError = true)]
    private static extern bool RemoveWindowSubclass(IntPtr hWnd, SubclassProc pfnSubclass, UIntPtr uIdSubclass);

    [DllImport("comctl32.dll")]
    private static extern IntPtr DefSubclassProc(IntPtr hWnd, uint uMsg, IntPtr wParam, IntPtr lParam);

    /// <summary>
    /// Pinned ComCtl32 window subclass listener for WM_DISPLAYCHANGE, WM_DPICHANGED, and WM_SETTINGCHANGE.
    /// Zero background timers; disposes cleanly on Window.Closed.
    /// </summary>
    public sealed class DisplayChangeWatcher : IDisposable
    {
        [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern uint RegisterWindowMessageW(string name);
        internal static readonly uint TaskbarCreated = RegisterWindowMessageW("TaskbarCreated");
        private readonly Action? _onExplorerRestart;
        private readonly Action? _onTopologyChanged;
        private const uint WM_POWERBROADCAST = 0x0218;
        private const int PBT_APMRESUMESUSPEND = 0x0007;
        private const int PBT_APMRESUMEAUTOMATIC = 0x0012;

        private readonly IntPtr _hwnd;
        private readonly UIntPtr _id;
        private readonly Action _onDisplayOrDpiChanged;
        private readonly Action? _onSystemResume;
        private SubclassProc? _proc;
        private GCHandle _pin;
        private bool _attached;

        public DisplayChangeWatcher(IntPtr hwnd, uint subclassId, Action onDisplayOrDpiChanged, Action? onSystemResume = null,
            Action? onExplorerRestart = null, Action? onTopologyChanged = null)
        {
            _hwnd = hwnd;
            _id = new UIntPtr(subclassId);
            _onDisplayOrDpiChanged = onDisplayOrDpiChanged;
            _onSystemResume = onSystemResume;
            _onExplorerRestart = onExplorerRestart;
            _onTopologyChanged = onTopologyChanged;

            if (_hwnd == IntPtr.Zero) return;
            _proc = OnMessage;
            _pin = GCHandle.Alloc(_proc);
            _attached = SetWindowSubclass(_hwnd, _proc, _id, UIntPtr.Zero);
            if (!_attached && _pin.IsAllocated)
            {
                _pin.Free();
                _proc = null;
            }
        }

        private IntPtr OnMessage(IntPtr hWnd, uint uMsg, IntPtr wParam, IntPtr lParam, UIntPtr uIdSubclass, UIntPtr dwRefData)
        {
            if (uMsg == 0x0016 && wParam != IntPtr.Zero) // WM_ENDSESSION
                App.CleanupGlobalHooks();
            IntPtr res = DefSubclassProc(hWnd, uMsg, wParam, lParam);
            if (uMsg == TaskbarCreated && TaskbarCreated != 0)
            {
                try { _onExplorerRestart?.Invoke(); } catch { }
            }
            if (uMsg == WM_DISPLAYCHANGE)
            {
                try { _onTopologyChanged?.Invoke(); } catch { }
            }
            if (uMsg == WM_DISPLAYCHANGE || uMsg == WM_DPICHANGED || uMsg == WM_SETTINGCHANGE)
            {
                try { _onDisplayOrDpiChanged(); } catch { }
            }
            else if (uMsg == WM_POWERBROADCAST && _onSystemResume is not null)
            {
                int wp = wParam.ToInt32();
                if (wp == PBT_APMRESUMEAUTOMATIC || wp == PBT_APMRESUMESUSPEND)
                {
                    try { _onSystemResume(); } catch { }
                }
            }
            return res;
        }

        public void Dispose()
        {
            if (_attached && _proc is not null && _hwnd != IntPtr.Zero)
            {
                try { _ = RemoveWindowSubclass(_hwnd, _proc, _id); } catch { }
                _attached = false;
            }
            if (_pin.IsAllocated) _pin.Free();
            _proc = null;
        }
    }
}
