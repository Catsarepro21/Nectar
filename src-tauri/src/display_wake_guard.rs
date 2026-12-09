//! Platform-neutral helpers for display/wake event classification, trailing-edge
//! debouncing, monotonic volume-key debouncing, and appbar retry gating.

use std::sync::{
    atomic::{AtomicU64, Ordering},
    OnceLock,
};
use std::time::Instant;

pub const WM_DISPLAYCHANGE: u32 = 0x007E;
pub const WM_POWERBROADCAST: u32 = 0x0218;
pub const WM_WTSSESSION_CHANGE: u32 = 0x02B1;

pub const PBT_APMPOWERSTATUSCHANGE: u32 = 0x000A;
pub const PBT_APMRESUMESUSPEND: u32 = 0x0007;
pub const PBT_APMRESUMEAUTOMATIC: u32 = 0x0012;
pub const PBT_POWERSETTINGCHANGE: u32 = 0x8013;

#[allow(dead_code)]
pub const WTS_SESSION_LOCK: u32 = 0x0007;
pub const WTS_SESSION_UNLOCK: u32 = 0x0008;

#[allow(dead_code)]
pub const CONSOLE_DISPLAY_STATE_OFF: u32 = 0;
pub const CONSOLE_DISPLAY_STATE_ON: u32 = 1;
#[allow(dead_code)]
pub const CONSOLE_DISPLAY_STATE_DIMMED: u32 = 2;

pub const DISPLAY_CHANGE_SETTLE_DELAY_MS: u64 = 250;
pub const POWER_STATUS_SETTLE_DELAY_MS: u64 = 300;
pub const WAKE_OR_UNLOCK_SETTLE_DELAY_MS: u64 = 500;

/// Platform-neutral representation of a display/power/session window message.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub struct DisplayMonitorEvent {
    pub msg: u32,
    pub wparam: u32,
    /// `Some(state)` when `msg == WM_POWERBROADCAST`, `wparam == PBT_POWERSETTINGCHANGE`,
    /// and the power setting GUID matches `GUID_CONSOLE_DISPLAY_STATE`.
    pub console_display_state: Option<u32>,
}

/// Maps a display, power, or session message to its trailing-edge settle delay in milliseconds.
/// Returns `None` for events that should not trigger window repositioning (e.g. display off, lock).
pub fn classify_display_wake_delay_ms(event: DisplayMonitorEvent) -> Option<u64> {
    match event.msg {
        WM_DISPLAYCHANGE => Some(DISPLAY_CHANGE_SETTLE_DELAY_MS),
        WM_POWERBROADCAST => match event.wparam {
            PBT_APMRESUMEAUTOMATIC | PBT_APMRESUMESUSPEND => Some(WAKE_OR_UNLOCK_SETTLE_DELAY_MS),
            PBT_APMPOWERSTATUSCHANGE => Some(POWER_STATUS_SETTLE_DELAY_MS),
            PBT_POWERSETTINGCHANGE => match event.console_display_state {
                Some(CONSOLE_DISPLAY_STATE_ON) => Some(WAKE_OR_UNLOCK_SETTLE_DELAY_MS),
                _ => None,
            },
            _ => None,
        },
        WM_WTSSESSION_CHANGE => match event.wparam {
            WTS_SESSION_UNLOCK => Some(WAKE_OR_UNLOCK_SETTLE_DELAY_MS),
            _ => None,
        },
        _ => None,
    }
}

/// Advances a monotonic trailing-edge debounce sequence counter and returns the new token.
pub fn next_debounce_token(counter: &AtomicU64) -> u64 {
    counter.fetch_add(1, Ordering::AcqRel).wrapping_add(1)
}

/// Returns `true` only if `token` is still the latest issued debounce token.
pub fn should_run_debounced(counter: &AtomicU64, token: u64) -> bool {
    counter.load(Ordering::Acquire) == token
}

/// Lock-free, allocation-free monotonic debouncer backed by `Instant` and `saturating_sub`.
pub struct MonotonicDebouncer {
    origin: OnceLock<Instant>,
    last_elapsed_ms: AtomicU64,
    min_interval_ms: u64,
}

impl MonotonicDebouncer {
    const UNSET: u64 = u64::MAX;

    pub const fn new(min_interval_ms: u64) -> Self {
        Self {
            origin: OnceLock::new(),
            last_elapsed_ms: AtomicU64::new(Self::UNSET),
            min_interval_ms,
        }
    }

    /// Evaluates whether an event occurring right now should pass or be suppressed.
    pub fn allow_now(&self) -> bool {
        self.allow_at(Instant::now())
    }

    /// Evaluates whether an event at `now` should pass or be suppressed.
    pub fn allow_at(&self, now: Instant) -> bool {
        let origin = *self.origin.get_or_init(|| now);
        let elapsed_ms = now.saturating_duration_since(origin).as_millis() as u64;
        self.allow_elapsed_ms(elapsed_ms)
    }

    /// Deterministic elapsed-milliseconds check using `saturating_sub` (no underflow panics).
    pub fn allow_elapsed_ms(&self, elapsed_ms: u64) -> bool {
        let last = self.last_elapsed_ms.load(Ordering::Relaxed);
        if last != Self::UNSET && elapsed_ms.saturating_sub(last) < self.min_interval_ms {
            return false;
        }
        self.last_elapsed_ms.store(elapsed_ms, Ordering::Relaxed);
        true
    }
}

