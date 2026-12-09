// Runtime controller for Nectar's native Adaptive Engine (src-tauri/src/adaptive_model.rs).
//
// Strict privacy & safety invariants:
// - Opt-in only (disabled by default; defaults to suggestion-only mode).
// - Reuses coarse foreground executable category + existing hardware_monitor telemetry.
// - Never collects window titles, URLs, screenshots, keystrokes, clipboard, or message contents.
// - Never logs raw activity history; optional persistence stores only bounded aggregate weights
//   via atomic temp-file + rename writes after explicit learn() or reset().
// - Automatic fan control is permanently disabled pending thermal safety & profile validation.

use crate::adaptive_model::{Activity, AdaptiveModel, Context};
use serde::{Deserialize, Serialize};
use std::path::PathBuf;
use std::sync::{Mutex, OnceLock};
use std::time::{Instant, SystemTime, UNIX_EPOCH};
use tauri::{AppHandle, Manager};

const MODEL_SCHEMA_VERSION: u32 = 1;
const MODEL_FILENAME: &str = "adaptive_model_v1.json";

#[derive(Serialize, Deserialize)]
struct PersistedModel {
    version: u32,
    model: AdaptiveModel,
}

#[derive(Serialize, Clone, Debug)]
#[serde(rename_all = "camelCase")]
pub struct CoarseSignals {
    pub app_category_bin: u8,
    pub cpu_band: u8,
    pub gpu_band: u8,
    pub fullscreen: bool,
    pub idle_band: u8,
    pub media_playing: bool,
    pub time_bucket: u8,
}

#[derive(Serialize, Clone, Debug)]
#[serde(rename_all = "camelCase")]
pub struct AdaptiveStateSnapshot {
    pub activity: String,
    pub confidence: f64,
    pub source: String, // "model" | "rules" | "manual-override" | "abstain"
    pub next_activity: Option<String>,
    pub next_confidence: Option<f64>,
    pub manual_override: Option<String>,
    pub total_samples: u32,
    pub class_counts: Vec<(String, u32)>,
    pub persistence_enabled: bool,
    pub fan_control_auto_allowed: bool,
    pub signals: CoarseSignals,
    pub updated_at_ms: u64,
}

struct ControllerState {
    model: AdaptiveModel,
    last_context: Option<Context>,
    last_signals: CoarseSignals,
    last_confirmed: Option<Activity>,
    manual_override: Option<Activity>,
    persistence_enabled: bool,
    loaded_from_disk: bool,
    last_evaluated_at: Option<Instant>,
}

impl Default for ControllerState {
    fn default() -> Self {
        Self {
            model: AdaptiveModel::default(),
            last_context: None,
            last_signals: CoarseSignals {
                app_category_bin: 6,
                cpu_band: 0,
                gpu_band: 0,
                fullscreen: false,
                idle_band: 0,
                media_playing: false,
                time_bucket: 0,
            },
            last_confirmed: None,
            manual_override: None,
            persistence_enabled: false,
            loaded_from_disk: false,
            last_evaluated_at: None,
        }
    }
}

static CONTROLLER: OnceLock<Mutex<ControllerState>> = OnceLock::new();

fn controller() -> &'static Mutex<ControllerState> {
    CONTROLLER.get_or_init(|| Mutex::new(ControllerState::default()))
}

pub fn activity_name(a: Activity) -> &'static str {
    match a {
        Activity::Idle => "Idle",
        Activity::Study => "Study",
        Activity::Development => "Development",
        Activity::Gaming => "Gaming",
        Activity::Creative => "Creative",
        Activity::Media => "Media",
        Activity::General => "General",
    }
}

pub fn parse_activity(raw: &str) -> Option<Activity> {
    match raw.trim().to_ascii_lowercase().as_str() {
        "idle" => Some(Activity::Idle),
        "study" => Some(Activity::Study),
        "development" | "dev" | "coding" => Some(Activity::Development),
        "gaming" | "game" => Some(Activity::Gaming),
        "creative" => Some(Activity::Creative),
        "media" => Some(Activity::Media),
        "general" => Some(Activity::General),
        _ => None,
    }
}

