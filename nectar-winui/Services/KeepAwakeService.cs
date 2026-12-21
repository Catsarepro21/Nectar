using System.Runtime.InteropServices;

namespace Nectar.WinUI.Services;

public enum KeepAwakeDuration
{
    Off = 0,
    Indefinite = -1,
    Minutes30 = 30,
    Hours1 = 60,
    Hours2 = 120,
    Hours4 = 240
}

/// <summary>
/// Zero-idle-overhead native Windows Caffeine / Keep-Awake service backed by SetThreadExecutionState.
/// Zero background timers when Off or Indefinite; allocates a single Task.Delay only for timed sessions.
/// </summary>
public sealed class KeepAwakeService : IDisposable
{
    [Flags]
    private enum EXECUTION_STATE : uint
    {
        ES_SYSTEM_REQUIRED  = 0x00000001,
        ES_DISPLAY_REQUIRED = 0x00000002,
        ES_CONTINUOUS       = 0x80000000
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern EXECUTION_STATE SetThreadExecutionState(EXECUTION_STATE esFlags);

    private CancellationTokenSource? _autoOffCts;

    public bool IsActive { get; private set; }
    public KeepAwakeDuration ActiveDuration { get; private set; } = KeepAwakeDuration.Off;
    public DateTimeOffset? ExpiresAt { get; private set; }

    public event EventHandler? StateChanged;

    public void Enable(KeepAwakeDuration duration = KeepAwakeDuration.Indefinite)
    {
        CancelAutoOff();
        if (duration == KeepAwakeDuration.Off)
        {
            Disable();
            return;
        }

        _ = SetThreadExecutionState(
            EXECUTION_STATE.ES_CONTINUOUS |
            EXECUTION_STATE.ES_DISPLAY_REQUIRED |
            EXECUTION_STATE.ES_SYSTEM_REQUIRED);

        IsActive = true;
        ActiveDuration = duration;

        if ((int)duration > 0)
        {
            var span = TimeSpan.FromMinutes((int)duration);
            ExpiresAt = DateTimeOffset.UtcNow + span;
            _autoOffCts = new CancellationTokenSource();
            var ct = _autoOffCts.Token;
            var uiQueue = Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread();
            _ = Task.Delay(span, ct).ContinueWith(t =>
            {
                if (!t.IsCanceled)
                {
                    if (uiQueue is not null) uiQueue.TryEnqueue(Disable);
                    else Disable();
                }
            }, TaskScheduler.Default);
        }
        else
        {
            ExpiresAt = null;
        }

        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    public void Disable()
    {
        CancelAutoOff();
        _ = SetThreadExecutionState(EXECUTION_STATE.ES_CONTINUOUS);
        if (!IsActive) return;
        IsActive = false;
        ActiveDuration = KeepAwakeDuration.Off;
        ExpiresAt = null;
        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    public bool Toggle()
    {
        if (IsActive) Disable();
        else Enable();
        return IsActive;
    }

    private void CancelAutoOff()
    {
        try
        {
            _autoOffCts?.Cancel();
            _autoOffCts?.Dispose();
        }
        catch { }
        _autoOffCts = null;
    }

    public void Dispose() => Disable();
}
