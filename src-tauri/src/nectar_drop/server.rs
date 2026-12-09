//! Bounded, streaming HTTPS/HTTP LocalSend v2.2 receiver server.
//!
//! Security & reliability guarantees:
//! - **LocalSend-compatible HTTPS**: wraps incoming connections in `rustls::ServerConnection`
//!   with self-signed certificate whose SHA-256 DER hash is our advertised `fingerprint`.
//! - **Never auto-accepts unauthenticated fingerprints**: passes `PeerAuthState::Unauthenticated`
//!   (since LocalSend v2.2 does not perform mutual-TLS client-cert auth) into
//!   `TrustedDeviceStore::can_auto_accept()`, guaranteeing explicit user approval.
//! - **Bounded connections, workers, streams, and pending prompts**: enforces
//!   `max_concurrent_connections`, `max_concurrent_streams`, and `MAX_PENDING_DECISIONS`
//!   BEFORE spawning worker threads, and joins EVERY worker deterministically on `stop()`.
//! - **Race-free atomic file finalization + RAII `.part` cleanup**: uses `PartFileGuard` and
//!   `atomic_finalize_without_overwrite` so incomplete transfers never leak `.part` files and
//!   concurrent collisions never overwrite existing files.
//! - **Official LocalSend compatibility**: supports `Content-Length` and `Transfer-Encoding: chunked`
//!   on JSON and binary uploads, `GET /info`, `POST /register`, `POST /prepare-upload`,
//!   `POST /upload`, and `POST /cancel`.

use crate::nectar_drop::discovery::{now_ms, sanitize_alias, PeerRegistry};
use crate::nectar_drop::metrics::TransferMetrics;
use crate::nectar_drop::protocol::{
    DeviceType, DiscoveredPeer, DropProviderKind, FileMetadata, FileTransferProgress,
    IncomingTransferPrompt, InfoResponse, PrepareUploadRequest, PrepareUploadResponse,
    RegisterRequest, ShareProtocol, TransferDirection, TransferSnapshot, TransferStatus,
    DEFAULT_PORT, PROTOCOL_VERSION,
};
use crate::nectar_drop::security::{
    atomic_finalize_without_overwrite, constant_time_eq, generate_random_hex,
    sweep_stale_part_files, validate_filename, IpRateLimiter, PartFileGuard, Sha256,
    TransferLimits, TrustedDeviceStore,
};
use crate::nectar_drop::tls::PeerAuthState;
use rustls::{ServerConfig, ServerConnection, StreamOwned};
use std::collections::HashMap;
use std::io::{self, BufWriter, Read, Write};
use std::net::{IpAddr, SocketAddr, TcpListener, TcpStream};
use std::path::PathBuf;
use std::sync::atomic::{AtomicBool, AtomicUsize, Ordering};
use std::sync::{mpsc, Arc, Mutex};
use std::thread::{self, JoinHandle};
use std::time::{Duration, Instant};

const MAX_PENDING_DECISIONS: usize = 4;
const SOCKET_POLL_TIMEOUT: Duration = Duration::from_millis(200);
const REQUEST_IDLE_TIMEOUT: Duration = Duration::from_secs(30);

#[derive(Debug, Clone)]
pub struct IncomingDecision {
    pub accepted: bool,
    pub accepted_file_ids: Option<Vec<String>>,
    pub trust_device: bool,
    /// Ignored for unauthenticated LocalSend v2.2 peers (retained only for future mTLS).
    pub auto_accept_future: bool,
}

pub trait ServerEventSink: Send + Sync + 'static {
    fn on_peers_updated(&self, peers: Vec<DiscoveredPeer>);
    fn on_incoming_prompt(&self, prompt: IncomingTransferPrompt);
    fn on_transfer_updated(&self, snapshot: TransferSnapshot);
}

struct ActiveReceiveSession {
    session_id: String,
    peer_ip: IpAddr,
    peer_alias: String,
    peer_fingerprint: String,
    peer_device_type: DeviceType,
    peer_device_model: Option<String>,
    file_tokens: HashMap<String, String>,
    files_meta: HashMap<String, FileMetadata>,
    progress: HashMap<String, FileTransferProgress>,
    total_bytes: u64,
    started_at_ms: u64,
    cancelled: Arc<AtomicBool>,
    metrics: TransferMetrics,
}

impl ActiveReceiveSession {
    fn to_snapshot(&self, status: TransferStatus, error: Option<String>) -> TransferSnapshot {
        let mut files: Vec<FileTransferProgress> = self.progress.values().cloned().collect();
        files.sort_by(|a, b| a.file_name.cmp(&b.file_name));
        let transferred_bytes: u64 = files.iter().map(|f| f.transferred_bytes).sum();
        let bps = self.metrics.bytes_per_second();
        let eta = self
            .metrics
            .eta_seconds(transferred_bytes, self.total_bytes);
        TransferSnapshot {
            session_id: self.session_id.clone(),
            remote_session_id: Some(self.session_id.clone()),
            direction: TransferDirection::Receive,
            peer_alias: self.peer_alias.clone(),
            peer_fingerprint: self.peer_fingerprint.clone(),
            peer_device_type: self.peer_device_type,
            peer_device_model: self.peer_device_model.clone(),
            status,
            files,
            total_bytes: self.total_bytes,
            transferred_bytes,
            bytes_per_second: bps,
            eta_seconds: eta,
            started_at_ms: self.started_at_ms,
            error,
            provider: DropProviderKind::LocalSend,
            share_protocol: ShareProtocol::LocalSend,
        }
    }
}

pub struct ServerSharedState {
    pub self_info: Mutex<RegisterRequest>,
    pub download_dir: Mutex<PathBuf>,
    pub pin: Mutex<Option<String>>,
    pub limits: TransferLimits,
    pub peers: Arc<Mutex<PeerRegistry>>,
    pub trusted: Arc<Mutex<TrustedDeviceStore>>,
    pub rate_limiter: Mutex<IpRateLimiter>,
    active_session: Mutex<Option<ActiveReceiveSession>>,
    pending_decisions: Mutex<HashMap<String, mpsc::Sender<IncomingDecision>>>,
    active_connections: AtomicUsize,
    active_streams: AtomicUsize,
}

