//! Rust integration tests for the external NekoDrop named-pipe integration & provider priority.

use crate::nectar_drop::nekodrop::{
    validate_local_pipe_path, NekoDropBridgeStatus, NekoDropClient, NekoDropEventSink,
    PipeStreamPair, MAX_PIPE_LINE_BYTES, NEKODROP_PIPE_PATH,
};
use crate::nectar_drop::protocol::{
    DiscoveredPeer, DropProviderKind, IncomingTransferPrompt, ShareProtocol, TransferSnapshot,
    TransferStatus,
};
use crate::nectar_drop::NectarDropState;
use std::io::{BufRead, BufReader, Read, Write};
use std::net::{TcpListener, TcpStream};
use std::sync::{Arc, Mutex};
use std::thread;
use std::time::Duration;

struct TcpPipePair(TcpStream);

impl PipeStreamPair for TcpPipePair {
    fn split_io(self: Box<Self>) -> (Box<dyn Read + Send>, Box<dyn Write + Send>) {
        let w = self.0.try_clone().expect("clone loopback stream");
        (Box::new(self.0), Box::new(w))
    }
}

struct MockSink {
    statuses: Mutex<Vec<NekoDropBridgeStatus>>,
    peers: Mutex<Vec<DiscoveredPeer>>,
    prompts: Mutex<Vec<IncomingTransferPrompt>>,
    transfers: Mutex<Vec<TransferSnapshot>>,
}

impl MockSink {
    fn new() -> Self {
        Self {
            statuses: Mutex::new(Vec::new()),
            peers: Mutex::new(Vec::new()),
            prompts: Mutex::new(Vec::new()),
            transfers: Mutex::new(Vec::new()),
        }
    }
}

impl NekoDropEventSink for MockSink {
    fn on_bridge_status(&self, status: NekoDropBridgeStatus) {
        self.statuses.lock().unwrap().push(status);
    }
    fn on_peers(&self, peers: Vec<DiscoveredPeer>) {
        *self.peers.lock().unwrap() = peers;
    }
    fn on_incoming_prompt(&self, prompt: IncomingTransferPrompt) {
        self.prompts.lock().unwrap().push(prompt);
    }
    fn on_transfer(&self, snapshot: TransferSnapshot) {
        self.transfers.lock().unwrap().push(snapshot);
    }
}

fn spawn_mock_pipe_server<F>(handler: F) -> (Box<dyn PipeStreamPair>, thread::JoinHandle<()>)
where
    F: FnOnce(TcpStream) + Send + 'static,
{
    let listener = TcpListener::bind(("127.0.0.1", 0)).unwrap();
    let addr = listener.local_addr().unwrap();
    let server = thread::spawn(move || {
        let (stream, _) = listener.accept().unwrap();
        handler(stream);
    });
    let client_stream = TcpStream::connect(addr).unwrap();
    (Box::new(TcpPipePair(client_stream)), server)
}

#[test]
fn nekodrop_pipe_path_validation_rejects_remote_and_traversal() {
    assert!(validate_local_pipe_path(NEKODROP_PIPE_PATH).is_ok());
    assert!(validate_local_pipe_path(r"\\.\pipe\nekodrop-dev").is_ok());
    // Reject remote UNC pipes, traversal, or arbitrary non-nekodrop system pipes
    assert!(validate_local_pipe_path(r"\\192.168.1.5\pipe\nekodrop").is_err());
    assert!(validate_local_pipe_path(r"\\.\pipe\..\nekodrop").is_err());
    assert!(validate_local_pipe_path(r"\\.\pipe\lsass").is_err());
    assert!(validate_local_pipe_path("/tmp/nekodrop.sock").is_err());
}