/// Maps only a coarse executable basename to a category bin (0..=6).
/// Never inspects window titles, URLs, or document names.
pub fn categorize_executable(exe_lower: &str) -> u8 {
    let base = exe_lower.trim_end_matches(".exe");
    if matches!(
        base,
        "code"
            | "code - insiders"
            | "cursor"
            | "windsurf"
            | "devenv"
            | "idea64"
            | "pycharm64"
            | "clion64"
            | "rustrover64"
            | "windowsterminal"
            | "wt"
            | "powershell"
            | "pwsh"
            | "alacritty"
            | "wezterm-gui"
            | "nvim"
    ) {
        return 2; // Development
    }
    if matches!(
        base,
        "anki"
            | "obsidian"
            | "notion"
            | "onenote"
            | "zotero"
            | "winword"
            | "excel"
            | "powerpnt"
            | "acrobat"
            | "sumatrapdf"
    ) {
        return 1; // Study
    }
    if matches!(
        base,
        "blender"
            | "photoshop"
            | "illustrator"
            | "premiere"
            | "afterfx"
            | "resolve"
            | "figma"
            | "krita"
            | "gimp-2.10"
            | "ableton live"
            | "fl64"
            | "godot"
            | "unrealeditor"
    ) {
        return 4; // Creative
    }
    if matches!(
        base,
        "spotify" | "vlc" | "mpv" | "foobar2000" | "itunes" | "musicbee" | "netflix"
    ) {
        return 5; // Media
    }
    if matches!(
        base,
        "steamwebhelper"
            | "epicgameslauncher"
            | "riotclientservices"
            | "valorant-win64-shipping"
            | "cs2"
            | "eldenring"
            | "cyberpunk2077"
            | "minecraft"
            | "javaw"
            | "robloxplayerbeta"
    ) {
        return 3; // Gaming
    }
    6 // General / ambiguous (including browsers — never scrapes URLs or titles)
}

fn bucket_percent(pct: u32) -> u8 {
    match pct {
        0..=9 => 0,
        10..=29 => 1,
        30..=54 => 2,
        55..=79 => 3,
        _ => 4,
    }
}

fn bucket_idle_sec(sec: u64) -> u8 {
    match sec {
        0..=29 => 0,
        30..=119 => 1,
        120..=299 => 2,
        300..=599 => 3,
        _ => 4,
    }
}

fn rule_based_hint(sig: &CoarseSignals) -> Option<(Activity, f64)> {
    if sig.idle_band >= 3 && !sig.media_playing {
        return Some((Activity::Idle, 0.86));
    }
    if sig.fullscreen && sig.gpu_band >= 2 {
        return Some((Activity::Gaming, 0.88));
    }
    match sig.app_category_bin {
        1 => Some((Activity::Study, 0.82)),
        2 => Some((Activity::Development, 0.85)),
        3 => Some((Activity::Gaming, 0.85)),
        4 => Some((Activity::Creative, 0.84)),
        5 => Some((Activity::Media, 0.83)),
        _ if sig.media_playing && sig.fullscreen => Some((Activity::Media, 0.82)),
        _ => None, // Abstain on ambiguous general/browser context
    }
}

