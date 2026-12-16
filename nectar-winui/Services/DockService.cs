using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Text;
using Microsoft.UI.Xaml.Media.Imaging;
using Nectar.WinUI.Interop;

namespace Nectar.WinUI.Services;

public sealed record DockItem(
    string Key,
    string Title,
    IntPtr Hwnd,
    string? LaunchTarget,
    string FallbackGlyph,
    bool IsPinned,
    bool IsRunning,
    bool IsFocused,
    string? ExecutablePath);

public sealed class DockService
{
    private static readonly (string Key, string Title, string ExeName, string LaunchTarget, string Glyph)[] PinnedDefaults =
    [
        ("explorer", "File Explorer", "explorer", "explorer.exe", "\uE8B7"),
        ("msedge", "Microsoft Edge", "msedge", "msedge.exe", "\uE774"),
        ("windowsterminal", "Terminal", "windowsterminal", "wt.exe", "\uE756"),
        ("notepad", "Notepad", "notepad", "notepad.exe", "\uE70B"),
    ];

    private static readonly HashSet<string> ExcludedClasses = new(StringComparer.OrdinalIgnoreCase)
    {
        "Progman",
        "WorkerW",
        "Shell_TrayWnd",
        "Shell_SecondaryTrayWnd",
        "Windows.UI.Core.CoreWindow",
        "ForegroundStaging",
        "ApplicationManager_DesktopShellWindow",
        "MultitaskingViewFrame",
    };

    private readonly uint _selfPid = (uint)Environment.ProcessId;
    private readonly Dictionary<string, WriteableBitmap?> _iconCache = new(StringComparer.OrdinalIgnoreCase);

    public IReadOnlyList<DockItem> GetSnapshot()
    {
        IntPtr foreground = Win32InteropHelper.GetForegroundWindow();
        var runningWindows = new List<(IntPtr Hwnd, string Title, string? ExePath, string ExeKey)>();

        Win32InteropHelper.EnumWindows((hwnd, _) =>
        {
            if (!IsTaskbarEligibleWindow(hwnd)) return true;

            int len = Win32InteropHelper.GetWindowTextLengthW(hwnd);
            if (len <= 0) return true;

            var titleSb = new StringBuilder(len + 1);
            _ = Win32InteropHelper.GetWindowTextW(hwnd, titleSb, titleSb.Capacity);
            string title = titleSb.ToString().Trim();
            if (string.IsNullOrWhiteSpace(title)) return true;

            Win32InteropHelper.GetWindowThreadProcessId(hwnd, out uint pid);
            string? exePath = Win32InteropHelper.TryGetProcessPath(pid);
            string exeKey = !string.IsNullOrWhiteSpace(exePath)
                ? Path.GetFileNameWithoutExtension(exePath).ToLowerInvariant()
                : $"hwnd:{hwnd.ToInt64()}";

            runningWindows.Add((hwnd, title, exePath, exeKey));
            return true;
        }, IntPtr.Zero);

        var items = new List<DockItem>();
        var consumedHwnds = new HashSet<IntPtr>();

        foreach (var pin in PinnedDefaults)
        {
            var match = runningWindows.FirstOrDefault(w =>
                string.Equals(w.ExeKey, pin.ExeName, StringComparison.OrdinalIgnoreCase) &&
                !consumedHwnds.Contains(w.Hwnd));

            if (match.Hwnd != IntPtr.Zero)
            {
                consumedHwnds.Add(match.Hwnd);
                items.Add(new DockItem(
                    Key: pin.Key,
                    Title: match.Title,
                    Hwnd: match.Hwnd,
                    LaunchTarget: pin.LaunchTarget,
                    FallbackGlyph: pin.Glyph,
                    IsPinned: true,
                    IsRunning: true,
                    IsFocused: match.Hwnd == foreground,
                    ExecutablePath: match.ExePath));
            }
            else
            {
                items.Add(new DockItem(
                    Key: pin.Key,
                    Title: pin.Title,
                    Hwnd: IntPtr.Zero,
                    LaunchTarget: pin.LaunchTarget,
                    FallbackGlyph: pin.Glyph,
                    IsPinned: true,
                    IsRunning: false,
                    IsFocused: false,
                    ExecutablePath: null));
            }
        }

        // Add remaining unpinned running windows (capped at 8 extra to keep dock compact)
        int extraCount = 0;
        foreach (var win in runningWindows)
        {
            if (consumedHwnds.Contains(win.Hwnd)) continue;
            if (extraCount >= 8) break;
            extraCount++;

            items.Add(new DockItem(
                Key: $"{win.ExeKey}:{win.Hwnd.ToInt64()}",
                Title: win.Title,
                Hwnd: win.Hwnd,
                LaunchTarget: win.ExePath,
                FallbackGlyph: "\uE737",
                IsPinned: false,
                IsRunning: true,
                IsFocused: win.Hwnd == foreground,
                ExecutablePath: win.ExePath));
        }

        return items;
    }

