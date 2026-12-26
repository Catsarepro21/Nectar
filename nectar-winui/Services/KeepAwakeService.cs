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

    private readonly object _sync = new();
    private CancellationTokenSource? _autoOffCts;
    private Microsoft.UI.Dispatching.DispatcherQueue? _ownerQueue;

    public void Initialize() => _ownerQueue = Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread();

    public bool IsActive { get; private set; }
    public KeepAwakeDuration ActiveDuration { get; private set; } = KeepAwakeDuration.Off;
    public DateTimeOffset? ExpiresAt { get; private set; }

    public event EventHandler? StateChanged;

    public void Enable(KeepAwakeDuration duration = KeepAwakeDuration.Indefinite)
    {
        if (_ownerQueue is { HasThreadAccess: false } owner)
        {
            owner.TryEnqueue(() => Enable(duration));
            return;
        }
        if (duration == KeepAwakeDuration.Off)
        {
            Disable();
            return;
        }

        CancellationToken ct = default;
        TimeSpan? timedSpan = null;
        Microsoft.UI.Dispatching.DispatcherQueue? uiQueue;

        lock (_sync)
        {
            CancelAutoOffLocked();
            uiQueue = Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread() ?? _ownerQueue;
            if (uiQueue is not null) _ownerQueue = uiQueue;

            _ = SetThreadExecutionState(
                EXECUTION_STATE.ES_CONTINUOUS |
                EXECUTION_STATE.ES_DISPLAY_REQUIRED |
                EXECUTION_STATE.ES_SYSTEM_REQUIRED);

            IsActive = true;
            ActiveDuration = duration;

            if ((int)duration > 0)
            {
                timedSpan = TimeSpan.FromMinutes((int)duration);
                ExpiresAt = DateTimeOffset.UtcNow + timedSpan.Value;
                _autoOffCts = new CancellationTokenSource();
                ct = _autoOffCts.Token;
            }
            else
            {
                ExpiresAt = null;
            }
        }

        if (timedSpan.HasValue)
        {
            var span = timedSpan.Value;
            _ = Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(span, ct);
                    if (ct.IsCancellationRequested) return;
                    if (uiQueue is not null) uiQueue.TryEnqueue(() => { if (!ct.IsCancellationRequested) Disable(); });
                    else Disable();
                }
                catch (OperationCanceledException) { }
            });
        }

        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    public void Disable()
    {
        if (_ownerQueue is { HasThreadAccess: false } owner)
        {
            owner.TryEnqueue(Disable);
            return;
        }
        bool changed;
        lock (_sync)
        {
            CancelAutoOffLocked();
            _ = SetThreadExecutionState(EXECUTION_STATE.ES_CONTINUOUS);
            changed = IsActive;
            IsActive = false;
            ActiveDuration = KeepAwakeDuration.Off;
            ExpiresAt = null;
        }

        if (changed)
        {
            StateChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    public bool Toggle()
    {
        bool next;
        lock (_sync) next = !IsActive;
        if (next) Enable();
        else Disable();
        return IsActive;
    }

    private void CancelAutoOffLocked()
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
