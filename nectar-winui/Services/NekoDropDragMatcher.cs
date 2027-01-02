namespace Nectar.WinUI.Services;

/// <summary>
/// Pure window-metadata matcher and drag-release grace helpers for NekoDrop's corner
/// floating drag pill suppression and global OS file-drag detection.
/// Ported from legacy services.rs (L509-651) with zero Win32 dependency for unit testing.
/// </summary>
public static class NekoDropDragMatcher
{
    public const uint WsCaption = 0x00C00000u;
    public const uint WsExToolWindow = 0x00000080u;
    public const uint WsExLayered = 0x00080000u;
    public const long GlobalDragReleaseGraceMs = 180;

    public static bool IsNekoDropProcessPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        int sep = path.LastIndexOfAny(['\\', '/']);
        string exe = sep >= 0 ? path[(sep + 1)..] : path;
        return exe.Equals("nekodrop.exe", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Identifies NekoDrop's frameless floating drag pill (`NekoDrop.DragFloatWindow`) by its
    /// executable (`nekodrop.exe`), WPF `HwndWrapper[` class, empty title, no `WS_CAPTION`,
    /// and `WS_EX_TOOLWINDOW | WS_EX_LAYERED` flags. Titled Main/Send/Finder/Confirm/Settings
    /// windows and tray menus do not match and remain untouched.
    /// </summary>
    public static bool IsDragFloatMeta(
        string? exePath,
        string? className,
        int titleLength,
        uint style,
        uint exStyle)
    {
        if (!IsNekoDropProcessPath(exePath)) return false;
        if (string.IsNullOrEmpty(className) || !className.StartsWith("HwndWrapper[", StringComparison.Ordinal))
            return false;
        if (titleLength != 0) return false;
        if ((style & WsCaption) != 0) return false;
        return (exStyle & WsExToolWindow) != 0 && (exStyle & WsExLayered) != 0;
    }

    /// <summary>
    /// Pure transition helper for the ~180 ms release grace window so an OLE drop arriving
    /// right after WM_LBUTTONUP still sees global file-drag mode active.
    /// </summary>
    public static bool ShouldExpireGlobalDragRelease(
        bool dragActive,
        bool leftButtonDown,
        long releaseDeadlineMs,
        long nowMs)
    {
        return dragActive && !leftButtonDown && releaseDeadlineMs != 0 && nowMs >= releaseDeadlineMs;
    }
}
