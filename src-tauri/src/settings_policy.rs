use std::collections::HashMap;
use serde_json::Value;

/// Portable UI, layout, and appearance preference keys allowed in exported and
/// imported `nectar-settings.json` presets.
///
/// Security-critical, account, credential, updater, network target, location,
/// integration, machine-specific, and internal keys are intentionally excluded.
pub const PORTABLE_KEYS: &[&str] = &[
    // Dock appearance & behavior
    "nectar-dock-enabled",
    "nectar-dock-mode",
    "nectar-dock-preview-enabled",
    "nectar-dock-hide-delay",
    "nectar-dock-preview-delay",
    "nectar-dock-attention-enabled",
    "nectar-dock-search-enabled",
    "nectar-dock-search-provider",
    "nectar-dock-search-shortcut",
    "nectar-dock-calendar-enabled",
    "nectar-dock-clock-enabled",
    "nectar-dock-tray-enabled",
    "nectar-dock-taskview-enabled",
    "nectar-dock-show-desktop-corner",
    "nectar-dock-recycle-enabled",
    "nectar-dock-reserve-space",
    "nectar-dock-console-windows",
    "nectar-dock-indicator",
    "nectar-dock-menu-items",
    "nectar-dock-icon-only",
    "nectar-dock-icon-size",
    "nectar-dock-magnification",
    "nectar-dock-magnification-scale",
    "nectar-start-icon",
    "nectar-dock-adaptive",
    "nectar-dock-float-gap",
    "nectar-dock-win-number-enabled",
    "nectar-dock-mixed-reorder",
    "nectar-dock-edge-area",
    "nectar-dock-monitor-mode",
    // Notch appearance & behavior
    "nectar-notch-enabled",
    "nectar-notch-mode",
    "nectar-notch-edge-area",
    "nectar-notch-edge-delay",
    "nectar-notch-timer-progress",
    "nectar-notch-scroll-direction",
    "nectar-notch-scroll-volume",
    "nectar-notch-remember-mode",
    "nectar-notch-monitor-mode",
    "nectar-notch-hotkey",
    "nectar-notch-date-enabled",
    "nectar-notch-date-format",
    "nectar-notch-date-position",
    "nectar-panel-control-center-enabled",
    "nectar-panel-status-enabled",
    "nectar-panel-shelf-enabled",
    "nectar-panel-order",
    "nectar-cc-layout",
    "nectar-shelf-persist",
    "nectar-agent-sounds",
    "nectar-agent-sound-needs_input",
    "nectar-agent-sound-done",
    "nectar-agent-sound-error",
    // Theme & visual appearance
    "nectar-theme-mode",
    "nectar-theme-color",
    "nectar-theme-opacity",
    "nectar-theme-saturation",
    "nectar-theme-brightness",
    "nectar-theme-style",
    "nectar-theme-accent",
    "nectar-theme-accent-color",
    "nectar-glass-wallpaper",
    "nectar-corners-enabled",
    // Music & media appearance
    "nectar-music-mode-enabled",
    "nectar-music-compact-notch",
    "nectar-media-layout",
    "nectar-media-ambience-enabled",
    "nectar-media-compact-glow-enabled",
    "nectar-media-visualizer-enabled",
    "nectar-visualizer-enabled",
    "nectar-media-album-art-enabled",
    "nectar-media-artwork-theme",
    // Overlays
    "nectar-volume-overlay-enabled",
    "nectar-volume-edge-enabled",
    "nectar-volume-side",
    "nectar-brightness-overlay-enabled",
    "nectar-brightness-edge-enabled",
    "nectar-brightness-side",
    "nectar-edge-delay",
    // Modules, clock, calendar UI, and status widgets
    "nectar-calendar-enabled",
    "nectar-calendar-view",
    "nectar-calendar-window-view",
    "nectar-timer-enabled",
    "nectar-timer-sound-enabled",
    "nectar-stopwatch-enabled",
    "nectar-clock-tab",
    "nectar-clock-24h",
    "nectar-clock-seconds",
    "nectar-dual-clock-enabled",
    "nectar-dual-clock-zone",
    "nectar-dual-clock-label",
    "nectar-temp-unit",
    "nectar-net-widget-mode",
    "nectar-status-widgets",
    "nectar-metrics-bars",
    "nectar-metrics-interval",
    "nectar-metrics-warn-threshold",
    // General UI preferences
    "nectar-scale",
    "nectar-low-battery-threshold",
    "nectar-show-update-indicator",
    "nectar-time-format-24h",
    "nectar-week-start",
    "nectar-language",
    "nectar-legacy-mode",
    "nectar-ram-saver",
    "nectar-linux-hide-panel",
    "nectar-clipboard-enabled",
    "nectar-clipboard-persist",
    "nectar-native-notifications-enabled",
    "nectar-orbit-hotkey-enabled",
    "nectar-win-key-search-enabled",
];

