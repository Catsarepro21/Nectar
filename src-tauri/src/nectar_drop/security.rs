//! Security primitives for Nectar Drop:
//! - Malicious filename & path traversal defense (Windows + cross-platform)
//! - Atomic overwrite-safe file allocation (no TOCTOU races)
//! - Streaming FIPS 180-4 SHA-256 verification (O(1) RAM, zero external crates)
//! - Constant-time token / PIN comparison
//! - Bounded per-IP rate limiter (zero memory leaks)
//! - Trusted devices allowlist with fingerprint pinning

use serde::{Deserialize, Serialize};
use std::collections::{HashMap, VecDeque};
use std::fs::{self, File, OpenOptions};
use std::net::IpAddr;
use std::path::{Path, PathBuf};
use std::time::{Duration, Instant, SystemTime, UNIX_EPOCH};

/// Hard resource & security limits enforced across HTTP parsing and streaming.
#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct TransferLimits {
    /// Maximum HTTP request header block size in bytes (prevents header DoS).
    pub max_header_bytes: usize,
    /// Maximum JSON metadata body size for `/register` and `/prepare-upload`.
    pub max_metadata_bytes: usize,
    /// Maximum number of files permitted in a single transfer session.
    pub max_files_per_session: usize,
    /// Maximum single-file size in bytes (default: 4 GiB).
    pub max_single_file_bytes: u64,
    /// Maximum aggregate session size in bytes (default: 10 GiB).
    pub max_session_total_bytes: u64,
    /// Maximum simultaneous upload streams per session.
    pub max_concurrent_streams: usize,
    /// Bounded streaming I/O buffer size (64 KiB — prevents unbounded RAM buffering).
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
            max_concurrent_streams: 4,
            stream_buffer_bytes: 64 * 1024,
        }
    }
}

/// Errors produced when validating incoming filenames or paths.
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
    Io(String),
}

impl std::fmt::Display for SecurityError {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        match self {
            Self::EmptyFilename => write!(f, "filename is empty"),
            Self::PathTraversalDetected => write!(f, "path traversal sequence rejected"),
            Self::ForbiddenCharacter(c) => write!(f, "forbidden character {:?} in filename", c),
            Self::BidiControlCharacter => write!(f, "unicode bidirectional control character rejected"),
            Self::ReservedWindowsName => write!(f, "reserved Windows device name rejected"),
            Self::FilenameTooLong => write!(f, "filename exceeds maximum length"),
            Self::OutsideDestinationRoot => write!(f, "resolved path escapes download directory"),
            Self::CollisionLimitExceeded => write!(f, "too many filename collisions"),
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

/// Strictly validates a single incoming filename (no directory components allowed).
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

/// Atomically creates a brand-new file inside `download_dir` without ever overwriting
/// an existing file (eliminates TOCTOU race conditions via `create_new(true)`).
pub fn allocate_unique_file(
    download_dir: &Path,
    raw_filename: &str,
) -> Result<(PathBuf, File), SecurityError> {
    let safe_name = validate_filename(raw_filename)?;
    fs::create_dir_all(download_dir).map_err(|e| SecurityError::Io(e.to_string()))?;
    let canon_root = fs::canonicalize(download_dir).map_err(|e| SecurityError::Io(e.to_string()))?;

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

        match OpenOptions::new()
            .write(true)
            .create_new(true)
            .open(&candidate_path)
        {
            Ok(file) => return Ok((candidate_path, file)),
            Err(err) if err.kind() == std::io::ErrorKind::AlreadyExists => continue,
            Err(err) => return Err(SecurityError::Io(err.to_string())),
        }
    }

    Err(SecurityError::CollisionLimitExceeded)
}

/// Constant-time equality comparison for PINs and per-file tokens.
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

/// Generates a cryptographically strong random hex token of `byte_len * 2` characters.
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

/// Bounded per-IP sliding-window rate limiter to protect `/prepare-upload` and PIN entry.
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

/// A user-approved trusted peer pinned by LocalSend fingerprint.
#[derive(Debug, Clone, Serialize, Deserialize, PartialEq, Eq)]
#[serde(rename_all = "camelCase")]
pub struct TrustedDevice {
    pub fingerprint: String,
    pub alias: String,
    pub device_model: Option<String>,
    pub auto_accept: bool,
    pub added_at_ms: u64,
}

/// Bounded trusted-device allowlist. Persists only on explicit mutation (no periodic disk writes).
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