#[cfg(windows)]
fn sample_foreground_exe_and_idle() -> (String, u64) {
    use windows::core::PWSTR;
    use windows::Win32::Foundation::CloseHandle;
    use windows::Win32::System::SystemInformation::GetTickCount;
    use windows::Win32::System::Threading::{
        OpenProcess, QueryFullProcessImageNameW, PROCESS_NAME_WIN32,
        PROCESS_QUERY_LIMITED_INFORMATION,
    };
    use windows::Win32::UI::Input::KeyboardAndMouse::{GetLastInputInfo, LASTINPUTINFO};
    use windows::Win32::UI::WindowsAndMessaging::{GetForegroundWindow, GetWindowThreadProcessId};

    let mut exe_name = String::new();
    let mut idle_sec = 0u64;

    unsafe {
        let mut lii = LASTINPUTINFO {
            cbSize: std::mem::size_of::<LASTINPUTINFO>() as u32,
            dwTime: 0,
        };
        if GetLastInputInfo(&mut lii).as_bool() {
            let elapsed_ms = GetTickCount().wrapping_sub(lii.dwTime);
            idle_sec = (elapsed_ms / 1000) as u64;
        }

        let hwnd = GetForegroundWindow();
        if !hwnd.0.is_null() {
            let mut pid = 0u32;
            GetWindowThreadProcessId(hwnd, Some(&mut pid));
            if pid != 0 {
                if let Ok(h) = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid) {
                    let mut buf = [0u16; 260];
                    let mut len = buf.len() as u32;
                    if QueryFullProcessImageNameW(
                        h,
                        PROCESS_NAME_WIN32,
                        PWSTR(buf.as_mut_ptr()),
                        &mut len,
                    )
                    .is_ok()
                    {
                        let full = String::from_utf16_lossy(&buf[..len as usize]);
                        if let Some(base) = std::path::Path::new(&full)
                            .file_name()
                            .and_then(|s| s.to_str())
                        {
                            exe_name = base.to_ascii_lowercase();
                        }
                    }
                    let _ = CloseHandle(h);
                }
            }
        }
    }

    (exe_name, idle_sec)
}

#[cfg(not(windows))]
fn sample_foreground_exe_and_idle() -> (String, u64) {
    (String::new(), 0)
}

fn model_file_path(app: &AppHandle) -> Option<PathBuf> {
    app.path()
        .app_data_dir()
        .ok()
        .map(|d| d.join(MODEL_FILENAME))
}

fn load_persisted_if_needed(app: &AppHandle, st: &mut ControllerState) {
    if st.loaded_from_disk {
        return;
    }
    st.loaded_from_disk = true;
    #[cfg(windows)]
    {
        st.persistence_enabled =
            crate::utils::get_setting_str(app, "nectar-adaptive-persist-model")
                .map(|v| v == "true")
                .unwrap_or(false);
    }
    if !st.persistence_enabled {
        return;
    }
    let Some(path) = model_file_path(app) else {
        return;
    };
    use std::io::Read;
    let Ok(file) = std::fs::File::open(&path) else {
        return;
    };
    let mut raw = String::new();
    if file.take(32_769).read_to_string(&mut raw).is_err() {
        return;
    }
    if raw.len() > 32_768 {
        return; // Reject oversized or corrupted files
    }
    if let Ok(parsed) = serde_json::from_str::<PersistedModel>(&raw) {
        if parsed.version == MODEL_SCHEMA_VERSION && parsed.model.is_valid() {
            st.model = parsed.model;
        }
    }
}

fn save_persisted_atomic(app: &AppHandle, model: &AdaptiveModel) {
    let Some(path) = model_file_path(app) else {
        return;
    };
    if let Some(parent) = path.parent() {
        let _ = std::fs::create_dir_all(parent);
    }
    let payload = PersistedModel {
        version: MODEL_SCHEMA_VERSION,
        model: model.clone(),
    };
    let Ok(json) = serde_json::to_string(&payload) else {
        return;
    };
    let tmp = path.with_extension("json.tmp");
    if std::fs::write(&tmp, json).is_ok() {
        let _ = std::fs::rename(&tmp, &path);
    }
}

