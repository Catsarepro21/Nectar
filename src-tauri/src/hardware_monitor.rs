//! Demand-driven native hardware telemetry for CPU, RAM, GPU, VRAM,
//! temperatures, disk, and networking.
//!
//! Uses documented native interfaces only:
//! - NVIDIA Management Library (`nvml.dll`) via dynamic `LoadLibraryW` + `GetProcAddress`
//!   (loaded once in a process-lifetime `OnceLock` so zero DLL handles are leaked).
//! - Win32 `GlobalMemoryStatusEx`, `GetSystemTimes` (`get_cpu_usage`), `get_disk_space`,
//!   and `get_network_speed`.
//! - Optional ACPI thermal zone temperature via `root\wmi` (`MSAcpi_ThermalZoneTemperature`).
//!
//! Strictly demand-driven: zero background polling threads are spawned.

use serde::Serialize;

#[derive(Debug, Clone, Default, PartialEq)]
pub struct GpuSnapshot {
    pub gpu_name: Option<String>,
    pub gpu_percent: Option<u32>,
    pub gpu_temp_c: Option<u32>,
    pub gpu_power_w: Option<f32>,
    pub vram_used_mb: Option<u64>,
    pub vram_total_mb: Option<u64>,
}

#[derive(Debug, Clone, Serialize)]
pub struct HardwareTelemetry {
    pub cpu_percent: u32,
    pub cpu_temp_c: Option<f32>,
    pub ram_percent: f32,
    pub ram_used_mb: u64,
    pub ram_total_mb: u64,
    pub gpu_name: Option<String>,
    pub gpu_percent: Option<u32>,
    pub gpu_temp_c: Option<u32>,
    pub gpu_power_w: Option<f32>,
    pub vram_used_mb: Option<u64>,
    pub vram_total_mb: Option<u64>,
    pub disk_free_gb: u64,
    pub net_up_bps: u64,
    pub net_down_bps: u64,
}

/// Converts ACPI tenths-of-Kelvin reading to Celsius, rejecting implausible sensor values.
pub fn acpi_tenths_kelvin_to_c(raw_tenths_k: u32) -> Option<f32> {
    if raw_tenths_k < 2500 || raw_tenths_k > 4200 {
        return None;
    }
    let c = (raw_tenths_k as f32 / 10.0) - 273.15;
    if (5.0..=125.0).contains(&c) {
        Some(((raw_tenths_k as f64 - 2731.5).round() / 10.0) as f32)
    } else {
        None
    }
}

#[cfg(windows)]
mod imp {
    use super::{acpi_tenths_kelvin_to_c, GpuSnapshot, HardwareTelemetry};
    use std::ffi::{c_char, c_void};
    #[cfg(test)]
    use std::sync::atomic::{AtomicUsize, Ordering};
    use std::sync::OnceLock;
    use windows::core::{PCSTR, PCWSTR};
    use windows::Win32::System::LibraryLoader::{GetProcAddress, LoadLibraryW};
    use windows::Win32::System::SystemInformation::{GlobalMemoryStatusEx, MEMORYSTATUSEX};

    #[repr(C)]
    #[derive(Default)]
    struct NvmlUtilization {
        gpu: u32,
        memory: u32,
    }

    #[repr(C)]
    #[derive(Default)]
    struct NvmlMemory {
        total: u64,
        free: u64,
        used: u64,
    }

    type FnInit = unsafe extern "C" fn() -> i32;
    type FnGetHandle = unsafe extern "C" fn(u32, *mut *mut c_void) -> i32;
    type FnGetName = unsafe extern "C" fn(*mut c_void, *mut c_char, u32) -> i32;
    type FnGetUtil = unsafe extern "C" fn(*mut c_void, *mut NvmlUtilization) -> i32;
    type FnGetTemp = unsafe extern "C" fn(*mut c_void, u32, *mut u32) -> i32;
    type FnGetMem = unsafe extern "C" fn(*mut c_void, *mut NvmlMemory) -> i32;
    type FnGetPower = unsafe extern "C" fn(*mut c_void, *mut u32) -> i32;

    struct NvmlApi {
        device: usize, // *mut c_void stored as usize for Send+Sync
        get_name: Option<FnGetName>,
        get_util: FnGetUtil,
        get_temp: FnGetTemp,
        get_mem: FnGetMem,
        get_power: Option<FnGetPower>,
    }

    static NVML: OnceLock<Option<NvmlApi>> = OnceLock::new();

