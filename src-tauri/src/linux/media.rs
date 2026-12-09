
use crate::types::MediaInfo;
use crate::utils::{run, run_ok};
use base64::Engine as _;
use std::io::{Cursor, Read};
use std::net::{IpAddr, Ipv4Addr, Ipv6Addr, SocketAddr, ToSocketAddrs};
use std::sync::Mutex;
use std::time::Duration;
use tauri::{AppHandle, Emitter};

pub static SELECTED: Mutex<Option<String>> = Mutex::new(None);
pub static ACTIVE: Mutex<String> = Mutex::new(String::new());
pub static LAST: Mutex<Option<MediaInfo>> = Mutex::new(None);
static ART_CACHE: Mutex<Option<(String, Option<String>)>> = Mutex::new(None);

const MAX_ARTWORK_BYTES: usize = 5 * 1024 * 1024;
const MAX_DATA_URL_LEN: usize = 5 * 1024 * 1024;
const MAX_IMAGE_DIMENSION: u32 = 4096;
const MAX_IMAGE_ALLOC_BYTES: u64 = 64 * 1024 * 1024;
const MAX_REDIRECTS: usize = 5;
const ALLOWED_DATA_PREFIXES: &[&str] = &[
    "data:image/png;base64,",
    "data:image/jpeg;base64,",
    "data:image/webp;base64,",
];

#[derive(Clone, Debug)]
pub struct Player {
    pub id: String,
    pub status: String,
    pub title: String,
    pub artist: String,
    pub art_url: String,
    pub length_us: i64,
    pub position_us: i64,
}

const FIELDS: &str = "{{playerInstance}}\u{1f}{{status}}\u{1f}{{xesam:title}}\u{1f}{{xesam:artist}}\u{1f}{{mpris:artUrl}}\u{1f}{{mpris:length}}\u{1f}{{position}}";

pub fn players() -> Vec<Player> {
    let Some(out) = run("playerctl", &["-a", "metadata", "--format", FIELDS]) else { return Vec::new() };
    out.lines()
        .filter_map(|l| {
            let f: Vec<&str> = l.split('\u{1f}').collect();
            if f.len() < 7 {
                return None;
            }
            Some(Player {
                id: f[0].to_string(),
                status: f[1].to_string(),
                title: f[2].to_string(),
                artist: f[3].to_string(),
                art_url: f[4].to_string(),
                length_us: f[5].parse().unwrap_or(0),
                position_us: f[6].parse().unwrap_or(0),
            })
        })
        .filter(|p| !p.title.is_empty())
        .collect()
}

pub fn app_name(id: &str) -> String {
    let base = id.split('.').next().unwrap_or(id);
    let mut c = base.chars();
    match c.next() {
        Some(f) => f.to_uppercase().collect::<String>() + c.as_str(),
        None => id.to_string(),
    }
}

fn is_public_ipv4(ip: Ipv4Addr) -> bool {
    let o = ip.octets();
    if ip.is_loopback()
        || ip.is_private()
        || ip.is_link_local()
        || ip.is_unspecified()
        || ip.is_multicast()
        || ip.is_broadcast()
        || ip.is_documentation()
    {
        return false;
    }
    // 0.0.0.0/8 ("this network")
    if o[0] == 0 {
        return false;
    }
    // 100.64.0.0/10 (Shared Address Space / CGNAT, RFC 6598)
    if o[0] == 100 && (o[1] & 0b1100_0000) == 64 {
        return false;
    }
    // 192.0.0.0/24 (IETF Protocol Assignments)
    if o[0] == 192 && o[1] == 0 && o[2] == 0 {
        return false;
    }
    // 198.18.0.0/15 (Benchmarking)
    if o[0] == 198 && (o[1] & 0xfe) == 18 {
        return false;
    }
    // 240.0.0.0/4 (Reserved for future use)
    if o[0] >= 240 {
        return false;
    }
    true
}

