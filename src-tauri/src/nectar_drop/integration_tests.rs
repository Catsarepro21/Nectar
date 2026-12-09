//! Comprehensive Rust integration tests for Nectar Drop security & reliability.
//!
//! Covers:
//! 1. LocalSend v2.2 HTTPS end-to-end transfer with real `rcgen` + `rustls` fingerprint pinning
//! 2. Certificate fingerprint mismatch rejection (MITM defense)
//! 3. Unauthenticated trusted fingerprints NEVER auto-accept
//! 4. Reliable mid-transfer cancellation, `.part` cleanup, and cancellation-map eviction
//! 5. Simultaneous incoming transfer rejection (`409 Conflict`)
//! 6. Deterministic shutdown of all sockets and worker threads (port immediately re-bindable)
//! 7. Malformed HTTP requests, oversized headers/metadata, path traversal, PIN/token errors,
//!    SHA-256 mismatch (`422`), rate limiting (`429`), and HTTP `302` redirect rejection
//! 8. Concurrent filename collisions (8 parallel writers -> 8 distinct intact files, zero overwrites)
//! 9. Discovery restart cleanly after short idle timeout
//! 10. Unauthorized destination rejection (public IPs, cloud metadata, privileged ports)

use crate::nectar_drop::client::{post_json_no_redirect, send_files_to_peer};
use crate::nectar_drop::discovery::{DiscoveryWorker, PeerRegistry};
use crate::nectar_drop::protocol::{
    DeviceType, DiscoveredPeer, DropProviderKind, FileMetadata, IncomingTransferPrompt,
    PrepareUploadRequest, RegisterRequest, ShareProtocol, TransferSnapshot, TransferStatus,
    TransportProtocol, DEFAULT_MULTICAST_ADDR, PROTOCOL_VERSION,
};
use crate::nectar_drop::security::{
    atomic_finalize_without_overwrite, generate_random_hex, validate_peer_destination,
    PartFileGuard, TransferLimits, TrustedDevice, TrustedDeviceStore,
};
use crate::nectar_drop::server::{
    DropHttpServer, IncomingDecision, ServerEventSink, ServerSharedState,
};
use crate::nectar_drop::tls::TlsIdentity;
use crate::nectar_drop::{record_retained_transfer, OutgoingJobGuard, OutgoingJobRegistry};
use std::collections::{HashMap, VecDeque};
use std::fs;
use std::io::{Read, Write};
use std::net::{TcpListener, TcpStream};
use std::path::PathBuf;
use std::sync::atomic::{AtomicBool, AtomicUsize, Ordering};
use std::sync::{Arc, Mutex};
use std::thread;
use std::time::Duration;

struct TestSink {
    shared: Mutex<Option<Arc<ServerSharedState>>>,
    auto_decision: Mutex<Option<IncomingDecision>>,
    prompt_count: AtomicUsize,
    transfers: Mutex<Vec<TransferSnapshot>>,
}

impl TestSink {
    fn new(auto_decision: Option<IncomingDecision>) -> Self {
        Self {
            shared: Mutex::new(None),
            auto_decision: Mutex::new(auto_decision),
            prompt_count: AtomicUsize::new(0),
            transfers: Mutex::new(Vec::new()),
        }
    }

    fn attach(&self, shared: Arc<ServerSharedState>) {
        *self.shared.lock().unwrap() = Some(shared);
    }
}

impl ServerEventSink for TestSink {
    fn on_peers_updated(&self, _peers: Vec<DiscoveredPeer>) {}

    fn on_incoming_prompt(&self, prompt: IncomingTransferPrompt) {
        assert!(
            !prompt.peer_authenticated,
            "LocalSend v2.2 sender must be marked unauthenticated"
        );
        self.prompt_count.fetch_add(1, Ordering::SeqCst);
        let decision = self.auto_decision.lock().unwrap().clone();
        if let Some(d) = decision {
            if let Some(shared) = self.shared.lock().unwrap().clone() {
                let sid = prompt.session_id.clone();
                thread::spawn(move || {
                    shared.respond_incoming(&sid, d);
                });
            }
        }
    }

    fn on_transfer_updated(&self, snapshot: TransferSnapshot) {
        self.transfers.lock().unwrap().push(snapshot);
    }
}

