using System.Diagnostics;
using Microsoft.UI.Xaml;
using Nectar.WinUI.Services;

namespace Nectar.WinUI.Interop;

/// <summary>
/// Zero-idle-overhead Universal Dismiss watcher for non-activating floating overlays.
/// Runs only while an overlay is open/pinned (stops immediately on hide/dispose) and fires
/// dismiss on Escape or outside mouse click while honoring open-grace and suspension predicates.
/// </summary>
internal sealed class OverlayDismissWatcher : IDisposable
{
    private const double OpenGraceMs = 220.0;

    private readonly DispatcherTimer _timer;
    private readonly IntPtr _hwnd;
    private readonly Func<bool> _isVisible;
    private readonly Func<bool> _isPinned;
    private readonly Action _onDismiss;
    private readonly Func<bool>? _isSuspended;
    private readonly Func<Win32InteropHelper.POINT, bool>? _extraAllowedHitTest;

    private long _armedTick;
    private bool _prevEscDown;
    private bool _prevLeftDown;
    private bool _prevRightDown;
    private bool _disposed;

    public OverlayDismissWatcher(
        IntPtr hwnd,
        Func<bool> isVisible,
        Func<bool> isPinned,
        Action onDismiss,
        Func<bool>? isSuspended = null,
        Func<Win32InteropHelper.POINT, bool>? extraAllowedHitTest = null)
    {
        _hwnd = hwnd;
        _isVisible = isVisible;
        _isPinned = isPinned;
        _onDismiss = onDismiss;
        _isSuspended = isSuspended;
        _extraAllowedHitTest = extraAllowedHitTest;

        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(45) };
        _timer.Tick += OnTick;
    }

    public void Arm()
    {
        if (_disposed) return;
        _armedTick = Stopwatch.GetTimestamp();
        _prevEscDown = IsKeyDown(Win32InteropHelper.VK_ESCAPE);
        _prevLeftDown = IsKeyDown(0x01);
        _prevRightDown = IsKeyDown(0x02);
        if (!_timer.IsEnabled) _timer.Start();
    }

    public void Disarm()
    {
        _timer.Stop();
    }

    private void OnTick(object? sender, object e)
    {
        if (_disposed || !_isVisible())
        {
            _timer.Stop();
            return;
        }

        bool escDown = IsKeyDown(Win32InteropHelper.VK_ESCAPE);
        bool leftDown = IsKeyDown(0x01);
        bool rightDown = IsKeyDown(0x02);

        bool escEdge = escDown && !_prevEscDown;
        bool clickEdge = (leftDown && !_prevLeftDown) || (rightDown && !_prevRightDown);

        _prevEscDown = escDown;
        _prevLeftDown = leftDown;
        _prevRightDown = rightDown;

        double elapsedMs = (Stopwatch.GetTimestamp() - _armedTick) * 1000.0 / Stopwatch.Frequency;
        bool outsideClickEdge = false;
        if (clickEdge && elapsedMs >= OpenGraceMs && Win32InteropHelper.GetCursorPos(out var pt))
        {
            bool insideSelf = Win32InteropHelper.GetWindowRect(_hwnd, out var rect)
                && pt.X >= rect.Left - 4 && pt.X <= rect.Right + 4
                && pt.Y >= rect.Top - 4 && pt.Y <= rect.Bottom + 4;
            bool insideExtra = _extraAllowedHitTest?.Invoke(pt) == true;
            outsideClickEdge = !insideSelf && !insideExtra;
        }

        bool suspended = _isSuspended?.Invoke() == true;
        if (ShellIntuitionEngine.ShouldDismissOnGlobalInput(
            isVisible: true,
            isPinned: _isPinned(),
            isEscapeEdge: escEdge,
            isOutsideClickEdge: outsideClickEdge,
            isSuspended: suspended))
        {
            _timer.Stop();
            _onDismiss();
        }
    }

    private static bool IsKeyDown(int vk) => (Win32InteropHelper.GetAsyncKeyState(vk) & 0x8000) != 0;

    public void Dispose()
    {
        _disposed = true;
        _timer.Stop();
    }
}
