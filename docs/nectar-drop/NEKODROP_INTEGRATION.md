# Nectar Drop — External NekoDrop Integration & Audit

This document details Nectar Drop's modular integration with the external **NekoDrop** Windows service (`https://github.com/zheznanohana/nekodrop`) to provide **genuine native Apple AirDrop** and **Android nearby sharing** as the primary provider, while preserving **LocalSend v2.2 HTTPS** as an optional LAN fallback.

---

## 1. Architecture & Provider Priority

Nectar Drop uses a dual-provider coordinator (`src-tauri/src/nectar_drop/mod.rs`) where **all providers remain strictly disabled at startup** until explicitly enabled by the user:

1. **Primary Provider — External NekoDrop (`nekodrop.rs`)**
   - Connects as a clean-room NDJSON IPC client to the local Windows named pipe `\\.\pipe\nekodrop`.
   - Routes **Native Apple AirDrop** (iPhone, iPad, Mac) and **Android sharing protocols** (Google Quick Share, Android MTA v2, Xiaomi Share, Huawei Share) through the user's separately installed NekoDrop service.
   - Zero background polling: discovery runs only when explicitly toggled on, and the single reader thread blocks on newline-delimited pipe events rather than polling timers.
2. **Optional Fallback — LocalSend v2.2 HTTPS (`server.rs`, `client.rs`, `discovery.rs`, `tls.rs`)**
   - Disabled by default; explicitly opt-in via `nectar_drop_enable_localsend_fallback`.
   - Retains full SHA-256 TLS certificate fingerprint pinning, LAN-only destination validation, zero HTTP redirects, and atomic non-overwriting file finalization.
3. **Shared Liquid Glass UI & Dynamic Island Widgets**
   - `DeviceRadar.tsx` displays peers from both providers with explicit protocol badges (`AirDrop`, `Quick Share`, `Android MTA`, `Xiaomi Share`, `Huawei Share`, `LocalSend`).
   - `DynamicIslandTransferPill.tsx`, `DynamicIslandTransferExpanded`, and `TransferProgressRing.tsx` consume the unified `TransferSnapshot` stream regardless of provider.

---

## 2. Named-Pipe Security, ACL & Authentication Audit (`\\.\pipe\nekodrop`)

We audited NekoDrop's `docs/CLIENT.md`, `docs/ARCHITECTURE.md`, and `app/service/ControlPipe.cs`:

