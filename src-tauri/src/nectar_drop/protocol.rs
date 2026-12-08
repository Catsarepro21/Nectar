//! LocalSend Protocol v2.2 data structures and constants.
//!
//! Reference: https://github.com/localsend/protocol (Protocol v2.2)
//! Compatible with official LocalSend clients on Windows, iOS (iPhone/iPad),
//! Android, macOS, and Linux.

use serde::{Deserialize, Serialize};
use std::collections::HashMap;

/// Default LocalSend multicast UDP address (224.0.0.0/24 for Android compatibility).
pub const DEFAULT_MULTICAST_ADDR: &str = "224.0.0.167";

/// Default LocalSend UDP multicast and HTTP TCP port.
pub const DEFAULT_PORT: u16 = 53317;

/// LocalSend protocol version implemented by Nectar Drop.
pub const PROTOCOL_VERSION: &str = "2.2";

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
    /// Normalizes unknown values to `Desktop` per LocalSend spec Section 7.1.
    pub fn normalized(self) -> Self {
        match self {
            Self::Unknown => Self::Desktop,
            other => other,
        }
    }
}

/// Transport protocol advertised by a LocalSend peer.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize, Default)]
#[serde(rename_all = "lowercase")]
pub enum TransportProtocol {
    #[default]
    Http,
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
    /// `true` for initial announcement; `false` for multicast fallback response.
    #[serde(default)]
    pub announce: bool,
}

/// HTTP discovery registration payload (`POST /api/localsend/v2/register`, Sections 3.1 & 3.2).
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

/// HTTP discovery registration / info response (Sections 3.2 & 6.1).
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

/// Optional file timestamps inside `FileMetadata` (Section 4.1).
#[derive(Debug, Clone, Serialize, Deserialize, PartialEq, Eq)]
#[serde(rename_all = "camelCase")]
pub struct FileTimestamps {
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub modified: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub accessed: Option<String>,
}

/// Per-file metadata exchanged in `/prepare-upload` and `/prepare-download` (Sections 4.1 & 5.2).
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

/// Request body for `POST /api/localsend/v2/prepare-upload` (Section 4.1).
#[derive(Debug, Clone, Serialize, Deserialize, PartialEq, Eq)]
#[serde(rename_all = "camelCase")]
pub struct PrepareUploadRequest {
    pub info: RegisterRequest,
    pub files: HashMap<String, FileMetadata>,
}

/// Response body for `POST /api/localsend/v2/prepare-upload` (Section 4.1).
#[derive(Debug, Clone, Serialize, Deserialize, PartialEq, Eq)]
#[serde(rename_all = "camelCase")]
pub struct PrepareUploadResponse {
    pub session_id: String,
    /// Map of `fileId -> fileToken` for accepted files.
    pub files: HashMap<String, String>,
}

/// Response body for `POST /api/localsend/v2/prepare-download` (Section 5.2).
#[derive(Debug, Clone, Serialize, Deserialize, PartialEq, Eq)]
#[serde(rename_all = "camelCase")]
pub struct PrepareDownloadResponse {
    pub info: InfoResponse,
    pub session_id: String,
    pub files: HashMap<String, FileMetadata>,
}

/// Discovered LocalSend peer tracked in the bounded peer table.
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
}

/// Direction of a transfer session.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "lowercase")]
pub enum TransferDirection {
    Send,
    Receive,
}

/// Lifecycle status of a transfer session or individual file.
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

/// Snapshot of a single file within an active transfer.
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

/// Real-time progress snapshot emitted to the UI and Dynamic Island components.
#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct TransferSnapshot {
    pub session_id: String,
    pub direction: TransferDirection,
    pub peer_alias: String,
    pub peer_fingerprint: String,
    pub peer_device_type: DeviceType,
    pub peer_device_model: Option<String>,
    pub status: TransferStatus,
    pub files: Vec<FileTransferProgress>,
    pub total_bytes: u64,
    pub transferred_bytes: u64,
    /// Smoothed transfer speed in bytes/second (EWMA).
    pub bytes_per_second: f64,
    /// Estimated remaining seconds (`None` when indeterminate or finished).
    pub eta_seconds: Option<f64>,
    pub started_at_ms: u64,
    pub error: Option<String>,
}

/// Incoming transfer confirmation payload presented to the user before accepting.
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
    pub total_bytes: u64,
    pub files: Vec<FileMetadata>,
    pub received_at_ms: u64,
}

fn default_version() -> String {
    PROTOCOL_VERSION.to_string()
}

fn default_port() -> u16 {
    DEFAULT_PORT
}

/// Guesses a MIME type from a filename extension without external dependencies.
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

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn unknown_device_type_falls_back_to_desktop() {
        let json = r#"{
            "alias": "Future Watch",
            "version": "2.2",
            "deviceType": "wearable",
            "fingerprint": "abc123",
            "port": 53317,
            "protocol": "http",
            "announce": true
        }"#;
        let parsed: MulticastAnnouncement = serde_json::from_str(json).unwrap();
        assert_eq!(parsed.device_type.unwrap().normalized(), DeviceType::Desktop);
    }

    #[test]
    fn prepare_upload_round_trips_camel_case() {
        let mut files = HashMap::new();
        files.insert(
            "f1".to_string(),
            FileMetadata {
                id: "f1".to_string(),
                file_name: "photo.heic".to_string(),
                size: 4096,
                file_type: "image/heic".to_string(),
                sha256: Some("deadbeef".to_string()),
                preview: None,
                metadata: None,
            },
        );
        let req = PrepareUploadRequest {
            info: RegisterRequest {
                alias: "iPhone 16 Pro".to_string(),
                version: "2.1".to_string(),
                device_model: Some("iPhone".to_string()),
                device_type: Some(DeviceType::Mobile),
                fingerprint: "fp-1234".to_string(),
                port: 53317,
                protocol: TransportProtocol::Http,
                download: false,
            },
            files,
        };
        let encoded = serde_json::to_string(&req).unwrap();
        assert!(encoded.contains("\"fileName\":\"photo.heic\""));
        assert!(encoded.contains("\"deviceType\":\"mobile\""));
        let decoded: PrepareUploadRequest = serde_json::from_str(&encoded).unwrap();
        assert_eq!(decoded, req);
    }
}
