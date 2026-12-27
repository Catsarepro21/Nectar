using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Nectar.WinUI.Services;

public sealed record MonitorAnchorTopology(
    string Key,
    int Left,
    int Top,
    int Right,
    int Bottom,
    int WorkLeft,
    int WorkTop,
    int WorkRight,
    int WorkBottom);

public sealed record WindowAnchorRecord(
    nint Hwnd,
    string ProcessName,
    int NormalLeft,
    int NormalTop,
    int NormalRight,
    int NormalBottom,
    int ShowCmd,
    string MonitorKey);

public sealed record WindowAnchorSnapshot(
    DateTimeOffset CapturedAtUtc,
    string TopologySignature,
    int MonitorCount,
    IReadOnlyList<WindowAnchorRecord> Windows);

/// <summary>
/// Ring-buffer engine for Nectar Wake Anchor: tracks monitor layouts and window positions
/// so display wake/reconnect events restore windows back to their original screens.
/// </summary>
public sealed class WakeAnchorEngine
{
    public const int MaxSnapshots = 12;
    public static readonly TimeSpan DefaultRestoreDebounce = TimeSpan.FromSeconds(2);

    private readonly object _sync = new();
    private readonly List<WindowAnchorSnapshot> _snapshots = [];

    public int SnapshotCount
    {
        get { lock (_sync) return _snapshots.Count; }
    }

    public static string BuildTopologySignature(IReadOnlyList<MonitorAnchorTopology> monitors)
    {
        if (monitors is null || monitors.Count == 0) return string.Empty;
        return string.Join(
            "|",
            monitors
                .OrderBy(m => m.Left)
                .ThenBy(m => m.Top)
                .ThenBy(m => m.Right)
                .ThenBy(m => m.Bottom)
                .Select(m => $"{m.Left},{m.Top},{m.Right},{m.Bottom}"));
    }

    public WindowAnchorSnapshot CaptureSnapshot(
        IReadOnlyList<MonitorAnchorTopology> monitors,
        IReadOnlyList<WindowAnchorRecord> windows,
        DateTimeOffset nowUtc)
    {
        string sig = BuildTopologySignature(monitors);
        var snap = new WindowAnchorSnapshot(nowUtc, sig, monitors.Count, windows.ToArray());

        lock (_sync)
        {
            if (_snapshots.Count > 0)
            {
                var last = _snapshots[^1];
                if (last.TopologySignature == sig && AreWindowSetsEqual(last.Windows, snap.Windows))
                {
                    _snapshots[^1] = snap;
                    return snap;
                }
            }

            _snapshots.Add(snap);
            while (_snapshots.Count > MaxSnapshots)
            {
                _snapshots.RemoveAt(0);
            }
        }

        return snap;
    }

    public WindowAnchorSnapshot? FindBestSnapshotForTopology(IReadOnlyList<MonitorAnchorTopology> currentMonitors)
    {
        string targetSig = BuildTopologySignature(currentMonitors);
        lock (_sync)
        {
            if (_snapshots.Count == 0) return null;

            for (int i = _snapshots.Count - 1; i >= 0; i--)
            {
                if (_snapshots[i].TopologySignature == targetSig && _snapshots[i].Windows.Count > 0)
                {
                    return _snapshots[i];
                }
            }

            for (int i = _snapshots.Count - 1; i >= 0; i--)
            {
                if (_snapshots[i].Windows.Count > 0) return _snapshots[i];
            }

            return null;
        }
    }

    public static (int Left, int Top, int Right, int Bottom) ClampRectToWorkArea(
        int left,
        int top,
        int right,
        int bottom,
        MonitorAnchorTopology workArea)
    {
        int w = Math.Max(120, right - left);
        int h = Math.Max(80, bottom - top);
        int workW = Math.Max(120, workArea.WorkRight - workArea.WorkLeft);
        int workH = Math.Max(80, workArea.WorkBottom - workArea.WorkTop);

        w = Math.Min(w, workW);
        h = Math.Min(h, workH);

        int clampedLeft = Math.Clamp(left, workArea.WorkLeft, workArea.WorkRight - w);
        int clampedTop = Math.Clamp(top, workArea.WorkTop, workArea.WorkBottom - h);
        return (clampedLeft, clampedTop, clampedLeft + w, clampedTop + h);
    }

    public static bool ShouldTriggerDebouncedRestore(DateTimeOffset lastEventUtc, DateTimeOffset nowUtc, TimeSpan debounceWindow)
        => nowUtc - lastEventUtc >= debounceWindow;

    private static bool AreWindowSetsEqual(IReadOnlyList<WindowAnchorRecord> a, IReadOnlyList<WindowAnchorRecord> b)
    {
        if (a.Count != b.Count) return false;
        for (int i = 0; i < a.Count; i++)
        {
            if (a[i].Hwnd != b[i].Hwnd ||
                a[i].NormalLeft != b[i].NormalLeft ||
                a[i].NormalTop != b[i].NormalTop ||
                a[i].NormalRight != b[i].NormalRight ||
                a[i].NormalBottom != b[i].NormalBottom ||
                a[i].ShowCmd != b[i].ShowCmd)
            {
                return false;
            }
        }
        return true;
    }
}

