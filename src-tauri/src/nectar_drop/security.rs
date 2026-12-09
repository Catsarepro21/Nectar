//! Security primitives for Nectar Drop.

use crate::nectar_drop::tls::PeerAuthState;
use serde::{Deserialize, Serialize};
use std::collections::{HashMap, VecDeque};
use std::fs::{self, File};
use std::net::{IpAddr, Ipv4Addr, Ipv6Addr};
use std::path::{Path, PathBuf};
use std::time::{Duration, Instant, SystemTime, UNIX_EPOCH};

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct TransferLimits {
    pub max_header_bytes: usize,
    pub max_metadata_bytes: usize,
    pub max_files_per_session: usize,
    pub max_single_file_bytes: u64,
    pub max_session_total_bytes: u64,
    pub max_concurrent_connections: usize,
    pub max_concurrent_streams: usize,
    pub max_concurrent_outgoing_jobs: usize,
    pub max_retained_transfers: usize,
    pub stream_buffer_bytes: usize,
}

impl Default for TransferLimits {
    fn default() -> Self {
        Self {
            max_header_bytes: 16 * 1024,
            max_metadata_bytes: 256 * 1024,
            max_files_per_session: 500,
            max_single_file_bytes: 4 * 1024 * 1024 * 1024,
            max_session_total_bytes: 10 * 1024 * 1024 * 1024,
            max_concurrent_connections: 16,
            max_concurrent_streams: 4,
            max_concurrent_outgoing_jobs: 4,
            max_retained_transfers: 32,
            stream_buffer_bytes: 64 * 1024,
        }
    }
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub enum SecurityError {
    EmptyFilename,
    PathTraversalDetected,
    ForbiddenCharacter(char),
    BidiControlCharacter,
    ReservedWindowsName,
    FilenameTooLong,
    OutsideDestinationRoot,
    CollisionLimitExceeded,
    UnauthorizedDestination(String),
    Io(String),
}

impl std::fmt::Display for SecurityError {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        match self {
            Self::EmptyFilename => write!(f, "filename is empty"),
            Self::PathTraversalDetected => write!(f, "path traversal sequence rejected"),
            Self::ForbiddenCharacter(c) => write!(f, "forbidden character {:?} in filename", c),
            Self::BidiControlCharacter => {
                write!(f, "unicode bidirectional control character rejected")
            }
            Self::ReservedWindowsName => write!(f, "reserved Windows device name rejected"),
            Self::FilenameTooLong => write!(f, "filename exceeds maximum length"),
            Self::OutsideDestinationRoot => write!(f, "resolved path escapes download directory"),
            Self::CollisionLimitExceeded => write!(f, "too many filename collisions"),
            Self::UnauthorizedDestination(reason) => {
                write!(f, "unauthorized network destination: {}", reason)
            }
            Self::Io(e) => write!(f, "I/O error: {}", e),
        }
    }
}

impl std::error::Error for SecurityError {}

const MAX_FILENAME_CHARS: usize = 200;

const WINDOWS_RESERVED_NAMES: &[&str] = &[
    "CON", "PRN", "AUX", "NUL", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8",
    "COM9", "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
];

fn is_bidi_control(c: char) -> bool {
    matches!(
        c as u32,
        0x200E | 0x200F | 0x202A..=0x202E | 0x2066..=0x2069 | 0x061C
    )
}

pub fn validate_peer_destination(
    ip_str: &str,
    port: u16,
    allow_loopback: bool,
) -> Result<IpAddr, SecurityError> {
    if port < 1024 {
        return Err(SecurityError::UnauthorizedDestination(format!(
            "port {} is privileged or invalid",
            port
        )));
    }

    let ip: IpAddr = ip_str.trim().parse().map_err(|_| {
        SecurityError::UnauthorizedDestination("non-IP hostnames are forbidden".into())
    })?;

    let allowed = match ip {
        IpAddr::V4(v4) => is_allowed_ipv4(v4, allow_loopback),
        IpAddr::V6(v6) => is_allowed_ipv6(v6, allow_loopback),
    };

    if allowed {
        Ok(ip)
    } else {
        Err(SecurityError::UnauthorizedDestination(format!(
            "IP {} is outside permitted local network ranges",
            ip
        )))
    }
}

