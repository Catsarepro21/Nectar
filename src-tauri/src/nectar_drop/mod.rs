//! Nectar Drop — Multi-provider nearby sharing for Windows 11.
//!
//! Provider architecture:
//! 1. **Primary — External NekoDrop (`\\.\pipe\nekodrop`)**: Genuine native Apple AirDrop
//!    (AWDL + BLE) and Android sharing (Google Quick Share, Android MTA v2, Xiaomi Share,
//!    Huawei Share) via clean-room NDJSON named-pipe IPC to a separate user-installed
//!    NekoDrop service. Zero GPL-2.0 code is copied into Nectar.
//! 2. **Optional Fallback — LocalSend v2.2 HTTPS**: Hardened, fingerprint-pinned LAN
//!    sharing engine, kept disabled unless explicitly enabled by the user.
//!
//! Safety invariants:
//! - **All integrations disabled by default** (zero sockets, zero pipe connections, zero threads).
//! - **Zero driver installation, Wi-Fi driver changes, privilege elevation, or networking changes.**
//! - **Zero redundant background services or polling** (event-driven named pipe; LocalSend
//!   stays off when NekoDrop is primary unless explicitly opted in).

pub mod client;
pub mod discovery;
pub mod metrics;
pub mod nekodrop;
pub mod protocol;
pub mod security;
pub mod server;
pub mod tls;

#[cfg(test)]
mod integration_tests;
#[cfg(test)]
mod nekodrop_tests;

use crate::nectar_drop::client::send_files_to_peer;
use crate::nectar_drop::discovery::{now_ms, DiscoveryWorker, PeerRegistry};
use crate::nectar_drop::nekodrop::{
    probe_nekodrop_pipe, NekoDropBridgeStatus, NekoDropClient, NekoDropEventSink,
    NEKODROP_PIPE_PATH,
};
use crate::nectar_drop::protocol::{
    DeviceType, DiscoveredPeer, DropProviderKind, IncomingTransferPrompt, RegisterRequest,
    TransferSnapshot, TransportProtocol, DEFAULT_MULTICAST_ADDR, DEFAULT_PORT, PROTOCOL_VERSION,
};
use crate::nectar_drop::security::{
    generate_random_hex, sweep_stale_part_files, TransferLimits, TrustedDevice, TrustedDeviceStore,
};
use crate::nectar_drop::server::{
    DropHttpServer, IncomingDecision, ServerEventSink, ServerSharedState,
};
use crate::nectar_drop::tls::TlsIdentity;
use serde::{Deserialize, Serialize};
use std::collections::{HashMap, VecDeque};
use std::path::PathBuf;
use std::sync::atomic::{AtomicBool, Ordering};
use std::sync::{Arc, Mutex};
use std::thread::JoinHandle;
use std::time::Duration;
use tauri::{AppHandle, Emitter, State};

pub const EVENT_STATUS: &str = "nectar-drop://status";
pub const EVENT_PEERS: &str = "nectar-drop://peers";
pub const EVENT_INCOMING: &str = "nectar-drop://incoming";
pub const EVENT_TRANSFER: &str = "nectar-drop://transfer";

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct NectarDropConfig {
    pub alias: String,
    pub port: u16,
    pub multicast_addr: String,
    pub protocol: TransportProtocol,
    pub download_dir: String,
    pub pin: Option<String>,
    pub discovery_timeout_secs: u64,
    pub nekodrop_pipe_path: String,
    pub limits: TransferLimits,
}

