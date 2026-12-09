use std::collections::HashMap;
use crate::types::{IntRect, WindowKind};

/// Platform-neutral rectangle in virtual desktop physical pixels.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub struct RectBounds {
    pub left: i32,
    pub top: i32,
    pub right: i32,
    pub bottom: i32,
}

/// Returns true when a window rectangle reaches into the dock's overlap zone.
/// `dock` is in logical pixels relative to the target monitor; `scale` is the dock window's DPI scale.
pub fn rect_hits_dock(
    rect: RectBounds,
    monitor_left: i32,
    monitor_bottom: i32,
    dock: IntRect,
    scale: f64,
) -> bool {
    let d_left = monitor_left + (dock.x as f64 * scale) as i32;
    let d_right = d_left + (dock.width as f64 * scale) as i32;
    let res_h = ((dock.height as f64).max(56.0) * scale) as i32;
    let trigger_y = monitor_bottom - res_h;
    rect.left < d_right - 4 && rect.right > d_left + 4 && rect.bottom > trigger_y + 4
}

/// Returns true when a window rectangle reaches into the notch's overlap zone at the top of the monitor.
/// `notch` is in logical pixels relative to the target monitor; `scale` is the notch window's DPI scale.
pub fn rect_hits_notch(
    rect: RectBounds,
    monitor_left: i32,
    monitor_top: i32,
    notch: IntRect,
    scale: f64,
) -> bool {
    let n_left = monitor_left + (notch.x as f64 * scale) as i32;
    let n_right = n_left + (notch.width as f64 * scale) as i32;
    let trigger_y = monitor_top + (36.0 * scale) as i32;
    rect.left < n_right - 4 && rect.right > n_left + 4 && rect.top < trigger_y - 4
}

/// Fullscreen state of the monitor at `origin`.
pub fn monitor_fullscreen(
    origin: (i32, i32),
    focused_monitor: Option<(i32, i32)>,
    focused_is_fullscreen: bool,
    covered: &[(i32, i32)],
) -> bool {
    if focused_monitor == Some(origin) {
        focused_is_fullscreen
    } else {
        covered.contains(&origin)
    }
}

/// Whether bottom-edge reveal or hover-keepalive is permitted for a dock on its monitor.
pub fn dock_edge_hover_allowed(
    fullscreen_on_dock: bool,
    at_bottom_edge: bool,
    dock_hovered: bool,
) -> bool {
    !fullscreen_on_dock && (at_bottom_edge || dock_hovered)
}

/// Computes `(is_hovered, next_expiry_ms)` for a dock hit-test tick.
pub fn dock_hover_expiry(
    fullscreen_on_dock: bool,
    at_bottom_edge: bool,
    dock_hovered: bool,
    now_ms: i64,
    current_expiry_ms: i64,
) -> (bool, i64) {
    if fullscreen_on_dock {
        (false, 0)
    } else if dock_edge_hover_allowed(fullscreen_on_dock, at_bottom_edge, dock_hovered) {
        (true, now_ms + 500)
    } else {
        (false, current_expiry_ms)
    }
}

/// Whether approaching along the bottom edge should keep the dock interactive.
pub fn dock_bottom_edge_interactive(fullscreen_on_dock: bool, at_bottom_edge: bool) -> bool {
    at_bottom_edge && !fullscreen_on_dock
}

/// Whether a dock window should ignore cursor events (click-through).
pub fn dock_should_ignore_cursor(
    fullscreen_on_dock: bool,
    is_click_interactive: bool,
    menu_is_open: bool,
    dock_is_dragging: bool,
) -> bool {
    fullscreen_on_dock || (!is_click_interactive && !menu_is_open && !dock_is_dragging)
}

/// Smart and Peek notches stay hidden while a fullscreen window covers their monitor.
pub fn notch_suppressed_for_mode(fullscreen_on_notch: bool, mode: &str) -> bool {
    fullscreen_on_notch && mode != "fixed"
}

/// Computes `(is_hovered, next_expiry_ms)` for a notch hit-test tick.
pub fn notch_hover_expiry(
    notch_suppressed: bool,
    at_top_edge: bool,
    in_notch_hover: bool,
    now_ms: i64,
    current_expiry_ms: i64,
) -> (bool, i64) {
    if notch_suppressed {
        (false, 0)
    } else if at_top_edge || in_notch_hover {
        (true, now_ms + 500)
    } else {
        (false, current_expiry_ms)
    }
}

