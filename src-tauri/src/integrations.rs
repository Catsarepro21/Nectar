//! Modular third-party integrations backed by OS credential storage (`keyring`)
//! and official documented REST endpoints (BlueBubbles & SignalRGB).
//!
//! Integrations are opt-in. BlueBubbles uses a cancelable Socket.IO long poll.

use serde::{Deserialize, Serialize};
use std::sync::atomic::{AtomicU64, Ordering};
use std::sync::{Mutex, OnceLock};
use std::time::Duration;
use tauri::{AppHandle, Emitter};

const KEYRING_PREFIX: &str = "nectar-dev-integration";

fn keyring_entry(service: &str, account: &str) -> Result<keyring::Entry, String> {
    match service {
        "bluebubbles" => {
            let acct = normalize_http_base(account)?;
            let svc = format!("{KEYRING_PREFIX}:bluebubbles");
            keyring::Entry::new(&svc, &acct).map_err(|_| "Credential storage unavailable".into())
        }
        "gmail" => {
            if !matches!(account, "client-id" | "client-secret" | "refresh-token" | "access-token" | "email") {
                return Err("Unsupported Gmail credential key".into());
            }
            let svc = format!("{KEYRING_PREFIX}:gmail");
            keyring::Entry::new(&svc, account).map_err(|_| "Credential storage unavailable".into())
        }
        _ => Err("Unsupported integration credential".into()),
    }
}

fn percent_encode_component(input: &str) -> String {
    let mut out = String::with_capacity(input.len());
    for b in input.bytes() {
        if b.is_ascii_alphanumeric() || matches!(b, b'-' | b'_' | b'.' | b'~') {
            out.push(b as char);
        } else {
            out.push_str(&format!("%{:02X}", b));
        }
    }
    out
}

fn normalize_http_base(url: &str) -> Result<String, String> {
    let parsed = reqwest::Url::parse(url.trim()).map_err(|_| "Invalid server URL".to_string())?;
    let loopback = matches!(parsed.host_str(), Some("localhost" | "127.0.0.1" | "[::1]"));
    if !(parsed.scheme() == "https" || (parsed.scheme() == "http" && loopback))
        || parsed.host_str().is_none() || !parsed.username().is_empty() || parsed.password().is_some()
        || parsed.query().is_some() || parsed.fragment().is_some()
        || parsed.path() != "/" {
        return Err("Use an HTTPS server origin, or HTTP on localhost only, without a path or credentials".into());
    }
    Ok(parsed.origin().ascii_serialization())
}

static ASYNC_HTTP_CLIENT: OnceLock<Result<reqwest::Client, String>> = OnceLock::new();

fn async_http_client() -> Result<&'static reqwest::Client, String> {
    ASYNC_HTTP_CLIENT
        .get_or_init(|| {
            reqwest::Client::builder()
                .redirect(reqwest::redirect::Policy::none())
                .no_proxy()
                .pool_max_idle_per_host(2)
                .pool_idle_timeout(Duration::from_secs(30))
                .build()
                .map_err(|e| e.to_string())
        })
        .as_ref()
        .map_err(|e| e.clone())
}

fn http_client(timeout_secs: u64) -> Result<reqwest::blocking::Client, String> {
    reqwest::blocking::Client::builder()
        .timeout(Duration::from_secs(timeout_secs))
        .redirect(reqwest::redirect::Policy::none())
        .no_proxy()
        .build()
        .map_err(|e| e.to_string())
}

// ── OS Credential Storage Commands ──

#[tauri::command]
pub fn integration_set_secret(service: String, account: String, secret: String) -> Result<(), String> {
    let trimmed = secret.trim();
    if trimmed.is_empty() {
        return Err("Secret cannot be empty".to_string());
    }
    let entry = keyring_entry(&service, &account)?;
    entry.set_password(trimmed).map_err(|e| e.to_string())
}

#[tauri::command]
pub fn integration_has_secret(service: String, account: String) -> Result<bool, String> {
    let entry = keyring_entry(&service, &account)?;
    match entry.get_password() {
        Ok(val) => Ok(!val.is_empty()),
        Err(keyring::Error::NoEntry) => Ok(false),
        Err(e) => Err(e.to_string()),
    }
}

#[tauri::command]
pub fn integration_delete_secret(service: String, account: String) -> Result<(), String> {
    let entry = keyring_entry(&service, &account)?;
    match entry.delete_credential() {
        Ok(()) | Err(keyring::Error::NoEntry) => Ok(()),
        Err(e) => Err(e.to_string()),
    }
}

// ── BlueBubbles Official REST API (/api/v1/*) ──

#[derive(Debug, Serialize)]
pub struct BlueBubblesPingResult {
    pub ok: bool,
    pub message: String,
}

#[derive(Debug, Serialize)]
pub struct BlueBubblesChat {
    pub guid: String,
    pub display_name: String,
    pub address: String,
    pub last_message: String,
    pub last_date_ms: i64,
    pub is_from_me: bool,
}

fn read_bluebubbles_password(base: &str) -> Result<String, String> {
    let entry = keyring_entry("bluebubbles", base)?;
    entry
        .get_password()
        .map_err(|_| "BlueBubbles server password is not saved in OS Credential Manager".to_string())
}

async fn read_bluebubbles_password_async(base: String) -> Result<String, String> {
    tauri::async_runtime::spawn_blocking(move || read_bluebubbles_password(&base))
        .await
        .map_err(|e| e.to_string())?
}

#[tauri::command]
pub async fn bluebubbles_ping(server_url: String) -> Result<BlueBubblesPingResult, String> {
    let base = normalize_http_base(&server_url)?;
    let pw = read_bluebubbles_password_async(base.clone()).await?;
    let url = format!("{base}/api/v1/ping?password={}", percent_encode_component(&pw));
    let client = async_http_client()?;
    let resp = client
        .get(&url)
        .timeout(Duration::from_secs(5))
        .send()
        .await
        .map_err(|_| "Integration request failed".to_string())?;
    let status = resp.status();
    let body = resp.text().await.unwrap_or_default();
    if !status.is_success() {
        return Ok(BlueBubblesPingResult {
            ok: false,
            message: format!("HTTP {}", status.as_u16()),
        });
    }
    let parsed: serde_json::Value = serde_json::from_str(&body).unwrap_or_default();
    let pong = parsed
        .get("data")
        .and_then(|v| v.as_str())
        .unwrap_or("ok")
        .to_string();
    Ok(BlueBubblesPingResult {
        ok: true,
        message: pong,
    })
}

