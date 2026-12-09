//! Direct, pinned HTTPS/HTTP LocalSend v2.2 client.
//!
//! Security & reliability guarantees:
//! - **HTTPS certificate fingerprint pinning**: uses `rustls::ClientConnection` with
//!   `FingerprintCertVerifier` to verify the peer's X.509 leaf SHA-256 DER digest in
//!   constant time and cryptographically verify TLS 1.2/1.3 handshake signatures.
//! - **Zero HTTP redirects**: any `3xx` response is rejected immediately (never followed).
//! - **LAN-only destinations**: validates every peer IP/port via `validate_peer_destination`
//!   before opening any TCP socket (blocks public IPs, cloud metadata, DNS rebinding).
//! - **Canonical `transfer_id`**: emits the caller's stable `transfer_id` as `session_id`
//!   across every progress snapshot, tracking the receiver's wire ID in `remote_session_id`.
//! - **Reliable mid-stream cancellation**: uses short socket timeouts (250ms) so cancellation
//!   interrupts immediately and notifies the receiver via `POST /api/localsend/v2/cancel`.

use crate::nectar_drop::discovery::now_ms;
use crate::nectar_drop::metrics::TransferMetrics;
use crate::nectar_drop::protocol::{
    guess_mime_type, DiscoveredPeer, DropProviderKind, FileMetadata, FileTransferProgress,
    PrepareUploadRequest, PrepareUploadResponse, RegisterRequest, ShareProtocol, TransferDirection,
    TransferSnapshot, TransferStatus, TransportProtocol,
};
use crate::nectar_drop::security::{
    generate_random_hex, validate_peer_destination, Sha256, TransferLimits,
};
use crate::nectar_drop::tls::build_pinned_client_config;
use rustls::pki_types::ServerName;
use rustls::{ClientConnection, StreamOwned};
use std::collections::HashMap;
use std::fs::File;
use std::io::{self, BufReader, Read, Write};
use std::net::{IpAddr, SocketAddr, TcpStream};
use std::path::{Path, PathBuf};
use std::sync::atomic::{AtomicBool, Ordering};
use std::sync::Arc;
use std::time::{Duration, Instant};

const CONNECT_TIMEOUT: Duration = Duration::from_secs(5);
const IO_POLL_TIMEOUT: Duration = Duration::from_millis(250);
const MAX_RESPONSE_HEADER_BYTES: usize = 16 * 1024;
const MAX_RESPONSE_BODY_BYTES: usize = 256 * 1024;

/// Unified plain TCP or pinned-TLS client stream.
enum ClientStream {
    Plain(TcpStream),
    Tls(Box<StreamOwned<ClientConnection, TcpStream>>),
}

impl Read for ClientStream {
    fn read(&mut self, buf: &mut [u8]) -> io::Result<usize> {
        match self {
            Self::Plain(s) => s.read(buf),
            Self::Tls(s) => s.read(buf),
        }
    }
}

