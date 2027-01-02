namespace Nectar.WinUI.Services;

public enum FlyoutTriggerKind
{
    KeyOrWheel,
    EdgeReveal,
    PointerExit
}

/// <summary>
/// Pure, deterministic ergonomics and intuition rules shared across the Nectar WinUI 3 shell
/// (Dynamic Island, Dock, DockPreview, Edge Flyouts, Spotlight, and Orbit Alt+Tab).
/// </summary>
public static class ShellIntuitionEngine
{
    public const int IslandHoverIntentMs = 190;
    public const int CaughtFileAutoPeekMs = 5500;
    public const int PostDragCollapseMs = 300;
    public const double FreshCaughtFileWindowSeconds = 30.0;
    public const double ClipboardScreenshotDedupSeconds = 1.5;

    public const int DockPreviewHideGraceMs = 260;

    public const int FlyoutKeyOrWheelDwellMs = 2200;
    public const int FlyoutEdgeRevealDwellMs = 2200;
    public const int FlyoutPointerExitDwellMs = 550;

    public const int TabStatus = 0;
    public const int TabMedia = 1;
    public const int TabControls = 2;
    public const int TabClips = 3;
    public const int TabFocus = 4;
    public const int TabDrop = 5;
    public const int TabAlerts = 6;
    public const int TabCalendar = 7;
    public const int TabPhone = 8;
    public const int TabShelf = 9;

    /// <summary>
    /// Canonical left-to-right visual tab order in the Dynamic Island rail:
    /// Status (0), Media (1), Controls (2), Clips (3), Focus (4), Shelf (9), Drop (5), Phone (8), Alerts (6), Calendar (7).
    /// </summary>
    public static readonly int[] IslandVisualTabOrder = [0, 1, 2, 3, 4, 9, 5, 8, 6, 7];

    /// <summary>
    /// Priority-based contextual tab selection when opening the Dynamic Island:
    /// 1. Active global OS file drag -> Drop (5) for instant AirDrop prompt
    /// 2. Freshly caught screenshot/download (within 30s) -> Shelf (9)
    /// 3. Active playing media (not merely paused) -> Media (1)
    /// 4. Active Focus timer running -> Focus (4)
    /// 5. Unread BlueBubbles/Alerts waiting -> Alerts (6)
    /// 6. Fallback -> Status (0)
    /// </summary>
    public static int ResolveContextualOpenTab(
        bool hasFreshCaughtFile,
        bool isMediaPlaying,
        bool isFocusRunning,
        int unreadAlertsCount,
        bool isGlobalOsFileDragActive = false)
    {
        if (isGlobalOsFileDragActive) return TabDrop;
        if (hasFreshCaughtFile) return TabShelf;
        if (isMediaPlaying) return TabMedia;
        if (isFocusRunning) return TabFocus;
        if (unreadAlertsCount > 0) return TabAlerts;
        return TabStatus;
    }

    public static bool IsFreshCaughtFile(
        DateTimeOffset? lastCaughtUtc,
        DateTimeOffset nowUtc,
        double windowSeconds = FreshCaughtFileWindowSeconds)
    {
        if (!lastCaughtUtc.HasValue) return false;
        double elapsed = (nowUtc - lastCaughtUtc.Value).TotalSeconds;
        return elapsed >= 0.0 && elapsed <= windowSeconds;
    }

    /// <summary>
    /// Steps to the next or previous tab strictly following <see cref="IslandVisualTabOrder"/>
    /// so Alerts (6) and Calendar (7) are never silently skipped.
    /// </summary>
    public static int StepVisualTab(int activeTab, int wheelDelta)
    {
        if (wheelDelta == 0) return activeTab;
        int curIdx = Array.IndexOf(IslandVisualTabOrder, activeTab);
        if (curIdx < 0)
        {
            return wheelDelta < 0 ? IslandVisualTabOrder[0] : IslandVisualTabOrder[^1];
        }
        int step = wheelDelta < 0 ? 1 : -1;
        int nextIdx = (curIdx + step + IslandVisualTabOrder.Length) % IslandVisualTabOrder.Length;
        return IslandVisualTabOrder[nextIdx];
    }

