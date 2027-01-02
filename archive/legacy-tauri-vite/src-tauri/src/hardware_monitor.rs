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

#[derive(Debug, Clone, Default)]
pub struct GpuTelemetry {
    pub gpu_name: Option<String>,
    pub gpu_percent: Option<u32>,
    pub vram_used_mb: Option<u64>,
    pub vram_total_mb: Option<u64>,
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

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
enum AcpiQueryError {
    /// Permanent unsupported / access denied / no valid sensors.
    Unsupported,
    /// Transient COM/RPC failure — drop connection and retry once.
    Transient,
}

fn query_acpi_with_retry<C, ConnectFn, QueryFn>(
    conn: &mut Option<C>,
    unsupported: &mut bool,
    connect: &mut ConnectFn,
    query: &mut QueryFn,
) -> Option<f32>
where
    ConnectFn: FnMut() -> Result<C, AcpiQueryError>,
    QueryFn: FnMut(&C) -> Result<Option<f32>, AcpiQueryError>,
{
    for attempt in 0..2 {
        if conn.is_none() {
            match connect() {
                Ok(c) => *conn = Some(c),
                Err(AcpiQueryError::Unsupported) => {
                    *unsupported = true;
                    return None;
                }
                Err(AcpiQueryError::Transient) => {
                    if attempt == 0 {
                        continue;
                    }
                    return None;
                }
            }
        }

        let Some(active_conn) = conn.as_ref() else {
            return None;
        };

        match query(active_conn) {
            Ok(Some(temp)) => return Some(temp),
            Ok(None) | Err(AcpiQueryError::Unsupported) => {
                *unsupported = true;
                *conn = None;
                return None;
            }
            Err(AcpiQueryError::Transient) => {
                *conn = None;
                if attempt == 0 {
                    continue;
                }
                return None;
            }
        }
    }
    None
}

struct AcpiWorkerClient {
    tx: Option<std::sync::mpsc::Sender<std::sync::mpsc::Sender<Option<f32>>>>,
    unsupported: std::sync::Arc<std::sync::atomic::AtomicBool>,
}

impl AcpiWorkerClient {
    fn spawn<C, ConnectFn, QueryFn>(mut connect: ConnectFn, mut query: QueryFn) -> Self
    where
        ConnectFn: FnMut() -> Result<C, AcpiQueryError> + Send + 'static,
        QueryFn: FnMut(&C) -> Result<Option<f32>, AcpiQueryError> + Send + 'static,
    {
        use std::sync::atomic::{AtomicBool, Ordering};
        use std::sync::{mpsc, Arc};

        let (tx, rx) = mpsc::channel::<mpsc::Sender<Option<f32>>>();
        let unsupported = Arc::new(AtomicBool::new(false));
        let worker_unsupported = Arc::clone(&unsupported);

        let spawned = std::thread::Builder::new()
            .name("nectar-acpi-wmi".into())
            .spawn(move || {
                let mut conn: Option<C> = None;
                let mut is_unsupported = false;

                while let Ok(reply) = rx.recv() {
                    let temp = if is_unsupported {
                        None
                    } else {
                        let res = query_acpi_with_retry(
                            &mut conn,
                            &mut is_unsupported,
                            &mut connect,
                            &mut query,
                        );
                        if is_unsupported {
                            worker_unsupported.store(true, Ordering::Release);
                        }
                        res
                    };
                    let _ = reply.send(temp);
                }
            });

        Self {
            tx: spawned.ok().map(|_| tx),
            unsupported,
        }
    }

    fn read(&self) -> Option<f32> {
        use std::sync::atomic::Ordering;

        if self.unsupported.load(Ordering::Acquire) {
            return None;
        }
        let tx = self.tx.as_ref()?;
        let (reply_tx, reply_rx) = std::sync::mpsc::channel();
        tx.send(reply_tx).ok()?;
        reply_rx.recv().ok().flatten()
    }
}

#[cfg(windows)]
mod imp {
    use super::{
        acpi_tenths_kelvin_to_c, AcpiQueryError, AcpiWorkerClient, GpuTelemetry, HardwareTelemetry,
    };
    use std::cell::RefCell;
    use std::ffi::{c_char, c_void};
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