    pub fn should_auto_accept(&self, fingerprint: &str) -> bool {
        self.devices
            .get(fingerprint)
            .map(|d| d.auto_accept)
            .unwrap_or(false)
    }

    pub fn list(&self) -> Vec<TrustedDevice> {
        let mut out: Vec<_> = self.devices.values().cloned().collect();
        out.sort_by(|a, b| b.added_at_ms.cmp(&a.added_at_ms));
        out
    }

    pub fn upsert(&mut self, device: TrustedDevice) -> Result<(), String> {
        if self.devices.len() >= MAX_TRUSTED_DEVICES && !self.devices.contains_key(&device.fingerprint) {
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

/// Pure-Rust streaming FIPS 180-4 SHA-256 hasher (zero external crate dependencies, O(1) RAM).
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
    use std::net::Ipv4Addr;

    #[test]
    fn rejects_path_traversal_and_malicious_filenames() {
        assert_eq!(validate_filename("../secret.txt"), Err(SecurityError::PathTraversalDetected));
        assert_eq!(validate_filename("a/b.txt"), Err(SecurityError::PathTraversalDetected));
        assert_eq!(validate_filename(r"a\b.txt"), Err(SecurityError::PathTraversalDetected));
        assert_eq!(validate_filename(".."), Err(SecurityError::PathTraversalDetected));
        assert_eq!(validate_filename("CON"), Err(SecurityError::ReservedWindowsName));
        assert_eq!(validate_filename("nul.txt"), Err(SecurityError::ReservedWindowsName));
        assert_eq!(validate_filename("COM1.exe"), Err(SecurityError::ReservedWindowsName));
        assert_eq!(validate_filename("file:ads.txt"), Err(SecurityError::ForbiddenCharacter(':')));
        assert_eq!(
            validate_filename("invoice\u{202E}gpj.exe"),
            Err(SecurityError::BidiControlCharacter)
        );
        assert_eq!(validate_filename("trailing."), Err(SecurityError::ForbiddenCharacter('.')));
        assert!(validate_filename("Vacation Photo (2026).heic").is_ok());
    }

    #[test]
    fn allocate_unique_file_prevents_overwrites() {
        let dir = std::env::temp_dir().join(format!("nectar_drop_test_{}", generate_random_hex(6)));
        let (p1, _) = allocate_unique_file(&dir, "report.pdf").unwrap();
        let (p2, _) = allocate_unique_file(&dir, "report.pdf").unwrap();
        assert_ne!(p1, p2);
        assert!(p1.ends_with("report.pdf"));
        assert!(p2.ends_with("report (1).pdf"));
        let _ = fs::remove_dir_all(&dir);
    }

    #[test]
    fn sha256_matches_fips_vectors() {
        let mut h = Sha256::new();
        h.update(b"abc");
        assert_eq!(
            h.finalize_hex(),
            "ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad"
        );
        assert_eq!(
            Sha256::new().finalize_hex(),
            "e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855"
        );
    }

    #[test]
    fn rate_limiter_enforces_quota_and_bounds_memory() {
        let mut rl = IpRateLimiter::new(Duration::from_secs(60), 2, 2);
        let now = Instant::now();
        let ip1 = IpAddr::V4(Ipv4Addr::new(192, 168, 1, 10));
        let ip2 = IpAddr::V4(Ipv4Addr::new(192, 168, 1, 11));
        let ip3 = IpAddr::V4(Ipv4Addr::new(192, 168, 1, 12));

        assert!(rl.check_and_record(ip1, now));
        assert!(rl.check_and_record(ip1, now));
        assert!(!rl.check_and_record(ip1, now));

        assert!(rl.check_and_record(ip2, now));
        assert!(rl.check_and_record(ip3, now));
        assert!(rl.entries.len() <= 2);
    }

    #[test]
    fn constant_time_eq_works() {
        assert!(constant_time_eq(b"123456", b"123456"));
        assert!(!constant_time_eq(b"123456", b"123457"));
        assert!(!constant_time_eq(b"1234", b"123456"));
    }
}