    /// <summary>
    /// Suppresses hover-expand if any mouse button is already held down (e.g. selecting text or
    /// dragging browser tabs near the top edge), unless an OS file drag is entering the Drop zone.
    /// </summary>
    public static bool ShouldSuppressHoverExpand(
        bool leftButtonDown,
        bool rightButtonDown,
        bool middleButtonDown,
        bool isOsFileDragEntering)
    {
        if (isOsFileDragEntering) return false;
        return leftButtonDown || rightButtonDown || middleButtonDown;
    }

    /// <summary>
    /// Maps a transient banner/toast to its owning Dynamic Island tab so clicking a banner
    /// opens its context instead of dead-collapsing the notch.
    /// </summary>
    public static int ResolveBannerTargetTab(string? appName, string? title, string? body, int? explicitTargetTab = null)
    {
        if (explicitTargetTab.HasValue) return explicitTargetTab.Value;
        string combined = $"{appName} {title} {body}";
        if (combined.Contains("NekoDrop", StringComparison.OrdinalIgnoreCase)
            || combined.Contains("AirDrop", StringComparison.OrdinalIgnoreCase))
        {
            return TabDrop;
        }
        if (combined.Contains("Screenshot", StringComparison.OrdinalIgnoreCase)
            || combined.Contains("Download", StringComparison.OrdinalIgnoreCase)
            || combined.Contains("Drop shelf", StringComparison.OrdinalIgnoreCase)
            || combined.Contains("Shelf", StringComparison.OrdinalIgnoreCase))
        {
            return TabShelf;
        }
        if (combined.Contains("Now Playing", StringComparison.OrdinalIgnoreCase)
            || combined.Contains("Spotify", StringComparison.OrdinalIgnoreCase))
        {
            return TabMedia;
        }
        if (combined.Contains("iMessage", StringComparison.OrdinalIgnoreCase)
            || combined.Contains("BlueBubbles", StringComparison.OrdinalIgnoreCase)
            || combined.Contains("Alerts", StringComparison.OrdinalIgnoreCase))
        {
            return TabAlerts;
        }
        if (combined.Contains("Clipboard", StringComparison.OrdinalIgnoreCase)
            || combined.Contains("Clean Copy", StringComparison.OrdinalIgnoreCase))
        {
            return TabClips;
        }
        if (combined.Contains("Focus", StringComparison.OrdinalIgnoreCase))
        {
            return TabFocus;
        }
        if (combined.Contains("iPhone", StringComparison.OrdinalIgnoreCase)
            || combined.Contains("SideStore", StringComparison.OrdinalIgnoreCase))
        {
            return TabPhone;
        }
        if (combined.Contains("Calendar", StringComparison.OrdinalIgnoreCase))
        {
            return TabCalendar;
        }
        return TabStatus;
    }

    /// <summary>
    /// Returns the human-paced auto-hide dwell in milliseconds for edge HUD flyouts.
    /// </summary>
    public static int ComputeFlyoutDwellMs(FlyoutTriggerKind trigger) => trigger switch
    {
        FlyoutTriggerKind.KeyOrWheel => FlyoutKeyOrWheelDwellMs,
        FlyoutTriggerKind.EdgeReveal => FlyoutEdgeRevealDwellMs,
        FlyoutTriggerKind.PointerExit => FlyoutPointerExitDwellMs,
        _ => FlyoutKeyOrWheelDwellMs
    };

    /// <summary>
    /// Universal Dismiss rule: Escape or an outside click always dismisses a visible overlay
    /// (including pinned overlays), unless explicitly suspended (e.g. an open ComboBox popup or active drag).
    /// </summary>
    public static bool ShouldDismissOnGlobalInput(
        bool isVisible,
        bool isPinned,
        bool isEscapeEdge,
        bool isOutsideClickEdge,
        bool isSuspended)
    {
        if (!isVisible || isSuspended) return false;
        if (isEscapeEdge) return true;
        if (isOutsideClickEdge) return true;
        _ = isPinned; // Pinned overlays follow the exact same Universal Dismiss law.
        return false;
    }

