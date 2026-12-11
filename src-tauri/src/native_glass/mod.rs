#[cfg(windows)]
mod capture;
#[cfg(windows)]
mod renderer;
#[cfg(windows)]
mod shaders;

use serde::{Deserialize, Serialize};
use std::collections::HashMap;
use std::sync::{Mutex, OnceLock};

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct NativeGlassConfig {
    pub enabled: bool,
    pub exclude_from_capture: bool,
    pub refraction_strength: f32,
    pub chromatic_dispersion: f32,
    pub blur_radius: f32,
    pub tint_opacity: f32,
    pub edge_highlight: f32,
    pub eco_mode: bool,
    pub light_mode: bool,
}

impl Default for NativeGlassConfig {
    fn default() -> Self {
        Self {
            enabled: true,
            exclude_from_capture: true,
            refraction_strength: 0.68,
            chromatic_dispersion: 0.35,
            blur_radius: 28.0,
            tint_opacity: 0.22,
            edge_highlight: 0.72,
            eco_mode: false,
            light_mode: false,
        }
    }
}

impl NativeGlassConfig {
    pub fn sanitized(mut self) -> Self {
        self.refraction_strength = self.refraction_strength.clamp(0.0, 1.0);
        self.chromatic_dispersion = self.chromatic_dispersion.clamp(0.0, 1.0);
        self.blur_radius = self.blur_radius.clamp(4.0, 64.0);
        self.tint_opacity = self.tint_opacity.clamp(0.05, 0.65);
        self.edge_highlight = self.edge_highlight.clamp(0.0, 1.0);
        self
    }
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct NativeGlassSurfaceRect {
    pub id: String,
    pub window_label: String,
    /// CSS pixels relative to the Tauri window's client area (or physical screen pixels if `is_screen_coords` is true).
    pub x: f32,
    pub y: f32,
    pub width: f32,
    pub height: f32,
    pub corner_radius: f32,
    pub visible: bool,
    pub is_pill: bool,
    #[serde(default)]
    pub is_screen_coords: bool,
}

#[derive(Debug, Clone, Serialize, Deserialize, Default)]
#[serde(rename_all = "camelCase")]
pub struct NativeGlassMetrics {
    pub backend: String,
    pub active: bool,
    pub gpu_adapter: String,
    pub capture_active: bool,
    pub render_fps: f32,
    pub surface_count: usize,
    pub monitor_count: usize,
    pub exclude_from_capture: bool,
    pub eco_paused: bool,
    pub fullscreen_paused: bool,
    pub idle_throttled: bool,
    pub diagnostic_visible: bool,
    pub frame_time_ms: f32,
    pub last_error: Option<String>,
}

#[cfg(windows)]
#[derive(Clone)]
struct SurfaceEntry {
    spec: NativeGlassSurfaceRect,
    owner_hwnd: Option<isize>,
    phys_x: i32,
    phys_y: i32,
    phys_w: i32,
    phys_h: i32,
    dpi_scale: f32,
    hmonitor: isize,
}

struct EngineState {
    config: NativeGlassConfig,
    metrics: NativeGlassMetrics,
    #[cfg(windows)]
    surfaces: HashMap<String, SurfaceEntry>,
    #[cfg(not(windows))]
    surfaces: HashMap<String, NativeGlassSurfaceRect>,
    diagnostic_visible: bool,
}

static ENGINE_STATE: OnceLock<Mutex<EngineState>> = OnceLock::new();
#[cfg(windows)]
static WORKER_STARTED: OnceLock<()> = OnceLock::new();

fn state_lock() -> &'static Mutex<EngineState> {
    ENGINE_STATE.get_or_init(|| {
        Mutex::new(EngineState {
            config: NativeGlassConfig::default(),
            metrics: NativeGlassMetrics {
                backend: if cfg!(windows) {
                    "Direct3D 11 + DirectComposition + WGC".to_string()
                } else {
                    "CSS Fallback (Non-Windows)".to_string()
                },
                exclude_from_capture: true,
                ..Default::default()
            },
            surfaces: HashMap::new(),
            diagnostic_visible: false,
        })
    })
}

pub fn css_rect_to_physical(
    win_left: i32,
    win_top: i32,
    dpi_scale: f32,
    x: f32,
    y: f32,
    w: f32,
    h: f32,
) -> (i32, i32, i32, i32) {
    let scale = dpi_scale.clamp(0.5, 4.0);
    let px = win_left + (x * scale).round() as i32;
    let py = win_top + (y * scale).round() as i32;
    let pw = (w * scale).round().max(2.0) as i32;
    let ph = (h * scale).round().max(2.0) as i32;
    (px, py, pw, ph)
}

