//! Shared Nectar Drop & LocalSend Protocol v2.2 data structures and constants.
//!
//! Supports multi-provider nearby sharing:
//! - Primary: External **NekoDrop** service (native Apple AirDrop + Android Quick Share /
//!   MTA v2 / Xiaomi Share / Huawei Share) over local named-pipe IPC.
//! - Optional Fallback: Built-in **LocalSend v2.2** HTTPS/HTTP engine.

use serde::{Deserialize, Serialize};
use std::collections::HashMap;

/// Default LocalSend multicast UDP address (224.0.0.0/24 for Android compatibility).
pub const DEFAULT_MULTICAST_ADDR: &str = "224.0.0.167";

/// Default LocalSend UDP multicast and HTTPS/HTTP TCP port.
pub const DEFAULT_PORT: u16 = 53317;

/// LocalSend protocol version implemented by Nectar Drop fallback engine.
pub const PROTOCOL_VERSION: &str = "2.2";

/// Underlying nearby-sharing provider that owns a discovered peer or transfer session.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize, Default)]
#[serde(rename_all = "snake_case")]
pub enum DropProviderKind {
    NekoDrop,
    #[default]
    LocalSend,
}

/// User-facing sharing protocol spoken with a peer device.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize, Default)]
#[serde(rename_all = "snake_case")]
pub enum ShareProtocol {
    AirDrop,
    QuickShare,
    AndroidMta,
    XiaomiShare,
    HuaweiShare,
    #[default]
    LocalSend,
}

impl ShareProtocol {
    pub fn from_nekodrop_tag(raw: Option<&str>) -> Self {
        match raw
            .unwrap_or("airdrop")
            .trim()
            .to_ascii_lowercase()
            .as_str()
        {
            "airdrop" | "awdl" | "apple" => Self::AirDrop,
            "quickshare" | "quick_share" | "quick-share" | "nearby" => Self::QuickShare,
            "mta" | "android_mta" | "android-mta" | "android" => Self::AndroidMta,
            "xiaomi" | "xiaomi_share" | "xiaomi-share" | "mi" => Self::XiaomiShare,
            "huawei" | "huawei_share" | "huawei-share" => Self::HuaweiShare,
            "localsend" | "local_send" => Self::LocalSend,
            _ => Self::AirDrop,
        }
    }
}

/// LocalSend device types (Section 7.1). Unknown values fall back to `Desktop`.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize, Default)]
#[serde(rename_all = "lowercase")]
pub enum DeviceType {
    Mobile,
    #[default]
    Desktop,
    Web,
    Headless,
    Server,
    #[serde(other)]
    Unknown,
}

impl DeviceType {
    pub fn normalized(self) -> Self {
        match self {
            Self::Unknown => Self::Desktop,
            other => other,
        }
    }
}

/// Transport protocol advertised by a LocalSend peer. Defaults to HTTPS (LocalSend v2.2 default).
#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize, Default)]
#[serde(rename_all = "lowercase")]
pub enum TransportProtocol {
    Http,
    #[default]
    Https,
}

impl TransportProtocol {
    pub fn as_scheme(self) -> &'static str {
        match self {
            Self::Http => "http",
            Self::Https => "https",
        }
    }
}

/// Multicast UDP announcement / response packet (Section 3.1).
#[derive(Debug, Clone, Serialize, Deserialize, PartialEq, Eq)]
#[serde(rename_all = "camelCase")]
pub struct MulticastAnnouncement {
    pub alias: String,
    #[serde(default = "default_version")]
    pub version: String,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub device_model: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub device_type: Option<DeviceType>,
    pub fingerprint: String,
    #[serde(default = "default_port")]
    pub port: u16,
    #[serde(default)]
    pub protocol: TransportProtocol,
    #[serde(default)]
    pub download: bool,
    #[serde(default, alias = "announcement")]
    pub announce: bool,
}

#[derive(Debug, Clone, Serialize, Deserialize, PartialEq, Eq)]
#[serde(rename_all = "camelCase")]
pub struct RegisterRequest {
    pub alias: String,
    #[serde(default = "default_version")]
    pub version: String,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub device_model: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub device_type: Option<DeviceType>,
    pub fingerprint: String,
    #[serde(default = "default_port")]
    pub port: u16,
    #[serde(default)]
    pub protocol: TransportProtocol,
    #[serde(default)]
    pub download: bool,
}

#[derive(Debug, Clone, Serialize, Deserialize, PartialEq, Eq)]
#[serde(rename_all = "camelCase")]
pub struct InfoResponse {
    pub alias: String,
    pub version: String,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub device_model: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub device_type: Option<DeviceType>,
    pub fingerprint: String,
    #[serde(default)]
    pub download: bool,
}