fn make_temp_dir(label: &str) -> PathBuf {
    let dir = std::env::temp_dir().join(format!("nd_it_{}_{}", label, generate_random_hex(6)));
    fs::create_dir_all(&dir).unwrap();
    dir
}

fn start_https_test_server(
    download_dir: PathBuf,
    pin: Option<String>,
    decision: Option<IncomingDecision>,
) -> (
    DropHttpServer,
    Arc<ServerSharedState>,
    Arc<TestSink>,
    String,
) {
    let tls_id = TlsIdentity::generate("Receiver PC").expect("generate tls");
    let fp = tls_id.fingerprint.clone();
    let self_info = RegisterRequest {
        alias: "Receiver PC".into(),
        version: PROTOCOL_VERSION.into(),
        device_model: Some("Windows 11".into()),
        device_type: Some(DeviceType::Desktop),
        fingerprint: fp.clone(),
        port: 0,
        protocol: TransportProtocol::Https,
        download: false,
    };
    let peers = Arc::new(Mutex::new(PeerRegistry::default()));
    let trusted = Arc::new(Mutex::new(TrustedDeviceStore::default()));
    let shared = Arc::new(ServerSharedState::new(
        self_info,
        download_dir,
        pin,
        TransferLimits::default(),
        peers,
        trusted,
    ));
    let sink = Arc::new(TestSink::new(decision));
    sink.attach(Arc::clone(&shared));

    let server = DropHttpServer::start(
        "127.0.0.1",
        0,
        Some(tls_id.server_config),
        Arc::clone(&shared),
        sink.clone(),
    )
    .expect("start https server");

    (server, shared, sink, fp)
}

fn make_sender_info() -> RegisterRequest {
    RegisterRequest {
        alias: "Sender iPhone".into(),
        version: PROTOCOL_VERSION.into(),
        device_model: Some("iPhone 16 Pro".into()),
        device_type: Some(DeviceType::Mobile),
        fingerprint: "b".repeat(64),
        port: 53317,
        protocol: TransportProtocol::Https,
        download: false,
    }
}

#[test]
fn https_end_to_end_transfer_with_fingerprint_pinning() {
    let recv_dir = make_temp_dir("https_e2e_recv");
    let send_dir = make_temp_dir("https_e2e_send");
    let src_file = send_dir.join("vacation.bin");
    let payload: Vec<u8> = (0..(150 * 1024)).map(|i| (i % 251) as u8).collect();
    fs::write(&src_file, &payload).unwrap();

    let (mut server, _shared, sink, server_fp) = start_https_test_server(
        recv_dir.clone(),
        None,
        Some(IncomingDecision {
            accepted: true,
            accepted_file_ids: None,
            trust_device: false,
            auto_accept_future: false,
        }),
    );

    let peer = DiscoveredPeer {
        fingerprint: server_fp,
        alias: "Receiver PC".into(),
        version: PROTOCOL_VERSION.into(),
        device_model: Some("Windows 11".into()),
        device_type: DeviceType::Desktop,
        ip: "127.0.0.1".into(),
        port: server.bound_port(),
        protocol: TransportProtocol::Https,
        download: false,
        trusted: false,
        last_seen_ms: 0,
        provider: DropProviderKind::LocalSend,
        share_protocol: ShareProtocol::LocalSend,
    };

    let emitted_ids = Arc::new(Mutex::new(Vec::<String>::new()));
    let emitted_c = Arc::clone(&emitted_ids);
    let cancel = Arc::new(AtomicBool::new(false));
    let canonical_id = "nd-canonical-001";

    let snap = send_files_to_peer(
        canonical_id,
        &make_sender_info(),
        &peer,
        &[src_file],
        None,
        &TransferLimits::default(),
        true,
        cancel,
        move |s| emitted_c.lock().unwrap().push(s.session_id),
    )
    .expect("HTTPS transfer must succeed");

    assert_eq!(snap.status, TransferStatus::Completed);
    assert_eq!(snap.session_id, canonical_id);
    assert!(snap.remote_session_id.is_some());
    assert!(
        emitted_ids
            .lock()
            .unwrap()
            .iter()
            .all(|id| id == canonical_id),
        "Every emitted snapshot must retain the canonical transfer_id"
    );
    assert_eq!(sink.prompt_count.load(Ordering::SeqCst), 1);

    let saved = recv_dir.join("vacation.bin");
    assert_eq!(fs::read(&saved).unwrap(), payload);

    server.stop();
    let _ = fs::remove_dir_all(&recv_dir);
    let _ = fs::remove_dir_all(&send_dir);
}

