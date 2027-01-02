namespace Nectar.WinUI.Services;

/// <summary>
/// Pure window-metadata matcher and drag-release grace helpers for NekoDrop's corner
/// floating drag pill suppression and global OS file-drag detection.
/// Ported from legacy services.rs (L509-651) with zero Win32 dependency for unit testing.
/// </summary>
public static class NekoDropDragMatcher
{
    public const string NativeDragFloatClassName = "NekoDrop.Shell.Native";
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

    public static bool IsDragFloatClassName(string? className)
    {
        if (string.IsNullOrEmpty(className)) return false;
        return className.Equals(NativeDragFloatClassName, StringComparison.Ordinal)
            || className.StartsWith("HwndWrapper[", StringComparison.Ordinal);
    }

    /// <summary>
    /// Identifies NekoDrop's frameless floating drag pill across both:
    /// 1. NekoDrop v3 native pill: `nekodrop.exe` + class `NekoDrop.Shell.Native` (title may be "NekoDrop") +
    ///    no `WS_CAPTION` + `(WS_EX_TOOLWINDOW | WS_EX_LAYERED)`.
    /// 2. Legacy WPF pill: `nekodrop.exe` + class `HwndWrapper[` + empty title +
    ///    no `WS_CAPTION` + `(WS_EX_TOOLWINDOW | WS_EX_LAYERED)`.
    /// Titled Main/Send/Finder/Confirm/Settings windows and tray menus never match.
    /// </summary>
    public static bool IsDragFloatMeta(
        string? exePath,
        string? className,
        int titleLength,
        uint style,
        uint exStyle)
    {
        if (!IsNekoDropProcessPath(exePath)) return false;
        if (string.IsNullOrEmpty(className)) return false;
        if ((style & WsCaption) != 0) return false;
        if ((exStyle & WsExToolWindow) == 0 || (exStyle & WsExLayered) == 0) return false;

        if (className.Equals(NativeDragFloatClassName, StringComparison.Ordinal))
        {
            return true;
        }

        if (className.StartsWith("HwndWrapper[", StringComparison.Ordinal))
        {
            return titleLength == 0;
        }

        return false;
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
