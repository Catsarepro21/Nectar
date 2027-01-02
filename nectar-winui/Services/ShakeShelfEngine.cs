using System.Runtime.InteropServices;
using System.Text;

namespace Nectar.WinUI.Services;

/// <summary>
/// Pure velocity-reversal detector for Nectar's Kinetic Shake-Shelf (Windows-native Dropover).
/// Detects >= 3 horizontal direction reversals while dragging within a short rolling window,
/// with cooldown suppression so the shelf never double-triggers.
/// </summary>
public sealed class ShakeShelfEngine
{
    public const int DefaultRequiredReversals = 3;
    public const int DefaultWindowMs = 380;
    public const int DefaultMinExcursionPx = 24;
    public const int DefaultCooldownMs = 1400;

    private static readonly string[] ExcludedCreativeAndCadTokens =
    [
        "blender",
        "fusion360",
        "solidworks",
        "sldworks",
        "freecad",
        "photoshop",
        "illustrator",
        "figma",
        "clipstudiopaint",
        "krita",
        "aseprite",
        "gimp",
        "davinci",
        "resolve",
        "premiere"
    ];

    public static bool IsExcludedForegroundProcess(string? processName)
    {
        if (string.IsNullOrWhiteSpace(processName)) return false;
        string normalized = Path.GetFileNameWithoutExtension(processName.Trim());
        if (string.IsNullOrEmpty(normalized)) return false;
        foreach (string token in ExcludedCreativeAndCadTokens)
        {
            if (normalized.Equals(token, StringComparison.OrdinalIgnoreCase) ||
                normalized.StartsWith(token + "-", StringComparison.OrdinalIgnoreCase) ||
                normalized.Contains(token, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    public static bool ShouldSuppressShakeTrigger(
        string? foregroundProcessName,
        bool isDraggingWindowTitlebar,
        bool isActiveTextSelection)
    {
        return isDraggingWindowTitlebar
            || isActiveTextSelection
            || IsExcludedForegroundProcess(foregroundProcessName);
    }

    private readonly int _requiredReversals;
    private readonly int _windowMs;
    private readonly int _minExcursionPx;
    private readonly int _cooldownMs;

    private bool _wasDragging;
    private int _anchorX;
    private int _lastDir; // -1 left, +1 right, 0 none
    private long _lastTriggerMs = long.MinValue / 4;
    private readonly Queue<long> _reversalTimes = new();

    public ShakeShelfEngine(
        int requiredReversals = DefaultRequiredReversals,
        int windowMs = DefaultWindowMs,
        int minExcursionPx = DefaultMinExcursionPx,
        int cooldownMs = DefaultCooldownMs)
    {
        _requiredReversals = Math.Max(2, requiredReversals);
        _windowMs = Math.Max(150, windowMs);
        _minExcursionPx = Math.Max(10, minExcursionPx);
        _cooldownMs = Math.Max(300, cooldownMs);
    }

    public void Reset()
    {
        _wasDragging = false;
        _lastDir = 0;
        _reversalTimes.Clear();
    }

    /// <summary>
    /// Feeds a cursor sample. Returns true on the exact sample that completes a drag-shake gesture.
    /// </summary>
    public bool RecordSample(int x, int y, long timestampMs, bool leftButtonDown)
    {
        _ = y;
        if (!leftButtonDown)
        {
            if (_wasDragging) Reset();
            return false;
        }

        if (!_wasDragging)
        {
            _wasDragging = true;
            _anchorX = x;
            _lastDir = 0;
            _reversalTimes.Clear();
            return false;
        }

        if (timestampMs - _lastTriggerMs < _cooldownMs)
        {
            _anchorX = x;
            return false;
        }

        int dx = x - _anchorX;
        if (Math.Abs(dx) < _minExcursionPx) return false;

        int dir = dx > 0 ? 1 : -1;
        _anchorX = x;

        if (_lastDir != 0 && dir != _lastDir)
        {
            _reversalTimes.Enqueue(timestampMs);
            while (_reversalTimes.Count > 0 && timestampMs - _reversalTimes.Peek() > _windowMs)
            {
                _reversalTimes.Dequeue();
            }

            if (_reversalTimes.Count >= _requiredReversals)
            {
                _lastTriggerMs = timestampMs;
                _reversalTimes.Clear();
                _lastDir = 0;
                return true;
            }
        }

        _lastDir = dir;
        return false;
    }
}

public enum RadialTriggerKind
{
    None = 0,
    LeftDragMiddleClick = 1,
    ExplorerMiddleDrag = 2
}

/// <summary>
/// Pure state machine for Nectar's Middle-Click Drag Radial Ring trigger.
/// 1. Left-Drag + Middle-Click (VK_LBUTTON held + VK_MBUTTON press): triggers immediately.
/// 2. Middle-Click Drag in Explorer / Desktop (VK_MBUTTON held + drag > 14 px while foreground is explorer.exe / desktop):
///    triggers once the drag threshold is exceeded.
/// 3. Normal single middle-clicks (browser tab close/open, autoscroll) or middle-clicking outside Explorer without LMB held
///    NEVER trigger the Radial Ring.
/// </summary>
public sealed class MiddleClickDragTrigger
{
    public const int ExplorerDragThresholdPx = 14;

    private bool _prevMiddleDown;
    private bool _trackingExplorerDrag;
    private bool _triggeredThisPress;
    private int _anchorX;
    private int _anchorY;

    public static bool IsExplorerOrDesktopForeground(string? processName, string? className)
    {
        if (!string.IsNullOrWhiteSpace(className))
        {
            string cls = className.Trim();
            if (cls.Equals("CabinetWClass", StringComparison.OrdinalIgnoreCase)
                || cls.Equals("ExploreWClass", StringComparison.OrdinalIgnoreCase)
                || cls.Equals("Progman", StringComparison.OrdinalIgnoreCase)
                || cls.Equals("WorkerW", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        if (string.IsNullOrWhiteSpace(processName)) return false;
        string exe = Path.GetFileName(processName.Trim());
        return exe.Equals("explorer.exe", StringComparison.OrdinalIgnoreCase);
    }

    public void Reset()
    {
        _prevMiddleDown = false;
        _trackingExplorerDrag = false;
        _triggeredThisPress = false;
    }

    public RadialTriggerKind Evaluate(
        bool leftDown,
        bool middleDown,
        int x,
        int y,
        bool isExplorerOrDesktopForeground,
        bool isSuppressed = false)
    {
        if (isSuppressed)
        {
            Reset();
            return RadialTriggerKind.None;
        }

        bool middlePressedEdge = middleDown && !_prevMiddleDown;
        _prevMiddleDown = middleDown;

        if (!middleDown)
        {
            _trackingExplorerDrag = false;
            _triggeredThisPress = false;
            return RadialTriggerKind.None;
        }

        if (middlePressedEdge)
        {
            if (leftDown)
            {
                _trackingExplorerDrag = false;
                _triggeredThisPress = true;
                return RadialTriggerKind.LeftDragMiddleClick;
            }

            if (isExplorerOrDesktopForeground)
            {
                _anchorX = x;
                _anchorY = y;
                _trackingExplorerDrag = true;
                _triggeredThisPress = false;
            }
            else
            {
                _trackingExplorerDrag = false;
                _triggeredThisPress = false;
            }
            return RadialTriggerKind.None;
        }

        if (_trackingExplorerDrag && !_triggeredThisPress)
        {
            long dx = x - _anchorX;
            long dy = y - _anchorY;
            if (dx * dx + dy * dy > (long)ExplorerDragThresholdPx * ExplorerDragThresholdPx)
            {
                _trackingExplorerDrag = false;
                _triggeredThisPress = true;
                return RadialTriggerKind.ExplorerMiddleDrag;
            }
        }

        return RadialTriggerKind.None;
    }
}

/// <summary>
/// Adaptive Radial Ring trigger monitor: defaults to Middle-Click Drag (with mouse-shake disabled by default),
/// suspends when disabled/suppressed, and ramps to 18ms only while LMB or MMB is actively held.
/// </summary>
public sealed class GlobalMouseShakeService : IDisposable
{
    private const int VK_LBUTTON = 0x01;
    private const int VK_MBUTTON = 0x04;

    private readonly object _sync = new();
    private readonly ShakeShelfEngine _engine = new();
    private readonly MiddleClickDragTrigger _middleDrag = new();
    private readonly ShakeShelfEngine _locator=new(3,540,36,1600);
    private readonly SemaphoreSlim resume=new(0,1);
    private volatile bool locate;
    private void Wake()
    {
        try{resume.Release();}catch(SemaphoreFullException){}
    }
    internal bool Locate {get=>locate;set{locate=value;if(value)Wake();}}
    internal event Action? Located;
    private CancellationTokenSource? _cts;
    private Task? _loopTask;
    private volatile bool _enabled = true;
    private volatile bool _shakeEnabled; // Disabled by default; Middle-Click Drag is the primary trigger
    private volatile bool _suppressed;
    private volatile bool _disposed;

    public bool IsEnabled
    {
        get => _enabled;
        set { _enabled=value; if(value)Wake(); }
    }

    public bool ShakeEnabled
    {
        get => _shakeEnabled;
        set => _shakeEnabled = value;
    }

    public event EventHandler<(int X, int Y)>? ShakeDetected;
    public event EventHandler<(int X, int Y, RadialTriggerKind Kind, IReadOnlyList<string> StagedPaths)>? MiddleDragTriggered;

    public void SetSuppressed(bool suppressed){_suppressed=suppressed;if(!suppressed)Wake();}

    public void Start()
    {
        lock (_sync)
        {
            if (_disposed || _loopTask is not null) return;
            _cts = new CancellationTokenSource();
            var token=_cts.Token;
            _loopTask = Task.Run(() => RunLoopAsync(token));
        }
    }

    private async Task RunLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                if ((!_enabled && !Locate) || _suppressed)
                {
                    _engine.Reset();
                    _middleDrag.Reset();
                    _locator.Reset();
                    await resume.WaitAsync(ct);
                    continue;
                }

                bool leftDown = (GetAsyncKeyState(VK_LBUTTON) & 0x8000) != 0;
                bool middleDown = (GetAsyncKeyState(VK_MBUTTON) & 0x8000) != 0;

                if (!leftDown && !middleDown)
                {
                    _engine.Reset();
                    _middleDrag.Evaluate(false, false, 0, 0, false, false);
                    if (Locate && GetCursorPos(out var cursor))
                    {
                        if (_locator.RecordSample(cursor.X, cursor.Y, Environment.TickCount64, true)) Located?.Invoke();
                        await Task.Delay(45, ct);
                    }
                    else await Task.Delay(140, ct);
                    continue;
                }

                _locator.Reset();
                if (!_enabled) { await Task.Delay(140, ct); continue; }

                if (GetCursorPos(out var pt))
                {
                    IntPtr fg = middleDown ? GetForegroundWindow() : IntPtr.Zero;
                    bool isExplorerFg = middleDown && IsForegroundExplorerOrDesktop(fg);
                    var trigger = _middleDrag.Evaluate(leftDown, middleDown, pt.X, pt.Y, isExplorerFg, _suppressed);
                    if (trigger == RadialTriggerKind.LeftDragMiddleClick)
                    {
                        MiddleDragTriggered?.Invoke(this, (pt.X, pt.Y, trigger, Array.Empty<string>()));
                    }
                    else if (trigger == RadialTriggerKind.ExplorerMiddleDrag)
                    {
                        IntPtr capturedFg = fg;
                        var capturedPt = pt;
                        _ = Task.Run(() =>
                        {
                            var paths = ResolveExplorerSelectionSta(capturedFg);
                            if (paths.Count > 0)
                            {
                                MiddleDragTriggered?.Invoke(this, (capturedPt.X, capturedPt.Y, RadialTriggerKind.ExplorerMiddleDrag, paths));
                            }
                        }, ct);
                    }

                    if (leftDown && _shakeEnabled)
                    {
                        long now = Environment.TickCount64;
                        if (_engine.RecordSample(pt.X, pt.Y, now, leftButtonDown: true))
                        {
                            if (!ShouldSuppressCurrentForegroundShake())
                            {
                                ShakeDetected?.Invoke(this, (pt.X, pt.Y));
                            }
                        }
                    }
                    else if (!leftDown)
                    {
                        _engine.Reset();
                    }
                }
                await Task.Delay(18, ct);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch
            {
                try { await Task.Delay(250, ct); } catch { break; }
            }
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X; public int Y; }

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);

    private const uint GuiInMoveSize = 0x0002;
    private const uint ProcessQueryLimitedInformation = 0x1000;
    private const int IdcIBeam = 32513;

    private static bool ShouldSuppressCurrentForegroundShake()
    {
        try
        {
            IntPtr fg = GetForegroundWindow();
            string? procName = GetForegroundProcessName(fg);
            bool inMoveSize = false;
            if (fg != IntPtr.Zero)
            {
                uint tid = GetWindowThreadProcessId(fg, out _);
                var gui = new GUITHREADINFO { cbSize = Marshal.SizeOf<GUITHREADINFO>() };
                if (GetGUIThreadInfo(tid, ref gui))
                {
                    inMoveSize = (gui.flags & GuiInMoveSize) != 0;
                }
            }
            bool isTextCursor = false;
            var ci = new CURSORINFO { cbSize = Marshal.SizeOf<CURSORINFO>() };
            if (GetCursorInfo(ref ci) && ci.hCursor != IntPtr.Zero)
            {
                IntPtr iBeam = LoadCursorW(IntPtr.Zero, (IntPtr)IdcIBeam);
                isTextCursor = iBeam != IntPtr.Zero && ci.hCursor == iBeam;
            }
            return ShakeShelfEngine.ShouldSuppressShakeTrigger(procName, inMoveSize, isTextCursor);
        }
        catch
        {
            return false;
        }
    }

    private static bool IsForegroundExplorerOrDesktop(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return false;
        try
        {
            var sb = new StringBuilder(64);
            string? cls = GetClassNameW(hwnd, sb, sb.Capacity) > 0 ? sb.ToString() : null;
            string? proc = GetForegroundProcessName(hwnd);
            return MiddleClickDragTrigger.IsExplorerOrDesktopForeground(proc, cls);
        }
        catch { return false; }
    }

    /// <summary>
    /// Resolves selected file/folder paths from the active Explorer window or Desktop on a dedicated
    /// STA thread via Shell.Application / IShellWindows (zero UI-thread COM blocking).
    /// </summary>
    private static IReadOnlyList<string> ResolveExplorerSelectionSta(IntPtr targetHwnd)
    {
        var results = new List<string>();
        try
        {
            var thread = new Thread(() =>
            {
                object? shell = null;
                object? windows = null;
                try
                {
                    var shellType = Type.GetTypeFromProgID("Shell.Application");
                    if (shellType is null) return;
                    shell = Activator.CreateInstance(shellType);
                    if (shell is null) return;
                    windows = ((dynamic)shell).Windows();
                    if (windows is null) return;
                    int count = (int)((dynamic)windows).Count;
                    for (int i = 0; i < count; i++)
                    {
                        object? win = null;
                        try
                        {
                            win = ((dynamic)windows).Item(i);
                            if (win is null) continue;
                            long hwndVal = Convert.ToInt64(((dynamic)win).HWND);
                            if (targetHwnd != IntPtr.Zero && new IntPtr(hwndVal) != targetHwnd) continue;
                            object? doc = ((dynamic)win).Document;
                            if (doc is null) continue;
                            object? sel = ((dynamic)doc).SelectedItems();
                            if (sel is null) continue;
                            int selCount = (int)((dynamic)sel).Count;
                            for (int j = 0; j < selCount && results.Count < 16; j++)
                            {
                                object? item = ((dynamic)sel).Item(j);
                                string? path = item is not null ? (string?)((dynamic)item).Path : null;
                                if (!string.IsNullOrWhiteSpace(path) && (File.Exists(path) || Directory.Exists(path)))
                                {
                                    results.Add(path);
                                }
                            }
                            if (results.Count > 0) return;
                        }
                        catch { }
                        finally
                        {
                            if (win is not null && Marshal.IsComObject(win)) Marshal.ReleaseComObject(win);
                        }
                    }
                }
                catch { }
                finally
                {
                    if (windows is not null && Marshal.IsComObject(windows)) Marshal.ReleaseComObject(windows);
                    if (shell is not null && Marshal.IsComObject(shell)) Marshal.ReleaseComObject(shell);
                }
            })
            {
                IsBackground = true,
                Name = "Nectar.ExplorerSelection"
            };
            if (OperatingSystem.IsWindows())
            {
                thread.SetApartmentState(ApartmentState.STA);
            }
            thread.Start();
            thread.Join(350);
        }
        catch { }
        return results;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassNameW(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);

    private static string? GetForegroundProcessName(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return null;
        _ = GetWindowThreadProcessId(hwnd, out uint pid);
        if (pid == 0) return null;
        IntPtr hProc = OpenProcess(ProcessQueryLimitedInformation, false, pid);
        if (hProc == IntPtr.Zero) return null;
        try
        {
            var sb = new StringBuilder(520);
            uint len = (uint)sb.Capacity;
            if (!QueryFullProcessImageNameW(hProc, 0, sb, ref len)) return null;
            return Path.GetFileName(sb.ToString());
        }
        finally
        {
            _ = CloseHandle(hProc);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct GUITHREADINFO
    {
        public int cbSize;
        public uint flags;
        public IntPtr hwndActive;
        public IntPtr hwndFocus;
        public IntPtr hwndCapture;
        public IntPtr hwndMenuOwner;
        public IntPtr hwndMoveSize;
        public IntPtr hwndCaret;
        public RECT rcCaret;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CURSORINFO
    {
        public int cbSize;
        public uint flags;
        public IntPtr hCursor;
        public POINT ptScreenPos;
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorPos(out POINT lpPoint);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetGUIThreadInfo(uint idThread, ref GUITHREADINFO lpgui);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorInfo(ref CURSORINFO pci);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr LoadCursorW(IntPtr hInstance, IntPtr lpCursorName);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint dwDesiredAccess, [MarshalAs(UnmanagedType.Bool)] bool bInheritHandle, uint dwProcessId);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryFullProcessImageNameW(IntPtr hProcess, uint dwFlags, StringBuilder lpExeName, ref uint lpdwSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr hObject);

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _cts?.Cancel(); } catch { }
        try { _cts?.Dispose(); } catch { }
    }
}
