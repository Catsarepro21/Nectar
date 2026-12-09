// Demand-driven Nectar Process-Tree Performance Inspector.
//
// Design invariants:
// - Strictly demand-driven: zero background threads, zero idle polling, zero disk writes.
// - Measures the complete Nectar process tree (nectar.exe + all WebView2 & child processes)
//   using minimal PROCESS_QUERY_LIMITED_INFORMATION handles.
// - Never calls EmptyWorkingSet or SetProcessWorkingSetSize; reports true Private Committed
//   Memory (PrivateUsage) alongside Working Set so memory leaks cannot be disguised.
// - Tracks PID + CreationTime keys across samples (matching scripts/Measure-Nectar.ps1) so
//   recycled PIDs never distort CPU or I/O deltas.

use serde::Serialize;
use std::collections::{HashMap, VecDeque};
use std::sync::{Mutex, OnceLock};
use std::time::{Instant, SystemTime, UNIX_EPOCH};
use tauri::AppHandle;

const MAX_TREE_PROCESSES: usize = 64;

#[derive(Serialize, Clone, Debug)]
#[serde(rename_all = "camelCase")]
pub struct ProcessMetrics {
    pub pid: u32,
    pub parent_pid: u32,
    pub name: String,
    pub role: String, // "nectar" | "webview2" | "child"
    pub cpu_percent: f64,
    pub private_bytes: u64,
    pub working_set_bytes: u64,
    pub read_bps: f64,
    pub write_bps: f64,
    pub handles: u32,
    pub threads: u32,
}

#[derive(Serialize, Clone, Debug)]
#[serde(rename_all = "camelCase")]
pub struct ProcessTreeSnapshot {
    pub timestamp_ms: u64,
    pub root_pid: u32,
    pub sample_elapsed_sec: f64,
    pub logical_cpus: u32,
    pub total_processes: usize,
    pub webview2_processes: usize,
    pub total_cpu_percent: f64,
    pub total_private_bytes: u64,
    pub total_working_set_bytes: u64,
    pub total_read_bps: f64,
    pub total_write_bps: f64,
    pub total_handles: u32,
    pub total_threads: u32,
    pub gpu_percent: Option<u32>,
    pub gpu_name: Option<String>,
    pub gpu_vram_used_mb: Option<u64>,
    pub gpu_vram_total_mb: Option<u64>,
    pub gpu_scope: String, // "system-nvml" | "unavailable"
    pub processes: Vec<ProcessMetrics>,
}

#[derive(Serialize, Clone, Debug)]
#[serde(rename_all = "camelCase")]
pub struct IntegrationWorkerState {
    pub id: String,
    pub name: String,
    pub enabled: bool,
    pub status: String, // "active" | "idle" | "stopped" | "permission-required"
    pub detail: String,
}

#[derive(Serialize, Clone, Debug)]
#[serde(rename_all = "camelCase")]
pub struct BenchmarkCommands {
    pub root_pid: u32,
    pub measure_nectar_cmd: String,
    pub benchmark_windows_cmd: String,
}

#[derive(Clone, Debug)]
struct PrevProcCounters {
    cpu_100ns: u64,
    read_bytes: u64,
    write_bytes: u64,
}

#[derive(Default)]
struct PrevTreeState {
    sampled_at: Option<Instant>,
    counters: HashMap<(u32, u64), PrevProcCounters>,
}

static PREV_STATE: OnceLock<Mutex<PrevTreeState>> = OnceLock::new();

fn prev_state() -> &'static Mutex<PrevTreeState> {
    PREV_STATE.get_or_init(|| Mutex::new(PrevTreeState::default()))
}

pub fn normalize_cpu_percent(delta_100ns: u64, elapsed_sec: f64, logical_cpus: u32) -> f64 {
    if elapsed_sec <= 0.0 || logical_cpus == 0 {
        return 0.0;
    }
    let cpu_sec = (delta_100ns as f64) / 10_000_000.0;
    let pct = (cpu_sec / elapsed_sec / (logical_cpus as f64)) * 100.0;
    pct.clamp(0.0, 100.0)
}

