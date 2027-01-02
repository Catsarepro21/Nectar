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

/// <summary>
/// Adaptive drag-shake monitor: suspends when disabled and ramps to 18ms
/// only while the left mouse button is actively held down outside fullscreen games.
/// </summary>
public sealed class GlobalMouseShakeService : IDisposable
{
    private const int VK_LBUTTON = 0x01;

    private readonly object _sync = new();
    private readonly ShakeShelfEngine _engine = new();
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
    private volatile bool _suppressed;
    private volatile bool _disposed;

    public bool IsEnabled
    {
        get => _enabled;
        set { _enabled=value; if(value)Wake(); }
    }

    public event EventHandler<(int X, int Y)>? ShakeDetected;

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
                    _locator.Reset();
                    await resume.WaitAsync(ct);
                    continue;
                }

                bool leftDown = (GetAsyncKeyState(VK_LBUTTON) & 0x8000) != 0;
                if (!leftDown)
                {
                    _engine.Reset();
                    if(Locate && GetCursorPos(out var cursor))
                    {
                        if(_locator.RecordSample(cursor.X,cursor.Y,Environment.TickCount64,true))Located?.Invoke();
                        await Task.Delay(45,ct);
                    }
                    else await Task.Delay(140, ct);
                    continue;
                }

                _locator.Reset();
                if(!_enabled){await Task.Delay(140,ct);continue;}
                if (GetCursorPos(out var pt))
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
