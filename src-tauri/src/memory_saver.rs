
use std::sync::atomic::{AtomicBool, AtomicI64, Ordering};
use std::time::Duration;

use windows::Win32::Foundation::{CloseHandle, HANDLE};
use windows::Win32::System::Diagnostics::ToolHelp::{
    CreateToolhelp32Snapshot, Process32FirstW, Process32NextW, PROCESSENTRY32W, TH32CS_SNAPPROCESS,
};
use windows::Win32::System::ProcessStatus::{EmptyWorkingSet, K32GetProcessMemoryInfo, PROCESS_MEMORY_COUNTERS, PROCESS_MEMORY_COUNTERS_EX};
use windows::Win32::System::Threading::{
    GetCurrentProcess, OpenProcess, PROCESS_QUERY_LIMITED_INFORMATION, PROCESS_SET_QUOTA, PROCESS_QUERY_INFORMATION, PROCESS_VM_READ,
};
use windows::Win32::UI::Input::KeyboardAndMouse::{GetLastInputInfo, LASTINPUTINFO};
use windows::Win32::UI::WindowsAndMessaging::{GetForegroundWindow, GetWindowThreadProcessId};

const SETTLE_MS: i64 = 3_000;

const RETRIM_MS: i64 = 30_000;

const MEDIA_RETRIM_MS: i64 = 60_000;

const STARTUP_GRACE_MS: i64 = 8_000;

static BUSY: AtomicBool = AtomicBool::new(false);

static LAST_INTERACTION_MS: AtomicI64 = AtomicI64::new(0);

static TRIM_SOON: AtomicBool = AtomicBool::new(false);

static STARTED_AT_MS: AtomicI64 = AtomicI64::new(0);

pub fn init() {
    STARTED_AT_MS.store(crate::utils::get_now_ms(), Ordering::Relaxed);
    LAST_INTERACTION_MS.store(crate::utils::get_now_ms(), Ordering::Relaxed);
}

pub fn mark_interaction() {
    LAST_INTERACTION_MS.store(crate::utils::get_now_ms(), Ordering::Relaxed);
    TRIM_SOON.store(false, Ordering::Relaxed);
}

pub fn set_busy(busy: bool) {
    BUSY.store(busy, Ordering::Relaxed);
}

pub fn trim_soon() {
    TRIM_SOON.store(true, Ordering::Relaxed);
}

fn system_idle_ms() -> i64 {
    unsafe {
        let mut info = LASTINPUTINFO {
            cbSize: std::mem::size_of::<LASTINPUTINFO>() as u32,
            dwTime: 0,
        };
        if !GetLastInputInfo(&mut info).as_bool() {
            return 0;
        }
        let now = windows::Win32::System::SystemInformation::GetTickCount();
        let elapsed = now.wrapping_sub(info.dwTime);
        elapsed as i64
    }
}

fn foreground_is_ours() -> bool {
    unsafe {
        let hwnd = GetForegroundWindow();
        if hwnd.0.is_null() {
            return false;
        }
        let mut pid = 0u32;
        GetWindowThreadProcessId(hwnd, Some(&mut pid));
        pid == std::process::id()
    }
}

fn tree_pids() -> Vec<u32> {
    let mut pids = Vec::with_capacity(8);
    let me = std::process::id();

    unsafe {
        let snapshot = match CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0) {
            Ok(h) => h,
            Err(_) => return vec![me],
        };
        if snapshot.is_invalid() {
            return vec![me];
        }

        let mut children: std::collections::HashMap<u32, Vec<u32>> = std::collections::HashMap::new();
        let mut entry = PROCESSENTRY32W {
            dwSize: std::mem::size_of::<PROCESSENTRY32W>() as u32,
            ..Default::default()
        };

        if Process32FirstW(snapshot, &mut entry).is_ok() {
            loop {
                children
                    .entry(entry.th32ParentProcessID)
                    .or_default()
                    .push(entry.th32ProcessID);
                if Process32NextW(snapshot, &mut entry).is_err() {
                    break;
                }
            }
        }
        let _ = CloseHandle(snapshot);

        let mut queue = std::collections::VecDeque::from([me]);
        while let Some(pid) = queue.pop_front() {
            pids.push(pid);
            if let Some(kids) = children.get(&pid) {
                for &kid in kids {
                    if kid != pid && !pids.contains(&kid) && queue.len() < 64 {
                        queue.push_back(kid);
                    }
                }
            }
        }
    }

    pids
}

