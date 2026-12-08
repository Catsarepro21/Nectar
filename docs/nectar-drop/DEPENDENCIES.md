# Nectar Drop — Dependencies & Build Requirements

## 1. Required Dependencies (Zero New Dependencies Needed)

Nectar Drop's core LocalSend v2.2 HTTP backend and React/Liquid Glass UI use **only dependencies already present in `Catsarepro21/Nectar` (`alpha-control`)**:

### Rust (`src-tauri/Cargo.toml` — already present)
- `tauri = "2.11"` — IPC commands and event emission (`nectar-drop://*`)
- `serde = "1"` / `serde_json = "1"` — LocalSend v2.2 JSON payloads
- `reqwest = "0.12"` (`blocking` feature already enabled) — outbound `/register`, `/prepare-upload`, `/cancel`
- `windows = "0.61"` (`Win32_Security_Cryptography` already enabled) — `BCryptGenRandom` CSPRNG on Windows 11
- Rust `std` — `TcpListener`, `TcpStream`, `UdpSocket`, `BufReader`/`BufWriter` (64 KiB streaming), and built-in pure-Rust FIPS 180-4 SHA-256 (`security::Sha256`)

### Frontend (`package.json` — already present)
- `react` / `react-dom` (`^19.1.0`)
- `framer-motion` (`^12.38.0`) — spring animations synchronized with `src/motion.ts`
- `lucide-react` (`^1.28.0`) — platform & action glyphs
- `@tauri-apps/api` (`~2.11.1`) — `invoke` and `listen`
- `@tauri-apps/plugin-dialog` (`^2.7.2`) — native Windows 11 multi-file picker

---

## 2. Optional Dependencies (Future HTTPS / LocalSend Default Encryption Mode)

Official LocalSend clients default to **HTTPS with self-signed certificates** where the device `fingerprint` is the SHA-256 hash of the peer's TLS certificate. HTTP mode works today with LocalSend clients that have Encryption turned off or advertise `protocol: "http"`.

To enable full HTTPS/TLS LocalSend interoperability in a follow-up integration PR, add the following optional crates to `src-tauri/Cargo.toml`:

```toml
rcgen = "0.13"          # Generate ephemeral self-signed X.509 cert on enable()
rustls = "0.23"         # Pure-Rust TLS 1.3 server & client with custom fingerprint verifier
rustls-pemfile = "2"    # PEM/DER certificate parsing
```

## 3. Running Automated Tests

- **Frontend / Protocol / Security Suite (zero dependencies, Node 18+)**:
  ```bash
  node --test src/nectar-drop/__tests__/nectarDrop.test.mjs
  ```
- **Rust Unit Tests** (once `mod nectar_drop;` is wired into `src-tauri/src/main.rs`):
  ```bash
  cd src-tauri && cargo test nectar_drop
  ```
