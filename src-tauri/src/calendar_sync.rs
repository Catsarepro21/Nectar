use std::collections::HashMap;
use std::path::PathBuf;
use std::sync::atomic::{AtomicBool, AtomicI64, Ordering};
use std::time::Duration;

use serde::{Deserialize, Serialize};
use tauri::{AppHandle, Emitter, Manager};

const CACHE_FILE: &str = "calendar_cache.json";
const DEFAULT_INTERVAL_MIN: i64 = 15;
const MIN_INTERVAL_MIN: i64 = 5;
pub const ACCOUNT_KEY: &str = "account";
pub const LOOKBACK_DAYS: i64 = 35;
pub const LOOKAHEAD_DAYS: i64 = 95;

static SYNCING: AtomicBool = AtomicBool::new(false);
static LAST_ATTEMPT_MS: AtomicI64 = AtomicI64::new(0);
static LAST_SYNCED_MS: AtomicI64 = AtomicI64::new(0);

#[derive(Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct CalEvent {
    pub uid: String,
    pub calendar: String,
    pub color: Option<String>,
    pub title: String,
    pub location: Option<String>,
    pub all_day: bool,
    pub start: i64,
    pub end: i64,
}

#[derive(Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct CalInfo {
    pub name: String,
    pub color: Option<String>,
}

#[derive(Clone, Default, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct SourceData {
    pub synced_at: Option<i64>,
    pub error: Option<String>,
    #[serde(default)]
    pub calendars: Vec<CalInfo>,
    #[serde(default)]
    pub events: Vec<CalEvent>,
}

#[derive(Default, Serialize, Deserialize)]
struct Store {
    #[serde(default)]
    sources: HashMap<String, SourceData>,
}

#[derive(Clone, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct AccountView {
    pub calendars: usize,
    pub events: usize,
    pub synced_at: Option<i64>,
    pub error: Option<String>,
}

#[derive(Clone, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct LinkView {
    pub id: String,
    pub name: String,
    pub provider: String,
    pub events: usize,
    pub synced_at: Option<i64>,
    pub error: Option<String>,
}

#[derive(Clone, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct CalendarState {
    pub connected: bool,
    pub synced_at: Option<i64>,
    pub account: Option<AccountView>,
    pub links: Vec<LinkView>,
    pub calendars: Vec<CalInfo>,
    pub events: Vec<CalEvent>,
}

pub fn now_ms() -> i64 {
    crate::utils::get_now_ms()
}

pub fn link_key(id: &str) -> String {
    format!("ics:{}", id)
}

fn cache_path(app: &AppHandle) -> Option<PathBuf> {
    app.path().app_config_dir().ok().map(|p| p.join(CACHE_FILE))
}

fn read_store(app: &AppHandle) -> Store {
    cache_path(app)
        .and_then(|p| std::fs::read_to_string(p).ok())
        .and_then(|s| serde_json::from_str(&s).ok())
        .unwrap_or_default()
}

fn write_store(app: &AppHandle, store: &Store) {
    let Some(path) = cache_path(app) else { return };
    if let Some(parent) = path.parent() {
        let _ = std::fs::create_dir_all(parent);
    }
    if let Ok(json) = serde_json::to_string(store) {
        let _ = std::fs::write(path, json);
    }
}

fn interval_minutes(app: &AppHandle) -> i64 {
    crate::utils::get_setting_str(app, "nectar-caldav-interval")
        .and_then(|s| s.parse::<i64>().ok())
        .unwrap_or(DEFAULT_INTERVAL_MIN)
        .max(MIN_INTERVAL_MIN)
}

