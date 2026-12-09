use serde::{Deserialize, Serialize};

#[derive(Deserialize, Debug)]
#[serde(rename = "WmiMonitorBrightness")]
#[serde(rename_all = "PascalCase")]
pub struct WmiMonitorBrightness {
    pub current_brightness: u8,
}

#[derive(Clone, Serialize)]
pub struct AudioVisualizationData {
    pub frequencies: Vec<f32>,
}

#[derive(Serialize, Clone)]
pub struct MediaInfo {
    pub title: String,
    pub artist: String,
    pub is_playing: bool,
    pub has_media: bool,
    pub artwork: Option<Vec<String>>,
    #[serde(default)]
    pub position_ms: i64,
    #[serde(default)]
    pub duration_ms: i64,
    #[serde(default)]
    pub seek_enabled: bool,
    #[serde(default)]
    pub position_updated_at: u64,
    #[serde(default)]
    pub source_id: String,
}

pub enum SystemCommand {
    VolumeMute,
    VolumeUp,
    VolumeDown,
    SetVolume(f32),
    MediaPlayPause,
    MediaNext,
    MediaPrevious,
    MediaSeek(i64),
    ToggleVisibility(bool),
    BrightnessUp,
    BrightnessDown,
}

#[derive(Clone, Copy, Deserialize, Debug)]
pub struct IntRect {
    pub x: i32,
    pub y: i32,
    pub width: i32,
    pub height: i32,
}

#[derive(Clone, Copy, PartialEq, Eq, Debug)]
pub enum MonitorMode {
    Primary,
    All,
    Specific,
}

impl MonitorMode {
    pub fn from_setting(value: Option<&str>) -> Self {
        match value {
            Some("all") => MonitorMode::All,
            Some("specific") => MonitorMode::Specific,
            _ => MonitorMode::Primary,
        }
    }
}

#[derive(Clone, Copy, PartialEq, Eq, Debug)]
pub enum WindowKind {
    Dock,
    Notch,
}

#[derive(Clone, Serialize, Debug)]
pub struct MonitorInfo {
    pub id: String,
    pub label: String,
    pub x: i32,
    pub y: i32,
    pub width: u32,
    pub height: u32,
    pub is_primary: bool,
}

#[derive(Serialize, Deserialize, Clone, Debug)]
pub struct AppInfo {
    pub name: String,
    pub path: String,
    pub icon: Option<String>,
    pub is_running: bool,
    pub hwnd: Option<isize>,
    pub executable: Option<String>,
    pub all_hwnds: Option<Vec<(isize, String)>>, // (hwnd, title)
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub args: Option<String>,
}

#[derive(Clone, Serialize)]
pub struct BrightnessChangeEvent {
    pub brightness: u32,
}

#[derive(Clone, Serialize)]
pub struct WifiStatus {
    pub enabled: bool,
    pub connected: bool,
}

#[derive(Clone, Serialize)]
pub struct VolumeChangeEvent {
    pub volume: f32,
    pub is_muted: bool,
}

#[derive(Clone, Serialize)]
pub struct AudioSessionInfo {
    pub pid: u32,
    pub name: String,
    pub process_path: Option<String>,
    pub volume: f32,
    pub is_muted: bool,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum LeaseTransition {
    /// Lease count transitioned from 0 -> 1 (start worker).
    Started,
    /// Lease count remained >= 1 (keep worker running).
    Retained,
    /// Lease count transitioned from 1 -> 0 (stop worker).
    Stopped,
    /// Lease count remained 0 (worker already stopped).
    Idle,
}

#[derive(Debug, Default)]
pub struct WindowLeaseSet {
    leases: std::collections::HashSet<String>,
}

impl WindowLeaseSet {
    pub fn new() -> Self {
        Self {
            leases: std::collections::HashSet::new(),
        }
    }

    pub fn acquire(&mut self, label: &str) -> LeaseTransition {
        let was_empty = self.leases.is_empty();
        self.leases.insert(label.to_string());
        if was_empty {
            LeaseTransition::Started
        } else {
            LeaseTransition::Retained
        }
    }

    pub fn release(&mut self, label: &str) -> LeaseTransition {
        let was_empty = self.leases.is_empty();
        self.leases.remove(label);
        if !was_empty && self.leases.is_empty() {
            LeaseTransition::Stopped
        } else if self.leases.is_empty() {
            LeaseTransition::Idle
        } else {
            LeaseTransition::Retained
        }
    }

    pub fn len(&self) -> usize {
        self.leases.len()
    }

    pub fn is_empty(&self) -> bool {
        self.leases.is_empty()
    }

    pub fn contains(&self, label: &str) -> bool {
        self.leases.contains(label)
    }
}

/// Returns true only when at least one notch window is mounted and every mounted
/// notch window currently reports fullscreen in `notch_fullscreen()`.
pub fn compute_all_notches_fullscreen(
    mounted_notch_labels: &[String],
    fullscreen_map: &std::collections::HashMap<String, bool>,
) -> bool {
    !mounted_notch_labels.is_empty()
        && mounted_notch_labels
            .iter()
            .all(|label| fullscreen_map.get(label).copied().unwrap_or(false))
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::collections::HashMap;

    #[test]
    fn window_lease_set_transitions_correctly() {
        let mut set = WindowLeaseSet::new();
        assert_eq!(set.release("main"), LeaseTransition::Idle);
        assert_eq!(set.acquire("main"), LeaseTransition::Started);
        assert_eq!(set.len(), 1);
        // Idempotent re-acquire by the same window stays at 1 and retains worker.
        assert_eq!(set.acquire("main"), LeaseTransition::Retained);
        assert_eq!(set.len(), 1);
        // Secondary window acquires: 1 -> 2.
        assert_eq!(set.acquire("main-monitor2"), LeaseTransition::Retained);
        assert_eq!(set.len(), 2);
        // Secondary releases: 2 -> 1 (worker must stay running).
        assert_eq!(set.release("main-monitor2"), LeaseTransition::Retained);
        assert_eq!(set.len(), 1);
        assert!(set.contains("main"));
        // Primary releases: 1 -> 0 (worker stops).
        assert_eq!(set.release("main"), LeaseTransition::Stopped);
        assert!(set.is_empty());
        // Extra release stays Idle.
        assert_eq!(set.release("main"), LeaseTransition::Idle);
    }

    #[test]
    fn all_notches_fullscreen_requires_every_mounted_notch() {
        let mut map = HashMap::new();
        assert!(!compute_all_notches_fullscreen(&[], &map));

        let single = vec!["main".to_string()];
        map.insert("main".to_string(), false);
        assert!(!compute_all_notches_fullscreen(&single, &map));
        map.insert("main".to_string(), true);
        assert!(compute_all_notches_fullscreen(&single, &map));

        let dual = vec!["main".to_string(), "main-monitor2".to_string()];
        map.insert("main".to_string(), false);
        map.insert("main-monitor2".to_string(), true);
        assert!(!compute_all_notches_fullscreen(&dual, &map));

        map.insert("main".to_string(), true);
        map.insert("main-monitor2".to_string(), false);
        assert!(!compute_all_notches_fullscreen(&dual, &map));

        map.insert("main-monitor2".to_string(), true);
        assert!(compute_all_notches_fullscreen(&dual, &map));
    }
}