fn is_public_ipv6(ip: Ipv6Addr) -> bool {
    if let Some(v4) = ip.to_ipv4_mapped() {
        return is_public_ipv4(v4);
    }
    if ip.is_loopback() || ip.is_unspecified() || ip.is_multicast() {
        return false;
    }
    let s = ip.segments();
    // Unique local (fc00::/7)
    if (s[0] & 0xfe00) == 0xfc00 {
        return false;
    }
    // Link-local (fe80::/10)
    if (s[0] & 0xffc0) == 0xfe80 {
        return false;
    }
    // Deprecated site-local (fec0::/10)
    if (s[0] & 0xffc0) == 0xfec0 {
        return false;
    }
    // Documentation (2001:db8::/32)
    if s[0] == 0x2001 && s[1] == 0x0db8 {
        return false;
    }
    // Only allow global unicast (2000::/3)
    (s[0] & 0xe000) == 0x2000
}

fn is_public_ip(ip: IpAddr) -> bool {
    match ip {
        IpAddr::V4(v4) => is_public_ipv4(v4),
        IpAddr::V6(v6) => is_public_ipv6(v6),
    }
}

fn validate_and_resolve_url(raw: &str) -> Option<(reqwest::Url, Option<(String, SocketAddr)>)> {
    let url = reqwest::Url::parse(raw).ok()?;
    if url.scheme() != "https" {
        return None;
    }
    if !url.username().is_empty() || url.password().is_some() {
        return None;
    }
    let host_str = url.host_str()?;
    let port = url.port_or_known_default()?;
    let host_unbracketed = host_str.trim_start_matches('[').trim_end_matches(']');
    if let Ok(ip) = host_unbracketed.parse::<IpAddr>() {
        if !is_public_ip(ip) {
            return None;
        }
        return Some((url, None));
    }
    let addrs: Vec<SocketAddr> = (host_str, port).to_socket_addrs().ok()?.collect();
    if addrs.is_empty() || !addrs.iter().all(|a| is_public_ip(a.ip())) {
        return None;
    }
    let host = host_str.to_string();
    Some((url, Some((host, addrs[0]))))
}

fn read_bounded<R: Read>(reader: R, max_bytes: usize) -> Option<Vec<u8>> {
    let mut buf = Vec::new();
    reader.take((max_bytes as u64) + 1).read_to_end(&mut buf).ok()?;
    if buf.len() > max_bytes {
        return None;
    }
    Some(buf)
}

fn fetch_remote_artwork(initial_url: &str) -> Option<Vec<u8>> {
    let mut current = initial_url.to_string();
    for _ in 0..=MAX_REDIRECTS {
        let (url, pinned) = validate_and_resolve_url(&current)?;
        let mut builder = reqwest::blocking::Client::builder()
            .timeout(Duration::from_secs(5))
            .redirect(reqwest::redirect::Policy::none());
        if let Some((host, addr)) = pinned {
            builder = builder.resolve(&host, addr);
        }
        let client = builder.build().ok()?;
        let resp = client.get(url.clone()).send().ok()?;
        if resp.status().is_redirection() {
            let loc = resp.headers().get(reqwest::header::LOCATION)?.to_str().ok()?;
            let next = url.join(loc).ok()?;
            current = next.into();
            continue;
        }
        if !resp.status().is_success() {
            return None;
        }
        if resp.content_length().is_some_and(|n| n > MAX_ARTWORK_BYTES as u64) {
            return None;
        }
        return read_bounded(resp, MAX_ARTWORK_BYTES);
    }
    None
}

fn read_file_artwork(url: &str) -> Option<Vec<u8>> {
    let parsed = reqwest::Url::parse(url).ok()?;
    if parsed.scheme() != "file" {
        return None;
    }
    if let Some(host) = parsed.host_str() {
        if !host.is_empty() && !host.eq_ignore_ascii_case("localhost") {
            return None;
        }
    }
    let decoded = percent_decode(parsed.path());
    if decoded.is_empty() || decoded.contains('\0') {
        return None;
    }
    let meta = std::fs::metadata(&decoded).ok()?;
    if !meta.is_file() || meta.len() > MAX_ARTWORK_BYTES as u64 {
        return None;
    }
    let file = std::fs::File::open(&decoded).ok()?;
    if !file.metadata().ok()?.is_file() {
        return None;
    }
    read_bounded(file, MAX_ARTWORK_BYTES)
}

