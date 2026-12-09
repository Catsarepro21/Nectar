//! On-demand LocalSend v2.2 peer discovery (Multicast UDP + HTTPS/HTTP `/register`).
//!
//! Reliability & resource guarantees:
//! - Zero sockets bound until discovery is explicitly started.
//! - Tracks live `running` state via RAII guard so idle-timeout exit automatically
//!   clears `discovering` and allows clean restart via `start_discovery()`.
//! - Deterministic `stop()` joins the worker thread cleanly within <= 250ms.
//! - Bounded peer table (`MAX_PEERS = 64`) with TTL eviction and LAN-only origin validation.

use crate::nectar_drop::client::send_register_request;
use crate::nectar_drop::protocol::{
    DeviceType, DiscoveredPeer, DropProviderKind, MulticastAnnouncement, RegisterRequest,
    ShareProtocol, DEFAULT_MULTICAST_ADDR, DEFAULT_PORT, PROTOCOL_VERSION,
};
use crate::nectar_drop::security::{validate_peer_destination, TrustedDeviceStore};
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

/// Active on-demand multicast discovery worker with live `is_running()` tracking.
pub struct DiscoveryWorker {
    stop_flag: Arc<AtomicBool>,
    running: Arc<AtomicBool>,
    handle: Option<JoinHandle<()>>,
}

impl DiscoveryWorker {
    #[allow(clippy::too_many_arguments)]
    pub fn start<F, S>(
        self_info: RegisterRequest,
        multicast_addr: String,
        multicast_port: u16,
        max_duration: Duration,
        allow_loopback: bool,
        peers: Arc<Mutex<PeerRegistry>>,
        trusted: Arc<Mutex<TrustedDeviceStore>>,
        on_peers_changed: F,
        on_stopped: S,
    ) -> Result<Self, String>
    where
        F: Fn(Vec<DiscoveredPeer>) + Send + Sync + 'static,
        S: Fn() + Send + Sync + 'static,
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
        let _ = socket.set_read_timeout(Some(Duration::from_millis(200)));

        let stop_flag = Arc::new(AtomicBool::new(false));
        let running = Arc::new(AtomicBool::new(true));
        let stop_clone = Arc::clone(&stop_flag);
        let running_clone = Arc::clone(&running);
        let target = SocketAddrV4::new(group, multicast_port);

        let handle = thread::Builder::new()
            .name("nectar-drop-discovery".to_string())
            .spawn(move || {
                struct RunningGuard<Cb: Fn()> {
                    flag: Arc<AtomicBool>,
                    on_stopped: Cb,
                }
                impl<Cb: Fn()> Drop for RunningGuard<Cb> {
                    fn drop(&mut self) {
                        self.flag.store(false, Ordering::SeqCst);
                        (self.on_stopped)();
                    }
                }
                let _guard = RunningGuard {
                    flag: running_clone,
                    on_stopped,
                };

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
                            if let Ok(packet) =
                                serde_json::from_slice::<MulticastAnnouncement>(&buf[..len])
                            {
                                if packet.fingerprint == self_info.fingerprint {
                                    continue;
                                }
                                let peer_port = if packet.port == 0 {
                                    DEFAULT_PORT
                                } else {
                                    packet.port
                                };
                                let src_ip = src.ip().to_string();
                                // Ignore announcements claiming non-LAN origins or privileged ports
                                if validate_peer_destination(&src_ip, peer_port, allow_loopback)
                                    .is_err()
                                {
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
                                    ip: src_ip,
                                    port: peer_port,
                                    protocol: packet.protocol,
                                    download: packet.download,
                                    trusted: false,
                                    last_seen_ms: now_ms(),
                                    provider: DropProviderKind::LocalSend,
                                    share_protocol: ShareProtocol::LocalSend,
                                };

                                let updated_list = {
                                    let t_guard = trusted.lock().unwrap();
                                    let mut p_guard = peers.lock().unwrap();
                                    if p_guard.upsert(
                                        peer.clone(),
                                        &self_info.fingerprint,
                                        &t_guard,
                                    ) {
                                        Some(p_guard.list(&t_guard))
                                    } else {
                                        None
                                    }
                                };

                                if let Some(list) = updated_list {
                                    on_peers_changed(list);
                                }

                                // Spec Section 3.1: respond only when `announce` is true
                                if packet.announce {
                                    reply_to_announcement(
                                        &socket,
                                        target,
                                        src,
                                        &peer,
                                        &self_info,
                                        allow_loopback,
                                    );
                                }
                            }
                        }
                        Ok(_) => {}
                        Err(e)
                            if e.kind() == std::io::ErrorKind::WouldBlock
                                || e.kind() == std::io::ErrorKind::TimedOut => {}
                        Err(_) => {
                            thread::sleep(Duration::from_millis(50));
                        }
                    }
                }

                let _ = socket.leave_multicast_v4(&group, &Ipv4Addr::UNSPECIFIED);
            })
            .map_err(|e| format!("failed to spawn discovery thread: {}", e))?;

        Ok(Self {
            stop_flag,
            running,
            handle: Some(handle),
        })
    }

    /// Returns `true` while the discovery loop is actively running (becomes `false` on idle timeout).
    pub fn is_running(&self) -> bool {
        self.running.load(Ordering::SeqCst)
    }

    /// Stops discovery and deterministically joins the worker thread.
    pub fn stop(&mut self) {
        self.stop_flag.store(true, Ordering::SeqCst);
        if let Some(h) = self.handle.take() {
            let _ = h.join();
        }
        self.running.store(false, Ordering::SeqCst);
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
    _origin: SocketAddr,
    peer: &DiscoveredPeer,
    self_info: &RegisterRequest,
    allow_loopback: bool,
) {
    // Prefer pinned HTTPS/HTTP POST /api/localsend/v2/register; fallback to UDP `announce: false`
    if send_register_request(peer, self_info, allow_loopback).is_err() {
        send_multicast_packet(socket, multicast_target, self_info, false);
    }
}

pub fn sanitize_alias(raw: &str) -> String {
    let cleaned: String = raw.chars().filter(|c| !c.is_control()).take(64).collect();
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