impl Default for NectarDropConfig {
    fn default() -> Self {
        let host = std::env::var("COMPUTERNAME")
            .or_else(|_| std::env::var("HOSTNAME"))
            .unwrap_or_else(|_| "Nectar PC".to_string());
        let downloads = std::env::var("USERPROFILE")
            .or_else(|_| std::env::var("HOME"))
            .map(|h| PathBuf::from(h).join("Downloads").join("Nectar Drop"))
            .unwrap_or_else(|_| std::env::temp_dir().join("Nectar Drop"));

        Self {
            alias: host,
            port: DEFAULT_PORT,
            multicast_addr: DEFAULT_MULTICAST_ADDR.to_string(),
            protocol: TransportProtocol::Https,
            download_dir: downloads.to_string_lossy().to_string(),
            pin: None,
            discovery_timeout_secs: 120,
            nekodrop_pipe_path: NEKODROP_PIPE_PATH.to_string(),
            limits: TransferLimits::default(),
        }
    }
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct NectarDropStatus {
    pub enabled: bool,
    pub active_provider: Option<DropProviderKind>,
    pub nekodrop: NekoDropBridgeStatus,
    pub localsend_enabled: bool,
    pub discovering: bool,
    pub alias: String,
    pub fingerprint: String,
    pub port: u16,
    pub protocol: TransportProtocol,
    pub download_dir: String,
    pub pin_protected: bool,
    pub peer_count: usize,
    pub trusted_count: usize,
}

struct TauriEventSink {
    app: AppHandle,
    retained_transfers: Arc<Mutex<VecDeque<TransferSnapshot>>>,
    max_retained: usize,
}

impl ServerEventSink for TauriEventSink {
    fn on_peers_updated(&self, peers: Vec<DiscoveredPeer>) {
        let _ = self.app.emit(EVENT_PEERS, peers);
    }

    fn on_incoming_prompt(&self, prompt: IncomingTransferPrompt) {
        let _ = self.app.emit(EVENT_INCOMING, prompt);
    }

    fn on_transfer_updated(&self, snapshot: TransferSnapshot) {
        record_retained_transfer(
            &self.retained_transfers,
            snapshot.clone(),
            self.max_retained,
        );
        let _ = self.app.emit(EVENT_TRANSFER, snapshot);
    }
}

struct TauriNekoDropSink {
    app: AppHandle,
    retained_transfers: Arc<Mutex<VecDeque<TransferSnapshot>>>,
    max_retained: usize,
}

impl NekoDropEventSink for TauriNekoDropSink {
    fn on_bridge_status(&self, _status: NekoDropBridgeStatus) {
        let _ = self.app.emit(EVENT_STATUS, _status);
    }

    fn on_peers(&self, peers: Vec<DiscoveredPeer>) {
        let _ = self.app.emit(EVENT_PEERS, peers);
    }

    fn on_incoming_prompt(&self, prompt: IncomingTransferPrompt) {
        let _ = self.app.emit(EVENT_INCOMING, prompt);
    }

    fn on_transfer(&self, snapshot: TransferSnapshot) {
        record_retained_transfer(
            &self.retained_transfers,
            snapshot.clone(),
            self.max_retained,
        );
        let _ = self.app.emit(EVENT_TRANSFER, snapshot);
    }
}

pub(crate) fn record_retained_transfer(
    history: &Arc<Mutex<VecDeque<TransferSnapshot>>>,
    snapshot: TransferSnapshot,
    max_retained: usize,
) {
    let mut q = history.lock().unwrap();
    if let Some(pos) = q.iter().position(|t| t.session_id == snapshot.session_id) {
        q.remove(pos);
    }
    q.push_front(snapshot);
    while q.len() > max_retained {
        q.pop_back();
    }
}

pub(crate) struct OutgoingJobRegistry {
    pub cancels: Mutex<HashMap<String, Arc<AtomicBool>>>,
    pub handles: Mutex<Vec<JoinHandle<()>>>,
}

impl Default for OutgoingJobRegistry {
    fn default() -> Self {
        Self {
            cancels: Mutex::new(HashMap::new()),
            handles: Mutex::new(Vec::new()),
        }
    }
}

impl OutgoingJobRegistry {
    pub fn try_register(
        &self,
        transfer_id: &str,
        max_jobs: usize,
    ) -> Result<Arc<AtomicBool>, String> {
        self.reap_finished_handles();
        let mut map = self.cancels.lock().unwrap();
        if map.len() >= max_jobs {
            return Err(format!(
                "Maximum {} concurrent outgoing transfers reached",
                max_jobs
            ));
        }
        let flag = Arc::new(AtomicBool::new(false));
        map.insert(transfer_id.to_string(), Arc::clone(&flag));
        Ok(flag)
    }