#[cfg(windows)]
fn resolve_surface_entry(app: &tauri::AppHandle, spec: NativeGlassSurfaceRect) -> SurfaceEntry {
    use tauri::Manager;
    use windows::Win32::Foundation::{POINT, RECT};
    use windows::Win32::Graphics::Gdi::{MonitorFromPoint, MonitorFromRect, MONITOR_DEFAULTTONEAREST};
    use windows::Win32::UI::HiDpi::GetDpiForWindow;
    use windows::Win32::UI::WindowsAndMessaging::GetWindowRect;

    let mut owner_hwnd: Option<isize> = None;
    let mut win_left = 0i32;
    let mut win_top = 0i32;
    let mut dpi_scale = 1.0f32;

    if !spec.is_screen_coords {
        if let Some(win) = app.get_webview_window(&spec.window_label) {
            if let Ok(hwnd) = win.hwnd() {
                let raw = hwnd.0 as isize;
                owner_hwnd = Some(raw);
                let mut rect = RECT::default();
                if unsafe { GetWindowRect(windows::Win32::Foundation::HWND(hwnd.0), &mut rect) }.is_ok() {
                    win_left = rect.left;
                    win_top = rect.top;
                }
                let dpi = unsafe { GetDpiForWindow(windows::Win32::Foundation::HWND(hwnd.0)) };
                if dpi > 0 {
                    dpi_scale = dpi as f32 / 96.0;
                } else if let Ok(sf) = win.scale_factor() {
                    dpi_scale = sf as f32;
                }
            }
        }
    }

    let (phys_x, phys_y, phys_w, phys_h) = if spec.is_screen_coords {
        (
            spec.x.round() as i32,
            spec.y.round() as i32,
            spec.width.round().max(2.0) as i32,
            spec.height.round().max(2.0) as i32,
        )
    } else {
        css_rect_to_physical(
            win_left,
            win_top,
            dpi_scale,
            spec.x,
            spec.y,
            spec.width,
            spec.height,
        )
    };

    let surf_rect = RECT {
        left: phys_x,
        top: phys_y,
        right: phys_x + phys_w,
        bottom: phys_y + phys_h,
    };
    let hmon = unsafe { MonitorFromRect(&surf_rect, MONITOR_DEFAULTTONEAREST) };
    let hmon = if hmon.is_invalid() {
        unsafe { MonitorFromPoint(POINT { x: phys_x, y: phys_y }, MONITOR_DEFAULTTONEAREST) }
    } else {
        hmon
    };

    SurfaceEntry {
        spec,
        owner_hwnd,
        phys_x,
        phys_y,
        phys_w,
        phys_h,
        dpi_scale,
        hmonitor: hmon.0 as isize,
    }
}

#[cfg(windows)]
pub fn ensure_worker_started() {
    WORKER_STARTED.get_or_init(|| {
        std::thread::Builder::new()
            .name("nectar-native-glass".into())
            .spawn(run_worker_loop)
            .ok();
    });
}