#[derive(Debug, Clone, Serialize, Deserialize, PartialEq, Eq)]
#[serde(rename_all = "camelCase")]
pub struct FileTimestamps {
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub modified: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub accessed: Option<String>,
}

#[derive(Debug, Clone, Serialize, Deserialize, PartialEq, Eq)]
#[serde(rename_all = "camelCase")]
pub struct FileMetadata {
    pub id: String,
    pub file_name: String,
    pub size: u64,
    pub file_type: String,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub sha256: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub preview: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub metadata: Option<FileTimestamps>,
}

#[derive(Debug, Clone, Serialize, Deserialize, PartialEq, Eq)]
#[serde(rename_all = "camelCase")]
pub struct PrepareUploadRequest {
    pub info: RegisterRequest,
    pub files: HashMap<String, FileMetadata>,
}

#[derive(Debug, Clone, Serialize, Deserialize, PartialEq, Eq)]
#[serde(rename_all = "camelCase")]
pub struct PrepareUploadResponse {
    pub session_id: String,
    pub files: HashMap<String, String>,
}

/// Discovered nearby peer (from either NekoDrop AirDrop/Android or LocalSend fallback).
#[derive(Debug, Clone, Serialize, Deserialize, PartialEq, Eq)]
#[serde(rename_all = "camelCase")]
pub struct DiscoveredPeer {
    pub fingerprint: String,
    pub alias: String,
    pub version: String,
    pub device_model: Option<String>,
    pub device_type: DeviceType,
    pub ip: String,
    pub port: u16,
    pub protocol: TransportProtocol,
    pub download: bool,
    pub trusted: bool,
    pub last_seen_ms: u64,
    #[serde(default)]
    pub provider: DropProviderKind,
    #[serde(default)]
    pub share_protocol: ShareProtocol,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "lowercase")]
pub enum TransferDirection {
    Send,
    Receive,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "snake_case")]
pub enum TransferStatus {
    PendingConfirmation,
    Connecting,
    Transferring,
    Completed,
    Cancelled,
    Rejected,
    Failed,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct FileTransferProgress {
    pub file_id: String,
    pub file_name: String,
    pub total_bytes: u64,
    pub transferred_bytes: u64,
    pub status: TransferStatus,
    pub saved_path: Option<String>,
    pub error: Option<String>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct TransferSnapshot {
    pub session_id: String,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub remote_session_id: Option<String>,
    pub direction: TransferDirection,
    pub peer_alias: String,
    pub peer_fingerprint: String,
    pub peer_device_type: DeviceType,
    pub peer_device_model: Option<String>,
    pub status: TransferStatus,
    pub files: Vec<FileTransferProgress>,
    pub total_bytes: u64,
    pub transferred_bytes: u64,
    pub bytes_per_second: f64,
    pub eta_seconds: Option<f64>,
    pub started_at_ms: u64,
    pub error: Option<String>,
    #[serde(default)]
    pub provider: DropProviderKind,
    #[serde(default)]
    pub share_protocol: ShareProtocol,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct IncomingTransferPrompt {
    pub session_id: String,
    pub sender_alias: String,
    pub sender_ip: String,
    pub sender_fingerprint: String,
    pub sender_device_type: DeviceType,
    pub sender_device_model: Option<String>,
    pub is_trusted: bool,
    pub peer_authenticated: bool,
    pub total_bytes: u64,
    pub files: Vec<FileMetadata>,
    pub received_at_ms: u64,
    #[serde(default)]
    pub provider: DropProviderKind,
    #[serde(default)]
    pub share_protocol: ShareProtocol,
}

fn default_version() -> String {
    PROTOCOL_VERSION.to_string()
}

fn default_port() -> u16 {
    DEFAULT_PORT
}

pub fn guess_mime_type(file_name: &str) -> String {
    let ext = file_name
        .rsplit('.')
        .next()
        .unwrap_or("")
        .to_ascii_lowercase();
    match ext.as_str() {
        "png" => "image/png",
        "jpg" | "jpeg" => "image/jpeg",
        "webp" => "image/webp",
        "gif" => "image/gif",
        "heic" | "heif" => "image/heic",
        "svg" => "image/svg+xml",
        "mp4" | "m4v" => "video/mp4",
        "mov" => "video/quicktime",
        "webm" => "video/webm",
        "mp3" => "audio/mpeg",
        "m4a" => "audio/mp4",
        "wav" => "audio/wav",
        "flac" => "audio/flac",
        "pdf" => "application/pdf",
        "txt" | "md" | "log" => "text/plain",
        "json" => "application/json",
        "csv" => "text/csv",
        "zip" => "application/zip",
        "7z" => "application/x-7z-compressed",
        "tar" => "application/x-tar",
        "gz" => "application/gzip",
        _ => "application/octet-stream",
    }
    .to_string()
}