    pub fn remove_cancel(&self, transfer_id: &str) {
        self.cancels.lock().unwrap().remove(transfer_id);
    }

    pub fn cancel_job(&self, transfer_id: &str) -> bool {
        if let Some(flag) = self.cancels.lock().unwrap().get(transfer_id) {
            flag.store(true, Ordering::SeqCst);
            true
        } else {
            false
        }
    }

    pub fn push_handle(&self, handle: JoinHandle<()>) {
        self.handles.lock().unwrap().push(handle);
    }

    pub fn active_count(&self) -> usize {
        self.cancels.lock().unwrap().len()
    }

    pub fn reap_finished_handles(&self) {
        let mut list = self.handles.lock().unwrap();
        let mut i = 0;
        while i < list.len() {
            if list[i].is_finished() {
                let h = list.swap_remove(i);
                let _ = h.join();
            } else {
                i += 1;
            }
        }
    }

    pub fn cancel_and_join_all(&self) {
        {
            let map = self.cancels.lock().unwrap();
            for flag in map.values() {
                flag.store(true, Ordering::SeqCst);
            }
        }
        let handles: Vec<_> = {
            let mut list = self.handles.lock().unwrap();
            std::mem::take(&mut *list)
        };
        for h in handles {
            let _ = h.join();
        }
        self.cancels.lock().unwrap().clear();
    }
}

pub(crate) struct OutgoingJobGuard {
    registry: Arc<OutgoingJobRegistry>,
    transfer_id: String,
}

impl OutgoingJobGuard {
    pub fn new(registry: Arc<OutgoingJobRegistry>, transfer_id: String) -> Self {
        Self {
            registry,
            transfer_id,
        }
    }
}

impl Drop for OutgoingJobGuard {
    fn drop(&mut self) {
        self.registry.remove_cancel(&self.transfer_id);
    }
}

struct ServiceInner {
    localsend_enabled: bool,
    config: NectarDropConfig,
    fingerprint: String,
    peers: Arc<Mutex<PeerRegistry>>,
    trusted: Arc<Mutex<TrustedDeviceStore>>,
    retained_transfers: Arc<Mutex<VecDeque<TransferSnapshot>>>,
    shared_server: Option<Arc<ServerSharedState>>,
    http_server: Option<DropHttpServer>,
    discovery_worker: Option<DiscoveryWorker>,
    nekodrop_client: Option<NekoDropClient>,
    outgoing_jobs: Arc<OutgoingJobRegistry>,
}

pub struct NectarDropState {
    inner: Mutex<ServiceInner>,
}

impl NectarDropState {
    pub fn new(trusted_store_path: Option<PathBuf>) -> Self {
        Self {
            inner: Mutex::new(ServiceInner {
                localsend_enabled: false,
                config: NectarDropConfig::default(),
                fingerprint: generate_random_hex(32),
                peers: Arc::new(Mutex::new(PeerRegistry::default())),
                trusted: Arc::new(Mutex::new(TrustedDeviceStore::load(trusted_store_path))),
                retained_transfers: Arc::new(Mutex::new(VecDeque::new())),
                shared_server: None,
                http_server: None,
                discovery_worker: None,
                nekodrop_client: None,
                outgoing_jobs: Arc::new(OutgoingJobRegistry::default()),
            }),
        }
    }