#[test]
fn nekodrop_live_supervisor_state_and_ax210_cards_parsing() {
    let (pair, server) = spawn_mock_pipe_server(|mut s| {
        let mut r = BufReader::new(s.try_clone().unwrap());
        let mut line = String::new();
        // Consume handshake lines (`client-open`, `status`, `cards`)
        for _ in 0..3 {
            line.clear();
            let _ = r.read_line(&mut line);
        }
        let _ = s.write_all(
            b"{\"event\":\"state\",\"state\":\"ready\",\"mode\":\"Concurrent\",\"card\":\"Intel Wi-Fi 6E AX210 (8086:2725)\"}\n",
        );
        let _ = s.write_all(
            b"{\"event\":\"cards\",\"candidates\":[{\"hw\":\"PCI\\\\VEN_8086&DEV_2725\",\"model\":\"Intel Wi-Fi 6E AX210\"}]}\n",
        );
        let _ = s.flush();
        thread::sleep(Duration::from_millis(120));
    });

    let sink = Arc::new(MockSink::new());
    let mut client = NekoDropClient::from_stream_pair(pair, sink.clone()).unwrap();
    thread::sleep(Duration::from_millis(80));

    let st = client.status();
    assert_eq!(st.service_state, "ready");
    assert_eq!(st.network_mode.as_deref(), Some("Concurrent"));
    assert!(st.detected_card.as_deref().unwrap_or("").contains("AX210"));
    assert!(
        !st.transfer_ipc_supported,
        "Supervisor-only state/cards events must not falsely claim transfer IPC support"
    );

    client.stop();
    let _ = server.join();
}

#[test]
fn nekodrop_device_discovery_maps_airdrop_and_android_protocols() {
    let (pair, server) = spawn_mock_pipe_server(|mut s| {
        let _ = s.write_all(
            concat!(
                "{\"event\":\"devices\",\"devices\":[",
                "{\"id\":\"apple-1\",\"name\":\"Rehan's iPhone\",\"model\":\"iPhone 16 Pro\",\"protocol\":\"airdrop\"},",
                "{\"id\":\"android-1\",\"name\":\"Pixel 9 Pro\",\"model\":\"Pixel 9 Pro\",\"protocol\":\"quick_share\"},",
                "{\"id\":\"android-2\",\"name\":\"OnePlus 13\",\"model\":\"OnePlus\",\"protocol\":\"mta\"}",
                "]}\n"
            )
            .as_bytes(),
        );
        let _ = s.flush();
        thread::sleep(Duration::from_millis(120));
    });

    let sink = Arc::new(MockSink::new());
    let mut client = NekoDropClient::from_stream_pair(pair, sink.clone()).unwrap();
    thread::sleep(Duration::from_millis(80));

    let peers = client.peers();
    assert_eq!(peers.len(), 3);
    assert_eq!(peers[0].provider, DropProviderKind::NekoDrop);
    assert_eq!(peers[0].share_protocol, ShareProtocol::AirDrop);
    assert_eq!(peers[1].share_protocol, ShareProtocol::QuickShare);
    assert_eq!(peers[2].share_protocol, ShareProtocol::AndroidMta);
    assert!(client.status().transfer_ipc_supported);

    client.stop();
    let _ = server.join();
}