#[tauri::command]
pub async fn bluebubbles_recent_chats(server_url: String, limit: Option<u32>) -> Result<Vec<BlueBubblesChat>, String> {
    let base = normalize_http_base(&server_url)?;
    let pw = read_bluebubbles_password_async(base.clone()).await?;
    let capped = limit.unwrap_or(8).clamp(1, 20);
    let url = format!("{base}/api/v1/chat/query?password={}", percent_encode_component(&pw));
    let payload = serde_json::json!({
        "with": ["lastMessage", "participants"],
        "limit": capped,
        "offset": 0,
        "sort": "lastmessage"
    });
    let client = async_http_client()?;
    let resp = client
        .post(&url)
        .timeout(Duration::from_secs(6))
        .header("Content-Type", "application/json")
        .body(payload.to_string())
        .send()
        .await
        .map_err(|_| "Integration request failed".to_string())?;
    if !resp.status().is_success() {
        return Err(format!("BlueBubbles API returned HTTP {}", resp.status().as_u16()));
    }
    let body = resp
        .text()
        .await
        .map_err(|_| "Could not read integration response".to_string())?;
    let root: serde_json::Value = serde_json::from_str(&body).map_err(|e| e.to_string())?;
    let arr = root
        .get("data")
        .and_then(|v| v.as_array())
        .cloned()
        .unwrap_or_default();

    let mut chats = Vec::with_capacity(arr.len());
    for item in arr {
        let guid = item.get("guid").and_then(|v| v.as_str()).unwrap_or("").to_string();
        if guid.is_empty() {
            continue;
        }
        let first_addr = item
            .get("participants")
            .and_then(|p| p.as_array())
            .and_then(|a| a.first())
            .and_then(|p| p.get("address"))
            .and_then(|v| v.as_str())
            .unwrap_or("")
            .to_string();
        let display_name = item
            .get("displayName")
            .and_then(|v| v.as_str())
            .filter(|s| !s.trim().is_empty())
            .map(|s| s.to_string())
            .unwrap_or_else(|| {
                if !first_addr.is_empty() {
                    first_addr.clone()
                } else {
                    item.get("chatIdentifier")
                        .and_then(|v| v.as_str())
                        .unwrap_or("Conversation")
                        .to_string()
                }
            });
        let last_msg_obj = item.get("lastMessage");
        let last_message = last_msg_obj
            .and_then(|m| m.get("text"))
            .and_then(|v| v.as_str())
            .unwrap_or("")
            .to_string();
        let last_date_ms = last_msg_obj
            .and_then(|m| m.get("dateCreated"))
            .and_then(|v| v.as_i64())
            .unwrap_or(0);
        let is_from_me = last_msg_obj
            .and_then(|m| m.get("isFromMe"))
            .and_then(|v| v.as_bool())
            .unwrap_or(false);

        chats.push(BlueBubblesChat {
            guid,
            display_name,
            address: first_addr,
            last_message,
            last_date_ms,
            is_from_me,
        });
    }
    Ok(chats)
}

// ── SignalRGB Official Documented Local API (http://127.0.0.1:16038/api/v1) ──

#[derive(Debug, Serialize)]
pub struct SignalRgbStatus {
    pub state: String, // "connected" | "pro_required" | "offline"
    pub effect_name: Option<String>,
    pub effect_id: Option<String>,
    pub enabled: Option<bool>,
    pub brightness: Option<u8>,
    pub message: Option<String>,
}

#[derive(Debug, Serialize, Deserialize)]
pub struct SignalRgbEffect {
    pub id: String,
    pub name: String,
}

fn signalrgb_base(base_url: Option<String>) -> Result<String, String> {
    let raw = base_url
        .filter(|s| !s.trim().is_empty())
        .unwrap_or_else(|| "http://127.0.0.1:16038".to_string());
    let base = normalize_http_base(raw.trim_end_matches('/').trim_end_matches("/api/v1"))?;
    let url = reqwest::Url::parse(&base).map_err(|_| "Invalid SignalRGB URL".to_string())?;
    if !matches!(url.host_str(), Some("localhost" | "127.0.0.1" | "[::1]")) {
        return Err("SignalRGB must use a local loopback address".into());
    }
    Ok(base)
}

#[tauri::command]
pub async fn signalrgb_status(base_url: Option<String>) -> Result<SignalRgbStatus, String> {
    let base = signalrgb_base(base_url)?;
    let url = format!("{base}/api/v1/lighting");
    let client = async_http_client()?;
    let resp = match client.get(&url).timeout(Duration::from_secs(3)).send().await {
        Ok(r) => r,
        Err(_) => {
            return Ok(SignalRgbStatus {
                state: "offline".to_string(),
                effect_name: None,
                effect_id: None,
                enabled: None,
                brightness: None,
                message: Some("SignalRGB Local API is not reachable on port 16038".to_string()),
            });
        }
    };

    if resp.status().as_u16() == 403 {
        return Ok(SignalRgbStatus {
            state: "pro_required".to_string(),
            effect_name: None,
            effect_id: None,
            enabled: None,
            brightness: None,
            message: Some("SignalRGB is running (Local REST API requires Pro; signalrgb:// URLs remain available)".to_string()),
        });
    }

    if !resp.status().is_success() {
        return Ok(SignalRgbStatus {
            state: "offline".to_string(),
            effect_name: None,
            effect_id: None,
            enabled: None,
            brightness: None,
            message: Some(format!("HTTP {}", resp.status().as_u16())),
        });
    }

    let body = resp.text().await.unwrap_or_default();
    let root: serde_json::Value = serde_json::from_str(&body).unwrap_or_default();
    let data = root.get("data");
    let attrs = data.and_then(|d| d.get("attributes"));
    let effect_name = attrs
        .and_then(|a| a.get("name"))
        .and_then(|v| v.as_str())
        .map(|s| s.to_string());
    let effect_id = data
        .and_then(|d| d.get("id"))
        .and_then(|v| v.as_str())
        .map(|s| s.to_string());
    let enabled = attrs.and_then(|a| a.get("enabled")).and_then(|v| v.as_bool());
    let brightness = attrs
        .and_then(|a| a.get("global_brightness"))
        .and_then(|v| v.as_u64())
        .map(|v| v.min(100) as u8);

    Ok(SignalRgbStatus {
        state: "connected".to_string(),
        effect_name,
        effect_id,
        enabled,
        brightness,
        message: None,
    })
}

#[tauri::command]
pub async fn signalrgb_set_enabled(base_url: Option<String>, enabled: bool) -> Result<(), String> {
    let base = signalrgb_base(base_url)?;
    let url = format!("{base}/api/v1/lighting/enabled");
    let body = serde_json::json!({ "enabled": enabled }).to_string();
    let resp = async_http_client()?
        .patch(&url)
        .timeout(Duration::from_secs(3))
        .header("Content-Type", "application/json")
        .body(body)
        .send()
        .await
        .map_err(|_| "Integration request failed".to_string())?;
    if !resp.status().is_success() {
        return Err(format!("SignalRGB returned HTTP {}", resp.status().as_u16()));
    }
    Ok(())
}

#[tauri::command]
pub async fn signalrgb_set_brightness(base_url: Option<String>, brightness: u8) -> Result<(), String> {
    let base = signalrgb_base(base_url)?;
    let url = format!("{base}/api/v1/lighting/global_brightness");
    let body = serde_json::json!({ "global_brightness": brightness.min(100) }).to_string();
    let resp = async_http_client()?
        .patch(&url)
        .timeout(Duration::from_secs(3))
        .header("Content-Type", "application/json")
        .body(body)
        .send()
        .await
        .map_err(|_| "Integration request failed".to_string())?;
    if !resp.status().is_success() {
        return Err(format!("SignalRGB returned HTTP {}", resp.status().as_u16()));
    }
    Ok(())
}