    fn classify_wmi_error(err: &wmi::WMIError) -> AcpiQueryError {
        const WBEM_E_NOT_FOUND: i32 = 0x8004_1002u32 as i32;
        const WBEM_E_ACCESS_DENIED: i32 = 0x8004_1003u32 as i32;
        const WBEM_E_NOT_SUPPORTED: i32 = 0x8004_100Cu32 as i32;
        const WBEM_E_INVALID_NAMESPACE: i32 = 0x8004_100Eu32 as i32;
        const WBEM_E_INVALID_CLASS: i32 = 0x8004_1010u32 as i32;
        const WBEM_E_PROVIDER_LOAD_FAILURE: i32 = 0x8004_1013u32 as i32;
        const WBEM_E_INVALID_QUERY: i32 = 0x8004_1017u32 as i32;
        const E_NOTIMPL: i32 = 0x8000_4001u32 as i32;
        const E_ACCESSDENIED: i32 = 0x8007_0005u32 as i32;

        match err {
            wmi::WMIError::ResultEmpty => AcpiQueryError::Unsupported,
            wmi::WMIError::HResultError { hres }
                if matches!(
                    *hres,
                    WBEM_E_NOT_FOUND
                        | WBEM_E_ACCESS_DENIED
                        | WBEM_E_NOT_SUPPORTED
                        | WBEM_E_INVALID_NAMESPACE
                        | WBEM_E_INVALID_CLASS
                        | WBEM_E_PROVIDER_LOAD_FAILURE
                        | WBEM_E_INVALID_QUERY
                        | E_NOTIMPL
                        | E_ACCESSDENIED
                ) =>
            {
                AcpiQueryError::Unsupported
            }
            _ => AcpiQueryError::Transient,
        }
    }

    static ACPI_WORKER: OnceLock<AcpiWorkerClient> = OnceLock::new();