    public void ActivateOrLaunch(DockItem item)
    {
        if (item.Hwnd != IntPtr.Zero)
        {
            IntPtr fg = Win32InteropHelper.GetForegroundWindow();
            if (fg == item.Hwnd && !Win32InteropHelper.IsIconic(item.Hwnd))
            {
                _ = Win32InteropHelper.ShowWindow(item.Hwnd, Win32InteropHelper.SW_MINIMIZE);
                return;
            }

            if (Win32InteropHelper.IsIconic(item.Hwnd))
            {
                _ = Win32InteropHelper.ShowWindow(item.Hwnd, Win32InteropHelper.SW_RESTORE);
            }
            _ = Win32InteropHelper.SetForegroundWindow(item.Hwnd);
            return;
        }

        if (!string.IsNullOrWhiteSpace(item.LaunchTarget))
        {
            try
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = item.LaunchTarget,
                    UseShellExecute = true,
                });
            }
            catch
            {
            }
        }
    }

    public WriteableBitmap? GetOrExtractIcon(DockItem item)
    {
        string cacheKey = !string.IsNullOrWhiteSpace(item.ExecutablePath)
            ? item.ExecutablePath
            : item.Key;

        if (_iconCache.TryGetValue(cacheKey, out WriteableBitmap? cached))
        {
            return cached;
        }

        IntPtr hIcon = IntPtr.Zero;
        bool shouldDestroy = false;

        if (item.Hwnd != IntPtr.Zero)
        {
            hIcon = TryGetWindowIcon(item.Hwnd);
        }

        if (hIcon == IntPtr.Zero && !string.IsNullOrWhiteSpace(item.ExecutablePath))
        {
            hIcon = TryGetShellFileIcon(item.ExecutablePath);
            shouldDestroy = hIcon != IntPtr.Zero;
        }

        WriteableBitmap? bitmap = null;
        if (hIcon != IntPtr.Zero)
        {
            try
            {
                bitmap = ConvertHIconToWriteableBitmap(hIcon);
            }
            catch
            {
                bitmap = null;
            }
            finally
            {
                if (shouldDestroy)
                {
                    _ = Win32InteropHelper.DestroyIcon(hIcon);
                }
            }
        }

        if (bitmap is not null || item.IsRunning)
        {
            _iconCache[cacheKey] = bitmap;
        }
        return bitmap;
    }

    private bool IsTaskbarEligibleWindow(IntPtr hwnd)
    {
        if (!Win32InteropHelper.IsWindowVisible(hwnd)) return false;

        Win32InteropHelper.GetWindowThreadProcessId(hwnd, out uint pid);
        if (pid == _selfPid) return false;

        var classSb = new StringBuilder(128);
        _ = Win32InteropHelper.GetClassNameW(hwnd, classSb, classSb.Capacity);
        if (ExcludedClasses.Contains(classSb.ToString())) return false;

        long exStyle = Win32InteropHelper.GetWindowLongPtr(hwnd, Win32InteropHelper.GWL_EXSTYLE).ToInt64();
        bool isAppWindow = (exStyle & Win32InteropHelper.WS_EX_APPWINDOW) != 0;
        bool isToolWindow = (exStyle & Win32InteropHelper.WS_EX_TOOLWINDOW) != 0;
        if (isToolWindow && !isAppWindow) return false;

        IntPtr owner = Win32InteropHelper.GetWindow(hwnd, Win32InteropHelper.GW_OWNER);
        if (owner != IntPtr.Zero && !isAppWindow) return false;

        if (Win32InteropHelper.IsWindowCloaked(hwnd)) return false;

        return true;
    }

    private static IntPtr TryGetWindowIcon(IntPtr hwnd)
    {
        if (Win32InteropHelper.SendMessageTimeoutW(
                hwnd, Win32InteropHelper.WM_GETICON, (IntPtr)Win32InteropHelper.ICON_BIG, IntPtr.Zero,
                Win32InteropHelper.SMTO_ABORTIFHUNG, 100, out IntPtr icon) != IntPtr.Zero && icon != IntPtr.Zero)
        {
            return icon;
        }

        if (Win32InteropHelper.SendMessageTimeoutW(
                hwnd, Win32InteropHelper.WM_GETICON, (IntPtr)Win32InteropHelper.ICON_SMALL2, IntPtr.Zero,
                Win32InteropHelper.SMTO_ABORTIFHUNG, 100, out icon) != IntPtr.Zero && icon != IntPtr.Zero)
        {
            return icon;
        }

        icon = Win32InteropHelper.GetClassLongPtr(hwnd, Win32InteropHelper.GCLP_HICON);
        if (icon != IntPtr.Zero) return icon;

        return Win32InteropHelper.GetClassLongPtr(hwnd, Win32InteropHelper.GCLP_HICONSM);
    }

    private static IntPtr TryGetShellFileIcon(string path)
    {
        var shfi = new Win32InteropHelper.SHFILEINFO();
        IntPtr res = Win32InteropHelper.SHGetFileInfoW(
            path,
            0,
            ref shfi,
            (uint)Marshal.SizeOf<Win32InteropHelper.SHFILEINFO>(),
            Win32InteropHelper.SHGFI_ICON | Win32InteropHelper.SHGFI_LARGEICON);
        return res != IntPtr.Zero ? shfi.hIcon : IntPtr.Zero;
    }

    private static WriteableBitmap? ConvertHIconToWriteableBitmap(IntPtr hIcon)
    {
        if (!Win32InteropHelper.GetIconInfo(hIcon, out var iconInfo)) return null;

        try
        {
            IntPtr hbm = iconInfo.hbmColor != IntPtr.Zero ? iconInfo.hbmColor : iconInfo.hbmMask;
            if (hbm == IntPtr.Zero) return null;

            if (Win32InteropHelper.GetObjectW(hbm, Marshal.SizeOf<Win32InteropHelper.BITMAP>(), out var bmp) == 0)
            {
                return null;
            }

            int width = bmp.bmWidth;
            int height = iconInfo.hbmColor != IntPtr.Zero ? bmp.bmHeight : bmp.bmHeight / 2;
            if (width <= 0 || height <= 0 || width > 256 || height > 256) return null;

            byte[] pixels = new byte[width * height * 4];
            var bmi = new Win32InteropHelper.BITMAPINFOHEADER
            {
                biSize = (uint)Marshal.SizeOf<Win32InteropHelper.BITMAPINFOHEADER>(),
                biWidth = width,
                biHeight = -height, // top-down BGRA
                biPlanes = 1,
                biBitCount = 32,
                biCompression = 0,
            };

            IntPtr hdc = Win32InteropHelper.CreateCompatibleDC(IntPtr.Zero);
            if (hdc == IntPtr.Zero) return null;

            try
            {
                int rows = Win32InteropHelper.GetDIBits(hdc, hbm, 0, (uint)height, pixels, ref bmi, 0);
                if (rows == 0) return null;

                bool hasAlpha = false;
                for (int i = 3; i < pixels.Length; i += 4)
                {
                    if (pixels[i] != 0)
                    {
                        hasAlpha = true;
                        break;
                    }
                }

                if (!hasAlpha)
                {
                    for (int i = 0; i < pixels.Length; i += 4)
                    {
                        bool nonBlack = pixels[i] != 0 || pixels[i + 1] != 0 || pixels[i + 2] != 0;
                        pixels[i + 3] = nonBlack ? (byte)255 : (byte)0;
                    }
                }
            }
            finally
            {
                _ = Win32InteropHelper.DeleteDC(hdc);
            }

            var wb = new WriteableBitmap(width, height);
            using (Stream stream = wb.PixelBuffer.AsStream())
            {
                stream.Write(pixels, 0, pixels.Length);
            }
            wb.Invalidate();
            return wb;
        }
        finally
        {
            if (iconInfo.hbmColor != IntPtr.Zero) _ = Win32InteropHelper.DeleteObject(iconInfo.hbmColor);
            if (iconInfo.hbmMask != IntPtr.Zero) _ = Win32InteropHelper.DeleteObject(iconInfo.hbmMask);
        }
    }
}