pub fn classify_process_role(pid: u32, root_pid: u32, exe_name: &str) -> &'static str {
    if pid == root_pid {
        return "nectar";
    }
    if exe_name.to_ascii_lowercase().contains("webview2") {
        return "webview2";
    }
    "child"
}

fn now_ms() -> u64 {
    SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .map(|d| d.as_millis() as u64)
        .unwrap_or(0)
}

#[cfg(windows)]
mod imp {
    use super::*;
    use windows::Win32::Foundation::{CloseHandle, FILETIME, HANDLE};
    use windows::Win32::System::Diagnostics::ToolHelp::{
        CreateToolhelp32Snapshot, Process32FirstW, Process32NextW, PROCESSENTRY32W,
        TH32CS_SNAPPROCESS,
    };
    use windows::Win32::System::ProcessStatus::{
        K32GetProcessMemoryInfo, PROCESS_MEMORY_COUNTERS, PROCESS_MEMORY_COUNTERS_EX,
    };
    use windows::Win32::System::Threading::{
        GetProcessHandleCount, GetProcessIoCounters, GetProcessTimes, OpenProcess, IO_COUNTERS,
        PROCESS_QUERY_LIMITED_INFORMATION,
    };

    fn ft_to_u64(ft: FILETIME) -> u64 {
        ((ft.dwHighDateTime as u64) << 32) | (ft.dwLowDateTime as u64)
    }

    struct RawProcNode {
        pid: u32,
        parent_pid: u32,
        name: String,
        threads: u32,
    }

    struct RawSample {
        node: RawProcNode,
        creation_time: u64,
        cpu_100ns: u64,
        private_bytes: u64,
        working_set_bytes: u64,
        read_bytes: u64,
        write_bytes: u64,
        handles: u32,
    }

    struct HandleGuard(HANDLE);
    impl Drop for HandleGuard {
        fn drop(&mut self) {
            if !self.0.is_invalid() {
                unsafe {
                    let _ = CloseHandle(self.0);
                }
            }
        }
    }

    fn utf16_cstr(buf: &[u16]) -> String {
        let len = buf.iter().position(|&c| c == 0).unwrap_or(buf.len());
        String::from_utf16_lossy(&buf[..len])
    }

    fn collect_tree_nodes(root_pid: u32) -> Vec<RawProcNode> {
        let mut by_pid: HashMap<u32, RawProcNode> = HashMap::new();
        let mut children: HashMap<u32, Vec<u32>> = HashMap::new();

        unsafe {
            let Ok(snap) = CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0) else {
                return Vec::new();
            };
            let _guard = HandleGuard(snap);
            let mut entry = PROCESSENTRY32W {
                dwSize: std::mem::size_of::<PROCESSENTRY32W>() as u32,
                ..Default::default()
            };
            if Process32FirstW(snap, &mut entry).is_ok() {
                loop {
                    let pid = entry.th32ProcessID;
                    let ppid = entry.th32ParentProcessID;
                    children.entry(ppid).or_default().push(pid);
                    by_pid.insert(
                        pid,
                        RawProcNode {
                            pid,
                            parent_pid: ppid,
                            name: utf16_cstr(&entry.szExeFile),
                            threads: entry.cntThreads,
                        },
                    );
                    if Process32NextW(snap, &mut entry).is_err() {
                        break;
                    }
                }
            }
        }

