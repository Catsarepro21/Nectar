# Nectar Drop — Apple AirDrop Interoperability Research

This document separates **supported functionality implemented in Nectar Drop today** from **experimental and research-only Apple AirDrop interoperability concepts** for Windows 11.

---

## 1. Supported Functionality (Production Scope)

| Capability | Protocol | Platforms Supported | Status |
|---|---|---|---|
| Nearby LAN device discovery | LocalSend v2.2 Multicast UDP (`224.0.0.167:53317`) + HTTP `/api/localsend/v2/register` | Windows 11, iPhone/iPad (LocalSend iOS), Android (LocalSend), macOS (LocalSend), Linux | **Supported** |
| Direct LAN file transfer (Upload API) | LocalSend v2.2 `POST /prepare-upload`, `POST /upload`, `POST /cancel` | Windows ↔ iPhone, Android, macOS, Linux | **Supported** |
| Streaming SHA-256 verification | LocalSend v2.2 `sha256` field (`422` on mismatch) | All LocalSend v2.2 peers | **Supported** |
| Trusted devices & PIN protection | Fingerprint allowlist + `?pin=...` query parameter | All LocalSend v2.2 peers | **Supported** |
| LocalSend HTTPS transport (self-signed TLS cert SHA-256 fingerprint) | TLS 1.3 + SHA-256 cert fingerprint | Official LocalSend default mode | **Planned via optional TLS crates** (see `DEPENDENCIES.md`); HTTP mode works out-of-the-box when LocalSend Encryption is toggled off or peer advertises `http` |

---

## 2. Why Genuine Apple AirDrop Is Not Natively Supported on Windows 11

Genuine Apple AirDrop is a proprietary multi-layer stack tightly coupled to Apple Wi-Fi firmware and Apple's PKI:

1. **Bluetooth Low Energy (BLE) Proximity Wake Trigger**
   - iOS and macOS keep their AirDrop Wi-Fi listener dormant to save battery.
   - An AirDrop sender first broadcasts a proprietary Apple Continuity BLE advertisement containing truncated SHA-256 hashes of the sender's Apple ID email/phone numbers.
   - Only after receiving a matching BLE trigger (or when the user manually selects *"Everyone for 10 Minutes"*) does the Apple device spin up its AWDL interface and AirDrop HTTPS server.
   - On Windows 11, WinRT `BluetoothLEAdvertisementPublisher` can emit custom manufacturer-specific frames (`0x004C`), but Windows restricts certain BLE advertising flags and MAC rotation behavior compared to Apple's Continuity daemon.

2. **Apple Wireless Direct Link (AWDL) — The Primary Blocker on Windows**
   - AirDrop does **not** run over the home/office Wi-Fi router's infrastructure LAN. It establishes a peer-to-peer Wi-Fi mesh directly between devices over **AWDL**, a proprietary IEEE 802.11 vendor-specific action-frame protocol with synchronized channel hopping (typically channels 6, 44, and 149).
   - On **Linux**, the academic project **OWL** (Open Wireless Link, TU Darmstadt SEEMOO Lab) re-implements AWDL in user space using raw 802.11 frame injection on a narrow subset of Wi-Fi chipsets (e.g., Atheros ath9k / Broadcom) placed into monitor mode.
   - On **Windows 11**, standard NDIS / WDI Wi-Fi drivers (Intel AX200/AX210/BE200, Realtek, MediaTek, Qualcomm) **do not expose raw 802.11 vendor action-frame injection or synchronized AWDL channel-hopping APIs** to user-mode applications. Achieving true AWDL on Windows would require a signed kernel-mode NDIS/WDI driver or a dedicated external Linux/USB Wi-Fi dongle — violating Nectar's lightweight, user-mode, zero-driver safety goals.

3. **mDNS Discovery & HTTPS Mutual Authentication**
   - Once AWDL forms an IPv6 link-local interface (`awdl0`), devices discover `_airdrop._tcp.local` via Bonjour/mDNS and perform HTTPS requests (`/Discover`, `/Ask`, `/Upload` using `cpio.gz` archives).
   - For *"Contacts Only"* mode, Apple validates Apple-signed X.509 identity records tied to iCloud accounts. Third-party implementations such as **OpenDrop** (`seemoo-lab/opendrop`) cannot obtain Apple-signed certificates and therefore only work in *"Everyone"* mode without genuine Apple root-CA peer verification.

---

## 3. Experimental & Future Concepts (Not Enabled in Nectar Drop)

The following concepts are documented strictly as **experimental research directions** and are **not** implemented or enabled in `gemini-drop`:

| Concept | Mechanism | Pros | Cons / Blockers | Classification |
|---|---|---|---|---|
| **Apple Shortcuts Zero-App iOS Bridge** | Pair Windows PC via QR code + bearer token; user installs a lightweight iOS Shortcut that `POST`s files over local Wi-Fi to Nectar Drop's HTTP endpoint from the native iOS Share Sheet. | Zero third-party App Store app required on iPhone; works over standard Windows Wi-Fi; streaming friendly. | One-way (iPhone → Windows) unless paired with reverse download URL; iOS Shortcuts rejects self-signed HTTPS certs unless trusted or using LAN HTTP with bearer token. | **Experimental (Promising Next Step)** |
| **LocalSend Reverse Download (Browser Share)** | Nectar Drop hosts a temporary local HTTP URL (`http://<pc-ip>:53317`) per LocalSend v2.2 Section 5 (`/prepare-download`, `/download`) with QR code. | Lets an iPhone or Mac download files from Windows via Safari with zero apps installed. | One-way (Windows → peer); requires both devices on same LAN. | **Experimental (Spec-Aligned)** |
| **Wi-Fi Aware (NAN) Interoperability** | Apple introduced Wi-Fi Aware (IEEE 802.11 NAN) compliance hooks in iOS 26 / EU DMA frameworks; Windows 11 supports Wi-Fi Direct / NAN on select adapters. | Potential future standards-based peer-to-peer link layer without AWDL. | Apple's AirDrop protocol above NAN remains undocumented/region-restricted; Windows WinRT Wi-Fi Aware support varies by OEM driver. | **Research Only** |
| **OpenDrop + OWL Bridge** | Run OWL + OpenDrop in a Linux VM / WSL2 with USB Wi-Fi passthrough (monitor-mode chipset). | Closest to true AirDrop *"Everyone"* mode. | Requires external compatible USB Wi-Fi hardware, root/monitor mode, breaks normal Wi-Fi connectivity, and fails Contacts-Only authentication. | **Out of Scope for Nectar** |

---

## 4. Recommendation for Nectar

1. **Primary Transport**: Standardize on **LocalSend Protocol v2.2** for reliable, cross-platform, zero-driver transfers between Windows 11, iPhone, Android, and macOS.
2. **Next Milestone**: Add optional TLS crates (`rcgen` + `rustls`) so Nectar Drop seamlessly interoperates with LocalSend's default HTTPS mode out of the box without users toggling Encryption off.
3. **Optional Zero-App iPhone Enhancement**: Explore the **LocalSend v2.2 Reverse Download QR** and **iOS Shortcuts Share Sheet bridge** in a future opt-in milestone, keeping genuine AWDL AirDrop clearly labeled as unsupported on native Windows Wi-Fi drivers.
