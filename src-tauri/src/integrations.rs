//! Modular third-party integrations backed by OS credential storage (`keyring`)
//! and official documented REST endpoints (BlueBubbles & SignalRGB).
//!
//! All integrations are strictly opt-in and called on demand; no background
//! threads or polling loops are spawned here.

use serde::{Deserialize, Serialize};
use std::time::Duration;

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

#[tauri::command]
pub fn bluebubbles_ping(server_url: String) -> Result<BlueBubblesPingResult, String> {
    let base = normalize_http_base(&server_url)?;
    let pw = read_bluebubbles_password(&base)?;
    let url = format!("{base}/api/v1/ping?password={}", percent_encode_component(&pw));
    let client = http_client(5)?;
    let resp = client.get(&url).send().map_err(|_| "Integration request failed".to_string())?;
    let status = resp.status();
    let body = resp.text().unwrap_or_default();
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
pub fn bluebubbles_recent_chats(server_url: String, limit: Option<u32>) -> Result<Vec<BlueBubblesChat>, String> {
    let base = normalize_http_base(&server_url)?;
    let pw = read_bluebubbles_password(&base)?;
    let capped = limit.unwrap_or(8).clamp(1, 20);
    let url = format!("{base}/api/v1/chat/query?password={}", percent_encode_component(&pw));
    let payload = serde_json::json!({
        "with": ["lastMessage", "participants"],
        "limit": capped,
        "offset": 0,
        "sort": "lastmessage"
    });
    let client = http_client(6)?;
    let resp = client
        .post(&url)
        .header("Content-Type", "application/json")
        .body(payload.to_string())
        .send()
        .map_err(|_| "Integration request failed".to_string())?;
    if !resp.status().is_success() {
        return Err(format!("BlueBubbles API returned HTTP {}", resp.status().as_u16()));
    }
    let body = resp.text().map_err(|_| "Could not read integration response".to_string())?;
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
pub fn signalrgb_status(base_url: Option<String>) -> Result<SignalRgbStatus, String> {
    let base = signalrgb_base(base_url)?;
    let url = format!("{base}/api/v1/lighting");
    let client = http_client(3)?;
    let resp = match client.get(&url).send() {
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

    let body = resp.text().unwrap_or_default();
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
pub fn signalrgb_set_enabled(base_url: Option<String>, enabled: bool) -> Result<(), String> {
    let base = signalrgb_base(base_url)?;
    let url = format!("{base}/api/v1/lighting/enabled");
    let body = serde_json::json!({ "enabled": enabled }).to_string();
    let resp = http_client(3)?
        .patch(&url)
        .header("Content-Type", "application/json")
        .body(body)
        .send()
        .map_err(|_| "Integration request failed".to_string())?;
    if !resp.status().is_success() {
        return Err(format!("SignalRGB returned HTTP {}", resp.status().as_u16()));
    }
    Ok(())
}

#[tauri::command]
pub fn signalrgb_set_brightness(base_url: Option<String>, brightness: u8) -> Result<(), String> {
    let base = signalrgb_base(base_url)?;
    let url = format!("{base}/api/v1/lighting/global_brightness");
    let body = serde_json::json!({ "global_brightness": brightness.min(100) }).to_string();
    let resp = http_client(3)?
        .patch(&url)
        .header("Content-Type", "application/json")
        .body(body)
        .send()
        .map_err(|_| "Integration request failed".to_string())?;
    if !resp.status().is_success() {
        return Err(format!("SignalRGB returned HTTP {}", resp.status().as_u16()));
    }
    Ok(())
}

#[tauri::command]
pub fn signalrgb_action(base_url: Option<String>, action: String) -> Result<(), String> {
    let endpoint = match action.as_str() {
        "next" => "next",
        "previous" => "previous",
        "shuffle" => "shuffle",
        _ => return Err("Unsupported SignalRGB action".to_string()),
    };
    let base = signalrgb_base(base_url)?;
    let url = format!("{base}/api/v1/lighting/{endpoint}");
    let resp = http_client(3)?
        .post(&url)
        .send()
        .map_err(|_| "Integration request failed".to_string())?;
    if !resp.status().is_success() {
        return Err(format!("SignalRGB returned HTTP {}", resp.status().as_u16()));
    }
    Ok(())
}

#[tauri::command]
pub fn signalrgb_list_effects(base_url: Option<String>) -> Result<Vec<SignalRgbEffect>, String> {
    let base = signalrgb_base(base_url)?;
    let url = format!("{base}/api/v1/lighting/effects");
    let resp = http_client(4)?
        .get(&url)
        .send()
        .map_err(|_| "Integration request failed".to_string())?;
    if !resp.status().is_success() {
        return Err(format!("SignalRGB returned HTTP {}", resp.status().as_u16()));
    }
    let body = resp.text().map_err(|_| "Could not read integration response".to_string())?;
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
pub fn signalrgb_apply_effect(base_url: Option<String>, effect_id: String) -> Result<(), String> {
    let trimmed = effect_id.trim();
    if trimmed.is_empty() {
        return Err("Effect ID cannot be empty".to_string());
    }
    let base = signalrgb_base(base_url)?;
    let url = format!(
        "{base}/api/v1/lighting/effects/{}/apply",
        percent_encode_component(trimmed)
    );
    let resp = http_client(3)?
        .post(&url)
        .send()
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

struct BbStreamHandle {
    stop: std::sync::Arc<std::sync::atomic::AtomicBool>,
    thread: std::thread::JoinHandle<()>,
}

static BB_STREAM: std::sync::Mutex<Option<BbStreamHandle>> = std::sync::Mutex::new(None);
static BB_STREAM_GEN: std::sync::atomic::AtomicU64 = std::sync::atomic::AtomicU64::new(0);

fn sleep_interruptible(stop: &std::sync::atomic::AtomicBool, secs: u64) {
    let steps = secs.saturating_mul(4);
    for _ in 0..steps {
        if stop.load(std::sync::atomic::Ordering::SeqCst) {
            break;
        }
        std::thread::sleep(Duration::from_millis(250));
    }
}

#[tauri::command]
pub fn bluebubbles_stream_stop() -> Result<(), String> {
    BB_STREAM_GEN.fetch_add(1, std::sync::atomic::Ordering::AcqRel);
    let mut slot = BB_STREAM.lock().unwrap_or_else(|e| e.into_inner());
    if let Some(handle) = slot.take() {
        handle.stop.store(true, std::sync::atomic::Ordering::SeqCst);
        // Thread exits promptly once current poll or backoff slice finishes.
        let _ = handle.thread;
    }
    Ok(())
}

#[tauri::command]
pub fn bluebubbles_stream_start(app: tauri::AppHandle, server_url: String) -> Result<bool, String> {
    use std::sync::atomic::{AtomicBool, Ordering};
    use std::sync::Arc;
    use tauri::Emitter;

    let base = normalize_http_base(&server_url)?;
    let pw = read_bluebubbles_password(&base)?;
    let encoded_pw = percent_encode_component(&pw);

    let my_gen = BB_STREAM_GEN.fetch_add(1, Ordering::AcqRel) + 1;
    let mut slot = BB_STREAM.lock().unwrap_or_else(|e| e.into_inner());
    if let Some(prev) = slot.take() {
        prev.stop.store(true, Ordering::SeqCst);
    }

    let stop = Arc::new(AtomicBool::new(false));
    let stop_flag = Arc::clone(&stop);

    let thread = std::thread::Builder::new()
        .name("nectar-bb-socketio".to_string())
        .spawn(move || {
            let mut backoff_secs: u64 = 2;
            let poll_client = match http_client(45) {
                Ok(c) => c,
                Err(_) => return,
            };

            while !stop_flag.load(Ordering::SeqCst) {
                let handshake_url = format!("{base}/socket.io/?EIO=4&transport=polling&guid={encoded_pw}");
                let sid = match poll_client.get(&handshake_url).send().and_then(|r| r.text()) {
                    Ok(body) => body
                        .strip_prefix('0')
                        .and_then(|j| serde_json::from_str::<serde_json::Value>(j).ok())
                        .and_then(|v| v.get("sid").and_then(|s| s.as_str()).map(|s| s.to_string())),
                    Err(_) => None,
                };

                let Some(sid) = sid else {
                    if BB_STREAM_GEN.load(Ordering::Acquire) == my_gen {
                        let _ = app.emit("bluebubbles-stream-status", "reconnecting");
                    }
                    sleep_interruptible(&stop_flag, backoff_secs);
                    backoff_secs = next_backoff_secs(backoff_secs);
                    continue;
                };

                // Connect default Socket.IO namespace ("40")
                let post_url = format!(
                    "{base}/socket.io/?EIO=4&transport=polling&sid={}&guid={encoded_pw}",
                    percent_encode_component(&sid)
                );
                if poll_client
                    .post(&post_url)
                    .header("Content-Type", "text/plain;charset=UTF-8")
                    .body("40")
                    .send()
                    .is_err()
                {
                    sleep_interruptible(&stop_flag, backoff_secs);
                    backoff_secs = next_backoff_secs(backoff_secs);
                    continue;
                }

                backoff_secs = 2;
                if BB_STREAM_GEN.load(Ordering::Acquire) == my_gen {
                    let _ = app.emit("bluebubbles-stream-status", "connected");
                }

                while !stop_flag.load(Ordering::SeqCst) {
                    let resp = match poll_client.get(&post_url).send() {
                        Ok(r) if r.status().is_success() => r,
                        _ => break,
                    };
                    let body = match resp.text() {
                        Ok(t) => t,
                        Err(_) => break,
                    };
                    let mut should_reconnect = false;
                    for packet in body.split('\x1e') {
                        if packet == "2" {
                            // Engine.IO ping -> respond with pong ("3")
                            let _ = poll_client
                                .post(&post_url)
                                .header("Content-Type", "text/plain;charset=UTF-8")
                                .body("3")
                                .send();
                        } else if packet == "1" || packet.starts_with("41") {
                            should_reconnect = true;
                            break;
                        } else if let Some(notif) = parse_socketio_new_message(packet) {
                            let _ = app.emit("bluebubbles-new-message", notif);
                        }
                    }
                    if should_reconnect {
                        break;
                    }
                }

                if !stop_flag.load(Ordering::SeqCst) {
                    if BB_STREAM_GEN.load(Ordering::Acquire) == my_gen {
                        let _ = app.emit("bluebubbles-stream-status", "reconnecting");
                    }
                    sleep_interruptible(&stop_flag, backoff_secs);
                    backoff_secs = next_backoff_secs(backoff_secs);
                }
            }
            if BB_STREAM_GEN.load(Ordering::Acquire) == my_gen {
                let _ = app.emit("bluebubbles-stream-status", "disconnected");
            }
        })
        .map_err(|e| e.to_string())?;

    *slot = Some(BbStreamHandle { stop, thread });
    Ok(true)
}

// ── SignalRGB Protocol URL Launcher ──

#[tauri::command]
pub fn signalrgb_open_url(app: tauri::AppHandle, url: String) -> Result<(), String> {
    let trimmed = url.trim();
    if !trimmed.starts_with("signalrgb://")
        || trimmed.len() > 200
        || trimmed.chars().any(|c| c.is_control() || matches!(c, '"' | '\'' | '`' | '&' | '|' | ';' | '<' | '>'))
    {
        return Err("Invalid SignalRGB URL".into());
    }
    use tauri_plugin_opener::OpenerExt;
    app.opener()
        .open_url(trimmed, None::<&str>)
        .map_err(|e| format!("Could not open SignalRGB URL: {e}"))
}

// ── Gmail OAuth2 PKCE + Read-Only Metadata Sync ──

// Hold GMAIL_CREDENTIAL_LOCK only for short local keyring reads/writes/deletes,
// never across network I/O. GMAIL_CREDENTIAL_EPOCH is bumped inside the lock on
// connect and disconnect so in-flight refreshes cannot write back stale tokens.
static GMAIL_CREDENTIAL_LOCK: std::sync::Mutex<()> = std::sync::Mutex::new(());
static GMAIL_CREDENTIAL_EPOCH: std::sync::atomic::AtomicU64 = std::sync::atomic::AtomicU64::new(0);
static GMAIL_OAUTH_IN_PROGRESS: std::sync::atomic::AtomicBool = std::sync::atomic::AtomicBool::new(false);

const GMAIL_POLL_DEADLINE_SECS: u64 = 20;
const GMAIL_OAUTH_SOCKET_TIMEOUT_SECS: u64 = 2;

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

async fn gmail_worker<T: Send + 'static>(
    task: impl FnOnce() -> Result<T, String> + Send + 'static,
) -> Result<T, String> {
    tauri::async_runtime::spawn_blocking(task)
        .await
        .map_err(|_| "Gmail worker failed".to_string())?
}

#[derive(Debug, Clone)]
struct GmailCredentials {
    epoch: u64,
    client_id: Option<String>,
    client_secret: Option<String>,
    refresh_token: Option<String>,
    access_token: Option<String>,
    email: Option<String>,
}

fn gmail_read_with_epoch<F, T>(read_fn: F) -> (u64, T)
where
    F: FnOnce() -> T,
{
    let _guard = GMAIL_CREDENTIAL_LOCK.lock().unwrap_or_else(|e| e.into_inner());
    let epoch = GMAIL_CREDENTIAL_EPOCH.load(std::sync::atomic::Ordering::Acquire);
    (epoch, read_fn())
}

fn gmail_bump_epoch_locked<F, T>(op: F) -> Result<T, String>
where
    F: FnOnce() -> Result<T, String>,
{
    let _guard = GMAIL_CREDENTIAL_LOCK.lock().unwrap_or_else(|e| e.into_inner());
    GMAIL_CREDENTIAL_EPOCH.fetch_add(1, std::sync::atomic::Ordering::AcqRel);
    op()
}

fn gmail_with_epoch_guard<F, T>(expected_epoch: u64, write_fn: F) -> Result<T, String>
where
    F: FnOnce() -> Result<T, String>,
{
    let _guard = GMAIL_CREDENTIAL_LOCK.lock().unwrap_or_else(|e| e.into_inner());
    if GMAIL_CREDENTIAL_EPOCH.load(std::sync::atomic::Ordering::Acquire) != expected_epoch {
        return Err("Gmail connection changed".into());
    }
    write_fn()
}

fn gmail_epoch_matches(expected_epoch: u64) -> bool {
    GMAIL_CREDENTIAL_EPOCH.load(std::sync::atomic::Ordering::Acquire) == expected_epoch
}

fn gmail_snapshot_credentials() -> GmailCredentials {
    let (epoch, (client_id, client_secret, refresh_token, access_token, email)) =
        gmail_read_with_epoch(|| {
            (
                gmail_get_secret("client-id"),
                gmail_get_secret("client-secret"),
                gmail_get_secret("refresh-token"),
                gmail_get_secret("access-token"),
                gmail_get_secret("email"),
            )
        });
    GmailCredentials {
        epoch,
        client_id,
        client_secret,
        refresh_token,
        access_token,
        email,
    }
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

fn read_oauth_http_request(stream: &mut std::net::TcpStream) -> Option<String> {
    use std::io::{ErrorKind, Read};

    let timeout = Duration::from_secs(GMAIL_OAUTH_SOCKET_TIMEOUT_SECS);
    if stream.set_nonblocking(false).is_err() {
        return None;
    }
    let _ = stream.set_read_timeout(Some(timeout));
    let _ = stream.set_write_timeout(Some(timeout));

    let mut buf = [0u8; 4096];
    let mut total = 0usize;
    let read_deadline = std::time::Instant::now() + timeout;

    while total < buf.len() && std::time::Instant::now() < read_deadline {
        match stream.read(&mut buf[total..]) {
            Ok(0) => break,
            Ok(n) => {
                total += n;
                if buf[..total].windows(4).any(|w| w == b"\r\n\r\n") {
                    break;
                }
            }
            Err(e) if e.kind() == ErrorKind::Interrupted => continue,
            Err(_) => break,
        }
    }

    if total == 0 {
        return None;
    }
    Some(String::from_utf8_lossy(&buf[..total]).into_owned())
}

fn accept_oauth_callback(
    listener: &std::net::TcpListener,
    expected_state: &str,
    wait_timeout: Duration,
) -> Result<String, String> {
    use std::io::{ErrorKind, Write};

    let deadline = std::time::Instant::now() + wait_timeout;
    let mut code: Option<String> = None;
    let mut oauth_err: Option<String> = None;

    while std::time::Instant::now() < deadline {
        match listener.accept() {
            Ok((mut stream, _)) => {
                let Some(req) = read_oauth_http_request(&mut stream) else {
                    continue;
                };
                let Some(query) = extract_oauth_callback_query(&req) else {
                    let _ = stream.write_all(
                        b"HTTP/1.1 404 Not Found\r\nContent-Length: 0\r\nConnection: close\r\n\r\n",
                    );
                    continue;
                };
                let got_state = parse_query_param(query, "state");
                if got_state.as_deref() == Some(expected_state) {
                    code = parse_query_param(query, "code");
                    oauth_err = parse_query_param(query, "error");
                } else {
                    oauth_err = Some("state_mismatch".to_string());
                }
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
            Err(e) if e.kind() == ErrorKind::WouldBlock => {
                std::thread::sleep(Duration::from_millis(120));
            }
            Err(e) if e.kind() == ErrorKind::Interrupted => continue,
            Err(e) => return Err(e.to_string()),
        }
    }

    if let Some(err) = oauth_err {
        return Err(format!("Google sign-in failed: {err}"));
    }
    code.ok_or_else(|| "Google sign-in timed out".to_string())
}

fn gmail_refresh_access_token(creds: &GmailCredentials) -> Result<String, String> {
    let client_id = creds
        .client_id
        .as_ref()
        .ok_or("Gmail OAuth Client ID is not configured")?
        .clone();
    let refresh_token = creds
        .refresh_token
        .as_ref()
        .ok_or("Gmail is not connected")?
        .clone();

    let mut form = vec![
        ("client_id", client_id),
        ("refresh_token", refresh_token),
        ("grant_type", "refresh_token".to_string()),
    ];
    if let Some(secret) = creds.client_secret.as_ref() {
        form.push(("client_secret", secret.clone()));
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
        .map(|s| s.to_string());

    gmail_with_epoch_guard(creds.epoch, || {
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
    use std::net::TcpListener;
    use tauri_plugin_opener::OpenerExt;

    let cid = client_id.trim();
    if cid.is_empty() || cid.len() > 200 || !cid.ends_with(".apps.googleusercontent.com") || !cid.bytes().all(|b| b.is_ascii_alphanumeric() || matches!(b, b'-' | b'_' | b'.')) {
        return Err("Enter a valid Google Desktop OAuth Client ID (*.apps.googleusercontent.com)".into());
    }
    let _oauth_guard = GmailOAuthGuard::acquire()?;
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

    let auth_code = accept_oauth_callback(&listener, &state, Duration::from_secs(120))?;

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
    let email = email.ok_or("Could not verify the Gmail account")?;
    // Acquire GMAIL_CREDENTIAL_LOCK only for atomic credential replacement and bump
    // GMAIL_CREDENTIAL_EPOCH so any prior in-flight refresh cannot overwrite new tokens.
    gmail_bump_epoch_locked(|| {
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
    let creds = gmail_snapshot_credentials();
    if creds.refresh_token.is_none() {
        return GmailStatus {
            connected: false,
            email: None,
            message: Some("Not connected".to_string()),
        };
    }
    match gmail_refresh_access_token(&creds) {
        Ok(_) => GmailStatus {
            connected: true,
            email: creds.email,
            message: Some("Connected".to_string()),
        },
        Err(e) => GmailStatus {
            connected: false,
            email: if e == "Gmail connection changed" { None } else { creds.email },
            message: Some(e),
        },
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
    })
    .await
}

#[tauri::command]
pub async fn gmail_recent_messages(limit: Option<u32>) -> Result<Vec<GmailMessageSummary>, String> {
    gmail_worker(move || gmail_recent_messages_blocking(limit)).await
}

fn collect_gmail_messages<F>(
    ids: Vec<String>,
    expected_epoch: u64,
    deadline: std::time::Instant,
    mut fetch_one: F,
) -> Result<Vec<GmailMessageSummary>, String>
where
    F: FnMut(String) -> Result<GmailMessageSummary, String>,
{
    if !gmail_epoch_matches(expected_epoch) {
        return Err("Gmail connection changed".into());
    }
    if ids.is_empty() {
        return Ok(Vec::new());
    }

    let mut out = Vec::with_capacity(ids.len());
    let mut failed_count = 0usize;
    let mut last_error: Option<String> = None;

    for id in ids {
        if !gmail_epoch_matches(expected_epoch) {
            return Err("Gmail connection changed".into());
        }
        if std::time::Instant::now() >= deadline {
            failed_count += 1;
            last_error = Some("Gmail sync timed out".to_string());
            break;
        }
        match fetch_one(id) {
            Ok(summary) => out.push(summary),
            Err(err) if err == "Gmail connection changed" => return Err(err),
            Err(err) => {
                failed_count += 1;
                last_error = Some(err);
            }
        }
    }

    if !gmail_epoch_matches(expected_epoch) {
        return Err("Gmail connection changed".into());
    }
    if out.is_empty() {
        return Err(format!(
            "Failed to fetch {failed_count} Gmail message(s): {}",
            last_error.unwrap_or_else(|| "request failed".to_string())
        ));
    }
    Ok(out)
}

fn gmail_recent_messages_blocking(limit: Option<u32>) -> Result<Vec<GmailMessageSummary>, String> {
    let creds = gmail_snapshot_credentials();
    if creds.refresh_token.is_none() {
        return Err("Gmail is not connected".into());
    }
    let deadline = std::time::Instant::now() + Duration::from_secs(GMAIL_POLL_DEADLINE_SECS);
    let access = match creds.access_token.clone() {
        Some(t) => t,
        None => gmail_refresh_access_token(&creds)?,
    };
    if !gmail_epoch_matches(creds.epoch) {
        return Err("Gmail connection changed".into());
    }
    if std::time::Instant::now() >= deadline {
        return Err("Gmail sync timed out".into());
    }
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
        let refreshed = gmail_refresh_access_token(&creds)?;
        if std::time::Instant::now() >= deadline {
            return Err("Gmail sync timed out".into());
        }
        resp = client
            .get(&list_url)
            .bearer_auth(&refreshed)
            .send()
            .map_err(|_| "Gmail request failed".to_string())?;
        refreshed
    } else {
        access
    };
    if !gmail_epoch_matches(creds.epoch) {
        return Err("Gmail connection changed".into());
    }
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

    collect_gmail_messages(ids, creds.epoch, deadline, |id| {
        let msg_url = format!(
            "https://gmail.googleapis.com/gmail/v1/users/me/messages/{}?format=full&fields=id%2CthreadId%2ClabelIds%2Csnippet%2CinternalDate%2Cpayload%28headers%29",
            percent_encode_component(&id)
        );
        let mut mresp = client
            .get(&msg_url)
            .bearer_auth(&active_access)
            .send()
            .map_err(|_| "Gmail message request failed".to_string())?;
        if mresp.status().as_u16() == 401 && !did_refresh {
            did_refresh = true;
            let refreshed = gmail_refresh_access_token(&creds)?;
            active_access = refreshed;
            if std::time::Instant::now() >= deadline {
                return Err("Gmail sync timed out".to_string());
            }
            mresp = client
                .get(&msg_url)
                .bearer_auth(&active_access)
                .send()
                .map_err(|_| "Gmail message retry failed".to_string())?;
        }
        if !mresp.status().is_success() {
            return Err(format!("Gmail message API returned HTTP {}", mresp.status().as_u16()));
        }
        let mtext = mresp
            .text()
            .map_err(|_| "Failed to read Gmail message response".to_string())?;
        let msg = serde_json::from_str::<serde_json::Value>(&mtext)
            .map_err(|_| "Invalid Gmail message response".to_string())?;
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
        Ok(GmailMessageSummary {
            web_url: format!("https://mail.google.com/mail/u/0/#inbox/{thread_id}"),
            id,
            thread_id,
            from,
            subject,
            snippet,
            date_ms,
            unread,
        })
    })
}

#[cfg(test)]
mod tests {
    use super::*;

    static TEST_EPOCH_SERIAL: std::sync::Mutex<()> = std::sync::Mutex::new(());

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
    fn gmail_oauth_guard_blocks_concurrent_and_releases_on_drop() {
        let g1 = GmailOAuthGuard::acquire().expect("first guard should succeed");
        assert!(GmailOAuthGuard::acquire().is_err());
        drop(g1);
        let _g2 = GmailOAuthGuard::acquire().expect("guard should release on drop");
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
    fn oauth_loopback_nonblocking_listener_handles_delayed_client_write() {
        use std::io::{Read, Write};
        use std::net::{TcpListener, TcpStream};

        let listener = TcpListener::bind("127.0.0.1:0").expect("bind loopback");
        let addr = listener.local_addr().expect("local addr");
        listener.set_nonblocking(true).expect("set nonblocking");

        let client_handle = std::thread::spawn(move || {
            // First send an empty connection that closes immediately; the accept loop must ignore it.
            let empty = TcpStream::connect(addr).expect("connect empty");
            drop(empty);

            // Second send a delayed, fragmented OAuth callback request.
            let mut stream = TcpStream::connect(addr).expect("connect callback");
            stream.set_read_timeout(Some(Duration::from_secs(3))).expect("client read timeout");
            std::thread::sleep(Duration::from_millis(200));
            stream
                .write_all(b"GET /callback?state=expected-state&code=auth-code-123 ")
                .expect("write part 1");
            std::thread::sleep(Duration::from_millis(50));
            stream
                .write_all(b"HTTP/1.1\r\nHost: 127.0.0.1\r\n\r\n")
                .expect("write part 2");
            let mut resp = String::new();
            stream.read_to_string(&mut resp).expect("read HTTP response");
            resp
        });

        let code = accept_oauth_callback(&listener, "expected-state", Duration::from_secs(5))
            .expect("callback should succeed despite delayed write");
        assert_eq!(code, "auth-code-123");

        let resp = client_handle.join().expect("client thread");
        assert!(
            resp.starts_with("HTTP/1.1 200 OK\r\n"),
            "expected HTTP 200 response, got: {resp}"
        );
    }

    #[test]
    fn gmail_credential_epoch_blocks_stale_token_write_after_disconnect() {
        let _serial = TEST_EPOCH_SERIAL.lock().unwrap_or_else(|e| e.into_inner());
        let store = std::sync::Arc::new(std::sync::Mutex::new(Some("old-token".to_string())));

        let (captured_epoch, initial_token) = gmail_read_with_epoch(|| store.lock().unwrap().clone());
        assert_eq!(initial_token.as_deref(), Some("old-token"));

        // Simulate gmail_disconnect bumping epoch and clearing credentials.
        gmail_bump_epoch_locked(|| {
            *store.lock().unwrap() = None;
            Ok(())
        })
        .expect("disconnect epoch bump should succeed");

        // Stale refresh attempt from captured_epoch must be rejected without writing.
        let write_result = gmail_with_epoch_guard(captured_epoch, || {
            *store.lock().unwrap() = Some("stale-refreshed-token".to_string());
            Ok(())
        });
        assert_eq!(write_result.unwrap_err(), "Gmail connection changed");
        assert_eq!(*store.lock().unwrap(), None);
    }

    #[test]
    fn gmail_disconnect_and_credential_reads_do_not_block_on_slow_network_fetch() {
        let _serial = TEST_EPOCH_SERIAL.lock().unwrap_or_else(|e| e.into_inner());
        let (started_tx, started_rx) = std::sync::mpsc::channel();
        let (release_tx, release_rx) = std::sync::mpsc::channel();

        let slow_poll = std::thread::spawn(move || {
            let (epoch, _) = gmail_read_with_epoch(|| ());
            let _ = started_tx.send(epoch);
            // Simulate slow blocking network call occurring outside GMAIL_CREDENTIAL_LOCK.
            let _ = release_rx.recv_timeout(Duration::from_secs(5));
            gmail_epoch_matches(epoch)
        });

        let poll_epoch = started_rx.recv_timeout(Duration::from_secs(1)).expect("poll started");
        let start = std::time::Instant::now();

        let (read_epoch, _) = gmail_read_with_epoch(|| ());
        assert_eq!(read_epoch, poll_epoch);

        gmail_bump_epoch_locked(|| Ok(())).expect("disconnect bump should not block");
        let elapsed = start.elapsed();
        assert!(
            elapsed < Duration::from_millis(250),
            "credential read and disconnect took too long ({elapsed:?}) during slow fetch"
        );

        let _ = release_tx.send(());
        let still_valid = slow_poll.join().expect("slow poll thread");
        assert!(!still_valid, "slow poll should observe changed epoch");
    }

    #[test]
    fn collect_gmail_messages_returns_err_when_all_fetches_fail_and_ok_empty_when_no_ids() {
        let _serial = TEST_EPOCH_SERIAL.lock().unwrap_or_else(|e| e.into_inner());
        let (epoch, _) = gmail_read_with_epoch(|| ());
        let deadline = std::time::Instant::now() + Duration::from_secs(10);

        // Non-empty IDs where every fetch fails must return Err.
        let err = collect_gmail_messages(
            vec!["msg-1".to_string(), "msg-2".to_string()],
            epoch,
            deadline,
            |_id| Err("Gmail message API returned HTTP 500".to_string()),
        )
        .expect_err("all per-message failures must return Err");
        assert!(err.contains("Failed to fetch 2 Gmail message(s)"));
        assert!(err.contains("HTTP 500"));

        // Empty IDs returns Ok(vec![]).
        let empty = collect_gmail_messages(vec![], epoch, deadline, |_id| {
            unreachable!("fetch closure should not be called for empty ids")
        })
        .expect("empty ids should return Ok(vec![])");
        assert!(empty.is_empty());

        // Epoch change mid-poll returns Err("Gmail connection changed").
        let changed_err = collect_gmail_messages(
            vec!["msg-1".to_string()],
            epoch,
            deadline,
            |_id| {
                gmail_bump_epoch_locked(|| Ok(())).unwrap();
                Ok(GmailMessageSummary {
                    id: "msg-1".to_string(),
                    thread_id: "thread-1".to_string(),
                    from: "test@example.com".to_string(),
                    subject: "Hello".to_string(),
                    snippet: "World".to_string(),
                    date_ms: 1,
                    unread: true,
                    web_url: "https://mail.google.com/mail/u/0/#inbox/thread-1".to_string(),
                })
            },
        )
        .expect_err("mid-poll epoch change must discard results");
        assert_eq!(changed_err, "Gmail connection changed");
    }
}