        let mut ordered = Vec::new();
        let mut seen = HashMap::new();
        let mut queue = VecDeque::from([root_pid]);
        while let Some(pid) = queue.pop_front() {
            if ordered.len() >= MAX_TREE_PROCESSES || seen.contains_key(&pid) {
                continue;
            }
            seen.insert(pid, true);
            if let Some(node) = by_pid.remove(&pid) {
                ordered.push(node);
            }
            if let Some(kids) = children.get(&pid) {
                for &kid in kids {
                    if !seen.contains_key(&kid) && queue.len() < MAX_TREE_PROCESSES {
                        queue.push_back(kid);
                    }
                }
            }
        }
        ordered
    }

    fn query_process(node: RawProcNode) -> RawSample {
        let mut creation_time = 0u64;
        let mut cpu_100ns = 0u64;
        let mut private_bytes = 0u64;
        let mut working_set_bytes = 0u64;
        let mut read_bytes = 0u64;
        let mut write_bytes = 0u64;
        let mut handles = 0u32;

        unsafe {
            if let Ok(h) = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, node.pid) {
                let _guard = HandleGuard(h);

                let mut pmc = PROCESS_MEMORY_COUNTERS_EX {
                    cb: std::mem::size_of::<PROCESS_MEMORY_COUNTERS_EX>() as u32,
                    ..Default::default()
                };
                if K32GetProcessMemoryInfo(
                    h,
                    &mut pmc as *mut PROCESS_MEMORY_COUNTERS_EX as *mut PROCESS_MEMORY_COUNTERS,
                    std::mem::size_of::<PROCESS_MEMORY_COUNTERS_EX>() as u32,
                )
                .as_bool()
                {
                    private_bytes = pmc.PrivateUsage as u64;
                    working_set_bytes = pmc.WorkingSetSize as u64;
                }

                let mut ct = FILETIME::default();
                let mut et = FILETIME::default();
                let mut kt = FILETIME::default();
                let mut ut = FILETIME::default();
                if GetProcessTimes(h, &mut ct, &mut et, &mut kt, &mut ut).is_ok() {
                    creation_time = ft_to_u64(ct);
                    cpu_100ns = ft_to_u64(kt).saturating_add(ft_to_u64(ut));
                }

                let mut io = IO_COUNTERS::default();
                if GetProcessIoCounters(h, &mut io).is_ok() {
                    read_bytes = io.ReadTransferCount;
                    write_bytes = io.WriteTransferCount;
                }

                let mut hc = 0u32;
                if GetProcessHandleCount(h, &mut hc).is_ok() {
                    handles = hc;
                }
            }
        }

        RawSample {
            node,
            creation_time,
            cpu_100ns,
            private_bytes,
            working_set_bytes,
            read_bytes,
            write_bytes,
            handles,
        }
    }

    pub fn sample_tree(include_gpu: bool) -> ProcessTreeSnapshot {
        let root_pid = std::process::id();
        let logical_cpus = std::thread::available_parallelism()
            .map(|n| n.get() as u32)
            .unwrap_or(1);

        let raw_samples: Vec<RawSample> = collect_tree_nodes(root_pid)
            .into_iter()
            .map(query_process)
            .collect();

        let now_inst = Instant::now();
        let mut next_counters = HashMap::with_capacity(raw_samples.len());
        let mut elapsed_sec = 0.0f64;

        let mut processes = Vec::with_capacity(raw_samples.len());
        let mut total_cpu = 0.0f64;
        let mut total_private = 0u64;
        let mut total_ws = 0u64;
        let mut total_read_bps = 0.0f64;
        let mut total_write_bps = 0.0f64;
        let mut total_handles = 0u32;
        let mut total_threads = 0u32;
        let mut webview2_count = 0usize;

        if let Ok(mut guard) = prev_state().lock() {
            if let Some(prev_at) = guard.sampled_at {
                elapsed_sec = now_inst.saturating_duration_since(prev_at).as_secs_f64();
            }

            for s in raw_samples {
                let key = (s.node.pid, s.creation_time);
                let (cpu_pct, read_bps, write_bps) = if elapsed_sec > 0.05 {
                    if let Some(prev) = guard.counters.get(&key) {
                        let d_cpu = s.cpu_100ns.saturating_sub(prev.cpu_100ns);
                        let d_read = s.read_bytes.saturating_sub(prev.read_bytes);
                        let d_write = s.write_bytes.saturating_sub(prev.write_bytes);
                        (
                            normalize_cpu_percent(d_cpu, elapsed_sec, logical_cpus),
                            (d_read as f64) / elapsed_sec,
                            (d_write as f64) / elapsed_sec,
                        )
                    } else {
                        (0.0, 0.0, 0.0)
                    }
                } else {
                    (0.0, 0.0, 0.0)
                };

                next_counters.insert(
                    key,
                    PrevProcCounters {
                        cpu_100ns: s.cpu_100ns,
                        read_bytes: s.read_bytes,
                        write_bytes: s.write_bytes,
                    },
                );

                let role = classify_process_role(s.node.pid, root_pid, &s.node.name);
                if role == "webview2" {
                    webview2_count += 1;
                }
                total_cpu += cpu_pct;
                total_private = total_private.saturating_add(s.private_bytes);
                total_ws = total_ws.saturating_add(s.working_set_bytes);
                total_read_bps += read_bps;
                total_write_bps += write_bps;
                total_handles = total_handles.saturating_add(s.handles);
                total_threads = total_threads.saturating_add(s.node.threads);

                processes.push(ProcessMetrics {
                    pid: s.node.pid,
                    parent_pid: s.node.parent_pid,
                    name: s.node.name,
                    role: role.to_string(),
                    cpu_percent: (cpu_pct * 1000.0).round() / 1000.0,
                    private_bytes: s.private_bytes,
                    working_set_bytes: s.working_set_bytes,
                    read_bps: (read_bps * 10.0).round() / 10.0,
                    write_bps: (write_bps * 10.0).round() / 10.0,
                    handles: s.handles,
                    threads: s.node.threads,
                });
            }

            guard.sampled_at = Some(now_inst);
            guard.counters = next_counters;
        }

        // Sort so root nectar process appears first, followed by highest private memory.
        processes.sort_by(|a, b| {
            (b.pid == root_pid)
                .cmp(&(a.pid == root_pid))
                .then_with(|| b.private_bytes.cmp(&a.private_bytes))
        });

        let (gpu_percent, gpu_name, gpu_vram_used_mb, gpu_vram_total_mb, gpu_scope) =
            resolve_gpu_fields(include_gpu, crate::hardware_monitor::gpu_snapshot);

        ProcessTreeSnapshot {
            timestamp_ms: now_ms(),
            root_pid,
            sample_elapsed_sec: (elapsed_sec * 1000.0).round() / 1000.0,
            logical_cpus,
            total_processes: processes.len(),
            webview2_processes: webview2_count,
            total_cpu_percent: (total_cpu.clamp(0.0, 100.0) * 1000.0).round() / 1000.0,
            total_private_bytes: total_private,
            total_working_set_bytes: total_ws,
            total_read_bps: (total_read_bps * 10.0).round() / 10.0,
            total_write_bps: (total_write_bps * 10.0).round() / 10.0,
            total_handles,
            total_threads,
            gpu_percent,
            gpu_name,
            gpu_vram_used_mb,
            gpu_vram_total_mb,
            gpu_scope,
            processes,
        }
    }
}