impl ServerSharedState {
    pub fn new(
        self_info: RegisterRequest,
        download_dir: PathBuf,
        pin: Option<String>,
        limits: TransferLimits,
        peers: Arc<Mutex<PeerRegistry>>,
        trusted: Arc<Mutex<TrustedDeviceStore>>,
    ) -> Self {
        Self {
            self_info: Mutex::new(self_info),
            download_dir: Mutex::new(download_dir),
            pin: Mutex::new(pin),
            limits,
            peers,
            trusted,
            rate_limiter: Mutex::new(IpRateLimiter::new(Duration::from_secs(60), 20, 256)),
            active_session: Mutex::new(None),
            pending_decisions: Mutex::new(HashMap::new()),
            active_connections: AtomicUsize::new(0),
            active_streams: AtomicUsize::new(0),
        }
    }

    pub fn respond_incoming(&self, session_id: &str, decision: IncomingDecision) -> bool {
        let tx = {
            let mut map = self.pending_decisions.lock().unwrap();
            map.remove(session_id)
        };
        if let Some(sender) = tx {
            sender.send(decision).is_ok()
        } else {
            false
        }
    }

    pub fn cancel_active_session(&self, session_id: &str) -> Option<TransferSnapshot> {
        let _ = self.respond_incoming(
            session_id,
            IncomingDecision {
                accepted: false,
                accepted_file_ids: None,
                trust_device: false,
                auto_accept_future: false,
            },
        );
        let mut guard = self.active_session.lock().unwrap();
        if let Some(sess) = guard.as_mut() {
            if sess.session_id == session_id {
                sess.cancelled.store(true, Ordering::SeqCst);
                for f in sess.progress.values_mut() {
                    if f.status != TransferStatus::Completed {
                        f.status = TransferStatus::Cancelled;
                    }
                }
                let snap = sess.to_snapshot(TransferStatus::Cancelled, None);
                *guard = None;
                return Some(snap);
            }
        }
        None
    }

    /// Cancels every pending incoming prompt and active session (called during deterministic shutdown).
    pub fn cancel_all(&self) {
        let senders: Vec<_> = {
            let mut map = self.pending_decisions.lock().unwrap();
            map.drain().map(|(_, tx)| tx).collect()
        };
        for tx in senders {
            let _ = tx.send(IncomingDecision {
                accepted: false,
                accepted_file_ids: None,
                trust_device: false,
                auto_accept_future: false,
            });
        }
        let mut guard = self.active_session.lock().unwrap();
        if let Some(sess) = guard.as_mut() {
            sess.cancelled.store(true, Ordering::SeqCst);
        }
        *guard = None;
    }

    pub fn active_connection_count(&self) -> usize {
        self.active_connections.load(Ordering::SeqCst)
    }
}

pub struct DropHttpServer {
    stop_flag: Arc<AtomicBool>,
    bound_addr: SocketAddr,
    shared: Arc<ServerSharedState>,
    accept_handle: Option<JoinHandle<()>>,
    worker_handles: Arc<Mutex<Vec<JoinHandle<()>>>>,
}

impl DropHttpServer {
    /// Starts the receiver server on `bind_addr`. When `tls_config` is `Some`, serves HTTPS.
    pub fn start(
        bind_host: &str,
        bind_port: u16,
        tls_config: Option<Arc<ServerConfig>>,
        shared: Arc<ServerSharedState>,
        sink: Arc<dyn ServerEventSink>,
    ) -> Result<Self, String> {
        let listener = TcpListener::bind((bind_host, bind_port)).map_err(|e| {
            format!(
                "failed to bind LocalSend server on {}:{}: {}",
                bind_host, bind_port, e
            )
        })?;
        let bound_addr = listener
            .local_addr()
            .map_err(|e| format!("failed to read bound addr: {}", e))?;
        listener
            .set_nonblocking(true)
            .map_err(|e| format!("failed to set nonblocking listener: {}", e))?;

        let stop_flag = Arc::new(AtomicBool::new(false));
        let stop_clone = Arc::clone(&stop_flag);
        let shared_clone = Arc::clone(&shared);
        let worker_handles: Arc<Mutex<Vec<JoinHandle<()>>>> = Arc::new(Mutex::new(Vec::new()));
        let workers_clone = Arc::clone(&worker_handles);

        let accept_handle = thread::Builder::new()
            .name("nectar-drop-accept".to_string())
            .spawn(move || {
                while !stop_clone.load(Ordering::Relaxed) {
                    // Reap completed worker threads so handle list stays bounded
                    {
                        let mut list = workers_clone.lock().unwrap();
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

                    match listener.accept() {
                        Ok((stream, peer_addr)) => {
                            // Strictly enforce bounded concurrent connections BEFORE spawning a thread
                            let prev = shared_clone
                                .active_connections
                                .fetch_add(1, Ordering::SeqCst);
                            if prev >= shared_clone.limits.max_concurrent_connections {
                                shared_clone
                                    .active_connections
                                    .fetch_sub(1, Ordering::SeqCst);
                                drop(stream);
                                continue;
                            }

                            let shared_c = Arc::clone(&shared_clone);
                            let sink_c = Arc::clone(&sink);
                            let stop_c = Arc::clone(&stop_clone);
                            let tls_c = tls_config.clone();

                            match thread::Builder::new()
                                .name("nectar-drop-conn".to_string())
                                .spawn(move || {
                                    struct ConnGuard(Arc<ServerSharedState>);
                                    impl Drop for ConnGuard {
                                        fn drop(&mut self) {
                                            self.0
                                                .active_connections
                                                .fetch_sub(1, Ordering::SeqCst);
                                        }
                                    }
                                    let _conn_guard = ConnGuard(Arc::clone(&shared_c));
                                    handle_connection(
                                        stream, peer_addr, tls_c, shared_c, sink_c, stop_c,
                                    );
                                }) {
                                Ok(h) => {
                                    workers_clone.lock().unwrap().push(h);
                                }
                                Err(_) => {
                                    shared_clone
                                        .active_connections
                                        .fetch_sub(1, Ordering::SeqCst);
                                }
                            }
                        }
                        Err(e) if e.kind() == io::ErrorKind::WouldBlock => {
                            thread::sleep(Duration::from_millis(20));
                        }
                        Err(_) => {
                            thread::sleep(Duration::from_millis(50));
                        }
                    }
                }
            })
            .map_err(|e| format!("failed to spawn server accept thread: {}", e))?;

        Ok(Self {
            stop_flag,
            bound_addr,
            shared,
            accept_handle: Some(accept_handle),
            worker_handles,
        })
    }

    pub fn bound_port(&self) -> u16 {
        self.bound_addr.port()
    }

    /// Deterministically shuts down the accept loop, cancels all active transfers,
    /// joins EVERY worker thread, and cleans up any `.part` files.
    pub fn stop(&mut self) {
        self.stop_flag.store(true, Ordering::SeqCst);
        self.shared.cancel_all();

        if let Some(h) = self.accept_handle.take() {
            let _ = h.join();
        }
        let handles: Vec<_> = {
            let mut list = self.worker_handles.lock().unwrap();
            std::mem::take(&mut *list)
        };
        for h in handles {
            let _ = h.join();
        }
        let dir = self.shared.download_dir.lock().unwrap().clone();
        sweep_stale_part_files(&dir);
    }
}

impl Drop for DropHttpServer {
    fn drop(&mut self) {
        self.stop();
    }
}

enum ServerStream {
    Plain(TcpStream),
    Tls(Box<StreamOwned<ServerConnection, TcpStream>>),
}

impl Read for ServerStream {
    fn read(&mut self, buf: &mut [u8]) -> io::Result<usize> {
        match self {
            Self::Plain(s) => s.read(buf),
            Self::Tls(s) => s.read(buf),
        }
    }
}

impl Write for ServerStream {
    fn write(&mut self, buf: &[u8]) -> io::Result<usize> {
        match self {
            Self::Plain(s) => s.write(buf),
            Self::Tls(s) => s.write(buf),
        }
    }