fn is_allowed_ipv4(ip: Ipv4Addr, allow_loopback: bool) -> bool {
    if ip.is_unspecified() || ip.is_broadcast() || ip.is_multicast() {
        return false;
    }
    if ip.is_loopback() {
        return allow_loopback;
    }
    if ip.is_private() {
        return true;
    }
    if ip.is_link_local() {
        let octets = ip.octets();
        if (octets[2] == 169 && octets[3] == 254) || (octets[2] == 170 && octets[3] == 2) {
            return false;
        }
        return true;
    }
    false
}

fn is_allowed_ipv6(ip: Ipv6Addr, allow_loopback: bool) -> bool {
    if ip.is_unspecified() || ip.is_multicast() {
        return false;
    }
    if let Some(mapped_v4) = ip.to_ipv4_mapped() {
        return is_allowed_ipv4(mapped_v4, allow_loopback);
    }
    if ip.is_loopback() {
        return allow_loopback;
    }
    let seg0 = ip.segments()[0];
    let is_ula = (seg0 & 0xfe00) == 0xfc00;
    let is_link_local = (seg0 & 0xffc0) == 0xfe80;
    is_ula || is_link_local
}

pub fn validate_filename(raw: &str) -> Result<String, SecurityError> {
    if raw.is_empty() {
        return Err(SecurityError::EmptyFilename);
    }
    if raw.chars().count() > MAX_FILENAME_CHARS {
        return Err(SecurityError::FilenameTooLong);
    }
    if raw == "." || raw == ".." || raw.contains("..") {
        return Err(SecurityError::PathTraversalDetected);
    }

    for c in raw.chars() {
        if c == '/' || c == '\\' {
            return Err(SecurityError::PathTraversalDetected);
        }
        if is_bidi_control(c) {
            return Err(SecurityError::BidiControlCharacter);
        }
        if (c as u32) < 0x20 || (c as u32) == 0x7F {
            return Err(SecurityError::ForbiddenCharacter(c));
        }
        if matches!(c, '<' | '>' | ':' | '"' | '|' | '?' | '*') {
            return Err(SecurityError::ForbiddenCharacter(c));
        }
    }

    let trimmed = raw.trim();
    if trimmed.is_empty() || trimmed != raw {
        return Err(SecurityError::ForbiddenCharacter(' '));
    }
    if raw.ends_with('.') {
        return Err(SecurityError::ForbiddenCharacter('.'));
    }

    let stem = raw.split('.').next().unwrap_or(raw).to_ascii_uppercase();
    if WINDOWS_RESERVED_NAMES.contains(&stem.as_str()) {
        return Err(SecurityError::ReservedWindowsName);
    }

    Ok(raw.to_string())
}

fn split_stem_ext(name: &str) -> (&str, &str) {
    match name.rfind('.') {
        Some(idx) if idx > 0 => (&name[..idx], &name[idx..]),
        _ => (name, ""),
    }
}

pub struct PartFileGuard {
    path: PathBuf,
    armed: bool,
}

impl PartFileGuard {
    pub fn create(
        download_dir: &Path,
        session_prefix: &str,
    ) -> Result<(Self, File), SecurityError> {
        fs::create_dir_all(download_dir).map_err(|e| SecurityError::Io(e.to_string()))?;
        let prefix: String = session_prefix
            .chars()
            .filter(|c| c.is_ascii_alphanumeric())
            .take(8)
            .collect();
        let path = download_dir.join(format!(
            ".nectar-drop-{}-{}.part",
            if prefix.is_empty() { "sess" } else { &prefix },
            generate_random_hex(8)
        ));
        let file = File::create(&path).map_err(|e| SecurityError::Io(e.to_string()))?;
        Ok((Self { path, armed: true }, file))
    }