/// <summary>
/// Zero-UAC Windows service that snapshots top-level window placements across monitors
/// and restores them after display wake/reconnect or on demand from Spotlight.
/// </summary>
public sealed class WakeAnchorService : IDisposable
{
    private const uint MonitorDefaultToNearest = 0x00000002;
    private const int GwlExStyle = -20;
    private const long WsExToolWindow = 0x00000080L;
    private const int SwShowMinimized = 2;
    private const int DwmwaCloaked = 14;

    private readonly object _sync = new();
    private readonly WakeAnchorEngine _engine = new();
    private readonly int _ownPid = Environment.ProcessId;
    private Timer? _snapshotTimer;
    private Timer? _restoreDebounceTimer;
    private volatile bool _isEnabled = true;
    private bool _disposed;

    public bool IsEnabled
    {
        get => _isEnabled;
        set
        {
            lock (_sync)
            {
                if(_disposed || value==_isEnabled)return;
                _isEnabled=value;
                _snapshotTimer?.Change(value?5000:Timeout.Infinite,value?30000:Timeout.Infinite);
            }
            if (!value)
            {
                lock (_sync)
                {
                    _restoreDebounceTimer?.Change(Timeout.Infinite, Timeout.Infinite);
                }
            }
        }
    }

    public int SnapshotCount => _engine.SnapshotCount;

    public event EventHandler<string>? WindowsRestored;

    public void Start()
    {
        lock (_sync)
        {
            if (_disposed || _snapshotTimer is not null) return;
            _snapshotTimer = new Timer(_ =>
            {
                if (_isEnabled && !_disposed)
                {
                    try { CaptureNow(); } catch { }
                }
            }, null, _isEnabled?5000:Timeout.Infinite, _isEnabled?30000:Timeout.Infinite);
        }
    }

    public void NotifyDisplayOrWakeEvent()
    {
        if (!_isEnabled || _disposed) return;
        lock (_sync)
        {
            if (_disposed) return;
            if (_restoreDebounceTimer is null)
            {
                _restoreDebounceTimer = new Timer(_ =>
                {
                    if (_isEnabled && !_disposed)
                    {
                        try
                        {
                            int restored = RestoreLatestForCurrentTopology(out string summary);
                            if (restored > 0)
                            {
                                WindowsRestored?.Invoke(this, summary);
                            }
                        }
                        catch { }
                    }
                }, null, WakeAnchorEngine.DefaultRestoreDebounce, Timeout.InfiniteTimeSpan);
            }
            else
            {
                _restoreDebounceTimer.Change(WakeAnchorEngine.DefaultRestoreDebounce, Timeout.InfiniteTimeSpan);
            }
        }
    }

    public int CaptureNow()
    {
        if (!OperatingSystem.IsWindows()) return 0;
        var monitors = EnumerateMonitors();
        if (monitors.Count == 0) return 0;
        var windows = EnumerateRestorableWindows();
        _engine.CaptureSnapshot(monitors, windows, DateTimeOffset.UtcNow);
        return windows.Count;
    }

    public int RestoreLatestForCurrentTopology(out string summary)
    {
        if (!OperatingSystem.IsWindows())
        {
            summary = "Wake Anchor is only available on Windows";
            return 0;
        }

        var monitors = EnumerateMonitors();
        var snap = _engine.FindBestSnapshotForTopology(monitors);
        if (snap is null || snap.Windows.Count == 0)
        {
            summary = "No window snapshot captured yet";
            return 0;
        }

        var monitorByKey = monitors.ToDictionary(m => m.Key, StringComparer.Ordinal);
        MonitorAnchorTopology? fallbackMon = monitors.Count > 0 ? monitors[0] : null;
        int restored = 0;

        foreach (var rec in snap.Windows)
        {
            IntPtr hwnd = rec.Hwnd;
            if (hwnd == IntPtr.Zero || !IsWindow(hwnd) || !IsWindowVisible(hwnd)) continue;

            var placement = new WinPlacement { Length = Marshal.SizeOf<WinPlacement>() };
            if (!GetWindowPlacement(hwnd, ref placement)) continue;
            if (placement.ShowCmd == SwShowMinimized) continue;

            var targetRect = (rec.NormalLeft, rec.NormalTop, rec.NormalRight, rec.NormalBottom);
            if (monitorByKey.TryGetValue(rec.MonitorKey, out var mon) || (mon = fallbackMon) is not null)
            {
                targetRect = WakeAnchorEngine.ClampRectToWorkArea(
                    rec.NormalLeft, rec.NormalTop, rec.NormalRight, rec.NormalBottom, mon);
            }

            if (placement.NormalPosition.Left == targetRect.Item1 &&
                placement.NormalPosition.Top == targetRect.Item2 &&
                placement.NormalPosition.Right == targetRect.Item3 &&
                placement.NormalPosition.Bottom == targetRect.Item4 &&
                placement.ShowCmd == rec.ShowCmd)
            {
                continue;
            }

            placement.NormalPosition = new WinRect
            {
                Left = targetRect.Item1,
                Top = targetRect.Item2,
                Right = targetRect.Item3,
                Bottom = targetRect.Item4
            };
            placement.ShowCmd = rec.ShowCmd;
            if (SetWindowPlacement(hwnd, ref placement))
            {
                restored++;
            }
        }

        summary = restored > 0
            ? $"Restored {restored} window{(restored == 1 ? string.Empty : "s")}"
            : "All windows already anchored";
        return restored;
    }