    fn flush(&mut self) -> io::Result<()> {
        match self {
            Self::Plain(s) => s.flush(),
            Self::Tls(s) => s.flush(),
        }
    }
}

struct ParsedHttpHead {
    method: String,
    path: String,
    query: HashMap<String, String>,
    content_length: Option<u64>,
    is_chunked: bool,
    leftover: Vec<u8>,
}

fn handle_connection(
    tcp: TcpStream,
    peer_addr: SocketAddr,
    tls_config: Option<Arc<ServerConfig>>,
    shared: Arc<ServerSharedState>,
    sink: Arc<dyn ServerEventSink>,
    stop_flag: Arc<AtomicBool>,
) {
    let _ = tcp.set_read_timeout(Some(SOCKET_POLL_TIMEOUT));
    let _ = tcp.set_write_timeout(Some(SOCKET_POLL_TIMEOUT));

    let mut stream = match tls_config {
        Some(cfg) => {
            let Ok(conn) = ServerConnection::new(cfg) else {
                return;
            };
            let mut tls = StreamOwned::new(conn, tcp);
            let deadline = Instant::now() + Duration::from_secs(5);
            loop {
                if stop_flag.load(Ordering::Relaxed) || Instant::now() >= deadline {
                    return;
                }
                match tls.conn.complete_io(&mut tls.sock) {
                    Ok(_) => break,
                    Err(e)
                        if e.kind() == io::ErrorKind::WouldBlock
                            || e.kind() == io::ErrorKind::TimedOut =>
                    {
                        continue;
                    }
                    Err(_) => return,
                }
            }
            ServerStream::Tls(Box::new(tls))
        }
        None => ServerStream::Plain(tcp),
    };

    // Standard LocalSend v2.2 does not authenticate senders via mutual-TLS client certs.
    let peer_auth = PeerAuthState::Unauthenticated;

    let head = match read_http_head(&mut stream, shared.limits.max_header_bytes, &stop_flag) {
        Ok(h) => h,
        Err(HttpReadError::HeaderTooLarge) => {
            let _ = write_json_response(
                &mut stream,
                431,
                "Request Header Fields Too Large",
                r#"{"message":"Headers too large"}"#,
            );
            return;
        }
        Err(HttpReadError::ShuttingDown) => return,
        Err(HttpReadError::Malformed) => {
            let _ = write_json_response(
                &mut stream,
                400,
                "Bad Request",
                r#"{"message":"Malformed HTTP request"}"#,
            );
            return;
        }
    };

    match (head.method.as_str(), head.path.as_str()) {
        ("GET", "/api/localsend/v2/info") => {
            let info = {
                let s = shared.self_info.lock().unwrap();
                InfoResponse {
                    alias: s.alias.clone(),
                    version: PROTOCOL_VERSION.to_string(),
                    device_model: s.device_model.clone(),
                    device_type: s.device_type,
                    fingerprint: s.fingerprint.clone(),
                    download: s.download,
                }
            };
            let body = serde_json::to_string(&info).unwrap_or_else(|_| "{}".to_string());
            let _ = write_json_response(&mut stream, 200, "OK", &body);
        }

        ("POST", "/api/localsend/v2/register") => {
            let body = match read_bounded_body(
                &mut stream,
                &head,
                shared.limits.max_metadata_bytes,
                &stop_flag,
            ) {
                Ok(b) => b,
                Err(_) => {
                    let _ = write_json_response(
                        &mut stream,
                        413,
                        "Payload Too Large",
                        r#"{"message":"Metadata body too large"}"#,
                    );
                    return;
                }
            };
            let req: RegisterRequest = match serde_json::from_slice(&body) {
                Ok(r) => r,
                Err(_) => {
                    let _ = write_json_response(
                        &mut stream,
                        400,
                        "Bad Request",
                        r#"{"message":"Invalid register body"}"#,
                    );
                    return;
                }
            };
            let self_info = shared.self_info.lock().unwrap().clone();
            let peer = DiscoveredPeer {
                fingerprint: req.fingerprint.clone(),
                alias: sanitize_alias(&req.alias),
                version: req.version,
                device_model: req.device_model,
                device_type: req.device_type.unwrap_or(DeviceType::Desktop).normalized(),
                ip: peer_addr.ip().to_string(),
                port: if req.port == 0 {
                    DEFAULT_PORT
                } else {
                    req.port
                },
                protocol: req.protocol,
                download: req.download,
                trusted: false,
                last_seen_ms: now_ms(),
                provider: DropProviderKind::LocalSend,
                share_protocol: ShareProtocol::LocalSend,
            };
            let updated_list = {
                let t_guard = shared.trusted.lock().unwrap();
                let mut p_guard = shared.peers.lock().unwrap();
                if p_guard.upsert(peer, &self_info.fingerprint, &t_guard) {
                    Some(p_guard.list(&t_guard))
                } else {
                    None
                }
            };
            if let Some(list) = updated_list {
                sink.on_peers_updated(list);
            }
            let resp = InfoResponse {
                alias: self_info.alias,
                version: PROTOCOL_VERSION.to_string(),
                device_model: self_info.device_model,
                device_type: self_info.device_type,
                fingerprint: self_info.fingerprint,
                download: self_info.download,
            };
            let json = serde_json::to_string(&resp).unwrap_or_else(|_| "{}".to_string());
            let _ = write_json_response(&mut stream, 200, "OK", &json);
        }

        ("POST", "/api/localsend/v2/prepare-upload") => {
            handle_prepare_upload(
                &mut stream,
                &head,
                peer_addr.ip(),
                &peer_auth,
                &shared,
                &sink,
                &stop_flag,
            );
        }

        ("POST", "/api/localsend/v2/upload") => {
            handle_upload(
                &mut stream,
                &head,
                peer_addr.ip(),
                &shared,
                &sink,
                &stop_flag,
            );
        }

        ("POST", "/api/localsend/v2/cancel") => {
            let session_id = head.query.get("sessionId").cloned().unwrap_or_default();
            if session_id.is_empty() {
                let _ = write_json_response(
                    &mut stream,
                    400,
                    "Bad Request",
                    r#"{"message":"Missing sessionId"}"#,
                );
                return;
            }
            let ip_matches = {
                let guard = shared.active_session.lock().unwrap();
                guard
                    .as_ref()
                    .map(|s| s.session_id == session_id && s.peer_ip == peer_addr.ip())
                    .unwrap_or(false)
            };
            if !ip_matches {
                let _ = write_json_response(
                    &mut stream,
                    403,
                    "Forbidden",
                    r#"{"message":"Unauthorized cancel"}"#,
                );
                return;
            }
            if let Some(snap) = shared.cancel_active_session(&session_id) {
                sink.on_transfer_updated(snap);
            }
            let _ = write_empty_response(&mut stream, 200, "OK");
        }

        _ => {
            let _ = write_json_response(
                &mut stream,
                404,
                "Not Found",
                r#"{"message":"Route not found"}"#,
            );
        }
    }
}

#[allow(clippy::too_many_arguments)]
fn handle_prepare_upload(
    stream: &mut ServerStream,
    head: &ParsedHttpHead,
    peer_ip: IpAddr,
    peer_auth: &PeerAuthState,
    shared: &Arc<ServerSharedState>,
    sink: &Arc<dyn ServerEventSink>,
    stop_flag: &Arc<AtomicBool>,
) {
    {
        let mut rl = shared.rate_limiter.lock().unwrap();
        if !rl.check_and_record(peer_ip, Instant::now()) {
            let _ = write_json_response(
                stream,
                429,
                "Too Many Requests",
                r#"{"message":"Rate limit exceeded"}"#,
            );
            return;
        }
    }

    {
        let expected_pin = shared.pin.lock().unwrap();
        if let Some(ref pin) = *expected_pin {
            let provided = head.query.get("pin").map(|s| s.as_str()).unwrap_or("");
            if !constant_time_eq(pin.as_bytes(), provided.as_bytes()) {
                let _ = write_json_response(
                    stream,
                    401,
                    "Unauthorized",
                    r#"{"message":"Invalid or missing PIN"}"#,
                );
                return;
            }
        }
    }

    {
        let guard = shared.active_session.lock().unwrap();
        if guard.is_some() {
            let _ = write_json_response(
                stream,
                409,
                "Conflict",
                r#"{"message":"Blocked by another session"}"#,
            );
            return;
        }
    }

    let body = match read_bounded_body(stream, head, shared.limits.max_metadata_bytes, stop_flag) {
        Ok(b) => b,
        Err(_) => {
            let _ = write_json_response(
                stream,
                413,
                "Payload Too Large",
                r#"{"message":"Metadata exceeds limit"}"#,
            );
            return;
        }
    };
    let req: PrepareUploadRequest = match serde_json::from_slice(&body) {
        Ok(r) => r,
        Err(_) => {
            let _ = write_json_response(
                stream,
                400,
                "Bad Request",
                r#"{"message":"Invalid prepare-upload payload"}"#,
            );
            return;
        }
    };

    if req.files.is_empty() {
        let _ = write_empty_response(stream, 204, "No Content");
        return;
    }
    if req.files.len() > shared.limits.max_files_per_session {
        let _ = write_json_response(
            stream,
            400,
            "Bad Request",
            r#"{"message":"Too many files in session"}"#,
        );
        return;
    }

    let mut total_bytes: u64 = 0;
    for (file_id, meta) in &req.files {
        if file_id.is_empty() || file_id.len() > 128 {
            let _ = write_json_response(
                stream,
                400,
                "Bad Request",
                r#"{"message":"Invalid fileId"}"#,
            );
            return;
        }
        if validate_filename(&meta.file_name).is_err() {
            let _ = write_json_response(
                stream,
                400,
                "Bad Request",
                r#"{"message":"Rejected malicious or unsafe filename"}"#,
            );
            return;
        }
        if meta.size > shared.limits.max_single_file_bytes {
            let _ = write_json_response(
                stream,
                413,
                "Payload Too Large",
                r#"{"message":"Single file exceeds maximum allowed size"}"#,
            );
            return;
        }
        total_bytes = match total_bytes.checked_add(meta.size) {
            Some(v) if v <= shared.limits.max_session_total_bytes => v,
            _ => {
                let _ = write_json_response(
                    stream,
                    413,
                    "Payload Too Large",
                    r#"{"message":"Session total size exceeds maximum limit"}"#,
                );
                return;
            }
        };
    }

    let session_id = generate_random_hex(16);
    let sender_alias = sanitize_alias(&req.info.alias);
    let sender_device_type = req
        .info
        .device_type
        .unwrap_or(DeviceType::Desktop)
        .normalized();

    // CRITICAL SECURITY INVARIANT: Never auto-accept based on unauthenticated JSON fingerprints.
    let (is_trusted, auto_accept) = {
        let t = shared.trusted.lock().unwrap();
        (
            t.is_trusted(&req.info.fingerprint),
            t.can_auto_accept(peer_auth),
        )
    };

    let decision = if auto_accept {
        IncomingDecision {
            accepted: true,
            accepted_file_ids: None,
            trust_device: false,
            auto_accept_future: true,
        }
    } else {
        let (tx, rx) = mpsc::channel();
        {
            let mut map = shared.pending_decisions.lock().unwrap();
            if map.len() >= MAX_PENDING_DECISIONS {
                let _ = write_json_response(
                    stream,
                    429,
                    "Too Many Requests",
                    r#"{"message":"Too many pending transfer prompts"}"#,
                );
                return;
            }
            map.insert(session_id.clone(), tx);
        }

        let mut files_vec: Vec<FileMetadata> = req.files.values().cloned().collect();
        files_vec.sort_by(|a, b| a.file_name.cmp(&b.file_name));

        sink.on_incoming_prompt(IncomingTransferPrompt {
            session_id: session_id.clone(),
            sender_alias: sender_alias.clone(),
            sender_ip: peer_ip.to_string(),
            sender_fingerprint: req.info.fingerprint.clone(),
            sender_device_type,
            sender_device_model: req.info.device_model.clone(),
            is_trusted,
            peer_authenticated: peer_auth.is_authenticated(),
            total_bytes,
            files: files_vec,
            received_at_ms: now_ms(),
            provider: DropProviderKind::LocalSend,
            share_protocol: ShareProtocol::LocalSend,
        });

        let wait_deadline = Instant::now() + Duration::from_secs(60);
        let mut received_decision = None;
        while Instant::now() < wait_deadline && !stop_flag.load(Ordering::Relaxed) {
            match rx.recv_timeout(Duration::from_millis(200)) {
                Ok(d) => {
                    received_decision = Some(d);
                    break;
                }
                Err(mpsc::RecvTimeoutError::Timeout) => continue,
                Err(mpsc::RecvTimeoutError::Disconnected) => break,
            }
        }
        {
            let mut map = shared.pending_decisions.lock().unwrap();
            map.remove(&session_id);
        }
        match received_decision {
            Some(d) => d,
            None => {
                let _ = write_json_response(
                    stream,
                    403,
                    "Forbidden",
                    r#"{"message":"Confirmation timed out or service stopped"}"#,
                );
                return;
            }
        }
    };

    if !decision.accepted {
        let _ = write_json_response(
            stream,
            403,
            "Forbidden",
            r#"{"message":"Transfer rejected by user"}"#,
        );
        return;
    }

    if decision.trust_device {
        let mut t = shared.trusted.lock().unwrap();
        // Never enable auto_accept for unauthenticated fingerprints
        let allow_auto = peer_auth.is_authenticated() && decision.auto_accept_future;
        let _ = t.upsert(crate::nectar_drop::security::TrustedDevice {
            fingerprint: req.info.fingerprint.clone(),
            alias: sender_alias.clone(),
            device_model: req.info.device_model.clone(),
            auto_accept: allow_auto,
            added_at_ms: now_ms(),
        });
    }

    let mut file_tokens = HashMap::new();
    let mut accepted_meta = HashMap::new();
    let mut progress_map = HashMap::new();
    let mut accepted_total: u64 = 0;

    for (file_id, meta) in req.files {
        if let Some(ref allowed) = decision.accepted_file_ids {
            if !allowed.contains(&file_id) {
                continue;
            }
        }
        let token = generate_random_hex(24);
        accepted_total = accepted_total.saturating_add(meta.size);
        progress_map.insert(
            file_id.clone(),
            FileTransferProgress {
                file_id: file_id.clone(),
                file_name: meta.file_name.clone(),
                total_bytes: meta.size,
                transferred_bytes: 0,
                status: TransferStatus::Connecting,
                saved_path: None,
                error: None,
            },
        );
        file_tokens.insert(file_id.clone(), token);
        accepted_meta.insert(file_id, meta);
    }

    if file_tokens.is_empty() {
        let _ = write_empty_response(stream, 204, "No Content");
        return;
    }

    let response = PrepareUploadResponse {
        session_id: session_id.clone(),
        files: file_tokens.clone(),
    };

    let initial_snap = {
        let mut guard = shared.active_session.lock().unwrap();
        if guard.is_some() {
            let _ = write_json_response(
                stream,
                409,
                "Conflict",
                r#"{"message":"Blocked by another session"}"#,
            );
            return;
        }
        let sess = ActiveReceiveSession {
            session_id,
            peer_ip,
            peer_alias: sender_alias,
            peer_fingerprint: req.info.fingerprint,
            peer_device_type: sender_device_type,
            peer_device_model: req.info.device_model,
            file_tokens,
            files_meta: accepted_meta,
            progress: progress_map,
            total_bytes: accepted_total,
            started_at_ms: now_ms(),
            cancelled: Arc::new(AtomicBool::new(false)),
            metrics: TransferMetrics::new(Instant::now()),
        };
        let snap = sess.to_snapshot(TransferStatus::Connecting, None);
        *guard = Some(sess);
        snap
    };

    sink.on_transfer_updated(initial_snap);
    let json = serde_json::to_string(&response).unwrap_or_else(|_| "{}".to_string());
    let _ = write_json_response(stream, 200, "OK", &json);
}

fn handle_upload(
    stream: &mut ServerStream,
    head: &ParsedHttpHead,
    peer_ip: IpAddr,
    shared: &Arc<ServerSharedState>,
    sink: &Arc<dyn ServerEventSink>,
    stop_flag: &Arc<AtomicBool>,
) {
    let Some(session_id) = head.query.get("sessionId") else {
        let _ = write_json_response(
            stream,
            400,
            "Bad Request",
            r#"{"message":"Missing sessionId"}"#,
        );
        return;
    };
    let Some(file_id) = head.query.get("fileId") else {
        let _ = write_json_response(
            stream,
            400,
            "Bad Request",
            r#"{"message":"Missing fileId"}"#,
        );
        return;
    };
    let Some(token) = head.query.get("token") else {
        let _ = write_json_response(stream, 400, "Bad Request", r#"{"message":"Missing token"}"#);
        return;
    };

    let prev = shared.active_streams.fetch_add(1, Ordering::SeqCst);
    if prev >= shared.limits.max_concurrent_streams {
        shared.active_streams.fetch_sub(1, Ordering::SeqCst);
        let _ = write_json_response(
            stream,
            429,
            "Too Many Requests",
            r#"{"message":"Too many concurrent upload streams"}"#,
        );
        return;
    }
    struct StreamGuard<'a>(&'a AtomicUsize);
    impl<'a> Drop for StreamGuard<'a> {
        fn drop(&mut self) {
            self.0.fetch_sub(1, Ordering::SeqCst);
        }
    }
    let _stream_guard = StreamGuard(&shared.active_streams);

    let (file_meta, cancelled_flag) = {
        let mut guard = shared.active_session.lock().unwrap();
        let Some(sess) = guard.as_mut() else {
            let _ = write_json_response(
                stream,
                403,
                "Forbidden",
                r#"{"message":"No active session"}"#,
            );
            return;
        };
        if sess.session_id != *session_id || sess.peer_ip != peer_ip {
            let _ = write_json_response(
                stream,
                403,
                "Forbidden",
                r#"{"message":"Invalid session or IP address"}"#,
            );
            return;
        }
        let Some(expected_token) = sess.file_tokens.get(file_id) else {
            let _ =
                write_json_response(stream, 403, "Forbidden", r#"{"message":"Unknown fileId"}"#);
            return;
        };
        if !constant_time_eq(expected_token.as_bytes(), token.as_bytes()) {
            let _ = write_json_response(stream, 403, "Forbidden", r#"{"message":"Invalid token"}"#);
            return;
        }
        let Some(meta) = sess.files_meta.get(file_id).cloned() else {
            let _ = write_json_response(
                stream,
                403,
                "Forbidden",
                r#"{"message":"Missing file metadata"}"#,
            );
            return;
        };
        if let Some(cl) = head.content_length {
            if cl > meta.size || cl > shared.limits.max_single_file_bytes {
                let _ = write_json_response(
                    stream,
                    413,
                    "Payload Too Large",
                    r#"{"message":"Upload exceeds declared size"}"#,
                );
                return;
            }
        }
        if let Some(p) = sess.progress.get_mut(file_id) {
            p.status = TransferStatus::Transferring;
        }
        (meta, Arc::clone(&sess.cancelled))
    };

    let download_dir = shared.download_dir.lock().unwrap().clone();
    let (mut part_guard, part_file) = match PartFileGuard::create(&download_dir, session_id) {
        Ok(pair) => pair,
        Err(_) => {
            let _ = write_json_response(
                stream,
                500,
                "Internal Server Error",
                r#"{"message":"Cannot create temporary file"}"#,
            );
            return;
        }
    };

    let max_allowed = file_meta.size.min(shared.limits.max_single_file_bytes);
    let mut writer = BufWriter::with_capacity(shared.limits.stream_buffer_bytes, part_file);
    let mut hasher = Sha256::new();
    let mut received: u64 = 0;

    let stream_res = stream_upload_body(
        stream,
        head,
        max_allowed,
        shared.limits.stream_buffer_bytes,
        &cancelled_flag,
        stop_flag,
        |chunk| {
            writer.write_all(chunk).map_err(|_| UploadStreamError::Io)?;
            hasher.update(chunk);
            received += chunk.len() as u64;

            let maybe_snap = {
                let mut guard = shared.active_session.lock().unwrap();
                if let Some(sess) = guard.as_mut() {
                    if sess.session_id == *session_id {
                        if let Some(p) = sess.progress.get_mut(file_id) {
                            p.transferred_bytes = received;
                        }
                        let agg: u64 = sess.progress.values().map(|p| p.transferred_bytes).sum();
                        let now = Instant::now();
                        sess.metrics.record(agg, now);
                        if sess.metrics.should_emit(now, received >= max_allowed) {
                            Some(sess.to_snapshot(TransferStatus::Transferring, None))
                        } else {
                            None
                        }
                    } else {
                        None
                    }
                } else {
                    None
                }
            };
            if let Some(snap) = maybe_snap {
                sink.on_transfer_updated(snap);
            }
            Ok(())
        },
    );

    if let Err(err) = stream_res {
        drop(writer);
        // `part_guard` automatically deletes `.part` file on drop!
        match err {
            UploadStreamError::Cancelled => {
                let _ = write_json_response(
                    stream,
                    499,
                    "Client Closed Request",
                    r#"{"message":"Transfer cancelled"}"#,
                );
            }
            UploadStreamError::TooLarge => {
                let _ = write_json_response(
                    stream,
                    413,
                    "Payload Too Large",
                    r#"{"message":"Upload stream exceeded declared file size"}"#,
                );
            }
            UploadStreamError::Malformed => {
                let _ = write_json_response(
                    stream,
                    400,
                    "Bad Request",
                    r#"{"message":"Unexpected EOF or malformed chunked body"}"#,
                );
            }
            UploadStreamError::Io => {
                let _ = write_json_response(
                    stream,
                    500,
                    "Internal Server Error",
                    r#"{"message":"Upload I/O failure"}"#,
                );
            }
        }
        return;
    }

    if writer.flush().is_err() {
        drop(writer);
        let _ = write_json_response(
            stream,
            500,
            "Internal Server Error",
            r#"{"message":"Disk flush failed"}"#,
        );
        return;
    }
    drop(writer);

    if let Some(ref expected_sha) = file_meta.sha256 {
        let actual_sha = hasher.finalize_hex();
        if !constant_time_eq(
            expected_sha.to_ascii_lowercase().as_bytes(),
            actual_sha.as_bytes(),
        ) {
            // `part_guard` deletes `.part` automatically on drop
            let _ = write_json_response(
                stream,
                422,
                "Unprocessable Entity",
                r#"{"message":"SHA-256 checksum mismatch"}"#,
            );
            return;
        }
    }

    let final_path = match atomic_finalize_without_overwrite(
        &download_dir,
        &file_meta.file_name,
        part_guard.path(),
    ) {
        Ok(p) => {
            part_guard.disarm();
            p
        }
        Err(_) => {
            let _ = write_json_response(
                stream,
                500,
                "Internal Server Error",
                r#"{"message":"Failed to save file safely"}"#,
            );
            return;
        }
    };

    let final_snap = {
        let mut guard = shared.active_session.lock().unwrap();
        if let Some(sess) = guard.as_mut() {
            if sess.session_id == *session_id {
                if let Some(p) = sess.progress.get_mut(file_id) {
                    p.transferred_bytes = received;
                    p.status = TransferStatus::Completed;
                    p.saved_path = Some(final_path.to_string_lossy().to_string());
                }
                let all_done = sess
                    .progress
                    .values()
                    .all(|p| p.status == TransferStatus::Completed);
                let status = if all_done {
                    TransferStatus::Completed
                } else {
                    TransferStatus::Transferring
                };
                let snap = sess.to_snapshot(status, None);
                if all_done {
                    *guard = None;
                }
                Some(snap)
            } else {
                None
            }
        } else {
            None
        }
    };

    if let Some(snap) = final_snap {
        sink.on_transfer_updated(snap);
    }
    let _ = write_empty_response(stream, 200, "OK");
}

enum UploadStreamError {
    Cancelled,
    TooLarge,
    Malformed,
    Io,
}

fn stream_upload_body<F>(
    stream: &mut ServerStream,
    head: &ParsedHttpHead,
    max_allowed: u64,
    buf_size: usize,
    cancelled: &Arc<AtomicBool>,
    stop_flag: &Arc<AtomicBool>,
    mut on_chunk: F,
) -> Result<(), UploadStreamError>
where
    F: FnMut(&[u8]) -> Result<(), UploadStreamError>,
{
    if head.is_chunked {
        return stream_chunked_body(
            stream,
            &head.leftover,
            max_allowed,
            cancelled,
            stop_flag,
            on_chunk,
        );
    }

    let expected_len = head.content_length.ok_or(UploadStreamError::Malformed)?;
    if expected_len > max_allowed {
        return Err(UploadStreamError::TooLarge);
    }

    let mut remaining = expected_len;
    if !head.leftover.is_empty() && remaining > 0 {
        let take = (remaining as usize).min(head.leftover.len());
        on_chunk(&head.leftover[..take])?;
        remaining -= take as u64;
    }

    let mut buf = vec![0u8; buf_size];
    let mut last_activity = Instant::now();
    while remaining > 0 {
        if cancelled.load(Ordering::Relaxed) || stop_flag.load(Ordering::Relaxed) {
            return Err(UploadStreamError::Cancelled);
        }
        if last_activity.elapsed() >= REQUEST_IDLE_TIMEOUT {
            return Err(UploadStreamError::Io);
        }
        let to_read = (remaining as usize).min(buf.len());
        match stream.read(&mut buf[..to_read]) {
            Ok(0) => return Err(UploadStreamError::Malformed),
            Ok(n) => {
                last_activity = Instant::now();
                on_chunk(&buf[..n])?;
                remaining -= n as u64;
            }
            Err(e)
                if e.kind() == io::ErrorKind::WouldBlock
                    || e.kind() == io::ErrorKind::TimedOut
                    || e.kind() == io::ErrorKind::Interrupted =>
            {
                continue;
            }
            Err(_) => return Err(UploadStreamError::Io),
        }
    }
    Ok(())
}

fn stream_chunked_body<F>(
    stream: &mut ServerStream,
    leftover: &[u8],
    max_allowed: u64,
    cancelled: &Arc<AtomicBool>,
    stop_flag: &Arc<AtomicBool>,
    mut on_chunk: F,
) -> Result<(), UploadStreamError>
where
    F: FnMut(&[u8]) -> Result<(), UploadStreamError>,
{
    let mut pending = leftover.to_vec();
    let mut total: u64 = 0;
    let mut tmp = [0u8; 8192];
    let mut last_activity = Instant::now();

    loop {
        // Read until CRLF for chunk size line
        let line_end = loop {
            if let Some(pos) = pending.windows(2).position(|w| w == b"\r\n") {
                break pos;
            }
            if pending.len() > 128 {
                return Err(UploadStreamError::Malformed);
            }
            if cancelled.load(Ordering::Relaxed) || stop_flag.load(Ordering::Relaxed) {
                return Err(UploadStreamError::Cancelled);
            }
            if last_activity.elapsed() >= REQUEST_IDLE_TIMEOUT {
                return Err(UploadStreamError::Io);
            }
            match stream.read(&mut tmp) {
                Ok(0) => return Err(UploadStreamError::Malformed),
                Ok(n) => {
                    last_activity = Instant::now();
                    pending.extend_from_slice(&tmp[..n]);
                }
                Err(e)
                    if e.kind() == io::ErrorKind::WouldBlock
                        || e.kind() == io::ErrorKind::TimedOut =>
                {
                    continue;
                }
                Err(_) => return Err(UploadStreamError::Io),
            }
        };

        let size_line = String::from_utf8_lossy(&pending[..line_end]);
        let hex_part = size_line.split(';').next().unwrap_or("").trim();
        let chunk_len =
            usize::from_str_radix(hex_part, 16).map_err(|_| UploadStreamError::Malformed)?;
        pending.drain(..line_end + 2);

        if chunk_len == 0 {
            return Ok(());
        }
        total = total
            .checked_add(chunk_len as u64)
            .filter(|&v| v <= max_allowed)
            .ok_or(UploadStreamError::TooLarge)?;

        let mut remaining_chunk = chunk_len;
        while remaining_chunk > 0 {
            if !pending.is_empty() {
                let take = remaining_chunk.min(pending.len());
                on_chunk(&pending[..take])?;
                pending.drain(..take);
                remaining_chunk -= take;
                continue;
            }
            if cancelled.load(Ordering::Relaxed) || stop_flag.load(Ordering::Relaxed) {
                return Err(UploadStreamError::Cancelled);
            }
            if last_activity.elapsed() >= REQUEST_IDLE_TIMEOUT {
                return Err(UploadStreamError::Io);
            }
            let to_read = remaining_chunk.min(tmp.len());
            match stream.read(&mut tmp[..to_read]) {
                Ok(0) => return Err(UploadStreamError::Malformed),
                Ok(n) => {
                    last_activity = Instant::now();
                    on_chunk(&tmp[..n])?;
                    remaining_chunk -= n;
                }
                Err(e)
                    if e.kind() == io::ErrorKind::WouldBlock
                        || e.kind() == io::ErrorKind::TimedOut =>
                {
                    continue;
                }
                Err(_) => return Err(UploadStreamError::Io),
            }
        }

        // Consume trailing CRLF after chunk data
        while pending.len() < 2 {
            if cancelled.load(Ordering::Relaxed) || stop_flag.load(Ordering::Relaxed) {
                return Err(UploadStreamError::Cancelled);
            }
            match stream.read(&mut tmp[..2]) {
                Ok(0) => return Err(UploadStreamError::Malformed),
                Ok(n) => {
                    last_activity = Instant::now();
                    pending.extend_from_slice(&tmp[..n]);
                }
                Err(e)
                    if e.kind() == io::ErrorKind::WouldBlock
                        || e.kind() == io::ErrorKind::TimedOut =>
                {
                    continue;
                }
                Err(_) => return Err(UploadStreamError::Io),
            }
        }
        if &pending[..2] != b"\r\n" {
            return Err(UploadStreamError::Malformed);
        }
        pending.drain(..2);
    }
}

enum HttpReadError {
    HeaderTooLarge,
    Malformed,
    ShuttingDown,
}

fn read_http_head(
    stream: &mut ServerStream,
    max_header_bytes: usize,
    stop_flag: &Arc<AtomicBool>,
) -> Result<ParsedHttpHead, HttpReadError> {
    let mut buf = Vec::with_capacity(1024);
    let mut chunk = [0u8; 1024];
    let started = Instant::now();

    let header_end = loop {
        if stop_flag.load(Ordering::Relaxed) {
            return Err(HttpReadError::ShuttingDown);
        }
        if started.elapsed() >= REQUEST_IDLE_TIMEOUT {
            return Err(HttpReadError::Malformed);
        }
        if let Some(pos) = buf.windows(4).position(|w| w == b"\r\n\r\n") {
            break pos;
        }
        if buf.len() >= max_header_bytes {
            return Err(HttpReadError::HeaderTooLarge);
        }
        match stream.read(&mut chunk) {
            Ok(0) => return Err(HttpReadError::Malformed),
            Ok(n) => buf.extend_from_slice(&chunk[..n]),
            Err(e)
                if e.kind() == io::ErrorKind::WouldBlock
                    || e.kind() == io::ErrorKind::TimedOut
                    || e.kind() == io::ErrorKind::Interrupted =>
            {
                continue;
            }
            Err(_) => return Err(HttpReadError::Malformed),
        }
    };

    let head_text = String::from_utf8_lossy(&buf[..header_end]);
    let mut lines = head_text.split("\r\n");
    let request_line = lines.next().ok_or(HttpReadError::Malformed)?;
    let mut parts = request_line.split_whitespace();
    let method = parts.next().ok_or(HttpReadError::Malformed)?.to_string();
    let raw_target = parts.next().ok_or(HttpReadError::Malformed)?;

    let (path, query) = split_path_query(raw_target);
    let mut content_length: Option<u64> = None;
    let mut is_chunked = false;

    for line in lines {
        if line.is_empty() {
            break;
        }
        if let Some((k, v)) = line.split_once(':') {
            if k.trim().eq_ignore_ascii_case("content-length") {
                content_length = Some(
                    v.trim()
                        .parse::<u64>()
                        .map_err(|_| HttpReadError::Malformed)?,
                );
            } else if k.trim().eq_ignore_ascii_case("transfer-encoding")
                && v.to_ascii_lowercase().contains("chunked")
            {
                is_chunked = true;
            }
        }
    }

    let leftover = buf[(header_end + 4)..].to_vec();

    Ok(ParsedHttpHead {
        method,
        path,
        query,
        content_length,
        is_chunked,
        leftover,
    })
}

fn read_bounded_body(
    stream: &mut ServerStream,
    head: &ParsedHttpHead,
    max_bytes: usize,
    stop_flag: &Arc<AtomicBool>,
) -> Result<Vec<u8>, ()> {
    let mut out = Vec::new();
    let dummy_cancel = Arc::new(AtomicBool::new(false));
    stream_upload_body(
        stream,
        head,
        max_bytes as u64,
        8192,
        &dummy_cancel,
        stop_flag,
        |chunk| {
            out.extend_from_slice(chunk);
            Ok(())
        },
    )
    .map_err(|_| ())?;
    Ok(out)
}

fn split_path_query(target: &str) -> (String, HashMap<String, String>) {
    let mut query = HashMap::new();
    let Some((path, qs)) = target.split_once('?') else {
        return (target.to_string(), query);
    };
    for pair in qs.split('&') {
        if let Some((k, v)) = pair.split_once('=') {
            query.insert(url_decode(k), url_decode(v));
        }
    }
    (path.to_string(), query)
}

fn url_decode(input: &str) -> String {
    let bytes = input.as_bytes();
    let mut out = Vec::with_capacity(bytes.len());
    let mut i = 0;
    while i < bytes.len() {
        if bytes[i] == b'%' && i + 2 < bytes.len() {
            if let Ok(hex_str) = std::str::from_utf8(&bytes[i + 1..i + 3]) {
                if let Ok(val) = u8::from_str_radix(hex_str, 16) {
                    out.push(val);
                    i += 3;
                    continue;
                }
            }
        } else if bytes[i] == b'+' {
            out.push(b' ');
            i += 1;
            continue;
        }
        out.push(bytes[i]);
        i += 1;
    }
    String::from_utf8_lossy(&out).to_string()
}

fn write_json_response(
    stream: &mut ServerStream,
    status: u16,
    reason: &str,
    body: &str,
) -> io::Result<()> {
    let resp = format!(
        "HTTP/1.1 {} {}\r\nContent-Type: application/json\r\nContent-Length: {}\r\nConnection: close\r\n\r\n{}",
        status,
        reason,
        body.len(),
        body
    );
    stream.write_all(resp.as_bytes())?;
    stream.flush()
}

fn write_empty_response(stream: &mut ServerStream, status: u16, reason: &str) -> io::Result<()> {
    let resp = format!(
        "HTTP/1.1 {} {}\r\nContent-Length: 0\r\nConnection: close\r\n\r\n",
        status, reason
    );
    stream.write_all(resp.as_bytes())?;
    stream.flush()
}