    fn nvml() -> Option<&'static NvmlApi> {
        NVML.get_or_init(|| unsafe {
            let candidates = [
                windows::core::w!("C:\\Windows\\System32\\nvml.dll"),
            ];
            let mut module = None;
            for path in candidates {
                if let Ok(m) = LoadLibraryW(PCWSTR(path.as_ptr())) {
                    module = Some(m);
                    break;
                }
            }
            let module = module?;

            let init: FnInit = std::mem::transmute(GetProcAddress(module, PCSTR(b"nvmlInit_v2\0".as_ptr()))?);
            if init() != 0 {
                return None;
            }
            let get_handle: FnGetHandle =
                std::mem::transmute(GetProcAddress(module, PCSTR(b"nvmlDeviceGetHandleByIndex_v2\0".as_ptr()))?);
            let mut dev: *mut c_void = std::ptr::null_mut();
            if get_handle(0, &mut dev) != 0 || dev.is_null() {
                return None;
            }

            let get_util: FnGetUtil =
                std::mem::transmute(GetProcAddress(module, PCSTR(b"nvmlDeviceGetUtilizationRates\0".as_ptr()))?);
            let get_temp: FnGetTemp =
                std::mem::transmute(GetProcAddress(module, PCSTR(b"nvmlDeviceGetTemperature\0".as_ptr()))?);
            let get_mem: FnGetMem =
                std::mem::transmute(GetProcAddress(module, PCSTR(b"nvmlDeviceGetMemoryInfo\0".as_ptr()))?);
            let get_name: Option<FnGetName> =
                GetProcAddress(module, PCSTR(b"nvmlDeviceGetName\0".as_ptr())).map(|f| std::mem::transmute(f));
            let get_power: Option<FnGetPower> =
                GetProcAddress(module, PCSTR(b"nvmlDeviceGetPowerUsage\0".as_ptr())).map(|f| std::mem::transmute(f));

            Some(NvmlApi {
                device: dev as usize,
                get_name,
                get_util,
                get_temp,
                get_mem,
                get_power,
            })
        })
        .as_ref()
    }

    fn read_ram_mb() -> (f32, u64, u64) {
        unsafe {
            let mut st = MEMORYSTATUSEX {
                dwLength: std::mem::size_of::<MEMORYSTATUSEX>() as u32,
                ..Default::default()
            };
            if GlobalMemoryStatusEx(&mut st).is_ok() && st.ullTotalPhys > 0 {
                let total_mb = st.ullTotalPhys / (1024 * 1024);
                let avail_mb = st.ullAvailPhys / (1024 * 1024);
                let used_mb = total_mb.saturating_sub(avail_mb);
                let pct = (used_mb as f32 / total_mb.max(1) as f32) * 100.0;
                return (pct, used_mb, total_mb);
            }
        }
        (0.0, 0, 0)
    }

    #[cfg(test)]
    pub(super) static ACPI_WMI_CALLS: AtomicUsize = AtomicUsize::new(0);

    fn read_acpi_cpu_temp() -> Option<f32> {
        #[cfg(test)]
        ACPI_WMI_CALLS.fetch_add(1, Ordering::SeqCst);

        #[derive(serde::Deserialize)]
        #[serde(rename_all = "PascalCase")]
        struct ThermalZone {
            current_temperature: u32,
        }
        let com = wmi::COMLibrary::without_security().ok()?;
        let conn = wmi::WMIConnection::with_namespace_path("ROOT\\WMI", com).ok()?;
        let zones: Vec<ThermalZone> = conn
            .raw_query("SELECT CurrentTemperature FROM MSAcpi_ThermalZoneTemperature")
            .ok()?;
        zones
            .into_iter()
            .filter_map(|z| acpi_tenths_kelvin_to_c(z.current_temperature))
            .max_by(|a, b| a.partial_cmp(b).unwrap_or(std::cmp::Ordering::Equal))
    }

    // Adaptive classification needs only utilization, not WMI, disk or network queries.
    pub fn utilization() -> (Option<u32>, Option<u32>) {
        let cpu = crate::commands::get_cpu_usage().ok();
        let gpu = nvml().and_then(|api| {
            let mut util = NvmlUtilization::default();
            let result = unsafe { (api.get_util)(api.device as *mut c_void, &mut util) };
            (result == 0).then_some(util.gpu.min(100))
        });
        (cpu, gpu)
    }

    pub fn gpu_snapshot() -> GpuSnapshot {
        let mut snap = GpuSnapshot::default();

        if let Some(api) = nvml() {
            let dev = api.device as *mut c_void;
            unsafe {
                if let Some(get_name) = api.get_name {
                    let mut buf = [0u8; 96];
                    if get_name(dev, buf.as_mut_ptr() as *mut c_char, buf.len() as u32) == 0 {
                        if let Ok(s) = std::str::from_utf8(
                            &buf[..buf.iter().position(|&b| b == 0).unwrap_or(buf.len())],
                        ) {
                            let clean = s.trim();
                            if !clean.is_empty() {
                                snap.gpu_name = Some(clean.to_string());
                            }
                        }
                    }
                }
                let mut util = NvmlUtilization::default();
                if (api.get_util)(dev, &mut util) == 0 {
                    snap.gpu_percent = Some(util.gpu.min(100));
                }
                let mut temp: u32 = 0;
                if (api.get_temp)(dev, 0, &mut temp) == 0 {
                    snap.gpu_temp_c = Some(temp);
                }
                let mut mem = NvmlMemory::default();
                if (api.get_mem)(dev, &mut mem) == 0 && mem.total > 0 {
                    snap.vram_used_mb = Some(mem.used / (1024 * 1024));
                    snap.vram_total_mb = Some(mem.total / (1024 * 1024));
                }
                if let Some(get_power) = api.get_power {
                    let mut mw: u32 = 0;
                    if get_power(dev, &mut mw) == 0 {
                        snap.gpu_power_w = Some(((mw as f32 / 1000.0) * 10.0).round() / 10.0);
                    }
                }
            }
        }

        snap
    }

    pub fn sample() -> HardwareTelemetry {
        let cpu_percent = crate::commands::get_cpu_usage().unwrap_or(0);
        let (ram_percent, ram_used_mb, ram_total_mb) = read_ram_mb();
        let disk_free_gb = crate::commands::get_disk_space().unwrap_or(0);
        let (net_up_bps, net_down_bps) = crate::commands::get_network_speed().unwrap_or((0, 0));
        let cpu_temp_c = read_acpi_cpu_temp();
        let gpu = gpu_snapshot();

        HardwareTelemetry {
            cpu_percent,
            cpu_temp_c,
            ram_percent,
            ram_used_mb,
            ram_total_mb,
            gpu_name: gpu.gpu_name,
            gpu_percent: gpu.gpu_percent,
            gpu_temp_c: gpu.gpu_temp_c,
            gpu_power_w: gpu.gpu_power_w,
            vram_used_mb: gpu.vram_used_mb,
            vram_total_mb: gpu.vram_total_mb,
            disk_free_gb,
            net_up_bps,
            net_down_bps,
        }
    }
}