    pub fn status(&self) -> NectarDropStatus {
        let mut guard = self.inner.lock().unwrap();
        if let Some(worker) = guard.discovery_worker.as_ref() {
            if !worker.is_running() {
                if let Some(mut stale) = guard.discovery_worker.take() {
                    stale.stop();
                }
            }
        }
        let nekodrop_status = guard
            .nekodrop_client
            .as_ref()
            .map(|c| c.status())
            .unwrap_or_default();
        let nekodrop_active = nekodrop_status.enabled && nekodrop_status.connected;

        // Primary provider is NekoDrop when available; LocalSend is optional fallback
        let active_provider = if nekodrop_active {
            Some(DropProviderKind::NekoDrop)
        } else if guard.localsend_enabled {
            Some(DropProviderKind::LocalSend)
        } else {
            None
        };

        let discovering = nekodrop_active
            || guard
                .discovery_worker
                .as_ref()
                .map(|w| w.is_running())
                .unwrap_or(false);

        let nekodrop_peers = guard
            .nekodrop_client
            .as_ref()
            .map(|c| c.peers().len())
            .unwrap_or(0);
        let localsend_peers = {
            let t = guard.trusted.lock().unwrap();
            guard.peers.lock().unwrap().list(&t).len()
        };
        let trusted_count = guard.trusted.lock().unwrap().list().len();

        NectarDropStatus {
            enabled: nekodrop_status.enabled || guard.localsend_enabled,
            active_provider,
            nekodrop: nekodrop_status,
            localsend_enabled: guard.localsend_enabled,
            discovering,
            alias: guard.config.alias.clone(),
            fingerprint: guard.fingerprint.clone(),
            port: guard
                .http_server
                .as_ref()
                .map(|s| s.bound_port())
                .unwrap_or(guard.config.port),
            protocol: guard.config.protocol,
            download_dir: guard.config.download_dir.clone(),
            pin_protected: guard
                .config
                .pin
                .as_ref()
                .map(|p| !p.is_empty())
                .unwrap_or(false),
            peer_count: nekodrop_peers + localsend_peers,
            trusted_count,
        }
    }

    /// Explicitly enables the primary external NekoDrop provider (native AirDrop + Android).
    pub fn enable_nekodrop(&self, app: AppHandle) -> Result<NectarDropStatus, String> {
        let (pipe_path, retained, max_retained) = {
            let guard = self.inner.lock().unwrap();
            if guard.nekodrop_client.is_some() {
                drop(guard);
                return Ok(self.status());
            }
            (
                guard.config.nekodrop_pipe_path.clone(),
                Arc::clone(&guard.retained_transfers),
                guard.config.limits.max_retained_transfers,
            )
        };

        let sink: Arc<dyn NekoDropEventSink> = Arc::new(TauriNekoDropSink {
            app: app.clone(),
            retained_transfers: retained,
            max_retained,
        });
        let client = NekoDropClient::connect_windows(&pipe_path, sink)?;
        {
            let mut guard = self.inner.lock().unwrap();
            guard.nekodrop_client = Some(client);
        }

        let status = self.status();
        let _ = app.emit(EVENT_STATUS, &status);
        Ok(status)
    }

    pub fn disable_nekodrop(&self, app: Option<&AppHandle>) -> NectarDropStatus {
        let mut client = {
            let mut guard = self.inner.lock().unwrap();
            guard.nekodrop_client.take()
        };
        if let Some(ref mut c) = client {
            c.stop();
        }
        let status = self.status();
        if let Some(a) = app {
            let _ = a.emit(EVENT_STATUS, &status);
            let _ = a.emit(EVENT_PEERS, self.merged_peers());
        }
        status
    }