fn read_data_artwork(url: &str) -> Option<Vec<u8>> {
    if url.len() > MAX_DATA_URL_LEN {
        return None;
    }
    let payload = ALLOWED_DATA_PREFIXES
        .iter()
        .find_map(|prefix| url.strip_prefix(prefix))?;
    let bytes = base64::engine::general_purpose::STANDARD.decode(payload).ok()?;
    if bytes.len() > MAX_ARTWORK_BYTES {
        return None;
    }
    Some(bytes)
}

fn decode_artwork_image(bytes: &[u8]) -> Option<image::DynamicImage> {
    let mut reader = image::ImageReader::new(Cursor::new(bytes))
        .with_guessed_format()
        .ok()?;
    let mut limits = image::Limits::default();
    limits.max_image_width = Some(MAX_IMAGE_DIMENSION);
    limits.max_image_height = Some(MAX_IMAGE_DIMENSION);
    limits.max_alloc = Some(MAX_IMAGE_ALLOC_BYTES);
    reader.limits(limits);
    reader.decode().ok()
}

fn load_artwork(url: &str) -> Option<String> {
    let bytes = if url.starts_with("file://") {
        read_file_artwork(url)?
    } else if url.starts_with("https://") || url.starts_with("http://") {
        fetch_remote_artwork(url)?
    } else if url.starts_with("data:") {
        read_data_artwork(url)?
    } else {
        return None;
    };
    let img = decode_artwork_image(&bytes)?;
    let img = if img.width() > 512 || img.height() > 512 {
        img.thumbnail(512, 512)
    } else {
        img
    };
    crate::utils::rgba_to_png_data_url(img.to_rgba8())
}

fn artwork(url: &str) -> Option<String> {
    if url.is_empty() {
        return None;
    }
    if let Ok(guard) = ART_CACHE.lock() {
        if let Some((u, cached)) = guard.as_ref() {
            if u == url {
                return cached.clone();
            }
        }
    }
    let result = load_artwork(url);
    if let Ok(mut guard) = ART_CACHE.lock() {
        *guard = Some((url.to_string(), result.clone()));
    }
    result
}

fn percent_decode(s: &str) -> String {
    let bytes = s.as_bytes();
    let mut out = Vec::with_capacity(bytes.len());
    let mut i = 0;
    while i < bytes.len() {
        if bytes[i] == b'%' && i + 2 < bytes.len() {
            if let Ok(v) = u8::from_str_radix(&s[i + 1..i + 3], 16) {
                out.push(v);
                i += 3;
                continue;
            }
        }
        out.push(bytes[i]);
        i += 1;
    }
    String::from_utf8_lossy(&out).to_string()
}

fn chosen(players: &[Player]) -> Option<Player> {
    let selected = SELECTED.lock().ok().and_then(|g| g.clone());
    selected
        .and_then(|id| players.iter().find(|p| p.id == id).cloned())
        .or_else(|| players.iter().find(|p| p.status == "Playing").cloned())
        .or_else(|| players.first().cloned())
}

fn target_args(cmd: &str) -> Vec<String> {
    let active = ACTIVE.lock().map(|g| g.clone()).unwrap_or_default();
    let mut args = Vec::new();
    if !active.is_empty() {
        args.push("-p".to_string());
        args.push(active);
    }
    args.push(cmd.to_string());
    args
}

pub fn control(cmd: &str) {
    let args = target_args(cmd);
    let refs: Vec<&str> = args.iter().map(String::as_str).collect();
    run_ok("playerctl", &refs);
}

pub fn seek(position_ms: i64) {
    let mut args = target_args("position");
    args.push(format!("{:.3}", position_ms.max(0) as f64 / 1000.0));
    let refs: Vec<&str> = args.iter().map(String::as_str).collect();
    run_ok("playerctl", &refs);
}

