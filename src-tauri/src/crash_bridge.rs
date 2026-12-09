use serde::Serialize;
use std::collections::HashMap;
use std::sync::{Mutex, OnceLock};
use std::time::{Duration, Instant};

/// Maximum UTF-8 byte lengths for incoming frontend crash payloads so a runaway
/// stack trace can never blow past `MAX_LOG_BYTES` in `nectar.log`.
pub const MAX_LABEL_BYTES: usize = 64;
pub const MAX_SOURCE_BYTES: usize = 64;
pub const MAX_MESSAGE_BYTES: usize = 512;
pub const MAX_STACK_BYTES: usize = 2048;

/// Identical `(window_label, source, message)` entries within this window are
/// suppressed from `nectar.log` to prevent log-rotation churn.
const RATE_LIMIT_WINDOW: Duration = Duration::from_secs(5);
const MAX_RATE_LIMIT_ENTRIES: usize = 64;

#[derive(Debug, Clone, Serialize, PartialEq, Eq)]
#[serde(rename_all = "camelCase")]
pub struct FrontendCrashReport {
    pub logged: bool,
    pub rate_limited: bool,
    pub taskbar_restored: bool,
}

#[derive(Default)]
struct CrashRateLimiter {
    recent: HashMap<String, Instant>,
}

impl CrashRateLimiter {
    fn allow_at(&mut self, key: String, now: Instant) -> bool {
        if let Some(&prev) = self.recent.get(&key) {
            if now.saturating_duration_since(prev) < RATE_LIMIT_WINDOW {
                return false;
            }
        }
        if self.recent.len() >= MAX_RATE_LIMIT_ENTRIES {
            self.recent
                .retain(|_, ts| now.saturating_duration_since(*ts) < RATE_LIMIT_WINDOW);
            if self.recent.len() >= MAX_RATE_LIMIT_ENTRIES {
                if let Some(oldest_key) = self
                    .recent
                    .iter()
                    .min_by_key(|(_, ts)| *ts)
                    .map(|(k, _)| k.clone())
                {
                    self.recent.remove(&oldest_key);
                }
            }
        }
        self.recent.insert(key, now);
        true
    }
}

static RATE_LIMITER: OnceLock<Mutex<CrashRateLimiter>> = OnceLock::new();

fn limiter() -> &'static Mutex<CrashRateLimiter> {
    RATE_LIMITER.get_or_init(|| Mutex::new(CrashRateLimiter::default()))
}

pub fn is_dock_window_label(label: &str) -> bool {
    label == "dock" || label.starts_with("dock-")
}

/// Truncate `input` to at most `max_bytes` UTF-8 bytes without splitting a
/// multi-byte character. Appends `...` when truncated (within `max_bytes` if possible).
pub fn truncate_utf8_bytes(input: &str, max_bytes: usize) -> String {
    if input.len() <= max_bytes {
        return input.to_string();
    }
    if max_bytes <= 3 {
        let mut end = max_bytes;
        while end > 0 && !input.is_char_boundary(end) {
            end -= 1;
        }
        return input[..end].to_string();
    }
    let mut end = max_bytes - 3;
    while end > 0 && !input.is_char_boundary(end) {
        end -= 1;
    }
    let mut out = String::with_capacity(end + 3);
    out.push_str(&input[..end]);
    out.push_str("...");
    out
}

fn sanitize_single_line(input: &str, max_bytes: usize) -> String {
    let cleaned: String = input
        .chars()
        .map(|c| match c {
            '\r' | '\n' | '\t' => ' ',
            c if c.is_control() => ' ',
            other => other,
        })
        .collect();
    truncate_utf8_bytes(cleaned.trim(), max_bytes)
}

fn sanitize_stack(input: &str, max_bytes: usize) -> String {
    let cleaned: String = input
        .chars()
        .filter(|&c| c == '\n' || c == '\t' || !c.is_control())
        .collect();
    truncate_utf8_bytes(cleaned.trim(), max_bytes)
}