#[tauri::command]
pub async fn signalrgb_action(base_url: Option<String>, action: String) -> Result<(), String> {
    let endpoint = match action.as_str() {
        "next" => "next",
        "previous" => "previous",
        "shuffle" => "shuffle",
        _ => return Err("Unsupported SignalRGB action".to_string()),
    };
    let base = signalrgb_base(base_url)?;
    let url = format!("{base}/api/v1/lighting/{endpoint}");
    let resp = async_http_client()?
        .post(&url)
        .timeout(Duration::from_secs(3))
        .send()
        .await
        .map_err(|_| "Integration request failed".to_string())?;
    if !resp.status().is_success() {
        return Err(format!("SignalRGB returned HTTP {}", resp.status().as_u16()));
    }
    Ok(())
}

#[tauri::command]
pub async fn signalrgb_list_effects(base_url: Option<String>) -> Result<Vec<SignalRgbEffect>, String> {
    let base = signalrgb_base(base_url)?;
    let url = format!("{base}/api/v1/lighting/effects");
    let resp = async_http_client()?
        .get(&url)
        .timeout(Duration::from_secs(4))
        .send()
        .await
        .map_err(|_| "Integration request failed".to_string())?;
    if !resp.status().is_success() {
        return Err(format!("SignalRGB returned HTTP {}", resp.status().as_u16()));
    }
    let body = resp
        .text()
        .await
        .map_err(|_| "Could not read integration response".to_string())?;
    let root: serde_json::Value = serde_json::from_str(&body).map_err(|e| e.to_string())?;
    let items = root
        .get("data")
        .and_then(|d| d.get("items"))
        .and_then(|v| v.as_array())
        .cloned()
        .unwrap_or_default();
    let effects = items
        .into_iter()
        .take(40)
        .filter_map(|item| {
            let id = item.get("id")?.as_str()?.to_string();
            let name = item
                .get("attributes")
                .and_then(|a| a.get("name"))
                .and_then(|v| v.as_str())
                .unwrap_or(&id)
                .to_string();
            Some(SignalRgbEffect { id, name })
        })
        .collect();
    Ok(effects)
}

#[tauri::command]
pub async fn signalrgb_apply_effect(base_url: Option<String>, effect_id: String) -> Result<(), String> {
    let trimmed = effect_id.trim();
    if trimmed.is_empty() {
        return Err("Effect ID cannot be empty".to_string());
    }
    let base = signalrgb_base(base_url)?;
    let url = format!(
        "{base}/api/v1/lighting/effects/{}/apply",
        percent_encode_component(trimmed)
    );
    let resp = async_http_client()?
        .post(&url)
        .timeout(Duration::from_secs(3))
        .send()
        .await
        .map_err(|_| "Integration request failed".to_string())?;
    if !resp.status().is_success() {
        return Err(format!("SignalRGB returned HTTP {}", resp.status().as_u16()));
    }
    Ok(())
}

// ── BlueBubbles Real-Time Socket.IO Notification Stream (Engine.IO v4 / Socket.IO v4) ──
// Never sends read receipts (/api/v1/chat/*/read is intentionally never called).

#[derive(Debug, Clone, Serialize, PartialEq, Eq)]
pub struct BlueBubblesNotification {
    pub guid: String,
    pub chat_guid: String,
    pub sender: String,
    pub text: String,
    pub date_ms: i64,
}

/// Parses a Socket.IO v4 event packet (`42["new-message",{...}]`).
/// Returns `None` for non-matching packets or messages sent by the local user (`isFromMe == true`).
pub fn parse_socketio_new_message(packet: &str) -> Option<BlueBubblesNotification> {
    let payload = packet.strip_prefix("42")?;
    let arr: serde_json::Value = serde_json::from_str(payload).ok()?;
    let items = arr.as_array()?;
    if items.first()?.as_str()? != "new-message" {
        return None;
    }
    let msg = items.get(1)?;
    if msg.get("isFromMe").and_then(|v| v.as_bool()).unwrap_or(false) {
        return None;
    }
    let guid = msg.get("guid").and_then(|v| v.as_str()).unwrap_or("").trim().to_string();
    if guid.is_empty() {
        return None;
    }
    let chat_guid = msg
        .get("chats")
        .and_then(|c| c.as_array())
        .and_then(|a| a.first())
        .and_then(|c| c.get("guid"))
        .and_then(|v| v.as_str())
        .or_else(|| msg.get("chatGuid").and_then(|v| v.as_str()))
        .unwrap_or("")
        .to_string();
    let sender = msg
        .get("handle")
        .and_then(|h| h.get("address"))
        .and_then(|v| v.as_str())
        .or_else(|| {
            msg.get("chats")
                .and_then(|c| c.as_array())
                .and_then(|a| a.first())
                .and_then(|c| c.get("displayName"))
                .and_then(|v| v.as_str())
                .filter(|s| !s.trim().is_empty())
        })
        .unwrap_or("BlueBubbles")
        .to_string();
    let text = msg
        .get("text")
        .and_then(|v| v.as_str())
        .unwrap_or("")
        .trim()
        .to_string();
    let date_ms = msg.get("dateCreated").and_then(|v| v.as_i64()).unwrap_or(0);
    Some(BlueBubblesNotification {
        guid,
        chat_guid,
        sender,
        text: if text.is_empty() { "New attachment".to_string() } else { text },
        date_ms,
    })
}

pub fn next_backoff_secs(current: u64) -> u64 {
    (current.max(1).saturating_mul(2)).min(60)
}

static BB_STREAM: Mutex<Option<tauri::async_runtime::JoinHandle<()>>> = Mutex::new(None);
static BB_STREAM_GEN: AtomicU64 = AtomicU64::new(0);
const BB_MAX_POLL_BYTES: usize = 2 * 1024 * 1024;

async fn bluebubbles_poll_body(request: reqwest::RequestBuilder) -> Option<String> {
    let mut response = request
        .timeout(Duration::from_secs(45))
        .send()
        .await
        .ok()?
        .error_for_status()
        .ok()?;
    if response.content_length().is_some_and(|n| n > BB_MAX_POLL_BYTES as u64) {
        return None;
    }
    let mut body = Vec::new();
    while let Some(chunk) = response.chunk().await.ok()? {
        if chunk.len() > BB_MAX_POLL_BYTES - body.len() {
            return None;
        }
        body.extend_from_slice(&chunk);
    }
    String::from_utf8(body).ok()
}

fn emit_bluebubbles_event<T: Serialize + Clone>(
    app: &AppHandle,
    generation: u64,
    event: &str,
    payload: T,
) {
    if BB_STREAM_GEN.load(Ordering::Acquire) == generation {
        let _ = app.emit(event, payload);
    }
}

#[tauri::command]
pub fn bluebubbles_stream_stop(app: AppHandle) {
    let handle = {
        let mut slot = BB_STREAM.lock().unwrap_or_else(|error| error.into_inner());
        BB_STREAM_GEN.fetch_add(1, Ordering::AcqRel);
        slot.take()
    };
    if let Some(handle) = handle {
        handle.abort();
        let _ = app.emit("bluebubbles-stream-status", "disconnected");
    }
}