    /// <summary>
    /// Checks whether the cursor lies inside the preview card OR within the diagonal transit corridor
    /// leading from the hovered Dock icon up to the preview card, preventing flicker-shut mid-transit.
    /// </summary>
    public static bool IsInPreviewCorridor(
        double cursorX,
        double cursorY,
        double originX,
        double originY,
        double previewLeft,
        double previewTop,
        double previewRight,
        double previewBottom)
    {
        const double pad = 12.0;
        if (cursorX >= previewLeft - pad && cursorX <= previewRight + pad
            && cursorY >= previewTop - pad && cursorY <= previewBottom + pad)
        {
            return true;
        }

        // Between dock icon top (originY) and preview bottom (previewBottom)
        double topY = previewBottom;
        double botY = originY + 8.0;
        if (cursorY < topY || cursorY > botY || botY <= topY) return false;

        // Linear interpolation from dock icon width (+/-34px) at originY to full preview width (+/-14px) at previewBottom
        double t = Math.Clamp((botY - cursorY) / (botY - topY), 0.0, 1.0);
        double minX = (originX - 34.0) + ((previewLeft - 14.0) - (originX - 34.0)) * t;
        double maxX = (originX + 34.0) + ((previewRight + 14.0) - (originX + 34.0)) * t;
        return cursorX >= minX && cursorX <= maxX;
    }

    /// <summary>
    /// Normalizes and case-insensitively deduplicates candidate folder paths while preserving priority order.
    /// </summary>
    public static IReadOnlyList<string> DeduplicateFolderPaths(IEnumerable<string?> candidates)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<string>();
        foreach (string? raw in candidates)
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            string trimmed = raw.Trim().TrimEnd('\\', '/');
            if (string.IsNullOrEmpty(trimmed)) continue;
            if (seen.Add(trimmed))
            {
                result.Add(trimmed);
            }
        }
        return result;
    }

    /// <summary>
    /// Determines whether a clipboard-only bitmap (e.g. Win+Shift+S) should be materialized to a temp PNG.
    /// Returns false if a disk-saved screenshot was already caught within the dedup window (default 1.5s).
    /// </summary>
    public static bool ShouldMaterializeClipboardBitmap(
        DateTimeOffset? lastFileScreenshotUtc,
        DateTimeOffset nowUtc,
        double dedupWindowSeconds = ClipboardScreenshotDedupSeconds)
    {
        if (!lastFileScreenshotUtc.HasValue) return true;
        double elapsed = (nowUtc - lastFileScreenshotUtc.Value).TotalSeconds;
        return elapsed < 0.0 || elapsed > dedupWindowSeconds;
    }

    /// <summary>
    /// Determines whether the Dynamic Island should remain expanded without starting
    /// the 420 ms collapse delay timer (e.g. during reply submission, 5.5s caught-file
    /// screenshot auto-peek, or an active global OS file drag).
    /// </summary>
    public static bool ShouldHoldIslandExpanded(
        bool bannerReplyInFlight,
        bool showingBanner,
        bool caughtFileAutoPeeking,
        bool globalOsFileDragActive)
    {
        return (bannerReplyInFlight && showingBanner)
            || caughtFileAutoPeeking
            || globalOsFileDragActive;
    }

    private static readonly HashSet<string> FullscreenVideoProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "chrome.exe", "msedge.exe", "brave.exe", "firefox.exe", "opera.exe",
        "vivaldi.exe", "arc.exe", "vlc.exe", "mpv.exe", "mpc-hc64.exe",
        "potplayermini64.exe", "netflix.exe"
    };

    public static bool IsFullscreenVideoProcess(string? processName) =>
        !string.IsNullOrWhiteSpace(processName) && FullscreenVideoProcesses.Contains(processName.Trim());

    public static bool ShouldUseThinStripRestingMode(
        bool thinStripOptIn,
        bool isExpanded,
        bool showingBanner,
        bool showingHud,
        bool isPointerInside,
        bool isFullscreenVideoForeground)
    {
        if (isExpanded || showingBanner || showingHud || isPointerInside) return false;
        return thinStripOptIn || isFullscreenVideoForeground;
    }
}