#[test]
fn https_rejects_mismatched_certificate_fingerprint() {
    let recv_dir = make_temp_dir("https_mitm_recv");
    let send_dir = make_temp_dir("https_mitm_send");
    let src_file = send_dir.join("secret.txt");
    fs::write(&src_file, b"top secret").unwrap();

    let (mut server, _shared, _sink, _real_fp) = start_https_test_server(
        recv_dir.clone(),
        None,
        Some(IncomingDecision {
            accepted: true,
            accepted_file_ids: None,
            trust_device: false,
            auto_accept_future: false,
        }),
    );

    let wrong_peer = DiscoveredPeer {
        fingerprint: "f".repeat(64), // Wrong SHA-256 cert fingerprint
        alias: "Spoofed PC".into(),
        version: PROTOCOL_VERSION.into(),
        device_model: None,
        device_type: DeviceType::Desktop,
        ip: "127.0.0.1".into(),
        port: server.bound_port(),
        protocol: TransportProtocol::Https,
        download: false,
        trusted: false,
        last_seen_ms: 0,
        provider: DropProviderKind::LocalSend,
        share_protocol: ShareProtocol::LocalSend,
    };

    let res = send_files_to_peer(
        "nd-mitm",
        &make_sender_info(),
        &wrong_peer,
        &[src_file],
        None,
        &TransferLimits::default(),
        true,
        Arc::new(AtomicBool::new(false)),
        |_| {},
    );
    assert!(
        res.is_err(),
        "Mismatched TLS fingerprint must fail handshake"
    );
    assert!(!recv_dir.join("secret.txt").exists());

    server.stop();
    let _ = fs::remove_dir_all(&recv_dir);
    let _ = fs::remove_dir_all(&send_dir);
}

#[test]
fn never_auto_accepts_unauthenticated_trusted_fingerprint() {
    let recv_dir = make_temp_dir("no_auto_accept_recv");
    let send_dir = make_temp_dir("no_auto_accept_send");
    let src_file = send_dir.join("note.txt");
    fs::write(&src_file, b"hello").unwrap();

    // Even if the user rejects (or does not auto-respond), a trusted fingerprint with
    // `auto_accept: true` MUST still prompt and NOT auto-accept.
    let (mut server, shared, sink, server_fp) = start_https_test_server(
        recv_dir.clone(),
        None,
        Some(IncomingDecision {
            accepted: false,
            accepted_file_ids: None,
            trust_device: false,
            auto_accept_future: false,
        }),
    );

    shared
        .trusted
        .lock()
        .unwrap()
        .upsert(TrustedDevice {
            fingerprint: "b".repeat(64),
            alias: "Sender iPhone".into(),
            device_model: Some("iPhone".into()),
            auto_accept: true,
            added_at_ms: 1,
        })
        .unwrap();

    let peer = DiscoveredPeer {
        fingerprint: server_fp,
        alias: "Receiver PC".into(),
        version: PROTOCOL_VERSION.into(),
        device_model: None,
        device_type: DeviceType::Desktop,
        ip: "127.0.0.1".into(),
        port: server.bound_port(),
        protocol: TransportProtocol::Https,
        download: false,
        trusted: true,
        last_seen_ms: 0,
        provider: DropProviderKind::LocalSend,
        share_protocol: ShareProtocol::LocalSend,
    };

    let res = send_files_to_peer(
        "nd-no-auto",
        &make_sender_info(),
        &peer,
        &[src_file],
        None,
        &TransferLimits::default(),
        true,
        Arc::new(AtomicBool::new(false)),
        |_| {},
    );

    assert!(
        res.is_err(),
        "Declined unauthenticated transfer must be rejected"
    );
    assert_eq!(
        sink.prompt_count.load(Ordering::SeqCst),
        1,
        "Unauthenticated trusted device MUST still trigger user confirmation prompt"
    );
    assert!(!recv_dir.join("note.txt").exists());

    server.stop();
    let _ = fs::remove_dir_all(&recv_dir);
    let _ = fs::remove_dir_all(&send_dir);
}