    /// Explicitly enables the optional LocalSend v2.2 HTTPS fallback provider.
    pub fn enable_localsend(&self, app: AppHandle) -> Result<NectarDropStatus, String> {
        let mut guard = self.inner.lock().unwrap();
        if guard.localsend_enabled {
            drop(guard);
            return Ok(self.status());
        }

        let (tls_config, fingerprint) = match guard.config.protocol {
            TransportProtocol::Https => {
                let id = TlsIdentity::generate(&guard.config.alias)?;
                (Some(id.server_config), id.fingerprint)
            }
            TransportProtocol::Http => (None, generate_random_hex(32)),
        };
        guard.fingerprint = fingerprint.clone();

        let self_info = RegisterRequest {
            alias: guard.config.alias.clone(),
            version: PROTOCOL_VERSION.to_string(),
            device_model: Some("Windows 11".to_string()),
            device_type: Some(DeviceType::Desktop),
            fingerprint,
            port: guard.config.port,
            protocol: guard.config.protocol,
            download: false,
        };

        let shared = Arc::new(ServerSharedState::new(
            self_info,
            PathBuf::from(&guard.config.download_dir),
            guard.config.pin.clone(),
            guard.config.limits.clone(),
            Arc::clone(&guard.peers),
            Arc::clone(&guard.trusted),
        ));

        let sink: Arc<dyn ServerEventSink> = Arc::new(TauriEventSink {
            app: app.clone(),
            retained_transfers: Arc::clone(&guard.retained_transfers),
            max_retained: guard.config.limits.max_retained_transfers,
        });
        let server = DropHttpServer::start(
            "0.0.0.0",
            guard.config.port,
            tls_config,
            Arc::clone(&shared),
            sink,
        )?;
        guard.shared_server = Some(shared);
        guard.http_server = Some(server);
        guard.localsend_enabled = true;
        drop(guard);

        let status = self.status();
        let _ = app.emit(EVENT_STATUS, &status);
        Ok(status)
    }

    /// Primary enable: tries external NekoDrop first (native AirDrop + Android); does NOT
    /// silently start LocalSend unless the user explicitly enables LocalSend fallback.
    pub fn enable(&self, app: AppHandle) -> Result<NectarDropStatus, String> {
        let pipe_path = self.inner.lock().unwrap().config.nekodrop_pipe_path.clone();
        if probe_nekodrop_pipe(&pipe_path).unwrap_or(false) {
            return self.enable_nekodrop(app);
        }
        Err("NekoDrop service is not running. Start NekoDrop for native AirDrop & Android sharing, or explicitly enable LocalSend fallback.".to_string())
    }

    pub fn disable_localsend(&self, app: Option<&AppHandle>) -> NectarDropStatus {
        let (mut discovery, mut server, outgoing, download_dir) = {
            let mut guard = self.inner.lock().unwrap();
            let discovery = guard.discovery_worker.take();
            let server = guard.http_server.take();
            guard.shared_server = None;
            guard.peers.lock().unwrap().clear();
            guard.localsend_enabled = false;
            (
                discovery,
                server,
                Arc::clone(&guard.outgoing_jobs),
                PathBuf::from(&guard.config.download_dir),
            )
        };

        if let Some(ref mut worker) = discovery {
            worker.stop();
        }
        outgoing.cancel_and_join_all();
        if let Some(ref mut srv) = server {
            srv.stop();
        }
        sweep_stale_part_files(&download_dir);

        let status = self.status();
        if let Some(a) = app {
            let _ = a.emit(EVENT_STATUS, &status);
            let _ = a.emit(EVENT_PEERS, self.merged_peers());
        }
        status
    }

    /// Deterministically shuts down BOTH NekoDrop IPC and LocalSend providers.
    pub fn disable(&self, app: Option<&AppHandle>) -> NectarDropStatus {
        let _ = self.disable_nekodrop(None);
        self.disable_localsend(app)
    }

    pub fn merged_peers(&self) -> Vec<DiscoveredPeer> {
        let guard = self.inner.lock().unwrap();
        let mut out = Vec::new();
        if let Some(ref nk) = guard.nekodrop_client {
            out.extend(nk.peers());
        }
        if guard.localsend_enabled {
            let t = guard.trusted.lock().unwrap();
            out.extend(guard.peers.lock().unwrap().list(&t));
        }
        out
    }