    fn read_acpi_cpu_temp() -> Option<f32> {
        #[derive(serde::Deserialize)]
        #[serde(rename_all = "PascalCase")]
        struct ThermalZone {
            current_temperature: u32,
        }

        thread_local! {
            static WORKER_COM: RefCell<Option<wmi::COMLibrary>> = const { RefCell::new(None) };
        }

        let worker = ACPI_WORKER.get_or_init(|| {
            AcpiWorkerClient::spawn(
                || {
                    let com = WORKER_COM.with(|cell| {
                        let mut slot = cell.borrow_mut();
                        if let Some(existing) = *slot {
                            return Ok(existing);
                        }
                        let initialized =
                            wmi::COMLibrary::without_security().map_err(|e| classify_wmi_error(&e))?;
                        *slot = Some(initialized);
                        Ok(initialized)
                    })?;
                    wmi::WMIConnection::with_namespace_path("ROOT\\WMI", com)
                        .map_err(|e| classify_wmi_error(&e))
                },
                |conn| {
                    let zones: Vec<ThermalZone> = conn
                        .raw_query("SELECT CurrentTemperature FROM MSAcpi_ThermalZoneTemperature")
                        .map_err(|e| classify_wmi_error(&e))?;
                    Ok(zones
                        .into_iter()
                        .filter_map(|z| acpi_tenths_kelvin_to_c(z.current_temperature))
                        .max_by(|a, b| a.partial_cmp(b).unwrap_or(std::cmp::Ordering::Equal)))
                },
            )
        });

        worker.read()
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

    pub fn sample_gpu() -> GpuTelemetry {
        let mut gpu = GpuTelemetry::default();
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
                                gpu.gpu_name = Some(clean.to_string());
                            }
                        }
                    }
                }
                let mut util = NvmlUtilization::default();
                if (api.get_util)(dev, &mut util) == 0 {
                    gpu.gpu_percent = Some(util.gpu.min(100));
                }
                let mut mem = NvmlMemory::default();
                if (api.get_mem)(dev, &mut mem) == 0 && mem.total > 0 {
                    gpu.vram_used_mb = Some(mem.used / (1024 * 1024));
                    gpu.vram_total_mb = Some(mem.total / (1024 * 1024));
                }
            }
        }
        gpu
    }

    pub fn sample() -> HardwareTelemetry {
        let cpu_percent = crate::commands::get_cpu_usage().unwrap_or(0);
        let (ram_percent, ram_used_mb, ram_total_mb) = read_ram_mb();
        let disk_free_gb = crate::commands::get_disk_space().unwrap_or(0);
        let (net_up_bps, net_down_bps) = crate::commands::get_network_speed().unwrap_or((0, 0));
        let cpu_temp_c = read_acpi_cpu_temp();

        let gpu = sample_gpu();
        let mut gpu_temp_c = None;
        let mut gpu_power_w = None;

        if let Some(api) = nvml() {
            let dev = api.device as *mut c_void;
            unsafe {
                let mut temp: u32 = 0;
                if (api.get_temp)(dev, 0, &mut temp) == 0 {
                    gpu_temp_c = Some(temp);
                }
                if let Some(get_power) = api.get_power {
                    let mut mw: u32 = 0;
                    if get_power(dev, &mut mw) == 0 {
                        gpu_power_w = Some(((mw as f32 / 1000.0) * 10.0).round() / 10.0);
                    }
                }
            }
        }

        HardwareTelemetry {
            cpu_percent,
            cpu_temp_c,
            ram_percent,
            ram_used_mb,
            ram_total_mb,
            gpu_name: gpu.gpu_name,
            gpu_percent: gpu.gpu_percent,
            gpu_temp_c,
            gpu_power_w,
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
    use super::{GpuTelemetry, HardwareTelemetry};
    pub fn sample_gpu() -> GpuTelemetry {
        GpuTelemetry::default()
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

pub fn adaptive_utilization() -> (Option<u32>, Option<u32>) {
    #[cfg(windows)]
    { imp::utilization() }
    #[cfg(not(windows))]
    { (None, None) }
}

/// Samples NVML GPU fields only, skipping WMI, disk, and network queries.
pub fn sample_gpu_telemetry() -> GpuTelemetry {
    imp::sample_gpu()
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
    use std::sync::atomic::{AtomicUsize, Ordering};
    use std::sync::Arc;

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
    fn acpi_worker_initializes_once_and_reuses_connection() {
        let connects = Arc::new(AtomicUsize::new(0));
        let queries = Arc::new(AtomicUsize::new(0));
        let c = Arc::clone(&connects);
        let q = Arc::clone(&queries);

        let worker = AcpiWorkerClient::spawn(
            move || {
                let id = c.fetch_add(1, Ordering::SeqCst) + 1;
                Ok(id)
            },
            move |conn_id| {
                let n = q.fetch_add(1, Ordering::SeqCst);
                assert_eq!(*conn_id, 1);
                Ok(Some(50.0 + n as f32))
            },
        );

        for i in 0..50 {
            assert_eq!(worker.read(), Some(50.0 + i as f32));
        }
        assert_eq!(connects.load(Ordering::SeqCst), 1);
        assert_eq!(queries.load(Ordering::SeqCst), 50);
    }

    #[test]
    fn acpi_worker_caches_unsupported_error() {
        let connects = Arc::new(AtomicUsize::new(0));
        let queries = Arc::new(AtomicUsize::new(0));
        let c = Arc::clone(&connects);
        let q = Arc::clone(&queries);

        let worker = AcpiWorkerClient::spawn(
            move || {
                c.fetch_add(1, Ordering::SeqCst);
                Ok(())
            },
            move |_| {
                q.fetch_add(1, Ordering::SeqCst);
                Err(AcpiQueryError::Unsupported)
            },
        );

        assert_eq!(worker.read(), None);
        assert_eq!(worker.read(), None);
        assert_eq!(worker.read(), None);
        assert_eq!(connects.load(Ordering::SeqCst), 1);
        assert_eq!(queries.load(Ordering::SeqCst), 1);
    }

    #[test]
    fn acpi_worker_caches_empty_sensor_response() {
        let connects = Arc::new(AtomicUsize::new(0));
        let queries = Arc::new(AtomicUsize::new(0));
        let c = Arc::clone(&connects);
        let q = Arc::clone(&queries);

        let worker = AcpiWorkerClient::spawn(
            move || {
                c.fetch_add(1, Ordering::SeqCst);
                Ok(())
            },
            move |_| {
                q.fetch_add(1, Ordering::SeqCst);
                Ok(None)
            },
        );

        assert_eq!(worker.read(), None);
        assert_eq!(worker.read(), None);
        assert_eq!(connects.load(Ordering::SeqCst), 1);
        assert_eq!(queries.load(Ordering::SeqCst), 1);
    }

    #[test]
    fn acpi_worker_retries_once_on_transient_error() {
        let connects = Arc::new(AtomicUsize::new(0));
        let queries = Arc::new(AtomicUsize::new(0));
        let c = Arc::clone(&connects);
        let q = Arc::clone(&queries);

        let worker = AcpiWorkerClient::spawn(
            move || {
                let id = c.fetch_add(1, Ordering::SeqCst) + 1;
                Ok(id)
            },
            move |conn_id| {
                let attempt = q.fetch_add(1, Ordering::SeqCst);
                match attempt {
                    // First poll succeeds on conn 1
                    0 => Ok(Some(48.0)),
                    // Second poll hits a transient error on conn 1, triggering reconnect to conn 2
                    1 => {
                        assert_eq!(*conn_id, 1);
                        Err(AcpiQueryError::Transient)
                    }
                    // Single retry succeeds on conn 2
                    2 => {
                        assert_eq!(*conn_id, 2);
                        Ok(Some(49.5))
                    }
                    // Third poll fails transiently twice -> returns None without looping forever
                    3 | 4 => Err(AcpiQueryError::Transient),
                    // Fourth poll can still recover
                    _ => Ok(Some(50.5)),
                }
            },
        );

        assert_eq!(worker.read(), Some(48.0));
        assert_eq!(worker.read(), Some(49.5));
        assert_eq!(connects.load(Ordering::SeqCst), 2);
        assert_eq!(queries.load(Ordering::SeqCst), 3);

        // Two consecutive transient failures return None after a single retry
        assert_eq!(worker.read(), None);
        assert_eq!(connects.load(Ordering::SeqCst), 3);
        assert_eq!(queries.load(Ordering::SeqCst), 5);

        // Not permanently cached as unsupported — next poll recovers
        assert_eq!(worker.read(), Some(50.5));
        assert_eq!(connects.load(Ordering::SeqCst), 4);
    }
}
