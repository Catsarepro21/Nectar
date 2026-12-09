use std::sync::atomic::{AtomicBool, AtomicPtr, Ordering};
use std::sync::{Arc, OnceLock};
use std::time::{Duration, Instant};

/// Win32 WinEvent constants mirrored for cross-platform classification and unit tests.
pub const EVENT_OBJECT_CREATE: u32 = 0x8000;
pub const EVENT_OBJECT_DESTROY: u32 = 0x8001;
pub const EVENT_OBJECT_SHOW: u32 = 0x8002;
pub const EVENT_OBJECT_HIDE: u32 = 0x8003;

/// Quiet debounce window before emitting `"windows-changed"`.
pub const WINDOW_CHANGE_QUIET_DEBOUNCE: Duration = Duration::from_millis(200);
/// Maximum wait ceiling so continuous window churn cannot starve `"windows-changed"`.
pub const WINDOW_CHANGE_MAX_WAIT: Duration = Duration::from_millis(500);
/// Idle poll interval used by persistent workers to observe `SHUTTING_DOWN`.
pub const WORKER_SHUTDOWN_POLL: Duration = Duration::from_millis(250);

/// Settle delay before capturing a thumbnail after a focus change.
pub const FOCUS_THUMBNAIL_SETTLE_DELAY: Duration = Duration::from_millis(200);
/// Settle delay before capturing a thumbnail after a window restore.
pub const RESTORE_THUMBNAIL_SETTLE_DELAY: Duration = Duration::from_millis(150);
/// Per-window thumbnail cache cooldown for focus captures.
pub const FOCUS_THUMBNAIL_COOLDOWN_MS: i64 = 2000;
/// Per-window thumbnail cache cooldown for restore captures.
pub const RESTORE_THUMBNAIL_COOLDOWN_MS: i64 = 300;

/// Returns `true` only for top-level window events (`OBJID_WINDOW == 0` and `CHILDID_SELF == 0`).
#[inline]
pub fn is_top_level_window_event(id_object: i32, id_child: i32) -> bool {
    id_object == 0 && id_child == 0
}

/// Returns `true` for the four object lifecycle events watched by the window-change hook.
#[inline]
pub fn is_window_change_event(event: u32) -> bool {
    matches!(
        event,
        EVENT_OBJECT_CREATE | EVENT_OBJECT_DESTROY | EVENT_OBJECT_SHOW | EVENT_OBJECT_HIDE
    )
}