    pub fn start_discovery(&self, app: AppHandle) -> Result<NectarDropStatus, String> {
        let mut guard = self.inner.lock().unwrap();
        if let Some(ref nk) = guard.nekodrop_client {
            let _ = nk.set_panel_visible(true);
            let _ = nk.wake_discovery();
        }
        if !guard.localsend_enabled {
            drop(guard);
            let status = self.status();
            let _ = app.emit(EVENT_STATUS, &status);
            return Ok(status);
        }

        if let Some(worker) = guard.discovery_worker.as_ref() {
            if worker.is_running() {
                drop(guard);
                return Ok(self.status());
            }
            if let Some(mut finished) = guard.discovery_worker.take() {
                finished.stop();
            }
        }

        let port = guard
            .http_server
            .as_ref()
            .map(|s| s.bound_port())
            .unwrap_or(guard.config.port);
        let self_info = RegisterRequest {
            alias: guard.config.alias.clone(),
            version: PROTOCOL_VERSION.to_string(),
            device_model: Some("Windows 11".to_string()),
            device_type: Some(DeviceType::Desktop),
            fingerprint: guard.fingerprint.clone(),
            port,
            protocol: guard.config.protocol,
            download: false,
        };
        let app_peers = app.clone();
        let worker = DiscoveryWorker::start(
            self_info,
            guard.config.multicast_addr.clone(),
            guard.config.port,
            Duration::from_secs(guard.config.discovery_timeout_secs.clamp(15, 600)),
            false,
            Arc::clone(&guard.peers),
            Arc::clone(&guard.trusted),
            move |peers| {
                let _ = app_peers.emit(EVENT_PEERS, peers);
            },
            || {},
        )?;
        guard.discovery_worker = Some(worker);
        drop(guard);

        let status = self.status();
        let _ = app.emit(EVENT_STATUS, &status);
        Ok(status)
    }

