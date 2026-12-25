use std::collections::{HashMap, HashSet};
use std::path::Path;
use std::sync::Mutex;

pub const ICON_CACHE_MAX_ENTRIES: usize = 256;
pub const ICON_CACHE_MAX_BYTES: usize = 16 * 1024 * 1024;
pub const PROCESS_NAME_CACHE_MAX_ENTRIES: usize = 256;
pub const FOCUS_TIMESTAMPS_MAX_ENTRIES: usize = 256;

/// Read an icon from the bounded icon cache, updating its last-access timestamp on hit.
pub fn icon_cache_get(
    map: &mut HashMap<String, (String, i64)>,
    key: &str,
    now: i64,
) -> Option<String> {
    if let Some((icon, ts)) = map.get_mut(key) {
        *ts = now;
        Some(icon.clone())
    } else {
        None
    }
}

/// Insert an icon into the bounded icon cache, evicting the oldest-accessed entries
/// whenever the map exceeds `ICON_CACHE_MAX_ENTRIES` or `ICON_CACHE_MAX_BYTES`.
pub fn icon_cache_insert(
    map: &mut HashMap<String, (String, i64)>,
    key: String,
    value: String,
    now: i64,
) {
    icon_cache_insert_with_limits(
        map,
        key,
        value,
        now,
        ICON_CACHE_MAX_ENTRIES,
        ICON_CACHE_MAX_BYTES,
    );
}

pub fn icon_cache_insert_with_limits(
    map: &mut HashMap<String, (String, i64)>,
    key: String,
    value: String,
    now: i64,
    max_entries: usize,
    max_bytes: usize,
) {
    if max_entries == 0 || value.len() > max_bytes {
        return;
    }
    map.insert(key.clone(), (value, now));
    let mut bytes: usize = map.values().map(|(v, _)| v.len()).sum();
    while map.len() > max_entries || bytes > max_bytes {
        let oldest = map
            .iter()
            .min_by_key(|(k, (_, ts))| (*ts, *k == &key))
            .map(|(k, _)| k.clone());
        let Some(evict_key) = oldest else {
            break;
        };
        if let Some((removed, _)) = map.remove(&evict_key) {
            bytes = bytes.saturating_sub(removed.len());
        }
    }
}

/// Convert the bounded icon cache into a plain `key -> data_uri` map for
/// backward-compatible persistence in `icons_cache.json`.
pub fn icon_cache_to_plain_map(map: &HashMap<String, (String, i64)>) -> HashMap<String, String> {
    map.iter()
        .map(|(k, (v, _))| (k.clone(), v.clone()))
        .collect()
}

/// Hydrate a bounded icon cache from a legacy `HashMap<String, String>` disk cache,
/// enforcing entry and byte limits immediately on load.
pub fn icon_cache_from_plain_map(
    plain: HashMap<String, String>,
    now: i64,
) -> HashMap<String, (String, i64)> {
    let mut bounded = HashMap::new();
    for (idx, (k, v)) in plain.into_iter().enumerate() {
        icon_cache_insert(&mut bounded, k, v, now.saturating_add(idx as i64));
    }
    bounded
}

/// Hydrate a bounded icon cache from a timestamped `HashMap<String, (String, i64)>` disk cache,
/// preserving the most recently accessed entries within configured limits.
pub fn icon_cache_from_timestamped_map(
    entries: HashMap<String, (String, i64)>,
) -> HashMap<String, (String, i64)> {
    let mut items: Vec<(String, String, i64)> = entries
        .into_iter()
        .map(|(k, (v, ts))| (k, v, ts))
        .collect();
    items.sort_by_key(|(_, _, ts)| *ts);
    let mut bounded = HashMap::new();
    for (k, v, ts) in items {
        icon_cache_insert(&mut bounded, k, v, ts);
    }
    bounded
}