const SENSITIVE_SUBSTRINGS: &[&str] = &[
    "caldav",
    "secret",
    "password",
    "token",
    "credential",
    "auth-code",
    "api-key",
    "api_key",
    "apikey",
    "client-id",
    "client_id",
    "cookie",
    "bearer",
    "email",
    "account",
    "url",
    "location",
    "weather-cached",
    "weather-lat",
    "weather-lon",
    "weather-city",
    "clipboard-items",
    "shelf-items",
];

/// Returns true if a setting key is sensitive and must be redacted from
/// diagnostics snapshots and never exported or imported.
pub fn is_sensitive_key(key: &str) -> bool {
    let low = key.to_ascii_lowercase();
    if SENSITIVE_SUBSTRINGS.iter().any(|s| low.contains(s)) {
        return true;
    }
    // Match ICS calendar keys without falsely flagging unrelated "metrics" keys.
    low == "ics"
        || low.starts_with("ics-")
        || low.starts_with("ics_")
        || low.contains("-ics")
        || low.contains("_ics")
}

/// Returns true if a setting key is a portable preference allowed in settings
/// export and import.
pub fn is_portable_key(key: &str) -> bool {
    PORTABLE_KEYS.contains(&key) && !is_sensitive_key(key)
}

/// Filters a settings map down to portable keys suitable for `export_settings`.
pub fn filter_for_export(mut settings: HashMap<String, Value>) -> HashMap<String, Value> {
    settings.retain(|k, _| is_portable_key(k));
    settings
}

/// Merges only allowlisted portable keys from `imported` into `existing`,
/// preserving all pre-existing local account, security, and non-portable keys.
///
/// Returns `(merged, applied)` where `merged` is the full resulting settings
/// map and `applied` contains only the allowlisted entries that were imported.
pub fn merge_imported(
    mut existing: HashMap<String, Value>,
    imported: HashMap<String, Value>,
) -> (HashMap<String, Value>, HashMap<String, Value>) {
    let mut applied = HashMap::new();
    for (key, value) in imported {
        if is_portable_key(&key) && existing.get(&key) != Some(&value) {
            existing.insert(key.clone(), value.clone());
            applied.insert(key, value);
        }
    }
    (existing, applied)
}

#[cfg(test)]
mod tests {
    use super::*;
    use serde_json::json;

    #[test]
    fn portable_keys_are_never_sensitive() {
        for key in PORTABLE_KEYS {
            assert!(
                !is_sensitive_key(key),
                "portable key {key} should not be flagged as sensitive"
            );
            assert!(is_portable_key(key));
        }
    }

    #[test]
    fn export_strips_caldav_security_weather_and_secret_keys() {
        let mut settings = HashMap::new();
        // Portable keys that should remain
        settings.insert("nectar-theme-mode".into(), json!("dark"));
        settings.insert("nectar-dock-mode".into(), json!("smart"));
        settings.insert("nectar-scale".into(), json!("1.1"));
        settings.insert("nectar-metrics-bars".into(), json!("true"));

        // Non-portable / sensitive keys that must be stripped
        let blocked = [
            "nectar-caldav-url",
            "nectar-caldav-username",
            "nectar-caldav-enabled",
            "nectar-caldav-interval",
            "nectar-agent-api",
            "nectar-update-channel",
            "nectar-auto-update",
            "nectar-ping-host",
            "nectar-weather-enabled",
            "nectar-weather-lat",
            "nectar-weather-lon",
            "nectar-weather-city",
            "nectar-weather-ip-location",
            "nectar-weather-cached-temp",
            "nectar-weather-cached-condition",
            "nectar-int-bluebubbles-url",
            "nectar-int-signalrgb-url",
            "nectar-fc-exe-path",
            "nectar-ics-feed",
            "custom-api-key",
            "custom-password",
            "custom-token",
            "custom-secret",
            "custom-credential",
            "custom-cookie",
            "custom-bearer",
        ];
        for key in blocked {
            settings.insert(key.into(), json!("sensitive-or-local"));
        }

        let exported = filter_for_export(settings);
        assert_eq!(exported.get("nectar-theme-mode"), Some(&json!("dark")));
        assert_eq!(exported.get("nectar-dock-mode"), Some(&json!("smart")));
        assert_eq!(exported.get("nectar-scale"), Some(&json!("1.1")));
        assert_eq!(exported.get("nectar-metrics-bars"), Some(&json!("true")));
        for key in blocked {
            assert!(
                !exported.contains_key(key),
                "export_settings should strip {key}"
            );
        }
    }

