//! On-demand LocalSend v2.2 peer discovery (Multicast UDP + HTTP `/register`).

use crate::nectar_drop::protocol::{
    DeviceType, DiscoveredPeer, MulticastAnnouncement, RegisterRequest, TransportProtocol,
    DEFAULT_MULTICAST_ADDR, DEFAULT_PORT, PROTOCOL_VERSION,
};
use crate::nectar_drop::security::TrustedDeviceStore;
use std::collections::HashMap;
use std::net::{Ipv4Addr, SocketAddr, SocketAddrV4, UdpSocket};
use std::sync::atomic::{AtomicBool, Ordering};
use std::sync::{Arc, Mutex};
use std::thread::{self, JoinHandle};
use std::time::{Duration, Instant, SystemTime, UNIX_EPOCH};

pub const MAX_PEERS: usize = 64;
const PEER_TTL_MS: u64 = 90_000;
const MAX_UDP_PACKET_BYTES: usize = 4096;

#[derive(Debug, Default)]
pub struct PeerRegistry {
    peers: HashMap<String, DiscoveredPeer>,
}

impl PeerRegistry {
    pub fn upsert(
        &mut self,
        mut peer: DiscoveredPeer,
        self_fingerprint: &str,
        trusted_store: &TrustedDeviceStore,
    ) -> bool {
        if peer.fingerprint.is_empty() || peer.fingerprint == self_fingerprint {
            return false;
        }
        peer.device_type = peer.device_type.normalized();
        peer.trusted = trusted_store.is_trusted(&peer.fingerprint);
        peer.last_seen_ms = now_ms();

        self.prune_stale(peer.last_seen_ms);
        if self.peers.len() >= MAX_PEERS && !self.peers.contains_key(&peer.fingerprint) {
            if let Some(oldest_fp) = self
                .peers
                .iter()
                .min_by_key(|(_, p)| p.last_seen_ms)
                .map(|(k, _)| k.clone())
            {
                self.peers.remove(&oldest_fp);
            }
        }
        self.peers.insert(peer.fingerprint.clone(), peer);
        true
    }

    pub fn list(&mut self, trusted_store: &TrustedDeviceStore) -> Vec<DiscoveredPeer> {
        let now = now_ms();
        self.prune_stale(now);
        let mut out: Vec<DiscoveredPeer> = self
            .peers
            .values_mut()
            .map(|p| {
                p.trusted = trusted_store.is_trusted(&p.fingerprint);
                p.clone()
            })
            .collect();
        out.sort_by(|a, b| {
            b.trusted
                .cmp(&a.trusted)
                .then_with(|| a.alias.to_lowercase().cmp(&b.alias.to_lowercase()))
        });
        out
    }

    pub fn get(&self, fingerprint: &str) -> Option<DiscoveredPeer> {
        self.peers.get(fingerprint).cloned()
    }

    pub fn clear(&mut self) {
        self.peers.clear();
    }

    fn prune_stale(&mut self, now: u64) {
        self.peers
            .retain(|_, p| now.saturating_sub(p.last_seen_ms) <= PEER_TTL_MS);
    }
}

pub struct DiscoveryWorker {
    stop_flag: Arc<AtomicBool>,
    handle: Option<JoinHandle<()>>,
}

impl DiscoveryWorker {
    pub fn start<F>(
        self_info: RegisterRequest,
        multicast_addr: String,
        multicast_port: u16,
        max_duration: Duration,
        peers: Arc<Mutex<PeerRegistry>>,
        trusted: Arc<Mutex<TrustedDeviceStore>>,
        on_peers_changed: F,
    ) -> Result<Self, String>
    where
        F: Fn(Vec<DiscoveredPeer>) + Send + Sync + 'static,
    {
        let group: Ipv4Addr = multicast_addr
            .parse()
            .unwrap_or_else(|_| DEFAULT_MULTICAST_ADDR.parse().unwrap());
        let bind_addr = SocketAddrV4::new(Ipv4Addr::UNSPECIFIED, multicast_port);

        let socket = UdpSocket::bind(bind_addr)
            .or_else(|_| UdpSocket::bind(SocketAddrV4::new(Ipv4Addr::UNSPECIFIED, 0)))
            .map_err(|e| format!("failed to bind UDP discovery socket: {}", e))?;

        let _ = socket.join_multicast_v4(&group, &Ipv4Addr::UNSPECIFIED);
        let _ = socket.set_multicast_loop_v4(false);
        let _ = socket.set_read_timeout(Some(Duration::from_millis(350)));

        let stop_flag = Arc::new(AtomicBool::new(false));
        let stop_clone = Arc::clone(&stop_flag);
        let target = SocketAddrV4::new(group, multicast_port);

        let handle = thread::Builder::new()
            .name("nectar-drop-discovery".to_string())
            .spawn(move || {
                let started_at = Instant::now();
                let mut last_announce = Instant::now()
                    .checked_sub(Duration::from_secs(60))
                    .unwrap_or_else(Instant::now);
                let mut buf = [0u8; MAX_UDP_PACKET_BYTES];

                while !stop_clone.load(Ordering::Relaxed) && started_at.elapsed() < max_duration {
                    if last_announce.elapsed() >= Duration::from_secs(8) {
                        send_multicast_packet(&socket, target, &self_info, true);
                        last_announce = Instant::now();
                    }

                    match socket.recv_from(&mut buf) {
                        Ok((len, src)) if len > 0 && len <= MAX_UDP_PACKET_BYTES => {
                            if let Ok(packet) = serde_json::from_slice::<MulticastAnnouncement>(&buf[..len]) {
                                if packet.fingerprint == self_info.fingerprint {
                                    continue;
                                }
                                let peer = DiscoveredPeer {
                                    fingerprint: packet.fingerprint.clone(),
                                    alias: sanitize_alias(&packet.alias),
                                    version: packet.version.clone(),
                                    device_model: packet.device_model.clone(),
                                    device_type: packet
                                        .device_type
                                        .unwrap_or(DeviceType::Desktop)
                                        .normalized(),
                                    ip: src.ip().to_string(),
                                    port: if packet.port == 0 { DEFAULT_PORT } else { packet.port },
                                    protocol: packet.protocol,
                                    download: packet.download,
                                    trusted: false,
                                    last_seen_ms: now_ms(),
                                };

                                let updated_list = {
                                    let t_guard = trusted.lock().unwrap();
                                    let mut p_guard = peers.lock().unwrap();
                                    if p_guard.upsert(peer.clone(), &self_info.fingerprint, &t_guard) {
                                        Some(p_guard.list(&t_guard))
                                    } else {
                                        None
                                    }
                                };

                                if let Some(list) = updated_list {
                                    on_peers_changed(list);
                                }

                                if packet.announce {
                                    reply_to_announcement(&socket, target, src, &peer, &self_info);
                                }
                            }
                        }
                        Ok(_) => {}
                        Err(e)
                            if e.kind() == std::io::ErrorKind::WouldBlock
                                || e.kind() == std::io::ErrorKind::TimedOut => {}
                        Err(_) => {
                            thread::sleep(Duration::from_millis(100));
                        }
                    }
                }

                let _ = socket.leave_multicast_v4(&group, &Ipv4Addr::UNSPECIFIED);
            })
            .map_err(|e| format!("failed to spawn discovery thread: {}", e))?;

        Ok(Self {
            stop_flag,
            handle: Some(handle),
        })
    }