#[cfg(not(windows))]
mod imp {
    use super::{GpuSnapshot, HardwareTelemetry};

    pub fn gpu_snapshot() -> GpuSnapshot {
        GpuSnapshot::default()
    }

    pub fn sample() -> HardwareTelemetry {
        HardwareTelemetry {
            cpu_percent: 0,
            cpu_temp_c: None,
            ram_percent: 0.0,
            ram_used_mb: 0,
            ram_total_mb: 0,
            gpu_name: None,
            gpu_percent: None,
            gpu_temp_c: None,
            gpu_power_w: None,
            vram_used_mb: None,
            vram_total_mb: None,
            disk_free_gb: 0,
            net_up_bps: 0,
            net_down_bps: 0,
        }
    }
}

pub fn gpu_snapshot() -> GpuSnapshot {
    imp::gpu_snapshot()
}

pub fn adaptive_utilization() -> (Option<u32>, Option<u32>) {
    #[cfg(windows)]
    { imp::utilization() }
    #[cfg(not(windows))]
    { (None, None) }
}

#[tauri::command]
pub async fn get_hardware_telemetry() -> Result<HardwareTelemetry, String> {
    tauri::async_runtime::spawn_blocking(imp::sample)
        .await
        .map_err(|e| e.to_string())
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn converts_valid_acpi_temperature() {
        // 3232 tenths Kelvin = 323.2 K = 50.05 C -> 50.1 C
        assert_eq!(acpi_tenths_kelvin_to_c(3232), Some(50.1));
    }

    #[test]
    fn rejects_implausible_acpi_readings() {
        assert_eq!(acpi_tenths_kelvin_to_c(0), None);
        assert_eq!(acpi_tenths_kelvin_to_c(9999), None);
    }

    #[test]
    fn gpu_snapshot_returns_gpu_fields_without_invoking_wmi() {
        #[cfg(windows)]
        let before_wmi = imp::ACPI_WMI_CALLS.load(std::sync::atomic::Ordering::SeqCst);

        let snap = gpu_snapshot();

        #[cfg(windows)]
        {
            let after_wmi = imp::ACPI_WMI_CALLS.load(std::sync::atomic::Ordering::SeqCst);
            assert_eq!(
                after_wmi, before_wmi,
                "gpu_snapshot must not invoke ACPI/WMI queries"
            );
            if let Some(pct) = snap.gpu_percent {
                assert!(pct <= 100);
            }
            if let (Some(used), Some(total)) = (snap.vram_used_mb, snap.vram_total_mb) {
                assert!(total > 0);
                assert!(used <= total.saturating_add(1024));
            }
        }

        #[cfg(not(windows))]
        assert_eq!(snap, GpuSnapshot::default());
    }
}