#[tauri::command]
pub fn bluebubbles_stream_start(app: AppHandle, server_url: String) -> Result<bool, String> {
    let base = normalize_http_base(&server_url)?;
    let encoded_pw = percent_encode_component(&read_bluebubbles_password(&base)?);
    let client = async_http_client()?;
    let mut slot = BB_STREAM.lock().unwrap_or_else(|error| error.into_inner());
    let generation = BB_STREAM_GEN.fetch_add(1, Ordering::AcqRel) + 1;
    if let Some(previous) = slot.take() {
        previous.abort();
    }

    *slot = Some(tauri::async_runtime::spawn(async move {
        let handshake_url = format!("{base}/socket.io/?EIO=4&transport=polling&guid={encoded_pw}");
        let mut backoff_secs = 2;
        loop {
            let confirmed =
                bluebubbles_stream_session(&app, generation, client, &handshake_url).await;
            if confirmed {
                backoff_secs = 2;
            }
            emit_bluebubbles_event(&app, generation, "bluebubbles-stream-status", "reconnecting");
            tokio::time::sleep(Duration::from_secs(backoff_secs)).await;
            backoff_secs = next_backoff_secs(backoff_secs);
        }
    }));
    Ok(true)
}

fn socketio_connected(packet: &str) -> bool {
    packet == "40" || packet.starts_with("40{")
}

async fn bluebubbles_stream_session(
    app: &AppHandle,
    generation: u64,
    client: &reqwest::Client,
    handshake_url: &str,
) -> bool {
    let sid = bluebubbles_poll_body(client.get(handshake_url))
        .await
        .and_then(|body| {
            let open = body.strip_prefix('0')?;
            let value: serde_json::Value = serde_json::from_str(open).ok()?;
            value.get("sid")?.as_str().map(str::to_owned)
        });
    let Some(sid) = sid else {
        return false;
    };
    let poll_url = format!("{handshake_url}&sid={}", percent_encode_component(&sid));
    let post_packet = |packet| {
        client
            .post(&poll_url)
            .header("Content-Type", "text/plain;charset=UTF-8")
            .body(packet)
    };
    if bluebubbles_poll_body(post_packet("40")).await.is_none() {
        return false;
    }

    let mut confirmed = false;
    while let Some(body) = bluebubbles_poll_body(client.get(&poll_url)).await {
        for packet in body.split('\x1e') {
            if packet == "2" {
                if bluebubbles_poll_body(post_packet("3")).await.is_none() {
                    return confirmed;
                }
            } else if packet == "1" || packet.starts_with("41") || packet.starts_with("44") {
                return confirmed;
            } else if !confirmed && socketio_connected(packet) {
                confirmed = true;
                emit_bluebubbles_event(app, generation, "bluebubbles-stream-status", "connected");
            } else if confirmed {
                if let Some(notification) = parse_socketio_new_message(packet) {
                    emit_bluebubbles_event(app, generation, "bluebubbles-new-message", notification);
                }
            }
        }
    }
    confirmed
}

// ── SignalRGB Protocol URL Launcher ──

const SIGNALRGB_EFFECT_PREFIX: &str = "signalrgb://effect/apply/";

fn signalrgb_silent_effect_arg(url: &str) -> Result<Option<String>, String> {
    let Some(effect) = url.strip_prefix(SIGNALRGB_EFFECT_PREFIX) else {
        return Ok(None);
    };
    let mut bytes = effect.bytes();
    if effect.is_empty() {
        return Err("A SignalRGB effect name is required".into());
    }
    while let Some(byte) = bytes.next() {
        if byte == b'%' {
            if !(0..2).all(|_| bytes.next().is_some_and(|part| part.is_ascii_hexdigit())) {
                return Err("Invalid SignalRGB effect encoding".into());
            }
        } else if !byte.is_ascii_alphanumeric() && !matches!(byte, b'-' | b'_' | b'.' | b'~' | b'!' | b'(' | b')' | b'*') {
            return Err("Invalid SignalRGB effect name".into());
        }
    }
    Ok(Some(format!("--url=effect/apply/{effect}?-silentlaunch-")))
}

#[tauri::command]
pub fn signalrgb_open_url(app: tauri::AppHandle, url: String) -> Result<(), String> {
    let trimmed = url.trim();
    if !trimmed.starts_with("signalrgb://")
        || trimmed.len() > 200
        || trimmed.chars().any(|c| c.is_control() || matches!(c, '"' | '\'' | '`' | '&' | '|' | ';' | '<' | '>'))
    {
        return Err("Invalid SignalRGB URL".into());
    }
    let silent_effect = signalrgb_silent_effect_arg(trimmed)?;
    #[cfg(windows)]
    if let Some(arg) = silent_effect {
        use std::os::windows::process::CommandExt;
        use tauri::Manager;
        use windows::Win32::System::Threading::CREATE_NO_WINDOW;

        let launcher = app.path().local_data_dir()
            .map_err(|_| "Could not locate the SignalRGB installation folder")?
            .join("VortxEngine")
            .join("SignalRgbLauncher.exe");
        if !launcher.is_file() {
            return Err("SignalRGB launcher is missing from the default installation folder".into());
        }
        return std::process::Command::new(launcher)
            .arg(arg)
            .creation_flags(CREATE_NO_WINDOW.0)
            .spawn()
            .map(|_| ())
            .map_err(|_| "Could not start the SignalRGB launcher".into());
    }
    #[cfg(not(windows))]
    let _ = silent_effect;
    use tauri_plugin_opener::OpenerExt;
    app.opener()
        .open_url(trimmed, None::<&str>)
        .map_err(|e| format!("Could not open SignalRGB URL: {e}"))
}

// ── Gmail OAuth2 PKCE + Read-Only Metadata Sync ──

// Hold GMAIL_CREDENTIAL_LOCK only for short local keyring reads/writes/deletes,
// never across network I/O. GMAIL_CREDENTIAL_EPOCH is bumped inside the lock on
// connect/disconnect so in-flight refreshes cannot write back stale tokens.
static GMAIL_CREDENTIAL_LOCK: std::sync::Mutex<()> = std::sync::Mutex::new(());
static GMAIL_OAUTH_IN_PROGRESS: std::sync::atomic::AtomicBool = std::sync::atomic::AtomicBool::new(false);
static GMAIL_CREDENTIAL_EPOCH: AtomicU64 = AtomicU64::new(0);
const GMAIL_POLL_DEADLINE_SECS: u64 = 20;

struct GmailOAuthGuard;
impl GmailOAuthGuard {
    fn acquire() -> Result<Self, String> {
        if GMAIL_OAUTH_IN_PROGRESS.swap(true, std::sync::atomic::Ordering::AcqRel) {
            return Err("Google sign-in is already in progress".into());
        }
        Ok(Self)
    }
}
impl Drop for GmailOAuthGuard {
    fn drop(&mut self) {
        GMAIL_OAUTH_IN_PROGRESS.store(false, std::sync::atomic::Ordering::Release);
    }
}

fn ensure_current_gmail_credential_epoch(expected: u64) -> Result<(), String> {
    if GMAIL_CREDENTIAL_EPOCH.load(Ordering::Acquire) != expected {
        return Err("Google sign-in was canceled when Gmail was disconnected".into());
    }
    Ok(())
}

fn gmail_read_with_epoch<F, T>(read_fn: F) -> (u64, T)
where
    F: FnOnce() -> T,
{
    let _guard = GMAIL_CREDENTIAL_LOCK.lock().unwrap_or_else(|e| e.into_inner());
    let epoch = GMAIL_CREDENTIAL_EPOCH.load(Ordering::Acquire);
    (epoch, read_fn())
}