    pub fn path(&self) -> &Path {
        &self.path
    }

    pub fn disarm(&mut self) {
        self.armed = false;
    }
}

impl Drop for PartFileGuard {
    fn drop(&mut self) {
        if self.armed {
            let _ = fs::remove_file(&self.path);
        }
    }
}

pub fn sweep_stale_part_files(download_dir: &Path) {
    let Ok(entries) = fs::read_dir(download_dir) else {
        return;
    };
    for entry in entries.flatten() {
        let name = entry.file_name();
        let name_str = name.to_string_lossy();
        if name_str.starts_with(".nectar-drop-") && name_str.ends_with(".part") {
            let _ = fs::remove_file(entry.path());
        }
    }
}

pub fn atomic_finalize_without_overwrite(
    download_dir: &Path,
    raw_filename: &str,
    part_path: &Path,
) -> Result<PathBuf, SecurityError> {
    let safe_name = validate_filename(raw_filename)?;
    fs::create_dir_all(download_dir).map_err(|e| SecurityError::Io(e.to_string()))?;
    let canon_root =
        fs::canonicalize(download_dir).map_err(|e| SecurityError::Io(e.to_string()))?;

    let (stem, ext) = split_stem_ext(&safe_name);
    for attempt in 0..10_000u32 {
        let candidate_name = if attempt == 0 {
            safe_name.clone()
        } else {
            format!("{} ({}){}", stem, attempt, ext)
        };
        let candidate_path = canon_root.join(&candidate_name);

        if candidate_path.parent() != Some(canon_root.as_path()) {
            return Err(SecurityError::OutsideDestinationRoot);
        }

        match try_atomic_move_no_replace(part_path, &candidate_path) {
            Ok(()) => return Ok(candidate_path),
            Err(AtomicMoveError::AlreadyExists) => continue,
            Err(AtomicMoveError::Io(msg)) => return Err(SecurityError::Io(msg)),
        }
    }

    Err(SecurityError::CollisionLimitExceeded)
}

enum AtomicMoveError {
    AlreadyExists,
    Io(String),
}

fn try_atomic_move_no_replace(src: &Path, dst: &Path) -> Result<(), AtomicMoveError> {
    #[cfg(unix)]
    {
        match fs::hard_link(src, dst) {
            Ok(()) => {
                let _ = fs::remove_file(src);
                Ok(())
            }
            Err(e) if e.kind() == std::io::ErrorKind::AlreadyExists => {
                Err(AtomicMoveError::AlreadyExists)
            }
            Err(e) => Err(AtomicMoveError::Io(e.to_string())),
        }
    }

    #[cfg(windows)]
    {
        use std::os::windows::ffi::OsStrExt;
        use windows::core::PCWSTR;
        use windows::Win32::Foundation::{ERROR_ALREADY_EXISTS, ERROR_FILE_EXISTS};
        use windows::Win32::Storage::FileSystem::{MoveFileExW, MOVEFILE_WRITE_THROUGH};

        let src_w: Vec<u16> = src.as_os_str().encode_wide().chain(Some(0)).collect();
        let dst_w: Vec<u16> = dst.as_os_str().encode_wide().chain(Some(0)).collect();

        // Intentionally omit replace-existing flag so Windows rejects collisions atomically.
        let res = unsafe {
            MoveFileExW(
                PCWSTR::from_raw(src_w.as_ptr()),
                PCWSTR::from_raw(dst_w.as_ptr()),
                MOVEFILE_WRITE_THROUGH,
            )
        };
        match res {
            Ok(()) => Ok(()),
            Err(err) => {
                let code = err.code().0 as u32 & 0xFFFF;
                if code == ERROR_ALREADY_EXISTS.0 || code == ERROR_FILE_EXISTS.0 {
                    Err(AtomicMoveError::AlreadyExists)
                } else {
                    Err(AtomicMoveError::Io(err.to_string()))
                }
            }
        }
    }
}