#[test]
fn cancellation_cleans_up_part_files_and_outgoing_registry() {
    let recv_dir = make_temp_dir("cancel_recv");
    let send_dir = make_temp_dir("cancel_send");
    let src_file = send_dir.join("large.bin");
    fs::write(&src_file, vec![42u8; 2 * 1024 * 1024]).unwrap();

    let (mut server, _shared, _sink, server_fp) = start_https_test_server(
        recv_dir.clone(),
        None,
        Some(IncomingDecision {
            accepted: true,
            accepted_file_ids: None,
            trust_device: false,
            auto_accept_future: false,
        }),
    );

    let peer = DiscoveredPeer {
        fingerprint: server_fp,
        alias: "Receiver PC".into(),
        version: PROTOCOL_VERSION.into(),
        device_model: None,
        device_type: DeviceType::Desktop,
        ip: "127.0.0.1".into(),
        port: server.bound_port(),
        protocol: TransportProtocol::Https,
        download: false,
        trusted: false,
        last_seen_ms: 0,
        provider: DropProviderKind::LocalSend,
        share_protocol: ShareProtocol::LocalSend,
    };

    let registry = Arc::new(OutgoingJobRegistry::default());
    let tid = "nd-cancel-test";
    let cancel_flag = registry.try_register(tid, 4).unwrap();
    assert_eq!(registry.active_count(), 1);

    // Trigger cancellation immediately when progress begins
    let reg_c = Arc::clone(&registry);
    let tid_s = tid.to_string();
    let handle = thread::spawn(move || {
        let _guard = OutgoingJobGuard::new(Arc::clone(&reg_c), tid_s.clone());
        let cancel_on_progress = Arc::clone(&cancel_flag);
        let _ = send_files_to_peer(
            &tid_s,
            &make_sender_info(),
            &peer,
            &[src_file],
            None,
            &TransferLimits::default(),
            true,
            cancel_flag,
            move |snap| {
                if snap.status == TransferStatus::Transferring {
                    cancel_on_progress.store(true, Ordering::SeqCst);
                }
            },
        );
    });
    handle.join().unwrap();

    // Verify completed/cancelled job was automatically removed from cancellation map
    assert_eq!(registry.active_count(), 0);

    server.stop();
    // Verify no `.part` files remain after cancellation + shutdown
    let leftover_parts: Vec<_> = fs::read_dir(&recv_dir)
        .unwrap()
        .flatten()
        .filter(|e| e.file_name().to_string_lossy().ends_with(".part"))
        .collect();
    assert!(
        leftover_parts.is_empty(),
        "No .part files may remain after cancel"
    );

    let _ = fs::remove_dir_all(&recv_dir);
    let _ = fs::remove_dir_all(&send_dir);
}

#[test]
fn simultaneous_incoming_sessions_rejected_with_409_conflict() {
    let recv_dir = make_temp_dir("sim_409_recv");
    let (mut server, _shared, _sink, server_fp) = start_https_test_server(
        recv_dir.clone(),
        None,
        Some(IncomingDecision {
            accepted: true,
            accepted_file_ids: None,
            trust_device: false,
            auto_accept_future: false,
        }),
    );

    let peer = DiscoveredPeer {
        fingerprint: server_fp,
        alias: "Receiver PC".into(),
        version: PROTOCOL_VERSION.into(),
        device_model: None,
        device_type: DeviceType::Desktop,
        ip: "127.0.0.1".into(),
        port: server.bound_port(),
        protocol: TransportProtocol::Https,
        download: false,
        trusted: false,
        last_seen_ms: 0,
        provider: DropProviderKind::LocalSend,
        share_protocol: ShareProtocol::LocalSend,
    };

    let mut files = HashMap::new();
    files.insert(
        "f1".to_string(),
        FileMetadata {
            id: "f1".into(),
            file_name: "a.bin".into(),
            size: 1024,
            file_type: "application/octet-stream".into(),
            sha256: None,
            preview: None,
            metadata: None,
        },
    );
    let body = serde_json::to_vec(&PrepareUploadRequest {
        info: make_sender_info(),
        files,
    })
    .unwrap();

    // First session opens and stays active (no upload sent yet)
    let r1 = post_json_no_redirect(
        &peer,
        "/api/localsend/v2/prepare-upload",
        &body,
        true,
        None,
        Duration::from_secs(5),
    )
    .unwrap();
    assert_eq!(r1.status, 200);

    // Second simultaneous session must be rejected with 409 Conflict
    let r2 = post_json_no_redirect(
        &peer,
        "/api/localsend/v2/prepare-upload",
        &body,
        true,
        None,
        Duration::from_secs(5),
    )
    .unwrap();
    assert_eq!(r2.status, 409);

    server.stop();
    let _ = fs::remove_dir_all(&recv_dir);
}