/// Formats a bounded, sanitized log line for `diagnostics::log` and returns
/// `(rate_limit_key, formatted_log_entry)`.
pub fn prepare_crash_log(
    window_label: &str,
    source: &str,
    is_root: bool,
    message: &str,
    component_stack: Option<&str>,
) -> (String, String) {
    let label = sanitize_single_line(window_label, MAX_LABEL_BYTES);
    let label = if label.is_empty() { "unknown".to_string() } else { label };
    let src = sanitize_single_line(source, MAX_SOURCE_BYTES);
    let src = if src.is_empty() { "frontend".to_string() } else { src };
    let msg = sanitize_single_line(message, MAX_MESSAGE_BYTES);
    let msg = if msg.is_empty() { "(no message)".to_string() } else { msg };

    let scope = if is_root { "root" } else { "non-root" };
    let key = format!("{label}|{src}|{scope}|{msg}");

    let mut entry = format!("FRONTEND CRASH [{label}] ({src}, {scope}): {msg}");
    if let Some(raw_stack) = component_stack {
        let stack = sanitize_stack(raw_stack, MAX_STACK_BYTES);
        if !stack.is_empty() {
            entry.push_str("\n  componentStack: ");
            entry.push_str(&stack.replace('\n', "\n    "));
        }
    }
    (key, entry)
}

/// Checks the global rate limiter and returns `Some(log_entry)` if this crash
/// should be written to `nectar.log`, or `None` if it was recently logged.
pub fn check_and_format_crash(
    window_label: &str,
    source: &str,
    is_root: bool,
    message: &str,
    component_stack: Option<&str>,
) -> Option<String> {
    let (key, entry) = prepare_crash_log(window_label, source, is_root, message, component_stack);
    let allowed = limiter()
        .lock()
        .unwrap_or_else(|e| e.into_inner())
        .allow_at(key, Instant::now());
    if allowed {
        Some(entry)
    } else {
        None
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn truncates_utf8_without_splitting_multibyte_chars() {
        let emoji_str = "🔥".repeat(20); // 80 bytes
        let out = truncate_utf8_bytes(&emoji_str, 15);
        assert!(out.len() <= 15);
        assert!(out.ends_with("..."));
        assert!(std::str::from_utf8(out.as_bytes()).is_ok());

        let short = "hello";
        assert_eq!(truncate_utf8_bytes(short, 10), "hello");
    }

    #[test]
    fn caps_long_stack_and_message_bytes() {
        let huge_msg = "m".repeat(MAX_MESSAGE_BYTES * 3);
        let huge_stack = "at Component (src/App.tsx:10:5)\n".repeat(300);
        let (_, entry) = prepare_crash_log("dock", "react-root", true, &huge_msg, Some(&huge_stack));
        assert!(entry.contains("FRONTEND CRASH [dock] (react-root, root):"));
        assert!(entry.len() < MAX_MESSAGE_BYTES + MAX_STACK_BYTES + 1024);
    }

    #[test]
    fn rate_limits_identical_crashes_within_window() {
        let mut rl = CrashRateLimiter::default();
        let t0 = Instant::now();
        assert!(rl.allow_at("dock|react-root|root|boom".into(), t0));
        assert!(!rl.allow_at("dock|react-root|root|boom".into(), t0 + Duration::from_secs(2)));
        assert!(rl.allow_at("dock|react-root|root|different".into(), t0 + Duration::from_secs(2)));
        assert!(rl.allow_at("dock|react-root|root|boom".into(), t0 + RATE_LIMIT_WINDOW + Duration::from_millis(1)));
    }

    #[test]
    fn detects_primary_and_secondary_dock_labels() {
        assert!(is_dock_window_label("dock"));
        assert!(is_dock_window_label("dock-1"));
        assert!(is_dock_window_label("dock-monitor2"));
        assert!(!is_dock_window_label("main"));
        assert!(!is_dock_window_label("settings"));
        assert!(!is_dock_window_label("docking"));
    }
}