    private List<MonitorAnchorTopology> EnumerateMonitors()
    {
        var list = new List<MonitorAnchorTopology>();
        EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (hMon, hdc, lprc, dwData) =>
        {
            var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
            if (GetMonitorInfoW(hMon, ref info))
            {
                string key = $"{info.MonitorRect.Left},{info.MonitorRect.Top},{info.MonitorRect.Right},{info.MonitorRect.Bottom}";
                list.Add(new MonitorAnchorTopology(
                    key,
                    info.MonitorRect.Left,
                    info.MonitorRect.Top,
                    info.MonitorRect.Right,
                    info.MonitorRect.Bottom,
                    info.WorkRect.Left,
                    info.WorkRect.Top,
                    info.WorkRect.Right,
                    info.WorkRect.Bottom));
            }
            return true;
        }, IntPtr.Zero);
        return list;
    }

    private List<WindowAnchorRecord> EnumerateRestorableWindows()
    {
        var list = new List<WindowAnchorRecord>();
        EnumWindows((hwnd, lParam) =>
        {
            if (hwnd == IntPtr.Zero || !IsWindowVisible(hwnd)) return true;
            if (GetWindowTextLengthW(hwnd) <= 0) return true;

            long exStyle = GetWindowLongPtrW(hwnd, GwlExStyle).ToInt64();
            if ((exStyle & WsExToolWindow) != 0) return true;

            if (DwmGetWindowAttribute(hwnd, DwmwaCloaked, out int cloaked, sizeof(int)) == 0 && cloaked != 0)
            {
                return true;
            }

            _ = GetWindowThreadProcessId(hwnd, out uint pid);
            if (pid == 0 || (int)pid == _ownPid) return true;

            var placement = new WinPlacement { Length = Marshal.SizeOf<WinPlacement>() };
            if (!GetWindowPlacement(hwnd, ref placement)) return true;
            if (placement.ShowCmd == SwShowMinimized) return true;

            IntPtr hMon = MonitorFromWindow(hwnd, MonitorDefaultToNearest);
            var monInfo = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
            string monKey = GetMonitorInfoW(hMon, ref monInfo)
                ? $"{monInfo.MonitorRect.Left},{monInfo.MonitorRect.Top},{monInfo.MonitorRect.Right},{monInfo.MonitorRect.Bottom}"
                : string.Empty;

            string procName = string.Empty;
            try
            {
                using var p = Process.GetProcessById((int)pid);
                procName = p.ProcessName;
            }
            catch { }

            list.Add(new WindowAnchorRecord(
                hwnd,
                procName,
                placement.NormalPosition.Left,
                placement.NormalPosition.Top,
                placement.NormalPosition.Right,
                placement.NormalPosition.Bottom,
                placement.ShowCmd,
                monKey));
            return true;
        }, IntPtr.Zero);
        return list;
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed) return;
            _disposed = true;
            _snapshotTimer?.Dispose();
            _snapshotTimer = null;
            _restoreDebounceTimer?.Dispose();
            _restoreDebounceTimer = null;
        }
    }

    private delegate bool EnumWindowsCallback(IntPtr hwnd, IntPtr lParam);
    private delegate bool EnumMonitorsCallback(IntPtr hMonitor, IntPtr hdcMonitor, IntPtr lprcMonitor, IntPtr dwData);

    [StructLayout(LayoutKind.Sequential)]
    private struct WinPoint { public int X; public int Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct WinRect { public int Left; public int Top; public int Right; public int Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo
    {
        public int Size;
        public WinRect MonitorRect;
        public WinRect WorkRect;
        public uint Flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WinPlacement
    {
        public int Length;
        public int Flags;
        public int ShowCmd;
        public WinPoint MinPosition;
        public WinPoint MaxPosition;
        public WinRect NormalPosition;
    }

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsCallback lpEnumFunc, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool EnumDisplayMonitors(IntPtr hdc, IntPtr lprcClip, EnumMonitorsCallback lpfnEnum, IntPtr dwData);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool GetMonitorInfoW(IntPtr hMonitor, ref MonitorInfo lpmi);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);

    [DllImport("user32.dll")]
    private static extern bool IsWindow(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hwnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowTextLengthW(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern IntPtr GetWindowLongPtrW(IntPtr hwnd, int nIndex);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint lpdwProcessId);

    [DllImport("user32.dll")]
    private static extern bool GetWindowPlacement(IntPtr hwnd, ref WinPlacement lpwndpl);

    [DllImport("user32.dll")]
    private static extern bool SetWindowPlacement(IntPtr hwnd, ref WinPlacement lpwndpl);

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(IntPtr hwnd, int dwAttribute, out int pvAttribute, int cbAttribute);
}