/// Returns `true` only when the application is not shutting down and the target window label
/// still exists in the active window registry.
pub fn should_continue_appbar_retry(shutting_down: bool, window_active: bool) -> bool {
    !shutting_down && window_active
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::time::Duration;

    #[test]
    fn wake_classification_maps_expected_delays_and_ignores_off_or_lock() {
        assert_eq!(
            classify_display_wake_delay_ms(DisplayMonitorEvent {
                msg: WM_DISPLAYCHANGE,
                wparam: 0,
                console_display_state: None,
            }),
            Some(DISPLAY_CHANGE_SETTLE_DELAY_MS)
        );
        assert_eq!(
            classify_display_wake_delay_ms(DisplayMonitorEvent {
                msg: WM_POWERBROADCAST,
                wparam: PBT_APMRESUMEAUTOMATIC,
                console_display_state: None,
            }),
            Some(WAKE_OR_UNLOCK_SETTLE_DELAY_MS)
        );
        assert_eq!(
            classify_display_wake_delay_ms(DisplayMonitorEvent {
                msg: WM_POWERBROADCAST,
                wparam: PBT_APMRESUMESUSPEND,
                console_display_state: None,
            }),
            Some(WAKE_OR_UNLOCK_SETTLE_DELAY_MS)
        );
        assert_eq!(
            classify_display_wake_delay_ms(DisplayMonitorEvent {
                msg: WM_POWERBROADCAST,
                wparam: PBT_APMPOWERSTATUSCHANGE,
                console_display_state: None,
            }),
            Some(POWER_STATUS_SETTLE_DELAY_MS)
        );
        assert_eq!(
            classify_display_wake_delay_ms(DisplayMonitorEvent {
                msg: WM_POWERBROADCAST,
                wparam: PBT_POWERSETTINGCHANGE,
                console_display_state: Some(CONSOLE_DISPLAY_STATE_ON),
            }),
            Some(WAKE_OR_UNLOCK_SETTLE_DELAY_MS)
        );
        assert_eq!(
            classify_display_wake_delay_ms(DisplayMonitorEvent {
                msg: WM_WTSSESSION_CHANGE,
                wparam: WTS_SESSION_UNLOCK,
                console_display_state: None,
            }),
            Some(WAKE_OR_UNLOCK_SETTLE_DELAY_MS)
        );

        // Display off, dimmed, unrelated power setting, and session lock must be ignored.
        assert_eq!(
            classify_display_wake_delay_ms(DisplayMonitorEvent {
                msg: WM_POWERBROADCAST,
                wparam: PBT_POWERSETTINGCHANGE,
                console_display_state: Some(CONSOLE_DISPLAY_STATE_OFF),
            }),
            None
        );
        assert_eq!(
            classify_display_wake_delay_ms(DisplayMonitorEvent {
                msg: WM_POWERBROADCAST,
                wparam: PBT_POWERSETTINGCHANGE,
                console_display_state: Some(CONSOLE_DISPLAY_STATE_DIMMED),
            }),
            None
        );
        assert_eq!(
            classify_display_wake_delay_ms(DisplayMonitorEvent {
                msg: WM_POWERBROADCAST,
                wparam: PBT_POWERSETTINGCHANGE,
                console_display_state: None,
            }),
            None
        );
        assert_eq!(
            classify_display_wake_delay_ms(DisplayMonitorEvent {
                msg: WM_WTSSESSION_CHANGE,
                wparam: WTS_SESSION_LOCK,
                console_display_state: None,
            }),
            None
        );
    }

    #[test]
    fn trailing_edge_debounce_suppresses_intermediate_burst_and_runs_final_event() {
        let seq = AtomicU64::new(0);

        // Simulate a rapid burst of display and power events arriving before settle.
        let t1 = next_debounce_token(&seq);
        let t2 = next_debounce_token(&seq);
        let t3 = next_debounce_token(&seq);
        let t4 = next_debounce_token(&seq);

        assert!(!should_run_debounced(&seq, t1));
        assert!(!should_run_debounced(&seq, t2));
        assert!(!should_run_debounced(&seq, t3));
        assert!(should_run_debounced(&seq, t4));

        // A subsequent event supersedes t4 and becomes the only runnable token.
        let t5 = next_debounce_token(&seq);
        assert!(!should_run_debounced(&seq, t4));
        assert!(should_run_debounced(&seq, t5));
    }

    #[test]
    fn monotonic_volume_key_debounce_enforces_50ms_and_survives_clock_step() {
        let debouncer = MonotonicDebouncer::new(50);
        let base = Instant::now();

        // First press at t=0 passes immediately.
        assert!(debouncer.allow_at(base));
        // Presses within 50ms are suppressed.
        assert!(!debouncer.allow_at(base + Duration::from_millis(10)));
        assert!(!debouncer.allow_at(base + Duration::from_millis(49)));
        // Press at exactly 50ms passes.
        assert!(debouncer.allow_at(base + Duration::from_millis(50)));
        // Subsequent press within 50ms of t=50ms is suppressed.
        assert!(!debouncer.allow_at(base + Duration::from_millis(99)));
        // Press at t=100ms passes.
        assert!(debouncer.allow_at(base + Duration::from_millis(100)));

        // Simulated backward clock step (e.g. elapsed_ms < last) must never panic or stall
        // subsequent forward monotonic ticks.
        let debouncer_step = MonotonicDebouncer::new(50);
        assert!(debouncer_step.allow_elapsed_ms(1_000));
        assert!(!debouncer_step.allow_elapsed_ms(400)); // backward step safely saturates to 0 < 50
        assert!(debouncer_step.allow_elapsed_ms(1_050)); // monotonic progression still passes
    }

    #[test]
    fn retry_gate_aborts_on_shutdown_or_missing_window() {
        assert!(should_continue_appbar_retry(false, true));
        assert!(!should_continue_appbar_retry(true, true));
        assert!(!should_continue_appbar_retry(false, false));
        assert!(!should_continue_appbar_retry(true, false));
    }
}