/// Whether approaching along the top edge should keep the notch interactive.
pub fn notch_top_edge_interactive(
    notch_suppressed: bool,
    in_top_band: bool,
    notch_hidden: bool,
    hover_active: bool,
) -> bool {
    !notch_suppressed && in_top_band && (!notch_hidden || hover_active)
}

/// Whether a notch window should ignore cursor events (click-through).
pub fn notch_should_ignore_cursor(
    notch_suppressed: bool,
    is_click_interactive: bool,
    menu_is_open: bool,
) -> bool {
    notch_suppressed || (!is_click_interactive && !menu_is_open)
}

/// Normalizes legacy mode strings (`"auto-hide"` -> `"smart"`).
pub fn normalize_panel_mode(mode: &str) -> String {
    if mode == "auto-hide" {
        "smart".to_string()
    } else {
        mode.to_string()
    }
}

/// Resolves the effective mode (`fixed`/`smart`/`peek`) for a dock or notch on a monitor.
/// Per-monitor overrides in `overrides_json` take precedence over `global_mode`,
/// and `"auto-hide"` is normalized to `"smart"`.
pub fn resolve_panel_mode(
    kind: WindowKind,
    global_mode: Option<&str>,
    overrides_json: Option<&str>,
    monitor_id: Option<&str>,
) -> String {
    let fallback = if matches!(kind, WindowKind::Dock) {
        "smart"
    } else {
        "fixed"
    };
    let default_mode = normalize_panel_mode(global_mode.unwrap_or(fallback));

    let Some(monitor_id) = monitor_id else {
        return default_mode;
    };
    let Some(map_json) = overrides_json else {
        return default_mode;
    };
    let Ok(map) = serde_json::from_str::<HashMap<String, String>>(map_json) else {
        return default_mode;
    };
    map.get(monitor_id)
        .map(|m| normalize_panel_mode(m))
        .unwrap_or(default_mode)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn primary_dock_and_notch_overlap_with_positive_monitor_origin() {
        // Secondary monitor to the right: origin (1920, 0), size 1920x1080, 100% scale.
        let monitor_left = 1920;
        let monitor_top = 0;
        let monitor_bottom = 1080;

        let dock = IntRect { x: 560, y: 0, width: 800, height: 64 };
        // Dock horizontal span in virtual coords: [1920 + 560, 1920 + 1360] = [2480, 3280], trigger_y = 1016.
        let hits_dock = RectBounds { left: 2600, top: 400, right: 3100, bottom: 1050 };
        let above_dock = RectBounds { left: 2600, top: 200, right: 3100, bottom: 1016 };
        let on_primary_monitor = RectBounds { left: 600, top: 400, right: 1200, bottom: 1050 };
        assert!(rect_hits_dock(hits_dock, monitor_left, monitor_bottom, dock, 1.0));
        assert!(!rect_hits_dock(above_dock, monitor_left, monitor_bottom, dock, 1.0));
        assert!(!rect_hits_dock(on_primary_monitor, monitor_left, monitor_bottom, dock, 1.0));

        let notch = IntRect { x: 760, y: 0, width: 400, height: 40 };
        // Notch horizontal span: [2680, 3080], trigger_y = 36.
        let hits_notch = RectBounds { left: 2700, top: 10, right: 3000, bottom: 500 };
        let below_notch = RectBounds { left: 2700, top: 40, right: 3000, bottom: 500 };
        let on_primary_top = RectBounds { left: 800, top: 10, right: 1100, bottom: 500 };
        assert!(rect_hits_notch(hits_notch, monitor_left, monitor_top, notch, 1.0));
        assert!(!rect_hits_notch(below_notch, monitor_left, monitor_top, notch, 1.0));
        assert!(!rect_hits_notch(on_primary_top, monitor_left, monitor_top, notch, 1.0));
    }

    #[test]
    fn primary_dock_and_notch_overlap_with_negative_monitor_origin() {
        // Secondary monitor to the left: origin (-2560, 0), size 2560x1440, 100% scale.
        let monitor_left = -2560;
        let monitor_top = 0;
        let monitor_bottom = 1440;

        let dock = IntRect { x: 880, y: 0, width: 800, height: 60 };
        // Dock span: [-1680, -880], trigger_y = 1380.
        let hits_dock = RectBounds { left: -1500, top: 600, right: -1000, bottom: 1410 };
        let beside_dock = RectBounds { left: -2400, top: 600, right: -1800, bottom: 1410 };
        assert!(rect_hits_dock(hits_dock, monitor_left, monitor_bottom, dock, 1.0));
        assert!(!rect_hits_dock(beside_dock, monitor_left, monitor_bottom, dock, 1.0));

        let notch = IntRect { x: 1080, y: 0, width: 400, height: 36 };
        // Notch span: [-1480, -1080], trigger_y = 36.
        let hits_notch = RectBounds { left: -1400, top: 0, right: -1150, bottom: 600 };
        let outside_notch = RectBounds { left: -1000, top: 0, right: -600, bottom: 600 };
        assert!(rect_hits_notch(hits_notch, monitor_left, monitor_top, notch, 1.0));
        assert!(!rect_hits_notch(outside_notch, monitor_left, monitor_top, notch, 1.0));
    }

    #[test]
    fn dock_overlap_applies_minimum_height_floor_and_tall_dock_height() {
        let short_dock = IntRect { x: 500, y: 0, width: 600, height: 40 };
        // Floor is 56px -> trigger_y = 1080 - 56 = 1024; rect.bottom must be > 1028.
        let inside_floor = RectBounds { left: 600, top: 500, right: 1000, bottom: 1030 };
        let above_floor = RectBounds { left: 600, top: 500, right: 1000, bottom: 1025 };
        assert!(rect_hits_dock(inside_floor, 0, 1080, short_dock, 1.0));
        assert!(!rect_hits_dock(above_floor, 0, 1080, short_dock, 1.0));

        let tall_dock = IntRect { x: 500, y: 0, width: 600, height: 84 };
        // Taller than 56px -> trigger_y = 1080 - 84 = 996; rect.bottom must be > 1000.
        let hits_tall = RectBounds { left: 600, top: 500, right: 1000, bottom: 1005 };
        assert!(rect_hits_dock(hits_tall, 0, 1080, tall_dock, 1.0));
        assert!(!rect_hits_dock(hits_tall, 0, 1080, short_dock, 1.0));
    }

    #[test]
    fn mixed_dpi_overlap_uses_panel_window_scale_not_primary_scale() {
        let monitor_left = 1920;
        let monitor_top = 0;
        let monitor_bottom = 2160;
        let dock = IntRect { x: 500, y: 0, width: 400, height: 60 };
        let notch = IntRect { x: 500, y: 0, width: 300, height: 36 };

        for scale in [1.0, 1.25, 1.5, 2.0] {
            let d_left = monitor_left + (dock.x as f64 * scale) as i32;
            let d_right = d_left + (dock.width as f64 * scale) as i32;
            let d_trigger = monitor_bottom - (60.0 * scale) as i32;

            // Window positioned just inside the scaled dock zone.
            let win_in_dock = RectBounds {
                left: d_left + 10,
                top: 500,
                right: d_right - 10,
                bottom: d_trigger + 10,
            };
            assert!(
                rect_hits_dock(win_in_dock, monitor_left, monitor_bottom, dock, scale),
                "expected dock overlap at scale {scale}"
            );

            // For non-100% displays, verify that mistakenly using 1.0 primary scale disagrees at the scaled boundary.
            if scale > 1.0 {
                let win_at_scaled_edge = RectBounds {
                    left: d_right - 20,
                    top: 500,
                    right: d_right + 100,
                    bottom: d_trigger + 10,
                };
                assert!(rect_hits_dock(win_at_scaled_edge, monitor_left, monitor_bottom, dock, scale));
                assert!(!rect_hits_dock(win_at_scaled_edge, monitor_left, monitor_bottom, dock, 1.0));
            }

            let n_left = monitor_left + (notch.x as f64 * scale) as i32;
            let n_right = n_left + (notch.width as f64 * scale) as i32;
            let n_trigger = monitor_top + (36.0 * scale) as i32;

            let win_in_notch = RectBounds {
                left: n_left + 10,
                top: n_trigger - 10,
                right: n_right - 10,
                bottom: 500,
            };
            assert!(
                rect_hits_notch(win_in_notch, monitor_left, monitor_top, notch, scale),
                "expected notch overlap at scale {scale}"
            );

            if scale > 1.0 {
                let win_at_scaled_notch_edge = RectBounds {
                    left: n_right - 20,
                    top: n_trigger - 10,
                    right: n_right + 100,
                    bottom: 500,
                };
                assert!(rect_hits_notch(win_at_scaled_notch_edge, monitor_left, monitor_top, notch, scale));
                assert!(!rect_hits_notch(win_at_scaled_notch_edge, monitor_left, monitor_top, notch, 1.0));
            }
        }
    }

    #[test]
    fn per_monitor_fullscreen_gating_for_dock_and_notch() {
        let primary = (0, 0);
        let gaming = (1920, 0);
        let covered = [gaming];

        // Focus is on primary browser; gaming monitor has fullscreen game.
        let primary_fs = monitor_fullscreen(primary, Some(primary), false, &covered);
        let gaming_fs = monitor_fullscreen(gaming, Some(primary), false, &covered);
        assert!(!primary_fs);
        assert!(gaming_fs);

        // Gaming monitor dock: suppresses edge hover, resets expiry to 0, blocks bottom-edge interactivity, forces click-through.
        let (gaming_hover, gaming_expiry) = dock_hover_expiry(gaming_fs, true, true, 10_000, 10_400);
        assert!(!gaming_hover);
        assert_eq!(gaming_expiry, 0);
        assert!(!dock_bottom_edge_interactive(gaming_fs, true));
        assert!(dock_should_ignore_cursor(gaming_fs, true, true, true));

        // Primary monitor dock: unaffected, allows edge hover, extends expiry, stays interactive.
        let (primary_hover, primary_expiry) = dock_hover_expiry(primary_fs, true, false, 10_000, 0);
        assert!(primary_hover);
        assert_eq!(primary_expiry, 10_500);
        assert!(dock_bottom_edge_interactive(primary_fs, true));
        assert!(!dock_should_ignore_cursor(primary_fs, true, false, false));

        // Gaming monitor smart notch: suppressed, resets expiry, blocks top-edge interactivity, forces click-through.
        let gaming_notch_suppressed = notch_suppressed_for_mode(gaming_fs, "smart");
        assert!(gaming_notch_suppressed);
        let (n_hover, n_expiry) = notch_hover_expiry(gaming_notch_suppressed, true, true, 10_000, 10_400);
        assert!(!n_hover);
        assert_eq!(n_expiry, 0);
        assert!(!notch_top_edge_interactive(gaming_notch_suppressed, true, false, true));
        assert!(notch_should_ignore_cursor(gaming_notch_suppressed, true, true));

        // Fixed notch mode is never suppressed even when fullscreen.
        assert!(!notch_suppressed_for_mode(gaming_fs, "fixed"));

        // Primary monitor smart notch: unaffected when gaming monitor is fullscreen.
        let primary_notch_suppressed = notch_suppressed_for_mode(primary_fs, "smart");
        assert!(!primary_notch_suppressed);
        let (pn_hover, pn_expiry) = notch_hover_expiry(primary_notch_suppressed, true, false, 10_000, 0);
        assert!(pn_hover);
        assert_eq!(pn_expiry, 10_500);
        assert!(notch_top_edge_interactive(primary_notch_suppressed, true, false, true));
        assert!(!notch_should_ignore_cursor(primary_notch_suppressed, true, false));
    }

    #[test]
    fn per_monitor_mode_resolution_overrides_global_and_normalizes_autohide() {
        let overrides = r#"{"\\\\.\\DISPLAY2":"peek","\\\\.\\DISPLAY3":"auto-hide"}"#;

        // Per-monitor override takes precedence over global mode.
        assert_eq!(
            resolve_panel_mode(WindowKind::Dock, Some("fixed"), Some(overrides), Some(r"\\.\DISPLAY2")),
            "peek"
        );
        // Legacy "auto-hide" override normalizes to "smart".
        assert_eq!(
            resolve_panel_mode(WindowKind::Notch, Some("fixed"), Some(overrides), Some(r"\\.\DISPLAY3")),
            "smart"
        );
        // Monitor without override falls back to normalized global mode.
        assert_eq!(
            resolve_panel_mode(WindowKind::Dock, Some("auto-hide"), Some(overrides), Some(r"\\.\DISPLAY1")),
            "smart"
        );
        // Invalid JSON or missing monitor falls back to global/default mode.
        assert_eq!(
            resolve_panel_mode(WindowKind::Notch, None, Some("not-json"), Some(r"\\.\DISPLAY2")),
            "fixed"
        );
        assert_eq!(
            resolve_panel_mode(WindowKind::Dock, None, Some(overrides), None),
            "smart"
        );
    }
}