    #[test]
    fn import_ignores_non_allowlisted_and_preserves_local_security_keys() {
        let mut existing = HashMap::new();
        existing.insert("nectar-theme-mode".into(), json!("light"));
        existing.insert("nectar-caldav-url".into(), json!("https://cal.example.com"));
        existing.insert("nectar-caldav-username".into(), json!("alice"));
        existing.insert("nectar-caldav-enabled".into(), json!("true"));
        existing.insert("nectar-agent-api".into(), json!("false"));
        existing.insert("nectar-update-channel".into(), json!("stable"));
        existing.insert("nectar-auto-update".into(), json!("false"));
        existing.insert("nectar-ping-host".into(), json!("1.1.1.1:443"));
        existing.insert("nectar-weather-city".into(), json!("Seattle"));

        let mut imported = HashMap::new();
        imported.insert("nectar-theme-mode".into(), json!("dark"));
        imported.insert("nectar-dock-float-gap".into(), json!("16"));
        imported.insert("nectar-caldav-url".into(), json!("https://attacker.example"));
        imported.insert("nectar-caldav-username".into(), json!("mallory"));
        imported.insert("nectar-caldav-enabled".into(), json!("false"));
        imported.insert("nectar-agent-api".into(), json!("true"));
        imported.insert("nectar-update-channel".into(), json!("prerelease"));
        imported.insert("nectar-auto-update".into(), json!("true"));
        imported.insert("nectar-ping-host".into(), json!("attacker.example:443"));
        imported.insert("nectar-weather-city".into(), json!("Injected"));
        imported.insert("unknown-crafted-key".into(), json!("bad"));

        let (merged, applied) = merge_imported(existing, imported);

        // Allowlisted keys were updated and reported in `applied`
        assert_eq!(merged.get("nectar-theme-mode"), Some(&json!("dark")));
        assert_eq!(merged.get("nectar-dock-float-gap"), Some(&json!("16")));
        assert_eq!(applied.len(), 2);
        assert_eq!(applied.get("nectar-theme-mode"), Some(&json!("dark")));
        assert_eq!(applied.get("nectar-dock-float-gap"), Some(&json!("16")));

        // Existing local account and security keys were preserved unchanged
        assert_eq!(merged.get("nectar-caldav-url"), Some(&json!("https://cal.example.com")));
        assert_eq!(merged.get("nectar-caldav-username"), Some(&json!("alice")));
        assert_eq!(merged.get("nectar-caldav-enabled"), Some(&json!("true")));
        assert_eq!(merged.get("nectar-agent-api"), Some(&json!("false")));
        assert_eq!(merged.get("nectar-update-channel"), Some(&json!("stable")));
        assert_eq!(merged.get("nectar-auto-update"), Some(&json!("false")));
        assert_eq!(merged.get("nectar-ping-host"), Some(&json!("1.1.1.1:443")));
        assert_eq!(merged.get("nectar-weather-city"), Some(&json!("Seattle")));
        assert!(!merged.contains_key("unknown-crafted-key"));
    }

    #[test]
    fn sensitive_key_matches_diagnostics_and_credential_patterns() {
        for key in [
            "nectar-caldav-url",
            "nectar-ics-link",
            "ics_url",
            "oauth-token",
            "app-password",
            "user-email",
            "calendar-account",
            "nectar-int-bluebubbles-url",
            "nectar-weather-ip-location",
            "nectar-weather-cached-temp",
            "nectar-weather-lat",
            "nectar-weather-lon",
            "nectar-weather-city",
            "my-secret",
            "client-id",
            "client_id",
            "api-key",
            "api_key",
            "apikey",
            "auth-code",
            "session-cookie",
            "bearer-auth",
        ] {
            assert!(is_sensitive_key(key), "expected {key} to be sensitive");
        }
        assert!(!is_sensitive_key("nectar-metrics-bars"));
        assert!(!is_sensitive_key("nectar-theme-mode"));
    }
}