#[cfg(windows)]
fn run_worker_loop() {
    use std::sync::atomic::Ordering;
    use std::time::{Duration, Instant};
    use windows::Win32::Foundation::RECT;
    use windows::Win32::UI::WindowsAndMessaging::{
        DispatchMessageW, PeekMessageW, TranslateMessage, MSG, PM_REMOVE,
    };

    let _com = crate::capture::init_worker_com();
    let mut renderer: Option<renderer::NativeGlassRenderer> = None;
    let mut last_fps_tick = Instant::now();
    let mut frames_in_window: u32 = 0;

    loop {
        if crate::state::SHUTTING_DOWN.load(Ordering::Relaxed) {
            break;
        }

        // Pump thread window messages for DirectComposition host HWNDs
        unsafe {
            let mut msg = MSG::default();
            while PeekMessageW(&mut msg, None, 0, 0, PM_REMOVE).as_bool() {
                let _ = TranslateMessage(&msg);
                DispatchMessageW(&msg);
            }
        }

        let (config, entries, diag_visible) = {
            let guard = state_lock().lock().unwrap();
            let list: Vec<SurfaceEntry> = guard.surfaces.values().cloned().collect();
            (guard.config.clone(), list, guard.diagnostic_visible)
        };

        let eco_paused = config.eco_mode;
        let fullscreen_paused = crate::state::CURRENT_FOREGROUND_FULLSCREEN.load(Ordering::Relaxed);
        let any_visible = entries.iter().any(|e| e.spec.visible);

        if !config.enabled || eco_paused || fullscreen_paused || !any_visible {
            if let Some(r) = renderer.as_mut() {
                r.stop_capture();
            }
            if let Ok(mut guard) = state_lock().lock() {
                guard.metrics.active = false;
                guard.metrics.capture_active = false;
                guard.metrics.eco_paused = eco_paused;
                guard.metrics.fullscreen_paused = fullscreen_paused;
                guard.metrics.idle_throttled = true;
                guard.metrics.surface_count = entries.iter().filter(|e| e.spec.visible).count();
                guard.metrics.monitor_count = 0;
                guard.metrics.render_fps = 0.0;
                guard.metrics.diagnostic_visible = diag_visible;
                guard.metrics.exclude_from_capture = config.exclude_from_capture;
            }
            std::thread::sleep(Duration::from_millis(120));
            continue;
        }

        if renderer.as_ref().is_some_and(|r| r.is_device_lost()) {
            renderer = None;
        }

        if renderer.is_none() {
            match renderer::NativeGlassRenderer::create() {
                Ok(r) => {
                    if let Ok(mut guard) = state_lock().lock() {
                        guard.metrics.gpu_adapter = r.adapter_name.clone();
                        guard.metrics.last_error = None;
                    }
                    renderer = Some(r);
                }
                Err(err) => {
                    if let Ok(mut guard) = state_lock().lock() {
                        guard.metrics.active = false;
                        guard.metrics.last_error = Some(err);
                    }
                    std::thread::sleep(Duration::from_millis(500));
                    continue;
                }
            }
        }

        let t0 = Instant::now();
        let render_result = if let Some(r) = renderer.as_mut() {
            let mut specs: Vec<NativeGlassSurfaceRect> = Vec::with_capacity(entries.len());
            let mut metas: Vec<(Option<isize>, isize, RECT)> = Vec::with_capacity(entries.len());
            for e in &entries {
                let mut s = e.spec.clone();
                s.x = e.phys_x as f32;
                s.y = e.phys_y as f32;
                s.width = e.phys_w as f32;
                s.height = e.phys_h as f32;
                if !s.is_screen_coords {
                    s.corner_radius = e.spec.corner_radius * e.dpi_scale;
                }
                specs.push(s);
                metas.push((
                    e.owner_hwnd,
                    e.hmonitor,
                    renderer::monitor_rect_for_hmonitor(e.hmonitor),
                ));
            }
            let borrowed: Vec<(&NativeGlassSurfaceRect, Option<isize>, isize, RECT)> = specs
                .iter()
                .zip(metas.iter())
                .map(|(s, (oh, hm, mr))| (s, *oh, *hm, *mr))
                .collect();
            let res = r.render_surfaces(&config, &borrowed);
            let mon_count = r.active_monitor_count();
            (res, mon_count)
        } else {
            (Ok(false), 0)
        };

        let frame_ms = t0.elapsed().as_secs_f32() * 1000.0;
        let now = Instant::now();
        let mut rendered_ok = false;

        match render_result.0 {
            Ok(rendered) => {
                rendered_ok = rendered;
                if rendered {
                    frames_in_window += 1;
                }
                let elapsed = now.duration_since(last_fps_tick).as_secs_f32();
                let fps = if elapsed >= 0.5 {
                    let v = frames_in_window as f32 / elapsed;
                    frames_in_window = 0;
                    last_fps_tick = now;
                    Some(v)
                } else {
                    None
                };

                if let Ok(mut guard) = state_lock().lock() {
                    guard.metrics.active = true;
                    guard.metrics.capture_active = render_result.1 > 0;
                    guard.metrics.monitor_count = render_result.1;
                    guard.metrics.surface_count = entries.iter().filter(|e| e.spec.visible).count();
                    guard.metrics.eco_paused = false;
                    guard.metrics.fullscreen_paused = false;
                    guard.metrics.idle_throttled = !rendered;
                    guard.metrics.frame_time_ms = frame_ms;
                    guard.metrics.diagnostic_visible = diag_visible;
                    guard.metrics.exclude_from_capture = config.exclude_from_capture;
                    guard.metrics.last_error = None;
                    if let Some(v) = fps {
                        guard.metrics.render_fps = v;
                    }
                }
            }
            Err(err) => {
                if let Ok(mut guard) = state_lock().lock() {
                    guard.metrics.last_error = Some(err);
                    guard.metrics.active = false;
                }
            }
        }

        let sleep_ms = if rendered_ok { 16 } else { 45 };
        std::thread::sleep(Duration::from_millis(sleep_ms));
    }

    if let Some(mut r) = renderer {
        r.stop_capture();
    }
}