/// Returns `true` when a top-level show/hide/destroy event should mark capture state for recheck.
#[inline]
pub fn should_trigger_capture_recheck(event: u32, id_object: i32, id_child: i32) -> bool {
    is_top_level_window_event(id_object, id_child)
        && matches!(event, EVENT_OBJECT_SHOW | EVENT_OBJECT_HIDE | EVENT_OBJECT_DESTROY)
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum PostIsWindowDecision {
    /// Handle is invalid for a non-destroy event; drop without further Win32 queries.
    Reject,
    /// `EVENT_OBJECT_DESTROY` with an already-invalid HWND; skip metadata queries and flush.
    EmitWithoutQuery,
    /// Handle is still a valid window; inspect extended style and owning PID.
    QueryWindowMetadata,
}

/// Decides how to proceed after `IsWindow(hwnd)` for a top-level window-change event.
#[inline]
pub fn decide_after_is_window(event: u32, is_window: bool) -> PostIsWindowDecision {
    if is_window {
        PostIsWindowDecision::QueryWindowMetadata
    } else if event == EVENT_OBJECT_DESTROY {
        PostIsWindowDecision::EmitWithoutQuery
    } else {
        PostIsWindowDecision::Reject
    }
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub struct WindowMetadata {
    pub is_tool_window: bool,
    pub is_own_process: bool,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum WindowChangeDisposition {
    Ignore,
    ScheduleFlush,
}

/// Pure, lazy classifier for `window_change_event_proc`.
///
/// Child events (`id_object != 0 || id_child != 0`) return `Ignore` before invoking `is_window`
/// or `query_metadata`. `EVENT_OBJECT_DESTROY` events where `is_window()` is `false` return
/// `ScheduleFlush` without invoking `query_metadata`.
pub fn classify_window_change_event<W, M>(
    hwnd_non_null: bool,
    event: u32,
    id_object: i32,
    id_child: i32,
    is_window: W,
    query_metadata: M,
) -> WindowChangeDisposition
where
    W: FnOnce() -> bool,
    M: FnOnce() -> WindowMetadata,
{
    if !hwnd_non_null || !is_top_level_window_event(id_object, id_child) || !is_window_change_event(event) {
        return WindowChangeDisposition::Ignore;
    }

    match decide_after_is_window(event, is_window()) {
        PostIsWindowDecision::Reject => WindowChangeDisposition::Ignore,
        PostIsWindowDecision::EmitWithoutQuery => WindowChangeDisposition::ScheduleFlush,
        PostIsWindowDecision::QueryWindowMetadata => {
            let meta = query_metadata();
            if meta.is_tool_window || meta.is_own_process {
                WindowChangeDisposition::Ignore
            } else {
                WindowChangeDisposition::ScheduleFlush
            }
        }
    }
}

/// Pure debounce state machine with a quiet window and a maximum wait ceiling.
#[derive(Debug, Clone)]
pub struct DebounceState {
    quiet_window: Duration,
    max_wait: Duration,
    first_event_at: Option<Instant>,
    last_event_at: Option<Instant>,
}

impl DebounceState {
    pub fn new(quiet_window: Duration, max_wait: Duration) -> Self {
        Self {
            quiet_window,
            max_wait,
            first_event_at: None,
            last_event_at: None,
        }
    }

    #[inline]
    pub fn is_pending(&self) -> bool {
        self.first_event_at.is_some()
    }

    pub fn record_event(&mut self, now: Instant) {
        self.first_event_at.get_or_insert(now);
        self.last_event_at = Some(now);
    }

    pub fn next_deadline(&self) -> Option<Instant> {
        let first = self.first_event_at?;
        let last = self.last_event_at?;
        Some((last + self.quiet_window).min(first + self.max_wait))
    }

    pub fn should_flush(&self, now: Instant) -> bool {
        self.next_deadline().is_some_and(|deadline| now >= deadline)
    }

    pub fn take_flush(&mut self, now: Instant) -> bool {
        if self.should_flush(now) {
            self.reset();
            true
        } else {
            false
        }
    }

    pub fn reset(&mut self) {
        self.first_event_at = None;
        self.last_event_at = None;
    }
}

/// Lock-free signal used by WinEvent callbacks to wake the persistent Tokio coalescing worker.
pub struct WindowChangeSignal {
    pending: AtomicBool,
    notify: tokio::sync::Notify,
}

impl WindowChangeSignal {
    pub fn new() -> Self {
        Self {
            pending: AtomicBool::new(false),
            notify: tokio::sync::Notify::new(),
        }
    }

    /// Marks a window change as pending and wakes the coalescing worker without blocking.
    #[inline]
    pub fn trigger(&self) {
        self.pending.store(true, Ordering::Release);
        self.notify.notify_one();
    }

    /// Wakes the worker without marking a new window change (e.g. on shutdown).
    #[inline]
    pub fn wake(&self) {
        self.notify.notify_one();
    }

    #[inline]
    fn take_pending(&self) -> bool {
        self.pending.swap(false, Ordering::AcqRel)
    }
}

impl Default for WindowChangeSignal {
    fn default() -> Self {
        Self::new()
    }
}

/// Persistent Tokio worker that coalesces window-change notifications using `DebounceState`.
/// Exits cleanly once `is_shutting_down()` returns `true`.
pub async fn run_window_change_worker<S, F>(
    signal: Arc<WindowChangeSignal>,
    quiet_window: Duration,
    max_wait: Duration,
    shutdown_poll: Duration,
    is_shutting_down: S,
    mut on_flush: F,
) where
    S: Fn() -> bool,
    F: FnMut(),
{
    let mut state = DebounceState::new(quiet_window, max_wait);

    loop {
        if is_shutting_down() {
            break;
        }

        if !state.is_pending() {
            if signal.take_pending() {
                state.record_event(Instant::now());
                continue;
            }
            let _ = tokio::time::timeout(shutdown_poll, signal.notify.notified()).await;
            continue;
        }

        let now = Instant::now();
        if state.take_flush(now) {
            if is_shutting_down() {
                break;
            }
            on_flush();
            continue;
        }

        let Some(deadline) = state.next_deadline() else {
            continue;
        };
        let sleep_until = deadline.min(now + shutdown_poll);
        let _ = tokio::time::timeout_at(
            tokio::time::Instant::from_std(sleep_until),
            signal.notify.notified(),
        )
        .await;

        if is_shutting_down() {
            break;
        }

        if signal.take_pending() {
            state.record_event(Instant::now());
        }
    }
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum ThumbnailCaptureKind {
    Focus,
    Restore,
}

impl ThumbnailCaptureKind {
    #[inline]
    pub const fn settle_delay(self) -> Duration {
        match self {
            Self::Focus => FOCUS_THUMBNAIL_SETTLE_DELAY,
            Self::Restore => RESTORE_THUMBNAIL_SETTLE_DELAY,
        }
    }

    #[inline]
    pub const fn cache_cooldown_ms(self) -> i64 {
        match self {
            Self::Focus => FOCUS_THUMBNAIL_COOLDOWN_MS,
            Self::Restore => RESTORE_THUMBNAIL_COOLDOWN_MS,
        }
    }
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub struct ThumbnailCaptureRequest {
    pub hwnd: isize,
    pub kind: ThumbnailCaptureKind,
}

/// Returns `true` when the cached thumbnail for a window is still within its cooldown period.
#[inline]
pub fn should_skip_thumbnail_capture(
    last_cached_ms: Option<i64>,
    now_ms: i64,
    kind: ThumbnailCaptureKind,
) -> bool {
    last_cached_ms.is_some_and(|ts| now_ms.saturating_sub(ts) < kind.cache_cooldown_ms())
}

/// Lock-free single-slot mailbox that retains only the latest pending thumbnail capture request.
pub struct LatestThumbnailSlot {
    latest: AtomicPtr<ThumbnailCaptureRequest>,
    worker: OnceLock<std::thread::Thread>,
}

impl LatestThumbnailSlot {
    pub fn new() -> Self {
        Self {
            latest: AtomicPtr::new(std::ptr::null_mut()),
            worker: OnceLock::new(),
        }
    }

    /// Associates the persistent worker thread so `submit` can wake it without locks.
    pub fn attach_worker(&self, thread: std::thread::Thread) {
        let _ = self.worker.set(thread);
        if let Some(t) = self.worker.get() {
            t.unpark();
        }
    }

    /// Stores `req` as the latest pending capture, dropping any older unconsumed request,
    /// and unparks the worker thread without blocking.
    pub fn submit(&self, req: ThumbnailCaptureRequest) {
        let ptr = Box::into_raw(Box::new(req));
        let prev = self.latest.swap(ptr, Ordering::AcqRel);
        if !prev.is_null() {
            // SAFETY: `prev` was allocated via `Box::into_raw` and we hold unique ownership via `swap`.
            unsafe {
                drop(Box::from_raw(prev));
            }
        }
        if let Some(t) = self.worker.get() {
            t.unpark();
        }
    }

    /// Takes the latest pending capture request, if any.
    pub fn take(&self) -> Option<ThumbnailCaptureRequest> {
        let ptr = self.latest.swap(std::ptr::null_mut(), Ordering::AcqRel);
        if ptr.is_null() {
            None
        } else {
            // SAFETY: `ptr` was allocated via `Box::into_raw` and we hold unique ownership via `swap`.
            Some(unsafe { *Box::from_raw(ptr) })
        }
    }

    /// Wakes the worker thread (e.g. on shutdown).
    pub fn wake(&self) {
        if let Some(t) = self.worker.get() {
            t.unpark();
        }
    }
}

impl Default for LatestThumbnailSlot {
    fn default() -> Self {
        Self::new()
    }
}

impl Drop for LatestThumbnailSlot {
    fn drop(&mut self) {
        let ptr = self.latest.swap(std::ptr::null_mut(), Ordering::AcqRel);
        if !ptr.is_null() {
            // SAFETY: `ptr` was allocated via `Box::into_raw` and we hold unique ownership.
            unsafe {
                drop(Box::from_raw(ptr));
            }
        }
    }
}

/// Persistent worker loop that coalesces rapid focus/restore thumbnail requests and captures
/// only the latest settled window. Exits cleanly once `is_shutting_down()` returns `true`.
pub fn run_thumbnail_worker<S, F>(
    slot: Arc<LatestThumbnailSlot>,
    shutdown_poll: Duration,
    is_shutting_down: S,
    mut on_capture: F,
) where
    S: Fn() -> bool,
    F: FnMut(ThumbnailCaptureRequest),
{
    run_thumbnail_worker_with_delays(slot, shutdown_poll, |kind| kind.settle_delay(), is_shutting_down, &mut on_capture);
}

fn run_thumbnail_worker_with_delays<D, S, F>(
    slot: Arc<LatestThumbnailSlot>,
    shutdown_poll: Duration,
    settle_delay_for: D,
    is_shutting_down: S,
    mut on_capture: F,
) where
    D: Fn(ThumbnailCaptureKind) -> Duration,
    S: Fn() -> bool,
    F: FnMut(ThumbnailCaptureRequest),
{
    let mut active: Option<(ThumbnailCaptureRequest, Instant)> = None;

    loop {
        if is_shutting_down() {
            break;
        }

        if let Some(newer) = slot.take() {
            let deadline = Instant::now() + settle_delay_for(newer.kind);
            active = Some((newer, deadline));
            continue;
        }

        let Some((req, deadline)) = active else {
            std::thread::park_timeout(shutdown_poll);
            continue;
        };

        let now = Instant::now();
        if now >= deadline {
            active = None;
            if is_shutting_down() {
                break;
            }
            on_capture(req);
        } else {
            let wait = (deadline - now).min(shutdown_poll);
            std::thread::park_timeout(wait);
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::sync::atomic::AtomicUsize;
    use std::sync::Mutex;

    #[test]
    fn rejects_non_zero_object_or_child_before_win32_queries() {
        let cases = [
            (1, 0),
            (-4, 0),
            (0, 1),
            (0, 42),
            (2, 3),
        ];

        for (id_object, id_child) in cases {
            assert!(!is_top_level_window_event(id_object, id_child));
            assert!(!should_trigger_capture_recheck(EVENT_OBJECT_SHOW, id_object, id_child));
            assert!(!should_trigger_capture_recheck(EVENT_OBJECT_DESTROY, id_object, id_child));

            let disposition = classify_window_change_event(
                true,
                EVENT_OBJECT_SHOW,
                id_object,
                id_child,
                || panic!("IsWindow must not be called for child/non-window objects"),
                || panic!("Window metadata must not be queried for child/non-window objects"),
            );
            assert_eq!(disposition, WindowChangeDisposition::Ignore);
        }
    }

    #[test]
    fn destroy_with_invalid_window_handle_bypasses_metadata_and_schedules_flush() {
        let disposition = classify_window_change_event(
            true,
            EVENT_OBJECT_DESTROY,
            0,
            0,
            || false,
            || panic!("GetWindowLongW/GetWindowThreadProcessId must be skipped when !IsWindow on destroy"),
        );
        assert_eq!(disposition, WindowChangeDisposition::ScheduleFlush);
        assert!(should_trigger_capture_recheck(EVENT_OBJECT_DESTROY, 0, 0));
    }

    #[test]
    fn non_destroy_with_invalid_window_handle_is_rejected() {
        for event in [EVENT_OBJECT_CREATE, EVENT_OBJECT_SHOW, EVENT_OBJECT_HIDE] {
            let disposition = classify_window_change_event(
                true,
                event,
                0,
                0,
                || false,
                || panic!("Metadata should not be queried when !IsWindow on non-destroy"),
            );
            assert_eq!(disposition, WindowChangeDisposition::Ignore);
        }
    }

    #[test]
    fn valid_top_level_window_checks_tool_window_and_own_process() {
        let normal = classify_window_change_event(
            true,
            EVENT_OBJECT_SHOW,
            0,
            0,
            || true,
            || WindowMetadata {
                is_tool_window: false,
                is_own_process: false,
            },
        );
        assert_eq!(normal, WindowChangeDisposition::ScheduleFlush);

        let tool = classify_window_change_event(
            true,
            EVENT_OBJECT_SHOW,
            0,
            0,
            || true,
            || WindowMetadata {
                is_tool_window: true,
                is_own_process: false,
            },
        );
        assert_eq!(tool, WindowChangeDisposition::Ignore);

        let own = classify_window_change_event(
            true,
            EVENT_OBJECT_DESTROY,
            0,
            0,
            || true,
            || WindowMetadata {
                is_tool_window: false,
                is_own_process: true,
            },
        );
        assert_eq!(own, WindowChangeDisposition::Ignore);

        let null_hwnd = classify_window_change_event(
            false,
            EVENT_OBJECT_DESTROY,
            0,
            0,
            || panic!("IsWindow must not be called for null HWND"),
            || panic!("Metadata must not be queried for null HWND"),
        );
        assert_eq!(null_hwnd, WindowChangeDisposition::Ignore);
    }

    #[test]
    fn capture_recheck_matches_top_level_show_hide_destroy_only() {
        assert!(should_trigger_capture_recheck(EVENT_OBJECT_SHOW, 0, 0));
        assert!(should_trigger_capture_recheck(EVENT_OBJECT_HIDE, 0, 0));
        assert!(should_trigger_capture_recheck(EVENT_OBJECT_DESTROY, 0, 0));
        assert!(!should_trigger_capture_recheck(EVENT_OBJECT_CREATE, 0, 0));
    }

    #[test]
    fn debounce_state_coalesces_burst_after_quiet_window() {
        let t0 = Instant::now();
        let mut state = DebounceState::new(WINDOW_CHANGE_QUIET_DEBOUNCE, WINDOW_CHANGE_MAX_WAIT);

        state.record_event(t0);
        state.record_event(t0 + Duration::from_millis(50));
        state.record_event(t0 + Duration::from_millis(120));

        assert!(!state.should_flush(t0 + Duration::from_millis(319)));
        assert!(state.should_flush(t0 + Duration::from_millis(320)));
        assert!(state.take_flush(t0 + Duration::from_millis(320)));
        assert!(!state.is_pending());
    }

    #[test]
    fn debounce_state_flushes_at_max_wait_under_continuous_churn() {
        let t0 = Instant::now();
        let mut state = DebounceState::new(WINDOW_CHANGE_QUIET_DEBOUNCE, WINDOW_CHANGE_MAX_WAIT);

        // Continuous events every 100ms would keep pushing the 200ms quiet window forever
        // without the 500ms max-wait ceiling.
        for step in 0..=4 {
            let t = t0 + Duration::from_millis(step * 100);
            state.record_event(t);
            assert!(!state.take_flush(t));
        }

        // At t = 499ms we have not reached the 500ms ceiling yet.
        assert!(!state.should_flush(t0 + Duration::from_millis(499)));
        // At t = 500ms the ceiling forces a flush despite the event at t = 400ms.
        assert!(state.take_flush(t0 + Duration::from_millis(500)));
        assert!(!state.is_pending());
    }

    #[test]
    fn async_window_change_worker_coalesces_burst_flushes_on_max_wait_and_stops_on_shutdown() {
        let runtime = tokio::runtime::Builder::new_current_thread()
            .enable_all()
            .build()
            .unwrap();

        runtime.block_on(async {
            let signal = Arc::new(WindowChangeSignal::new());
            let shutting_down = Arc::new(AtomicBool::new(false));
            let flushes = Arc::new(AtomicUsize::new(0));

            let worker = tokio::spawn({
                let signal = signal.clone();
                let shutting_down = shutting_down.clone();
                let flushes = flushes.clone();
                async move {
                    run_window_change_worker(
                        signal,
                        Duration::from_millis(40),
                        Duration::from_millis(100),
                        Duration::from_millis(25),
                        move || shutting_down.load(Ordering::Relaxed),
                        move || {
                            flushes.fetch_add(1, Ordering::Relaxed);
                        },
                    )
                    .await;
                }
            });

            // Burst of 5 rapid events should coalesce into 1 flush after quiet window.
            for _ in 0..5 {
                signal.trigger();
                tokio::time::sleep(Duration::from_millis(5)).await;
            }
            tokio::time::sleep(Duration::from_millis(80)).await;
            assert_eq!(flushes.load(Ordering::Relaxed), 1);

            // Continuous churn every 15ms for 160ms must still flush via max_wait (100ms).
            let before_churn = flushes.load(Ordering::Relaxed);
            for _ in 0..10 {
                signal.trigger();
                tokio::time::sleep(Duration::from_millis(15)).await;
            }
            assert!(
                flushes.load(Ordering::Relaxed) > before_churn,
                "continuous churn should flush via max_wait ceiling"
            );

            // Shutdown stops the worker cleanly without hanging.
            shutting_down.store(true, Ordering::Relaxed);
            signal.wake();
            tokio::time::timeout(Duration::from_millis(300), worker)
                .await
                .expect("worker should stop promptly on shutdown")
                .expect("worker task should not panic");
        });
    }

    #[test]
    fn thumbnail_cooldown_honors_focus_and_restore_thresholds() {
        assert!(!should_skip_thumbnail_capture(None, 10_000, ThumbnailCaptureKind::Focus));
        assert!(should_skip_thumbnail_capture(Some(8_001), 10_000, ThumbnailCaptureKind::Focus));
        assert!(!should_skip_thumbnail_capture(Some(8_000), 10_000, ThumbnailCaptureKind::Focus));

        assert!(!should_skip_thumbnail_capture(None, 10_000, ThumbnailCaptureKind::Restore));
        assert!(should_skip_thumbnail_capture(Some(9_701), 10_000, ThumbnailCaptureKind::Restore));
        assert!(!should_skip_thumbnail_capture(Some(9_700), 10_000, ThumbnailCaptureKind::Restore));
    }

    #[test]
    fn latest_thumbnail_slot_overwrites_older_pending_handles() {
        let slot = LatestThumbnailSlot::new();
        slot.submit(ThumbnailCaptureRequest {
            hwnd: 101,
            kind: ThumbnailCaptureKind::Focus,
        });
        slot.submit(ThumbnailCaptureRequest {
            hwnd: 202,
            kind: ThumbnailCaptureKind::Focus,
        });
        slot.submit(ThumbnailCaptureRequest {
            hwnd: 303,
            kind: ThumbnailCaptureKind::Restore,
        });

        assert_eq!(
            slot.take(),
            Some(ThumbnailCaptureRequest {
                hwnd: 303,
                kind: ThumbnailCaptureKind::Restore,
            })
        );
        assert_eq!(slot.take(), None);
    }

    #[test]
    fn thumbnail_worker_coalesces_rapid_requests_and_exits_on_shutdown() {
        let slot = Arc::new(LatestThumbnailSlot::new());
        let shutting_down = Arc::new(AtomicBool::new(false));
        let captured = Arc::new(Mutex::new(Vec::<ThumbnailCaptureRequest>::new()));

        let worker_slot = slot.clone();
        let worker_shutdown = shutting_down.clone();
        let worker_captured = captured.clone();

        let handle = std::thread::spawn(move || {
            run_thumbnail_worker_with_delays(
                worker_slot,
                Duration::from_millis(25),
                |_| Duration::from_millis(40),
                move || worker_shutdown.load(Ordering::Relaxed),
                move |req| {
                    worker_captured.lock().unwrap().push(req);
                },
            );
        });
        slot.attach_worker(handle.thread().clone());

        // Rapidly submit 3 different handles within the settle window; only the latest should capture.
        slot.submit(ThumbnailCaptureRequest {
            hwnd: 1,
            kind: ThumbnailCaptureKind::Focus,
        });
        std::thread::sleep(Duration::from_millis(10));
        slot.submit(ThumbnailCaptureRequest {
            hwnd: 2,
            kind: ThumbnailCaptureKind::Focus,
        });
        std::thread::sleep(Duration::from_millis(10));
        slot.submit(ThumbnailCaptureRequest {
            hwnd: 3,
            kind: ThumbnailCaptureKind::Restore,
        });

        std::thread::sleep(Duration::from_millis(100));
        assert_eq!(
            *captured.lock().unwrap(),
            vec![ThumbnailCaptureRequest {
                hwnd: 3,
                kind: ThumbnailCaptureKind::Restore,
            }]
        );

        shutting_down.store(true, Ordering::Relaxed);
        slot.wake();
        handle.join().expect("thumbnail worker should exit cleanly");
    }
}