pub fn constant_time_eq(a: &[u8], b: &[u8]) -> bool {
    if a.len() != b.len() {
        return false;
    }
    let mut diff: u8 = 0;
    for (x, y) in a.iter().zip(b.iter()) {
        diff |= x ^ y;
    }
    diff == 0
}

pub fn generate_random_hex(byte_len: usize) -> String {
    let mut bytes = vec![0u8; byte_len];
    fill_os_random(&mut bytes);
    bytes_to_hex(&bytes)
}

fn fill_os_random(buf: &mut [u8]) {
    #[cfg(unix)]
    {
        use std::io::Read;
        if let Ok(mut f) = File::open("/dev/urandom") {
            if f.read_exact(buf).is_ok() {
                return;
            }
        }
    }

    #[cfg(windows)]
    {
        use windows::Win32::Security::Cryptography::{
            BCryptGenRandom, BCRYPT_USE_SYSTEM_PREFERRED_RNG,
        };
        let status = unsafe { BCryptGenRandom(None, buf, BCRYPT_USE_SYSTEM_PREFERRED_RNG) };
        if status.is_ok() {
            return;
        }
    }

    let mut hasher = Sha256::new();
    let nanos = SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .map(|d| d.as_nanos())
        .unwrap_or(0);
    hasher.update(&nanos.to_le_bytes());
    hasher.update(&std::process::id().to_le_bytes());
    let mut offset = 0;
    let mut counter: u64 = 0;
    while offset < buf.len() {
        let mut h = hasher.clone();
        h.update(&counter.to_le_bytes());
        let digest = h.finalize();
        let take = (buf.len() - offset).min(digest.len());
        buf[offset..offset + take].copy_from_slice(&digest[..take]);
        offset += take;
        counter += 1;
    }
}

pub fn bytes_to_hex(bytes: &[u8]) -> String {
    const HEX: &[u8; 16] = b"0123456789abcdef";
    let mut out = String::with_capacity(bytes.len() * 2);
    for &b in bytes {
        out.push(HEX[(b >> 4) as usize] as char);
        out.push(HEX[(b & 0x0f) as usize] as char);
    }
    out
}

#[derive(Debug)]
pub struct IpRateLimiter {
    window: Duration,
    max_requests: usize,
    max_tracked_ips: usize,
    entries: HashMap<IpAddr, VecDeque<Instant>>,
}

impl IpRateLimiter {
    pub fn new(window: Duration, max_requests: usize, max_tracked_ips: usize) -> Self {
        Self {
            window,
            max_requests,
            max_tracked_ips,
            entries: HashMap::new(),
        }
    }

    pub fn check_and_record(&mut self, ip: IpAddr, now: Instant) -> bool {
        let cutoff = now.checked_sub(self.window).unwrap_or(now);

        if self.entries.len() >= self.max_tracked_ips && !self.entries.contains_key(&ip) {
            self.entries.retain(|_, q| {
                while let Some(&front) = q.front() {
                    if front < cutoff {
                        q.pop_front();
                    } else {
                        break;
                    }
                }
                !q.is_empty()
            });
            if self.entries.len() >= self.max_tracked_ips {
                if let Some(oldest_ip) = self
                    .entries
                    .iter()
                    .min_by_key(|(_, q)| q.back().copied().unwrap_or(now))
                    .map(|(k, _)| *k)
                {
                    self.entries.remove(&oldest_ip);
                }
            }
        }

        let queue = self.entries.entry(ip).or_default();
        while let Some(&front) = queue.front() {
            if front < cutoff {
                queue.pop_front();
            } else {
                break;
            }
        }
        if queue.len() >= self.max_requests {
            return false;
        }
        queue.push_back(now);
        true
    }
}