#[tauri::command]
pub fn native_glass_get_status() -> NativeGlassMetrics {
    #[cfg(windows)]
    ensure_worker_started();
    state_lock().lock().unwrap().metrics.clone()
}

#[tauri::command]
pub fn native_glass_set_config(config: NativeGlassConfig) -> Result<NativeGlassMetrics, String> {
    #[cfg(windows)]
    ensure_worker_started();
    let sanitized = config.sanitized();
    let mut guard = state_lock().lock().map_err(|e| e.to_string())?;
    guard.config = sanitized.clone();
    guard.metrics.exclude_from_capture = sanitized.exclude_from_capture;
    guard.metrics.eco_paused = sanitized.eco_mode;
    Ok(guard.metrics.clone())
}

#[tauri::command]
pub fn native_glass_update_surface(
    app: tauri::AppHandle,
    surface: NativeGlassSurfaceRect,
) -> Result<(), String> {
    #[cfg(windows)]
    {
        ensure_worker_started();
        let entry = resolve_surface_entry(&app, surface);
        let id = entry.spec.id.clone();
        let mut guard = state_lock().lock().map_err(|e| e.to_string())?;
        guard.surfaces.insert(id, entry);
        Ok(())
    }
    #[cfg(not(windows))]
    {
        let _ = app;
        let mut guard = state_lock().lock().map_err(|e| e.to_string())?;
        guard.surfaces.insert(surface.id.clone(), surface);
        Ok(())
    }
}

#[tauri::command]
pub fn native_glass_remove_surface(id: String) -> Result<(), String> {
    let mut guard = state_lock().lock().map_err(|e| e.to_string())?;
    guard.surfaces.remove(&id);
    Ok(())
}

#[tauri::command]
pub fn native_glass_toggle_diagnostic(app: tauri::AppHandle, show: bool) -> Result<NativeGlassMetrics, String> {
    const DIAG_ID: &str = "__nectar_diagnostic_sample__";
    #[cfg(windows)]
    {
        ensure_worker_started();
        if show {
            let spec = NativeGlassSurfaceRect {
                id: DIAG_ID.to_string(),
                window_label: "settings".to_string(),
                x: 80.0,
                y: 80.0,
                width: 420.0,
                height: 84.0,
                corner_radius: 42.0,
                visible: true,
                is_pill: true,
                is_screen_coords: true,
            };
            let entry = resolve_surface_entry(&app, spec);
            let mut guard = state_lock().lock().map_err(|e| e.to_string())?;
            guard.diagnostic_visible = true;
            guard.surfaces.insert(DIAG_ID.to_string(), entry);
            guard.metrics.diagnostic_visible = true;
            return Ok(guard.metrics.clone());
        } else {
            let mut guard = state_lock().lock().map_err(|e| e.to_string())?;
            guard.diagnostic_visible = false;
            guard.surfaces.remove(DIAG_ID);
            guard.metrics.diagnostic_visible = false;
            return Ok(guard.metrics.clone());
        }
    }
    #[cfg(not(windows))]
    {
        let _ = app;
        let mut guard = state_lock().lock().map_err(|e| e.to_string())?;
        guard.diagnostic_visible = show;
        guard.metrics.diagnostic_visible = show;
        Ok(guard.metrics.clone())
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn config_clamping_bounds_parameters() {
        let cfg = NativeGlassConfig {
            enabled: true,
            exclude_from_capture: true,
            refraction_strength: 5.0,
            chromatic_dispersion: -1.0,
            blur_radius: 200.0,
            tint_opacity: 0.0,
            edge_highlight: 2.5,
            eco_mode: false,
            light_mode: false,
        }
        .sanitized();

        assert_eq!(cfg.refraction_strength, 1.0);
        assert_eq!(cfg.chromatic_dispersion, 0.0);
        assert_eq!(cfg.blur_radius, 64.0);
        assert_eq!(cfg.tint_opacity, 0.05);
        assert_eq!(cfg.edge_highlight, 1.0);
    }

    #[test]
    fn dpi_scaling_maps_css_bounds_to_physical_pixels() {
        // 150% DPI scaling (144 DPI) on a secondary monitor at x=1920
        let (x, y, w, h) = css_rect_to_physical(1920, 0, 1.5, 100.0, 200.0, 400.0, 64.0);
        assert_eq!((x, y, w, h), (2070, 300, 600, 96));

        // 100% DPI scaling
        let (x1, y1, w1, h1) = css_rect_to_physical(0, 0, 1.0, 10.0, 20.0, 300.0, 50.0);
        assert_eq!((x1, y1, w1, h1), (10, 20, 300, 50));
    }
}