fn state_from(app: &AppHandle, store: &Store) -> CalendarState {
    let mut events: Vec<CalEvent> = Vec::new();
    let mut calendars: Vec<CalInfo> = Vec::new();
    let mut latest: Option<i64> = None;
    let mut note = |synced: Option<i64>| latest = latest.max(synced);

    let account = crate::caldav::is_connected(app).then(|| {
        let data = store.sources.get(ACCOUNT_KEY).cloned().unwrap_or_default();
        events.extend(data.events.iter().cloned());
        calendars.extend(data.calendars.iter().cloned());
        note(data.synced_at);
        AccountView {
            calendars: data.calendars.len(),
            events: data.events.len(),
            synced_at: data.synced_at,
            error: data.error,
        }
    });

    let links = crate::ics::list_links(app)
        .into_iter()
        .map(|meta| {
            let data = store.sources.get(&link_key(&meta.id)).cloned().unwrap_or_default();
            events.extend(data.events.iter().cloned());
            calendars.push(CalInfo { name: meta.name.clone(), color: Some(crate::ics::color_for(&meta.id)) });
            note(data.synced_at);
            LinkView {
                id: meta.id,
                name: meta.name,
                provider: meta.provider,
                events: data.events.len(),
                synced_at: data.synced_at,
                error: data.error,
            }
        })
        .collect::<Vec<_>>();

    let local = crate::local_calendar::cal_events(app);
    let has_local = !local.is_empty();
    if has_local {
        events.extend(local);
        calendars.push(crate::local_calendar::calendar_info());
    }

    events.sort_by_key(|e| e.start);
    CalendarState {
        connected: account.is_some() || !links.is_empty() || has_local,
        synced_at: latest,
        account,
        links,
        calendars,
        events,
    }
}

pub fn current_state(app: &AppHandle) -> CalendarState {
    state_from(app, &read_store(app))
}

pub fn emit_state(app: &AppHandle) -> CalendarState {
    let state = current_state(app);
    let _ = app.emit("caldav-updated", &state);
    state
}

fn latest_synced_ms(store: &Store) -> i64 {
    store
        .sources
        .values()
        .filter_map(|s| s.synced_at)
        .max()
        .unwrap_or(0)
}

fn check_background_sync_due(now_ms: i64, interval_min: i64) -> bool {
    let last = LAST_SYNCED_MS
        .load(Ordering::Relaxed)
        .max(LAST_ATTEMPT_MS.load(Ordering::Relaxed));
    now_ms.saturating_sub(last) >= interval_min * 60_000
}

pub fn put_source(app: &AppHandle, key: &str, data: SourceData) {
    let mut store = read_store(app);
    store.sources.insert(key.to_string(), data);
    write_store(app, &store);
    LAST_SYNCED_MS.store(latest_synced_ms(&store), Ordering::Relaxed);
}

pub fn drop_source(app: &AppHandle, key: &str) {
    let mut store = read_store(app);
    if store.sources.remove(key).is_some() {
        write_store(app, &store);
        LAST_SYNCED_MS.store(latest_synced_ms(&store), Ordering::Relaxed);
    }
}

fn record(store: &mut Store, key: String, result: Result<(Vec<CalInfo>, Vec<CalEvent>), String>) {
    let entry = store.sources.entry(key).or_default();
    match result {
        Ok((calendars, events)) => {
            entry.calendars = calendars;
            entry.events = events;
            entry.synced_at = Some(now_ms());
            entry.error = None;
        }
        Err(e) => entry.error = Some(e),
    }
}

async fn sync(app: &AppHandle, background: bool) -> Result<CalendarState, String> {
    let creds = crate::caldav::stored_credentials(app);
    let links = crate::ics::list_links(app);
    if creds.is_none() && links.is_empty() {
        return Err("Connect a calendar account or add a calendar link first.".to_string());
    }
    if SYNCING.swap(true, Ordering::SeqCst) {
        return Err("A sync is already running.".to_string());
    }
    LAST_ATTEMPT_MS.store(now_ms(), Ordering::Relaxed);

    let mut store = read_store(app);

    if let Some(creds) = creds {
        let auth_failed = store
            .sources
            .get(ACCOUNT_KEY)
            .and_then(|s| s.error.as_deref())
            == Some(crate::caldav::AUTH_ERROR);
        if !(background && auth_failed) {
            let result = crate::caldav::fetch_all(&creds).await;
            record(&mut store, ACCOUNT_KEY.to_string(), result);
        }
    }

    for link in &links {
        let result = crate::ics::fetch_link(app, link).await.map(|events| (Vec::new(), events));
        record(&mut store, link_key(&link.id), result);
    }

    let wanted: Vec<String> = links.iter().map(|l| link_key(&l.id)).collect();
    store
        .sources
        .retain(|key, _| key == ACCOUNT_KEY || wanted.contains(key));

    SYNCING.store(false, Ordering::SeqCst);
    write_store(app, &store);
    LAST_SYNCED_MS.store(latest_synced_ms(&store), Ordering::Relaxed);
    let state = state_from(app, &store);
    let _ = app.emit("caldav-updated", &state);
    Ok(state)
}