#[test]
fn nekodrop_send_progress_and_finished_emits_dynamic_island_snapshots() {
    let (pair, server) = spawn_mock_pipe_server(|mut s| {
        let mut r = BufReader::new(s.try_clone().unwrap());
        let mut line = String::new();
        loop {
            line.clear();
            if r.read_line(&mut line).unwrap_or(0) == 0 {
                break;
            }
            if line.contains("\"do\":\"send\"") {
                let _ = s.write_all(b"{\"event\":\"progress\",\"id\":\"nk-job-1\",\"done\":50000,\"total\":100000}\n");
                let _ = s.write_all(b"{\"event\":\"finished\",\"id\":\"nk-job-1\",\"ok\":true,\"path\":\"C:\\\\Users\\\\Test\\\\photo.heic\"}\n");
                let _ = s.flush();
                break;
            }
        }
        thread::sleep(Duration::from_millis(100));
    });

    let sink = Arc::new(MockSink::new());
    let mut client = NekoDropClient::from_stream_pair(pair, sink.clone()).unwrap();

    let peer = DiscoveredPeer {
        fingerprint: "apple-1".into(),
        alias: "Rehan's iPhone".into(),
        version: "nekodrop".into(),
        device_model: Some("iPhone 16 Pro".into()),
        device_type: crate::nectar_drop::protocol::DeviceType::Mobile,
        ip: "awdl0".into(),
        port: 8771,
        protocol: crate::nectar_drop::protocol::TransportProtocol::Https,
        download: false,
        trusted: false,
        last_seen_ms: 0,
        provider: DropProviderKind::NekoDrop,
        share_protocol: ShareProtocol::AirDrop,
    };

    client
        .send_files("nk-job-1", &peer, &["C:\\temp\\photo.heic".to_string()])
        .unwrap();
    thread::sleep(Duration::from_millis(100));

    let snaps = sink.transfers.lock().unwrap();
    assert!(snaps
        .iter()
        .any(|t| t.status == TransferStatus::Transferring && t.transferred_bytes == 50_000));
    assert!(snaps.iter().any(
        |t| t.status == TransferStatus::Completed && t.share_protocol == ShareProtocol::AirDrop
    ));

    client.stop();
    let _ = server.join();
}

#[test]
fn nekodrop_incoming_request_rejects_malicious_filenames_and_prompts_for_safe_ones() {
    let (pair, server) = spawn_mock_pipe_server(|mut s| {
        // Malicious traversal filename must be dropped silently
        let _ = s.write_all(
            b"{\"event\":\"request\",\"id\":\"bad-1\",\"sender\":\"Attacker\",\"protocol\":\"airdrop\",\"files\":[{\"name\":\"../evil.exe\",\"size\":128}]}\n",
        );
        // Safe file must trigger confirmation prompt
        let _ = s.write_all(
            b"{\"event\":\"request\",\"id\":\"good-1\",\"sender\":\"Rehan's Mac\",\"protocol\":\"airdrop\",\"files\":[{\"name\":\"notes.pdf\",\"size\":2048}]}\n",
        );
        let _ = s.flush();
        thread::sleep(Duration::from_millis(120));
    });

    let sink = Arc::new(MockSink::new());
    let mut client = NekoDropClient::from_stream_pair(pair, sink.clone()).unwrap();
    thread::sleep(Duration::from_millis(80));

    let prompts = sink.prompts.lock().unwrap();
    assert_eq!(prompts.len(), 1);
    assert_eq!(prompts[0].session_id, "good-1");
    assert_eq!(prompts[0].share_protocol, ShareProtocol::AirDrop);
    assert!(!prompts[0].peer_authenticated);

    client.answer_incoming("good-1", true).unwrap();
    client.stop();
    let _ = server.join();
}

#[test]
fn nekodrop_discards_oversized_pipe_line_and_recovers() {
    let (pair, server) = spawn_mock_pipe_server(|mut s| {
        let mut huge = vec![b'a'; MAX_PIPE_LINE_BYTES + 1024];
        huge.push(b'\n');
        let _ = s.write_all(&huge);
        let _ = s.write_all(b"{\"event\":\"state\",\"state\":\"ready\"}\n");
        let _ = s.flush();
        thread::sleep(Duration::from_millis(120));
    });

    let sink = Arc::new(MockSink::new());
    let mut client = NekoDropClient::from_stream_pair(pair, sink.clone()).unwrap();
    thread::sleep(Duration::from_millis(80));

    assert_eq!(client.status().service_state, "ready");
    client.stop();
    let _ = server.join();
}

#[test]
fn all_providers_start_disabled_with_zero_background_services() {
    let state = NectarDropState::new(None);
    let st = state.status();
    assert!(!st.enabled);
    assert!(!st.nekodrop.enabled);
    assert!(!st.localsend_enabled);
    assert_eq!(st.active_provider, None);
}