/// Read an executable's cached `FileDescription` (`Option<String>`), refreshing its access timestamp.
pub fn process_name_cache_get(
    map: &mut HashMap<String, (Option<String>, i64)>,
    path: &str,
    now: i64,
) -> Option<Option<String>> {
    if let Some((desc, ts)) = map.get_mut(path) {
        *ts = now;
        Some(desc.clone())
    } else {
        None
    }
}

/// Insert an executable's `FileDescription` into the bounded process-name cache,
/// evicting the oldest-accessed entries above `PROCESS_NAME_CACHE_MAX_ENTRIES`.
pub fn process_name_cache_insert(
    map: &mut HashMap<String, (Option<String>, i64)>,
    path: String,
    desc: Option<String>,
    now: i64,
) {
    process_name_cache_insert_with_limit(map, path, desc, now, PROCESS_NAME_CACHE_MAX_ENTRIES);
}

pub fn process_name_cache_insert_with_limit(
    map: &mut HashMap<String, (Option<String>, i64)>,
    path: String,
    desc: Option<String>,
    now: i64,
    max_entries: usize,
) {
    if max_entries == 0 {
        return;
    }
    map.insert(path.clone(), (desc, now));
    while map.len() > max_entries {
        let oldest = map
            .iter()
            .min_by_key(|(k, (_, ts))| (*ts, *k == &path))
            .map(|(k, _)| k.clone());
        let Some(evict_key) = oldest else {
            break;
        };
        map.remove(&evict_key);
    }
}

/// Fallback friendly name when an executable has no `FileDescription` version resource.
pub fn format_process_name_fallback(path: &str) -> String {
    let file_name = path.rsplit(['\\', '/']).next().unwrap_or(path);
    Path::new(file_name)
        .file_stem()
        .and_then(|s| s.to_str())
        .filter(|s| !s.is_empty())
        .map(|stem| {
            let mut chars = stem.chars();
            match chars.next() {
                Some(first) => first.to_uppercase().collect::<String>() + chars.as_str(),
                None => stem.to_string(),
            }
        })
        .unwrap_or_else(|| "Unknown app".to_string())
}

/// Look up or resolve an executable's `FileDescription` using a single shared bounded cache.
/// `resolver` is always invoked outside the cache mutex guard.
pub fn cached_exe_description_with<F>(
    cache: &Mutex<HashMap<String, (Option<String>, i64)>>,
    path: &str,
    now: i64,
    resolver: F,
) -> Option<String>
where
    F: FnOnce(&str) -> Option<String>,
{
    if let Ok(mut guard) = cache.lock() {
        if let Some(hit) = process_name_cache_get(&mut guard, path, now) {
            return hit;
        }
    }
    let resolved = resolver(path);
    if let Ok(mut guard) = cache.lock() {
        process_name_cache_insert(&mut guard, path.to_string(), resolved.clone(), now);
    }
    resolved
}

/// Look up or resolve a friendly process name (cached `FileDescription`, else capitalized stem)
/// through the same shared bounded cache as `cached_exe_description_with`.
pub fn cached_friendly_process_name_with<F>(
    cache: &Mutex<HashMap<String, (Option<String>, i64)>>,
    path: &str,
    now: i64,
    resolver: F,
) -> String
where
    F: FnOnce(&str) -> Option<String>,
{
    cached_exe_description_with(cache, path, now, resolver)
        .unwrap_or_else(|| format_process_name_fallback(path))
}

/// Evict the oldest entries from `FOCUS_TIMESTAMPS` until `len <= max_entries`.
pub fn focus_timestamps_cap(
    map: &mut HashMap<isize, i64>,
    max_entries: usize,
    keep_hwnd: Option<isize>,
) {
    while map.len() > max_entries {
        let oldest = map
            .iter()
            .min_by_key(|(hwnd, ts)| (**ts, keep_hwnd.is_some_and(|keep| **hwnd == keep)))
            .map(|(&hwnd, _)| hwnd);
        let Some(evict_hwnd) = oldest else {
            break;
        };
        map.remove(&evict_hwnd);
    }
}

