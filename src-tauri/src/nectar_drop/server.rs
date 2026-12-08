//! Bounded, streaming HTTP/1.1 LocalSend v2.2 receiver server.

use crate::nectar_drop::discovery::{now_ms, sanitize_alias, PeerRegistry};
use crate::nectar_drop::metrics::TransferMetrics;
use crate::nectar_drop::protocol::{
    DeviceType, DiscoveredPeer, FileMetadata, FileTransferProgress, IncomingTransferPrompt,
    InfoResponse, PrepareUploadRequest, PrepareUploadResponse, RegisterRequest, TransferDirection,
    TransferSnapshot, TransferStatus, DEFAULT_PORT, PROTOCOL_VERSION,
};
use crate::nectar_drop::security::{
    allocate_unique_file, constant_time_eq, generate_random_hex, validate_filename, IpRateLimiter,
    Sha256, TransferLimits, TrustedDeviceStore,
};
use std::collections::HashMap;
use std::fs::{self, File};
use std::io::{BufReader, BufWriter, Read, Write};
use std::net::{IpAddr, SocketAddr, TcpListener, TcpStream};
use std::path::{Path, PathBuf};
use std::sync::atomic::{AtomicBool, AtomicUsize, Ordering};
use std::sync::{mpsc, Arc, Mutex};
use std::thread::{self, JoinHandle};
use std::time::{Duration, Instant};

#[derive(Debug, Clone)]
pub struct IncomingDecision {
    pub accepted: bool,
    pub accepted_file_ids: Option<Vec<String>>,
    pub trust_device: bool,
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
        let eta = self.metrics.eta_seconds(transferred_bytes, self.total_bytes);
        TransferSnapshot {
            session_id: self.session_id.clone(),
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
}

pub struct DropHttpServer {
    stop_flag: Arc<AtomicBool>,
    bound_addr: SocketAddr,
    handle: Option<JoinHandle<()>>,
}

impl DropHttpServer {
    pub fn start(
        bind_port: u16,
        shared: Arc<ServerSharedState>,
        sink: Arc<dyn ServerEventSink>,
    ) -> Result<Self, String> {
        let listener = TcpListener::bind(("0.0.0.0", bind_port))
            .map_err(|e| format!("failed to bind LocalSend HTTP server on port {}: {}", bind_port, e))?;
        let bound_addr = listener
            .local_addr()
            .map_err(|e| format!("failed to read bound addr: {}", e))?;
        listener
            .set_nonblocking(true)
            .map_err(|e| format!("failed to set nonblocking listener: {}", e))?;

        let stop_flag = Arc::new(AtomicBool::new(false));
        let stop_clone = Arc::clone(&stop_flag);

        let handle = thread::Builder::new()
            .name("nectar-drop-http".to_string())
            .spawn(move || {
                while !stop_clone.load(Ordering::Relaxed) {
                    match listener.accept() {
                        Ok((stream, peer_addr)) => {
                            let shared_c = Arc::clone(&shared);
                            let sink_c = Arc::clone(&sink);
                            let stop_c = Arc::clone(&stop_clone);
                            let _ = thread::Builder::new()
                                .name("nectar-drop-conn".to_string())
                                .spawn(move || {
                                    handle_connection(stream, peer_addr, shared_c, sink_c, stop_c);
                                });
                        }
                        Err(e) if e.kind() == std::io::ErrorKind::WouldBlock => {
                            thread::sleep(Duration::from_millis(25));
                        }
                        Err(_) => {
                            thread::sleep(Duration::from_millis(50));
                        }
                    }
                }
            })
            .map_err(|e| format!("failed to spawn HTTP server thread: {}", e))?;

        Ok(Self {
            stop_flag,
            bound_addr,
            handle: Some(handle),
        })
    }

    pub fn bound_port(&self) -> u16 {
        self.bound_addr.port()
    }