#[derive(Debug, Clone, Serialize, Deserialize, PartialEq, Eq)]
#[serde(rename_all = "camelCase")]
pub struct TrustedDevice {
    pub fingerprint: String,
    pub alias: String,
    pub device_model: Option<String>,
    pub auto_accept: bool,
    pub added_at_ms: u64,
}

#[derive(Debug, Default)]
pub struct TrustedDeviceStore {
    devices: HashMap<String, TrustedDevice>,
    storage_path: Option<PathBuf>,
}

const MAX_TRUSTED_DEVICES: usize = 64;

impl TrustedDeviceStore {
    pub fn load(path: Option<PathBuf>) -> Self {
        let mut store = Self {
            devices: HashMap::new(),
            storage_path: path.clone(),
        };
        if let Some(p) = path {
            if let Ok(raw) = fs::read_to_string(&p) {
                if let Ok(list) = serde_json::from_str::<Vec<TrustedDevice>>(&raw) {
                    for dev in list.into_iter().take(MAX_TRUSTED_DEVICES) {
                        store.devices.insert(dev.fingerprint.clone(), dev);
                    }
                }
            }
        }
        store
    }

    pub fn is_trusted(&self, fingerprint: &str) -> bool {
        self.devices.contains_key(fingerprint)
    }

    pub fn can_auto_accept(&self, auth: &PeerAuthState) -> bool {
        let Some(verified_fp) = auth.verified_fingerprint() else {
            return false;
        };
        self.devices.iter().any(|(fp, dev)| {
            dev.auto_accept && constant_time_eq(fp.as_bytes(), verified_fp.as_bytes())
        })
    }

    pub fn list(&self) -> Vec<TrustedDevice> {
        let mut out: Vec<_> = self.devices.values().cloned().collect();
        out.sort_by_key(|d| std::cmp::Reverse(d.added_at_ms));
        out
    }

    pub fn upsert(&mut self, device: TrustedDevice) -> Result<(), String> {
        if self.devices.len() >= MAX_TRUSTED_DEVICES
            && !self.devices.contains_key(&device.fingerprint)
        {
            return Err("trusted device limit reached (64)".to_string());
        }
        self.devices.insert(device.fingerprint.clone(), device);
        self.persist()
    }

    pub fn remove(&mut self, fingerprint: &str) -> Result<bool, String> {
        let removed = self.devices.remove(fingerprint).is_some();
        if removed {
            self.persist()?;
        }
        Ok(removed)
    }

    fn persist(&self) -> Result<(), String> {
        let Some(path) = &self.storage_path else {
            return Ok(());
        };
        if let Some(parent) = path.parent() {
            fs::create_dir_all(parent).map_err(|e| e.to_string())?;
        }
        let json = serde_json::to_string_pretty(&self.list()).map_err(|e| e.to_string())?;
        let tmp = path.with_extension("json.tmp");
        fs::write(&tmp, json).map_err(|e| e.to_string())?;
        fs::rename(&tmp, path).map_err(|e| e.to_string())?;
        Ok(())
    }
}

#[derive(Debug, Clone)]
pub struct Sha256 {
    state: [u32; 8],
    buffer: [u8; 64],
    buffer_len: usize,
    total_bytes: u64,
}