#[cfg(not(windows))]
mod imp {
    use super::*;
    pub fn sample_tree(include_gpu: bool) -> ProcessTreeSnapshot {
        let (gpu_percent, gpu_name, gpu_vram_used_mb, gpu_vram_total_mb, gpu_scope) =
            resolve_gpu_fields(include_gpu, crate::hardware_monitor::gpu_snapshot);
        ProcessTreeSnapshot {
            timestamp_ms: now_ms(),
            root_pid: std::process::id(),
            sample_elapsed_sec: 0.0,
            logical_cpus: std::thread::available_parallelism()
                .map(|n| n.get() as u32)
                .unwrap_or(1),
            total_processes: 1,
            webview2_processes: 0,
            total_cpu_percent: 0.0,
            total_private_bytes: 0,
            total_working_set_bytes: 0,
            total_read_bps: 0.0,
            total_write_bps: 0.0,
            total_handles: 0,
            total_threads: 0,
            gpu_percent,
            gpu_name,
            gpu_vram_used_mb,
            gpu_vram_total_mb,
            gpu_scope,
            processes: Vec::new(),
        }
    }
}

fn resolve_gpu_fields<F>(
    include_gpu: bool,
    fetch_gpu: F,
) -> (Option<u32>, Option<String>, Option<u64>, Option<u64>, String)
where
    F: FnOnce() -> crate::hardware_monitor::GpuSnapshot,
{
    if include_gpu {
        let gpu = fetch_gpu();
        let scope = if gpu.gpu_percent.is_some() {
            "system-nvml"
        } else {
            "unavailable"
        };
        (
            gpu.gpu_percent,
            gpu.gpu_name,
            gpu.vram_used_mb,
            gpu.vram_total_mb,
            scope.to_string(),
        )
    } else {
        (None, None, None, None, "unavailable".to_string())
    }
}

