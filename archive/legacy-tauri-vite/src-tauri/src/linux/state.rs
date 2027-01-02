use crate::types::IntRect;
use std::collections::{HashMap, HashSet};
use std::sync::atomic::{AtomicBool, AtomicI64};
use std::sync::{Mutex, OnceLock};

pub static SHUTTING_DOWN: AtomicBool = AtomicBool::new(false);
pub static RELAUNCHED: AtomicBool = AtomicBool::new(false);
pub static SPLASH_FINISHED: AtomicBool = AtomicBool::new(false);
pub static OVERLAY_IN_SPLASH: AtomicBool = AtomicBool::new(false);

pub static MENU_IS_OPEN: AtomicBool = AtomicBool::new(false);
pub static MENU_RECT: Mutex<Option<IntRect>> = Mutex::new(None);
pub static DOCK_IS_DRAGGING: AtomicBool = AtomicBool::new(false);
pub static DOCK_HOVERED: AtomicBool = AtomicBool::new(false);
pub static NOTCH_HOVERED: AtomicBool = AtomicBool::new(false);
pub static NOTCH_HIDDEN: AtomicBool = AtomicBool::new(false);

pub static DOCK_RECT: Mutex<Option<IntRect>> = Mutex::new(None);
pub static DOCK_OVERLAP_RECT: Mutex<Option<IntRect>> = Mutex::new(None);
pub static NOTCH_RECT: Mutex<Option<IntRect>> = Mutex::new(None);

pub static VOLUME_MIXER_RECT: Mutex<Option<(f64, f64, f64, f64)>> = Mutex::new(None);

pub static CURRENT_FOREGROUND_FULLSCREEN: AtomicBool = AtomicBool::new(false);
pub static CURRENT_FOREGROUND_MAXIMIZED: AtomicBool = AtomicBool::new(false);
pub static LAST_FOCUS_CHANGE_MS: AtomicI64 = AtomicI64::new(0);

pub static SETTINGS_CACHE: OnceLock<Mutex<HashMap<String, serde_json::Value>>> = OnceLock::new();
pub static FOCUS_TIMESTAMPS: OnceLock<Mutex<HashMap<isize, i64>>> = OnceLock::new();
pub static ICON_CACHE: OnceLock<Mutex<HashMap<String, (String, i64)>>> = OnceLock::new();

pub fn focus_timestamps() -> &'static Mutex<HashMap<isize, i64>> {
    FOCUS_TIMESTAMPS.get_or_init(|| Mutex::new(HashMap::new()))
}

pub fn record_focus_timestamp(hwnd: isize, now: i64) {
    if let Ok(mut guard) = focus_timestamps().lock() {
        crate::bounded_cache::focus_timestamps_record(&mut guard, hwnd, now);
    }
}

pub fn prune_focus_timestamps_with_live_set(live_hwnds: &HashSet<isize>) {
    if let Ok(mut guard) = focus_timestamps().lock() {
        crate::bounded_cache::focus_timestamps_prune_to_live_set(&mut guard, live_hwnds);
    }
}

pub fn icon_cache() -> &'static Mutex<HashMap<String, (String, i64)>> {
    ICON_CACHE.get_or_init(|| Mutex::new(HashMap::new()))
}

pub fn get_cached_icon(key: &str) -> Option<String> {
    let mut guard = icon_cache().lock().ok()?;
    crate::bounded_cache::icon_cache_get(&mut guard, key, crate::utils::get_now_ms())
}

pub fn cache_icon(key: String, icon: String) {
    if let Ok(mut guard) = icon_cache().lock() {
        crate::bounded_cache::icon_cache_insert(&mut guard, key, icon, crate::utils::get_now_ms());
    }
}