    pub fn stop(&mut self) {
        self.stop_flag.store(true, Ordering::Relaxed);
        if let Some(h) = self.handle.take() {
            let _ = h.join();
        }
    }
}

impl Drop for DiscoveryWorker {
    fn drop(&mut self) {
        self.stop();
    }
}

fn send_multicast_packet(
    socket: &UdpSocket,
    target: SocketAddrV4,
    info: &RegisterRequest,
    announce: bool,
) {
    let packet = MulticastAnnouncement {
        alias: info.alias.clone(),
        version: PROTOCOL_VERSION.to_string(),
        device_model: info.device_model.clone(),
        device_type: info.device_type,
        fingerprint: info.fingerprint.clone(),
        port: info.port,
        protocol: info.protocol,
        download: info.download,
        announce,
    };
    if let Ok(bytes) = serde_json::to_vec(&packet) {
        let _ = socket.send_to(&bytes, target);
    }
}

fn reply_to_announcement(
    socket: &UdpSocket,
    multicast_target: SocketAddrV4,
    origin: SocketAddr,
    peer: &DiscoveredPeer,
    self_info: &RegisterRequest,
) {
    let url = format!(
        "{}://{}:{}/api/localsend/v2/register",
        peer.protocol.as_scheme(),
        origin.ip(),
        peer.port
    );
    let http_ok = if peer.protocol == TransportProtocol::Http {
        serde_json::to_vec(self_info)
            .ok()
            .and_then(|payload| {
                reqwest::blocking::Client::builder()
                    .timeout(Duration::from_millis(1500))
                    .build()
                    .ok()
                    .and_then(|client| {
                        client
                            .post(&url)
                            .header("Content-Type", "application/json")
                            .body(payload)
                            .send()
                            .ok()
                    })
            })
            .map(|resp| resp.status().is_success())
            .unwrap_or(false)
    } else {
        false
    };

    if !http_ok {
        send_multicast_packet(socket, multicast_target, self_info, false);
    }
}

pub fn sanitize_alias(raw: &str) -> String {
    let cleaned: String = raw
        .chars()
        .filter(|c| !c.is_control())
        .take(64)
        .collect();
    let trimmed = cleaned.trim();
    if trimmed.is_empty() {
        "Unknown Device".to_string()
    } else {
        trimmed.to_string()
    }
}

pub fn now_ms() -> u64 {
    SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .map(|d| d.as_millis() as u64)
        .unwrap_or(0)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn peer_registry_ignores_self_and_enforces_bound() {
        let mut reg = PeerRegistry::default();
        let trusted = TrustedDeviceStore::default();

        let self_peer = DiscoveredPeer {
            fingerprint: "self-fp".into(),
            alias: "My PC".into(),
            version: "2.2".into(),
            device_model: Some("Windows".into()),
            device_type: DeviceType::Desktop,
            ip: "127.0.0.1".into(),
            port: DEFAULT_PORT,
            protocol: TransportProtocol::Http,
            download: false,
            trusted: false,
            last_seen_ms: 0,
        };
        assert!(!reg.upsert(self_peer, "self-fp", &trusted));

        for i in 0..(MAX_PEERS + 10) {
            let p = DiscoveredPeer {
                fingerprint: format!("fp-{}", i),
                alias: format!("Device {}", i),
                version: "2.2".into(),
                device_model: None,
                device_type: DeviceType::Mobile,
                ip: format!("192.168.1.{}", (i % 200) + 2),
                port: DEFAULT_PORT,
                protocol: TransportProtocol::Http,
                download: false,
                trusted: false,
                last_seen_ms: 0,
            };
            reg.upsert(p, "self-fp", &trusted);
        }
        assert!(reg.list(&trusted).len() <= MAX_PEERS);
    }
}