| Security Property | NekoDrop Implementation (`ControlPipe.cs`) | Nectar Drop Mitigation (`nekodrop.rs`) |
|---|---|---|
| **Pipe Location** | `\\.\pipe\nekodrop` (local machine only) | `validate_local_pipe_path()` strictly rejects non-`\\.\pipe\` prefixes, remote UNC hosts (`\\host\pipe\...`), and `..` traversal |
| **Windows Pipe ACL** | `PipeSecurity` grants `InteractiveSid` (ReadWrite) and `LocalSystemSid` (FullControl); explicitly **denies `NetworkSid`** | Prevents remote SMB/LAN access to the pipe |
| **Per-Client Authentication** | **None beyond `InteractiveSid`** — any process running in the interactive desktop session can connect to `\\.\pipe\nekodrop`; no bearer token or Authenticode signature check is enforced | Nectar never stores credentials in the pipe, strictly validates all inbound filenames/sizes, and caps inbound NDJSON frames at `64 KiB` |
| **Impersonation Protection** | `NekoDropService` runs as `LocalSystem` | Nectar opens the pipe with `SECURITY_SQOS_PRESENT \| SECURITY_IDENTIFICATION` so the service cannot impersonate Nectar's user security token |
| **Write Deadlines & Shutdown** | Service enforces a 5-second write deadline per client | Nectar closes the pipe cleanly via `stop_flag` + `client-quit` on disable/shutdown and joins the reader thread deterministically |

---

## 3. Protocol Stability & Compatibility Audit (`docs/CLIENT.md` vs. Live `ControlPipe.cs`)

Our inspection of `zheznanohana/nekodrop` uncovered a critical divergence between the specification document and the current service implementation:

- **What `docs/CLIENT.md` Section 5 documents**: A full third-party UI NDJSON protocol on `\\.\pipe\nekodrop` with commands `status`, `set_mode`, `discoverable`, `send {files, device}`, `answer {id, accept}`, `wake` and events `state`, `devices`, `request {id, sender, files}`, `progress {id, done, total}`, `finished {id, ok, path}`.
- **What live `app/service/ControlPipe.cs` currently implements**: Radio and supervisor lifecycle control only — commands `status`, `client-open`, `client-quit`, `wake`, `panel-visible`, `touch`, `transfer-done`, `stop`, `mode`, `cards`, `wifi-*`, and events `state`, `log`, `cards`, `wifi-*`, `client-quit`. In the current NekoDrop architecture (`docs/ARCHITECTURE.md`), the AirDrop Python engine and Android modules (`MtaEngine`, `QuickShareEngine`, `XiaomiShareEngine`, `Huawei Share`) execute inside `nekodrop.exe` in the user session and do **not** yet expose the external transfer/device IPC events on `\\.\pipe\nekodrop`.

### How Nectar Handles Both Schemas Cleanly
`nekodrop.rs` implements a **dual-schema parser and client**:
1. On connection, it sends `{"cmd":"status"}` and tracks whether the peer emits `docs/CLIENT.md` Section 5 device/transfer events (`devices`, `request`, `progress`, `finished`) or only supervisor events (`state`, `cards`, `log`).
2. When connected to a build that implements Section 5 transfer IPC (or a compatible bridge/test server), Nectar's Liquid Glass radar, incoming confirmation sheet, and Dynamic Island progress widgets drive native AirDrop and Android transfers end-to-end.
3. When connected to a supervisor-only `ControlPipe.cs` build, Nectar sets `transfer_ipc_supported = false`, surfaces a clear status notice in `NectarDropPanel.tsx`, and rejects `send`/`answer` calls with an actionable error instead of silently failing or faking transfers.

---

## 4. Intel AX210 Hardware Verification

Verified against `zheznanohana/nekodrop` `docs/COMPATIBILITY.md`, `docs/readme/README.en.md`, and community issue reports:

- **Adapter**: Intel Wi-Fi 6E AX210 (discrete PCIe/M.2 card)
- **PCI Device ID**: `8086:2725`
- **Firmware / Backend**: `ty-a0-gf-a0-68` + PNVM via NekoDrop's `iwxradio` user-mode backend
- **Support Tier**: **Platinum** (`User-reported working` — e.g., Issues #14, #18, #11)
- **Capabilities Verified**:
  - Supports **both Concurrent Wi-Fi + AirDrop mode AND On-Demand mode**.
  - Bidirectional native AirDrop with iPhone/iPad/Mac.
  - Uses a UMDF register-proxy driver (`winawdl_regproxy`) — does **not** require disabling Secure Boot or installing an unsigned kernel driver, and hands the Wi-Fi adapter cleanly back to Windows when idle.
- **Known Intel AX210 Caveats**:
  - **WPA3 / Enterprise Wi-Fi**: Networks using WPA3 or 802.1X Enterprise authentication fall back to **On-Demand mode** (temporarily pausing Wi-Fi during AirDrop rather than running concurrently).
  - **Wired Ethernet + Disconnected AX210 (Issue #122)**: Occasional large-video chunk stalls (`HTTP 400 truncated chunk data`) have been reported when the PC is on wired Ethernet with the AX210 disconnected from any Wi-Fi SSID.

---

## 5. Android Sharing Protocols via NekoDrop

Per `docs/readme/README.en.md` and `docs/ARCHITECTURE.md`, NekoDrop supports four Android protocols alongside AirDrop:

| Protocol | Transport | Maturity | Notes |
|---|---|---|---|
| **Google Quick Share** | Bidirectional LAN | Experimental | Pixel, Samsung, Android; requires *Everyone* visibility and code verification; Wi-Fi Direct not yet supported |
| **Android MTA v2** | BLE + LAN | Experimental | Mutual Transmission Alliance; tested on OPPO, OnePlus, realme (vivo/Honor untested) |
| **Xiaomi Share** | Lyra / mDNS + QR fallback | Experimental | HyperOS / MIUI devices |
| **Huawei Share** | LAN | Experimental | Based on `anDrop` (GPL-3.0) |

> **Important Configuration Note**: Starting with NekoDrop preview 2.7.4, a fresh install enables **AirDrop only**. Users must explicitly toggle on Android protocols inside **NekoDrop Settings → Plugins** for Android devices to appear.

---

## 6. Licensing, System Safety & Supply-Chain Boundary

- **GPL-2.0 vs. GPL-3.0 Isolation**: `zheznanohana/nekodrop` is licensed under **GPL-2.0-only**, whereas Nectar is **GPL-3.0-only**. These licenses are incompatible for code copying or static/dynamic linking. Nectar contains **zero** copied code from NekoDrop; `nekodrop.rs` is a clean-room Rust IPC client communicating solely over the documented `\\.\pipe\nekodrop` JSON boundary with a separately installed user application.
- **Zero System Modification**: Nectar **never** downloads or installs NekoDrop, never installs `winawdl_regproxy` or replaces Wi-Fi drivers, never requests UAC elevation, and never modifies Windows networking or firewall rules.
- **Official Source Warning**: Per NekoDrop's official README, the **only** legitimate download source is `https://github.com/zheznanohana/nekodrop/releases`. The third-party domain `neko-drop.com` is a confirmed malicious impersonation site distributing trojanized payloads.

---

## 7. Known Limitations

1. **Upstream Transfer IPC Gap**: Live `ControlPipe.cs` currently exposes radio/supervisor commands only; full Nectar-driven AirDrop/Android transfers await upstream NekoDrop exposing `docs/CLIENT.md` Section 5 events on `\\.\pipe\nekodrop`.
2. **Hardware Dependency**: Native AirDrop via NekoDrop requires a supported discrete Wi-Fi card (such as Intel AX210 `8086:2725`). Unsupported adapters (e.g., MediaTek, Realtek, Qualcomm, or CNVi-only variants without `iwxradio` support) cannot run native AWDL AirDrop and should use Nectar Drop's optional LocalSend v2.2 HTTPS fallback.
3. **No Apple Contacts-Only PKI**: Like all third-party AirDrop implementations without Apple-signed identity certificates, Apple devices must be set to *"Everyone for 10 Minutes"* to receive from or discover Windows.
4. **Unverified Runtime Checks**: `cargo test` (including the 7 Rust NekoDrop loopback pipe tests in `nekodrop_tests.rs`), `tsc`, and live Windows 11 + Intel AX210 + `NekoDropService` end-to-end verification have not yet been executed in this Linux sandbox and must be run on a Windows 11 host during the verification phase.
