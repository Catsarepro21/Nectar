//! Modular third-party integrations backed by OS credential storage (`keyring`)
//! and official documented REST endpoints (BlueBubbles & SignalRGB).
//!
//! All integrations are strictly opt-in and called on demand; no background
//! threads or polling loops are spawned here.

use serde::{Deserialize, Serialize};
use std::time::Duration;

const KEYRING_PREFIX: &str = "nectar-dev-integration";

fn keyring_entry(service: &str, account: &str) -> Result<keyring::Entry, String> {
    if service != "bluebubbles" {
        return Err("Unsupported integration credential".into());
    }
    let acct = normalize_http_base(account)?;
    let svc = format!("{KEYRING_PREFIX}:bluebubbles");
    keyring::Entry::new(&svc, &acct).map_err(|_| "Credential storage unavailable".into())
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