fn gmail_with_epoch_guard<F, T>(expected_epoch: u64, write_fn: F) -> Result<T, String>
where
    F: FnOnce() -> Result<T, String>,
{
    let _guard = GMAIL_CREDENTIAL_LOCK.lock().unwrap_or_else(|e| e.into_inner());
    ensure_current_gmail_credential_epoch(expected_epoch)?;
    write_fn()
}

fn gmail_bump_epoch_locked<F, T>(op: F) -> Result<T, String>
where
    F: FnOnce() -> Result<T, String>,
{
    let _guard = GMAIL_CREDENTIAL_LOCK.lock().unwrap_or_else(|e| e.into_inner());
    GMAIL_CREDENTIAL_EPOCH.fetch_add(1, Ordering::AcqRel);
    op()
}

async fn gmail_worker<T: Send + 'static>(
    task: impl FnOnce() -> Result<T, String> + Send + 'static,
) -> Result<T, String> {
    tauri::async_runtime::spawn_blocking(task)
        .await
        .map_err(|_| "Gmail worker failed".to_string())?
}


#[derive(Debug, Serialize, Clone)]
pub struct GmailStatus {
    pub connected: bool,
    pub email: Option<String>,
    pub message: Option<String>,
}

#[derive(Debug, Serialize, Clone)]
pub struct GmailMessageSummary {
    pub id: String,
    pub thread_id: String,
    pub from: String,
    pub subject: String,
    pub snippet: String,
    pub date_ms: i64,
    pub unread: bool,
    pub web_url: String,
}

fn gmail_get_secret(key: &str) -> Option<String> {
    keyring_entry("gmail", key)
        .ok()
        .and_then(|e| e.get_password().ok())
        .filter(|s| !s.is_empty())
}

fn gmail_set_secret(key: &str, value: &str) -> Result<(), String> {
    let entry = keyring_entry("gmail", key)?;
    entry.set_password(value.trim()).map_err(|e| e.to_string())
}

fn gmail_delete_secret(key: &str) {
    if let Ok(entry) = keyring_entry("gmail", key) {
        let _ = entry.delete_credential();
    }
}

#[cfg(windows)]
fn random_urlsafe(len_bytes: usize) -> Result<String, String> {
    use base64::Engine;
    use windows::Win32::Security::Cryptography::{BCryptGenRandom, BCRYPT_USE_SYSTEM_PREFERRED_RNG};
    let mut buf = vec![0u8; len_bytes];
    unsafe {
        BCryptGenRandom(None, &mut buf, BCRYPT_USE_SYSTEM_PREFERRED_RNG)
            .ok()
            .map_err(|_| "System RNG unavailable".to_string())?;
    }
    Ok(base64::engine::general_purpose::URL_SAFE_NO_PAD.encode(&buf))
}

#[cfg(not(windows))]
fn random_urlsafe(_len_bytes: usize) -> Result<String, String> {
    Err("Gmail PKCE RNG is only supported on Windows".into())
}

#[cfg(windows)]
fn sha256_urlsafe(input: &[u8]) -> Result<String, String> {
    use base64::Engine;
    use windows::Win32::Security::Cryptography::{
        BCryptCloseAlgorithmProvider, BCryptHash, BCryptOpenAlgorithmProvider,
        BCRYPT_ALG_HANDLE, BCRYPT_SHA256_ALGORITHM,
    };
    let mut alg = BCRYPT_ALG_HANDLE::default();
    let mut digest = [0u8; 32];
    unsafe {
        BCryptOpenAlgorithmProvider(&mut alg, BCRYPT_SHA256_ALGORITHM, None, Default::default())
            .ok()
            .map_err(|_| "SHA-256 provider unavailable".to_string())?;
        let res = BCryptHash(alg, None, input, &mut digest);
        let _ = BCryptCloseAlgorithmProvider(alg, 0);
        res.ok().map_err(|_| "SHA-256 hash failed".to_string())?;
    }
    Ok(base64::engine::general_purpose::URL_SAFE_NO_PAD.encode(digest))
}

#[cfg(not(windows))]
fn sha256_urlsafe(_input: &[u8]) -> Result<String, String> {
    Err("Gmail PKCE SHA-256 is only supported on Windows".into())
}
fn extract_oauth_callback_query(req: &str) -> Option<&str> {
    let first_line = req.lines().next()?;
let path = first_line.split_whitespace().nth(1)?;
let mut parts = path.splitn(2, '?');
let route = parts.next()?;
if route != "/callback" {
    return None;
}
    Some(parts.next().unwrap_or(""))
}

fn parse_query_param(query: &str, key: &str) -> Option<String> {
    for pair in query.split('&') {
        let mut parts = pair.splitn(2, '=');
        if parts.next() == Some(key) {
            return parts.next().map(|v| {
                reqwest::Url::parse(&format!("http://localhost/?v={v}"))
                    .ok()
                    .and_then(|u| u.query_pairs().next().map(|(_, val)| val.into_owned()))
                    .unwrap_or_else(|| v.to_string())
            });
        }
    }
    None
}

fn gmail_refresh_access_token_for_epoch(expected_epoch: u64) -> Result<String, String> {
    let (epoch, (client_id, refresh_token, client_secret)) = gmail_read_with_epoch(|| {
        (
            gmail_get_secret("client-id"),
            gmail_get_secret("refresh-token"),
            gmail_get_secret("client-secret"),
        )
    });
    if epoch != expected_epoch {
        return Err("Gmail connection changed during operation".into());
    }
    let client_id = client_id.ok_or("Gmail OAuth Client ID is not configured")?;
    let refresh_token = refresh_token.ok_or("Gmail is not connected")?;

    let mut form = vec![
        ("client_id", client_id),
        ("refresh_token", refresh_token),
        ("grant_type", "refresh_token".to_string()),
    ];
    if let Some(secret) = client_secret {
        form.push(("client_secret", secret));
    }
    let body: String = form
        .iter()
        .map(|(k, v)| format!("{k}={}", percent_encode_component(v)))
        .collect::<Vec<_>>()
        .join("&");

    let client = http_client(8)?;
    let resp = client
        .post("https://oauth2.googleapis.com/token")
        .header("Content-Type", "application/x-www-form-urlencoded")
        .body(body)
        .send()
        .map_err(|_| "Could not reach Google OAuth endpoint".to_string())?;
    if !resp.status().is_success() {
        return Err(format!("Google token refresh failed (HTTP {})", resp.status().as_u16()));
    }
    let body_text = resp.text().unwrap_or_default();
    let json: serde_json::Value = serde_json::from_str(&body_text).map_err(|_| "Invalid token response".to_string())?;
    let access = json
        .get("access_token")
        .and_then(|v| v.as_str())
        .filter(|s| !s.is_empty())
        .ok_or("Missing access_token in Google response")?
        .to_string();
    let rotated_refresh = json
        .get("refresh_token")
        .and_then(|v| v.as_str())
        .filter(|s| !s.is_empty())
        .map(str::to_owned);
    gmail_with_epoch_guard(expected_epoch, || {
        let _ = gmail_set_secret("access-token", &access);
        if let Some(ref rotated) = rotated_refresh {
            let _ = gmail_set_secret("refresh-token", rotated);
        }
        Ok(())
    })?;
    Ok(access)
}