fn trim_pid(pid: u32) -> bool {
    unsafe {
        if pid == std::process::id() {
            return EmptyWorkingSet(GetCurrentProcess()).is_ok();
        }

        let handle: HANDLE = match OpenProcess(
            PROCESS_QUERY_LIMITED_INFORMATION | PROCESS_SET_QUOTA,
            false,
            pid,
        ) {
            Ok(h) => h,
            Err(_) => return false,
        };
        let ok = EmptyWorkingSet(handle).is_ok();
        let _ = CloseHandle(handle);
        ok
    }
}

pub fn trim_tree() -> usize {
    let mut trimmed = 0;
    for pid in tree_pids() {
        if trim_pid(pid) {
            trimmed += 1;
        }
    }
    trimmed
}

fn ram_saver_enabled(app: &tauri::AppHandle) -> bool {
    crate::utils::get_setting_str(app, "nectar-ram-saver")
        .map(|v| v == "true")
        .unwrap_or(false)
}

pub fn start_reclaim_worker(app: tauri::AppHandle) {
    std::thread::Builder::new()
        .name("nectar-mem".into())
        .spawn(move || {
            let mut last_trim = 0i64;

            loop {
                std::thread::sleep(Duration::from_millis(1_000));

                let now = crate::utils::get_now_ms();

                if now.saturating_sub(STARTED_AT_MS.load(Ordering::Relaxed)) < STARTUP_GRACE_MS {
                    continue;
                }

                if !ram_saver_enabled(&app) {
                    continue;
                }

                let busy = BUSY.load(Ordering::Relaxed)
                    || crate::state::MENU_IS_OPEN.load(Ordering::Relaxed)
                    || crate::state::DOCK_IS_DRAGGING.load(Ordering::Relaxed)
                    || crate::state::OVERLAY_IN_SPLASH.load(Ordering::Relaxed);

                if busy {
                    mark_interaction();
                    continue;
                }

                let forced = TRIM_SOON.load(Ordering::Relaxed);
                if foreground_is_ours() {
                    mark_interaction();
                    continue;
                }

                let since_interaction = now.saturating_sub(LAST_INTERACTION_MS.load(Ordering::Relaxed));
                let idle = since_interaction.min(system_idle_ms());

                if idle < SETTLE_MS {
                    continue;
                }

                let retrim = if crate::state::ANY_MEDIA_PLAYING.load(Ordering::Relaxed) {
                    MEDIA_RETRIM_MS
                } else {
                    RETRIM_MS
                };
                if !forced && now.saturating_sub(last_trim) < retrim {
                    continue;
                }

                TRIM_SOON.store(false, Ordering::Relaxed);
                last_trim = now;
                let trimmed = trim_tree();
                crate::diagnostics::log(&format!(
                    "idle reclaim: trimmed {trimmed} processes"
                ));
            }
        })
        .ok();
}

#[derive(serde::Serialize)]
pub struct MemorySnapshot {
    processes_found: usize,
    processes_measured: usize,
    working_set_bytes: u64,
    private_commit_bytes: u64,
}

/// On-demand snapshot only. Working sets can include shared pages more than once.
#[tauri::command]
pub fn memory_snapshot() -> MemorySnapshot {
    let pids = tree_pids();
    let mut snapshot = MemorySnapshot {
        processes_found: pids.len(),
        processes_measured: 0,
        working_set_bytes: 0,
        private_commit_bytes: 0,
    };
    for pid in pids {
        unsafe {
            let own = pid == std::process::id();
            let handle = if own {
                GetCurrentProcess()
            } else {
                match OpenProcess(PROCESS_QUERY_INFORMATION | PROCESS_VM_READ, false, pid) {
                    Ok(handle) => handle,
                    Err(_) => continue,
                }
            };
            let size = std::mem::size_of::<PROCESS_MEMORY_COUNTERS_EX>() as u32;
            let mut counters = PROCESS_MEMORY_COUNTERS_EX { cb: size, ..Default::default() };
            let measured = K32GetProcessMemoryInfo(
                handle,
                (&mut counters as *mut PROCESS_MEMORY_COUNTERS_EX).cast::<PROCESS_MEMORY_COUNTERS>(),
                size,
            ).as_bool();
            if !own {
                let _ = CloseHandle(handle);
            }
            if measured {
                snapshot.processes_measured += 1;
                snapshot.working_set_bytes = snapshot.working_set_bytes.saturating_add(counters.WorkingSetSize as u64);
                snapshot.private_commit_bytes = snapshot.private_commit_bytes.saturating_add(counters.PrivateUsage as u64);
            }
        }
    }
    snapshot
}