/// True when no source reported an error on the last sync.
fn last_sync_clean(app: &AppHandle) -> bool {
    read_store(app).sources.values().all(|s| s.error.is_none())
}

pub fn start_background_sync(app: AppHandle) {
    tauri::async_runtime::spawn(async move {
        // Seed in-memory sync timestamp once from disk so idle ticks never re-read calendar_cache.json.
        LAST_SYNCED_MS.store(latest_synced_ms(&read_store(&app)), Ordering::Relaxed);

        // After a restart or crash, sync right away instead of waiting out the interval.
        // The network may not be back yet, so retry a few times until a sync comes through clean.
        if crate::state::RELAUNCHED.load(Ordering::Relaxed) {
            tokio::time::sleep(Duration::from_secs(5)).await;
            for _ in 0..6 {
                let has_source = crate::caldav::is_connected(&app) || !crate::ics::list_links(&app).is_empty();
                if !has_source {
                    break;
                }
                let _ = sync(&app, true).await;
                if last_sync_clean(&app) {
                    break;
                }
                tokio::time::sleep(Duration::from_secs(30)).await;
            }
        }
        tokio::time::sleep(Duration::from_secs(20)).await;
        loop {
            let has_source = crate::caldav::is_connected(&app) || !crate::ics::list_links(&app).is_empty();
            if has_source && check_background_sync_due(now_ms(), interval_minutes(&app)) {
                let _ = sync(&app, true).await;
            }
            tokio::time::sleep(Duration::from_secs(60)).await;
        }
    });
}

#[tauri::command]
pub async fn caldav_sync_now(app: AppHandle) -> Result<CalendarState, String> {
    sync(&app, false).await
}

#[tauri::command]
pub fn caldav_get_cache(app: AppHandle) -> CalendarState {
    current_state(&app)
}

#[cfg(test)]
mod calendar_sync_tests {
    use super::*;
    use std::sync::Mutex;

    static TEST_LOCK: Mutex<()> = Mutex::new(());

    #[test]
    fn background_schedule_uses_in_memory_last_synced_ms() {
        let _guard = TEST_LOCK.lock().unwrap();
        let base_ms = 1_700_000_000_000i64;
        let interval_min = 15i64;

        LAST_SYNCED_MS.store(base_ms, Ordering::Relaxed);
        LAST_ATTEMPT_MS.store(0, Ordering::Relaxed);

        // Idle ticks before interval elapses must not trigger a sync or disk read
        assert!(!check_background_sync_due(base_ms + 60_000, interval_min));
        assert!(!check_background_sync_due(base_ms + 14 * 60_000 + 59_999, interval_min));

        // Once the interval elapses, sync becomes due
        assert!(check_background_sync_due(base_ms + 15 * 60_000, interval_min));

        // Updating LAST_SYNCED_MS resets the window
        LAST_SYNCED_MS.store(base_ms + 15 * 60_000, Ordering::Relaxed);
        assert!(!check_background_sync_due(base_ms + 20 * 60_000, interval_min));

        // Recent attempt timestamp also gates retries even if synced_at did not advance
        LAST_ATTEMPT_MS.store(base_ms + 29 * 60_000, Ordering::Relaxed);
        assert!(!check_background_sync_due(base_ms + 30 * 60_000, interval_min));
        assert!(check_background_sync_due(base_ms + 44 * 60_000, interval_min));
    }

    #[test]
    fn latest_synced_ms_returns_max_source_timestamp() {
        let mut store = Store::default();
        assert_eq!(latest_synced_ms(&store), 0);

        store.sources.insert(
            "account".to_string(),
            SourceData {
                synced_at: Some(1_000),
                ..Default::default()
            },
        );
        store.sources.insert(
            "ics:work".to_string(),
            SourceData {
                synced_at: Some(5_000),
                ..Default::default()
            },
        );
        store.sources.insert(
            "ics:empty".to_string(),
            SourceData {
                synced_at: None,
                ..Default::default()
            },
        );

        assert_eq!(latest_synced_ms(&store), 5_000);
    }
}