const SHA256_K: [u32; 64] = [
    0x428a2f98, 0x71374491, 0xb5c0fbcf, 0xe9b5dba5, 0x3956c25b, 0x59f111f1, 0x923f82a4, 0xab1c5ed5,
    0xd807aa98, 0x12835b01, 0x243185be, 0x550c7dc3, 0x72be5d74, 0x80deb1fe, 0x9bdc06a7, 0xc19bf174,
    0xe49b69c1, 0xefbe4786, 0x0fc19dc6, 0x240ca1cc, 0x2de92c6f, 0x4a7484aa, 0x5cb0a9dc, 0x76f988da,
    0x983e5152, 0xa831c66d, 0xb00327c8, 0xbf597fc7, 0xc6e00bf3, 0xd5a79147, 0x06ca6351, 0x14292967,
    0x27b70a85, 0x2e1b2138, 0x4d2c6dfc, 0x53380d13, 0x650a7354, 0x766a0abb, 0x81c2c92e, 0x92722c85,
    0xa2bfe8a1, 0xa81a664b, 0xc24b8b70, 0xc76c51a3, 0xd192e819, 0xd6990624, 0xf40e3585, 0x106aa070,
    0x19a4c116, 0x1e376c08, 0x2748774c, 0x34b0bcb5, 0x391c0cb3, 0x4ed8aa4a, 0x5b9cca4f, 0x682e6ff3,
    0x748f82ee, 0x78a5636f, 0x84c87814, 0x8cc70208, 0x90befffa, 0xa4506ceb, 0xbef9a3f7, 0xc67178f2,
];

impl Default for Sha256 {
    fn default() -> Self {
        Self::new()
    }
}

impl Sha256 {
    pub fn new() -> Self {
        Self {
            state: [
                0x6a09e667, 0xbb67ae85, 0x3c6ef372, 0xa54ff53a, 0x510e527f, 0x9b05688c, 0x1f83d9ab,
                0x5be0cd19,
            ],
            buffer: [0u8; 64],
            buffer_len: 0,
            total_bytes: 0,
        }
    }

    pub fn update(&mut self, mut input: &[u8]) {
        self.total_bytes = self.total_bytes.wrapping_add(input.len() as u64);
        if self.buffer_len > 0 {
            let need = 64 - self.buffer_len;
            let take = need.min(input.len());
            self.buffer[self.buffer_len..self.buffer_len + take].copy_from_slice(&input[..take]);
            self.buffer_len += take;
            input = &input[take..];
            if self.buffer_len == 64 {
                let block = self.buffer;
                self.compress(&block);
                self.buffer_len = 0;
            }
        }
        while input.len() >= 64 {
            let mut block = [0u8; 64];
            block.copy_from_slice(&input[..64]);
            self.compress(&block);
            input = &input[64..];
        }
        if !input.is_empty() {
            self.buffer[..input.len()].copy_from_slice(input);
            self.buffer_len = input.len();
        }
    }

    pub fn finalize(mut self) -> [u8; 32] {
        let bit_len = self.total_bytes.wrapping_mul(8);
        self.buffer[self.buffer_len] = 0x80;
        self.buffer_len += 1;
        if self.buffer_len > 56 {
            for b in &mut self.buffer[self.buffer_len..64] {
                *b = 0;
            }
            let block = self.buffer;
            self.compress(&block);
            self.buffer = [0u8; 64];
            self.buffer_len = 0;
        } else {
            for b in &mut self.buffer[self.buffer_len..56] {
                *b = 0;
            }
        }
        self.buffer[56..64].copy_from_slice(&bit_len.to_be_bytes());
        let block = self.buffer;
        self.compress(&block);

        let mut out = [0u8; 32];
        for (i, &word) in self.state.iter().enumerate() {
            out[i * 4..(i + 1) * 4].copy_from_slice(&word.to_be_bytes());
        }
        out
    }

    pub fn finalize_hex(self) -> String {
        bytes_to_hex(&self.finalize())
    }