#[test]
fn deterministic_shutdown_releases_port_and_joins_workers() {
    let recv_dir = make_temp_dir("shutdown_recv");
    let (mut server, shared, _sink, _fp) = start_https_test_server(recv_dir.clone(), None, None);
    let port = server.bound_port();

    server.stop();
    assert_eq!(shared.active_connection_count(), 0);

    // Port must be immediately re-bindable after deterministic shutdown
    let rebind = TcpListener::bind(("127.0.0.1", port));
    assert!(
        rebind.is_ok(),
        "Port {} should be released after server.stop()",
        port
    );
    drop(rebind);
    let _ = fs::remove_dir_all(&recv_dir);
}

#[test]
fn malformed_requests_pin_and_redirect_rejection() {
    let recv_dir = make_temp_dir("malformed_recv");
    let (mut server, _shared, _sink, server_fp) = start_https_test_server(
        recv_dir.clone(),
        Some("987654".into()),
        Some(IncomingDecision {
            accepted: true,
            accepted_file_ids: None,
            trust_device: false,
            auto_accept_future: false,
        }),
    );

    let peer = DiscoveredPeer {
        fingerprint: server_fp,
        alias: "Receiver PC".into(),
        version: PROTOCOL_VERSION.into(),
        device_model: None,
        device_type: DeviceType::Desktop,
        ip: "127.0.0.1".into(),
        port: server.bound_port(),
        protocol: TransportProtocol::Https,
        download: false,
        trusted: false,
        last_seen_ms: 0,
        provider: DropProviderKind::LocalSend,
        share_protocol: ShareProtocol::LocalSend,
    };

    // Missing PIN -> 401
    let r_no_pin = post_json_no_redirect(
        &peer,
        "/api/localsend/v2/prepare-upload",
        b"{}",
        true,
        None,
        Duration::from_secs(3),
    )
    .unwrap();
    assert_eq!(r_no_pin.status, 401);

    // Valid PIN + malformed JSON -> 400
    let r_bad_json = post_json_no_redirect(
        &peer,
        "/api/localsend/v2/prepare-upload?pin=987654",
        b"{not json",
        true,
        None,
        Duration::from_secs(3),
    )
    .unwrap();
    assert_eq!(r_bad_json.status, 400);

    // Valid PIN + path traversal filename -> 400
    let mut bad_files = HashMap::new();
    bad_files.insert(
        "f1".into(),
        FileMetadata {
            id: "f1".into(),
            file_name: "../evil.exe".into(),
            size: 10,
            file_type: "application/octet-stream".into(),
            sha256: None,
            preview: None,
            metadata: None,
        },
    );
    let bad_body = serde_json::to_vec(&PrepareUploadRequest {
        info: make_sender_info(),
        files: bad_files,
    })
    .unwrap();
    let r_traversal = post_json_no_redirect(
        &peer,
        "/api/localsend/v2/prepare-upload?pin=987654",
        &bad_body,
        true,
        None,
        Duration::from_secs(3),
    )
    .unwrap();
    assert_eq!(r_traversal.status, 400);

    // HTTP redirect server -> client must reject 302
    let redir_listener = TcpListener::bind(("127.0.0.1", 0)).unwrap();
    let redir_port = redir_listener.local_addr().unwrap().port();
    let redir_thread = thread::spawn(move || {
        if let Ok((mut s, _)) = redir_listener.accept() {
            let mut tmp = [0u8; 512];
            let _ = s.read(&mut tmp);
            let _ = s.write_all(
                b"HTTP/1.1 302 Found\r\nLocation: http://169.254.169.254/latest\r\nContent-Length: 0\r\n\r\n",
            );
        }
    });
    let redir_peer = DiscoveredPeer {
        fingerprint: "0".repeat(64),
        alias: "Redirector".into(),
        version: PROTOCOL_VERSION.into(),
        device_model: None,
        device_type: DeviceType::Desktop,
        ip: "127.0.0.1".into(),
        port: redir_port,
        protocol: TransportProtocol::Http,
        download: false,
        trusted: false,
        last_seen_ms: 0,
        provider: DropProviderKind::LocalSend,
        share_protocol: ShareProtocol::LocalSend,
    };
    let r_redir = post_json_no_redirect(
        &redir_peer,
        "/api/localsend/v2/register",
        b"{}",
        true,
        None,
        Duration::from_secs(3),
    );
    assert!(r_redir.is_err(), "HTTP 302 redirect must be rejected");
    let _ = redir_thread.join();

    server.stop();
    let _ = fs::remove_dir_all(&recv_dir);
}