/// Record a window focus timestamp and enforce the 256-entry cap.
pub fn focus_timestamps_record(map: &mut HashMap<isize, i64>, hwnd: isize, now: i64) {
    map.insert(hwnd, now);
    focus_timestamps_cap(map, FOCUS_TIMESTAMPS_MAX_ENTRIES, Some(hwnd));
}

/// Retain only handles present in `live_hwnds` and enforce the 256-entry cap.
pub fn focus_timestamps_prune_to_live_set(
    map: &mut HashMap<isize, i64>,
    live_hwnds: &HashSet<isize>,
) {
    map.retain(|hwnd, _| live_hwnds.contains(hwnd));
    focus_timestamps_cap(map, FOCUS_TIMESTAMPS_MAX_ENTRIES, None);
}

/// Remove handles previously verified as closed (outside the mutex) and enforce the 256-entry cap.
pub fn focus_timestamps_remove_dead_and_cap(
    map: &mut HashMap<isize, i64>,
    dead_hwnds: &[isize],
    keep_hwnd: Option<isize>,
) {
    for hwnd in dead_hwnds {
        if keep_hwnd != Some(*hwnd) {
            map.remove(hwnd);
        }
    }
    focus_timestamps_cap(map, FOCUS_TIMESTAMPS_MAX_ENTRIES, keep_hwnd);
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::sync::atomic::{AtomicUsize, Ordering};

    #[test]
    fn icon_cache_enforces_entry_cap_and_evicts_oldest() {
        let mut map = HashMap::new();
        for i in 0..300 {
            icon_cache_insert(&mut map, format!("app-{i}"), format!("icon-{i}"), i as i64);
        }
        assert_eq!(map.len(), ICON_CACHE_MAX_ENTRIES);
        assert!(!map.contains_key("app-0"));
        assert!(!map.contains_key("app-43"));
        assert!(map.contains_key("app-44"));
        assert!(map.contains_key("app-299"));
    }

    #[test]
    fn icon_cache_refreshes_timestamp_on_get_before_eviction() {
        let mut map = HashMap::new();
        for i in 0..ICON_CACHE_MAX_ENTRIES {
            icon_cache_insert(&mut map, format!("app-{i}"), format!("icon-{i}"), i as i64);
        }
        // Touch app-0 so app-1 becomes the oldest entry.
        assert_eq!(
            icon_cache_get(&mut map, "app-0", 10_000).as_deref(),
            Some("icon-0")
        );
        icon_cache_insert(&mut map, "app-new".into(), "icon-new".into(), 10_001);
        assert_eq!(map.len(), ICON_CACHE_MAX_ENTRIES);
        assert!(map.contains_key("app-0"));
        assert!(!map.contains_key("app-1"));
        assert!(map.contains_key("app-new"));
    }

    #[test]
    fn icon_cache_enforces_16_mib_byte_cap() {
        let mut map = HashMap::new();
        let one_mib = "A".repeat(1024 * 1024);
        for i in 0..24 {
            icon_cache_insert(&mut map, format!("big-{i}"), one_mib.clone(), i as i64);
        }
        let total_bytes: usize = map.values().map(|(v, _)| v.len()).sum();
        assert!(total_bytes <= ICON_CACHE_MAX_BYTES);
        assert_eq!(map.len(), 16);
        assert!(!map.contains_key("big-0"));
        assert!(!map.contains_key("big-7"));
        assert!(map.contains_key("big-8"));
        assert!(map.contains_key("big-23"));
    }

    #[test]
    fn icon_cache_rejects_single_entry_larger_than_byte_cap() {
        let mut map = HashMap::new();
        icon_cache_insert(&mut map, "small".into(), "ok".into(), 1);
        let huge = "X".repeat(ICON_CACHE_MAX_BYTES + 1);
        icon_cache_insert(&mut map, "huge".into(), huge, 2);
        assert_eq!(map.len(), 1);
        assert!(map.contains_key("small"));
        assert!(!map.contains_key("huge"));
    }

    #[test]
    fn icon_cache_plain_map_roundtrip_is_backward_compatible_and_bounded() {
        let mut plain = HashMap::new();
        for i in 0..300 {
            plain.insert(format!("k-{i}"), format!("data:image/png;base64,{i}"));
        }
        let loaded = icon_cache_from_plain_map(plain, 100);
        assert_eq!(loaded.len(), ICON_CACHE_MAX_ENTRIES);
        let saved = icon_cache_to_plain_map(&loaded);
        assert_eq!(saved.len(), ICON_CACHE_MAX_ENTRIES);
        for (k, v) in &saved {
            assert_eq!(loaded.get(k).map(|(s, _)| s), Some(v));
        }
    }

    #[test]
    fn process_name_cache_is_shared_and_capped_at_256() {
        let cache = Mutex::new(HashMap::new());
        let calls = AtomicUsize::new(0);
        let resolver = |path: &str| {
            calls.fetch_add(1, Ordering::SeqCst);
            if path.ends_with("chrome.exe") {
                Some("Google Chrome".to_string())
            } else if path.ends_with("no_desc.exe") {
                None
            } else {
                Some(format!("App for {path}"))
            }
        };

        let d1 = cached_exe_description_with(&cache, r"C:\Apps\chrome.exe", 1, resolver);
        let f1 = cached_friendly_process_name_with(&cache, r"C:\Apps\chrome.exe", 2, resolver);
        assert_eq!(d1.as_deref(), Some("Google Chrome"));
        assert_eq!(f1, "Google Chrome");
        assert_eq!(calls.load(Ordering::SeqCst), 1);

        // Missing description is cached as None; friendly name falls back to capitalized stem.
        let d2 = cached_exe_description_with(&cache, r"C:\Apps\no_desc.exe", 3, resolver);
        let f2 = cached_friendly_process_name_with(&cache, r"C:\Apps\no_desc.exe", 4, resolver);
        assert_eq!(d2, None);
        assert_eq!(f2, "No_desc");
        assert_eq!(calls.load(Ordering::SeqCst), 2);

        // Exceed 256 entries and confirm oldest entries are evicted.
        for i in 0..300 {
            let path = format!(r"C:\Apps\tool_{i}.exe");
            let _ = cached_friendly_process_name_with(&cache, &path, 100 + i as i64, resolver);
        }
        let guard = cache.lock().unwrap();
        assert_eq!(guard.len(), PROCESS_NAME_CACHE_MAX_ENTRIES);
        assert!(!guard.contains_key(r"C:\Apps\chrome.exe"));
        assert!(guard.contains_key(r"C:\Apps\tool_299.exe"));
    }

    #[test]
    fn focus_timestamps_prunes_closed_hwnds_and_caps_at_256() {
        let mut map = HashMap::new();
        for h in 1..=300isize {
            focus_timestamps_record(&mut map, h, h as i64 * 10);
        }
        assert_eq!(map.len(), FOCUS_TIMESTAMPS_MAX_ENTRIES);
        assert!(!map.contains_key(&1));
        assert!(!map.contains_key(&44));
        assert!(map.contains_key(&45));
        assert!(map.contains_key(&300));

        // Prune to a smaller live set.
        let live: HashSet<isize> = [250, 299, 300].into_iter().collect();
        focus_timestamps_prune_to_live_set(&mut map, &live);
        assert_eq!(map.len(), 3);
        assert!(map.contains_key(&250));
        assert!(map.contains_key(&299));
        assert!(map.contains_key(&300));

        // Remove dead handles verified outside lock while keeping a newly focused handle.
        focus_timestamps_remove_dead_and_cap(&mut map, &[250, 299], Some(299));
        assert_eq!(map.len(), 2);
        assert!(!map.contains_key(&250));
        assert!(map.contains_key(&299));
        assert!(map.contains_key(&300));
    }
}
