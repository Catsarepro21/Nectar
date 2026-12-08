# Nectar Drop — Apple AirDrop Interoperability Research

This document separates **supported functionality implemented in Nectar Drop** from **external service dependencies and experimental concepts** for Windows 11.

---

## 1. Current Architecture (Primary + Fallback)

| Capability | Provider / Protocol | Platforms Supported | Status |
|---|---|---|---|
| **Native Apple AirDrop** | External **NekoDrop** service (`\\.\pipe\nekodrop`, UMDF `winawdl_regproxy` + `iwxradio` AWDL) | iPhone, iPad, macOS ↔ Windows 11 (supported Wi-Fi hardware such as **Intel AX210 `8086:2725`**) | **Primary Provider (Opt-In External Service)** — see `NEKODROP_INTEGRATION.md` for live `ControlPipe.cs` vs. `docs/CLIENT.md` Section 5 IPC status |
| **Android Nearby Sharing** | External **NekoDrop** service (Google Quick Share, Android MTA v2, Xiaomi Share, Huawei Share) | Pixel, Samsung, OPPO, OnePlus, realme, Xiaomi, Huawei ↔ Windows 11 | **Supported via NekoDrop Plugins (Experimental upstream)** |
| **Cross-Platform LAN Fallback** | Built-in **LocalSend v2.2 HTTPS** (self-signed TLS + SHA-256 cert fingerprint pinning) | Windows 11, iPhone/iPad, Android, macOS, Linux (any Wi-Fi/Ethernet adapter) | **Optional Fallback (Opt-In)** |

---

## 2. How NekoDrop Solves AWDL on Windows 11 (and Its Boundaries)

Genuine Apple AirDrop relies on three proprietary layers:
1. **BLE Proximity Wake** (Apple Continuity manufacturer frame `0x004C`).
2. **Apple Wireless Direct Link (AWDL)** — synchronized multi-channel peer-to-peer Wi-Fi action frames (channels 6, 44, 149) not exposed by standard Windows NDIS/WDI Wi-Fi APIs.
3. **mDNS (`_airdrop._tcp.local`) + HTTPS `/Discover`, `/Ask`, `/Upload` (`cpio.gz`)**.

### Why NekoDrop Works Without Replacing Kernel Drivers
- Rather than requiring a Linux VM or an unsigned kernel-mode NDIS driver (which would require disabling Secure Boot), **NekoDrop** (`https://github.com/zheznanohana/nekodrop`) uses a **UMDF register-proxy driver (`winawdl_regproxy`)** paired with a user-mode radio backend (`iwxradio`) to drive supported Intel Wi-Fi cards (including **Intel AX210 `8086:2725`, Platinum tier**).
- On Intel AX210, NekoDrop supports **Concurrent Wi-Fi + AirDrop** as well as **On-Demand mode** and hands the adapter cleanly back to Windows when idle.

### Why NekoDrop Remains a Separate External Application
- **License Compatibility**: NekoDrop is **GPL-2.0-only**, while Nectar is **GPL-3.0-only**. Nectar never copies NekoDrop source code; it speaks strictly over the local Windows named pipe `\\.\pipe\nekodrop`.
- **System Safety**: Nectar never installs drivers, elevates privileges, or modifies Windows networking. Users who want native AirDrop install NekoDrop separately from its sole official release page (`https://github.com/zheznanohana/nekodrop/releases` — avoid fake domain `neko-drop.com`).

---

## 3. Remaining Limitations & Experimental Directions

- **Apple Contacts-Only Mode**: Without Apple-signed iCloud X.509 certificates, third-party Windows AirDrop requires Apple devices to enable *"Everyone for 10 Minutes"*.
- **Upstream Pipe Exposure**: Live `NekoDropService` (`app/service/ControlPipe.cs`) currently exposes radio/supervisor commands only; `docs/CLIENT.md` Section 5 transfer/device events are supported in Nectar's client (`nekodrop.rs`) ready for compatible NekoDrop builds.
- **Non-Supported Wi-Fi Hardware**: Users on unsupported adapters (Realtek, MediaTek, Qualcomm, or non-supported Intel CNVi cards) can enable Nectar Drop's built-in **LocalSend v2.2 HTTPS fallback**, which works over any standard LAN interface with zero driver requirements.
- **Future Research**: Wi-Fi Aware (IEEE 802.11 NAN) interoperability and LocalSend v2.2 Reverse Download QR sharing remain future optional enhancements.