    pub fn stop_discovery(&self, app: Option<&AppHandle>) -> NectarDropStatus {
        let mut worker = {
            let mut guard = self.inner.lock().unwrap();
            if let Some(ref nk) = guard.nekodrop_client {
                let _ = nk.set_panel_visible(false);
            }
            guard.discovery_worker.take()
        };
        if let Some(ref mut w) = worker {
            w.stop();
        }
        let status = self.status();
        if let Some(a) = app {
            let _ = a.emit(EVENT_STATUS, &status);
        }
        status
    }
}

impl Default for NectarDropState {
    fn default() -> Self {
        Self::new(None)
    }
}

impl Drop for NectarDropState {
    fn drop(&mut self) {
        self.disable(None);
    }
}

#[tauri::command]
pub fn nectar_drop_status(state: State<'_, NectarDropState>) -> NectarDropStatus {
    state.status()
}

#[tauri::command]
pub fn nectar_drop_probe_nekodrop(state: State<'_, NectarDropState>) -> Result<bool, String> {
    let pipe = state
        .inner
        .lock()
        .unwrap()
        .config
        .nekodrop_pipe_path
        .clone();
    probe_nekodrop_pipe(&pipe)
}

#[tauri::command]
pub fn nectar_drop_enable_nekodrop(
    app: AppHandle,
    state: State<'_, NectarDropState>,
) -> Result<NectarDropStatus, String> {
    state.enable_nekodrop(app)
}

#[tauri::command]
pub fn nectar_drop_disable_nekodrop(
    app: AppHandle,
    state: State<'_, NectarDropState>,
) -> NectarDropStatus {
    state.disable_nekodrop(Some(&app))
}

#[tauri::command]
pub fn nectar_drop_enable_localsend(
    app: AppHandle,
    state: State<'_, NectarDropState>,
) -> Result<NectarDropStatus, String> {
    state.enable_localsend(app)
}

#[tauri::command]
pub fn nectar_drop_disable_localsend(
    app: AppHandle,
    state: State<'_, NectarDropState>,
) -> NectarDropStatus {
    state.disable_localsend(Some(&app))
}

#[tauri::command]
pub fn nectar_drop_enable(
    app: AppHandle,
    state: State<'_, NectarDropState>,
) -> Result<NectarDropStatus, String> {
    state.enable(app)
}

#[tauri::command]
pub fn nectar_drop_disable(app: AppHandle, state: State<'_, NectarDropState>) -> NectarDropStatus {
    state.disable(Some(&app))
}

#[tauri::command]
pub fn nectar_drop_start_discovery(
    app: AppHandle,
    state: State<'_, NectarDropState>,
) -> Result<NectarDropStatus, String> {
    state.start_discovery(app)
}

#[tauri::command]
pub fn nectar_drop_stop_discovery(
    app: AppHandle,
    state: State<'_, NectarDropState>,
) -> NectarDropStatus {
    state.stop_discovery(Some(&app))
}

#[tauri::command]
pub fn nectar_drop_get_peers(state: State<'_, NectarDropState>) -> Vec<DiscoveredPeer> {
    state.merged_peers()
}

#[tauri::command]
pub fn nectar_drop_send_files(
    app: AppHandle,
    state: State<'_, NectarDropState>,
    peer_fingerprint: String,
    file_paths: Vec<String>,
    pin: Option<String>,
) -> Result<String, String> {
    let transfer_id = format!("nd-{}", generate_random_hex(12));

    // 1. Route to NekoDrop primary provider if peer belongs to NekoDrop
    {
        let guard = state.inner.lock().unwrap();
        if let Some(ref nk) = guard.nekodrop_client {
            if let Some(peer) = nk
                .peers()
                .into_iter()
                .find(|p| p.fingerprint == peer_fingerprint)
            {
                nk.send_files(&transfer_id, &peer, &file_paths)?;
                return Ok(transfer_id);
            }
        }
    }

    // 2. Otherwise route to optional LocalSend fallback provider
    let (self_info, peer, limits, outgoing_jobs, retained_transfers, cancel_flag) = {
        let guard = state.inner.lock().unwrap();
        if !guard.localsend_enabled {
            return Err(
                "Target device not found on NekoDrop and LocalSend fallback is disabled"
                    .to_string(),
            );
        }
        let peer = guard
            .peers
            .lock()
            .unwrap()
            .get(&peer_fingerprint)
            .ok_or_else(|| "Target device is no longer available".to_string())?;
        let port = guard
            .http_server
            .as_ref()
            .map(|s| s.bound_port())
            .unwrap_or(guard.config.port);
        let self_info = RegisterRequest {
            alias: guard.config.alias.clone(),
            version: PROTOCOL_VERSION.to_string(),
            device_model: Some("Windows 11".to_string()),
            device_type: Some(DeviceType::Desktop),
            fingerprint: guard.fingerprint.clone(),
            port,
            protocol: guard.config.protocol,
            download: false,
        };
        let cancel_flag = guard.outgoing_jobs.try_register(
            &transfer_id,
            guard.config.limits.max_concurrent_outgoing_jobs,
        )?;
        (
            self_info,
            peer,
            guard.config.limits.clone(),
            Arc::clone(&guard.outgoing_jobs),
            Arc::clone(&guard.retained_transfers),
            cancel_flag,
        )
    };

    let paths: Vec<PathBuf> = file_paths.into_iter().map(PathBuf::from).collect();
    let app_c = app.clone();
    let tid_c = transfer_id.clone();
    let jobs_c = Arc::clone(&outgoing_jobs);
    let max_retained = limits.max_retained_transfers;

    let handle = std::thread::Builder::new()
        .name("nectar-drop-sender".to_string())
        .spawn(move || {
            let _cleanup = OutgoingJobGuard::new(jobs_c, tid_c.clone());
            let _ = send_files_to_peer(
                &tid_c,
                &self_info,
                &peer,
                &paths,
                pin.as_deref(),
                &limits,
                false,
                cancel_flag,
                move |snapshot| {
                    record_retained_transfer(&retained_transfers, snapshot.clone(), max_retained);
                    let _ = app_c.emit(EVENT_TRANSFER, snapshot);
                },
            );
        })
        .map_err(|e| {
            outgoing_jobs.remove_cancel(&transfer_id);
            format!("failed to spawn sender thread: {}", e)
        })?;

    outgoing_jobs.push_handle(handle);
    Ok(transfer_id)
}

#[tauri::command]
pub fn nectar_drop_respond_incoming(
    state: State<'_, NectarDropState>,
    session_id: String,
    accepted: bool,
    accepted_file_ids: Option<Vec<String>>,
    trust_device: bool,
    auto_accept_future: bool,
) -> Result<bool, String> {
    let guard = state.inner.lock().unwrap();
    if let Some(shared) = guard.shared_server.as_ref() {
        if shared.respond_incoming(
            &session_id,
            IncomingDecision {
                accepted,
                accepted_file_ids,
                trust_device,
                auto_accept_future,
            },
        ) {
            return Ok(true);
        }
    }
    if let Some(ref nk) = guard.nekodrop_client {
        nk.answer_incoming(&session_id, accepted)?;
        return Ok(true);
    }
    Err("No active provider to respond to incoming transfer".to_string())
}

#[tauri::command]
pub fn nectar_drop_cancel_transfer(
    app: AppHandle,
    state: State<'_, NectarDropState>,
    session_id: String,
) -> Result<bool, String> {
    let guard = state.inner.lock().unwrap();
    if guard.outgoing_jobs.cancel_job(&session_id) {
        return Ok(true);
    }
    if let Some(shared) = guard.shared_server.as_ref() {
        if let Some(snap) = shared.cancel_active_session(&session_id) {
            record_retained_transfer(
                &guard.retained_transfers,
                snap.clone(),
                guard.config.limits.max_retained_transfers,
            );
            let _ = app.emit(EVENT_TRANSFER, snap);
            return Ok(true);
        }
    }
    if let Some(ref nk) = guard.nekodrop_client {
        let _ = nk.cancel_transfer(&session_id);
        return Ok(true);
    }
    Ok(false)
}

#[tauri::command]
pub fn nectar_drop_list_trusted(state: State<'_, NectarDropState>) -> Vec<TrustedDevice> {
    let guard = state.inner.lock().unwrap();
    let devices = guard.trusted.lock().unwrap().list();
    devices
}

#[tauri::command]
pub fn nectar_drop_trust_device(
    state: State<'_, NectarDropState>,
    fingerprint: String,
    alias: String,
    device_model: Option<String>,
    _auto_accept: bool,
) -> Result<Vec<TrustedDevice>, String> {
    let guard = state.inner.lock().unwrap();
    let mut t = guard.trusted.lock().unwrap();
    t.upsert(TrustedDevice {
        fingerprint,
        alias,
        device_model,
        auto_accept: false,
        added_at_ms: now_ms(),
    })?;
    Ok(t.list())
}

#[tauri::command]
pub fn nectar_drop_untrust_device(
    state: State<'_, NectarDropState>,
    fingerprint: String,
) -> Result<Vec<TrustedDevice>, String> {
    let guard = state.inner.lock().unwrap();
    let mut t = guard.trusted.lock().unwrap();
    t.remove(&fingerprint)?;
    Ok(t.list())
}

#[tauri::command]
pub fn nectar_drop_set_config(
    state: State<'_, NectarDropState>,
    alias: Option<String>,
    download_dir: Option<String>,
    pin: Option<String>,
) -> Result<NectarDropStatus, String> {
    {
        let mut guard = state.inner.lock().unwrap();
        if let Some(a) = alias {
            guard.config.alias = discovery::sanitize_alias(&a);
        }
        if let Some(dir) = download_dir {
            guard.config.download_dir = dir;
        }
        guard.config.pin = pin.filter(|p| !p.trim().is_empty());

        if let Some(shared) = guard.shared_server.as_ref() {
            shared.self_info.lock().unwrap().alias = guard.config.alias.clone();
            *shared.download_dir.lock().unwrap() = PathBuf::from(&guard.config.download_dir);
            *shared.pin.lock().unwrap() = guard.config.pin.clone();
        }
    }
    Ok(state.status())
}