pub fn control_player(id: &str, action: &str) -> Result<(), String> {
    let cmd = match action {
        "play_pause" => "play-pause",
        "next" => "next",
        "previous" => "previous",
        _ => return Err("Unknown media action".into()),
    };
    if run_ok("playerctl", &["-p", id, cmd]) { Ok(()) } else { Err("No media session for that app".into()) }
}

pub fn start_watcher(app: AppHandle) {
    if !crate::utils::which("playerctl") {
        crate::diagnostics::log("media: playerctl not found, media controls are off");
        return;
    }
    std::thread::spawn(move || {
        let mut last_sessions = String::new();
        let mut last_key: Option<(String, String, bool, bool, String, i64)> = None;
        loop {
            if crate::state::SHUTTING_DOWN.load(std::sync::atomic::Ordering::Relaxed) {
                return;
            }
            let list = players();
            let current = chosen(&list);
            let active_id = current.as_ref().map(|p| p.id.clone()).unwrap_or_default();
            if let Ok(mut g) = ACTIVE.lock() {
                *g = active_id.clone();
            }
            let sessions: Vec<serde_json::Value> = list
                .iter()
                .map(|p| serde_json::json!({ "id": p.id, "name": app_name(&p.id), "title": p.title, "is_playing": p.status == "Playing", "active": p.id == active_id }))
                .collect();
            let sessions_json = serde_json::to_string(&sessions).unwrap_or_default();
            if sessions_json != last_sessions {
                let _ = app.emit("media-sessions", sessions);
                last_sessions = sessions_json;
            }

            let info = match &current {
                Some(p) => MediaInfo {
                    title: p.title.clone(),
                    artist: p.artist.clone(),
                    is_playing: p.status == "Playing",
                    has_media: true,
                    artwork: artwork(&p.art_url).map(|a| vec![a]),
                    position_ms: p.position_us / 1000,
                    duration_ms: p.length_us / 1000,
                    seek_enabled: p.length_us > 0,
                    position_updated_at: crate::utils::get_now_ms() as u64,
                    source_id: p.id.clone(),
                },
                None => MediaInfo {
                    title: String::new(), artist: String::new(), is_playing: false, has_media: false, artwork: None,
                    position_ms: 0, duration_ms: 0, seek_enabled: false, position_updated_at: 0, source_id: String::new(),
                },
            };
            let art = info.artwork.as_ref().and_then(|a| a.first()).cloned().unwrap_or_default();
            let changed = last_key.as_ref().is_none_or(|(t, a, p, h, art_prev, pos)| {
                t != &info.title || a != &info.artist || *p != info.is_playing || *h != info.has_media || art_prev != &art
                    || (pos - info.position_ms).abs() > 1500
            });
            if changed {
                let art_is_new = last_key.as_ref().is_none_or(|k| k.4 != art);
                let mut payload = info.clone();
                if !art_is_new {
                    payload.artwork = None;
                }
                if let Ok(mut g) = LAST.lock() {
                    *g = Some(info.clone());
                }
                let _ = app.emit("media-update", payload);
                last_key = Some((info.title, info.artist, info.is_playing, info.has_media, art, info.position_ms));
            } else if let Some(k) = last_key.as_mut() {
                // Track position so a steady playback doesn't look like a seek.
                k.5 = info.position_ms;
            }
            std::thread::sleep(std::time::Duration::from_millis(1000));
        }
    });
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::net::TcpListener;
    use std::sync::atomic::{AtomicBool, AtomicUsize, Ordering};
    use std::sync::Arc;

    static CACHE_TEST_LOCK: Mutex<()> = Mutex::new(());

    fn clear_art_cache() {
        if let Ok(mut g) = ART_CACHE.lock() {
            *g = None;
        }
    }

    fn tiny_png_bytes() -> Vec<u8> {
        let img = image::RgbaImage::from_pixel(2, 2, image::Rgba([255, 0, 0, 255]));
        let mut out = Vec::new();
        image::DynamicImage::ImageRgba8(img)
            .write_to(&mut Cursor::new(&mut out), image::ImageFormat::Png)
            .unwrap();
        out
    }

    #[test]
    fn is_public_ip_rejects_non_public_addresses() {
        let blocked = [
            "127.0.0.1",
            "127.255.255.254",
            "10.0.0.1",
            "172.16.0.1",
            "172.31.255.255",
            "192.168.1.1",
            "169.254.169.254",
            "0.0.0.0",
            "224.0.0.1",
            "255.255.255.255",
            "100.64.0.1",
            "192.0.2.1",
            "240.0.0.1",
            "::1",
            "::",
            "fe80::1",
            "fc00::1",
            "fd12:3456:789a::1",
            "ff02::1",
            "2001:db8::1",
            "::ffff:127.0.0.1",
            "::ffff:10.0.0.1",
            "::ffff:169.254.169.254",
        ];
        for raw in blocked {
            let ip: IpAddr = raw.parse().unwrap();
            assert!(!is_public_ip(ip), "expected {raw} to be rejected");
        }

        let allowed = [
            "1.1.1.1",
            "8.8.8.8",
            "93.184.216.34",
            "2606:2800:220:1:248:1893:25c8:1946",
            "::ffff:1.1.1.1",
        ];
        for raw in allowed {
            let ip: IpAddr = raw.parse().unwrap();
            assert!(is_public_ip(ip), "expected {raw} to be allowed");
        }
    }

    #[test]
    fn validate_url_blocks_loopback_private_link_local_http_and_credentials() {
        let rejected = [
            "http://1.1.1.1/art.png",
            "http://127.0.0.1:8080/canary-art",
            "https://127.0.0.1/art.png",
            "https://localhost/art.png",
            "https://[::1]/art.png",
            "https://10.0.0.1/art.png",
            "https://172.16.0.1/art.png",
            "https://192.168.1.1/art.png",
            "https://169.254.169.254/latest/meta-data/",
            "https://user:pass@1.1.1.1/art.png",
            "https://user@1.1.1.1/art.png",
            "ftp://1.1.1.1/art.png",
        ];
        for url in rejected {
            assert!(
                validate_and_resolve_url(url).is_none(),
                "expected {url} to be rejected"
            );
        }

        assert!(validate_and_resolve_url("https://1.1.1.1/art.png").is_some());
    }

    #[test]
    fn loopback_artwork_url_makes_zero_network_requests() {
        let _guard = CACHE_TEST_LOCK.lock().unwrap();
        clear_art_cache();

        let listener = TcpListener::bind("127.0.0.1:0").unwrap();
        listener.set_nonblocking(true).unwrap();
        let port = listener.local_addr().unwrap().port();
        let hits = Arc::new(AtomicUsize::new(0));
        let stop = Arc::new(AtomicBool::new(false));
        let hits_bg = Arc::clone(&hits);
        let stop_bg = Arc::clone(&stop);

        let handle = std::thread::spawn(move || {
            while !stop_bg.load(Ordering::Relaxed) {
                match listener.accept() {
                    Ok(_) => {
                        hits_bg.fetch_add(1, Ordering::SeqCst);
                    }
                    Err(e) if e.kind() == std::io::ErrorKind::WouldBlock => {
                        std::thread::sleep(Duration::from_millis(10));
                    }
                    Err(_) => break,
                }
            }
        });

        let http_url = format!("http://127.0.0.1:{port}/canary-art");
        let https_url = format!("https://127.0.0.1:{port}/canary-art");
        assert!(artwork(&http_url).is_none());
        assert!(artwork(&https_url).is_none());

        std::thread::sleep(Duration::from_millis(50));
        stop.store(true, Ordering::Relaxed);
        let _ = handle.join();

        assert_eq!(hits.load(Ordering::SeqCst), 0, "loopback server should receive 0 requests");
    }

    #[test]
    fn read_bounded_rejects_oversized_payload() {
        let exact = vec![0x42u8; MAX_ARTWORK_BYTES];
        assert_eq!(read_bounded(Cursor::new(&exact), MAX_ARTWORK_BYTES).map(|v| v.len()), Some(MAX_ARTWORK_BYTES));

        let oversized = vec![0x42u8; MAX_ARTWORK_BYTES + 1];
        assert!(read_bounded(Cursor::new(&oversized), MAX_ARTWORK_BYTES).is_none());
    }

    #[test]
    fn file_artwork_accepts_regular_png_and_rejects_non_regular_and_oversized() {
        let _guard = CACHE_TEST_LOCK.lock().unwrap();
        clear_art_cache();

        let dir = std::env::temp_dir().join(format!("nectar_media_test_{}", std::process::id()));
        std::fs::create_dir_all(&dir).unwrap();

        // Valid regular PNG file (including percent-encoded space)
        let png_path = dir.join("cover art.png");
        std::fs::write(&png_path, tiny_png_bytes()).unwrap();
        let valid_url = format!("file://{}/cover%20art.png", dir.display());
        let res = artwork(&valid_url);
        assert!(
            res.as_deref().is_some_and(|s| s.starts_with("data:image/png;base64,")),
            "expected valid regular PNG file to load"
        );

        // Remote host in file:// URL rejected
        assert!(artwork("file://evil.example/etc/passwd").is_none());

        // Directory (non-regular)
        let dir_url = format!("file://{}", dir.display());
        assert!(artwork(&dir_url).is_none());

        // Character device (non-regular)
        assert!(artwork("file:///dev/null").is_none());

        // Oversized regular file
        let big_path = dir.join("oversized.png");
        std::fs::write(&big_path, vec![0u8; MAX_ARTWORK_BYTES + 1]).unwrap();
        let big_url = format!("file://{}", big_path.display());
        assert!(artwork(&big_url).is_none());

        let _ = std::fs::remove_dir_all(&dir);
    }

    #[test]
    fn data_url_enforces_allowed_prefixes_and_size_cap() {
        let _guard = CACHE_TEST_LOCK.lock().unwrap();
        clear_art_cache();

        let b64 = base64::engine::general_purpose::STANDARD.encode(tiny_png_bytes());
        let valid = format!("data:image/png;base64,{b64}");
        assert!(artwork(&valid).is_some());

        // Non-raster / active content prefixes rejected
        assert!(artwork("data:image/svg+xml;base64,PHN2Zz48L3N2Zz4=").is_none());
        assert!(artwork("data:text/html;base64,PHNjcmlwdD48L3NjcmlwdD4=").is_none());

        // Oversized data URL rejected
        let huge = format!("data:image/png;base64,{}", "A".repeat(MAX_DATA_URL_LEN + 1));
        assert!(artwork(&huge).is_none());
    }

    #[test]
    fn decode_artwork_image_enforces_dimension_limits() {
        // Construct a minimal PNG header with width = 5000, height = 5000 (> MAX_IMAGE_DIMENSION)
        let mut png = Vec::new();
        png.extend_from_slice(b"\x89PNG\r\n\x1a\n");
        let mut ihdr = Vec::new();
        ihdr.extend_from_slice(b"IHDR");
        ihdr.extend_from_slice(&5000u32.to_be_bytes());
        ihdr.extend_from_slice(&5000u32.to_be_bytes());
        ihdr.extend_from_slice(&[8, 6, 0, 0, 0]); // 8-bit RGBA
        png.extend_from_slice(&13u32.to_be_bytes());
        png.extend_from_slice(&ihdr);
        // CRC doesn't even need to pass decompression; limits check triggers on header
        png.extend_from_slice(&0u32.to_be_bytes());

        assert!(decode_artwork_image(&png).is_none());
        assert!(decode_artwork_image(&tiny_png_bytes()).is_some());
    }

    #[test]
    fn failed_urls_are_negatively_cached() {
        let _guard = CACHE_TEST_LOCK.lock().unwrap();
        clear_art_cache();

        let blocked = "https://169.254.169.254/latest/meta-data/";
        assert!(artwork(blocked).is_none());
        let cached = ART_CACHE.lock().unwrap().clone();
        assert_eq!(cached, Some((blocked.to_string(), None)));
        // Second call returns cached None
        assert!(artwork(blocked).is_none());
    }
}
