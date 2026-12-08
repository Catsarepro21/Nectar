//! Streaming LocalSend v2.2 sender client.

use crate::nectar_drop::discovery::now_ms;
use crate::nectar_drop::metrics::TransferMetrics;
use crate::nectar_drop::protocol::{
    DiscoveredPeer, FileMetadata, FileTransferProgress, PrepareUploadRequest,
    PrepareUploadResponse, RegisterRequest, TransferDirection, TransferSnapshot, TransferStatus,
    guess_mime_type,
};
use crate::nectar_drop::security::{generate_random_hex, Sha256, TransferLimits};
use std::collections::HashMap;
use std::fs::File;
use std::io::{BufReader, Read, Write};
use std::net::TcpStream;
use std::path::{Path, PathBuf};
use std::sync::atomic::{AtomicBool, Ordering};
use std::sync::Arc;
use std::time::{Duration, Instant};

pub fn send_files_to_peer<F>(
    self_info: &RegisterRequest,
    peer: &DiscoveredPeer,
    file_paths: &[PathBuf],
    pin: Option<&str>,
    limits: &TransferLimits,
    cancel_flag: Arc<AtomicBool>,
    on_progress: F,
) -> Result<TransferSnapshot, String>
where
    F: Fn(TransferSnapshot) + Send + Sync,
{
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
        let meta = std::fs::metadata(path)
            .map_err(|e| format!("cannot read {:?}: {}", path, e))?;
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
        let sha256 = hash_file_streaming(path, limits.stream_buffer_bytes)?;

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
    let temp_session_id = format!("pending-{}", generate_random_hex(6));

    let emit = |session_id: &str,
                status: TransferStatus,
                files: &[FileTransferProgress],
                bps: f64,
                eta: Option<f64>,
                error: Option<String>| {
        let transferred_bytes: u64 = files.iter().map(|f| f.transferred_bytes).sum();
        let snap = TransferSnapshot {
            session_id: session_id.to_string(),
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
        };
        on_progress(snap.clone());
        snap
    };

    emit(&temp_session_id, TransferStatus::Connecting, &progress_list, 0.0, None, None);

    let prepare_req = PrepareUploadRequest {
        info: self_info.clone(),
        files: files_meta,
    };
    let prepare_body = serde_json::to_vec(&prepare_req)
        .map_err(|e| format!("failed to serialize prepare-upload request: {}", e))?;

    let mut prepare_url = format!(
        "{}://{}:{}/api/localsend/v2/prepare-upload",
        peer.protocol.as_scheme(),
        peer.ip,
        peer.port
    );
    if let Some(p) = pin {
        if !p.is_empty() {
            prepare_url.push_str(&format!("?pin={}", p));
        }
    }

    let http_client = reqwest::blocking::Client::builder()
        .timeout(Duration::from_secs(65))
        .build()
        .map_err(|e| format!("failed to create HTTP client: {}", e))?;

    let resp = http_client
        .post(&prepare_url)
        .header("Content-Type", "application/json")
        .body(prepare_body)
        .send()
        .map_err(|e| format!("prepare-upload failed: {}", e))?;

    match resp.status().as_u16() {
        204 => {
            return Ok(emit(
                &temp_session_id,
                TransferStatus::Completed,
                &progress_list,
                0.0,
                Some(0.0),
                None,
            ));
        }
        401 => {
            let err = "PIN required or invalid PIN".to_string();
            emit(&temp_session_id, TransferStatus::Failed, &progress_list, 0.0, None, Some(err.clone()));
            return Err(err);
        }
        403 => {
            let err = "Transfer rejected by recipient".to_string();
            emit(&temp_session_id, TransferStatus::Rejected, &progress_list, 0.0, None, Some(err.clone()));
            return Err(err);
        }
        409 => {
            let err = "Recipient is busy with another transfer".to_string();
            emit(&temp_session_id, TransferStatus::Failed, &progress_list, 0.0, None, Some(err.clone()));
            return Err(err);
        }
        429 => {
            let err = "Too many requests — please wait before retrying".to_string();
            emit(&temp_session_id, TransferStatus::Failed, &progress_list, 0.0, None, Some(err.clone()));
            return Err(err);
        }
        code if !(200..300).contains(&code) => {
            let err = format!("Recipient returned HTTP {}", code);
            emit(&temp_session_id, TransferStatus::Failed, &progress_list, 0.0, None, Some(err.clone()));
            return Err(err);
        }
        _ => {}
    }

    let resp_bytes = resp
        .bytes()
        .map_err(|e| format!("failed to read prepare-upload response: {}", e))?;
    let prepared: PrepareUploadResponse = serde_json::from_slice(&resp_bytes)
        .map_err(|e| format!("invalid prepare-upload response: {}", e))?;
    let session_id = prepared.session_id.clone();

    let mut metrics = TransferMetrics::new(Instant::now());
    let mut cumulative_bytes: u64 = 0;

    for prog in &mut progress_list {
        if cancel_flag.load(Ordering::Relaxed) {
            send_cancel(&http_client, peer, &session_id);
            prog.status = TransferStatus::Cancelled;
            return Ok(emit(&session_id, TransferStatus::Cancelled, &progress_list, 0.0, None, None));
        }

        let Some(token) = prepared.files.get(&prog.file_id) else {
            prog.status = TransferStatus::Rejected;
            continue;
        };
        let Some(path) = path_by_id.get(&prog.file_id) else {
            continue;
        };

        prog.status = TransferStatus::Transferring;
        let stream_res = stream_single_file(
            peer,
            &session_id,
            &prog.file_id,
            token,
            path,
            prog.total_bytes,
            limits.stream_buffer_bytes,
            &cancel_flag,
            |delta| {
                prog.transferred_bytes += delta;
                cumulative_bytes += delta;
                let now = Instant::now();
                let bps = metrics.record(cumulative_bytes, now);
                if metrics.should_emit(now, false) {
                    let eta = metrics.eta_seconds(cumulative_bytes, total_bytes);
                    let snap = TransferSnapshot {
                        session_id: session_id.clone(),
                        direction: TransferDirection::Send,
                        peer_alias: peer.alias.clone(),
                        peer_fingerprint: peer.fingerprint.clone(),
                        peer_device_type: peer.device_type,
                        peer_device_model: peer.device_model.clone(),
                        status: TransferStatus::Transferring,
                        files: vec![prog.clone()],
                        total_bytes,
                        transferred_bytes: cumulative_bytes,
                        bytes_per_second: bps,
                        eta_seconds: eta,
                        started_at_ms,
                        error: None,
                    };
                    on_progress(snap);
                }
            },
        );

        match stream_res {
            Ok(()) => {
                prog.status = TransferStatus::Completed;
            }
            Err(StreamError::Cancelled) => {
                send_cancel(&http_client, peer, &session_id);
                prog.status = TransferStatus::Cancelled;
                return Ok(emit(&session_id, TransferStatus::Cancelled, &progress_list, 0.0, None, None));
            }
            Err(StreamError::Message(msg)) => {
                prog.status = TransferStatus::Failed;
                prog.error = Some(msg.clone());
                return Err(msg);
            }
        }
    }

    Ok(emit(
        &session_id,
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
    session_id: &str,
    file_id: &str,
    token: &str,
    path: &Path,
    total_size: u64,
    buffer_size: usize,
    cancel_flag: &Arc<AtomicBool>,
    mut on_chunk: F,
) -> Result<(), StreamError>
where
    F: FnMut(u64),
{
    let addr = format!("{}:{}", peer.ip, peer.port);
    let mut tcp = TcpStream::connect(&addr)
        .map_err(|e| StreamError::Message(format!("connect {} failed: {}", addr, e)))?;
    let _ = tcp.set_write_timeout(Some(Duration::from_secs(30)));
    let _ = tcp.set_read_timeout(Some(Duration::from_secs(30)));

    let header = format!(
        "POST /api/localsend/v2/upload?sessionId={}&fileId={}&token={} HTTP/1.1\r\n\
         Host: {}:{}\r\n\
         Content-Type: application/octet-stream\r\n\
         Content-Length: {}\r\n\
         Connection: close\r\n\r\n",
        session_id, file_id, token, peer.ip, peer.port, total_size
    );
    tcp.write_all(header.as_bytes())
        .map_err(|e| StreamError::Message(format!("write headers failed: {}", e)))?;

    let file = File::open(path)
        .map_err(|e| StreamError::Message(format!("open file failed: {}", e)))?;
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
        tcp.write_all(&buf[..n])
            .map_err(|e| StreamError::Message(format!("upload write failed: {}", e)))?;
        on_chunk(n as u64);
    }
    tcp.flush()
        .map_err(|e| StreamError::Message(format!("upload flush failed: {}", e)))?;

    let mut resp_buf = [0u8; 512];
    let n = tcp
        .read(&mut resp_buf)
        .map_err(|e| StreamError::Message(format!("read upload response failed: {}", e)))?;
    let resp_head = String::from_utf8_lossy(&resp_buf[..n]);
    let status_code = resp_head
        .lines()
        .next()
        .and_then(|l| l.split_whitespace().nth(1))
        .and_then(|c| c.parse::<u16>().ok())
        .unwrap_or(500);

    if (200..300).contains(&status_code) {
        Ok(())
    } else if status_code == 422 {
        Err(StreamError::Message("Receiver reported SHA-256 checksum mismatch".to_string()))
    } else {
        Err(StreamError::Message(format!("Upload rejected with HTTP {}", status_code)))
    }
}

fn send_cancel(client: &reqwest::blocking::Client, peer: &DiscoveredPeer, session_id: &str) {
    let url = format!(
        "{}://{}:{}/api/localsend/v2/cancel?sessionId={}",
        peer.protocol.as_scheme(),
        peer.ip,
        peer.port,
        session_id
    );
    let _ = client.post(&url).send();
}

fn hash_file_streaming(path: &Path, buffer_size: usize) -> Result<String, String> {
    let file = File::open(path).map_err(|e| format!("failed to open {:?}: {}", path, e))?;
    let mut reader = BufReader::with_capacity(buffer_size, file);
    let mut buf = vec![0u8; buffer_size];
    let mut hasher = Sha256::new();
    loop {
        let n = reader.read(&mut buf).map_err(|e| e.to_string())?;
        if n == 0 {
            break;
        }
        hasher.update(&buf[..n]);
    }
    Ok(hasher.finalize_hex())
}