#[tauri::command]
pub async fn sample_nectar_performance(include_gpu: Option<bool>) -> Result<ProcessTreeSnapshot, String> {
    let gpu = include_gpu.unwrap_or(true);
    tauri::async_runtime::spawn_blocking(move || imp::sample_tree(gpu))
        .await
        .map_err(|e| e.to_string())
}

#[tauri::command]
pub fn reset_performance_baseline() {
    if let Ok(mut guard) = prev_state().lock() {
        guard.sampled_at = None;
        guard.counters.clear();
    }
}

fn setting_enabled(app: &AppHandle, key: &str) -> bool {
    #[cfg(windows)]
    {
        crate::utils::get_setting_str(app, key)
            .map(|v| v == "true")
            .unwrap_or(false)
    }
    #[cfg(not(windows))]
    {
        let _ = (app, key);
        false
    }
}

#[tauri::command]
pub fn get_integration_worker_states(app: AppHandle) -> Vec<IntegrationWorkerState> {
    let win_search = crate::win_search::get_win_key_search_status();

    let bb_enabled = setting_enabled(&app, "nectar-int-bluebubbles-enabled");
    let srgb_enabled = setting_enabled(&app, "nectar-int-signalrgb-enabled");
    let clip_enabled = setting_enabled(&app, "nectar-clipboard-enabled");
    let notif_enabled = setting_enabled(&app, "nectar-int-win-notif-enabled");
    let hw_enabled = setting_enabled(&app, "nectar-int-hardware-enabled");
    let notif_access = if notif_enabled { crate::notifications::get_notification_access_status().status } else { "disabled".to_string() };

    vec![
        IntegrationWorkerState {
            id: "win-key-search".to_string(),
            name: "Windows Key Search Hook".to_string(),
            enabled: win_search.enabled,
            status: if win_search.hook_active {
                "active".to_string()
            } else if win_search.enabled {
                "idle".to_string()
            } else {
                "stopped".to_string()
            },
            detail: if win_search.hook_active {
                "WH_KEYBOARD_LL listening for solo Win tap".to_string()
            } else {
                "Disabled — zero hooks running".to_string()
            },
        },
        IntegrationWorkerState {
            id: "native-notifications".to_string(),
            name: "Windows Notification Listener".to_string(),
            enabled: notif_enabled,
            status: if !notif_enabled {
                "stopped".to_string()
            } else if notif_access == "allowed" {
                "idle".to_string()
            } else {
                "permission-required".to_string()
            },
            detail: if !notif_enabled {
                "Disabled — listener stopped".to_string()
            } else if notif_access == "allowed" {
                "Permission granted; worker runtime not measured".to_string()
            } else {
                format!("Access status: {}", notif_access)
            },
        },
        IntegrationWorkerState {
            id: "clipboard-listener".to_string(),
            name: "Clipboard History Listener".to_string(),
            enabled: clip_enabled,
            status: if clip_enabled { "idle" } else { "stopped" }.to_string(),
            detail: if clip_enabled {
                "Enabled; worker runtime not measured".to_string()
            } else {
                "Disabled — opt-in only".to_string()
            },
        },
        IntegrationWorkerState {
            id: "bluebubbles".to_string(),
            name: "BlueBubbles Stream".to_string(),
            enabled: bb_enabled,
            status: if bb_enabled { "idle" } else { "stopped" }.to_string(),
            detail: if bb_enabled {
                "Enabled — connects on configured server".to_string()
            } else {
                "Disabled — no network sockets open".to_string()
            },
        },
        IntegrationWorkerState {
            id: "signalrgb".to_string(),
            name: "SignalRGB Control".to_string(),
            enabled: srgb_enabled,
            status: if srgb_enabled { "idle" } else { "stopped" }.to_string(),
            detail: if srgb_enabled {
                "On-demand local API & application URLs".to_string()
            } else {
                "Disabled — zero local HTTP calls".to_string()
            },
        },
        IntegrationWorkerState {
            id: "hardware-monitor".to_string(),
            name: "Hardware Telemetry Sampler".to_string(),
            enabled: hw_enabled,
            status: if hw_enabled { "idle" } else { "stopped" }.to_string(),
            detail: "Demand-driven NVML / ACPI sampling only while panel is open".to_string(),
        },
    ]
}