    fn compress(&mut self, block: &[u8; 64]) {
        let mut w = [0u32; 64];
        for i in 0..16 {
            w[i] = u32::from_be_bytes([
                block[i * 4],
                block[i * 4 + 1],
                block[i * 4 + 2],
                block[i * 4 + 3],
            ]);
        }
        for i in 16..64 {
            let s0 = w[i - 15].rotate_right(7) ^ w[i - 15].rotate_right(18) ^ (w[i - 15] >> 3);
            let s1 = w[i - 2].rotate_right(17) ^ w[i - 2].rotate_right(19) ^ (w[i - 2] >> 10);
            w[i] = w[i - 16]
                .wrapping_add(s0)
                .wrapping_add(w[i - 7])
                .wrapping_add(s1);
        }

        let [mut a, mut b, mut c, mut d, mut e, mut f, mut g, mut h] = self.state;
        for i in 0..64 {
            let s1 = e.rotate_right(6) ^ e.rotate_right(11) ^ e.rotate_right(25);
            let ch = (e & f) ^ ((!e) & g);
            let temp1 = h
                .wrapping_add(s1)
                .wrapping_add(ch)
                .wrapping_add(SHA256_K[i])
                .wrapping_add(w[i]);
            let s0 = a.rotate_right(2) ^ a.rotate_right(13) ^ a.rotate_right(22);
            let maj = (a & b) ^ (a & c) ^ (b & c);
            let temp2 = s0.wrapping_add(maj);

            h = g;
            g = f;
            f = e;
            e = d.wrapping_add(temp1);
            d = c;
            c = b;
            b = a;
            a = temp1.wrapping_add(temp2);
        }

        self.state[0] = self.state[0].wrapping_add(a);
        self.state[1] = self.state[1].wrapping_add(b);
        self.state[2] = self.state[2].wrapping_add(c);
        self.state[3] = self.state[3].wrapping_add(d);
        self.state[4] = self.state[4].wrapping_add(e);
        self.state[5] = self.state[5].wrapping_add(f);
        self.state[6] = self.state[6].wrapping_add(g);
        self.state[7] = self.state[7].wrapping_add(h);
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::io::Write;

    #[test]
    fn rejects_unauthorized_destinations_and_allows_lan() {
        assert!(validate_peer_destination("192.168.1.42", 53317, false).is_ok());
        assert!(validate_peer_destination("10.0.0.15", 53317, false).is_ok());
        assert!(validate_peer_destination("172.16.5.9", 53317, false).is_ok());
        assert!(validate_peer_destination("fe80::1", 53317, false).is_ok());
        assert!(validate_peer_destination("fd12:3456::1", 53317, false).is_ok());
        assert!(validate_peer_destination("8.8.8.8", 53317, false).is_err());
        assert!(validate_peer_destination("169.254.169.254", 53317, false).is_err());
        assert!(validate_peer_destination("224.0.0.167", 53317, false).is_err());
        assert!(validate_peer_destination("0.0.0.0", 53317, false).is_err());
        assert!(validate_peer_destination("example.com", 53317, false).is_err());
        assert!(validate_peer_destination("192.168.1.42", 80, false).is_err());
        assert!(validate_peer_destination("127.0.0.1", 53317, false).is_err());
        assert!(validate_peer_destination("127.0.0.1", 53317, true).is_ok());
    }

    #[test]
    fn never_auto_accepts_unauthenticated_fingerprint() {
        let mut store = TrustedDeviceStore::default();
        store
            .upsert(TrustedDevice {
                fingerprint: "a".repeat(64),
                alias: "iPhone".into(),
                device_model: Some("iPhone".into()),
                auto_accept: true,
                added_at_ms: 1,
            })
            .unwrap();
        assert!(!store.can_auto_accept(&PeerAuthState::Unauthenticated));
        assert!(
            store.can_auto_accept(&PeerAuthState::CryptographicallyVerified {
                cert_fingerprint: "a".repeat(64),
            })
        );
    }

    #[test]
    fn part_file_guard_deletes_incomplete_file_on_drop() {
        let dir = std::env::temp_dir().join(format!("nd_part_guard_{}", generate_random_hex(6)));
        let part_path = {
            let (guard, mut f) = PartFileGuard::create(&dir, "sess1").unwrap();
            f.write_all(b"partial").unwrap();
            guard.path().to_path_buf()
        };
        assert!(!part_path.exists());
        let _ = fs::remove_dir_all(&dir);
    }
}