fn build_snapshot(st: &ControllerState) -> AdaptiveStateSnapshot {
    let now_ms = SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .map(|d| d.as_millis() as u64)
        .unwrap_or(0);

    let (activity_opt, confidence, source) = if let Some(ov) = st.manual_override {
        (Some(ov), 1.0, "manual-override")
    } else if let Some(ctx) = st.last_context {
        if let Some(sug) = st.model.predict(ctx) {
            (Some(sug.activity), sug.confidence, "model")
        } else if let Some((act, conf)) = rule_based_hint(&st.last_signals) {
            (Some(act), conf, "rules")
        } else {
            (None, 0.0, "abstain")
        }
    } else if let Some((act, conf)) = rule_based_hint(&st.last_signals) {
        (Some(act), conf, "rules")
    } else {
        (None, 0.0, "abstain")
    };

    let next_pred = activity_opt.and_then(|cur| st.model.predict_next(cur));
    let counts = st.model.class_counts();
    let all = [
        Activity::Idle,
        Activity::Study,
        Activity::Development,
        Activity::Gaming,
        Activity::Creative,
        Activity::Media,
        Activity::General,
    ];
    let class_counts = all
        .iter()
        .enumerate()
        .map(|(i, &a)| (activity_name(a).to_string(), counts[i]))
        .collect();

    AdaptiveStateSnapshot {
        activity: activity_opt
            .map(|a| activity_name(a).to_string())
            .unwrap_or_else(|| "General".to_string()),
        confidence: (confidence * 1000.0).round() / 1000.0,
        source: source.to_string(),
        next_activity: next_pred.map(|s| activity_name(s.activity).to_string()),
        next_confidence: next_pred.map(|s| (s.confidence * 1000.0).round() / 1000.0),
        manual_override: st.manual_override.map(|a| activity_name(a).to_string()),
        total_samples: st.model.total_samples(),
        class_counts,
        persistence_enabled: st.persistence_enabled,
        fan_control_auto_allowed: false, // Permanently locked off pending thermal safety validation
        signals: st.last_signals.clone(),
        updated_at_ms: now_ms,
    }
}

#[tauri::command]
pub fn get_adaptive_state(app: AppHandle) -> Result<AdaptiveStateSnapshot, String> {
    let mut st = controller().lock().map_err(|e| e.to_string())?;
    load_persisted_if_needed(&app, &mut st);
    Ok(build_snapshot(&st))
}

#[tauri::command]
pub fn evaluate_adaptive_context(
    app: AppHandle,
    media_playing: Option<bool>,
    is_fullscreen: Option<bool>,
) -> Result<AdaptiveStateSnapshot, String> {
    #[cfg(windows)]
    if crate::utils::get_setting_str(&app, "nectar-adaptive-enabled").as_deref() != Some("true") {
        return Err("Adaptive Intelligence is disabled".into());
    }
    let (exe_lower, idle_sec) = sample_foreground_exe_and_idle();
    let (cpu, gpu) = crate::hardware_monitor::adaptive_utilization();

    let app_bin = categorize_executable(&exe_lower);
    let cpu_band = bucket_percent(cpu.unwrap_or(0));
    let gpu_band = bucket_percent(gpu.unwrap_or(0));
    let fullscreen = is_fullscreen.unwrap_or(false);
    let idle_band = bucket_idle_sec(idle_sec);
    let media = media_playing.unwrap_or(false);
    let hour = chrono::Local::now()
        .format("%H")
        .to_string()
        .parse::<u8>()
        .unwrap_or(12);
    let time_bucket = (hour / 3).min(7);

    let ctx = Context([
        Some(app_bin),
        cpu.map(bucket_percent),
        gpu.map(bucket_percent),
        Some(u8::from(fullscreen)),
        Some(idle_band),
        Some(u8::from(media)),
        Some(time_bucket),
    ]);

    let mut st = controller().lock().map_err(|e| e.to_string())?;
    load_persisted_if_needed(&app, &mut st);
    st.last_context = Some(ctx);
    st.last_signals = CoarseSignals {
        app_category_bin: app_bin,
        cpu_band,
        gpu_band,
        fullscreen,
        idle_band,
        media_playing: media,
        time_bucket,
    };
    st.last_evaluated_at = Some(Instant::now());
    Ok(build_snapshot(&st))
}