#[tauri::command]
pub async fn gmail_connect(
    app: tauri::AppHandle,
    client_id: String,
    client_secret: Option<String>,
) -> Result<GmailStatus, String> {
    tauri::async_runtime::spawn_blocking(move || gmail_connect_blocking(app, client_id, client_secret))
        .await
        .map_err(|_| "Gmail worker failed".to_string())?
}

fn gmail_connect_blocking(
    app: tauri::AppHandle,
    client_id: String,
    client_secret: Option<String>,
) -> Result<GmailStatus, String> {
    use std::io::{Read, Write};
    use std::net::TcpListener;
    use tauri_plugin_opener::OpenerExt;

    let cid = client_id.trim();
    if cid.is_empty() || cid.len() > 200 || !cid.ends_with(".apps.googleusercontent.com") || !cid.bytes().all(|b| b.is_ascii_alphanumeric() || matches!(b, b'-' | b'_' | b'.')) {
        return Err("Enter a valid Google Desktop OAuth Client ID (*.apps.googleusercontent.com)".into());
    }
    let _oauth_guard = GmailOAuthGuard::acquire()?;
    let credential_epoch = GMAIL_CREDENTIAL_EPOCH.load(Ordering::Acquire);
    let verifier = random_urlsafe(48)?;
    let challenge = sha256_urlsafe(verifier.as_bytes())?;
    let state = random_urlsafe(24)?;

    let listener = TcpListener::bind("127.0.0.1:0").map_err(|e| format!("Loopback listener failed: {e}"))?;
    let port = listener.local_addr().map_err(|e| e.to_string())?.port();
    let redirect_uri = format!("http://127.0.0.1:{port}/callback");
    listener.set_nonblocking(true).map_err(|e| e.to_string())?;

    let auth_url = format!(
        "https://accounts.google.com/o/oauth2/v2/auth?client_id={}&redirect_uri={}&response_type=code&scope={}&code_challenge={}&code_challenge_method=S256&state={}&access_type=offline&prompt=consent",
        percent_encode_component(cid),
        percent_encode_component(&redirect_uri),
        percent_encode_component("https://www.googleapis.com/auth/gmail.readonly"),
        percent_encode_component(&challenge),
        percent_encode_component(&state),
    );
    app.opener()
        .open_url(&auth_url, None::<&str>)
        .map_err(|e| format!("Could not open browser for Google sign-in: {e}"))?;

    let deadline = std::time::Instant::now() + Duration::from_secs(120);
    let mut code: Option<String> = None;
    let mut oauth_err: Option<String> = None;
    while std::time::Instant::now() < deadline {
        match listener.accept() {
            Ok((mut stream, _)) => {
                // Windows may inherit nonblocking mode from the listening socket.
                if stream.set_nonblocking(false).is_err()
                    || stream.set_read_timeout(Some(Duration::from_secs(2))).is_err()
                    || stream.set_write_timeout(Some(Duration::from_secs(2))).is_err()
                {
                    continue;
                }
                let mut buf = [0u8; 4096];
                let n = stream.read(&mut buf).unwrap_or(0);
                let req = String::from_utf8_lossy(&buf[..n]);
                let Some(query) = extract_oauth_callback_query(&req) else {
                    let _ = stream.write_all(b"HTTP/1.1 404 Not Found\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
                    continue;
                };
                let got_state = parse_query_param(query, "state");
                if got_state.as_deref() != Some(state.as_str()) {
                    let _ = stream.write_all(b"HTTP/1.1 400 Bad Request\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
                    continue;
                }
                code = parse_query_param(query, "code");
                oauth_err = parse_query_param(query, "error");
                let html = if code.is_some() {
                    "<html><body style='font-family:system-ui;background:#0f1117;color:#f5f5f7;display:flex;align-items:center;justify-content:center;height:100vh;margin:0'><div><h2>Gmail connected to Nectar</h2><p>You can close this tab and return to Nectar.</p></div></body></html>"
                } else {
                    "<html><body style='font-family:system-ui;background:#0f1117;color:#f5f5f7;display:flex;align-items:center;justify-content:center;height:100vh;margin:0'><div><h2>Authorization cancelled</h2><p>You can close this tab and try again in Nectar.</p></div></body></html>"
                };
                let resp = format!(
                    "HTTP/1.1 200 OK\r\nContent-Type: text/html; charset=utf-8\r\nContent-Length: {}\r\nConnection: close\r\n\r\n{}",
                    html.len(),
                    html
                );
                let _ = stream.write_all(resp.as_bytes());
                break;
            }
            Err(e) if e.kind() == std::io::ErrorKind::WouldBlock => {
                std::thread::sleep(Duration::from_millis(120));
            }
            Err(e) => return Err(e.to_string()),
        }
    }

    if let Some(err) = oauth_err {
        return Err(format!("Google sign-in failed: {err}"));
    }
    let auth_code = code.ok_or("Google sign-in timed out")?;

    let mut form = vec![
        ("code", auth_code),
        ("client_id", cid.to_string()),
        ("redirect_uri", redirect_uri),
        ("code_verifier", verifier),
        ("grant_type", "authorization_code".to_string()),
    ];
    if let Some(sec) = client_secret.as_deref().map(str::trim).filter(|s| !s.is_empty()) {
        form.push(("client_secret", sec.to_string()));
    }
    let body: String = form
        .iter()
        .map(|(k, v)| format!("{k}={}", percent_encode_component(v)))
        .collect::<Vec<_>>()
        .join("&");

    let client = http_client(10)?;
    let resp = client
        .post("https://oauth2.googleapis.com/token")
        .header("Content-Type", "application/x-www-form-urlencoded")
        .body(body)
        .send()
        .map_err(|_| "Token exchange request failed".to_string())?;
    if !resp.status().is_success() {
        return Err(format!("Google token exchange failed (HTTP {})", resp.status().as_u16()));
    }
    let body_text = resp.text().unwrap_or_default();
    let json: serde_json::Value = serde_json::from_str(&body_text).map_err(|_| "Invalid token response".to_string())?;
    let access = json
        .get("access_token")
        .and_then(|v| v.as_str())
        .ok_or("Missing access_token")?;
    let refresh = json.get("refresh_token").and_then(|v| v.as_str()).filter(|s| !s.is_empty())
        .ok_or("Google did not return an offline refresh token; please reconnect")?;

    let profile_resp = client
        .get("https://gmail.googleapis.com/gmail/v1/users/me/profile")
        .bearer_auth(access)
        .send()
        .map_err(|_| "Could not fetch Gmail profile".to_string())?;
    let email = if profile_resp.status().is_success() {
        profile_resp
            .text()
            .ok()
            .and_then(|t| serde_json::from_str::<serde_json::Value>(&t).ok())
            .and_then(|v| v.get("emailAddress").and_then(|e| e.as_str()).map(|s| s.to_string()))
    } else {
        None
    };
    // Acquire GMAIL_CREDENTIAL_LOCK only for the atomic credential replacement so
    // the 120s browser OAuth wait never stalls status/poll/disconnect commands.
    let email = email.ok_or("Could not verify the Gmail account")?;
    gmail_with_epoch_guard(credential_epoch, || {
        let write_all = || -> Result<(), String> {
            gmail_set_secret("client-id", cid)?;
            if let Some(sec) = client_secret.as_deref().map(str::trim).filter(|s| !s.is_empty()) {
                gmail_set_secret("client-secret", sec)?;
            } else {
                gmail_delete_secret("client-secret");
            }
            gmail_set_secret("access-token", access)?;
            gmail_set_secret("email", &email)?;
            gmail_set_secret("refresh-token", refresh)?;
            Ok(())
        };
        if let Err(err) = write_all() {
            for k in ["refresh-token", "access-token", "email", "client-id", "client-secret"] {
                gmail_delete_secret(k);
            }
            return Err(err);
        }
        Ok(())
    })?;

    Ok(GmailStatus {
        connected: true,
        email: Some(email),
        message: Some("Connected".to_string()),
    })
}

#[tauri::command]
pub async fn gmail_status() -> Result<GmailStatus, String> {
    gmail_worker(|| Ok(gmail_status_blocking())).await
}

fn gmail_status_blocking() -> GmailStatus {
    let (_, (has_refresh, has_client_id, email)) = gmail_read_with_epoch(|| {
        (
            gmail_get_secret("refresh-token").is_some(),
            gmail_get_secret("client-id").is_some(),
            gmail_get_secret("email"),
        )
    });
    if !has_refresh || !has_client_id {
        return GmailStatus {
            connected: false,
            email: None,
            message: Some("Not connected".to_string()),
        };
    }
    GmailStatus {
        connected: true,
        email,
        message: Some("Connected".to_string()),
    }
}

#[tauri::command]
pub async fn gmail_disconnect() -> Result<(), String> {
    gmail_worker(|| {
        gmail_bump_epoch_locked(|| {
            for k in ["refresh-token", "access-token", "email", "client-id", "client-secret"] {
                match keyring_entry("gmail", k)?.delete_credential() {
                    Ok(()) | Err(keyring::Error::NoEntry) => {}
                    Err(_) => return Err("Could not remove Gmail credentials".into()),
                }
            }
            Ok(())
        })
    }).await
}

#[tauri::command]
pub async fn gmail_recent_messages(limit: Option<u32>) -> Result<Vec<GmailMessageSummary>, String> {
    gmail_worker(move || gmail_recent_messages_blocking(limit)).await
}

fn gmail_recent_messages_blocking(limit: Option<u32>) -> Result<Vec<GmailMessageSummary>, String> {
    let (epoch, (has_refresh, cached_access)) = gmail_read_with_epoch(|| {
        (
            gmail_get_secret("refresh-token").is_some(),
            gmail_get_secret("access-token"),
        )
    });
    if !has_refresh {
        return Err("Gmail is not connected".into());
    }
    let deadline = std::time::Instant::now() + Duration::from_secs(GMAIL_POLL_DEADLINE_SECS);
    let access = match cached_access {
        Some(t) => t,
        None => gmail_refresh_access_token_for_epoch(epoch)?,
    };
    let capped = limit.unwrap_or(6).clamp(1, 15);
    let client = http_client(8)?;
    let list_url = format!(
        "https://gmail.googleapis.com/gmail/v1/users/me/messages?q=in:inbox&maxResults={capped}"
    );
    let mut resp = client
        .get(&list_url)
        .bearer_auth(&access)
        .send()
        .map_err(|_| "Gmail request failed".to_string())?;
    let mut did_refresh = false;
    let mut active_access = if resp.status().as_u16() == 401 {
        did_refresh = true;
        let refreshed = gmail_refresh_access_token_for_epoch(epoch)?;
        resp = client
            .get(&list_url)
            .bearer_auth(&refreshed)
            .send()
            .map_err(|_| "Gmail request failed".to_string())?;
        refreshed
    } else {
        access
    };
    if !resp.status().is_success() {
        return Err(format!("Gmail API returned HTTP {}", resp.status().as_u16()));
    }
    let list_text = resp.text().unwrap_or_default();
    let list_json: serde_json::Value = serde_json::from_str(&list_text).map_err(|_| "Invalid Gmail list response".to_string())?;
    let ids: Vec<String> = list_json
        .get("messages")
        .and_then(|m| m.as_array())
        .map(|arr| {
            arr.iter()
                .filter_map(|item| item.get("id").and_then(|v| v.as_str()).map(|s| s.to_string()))
                .collect()
        })
        .unwrap_or_default();

    ensure_current_gmail_credential_epoch(epoch)?;
    let mut out = Vec::with_capacity(ids.len());
    for id in ids {
        if std::time::Instant::now() >= deadline {
            break;
        }
        ensure_current_gmail_credential_epoch(epoch)?;
        let msg_url = format!(
            "https://gmail.googleapis.com/gmail/v1/users/me/messages/{}?format=full&fields=id%2CthreadId%2ClabelIds%2Csnippet%2CinternalDate%2Cpayload%28headers%29",
            percent_encode_component(&id)
        );
        let Ok(mut mresp) = client.get(&msg_url).bearer_auth(&active_access).send() else {
            continue;
        };
        if mresp.status().as_u16() == 401 && !did_refresh {
            did_refresh = true;
            if let Ok(refreshed) = gmail_refresh_access_token_for_epoch(epoch) {
                active_access = refreshed;
                let Ok(retry) = client.get(&msg_url).bearer_auth(&active_access).send() else {
                    continue;
                };
                mresp = retry;
            }
        }
        if !mresp.status().is_success() {
            continue;
        }
        let Ok(mtext) = mresp.text() else {
            continue;
        };
        let Ok(msg) = serde_json::from_str::<serde_json::Value>(&mtext) else {
            continue;
        };
        let thread_id = msg.get("threadId").and_then(|v| v.as_str()).unwrap_or(&id).to_string();
        let snippet = msg.get("snippet").and_then(|v| v.as_str()).unwrap_or("").to_string();
        let date_ms = msg
            .get("internalDate")
            .and_then(|v| v.as_str())
            .and_then(|s| s.parse::<i64>().ok())
            .unwrap_or(0);
        let unread = msg
            .get("labelIds")
            .and_then(|v| v.as_array())
            .is_some_and(|arr| arr.iter().any(|l| l.as_str() == Some("UNREAD")));
        let headers = msg
            .get("payload")
            .and_then(|p| p.get("headers"))
            .and_then(|h| h.as_array());
        let mut from = String::new();
        let mut subject = String::new();
        if let Some(hdrs) = headers {
            for h in hdrs {
                match h.get("name").and_then(|v| v.as_str()) {
                    Some(n) if n.eq_ignore_ascii_case("From") => {
                        from = h.get("value").and_then(|v| v.as_str()).unwrap_or("").to_string();
                    }
                    Some(n) if n.eq_ignore_ascii_case("Subject") => {
                        subject = h.get("value").and_then(|v| v.as_str()).unwrap_or("").to_string();
                    }
                    _ => {}
                }
            }
        }
        out.push(GmailMessageSummary {
            web_url: format!("https://mail.google.com/mail/u/0/#inbox/{thread_id}"),
            id,
            thread_id,
            from,
            subject,
            snippet,
            date_ms,
            unread,
        });
    }
    ensure_current_gmail_credential_epoch(epoch)?;
    Ok(out)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn parses_oauth_query_values() {
        assert_eq!(parse_query_param("state=abc&code=a%2Bb%3D", "code").as_deref(), Some("a+b="));
        assert_eq!(parse_query_param("error=access_denied", "state"), None);
        assert_eq!(parse_query_param("state=hello+world", "state").as_deref(), Some("hello world"));
    }

    #[test]
    fn rejects_unrecognized_gmail_credential_keys() {
        assert!(keyring_entry("gmail", "arbitrary-key").is_err());
        assert!(keyring_entry("unknown-service", "access-token").is_err());
    }

    #[test]
    fn parses_incoming_socketio_new_message() {
        let pkt = r#"42["new-message",{"guid":"msg-1","text":"Hey there!","isFromMe":false,"dateCreated":1700000000000,"handle":{"address":"+15551234567"},"chats":[{"guid":"iMessage;-;+15551234567","displayName":"Alex"}]}]"#;
        let parsed = parse_socketio_new_message(pkt).expect("should parse");
        assert_eq!(parsed.guid, "msg-1");
        assert_eq!(parsed.chat_guid, "iMessage;-;+15551234567");
        assert_eq!(parsed.sender, "+15551234567");
        assert_eq!(parsed.text, "Hey there!");
    }

    #[test]
    fn ignores_outgoing_from_me_messages() {
        let pkt = r#"42["new-message",{"guid":"msg-2","text":"Sent by me","isFromMe":true}]"#;
        assert!(parse_socketio_new_message(pkt).is_none());
    }

    #[test]
    fn bluebubbles_connection_requires_default_namespace_acknowledgment() {
        assert!(socketio_connected("40"));
        assert!(socketio_connected(r#"40{"sid":"server-id"}"#));
        assert!(!socketio_connected(r#"44{"message":"unauthorized"}"#));
        assert!(!socketio_connected("40/private,"));
        assert!(!socketio_connected("2"));
    }

    #[test]
    fn signalrgb_effect_launcher_uses_silent_mode_but_view_links_do_not() {
        assert_eq!(
            signalrgb_silent_effect_arg("signalrgb://effect/apply/Rainbow%20Rise")
                .unwrap().as_deref(),
            Some("--url=effect/apply/Rainbow%20Rise?-silentlaunch-")
        );
        assert_eq!(signalrgb_silent_effect_arg("signalrgb://view/dashboard"), Ok(None));
        assert!(signalrgb_silent_effect_arg("signalrgb://effect/apply/").is_err());
        assert!(signalrgb_silent_effect_arg("signalrgb://effect/apply/Rainbow?show=true").is_err());
        assert!(signalrgb_silent_effect_arg("signalrgb://effect/apply/Rainbow%2").is_err());
    }

    #[test]
    fn gmail_oauth_guard_blocks_concurrent_and_releases_on_drop() {
        let g1 = GmailOAuthGuard::acquire().expect("first guard should succeed");
        assert!(GmailOAuthGuard::acquire().is_err());
        drop(g1);
        let _g2 = GmailOAuthGuard::acquire().expect("guard should release on drop");
    }

    #[test]
    fn gmail_disconnect_invalidates_an_open_sign_in_attempt() {
        let pending = GMAIL_CREDENTIAL_EPOCH.load(Ordering::Acquire);
        assert!(ensure_current_gmail_credential_epoch(pending).is_ok());
        GMAIL_CREDENTIAL_EPOCH.fetch_add(1, Ordering::AcqRel);
        assert!(ensure_current_gmail_credential_epoch(pending).is_err());
        assert!(ensure_current_gmail_credential_epoch(pending + 1).is_ok());
    }

    #[test]
    fn oauth_callback_ignores_non_callback_requests() {
        assert_eq!(
            extract_oauth_callback_query("GET /callback?state=abc&code=123 HTTP/1.1\r\n"),
            Some("state=abc&code=123")
        );
        assert_eq!(
            extract_oauth_callback_query("GET /favicon.ico HTTP/1.1\r\n"),
            None
        );
        assert_eq!(extract_oauth_callback_query(""), None);
    }
    
    #[test]
    fn backoff_doubles_and_caps_at_60s() {
        assert_eq!(next_backoff_secs(2), 4);
        assert_eq!(next_backoff_secs(16), 32);
        assert_eq!(next_backoff_secs(40), 60);
        assert_eq!(next_backoff_secs(60), 60);
    }

    #[test]
    fn signalrgb_status_times_out_without_blocking_concurrent_tasks() {
        let rt = tokio::runtime::Builder::new_current_thread()
            .enable_all()
            .build()
            .expect("build current-thread tokio runtime");

        rt.block_on(async {
            let listener = tokio::net::TcpListener::bind("127.0.0.1:0")
                .await
                .expect("bind stalled tcp listener");
            let addr = listener.local_addr().expect("listener local addr");

            // Accept connections and hold them open without replying so the request stalls until timeout.
            let server_task = tokio::spawn(async move {
                let mut held = Vec::new();
                while let Ok((stream, _)) = listener.accept().await {
                    held.push(stream);
                }
            });

            let start = std::time::Instant::now();
            let base_url = format!("http://127.0.0.1:{}", addr.port());

            let status_task = tokio::spawn(signalrgb_status(Some(base_url)));
            let concurrent_task = tokio::spawn(async move {
                tokio::time::sleep(Duration::from_millis(50)).await;
                start.elapsed()
            });

            let concurrent_elapsed = concurrent_task
                .await
                .expect("concurrent task should complete");
            assert!(
                concurrent_elapsed < Duration::from_secs(2),
                "concurrent task was starved while signalrgb_status waited: {:?}",
                concurrent_elapsed
            );

            let status_res = status_task
                .await
                .expect("signalrgb_status task should complete");
            server_task.abort();

            let status = status_res.expect("signalrgb_status should return offline status on timeout");
            assert_eq!(status.state, "offline");
            assert!(
                start.elapsed() >= Duration::from_secs(2),
                "expected signalrgb_status to wait for its timeout before returning offline"
            );
        });
    }

    #[test]
    fn gmail_worker_does_not_serialize_concurrent_operations_behind_a_global_lock() {
        let rt = tokio::runtime::Builder::new_multi_thread()
            .worker_threads(2)
            .enable_all()
            .build()
            .expect("build runtime");
        rt.block_on(async {
            let started = std::sync::Arc::new(std::sync::Barrier::new(2));
            let s1 = started.clone();
            let s2 = started.clone();
            let t1 = tokio::spawn(gmail_worker(move || {
                s1.wait();
                Ok(1u8)
            }));
            let t2 = tokio::spawn(gmail_worker(move || {
                s2.wait();
                Ok(2u8)
            }));
            let res = tokio::time::timeout(Duration::from_secs(2), async {
                let a = t1.await.expect("join t1").expect("t1 ok");
                let b = t2.await.expect("join t2").expect("t2 ok");
                (a, b)
            })
            .await
            .expect("concurrent gmail_worker tasks should not deadlock on a global lock");
            assert_eq!(res, (1, 2));
        });
    }

    #[test]
    fn gmail_epoch_guard_blocks_stale_writes_after_disconnect_bump() {
        let (epoch, _) = gmail_read_with_epoch(|| ());
        assert!(gmail_with_epoch_guard(epoch, || Ok(())).is_ok());
        gmail_bump_epoch_locked(|| Ok(())).expect("bump epoch");
        assert!(gmail_with_epoch_guard(epoch, || Ok(())).is_err());
    }
}