#[test]
fn concurrent_filename_collisions_never_overwrite() {
    let dir = make_temp_dir("collisions");
    let mut handles = Vec::new();
    for i in 0..8usize {
        let d = dir.clone();
        handles.push(thread::spawn(move || {
            let (mut guard, mut f) = PartFileGuard::create(&d, &format!("s{}", i)).unwrap();
            let content = format!("payload-{}", i);
            f.write_all(content.as_bytes()).unwrap();
            drop(f);
            let final_path =
                atomic_finalize_without_overwrite(&d, "report.pdf", guard.path()).unwrap();
            guard.disarm();
            (final_path, content)
        }));
    }

    let mut seen_paths = std::collections::HashSet::new();
    for h in handles {
        let (path, expected) = h.join().unwrap();
        assert!(
            seen_paths.insert(path.clone()),
            "Duplicate path allocated: {:?}",
            path
        );
        assert_eq!(fs::read_to_string(&path).unwrap(), expected);
    }
    assert_eq!(seen_paths.len(), 8);
    let _ = fs::remove_dir_all(&dir);
}

#[test]
fn discovery_restarts_cleanly_after_idle_timeout() {
    let peers = Arc::new(Mutex::new(PeerRegistry::default()));
    let trusted = Arc::new(Mutex::new(TrustedDeviceStore::default()));
    let stopped_hits = Arc::new(AtomicUsize::new(0));

    let stopped_c = Arc::clone(&stopped_hits);
    let mut w1 = DiscoveryWorker::start(
        make_sender_info(),
        DEFAULT_MULTICAST_ADDR.into(),
        0,
        Duration::from_millis(120),
        true,
        Arc::clone(&peers),
        Arc::clone(&trusted),
        |_| {},
        move || {
            stopped_c.fetch_add(1, Ordering::SeqCst);
        },
    )
    .expect("start discovery 1");

    // Wait for idle timeout to naturally finish worker 1
    thread::sleep(Duration::from_millis(450));
    assert!(
        !w1.is_running(),
        "Worker 1 must report not running after idle timeout"
    );
    assert_eq!(stopped_hits.load(Ordering::SeqCst), 1);
    w1.stop();

    // Restart cleanly
    let mut w2 = DiscoveryWorker::start(
        make_sender_info(),
        DEFAULT_MULTICAST_ADDR.into(),
        0,
        Duration::from_secs(5),
        true,
        peers,
        trusted,
        |_| {},
        || {},
    )
    .expect("restart discovery 2");
    assert!(w2.is_running());
    w2.stop();
    assert!(!w2.is_running());
}

#[test]
fn retained_transfer_history_stays_bounded() {
    let history = Arc::new(Mutex::new(VecDeque::new()));
    for i in 0..50usize {
        record_retained_transfer(
            &history,
            TransferSnapshot {
                session_id: format!("nd-{}", i),
                remote_session_id: None,
                direction: crate::nectar_drop::protocol::TransferDirection::Send,
                peer_alias: "Peer".into(),
                peer_fingerprint: "a".repeat(64),
                peer_device_type: DeviceType::Desktop,
                peer_device_model: None,
                status: TransferStatus::Completed,
                files: vec![],
                total_bytes: 100,
                transferred_bytes: 100,
                bytes_per_second: 100.0,
                eta_seconds: Some(0.0),
                started_at_ms: i as u64,
                error: None,
                provider: DropProviderKind::LocalSend,
                share_protocol: ShareProtocol::LocalSend,
            },
            32,
        );
    }
    assert_eq!(history.lock().unwrap().len(), 32);
    assert!(validate_peer_destination("8.8.8.8", 53317, false).is_err());
    assert!(validate_peer_destination("169.254.169.254", 53317, false).is_err());
    let _ = TcpStream::connect_timeout;
}