#[tauri::command]
pub fn submit_adaptive_feedback(
    app: AppHandle,
    label: String,
    confirm_transition: Option<bool>,
) -> Result<AdaptiveStateSnapshot, String> {
    let act = parse_activity(&label).ok_or_else(|| "Unsupported activity label".to_string())?;
    let mut st = controller().lock().map_err(|e| e.to_string())?;
    load_persisted_if_needed(&app, &mut st);

    let ctx = st.last_context.unwrap_or(Context([
        Some(st.last_signals.app_category_bin),
        Some(st.last_signals.cpu_band),
        Some(st.last_signals.gpu_band),
        Some(u8::from(st.last_signals.fullscreen)),
        Some(st.last_signals.idle_band),
        Some(u8::from(st.last_signals.media_playing)),
        Some(st.last_signals.time_bucket),
    ]));

    st.model.learn(ctx, act);
    if confirm_transition.unwrap_or(true) {
        if let Some(prev) = st.last_confirmed {
            st.model.learn_transition(prev, act);
        }
    }
    st.last_confirmed = Some(act);

    if st.persistence_enabled {
        save_persisted_atomic(&app, &st.model);
    }
    Ok(build_snapshot(&st))
}

#[tauri::command]
pub fn set_adaptive_override(
    app: AppHandle,
    activity: Option<String>,
) -> Result<AdaptiveStateSnapshot, String> {
    let parsed = match activity {
        Some(ref s) if !s.trim().is_empty() => {
            Some(parse_activity(s).ok_or_else(|| "Unsupported activity label".to_string())?)
        }
        _ => None,
    };
    let mut st = controller().lock().map_err(|e| e.to_string())?;
    load_persisted_if_needed(&app, &mut st);
    st.manual_override = parsed;
    Ok(build_snapshot(&st))
}

#[tauri::command]
pub fn set_adaptive_persistence(
    app: AppHandle,
    enabled: bool,
) -> Result<AdaptiveStateSnapshot, String> {
    let mut st = controller().lock().map_err(|e| e.to_string())?;
    load_persisted_if_needed(&app, &mut st);
    st.persistence_enabled = enabled;
    if enabled {
        save_persisted_atomic(&app, &st.model);
    } else if let Some(path) = model_file_path(&app) {
        let _ = std::fs::remove_file(path);
    }
    Ok(build_snapshot(&st))
}

#[tauri::command]
pub fn reset_adaptive_model(app: AppHandle) -> Result<AdaptiveStateSnapshot, String> {
    let mut st = controller().lock().map_err(|e| e.to_string())?;
    st.model.reset();
    st.last_confirmed = None;
    st.manual_override = None;
    if let Some(path) = model_file_path(&app) {
        let _ = std::fs::remove_file(path);
    }
    Ok(build_snapshot(&st))
}

#[tauri::command]
pub fn export_adaptive_model() -> Result<String, String> {
    let st = controller().lock().map_err(|e| e.to_string())?;
    let payload = PersistedModel {
        version: MODEL_SCHEMA_VERSION,
        model: st.model.clone(),
    };
    serde_json::to_string_pretty(&payload).map_err(|e| e.to_string())
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn categorizes_known_executables_and_leaves_browsers_general() {
        assert_eq!(categorize_executable("code.exe"), 2);
        assert_eq!(categorize_executable("obsidian.exe"), 1);
        assert_eq!(categorize_executable("blender.exe"), 4);
        assert_eq!(categorize_executable("spotify.exe"), 5);
        assert_eq!(categorize_executable("msedge.exe"), 6);
        assert_eq!(categorize_executable("chrome.exe"), 6);
    }

    #[test]
    fn rule_hint_abstains_on_ambiguous_browser_context() {
        let sig = CoarseSignals {
            app_category_bin: 6,
            cpu_band: 1,
            gpu_band: 0,
            fullscreen: false,
            idle_band: 0,
            media_playing: false,
            time_bucket: 4,
        };
        assert!(rule_based_hint(&sig).is_none());
    }
}