    pub fn stop(&mut self) {
        self.stop_flag.store(true, Ordering::Relaxed);
        if let Some(h) = self.handle.take() {
            let _ = h.join();
        }
    }
}

impl Drop for DropHttpServer {
    fn drop(&mut self) {
        self.stop();
    }
}

struct ParsedHttpHead {
    method: String,
    path: String,
    query: HashMap<String, String>,
    content_length: u64,
}

fn handle_connection(
    mut stream: TcpStream,
    peer_addr: SocketAddr,
    shared: Arc<ServerSharedState>,
    sink: Arc<dyn ServerEventSink>,
    stop_flag: Arc<AtomicBool>,
) {
    let _ = stream.set_read_timeout(Some(Duration::from_secs(30)));
    let _ = stream.set_write_timeout(Some(Duration::from_secs(30)));

    let mut reader = BufReader::with_capacity(8192, match stream.try_clone() {
        Ok(s) => s,
        Err(_) => return,
    });

    let head = match read_http_head(&mut reader, shared.limits.max_header_bytes) {
        Ok(h) => h,
        Err(HttpReadError::HeaderTooLarge) => {
            let _ = write_json_response(&mut stream, 431, "Request Header Fields Too Large", r#"{"message":"Headers too large"}"#);
            return;
        }
        Err(_) => {
            let _ = write_json_response(&mut stream, 400, "Bad Request", r#"{"message":"Malformed HTTP request"}"#);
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
            let body = match read_bounded_body(&mut reader, head.content_length, shared.limits.max_metadata_bytes) {
                Ok(b) => b,
                Err(_) => {
                    let _ = write_json_response(&mut stream, 413, "Payload Too Large", r#"{"message":"Metadata body too large"}"#);
                    return;
                }
            };
            let req: RegisterRequest = match serde_json::from_slice(&body) {
                Ok(r) => r,
                Err(_) => {
                    let _ = write_json_response(&mut stream, 400, "Bad Request", r#"{"message":"Invalid register body"}"#);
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
                port: if req.port == 0 { DEFAULT_PORT } else { req.port },
                protocol: req.protocol,
                download: req.download,
                trusted: false,
                last_seen_ms: now_ms(),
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
            handle_prepare_upload(&mut reader, &mut stream, &head, peer_addr.ip(), &shared, &sink);
        }

        ("POST", "/api/localsend/v2/upload") => {
            handle_upload(&mut reader, &mut stream, &head, peer_addr.ip(), &shared, &sink, &stop_flag);
        }

        ("POST", "/api/localsend/v2/cancel") => {
            let session_id = head.query.get("sessionId").cloned().unwrap_or_default();
            if session_id.is_empty() {
                let _ = write_json_response(&mut stream, 400, "Bad Request", r#"{"message":"Missing sessionId"}"#);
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
                let _ = write_json_response(&mut stream, 403, "Forbidden", r#"{"message":"Unauthorized cancel"}"#);
                return;
            }
            if let Some(snap) = shared.cancel_active_session(&session_id) {
                sink.on_transfer_updated(snap);
            }
            let _ = write_empty_response(&mut stream, 200, "OK");
        }

        _ => {
            let _ = write_json_response(&mut stream, 404, "Not Found", r#"{"message":"Route not found"}"#);
        }
    }
}

fn handle_prepare_upload(
    reader: &mut BufReader<TcpStream>,
    stream: &mut TcpStream,
    head: &ParsedHttpHead,
    peer_ip: IpAddr,
    shared: &Arc<ServerSharedState>,
    sink: &Arc<dyn ServerEventSink>,
) {
    {
        let mut rl = shared.rate_limiter.lock().unwrap();
        if !rl.check_and_record(peer_ip, Instant::now()) {
            let _ = write_json_response(stream, 429, "Too Many Requests", r#"{"message":"Rate limit exceeded"}"#);
            return;
        }
    }

    {
        let expected_pin = shared.pin.lock().unwrap();
        if let Some(ref pin) = *expected_pin {
            let provided = head.query.get("pin").map(|s| s.as_str()).unwrap_or("");
            if !constant_time_eq(pin.as_bytes(), provided.as_bytes()) {
                let _ = write_json_response(stream, 401, "Unauthorized", r#"{"message":"Invalid or missing PIN"}"#);
                return;
            }
        }
    }

    {
        let guard = shared.active_session.lock().unwrap();
        if guard.is_some() {
            let _ = write_json_response(stream, 409, "Conflict", r#"{"message":"Blocked by another session"}"#);
            return;
        }
    }

    let body = match read_bounded_body(reader, head.content_length, shared.limits.max_metadata_bytes) {
        Ok(b) => b,
        Err(_) => {
            let _ = write_json_response(stream, 413, "Payload Too Large", r#"{"message":"Metadata exceeds limit"}"#);
            return;
        }
    };
    let req: PrepareUploadRequest = match serde_json::from_slice(&body) {
        Ok(r) => r,
        Err(_) => {
            let _ = write_json_response(stream, 400, "Bad Request", r#"{"message":"Invalid prepare-upload payload"}"#);
            return;
        }
    };

    if req.files.is_empty() {
        let _ = write_empty_response(stream, 204, "No Content");
        return;
    }
    if req.files.len() > shared.limits.max_files_per_session {
        let _ = write_json_response(stream, 400, "Bad Request", r#"{"message":"Too many files in session"}"#);
        return;
    }
    let mut total_bytes: u64 = 0;
    for (file_id, meta) in &req.files {
        if file_id.is_empty() || file_id.len() > 128 {
            let _ = write_json_response(stream, 400, "Bad Request", r#"{"message":"Invalid fileId"}"#);
            return;
        }
        if validate_filename(&meta.file_name).is_err() {
            let _ = write_json_response(stream, 400, "Bad Request", r#"{"message":"Rejected malicious or unsafe filename"}"#);
            return;
        }
        if meta.size > shared.limits.max_single_file_bytes {
            let _ = write_json_response(stream, 413, "Payload Too Large", r#"{"message":"Single file exceeds maximum allowed size"}"#);
            return;
        }
        total_bytes = match total_bytes.checked_add(meta.size) {
            Some(v) if v <= shared.limits.max_session_total_bytes => v,
            _ => {
                let _ = write_json_response(stream, 413, "Payload Too Large", r#"{"message":"Session total size exceeds maximum limit"}"#);
                return;
            }
        };
    }

    let session_id = generate_random_hex(16);
    let sender_alias = sanitize_alias(&req.info.alias);
    let sender_device_type = req.info.device_type.unwrap_or(DeviceType::Desktop).normalized();
    let (is_trusted, auto_accept) = {
        let t = shared.trusted.lock().unwrap();
        (
            t.is_trusted(&req.info.fingerprint),
            t.should_auto_accept(&req.info.fingerprint),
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
            total_bytes,
            files: files_vec,
            received_at_ms: now_ms(),
        });

        let wait_result = rx.recv_timeout(Duration::from_secs(60));
        {
            let mut map = shared.pending_decisions.lock().unwrap();
            map.remove(&session_id);
        }
        match wait_result {
            Ok(d) => d,
            Err(_) => {
                let _ = write_json_response(stream, 403, "Forbidden", r#"{"message":"Confirmation timed out"}"#);
                return;
            }
        }
    };

    if !decision.accepted {
        let _ = write_json_response(stream, 403, "Forbidden", r#"{"message":"Transfer rejected by user"}"#);
        return;
    }

    if decision.trust_device {
        let mut t = shared.trusted.lock().unwrap();
        let _ = t.upsert(crate::nectar_drop::security::TrustedDevice {
            fingerprint: req.info.fingerprint.clone(),
            alias: sender_alias.clone(),
            device_model: req.info.device_model.clone(),
            auto_accept: decision.auto_accept_future,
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
            let _ = write_json_response(stream, 409, "Conflict", r#"{"message":"Blocked by another session"}"#);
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
    reader: &mut BufReader<TcpStream>,
    stream: &mut TcpStream,
    head: &ParsedHttpHead,
    peer_ip: IpAddr,
    shared: &Arc<ServerSharedState>,
    sink: &Arc<dyn ServerEventSink>,
    stop_flag: &Arc<AtomicBool>,
) {
    let Some(session_id) = head.query.get("sessionId") else {
        let _ = write_json_response(stream, 400, "Bad Request", r#"{"message":"Missing sessionId"}"#);
        return;
    };
    let Some(file_id) = head.query.get("fileId") else {
        let _ = write_json_response(stream, 400, "Bad Request", r#"{"message":"Missing fileId"}"#);
        return;
    };
    let Some(token) = head.query.get("token") else {
        let _ = write_json_response(stream, 400, "Bad Request", r#"{"message":"Missing token"}"#);
        return;
    };

    let prev = shared.active_streams.fetch_add(1, Ordering::SeqCst);
    if prev >= shared.limits.max_concurrent_streams {
        shared.active_streams.fetch_sub(1, Ordering::SeqCst);
        let _ = write_json_response(stream, 429, "Too Many Requests", r#"{"message":"Too many concurrent upload streams"}"#);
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
            let _ = write_json_response(stream, 403, "Forbidden", r#"{"message":"No active session"}"#);
            return;
        };
        if sess.session_id != *session_id || sess.peer_ip != peer_ip {
            let _ = write_json_response(stream, 403, "Forbidden", r#"{"message":"Invalid session or IP address"}"#);
            return;
        }
        let Some(expected_token) = sess.file_tokens.get(file_id) else {
            let _ = write_json_response(stream, 403, "Forbidden", r#"{"message":"Unknown fileId"}"#);
            return;
        };
        if !constant_time_eq(expected_token.as_bytes(), token.as_bytes()) {
            let _ = write_json_response(stream, 403, "Forbidden", r#"{"message":"Invalid token"}"#);
            return;
        }
        let Some(meta) = sess.files_meta.get(file_id).cloned() else {
            let _ = write_json_response(stream, 403, "Forbidden", r#"{"message":"Missing file metadata"}"#);
            return;
        };
        if head.content_length > meta.size || head.content_length > shared.limits.max_single_file_bytes {
            let _ = write_json_response(stream, 413, "Payload Too Large", r#"{"message":"Upload exceeds declared size"}"#);
            return;
        }
        if let Some(p) = sess.progress.get_mut(file_id) {
            p.status = TransferStatus::Transferring;
        }
        (meta, Arc::clone(&sess.cancelled))
    };

    let download_dir = shared.download_dir.lock().unwrap().clone();
    if let Err(e) = fs::create_dir_all(&download_dir) {
        let _ = write_json_response(stream, 500, "Internal Server Error", &format!(r#"{{"message":"{}"}}"#, e));
        return;
    }
    let part_path = download_dir.join(format!(".nectar-drop-{}-{}.part", &session_id[..8.min(session_id.len())], generate_random_hex(6)));
    let part_file = match File::create(&part_path) {
        Ok(f) => f,
        Err(_) => {
            let _ = write_json_response(stream, 500, "Internal Server Error", r#"{"message":"Cannot create temp file"}"#);
            return;
        }
    };

    let mut writer = BufWriter::with_capacity(shared.limits.stream_buffer_bytes, part_file);
    let mut buf = vec![0u8; shared.limits.stream_buffer_bytes];
    let mut hasher = Sha256::new();
    let mut remaining = head.content_length;
    let mut received: u64 = 0;

    while remaining > 0 {
        if cancelled_flag.load(Ordering::Relaxed) || stop_flag.load(Ordering::Relaxed) {
            drop(writer);
            let _ = fs::remove_file(&part_path);
            let _ = write_json_response(stream, 499, "Client Closed Request", r#"{"message":"Transfer cancelled"}"#);
            return;
        }
        let to_read = (remaining as usize).min(buf.len());
        match reader.read(&mut buf[..to_read]) {
            Ok(0) => {
                drop(writer);
                let _ = fs::remove_file(&part_path);
                let _ = write_json_response(stream, 400, "Bad Request", r#"{"message":"Unexpected EOF"}"#);
                return;
            }
            Ok(n) => {
                if writer.write_all(&buf[..n]).is_err() {
                    drop(writer);
                    let _ = fs::remove_file(&part_path);
                    let _ = write_json_response(stream, 500, "Internal Server Error", r#"{"message":"Disk write failed"}"#);
                    return;
                }
                hasher.update(&buf[..n]);
                received += n as u64;
                remaining -= n as u64;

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
                            if sess.metrics.should_emit(now, remaining == 0) {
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
            }
            Err(_) => {
                drop(writer);
                let _ = fs::remove_file(&part_path);
                let _ = write_json_response(stream, 500, "Internal Server Error", r#"{"message":"Stream read error"}"#);
                return;
            }
        }
    }

    if writer.flush().is_err() {
        drop(writer);
        let _ = fs::remove_file(&part_path);
        let _ = write_json_response(stream, 500, "Internal Server Error", r#"{"message":"Disk flush failed"}"#);
        return;
    }
    drop(writer);

    if let Some(ref expected_sha) = file_meta.sha256 {
        let actual_sha = hasher.finalize_hex();
        if !constant_time_eq(
            expected_sha.to_ascii_lowercase().as_bytes(),
            actual_sha.as_bytes(),
        ) {
            let _ = fs::remove_file(&part_path);
            let _ = write_json_response(stream, 422, "Unprocessable Entity", r#"{"message":"SHA-256 checksum mismatch"}"#);
            return;
        }
    }

    let final_path = match finalize_part_file(&download_dir, &file_meta.file_name, &part_path) {
        Ok(p) => p,
        Err(_) => {
            let _ = fs::remove_file(&part_path);
            let _ = write_json_response(stream, 500, "Internal Server Error", r#"{"message":"Failed to save file safely"}"#);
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

fn finalize_part_file(download_dir: &Path, raw_filename: &str, part_path: &Path) -> Result<PathBuf, String> {
    let (dest_path, dest_file) = allocate_unique_file(download_dir, raw_filename)
        .map_err(|e| e.to_string())?;
    drop(dest_file);
    let _ = fs::remove_file(&dest_path);
    match fs::rename(part_path, &dest_path) {
        Ok(()) => Ok(dest_path),
        Err(_) => {
            fs::copy(part_path, &dest_path).map_err(|e| e.to_string())?;
            let _ = fs::remove_file(part_path);
            Ok(dest_path)
        }
    }
}

enum HttpReadError {
    HeaderTooLarge,
    Malformed,
}

fn read_http_head(
    reader: &mut BufReader<TcpStream>,
    max_header_bytes: usize,
) -> Result<ParsedHttpHead, HttpReadError> {
    let mut header_buf = Vec::with_capacity(1024);
    let mut byte = [0u8; 1];

    while header_buf.len() < max_header_bytes {
        match reader.read(&mut byte) {
            Ok(0) => return Err(HttpReadError::Malformed),
            Ok(_) => {
                header_buf.push(byte[0]);
                if header_buf.len() >= 4 && &header_buf[header_buf.len() - 4..] == b"\r\n\r\n" {
                    break;
                }
            }
            Err(_) => return Err(HttpReadError::Malformed),
        }
    }
    if header_buf.len() >= max_header_bytes {
        return Err(HttpReadError::HeaderTooLarge);
    }

    let text = String::from_utf8_lossy(&header_buf);
    let mut lines = text.split("\r\n");
    let request_line = lines.next().ok_or(HttpReadError::Malformed)?;
    let mut parts = request_line.split_whitespace();
    let method = parts.next().ok_or(HttpReadError::Malformed)?.to_string();
    let raw_target = parts.next().ok_or(HttpReadError::Malformed)?;

    let (path, query) = split_path_query(raw_target);
    let mut content_length: u64 = 0;

    for line in lines {
        if line.is_empty() {
            break;
        }
        if let Some((k, v)) = line.split_once(':') {
            if k.trim().eq_ignore_ascii_case("content-length") {
                content_length = v.trim().parse::<u64>().map_err(|_| HttpReadError::Malformed)?;
            }
        }
    }

    Ok(ParsedHttpHead {
        method,
        path,
        query,
        content_length,
    })
}

fn read_bounded_body(
    reader: &mut BufReader<TcpStream>,
    content_length: u64,
    max_bytes: usize,
) -> Result<Vec<u8>, ()> {
    if content_length as usize > max_bytes {
        return Err(());
    }
    let mut buf = vec![0u8; content_length as usize];
    reader.read_exact(&mut buf).map_err(|_| ())?;
    Ok(buf)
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

fn write_json_response(stream: &mut TcpStream, status: u16, reason: &str, body: &str) -> std::io::Result<()> {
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

fn write_empty_response(stream: &mut TcpStream, status: u16, reason: &str) -> std::io::Result<()> {
    let resp = format!(
        "HTTP/1.1 {} {}\r\nContent-Length: 0\r\nConnection: close\r\n\r\n",
        status, reason
    );
    stream.write_all(resp.as_bytes())?;
    stream.flush()
}