impl Write for ClientStream {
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

/// Opens a direct LAN-validated TCP (and optionally pinned TLS) connection to a LocalSend peer.
fn connect_peer(
    peer: &DiscoveredPeer,
    allow_loopback: bool,
) -> Result<(ClientStream, IpAddr), String> {
    let ip = validate_peer_destination(&peer.ip, peer.port, allow_loopback)
        .map_err(|e| e.to_string())?;
    let addr = SocketAddr::new(ip, peer.port);
    let tcp = TcpStream::connect_timeout(&addr, CONNECT_TIMEOUT)
        .map_err(|e| format!("connect {} failed: {}", addr, e))?;
    let _ = tcp.set_read_timeout(Some(IO_POLL_TIMEOUT));
    let _ = tcp.set_write_timeout(Some(IO_POLL_TIMEOUT));

    match peer.protocol {
        TransportProtocol::Http => Ok((ClientStream::Plain(tcp), ip)),
        TransportProtocol::Https => {
            let cfg = build_pinned_client_config(&peer.fingerprint)?;
            let server_name = ServerName::IpAddress(ip.into());
            let conn = ClientConnection::new(cfg, server_name)
                .map_err(|e| format!("TLS client init failed: {}", e))?;
            let mut tls = StreamOwned::new(conn, tcp);
            // Force handshake immediately under a bounded deadline so fingerprint mismatches fail fast
            let deadline = Instant::now() + CONNECT_TIMEOUT;
            loop {
                match tls.conn.complete_io(&mut tls.sock) {
                    Ok(_) => break,
                    Err(e)
                        if (e.kind() == io::ErrorKind::WouldBlock
                            || e.kind() == io::ErrorKind::TimedOut)
                            && Instant::now() < deadline =>
                    {
                        continue;
                    }
                    Err(e) => return Err(format!("TLS handshake failed: {}", e)),
                }
            }
            Ok((ClientStream::Tls(Box::new(tls)), ip))
        }
    }
}

pub struct RawHttpResponse {
    pub status: u16,
    pub body: Vec<u8>,
}

/// Executes a bounded JSON POST request with zero redirect following and cancellation awareness.
pub fn post_json_no_redirect(
    peer: &DiscoveredPeer,
    path_and_query: &str,
    json_body: &[u8],
    allow_loopback: bool,
    cancel_flag: Option<&Arc<AtomicBool>>,
    total_timeout: Duration,
) -> Result<RawHttpResponse, String> {
    let (mut stream, ip) = connect_peer(peer, allow_loopback)?;
    let host_header = match ip {
        IpAddr::V4(_) => format!("{}:{}", ip, peer.port),
        IpAddr::V6(_) => format!("[{}]:{}", ip, peer.port),
    };
    let head = format!(
        "POST {} HTTP/1.1\r\n\
         Host: {}\r\n\
         Content-Type: application/json\r\n\
         Content-Length: {}\r\n\
         Connection: close\r\n\r\n",
        path_and_query,
        host_header,
        json_body.len()
    );
    write_all_cancellable(&mut stream, head.as_bytes(), cancel_flag, total_timeout)?;
    if !json_body.is_empty() {
        write_all_cancellable(&mut stream, json_body, cancel_flag, total_timeout)?;
    }
    let _ = stream.flush();

    let resp = read_http_response(&mut stream, cancel_flag, total_timeout)?;
    if (300..400).contains(&resp.status) {
        return Err(format!(
            "HTTP redirect ({}) rejected by Nectar Drop security policy",
            resp.status
        ));
    }
    Ok(resp)
}

/// Sends `POST /api/localsend/v2/register` to a discovered peer (used by discovery).
pub fn send_register_request(
    peer: &DiscoveredPeer,
    self_info: &RegisterRequest,
    allow_loopback: bool,
) -> Result<(), String> {
    let payload = serde_json::to_vec(self_info).map_err(|e| e.to_string())?;
    let resp = post_json_no_redirect(
        peer,
        "/api/localsend/v2/register",
        &payload,
        allow_loopback,
        None,
        Duration::from_millis(1800),
    )?;
    if (200..300).contains(&resp.status) {
        Ok(())
    } else {
        Err(format!("register returned HTTP {}", resp.status))
    }
}

/// Sends `POST /api/localsend/v2/cancel?sessionId=...` to a peer.
pub fn send_cancel_request(peer: &DiscoveredPeer, remote_session_id: &str, allow_loopback: bool) {
    let path = format!("/api/localsend/v2/cancel?sessionId={}", remote_session_id);
    let _ = post_json_no_redirect(
        peer,
        &path,
        b"",
        allow_loopback,
        None,
        Duration::from_secs(2),
    );
}

/// Sends one or more local files to a discovered LocalSend v2.2 peer using `transfer_id`
/// consistently across all emitted snapshots.
#[allow(clippy::too_many_arguments)]
pub fn send_files_to_peer<F>(
    transfer_id: &str,
    self_info: &RegisterRequest,
    peer: &DiscoveredPeer,
    file_paths: &[PathBuf],
    pin: Option<&str>,
    limits: &TransferLimits,
    allow_loopback: bool,
    cancel_flag: Arc<AtomicBool>,
    on_progress: F,
) -> Result<TransferSnapshot, String>
where
    F: Fn(TransferSnapshot) + Send + Sync,
{
    // Validate destination up front before reading any disk files
    validate_peer_destination(&peer.ip, peer.port, allow_loopback).map_err(|e| e.to_string())?;

    if file_paths.is_empty() {
        return Err("no files selected".to_string());
    }
    if file_paths.len() > limits.max_files_per_session {
        return Err(format!(
            "cannot send more than {} files in one session",
            limits.max_files_per_session
        ));
    }

    let mut files_meta = HashMap::new();
    let mut path_by_id: HashMap<String, PathBuf> = HashMap::new();
    let mut progress_list = Vec::with_capacity(file_paths.len());
    let mut total_bytes: u64 = 0;

    for path in file_paths {
        if cancel_flag.load(Ordering::Relaxed) {
            return Err("Transfer cancelled".to_string());
        }
        let meta = std::fs::metadata(path).map_err(|e| format!("cannot read {:?}: {}", path, e))?;
        if !meta.is_file() {
            return Err(format!("{:?} is not a regular file", path));
        }
        let size = meta.len();
        if size > limits.max_single_file_bytes {
            return Err(format!("{:?} exceeds single-file size limit", path));
        }
        total_bytes = total_bytes
            .checked_add(size)
            .filter(|&v| v <= limits.max_session_total_bytes)
            .ok_or_else(|| "total transfer size exceeds session limit".to_string())?;

        let file_name = path
            .file_name()
            .and_then(|s| s.to_str())
            .ok_or_else(|| "invalid UTF-8 filename".to_string())?
            .to_string();
        let file_id = generate_random_hex(8);
        let sha256 = hash_file_streaming(path, limits.stream_buffer_bytes, &cancel_flag)?;

        files_meta.insert(
            file_id.clone(),
            FileMetadata {
                id: file_id.clone(),
                file_name: file_name.clone(),
                size,
                file_type: guess_mime_type(&file_name),
                sha256: Some(sha256),
                preview: None,
                metadata: None,
            },
        );
        progress_list.push(FileTransferProgress {
            file_id: file_id.clone(),
            file_name,
            total_bytes: size,
            transferred_bytes: 0,
            status: TransferStatus::Connecting,
            saved_path: None,
            error: None,
        });
        path_by_id.insert(file_id, path.clone());
    }

    let started_at_ms = now_ms();

    let emit = |remote_session_id: Option<&str>,
                status: TransferStatus,
                files: &[FileTransferProgress],
                bps: f64,
                eta: Option<f64>,
                error: Option<String>| {
        let transferred_bytes: u64 = files.iter().map(|f| f.transferred_bytes).sum();
        let snap = TransferSnapshot {
            session_id: transfer_id.to_string(),
            remote_session_id: remote_session_id.map(|s| s.to_string()),
            direction: TransferDirection::Send,
            peer_alias: peer.alias.clone(),
            peer_fingerprint: peer.fingerprint.clone(),
            peer_device_type: peer.device_type,
            peer_device_model: peer.device_model.clone(),
            status,
            files: files.to_vec(),
            total_bytes,
            transferred_bytes,
            bytes_per_second: bps,
            eta_seconds: eta,
            started_at_ms,
            error,
            provider: DropProviderKind::LocalSend,
            share_protocol: ShareProtocol::LocalSend,
        };
        on_progress(snap.clone());
        snap
    };

    emit(
        None,
        TransferStatus::Connecting,
        &progress_list,
        0.0,
        None,
        None,
    );

    // 2. POST /api/localsend/v2/prepare-upload (direct, pinned TLS, zero redirects)
    let prepare_req = PrepareUploadRequest {
        info: self_info.clone(),
        files: files_meta,
    };
    let prepare_body = serde_json::to_vec(&prepare_req)
        .map_err(|e| format!("failed to serialize prepare-upload request: {}", e))?;

    let mut prepare_path = "/api/localsend/v2/prepare-upload".to_string();
    if let Some(p) = pin {
        if !p.is_empty() {
            prepare_path.push_str(&format!("?pin={}", p));
        }
    }

    let resp = match post_json_no_redirect(
        peer,
        &prepare_path,
        &prepare_body,
        allow_loopback,
        Some(&cancel_flag),
        Duration::from_secs(65),
    ) {
        Ok(r) => r,
        Err(err) => {
            let status = if cancel_flag.load(Ordering::Relaxed) {
                TransferStatus::Cancelled
            } else {
                TransferStatus::Failed
            };
            emit(None, status, &progress_list, 0.0, None, Some(err.clone()));
            return Err(err);
        }
    };

    match resp.status {
        204 => {
            return Ok(emit(
                None,
                TransferStatus::Completed,
                &progress_list,
                0.0,
                Some(0.0),
                None,
            ));
        }
        401 => {
            let err = "PIN required or invalid PIN".to_string();
            emit(
                None,
                TransferStatus::Failed,
                &progress_list,
                0.0,
                None,
                Some(err.clone()),
            );
            return Err(err);
        }
        403 => {
            let err = "Transfer rejected by recipient".to_string();
            emit(
                None,
                TransferStatus::Rejected,
                &progress_list,
                0.0,
                None,
                Some(err.clone()),
            );
            return Err(err);
        }
        409 => {
            let err = "Recipient is busy with another transfer".to_string();
            emit(
                None,
                TransferStatus::Failed,
                &progress_list,
                0.0,
                None,
                Some(err.clone()),
            );
            return Err(err);
        }
        429 => {
            let err = "Too many requests — please wait before retrying".to_string();
            emit(
                None,
                TransferStatus::Failed,
                &progress_list,
                0.0,
                None,
                Some(err.clone()),
            );
            return Err(err);
        }
        code if !(200..300).contains(&code) => {
            let err = format!("Recipient returned HTTP {}", code);
            emit(
                None,
                TransferStatus::Failed,
                &progress_list,
                0.0,
                None,
                Some(err.clone()),
            );
            return Err(err);
        }
        _ => {}
    }

    let prepared: PrepareUploadResponse = serde_json::from_slice(&resp.body)
        .map_err(|e| format!("invalid prepare-upload response: {}", e))?;
    let remote_session_id = prepared.session_id.clone();

    // 3. Stream each accepted file over pinned HTTPS/HTTP with bounded 64 KiB chunks
    let mut metrics = TransferMetrics::new(Instant::now());
    let mut cumulative_bytes: u64 = 0;

    for idx in 0..progress_list.len() {
        if cancel_flag.load(Ordering::Relaxed) {
            send_cancel_request(peer, &remote_session_id, allow_loopback);
            for f in &mut progress_list {
                if f.status != TransferStatus::Completed {
                    f.status = TransferStatus::Cancelled;
                }
            }
            return Ok(emit(
                Some(&remote_session_id),
                TransferStatus::Cancelled,
                &progress_list,
                0.0,
                None,
                None,
            ));
        }

        let file_id = progress_list[idx].file_id.clone();
        let file_total = progress_list[idx].total_bytes;

        let Some(token) = prepared.files.get(&file_id) else {
            progress_list[idx].status = TransferStatus::Rejected;
            continue;
        };
        let Some(path) = path_by_id.get(&file_id) else {
            continue;
        };

        progress_list[idx].status = TransferStatus::Transferring;
        let stream_res = stream_single_file(
            peer,
            &remote_session_id,
            &file_id,
            token,
            path,
            file_total,
            limits.stream_buffer_bytes,
            allow_loopback,
            &cancel_flag,
            |delta| {
                progress_list[idx].transferred_bytes += delta;
                cumulative_bytes += delta;
                let now = Instant::now();
                let bps = metrics.record(cumulative_bytes, now);
                if metrics.should_emit(now, false) {
                    let eta = metrics.eta_seconds(cumulative_bytes, total_bytes);
                    emit(
                        Some(&remote_session_id),
                        TransferStatus::Transferring,
                        &progress_list,
                        bps,
                        eta,
                        None,
                    );
                }
            },
        );

        match stream_res {
            Ok(()) => {
                progress_list[idx].status = TransferStatus::Completed;
            }
            Err(StreamError::Cancelled) => {
                send_cancel_request(peer, &remote_session_id, allow_loopback);
                for f in &mut progress_list {
                    if f.status != TransferStatus::Completed {
                        f.status = TransferStatus::Cancelled;
                    }
                }
                return Ok(emit(
                    Some(&remote_session_id),
                    TransferStatus::Cancelled,
                    &progress_list,
                    0.0,
                    None,
                    None,
                ));
            }
            Err(StreamError::Message(msg)) => {
                progress_list[idx].status = TransferStatus::Failed;
                progress_list[idx].error = Some(msg.clone());
                emit(
                    Some(&remote_session_id),
                    TransferStatus::Failed,
                    &progress_list,
                    metrics.bytes_per_second(),
                    None,
                    Some(msg.clone()),
                );
                return Err(msg);
            }
        }
    }

    Ok(emit(
        Some(&remote_session_id),
        TransferStatus::Completed,
        &progress_list,
        metrics.bytes_per_second(),
        Some(0.0),
        None,
    ))
}

enum StreamError {
    Cancelled,
    Message(String),
}

#[allow(clippy::too_many_arguments)]
fn stream_single_file<F>(
    peer: &DiscoveredPeer,
    remote_session_id: &str,
    file_id: &str,
    token: &str,
    path: &Path,
    total_size: u64,
    buffer_size: usize,
    allow_loopback: bool,
    cancel_flag: &Arc<AtomicBool>,
    mut on_chunk: F,
) -> Result<(), StreamError>
where
    F: FnMut(u64),
{
    let (mut stream, ip) = connect_peer(peer, allow_loopback).map_err(StreamError::Message)?;
    let host_header = match ip {
        IpAddr::V4(_) => format!("{}:{}", ip, peer.port),
        IpAddr::V6(_) => format!("[{}]:{}", ip, peer.port),
    };

    let header = format!(
        "POST /api/localsend/v2/upload?sessionId={}&fileId={}&token={} HTTP/1.1\r\n\
         Host: {}\r\n\
         Content-Type: application/octet-stream\r\n\
         Content-Length: {}\r\n\
         Connection: close\r\n\r\n",
        remote_session_id, file_id, token, host_header, total_size
    );
    write_all_cancellable(
        &mut stream,
        header.as_bytes(),
        Some(cancel_flag),
        Duration::from_secs(10),
    )
    .map_err(|e| {
        if cancel_flag.load(Ordering::Relaxed) {
            StreamError::Cancelled
        } else {
            StreamError::Message(e)
        }
    })?;

    let file =
        File::open(path).map_err(|e| StreamError::Message(format!("open file failed: {}", e)))?;
    let mut reader = BufReader::with_capacity(buffer_size, file);
    let mut buf = vec![0u8; buffer_size];

    loop {
        if cancel_flag.load(Ordering::Relaxed) {
            return Err(StreamError::Cancelled);
        }
        let n = reader
            .read(&mut buf)
            .map_err(|e| StreamError::Message(format!("read file failed: {}", e)))?;
        if n == 0 {
            break;
        }
        write_all_cancellable(
            &mut stream,
            &buf[..n],
            Some(cancel_flag),
            Duration::from_secs(30),
        )
        .map_err(|e| {
            if cancel_flag.load(Ordering::Relaxed) {
                StreamError::Cancelled
            } else {
                StreamError::Message(e)
            }
        })?;
        on_chunk(n as u64);
    }
    let _ = stream.flush();

    let resp = read_http_response(&mut stream, Some(cancel_flag), Duration::from_secs(30))
        .map_err(|e| {
            if cancel_flag.load(Ordering::Relaxed) {
                StreamError::Cancelled
            } else {
                StreamError::Message(e)
            }
        })?;

    if (300..400).contains(&resp.status) {
        return Err(StreamError::Message(format!(
            "HTTP redirect ({}) rejected on upload",
            resp.status
        )));
    }
    if (200..300).contains(&resp.status) {
        Ok(())
    } else if resp.status == 422 {
        Err(StreamError::Message(
            "Receiver reported SHA-256 checksum mismatch".to_string(),
        ))
    } else {
        Err(StreamError::Message(format!(
            "Upload rejected with HTTP {}",
            resp.status
        )))
    }
}

fn write_all_cancellable<W: Write>(
    writer: &mut W,
    mut data: &[u8],
    cancel_flag: Option<&Arc<AtomicBool>>,
    timeout: Duration,
) -> Result<(), String> {
    let deadline = Instant::now() + timeout;
    while !data.is_empty() {
        if cancel_flag
            .map(|f| f.load(Ordering::Relaxed))
            .unwrap_or(false)
        {
            return Err("Transfer cancelled".to_string());
        }
        if Instant::now() >= deadline {
            return Err("Socket write timed out".to_string());
        }
        match writer.write(data) {
            Ok(0) => return Err("Peer closed connection during write".to_string()),
            Ok(n) => data = &data[n..],
            Err(e)
                if e.kind() == io::ErrorKind::WouldBlock
                    || e.kind() == io::ErrorKind::TimedOut
                    || e.kind() == io::ErrorKind::Interrupted =>
            {
                continue;
            }
            Err(e) => return Err(format!("socket write failed: {}", e)),
        }
    }
    Ok(())
}

fn read_http_response<R: Read>(
    reader: &mut R,
    cancel_flag: Option<&Arc<AtomicBool>>,
    timeout: Duration,
) -> Result<RawHttpResponse, String> {
    let deadline = Instant::now() + timeout;
    let mut buf = Vec::with_capacity(1024);
    let mut chunk = [0u8; 2048];
    let header_end;

    loop {
        if cancel_flag
            .map(|f| f.load(Ordering::Relaxed))
            .unwrap_or(false)
        {
            return Err("Transfer cancelled".to_string());
        }
        if Instant::now() >= deadline {
            return Err("Timed out waiting for peer response".to_string());
        }
        if let Some(pos) = find_header_end(&buf) {
            header_end = pos;
            break;
        }
        if buf.len() >= MAX_RESPONSE_HEADER_BYTES {
            return Err("Peer response headers exceeded limit".to_string());
        }
        match reader.read(&mut chunk) {
            Ok(0) => return Err("Peer closed connection before response headers".to_string()),
            Ok(n) => buf.extend_from_slice(&chunk[..n]),
            Err(e)
                if e.kind() == io::ErrorKind::WouldBlock
                    || e.kind() == io::ErrorKind::TimedOut
                    || e.kind() == io::ErrorKind::Interrupted =>
            {
                continue;
            }
            Err(e) => return Err(format!("response read error: {}", e)),
        }
    }

    let head_text = String::from_utf8_lossy(&buf[..header_end]);
    let mut lines = head_text.split("\r\n");
    let status_line = lines
        .next()
        .ok_or_else(|| "Empty HTTP response".to_string())?;
    let status = status_line
        .split_whitespace()
        .nth(1)
        .and_then(|s| s.parse::<u16>().ok())
        .ok_or_else(|| "Malformed HTTP status line".to_string())?;

    let mut content_length: Option<usize> = None;
    for line in lines {
        if let Some((k, v)) = line.split_once(':') {
            if k.trim().eq_ignore_ascii_case("content-length") {
                if let Ok(len) = v.trim().parse::<usize>() {
                    if len > MAX_RESPONSE_BODY_BYTES {
                        return Err("Peer response body exceeded limit".to_string());
                    }
                    content_length = Some(len);
                }
            }
        }
    }

    let mut body = buf[(header_end + 4)..].to_vec();
    if let Some(expected_len) = content_length {
        while body.len() < expected_len {
            if cancel_flag
                .map(|f| f.load(Ordering::Relaxed))
                .unwrap_or(false)
            {
                return Err("Transfer cancelled".to_string());
            }
            if Instant::now() >= deadline {
                return Err("Timed out reading peer response body".to_string());
            }
            match reader.read(&mut chunk) {
                Ok(0) => break,
                Ok(n) => {
                    let take = (expected_len - body.len()).min(n);
                    body.extend_from_slice(&chunk[..take]);
                }
                Err(e)
                    if e.kind() == io::ErrorKind::WouldBlock
                        || e.kind() == io::ErrorKind::TimedOut
                        || e.kind() == io::ErrorKind::Interrupted =>
                {
                    continue;
                }
                Err(e) => return Err(format!("response body read error: {}", e)),
            }
        }
        body.truncate(expected_len);
    }

    Ok(RawHttpResponse { status, body })
}

fn find_header_end(buf: &[u8]) -> Option<usize> {
    buf.windows(4).position(|w| w == b"\r\n\r\n")
}

fn hash_file_streaming(
    path: &Path,
    buffer_size: usize,
    cancel_flag: &Arc<AtomicBool>,
) -> Result<String, String> {
    let file = File::open(path).map_err(|e| format!("failed to open {:?}: {}", path, e))?;
    let mut reader = BufReader::with_capacity(buffer_size, file);
    let mut buf = vec![0u8; buffer_size];
    let mut hasher = Sha256::new();
    loop {
        if cancel_flag.load(Ordering::Relaxed) {
            return Err("Transfer cancelled".to_string());
        }
        let n = reader.read(&mut buf).map_err(|e| e.to_string())?;
        if n == 0 {
            break;
        }
        hasher.update(&buf[..n]);
    }
    Ok(hasher.finalize_hex())
}