#[tauri::command]
pub fn get_benchmark_commands() -> BenchmarkCommands {
    let pid = std::process::id();
    BenchmarkCommands {
        root_pid: pid,
        measure_nectar_cmd: format!(
            "powershell -ExecutionPolicy Bypass -File scripts/Measure-Nectar.ps1 -RootProcessId {pid} -DurationSeconds 300 -IntervalSeconds 5"
        ),
        benchmark_windows_cmd:
            "powershell -ExecutionPolicy Bypass -File scripts/benchmark-windows.ps1 -DurationSeconds 60 -IntervalSeconds 2"
                .to_string(),
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn cpu_normalization_scales_by_logical_cpus() {
        // 1.0s of CPU time over 2.0s wall clock on 12 logical CPUs => 4.1667%
        let pct = normalize_cpu_percent(10_000_000, 2.0, 12);
        assert!((pct - 4.166666).abs() < 0.01);
        assert_eq!(normalize_cpu_percent(10_000_000, 0.0, 12), 0.0);
    }

    #[test]
    fn role_classification_identifies_nectar_and_webview2() {
        assert_eq!(classify_process_role(100, 100, "nectar.exe"), "nectar");
        assert_eq!(
            classify_process_role(200, 100, "msedgewebview2.exe"),
            "webview2"
        );
        assert_eq!(classify_process_role(300, 100, "conhost.exe"), "child");
    }

    #[test]
    fn sample_tree_uses_gpu_snapshot_and_preserves_gpu_scope_semantics() {
        let snap_with_gpu = imp::sample_tree(true);
        let expected_gpu = crate::hardware_monitor::gpu_snapshot();
        assert_eq!(snap_with_gpu.gpu_name, expected_gpu.gpu_name);
        assert_eq!(snap_with_gpu.gpu_vram_total_mb, expected_gpu.vram_total_mb);
        if snap_with_gpu.gpu_percent.is_some() {
            assert_eq!(snap_with_gpu.gpu_scope, "system-nvml");
        } else {
            assert_eq!(snap_with_gpu.gpu_scope, "unavailable");
        }

        let snap_eco = imp::sample_tree(false);
        assert_eq!(snap_eco.gpu_percent, None);
        assert_eq!(snap_eco.gpu_name, None);
        assert_eq!(snap_eco.gpu_vram_used_mb, None);
        assert_eq!(snap_eco.gpu_vram_total_mb, None);
        assert_eq!(snap_eco.gpu_scope, "unavailable");

        // Verify resolve_gpu_fields maps populated NVML snapshots to "system-nvml"
        let (pct, name, used, total, scope) = resolve_gpu_fields(true, || {
            crate::hardware_monitor::GpuSnapshot {
                gpu_name: Some("NVIDIA GeForce RTX 4090".to_string()),
                gpu_percent: Some(37),
                gpu_temp_c: Some(58),
                gpu_power_w: Some(142.5),
                vram_used_mb: Some(2048),
                vram_total_mb: Some(24576),
            }
        });
        assert_eq!(pct, Some(37));
        assert_eq!(name.as_deref(), Some("NVIDIA GeForce RTX 4090"));
        assert_eq!(used, Some(2048));
        assert_eq!(total, Some(24576));
        assert_eq!(scope, "system-nvml");

        // Verify include_gpu == false skips fetching GPU snapshot altogether
        let mut called = false;
        let (pct_eco, _, _, _, scope_eco) = resolve_gpu_fields(false, || {
            called = true;
            crate::hardware_monitor::GpuSnapshot::default()
        });
        assert!(!called);
        assert_eq!(pct_eco, None);
        assert_eq!(scope_eco, "unavailable");
    }
}
