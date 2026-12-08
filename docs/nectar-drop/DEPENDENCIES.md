# Nectar Drop — Dependencies & Build Requirements

## 1. Added TLS Dependencies (`src-tauri/Cargo.toml`)

To implement LocalSend v2.2-compatible HTTPS with SHA-256 certificate fingerprint verification using maintained, memory-safe Rust TLS libraries (zero OpenSSL system dependency):

```toml
rcgen = "0.13"
rustls = { version = "0.23", default-features = false, features = ["ring", "std", "tls12"] }
```

- **`rcgen = "0.13"`**: Generates ephemeral self-signed X.509 certificates when Nectar Drop is enabled; the SHA-256 digest of the DER leaf certificate is advertised as the LocalSend v2.2 `fingerprint`.
- **`rustls = "0.23"` (`ring`, `std`, `tls12`)**: Provides TLS 1.3 / TLS 1.2 server (`ServerConnection`) and client (`ClientConnection`) transport with a custom `ServerCertVerifier` (`FingerprintCertVerifier`) that verifies both the constant-time SHA-256 certificate fingerprint match and the cryptographic TLS handshake signature.

### Lockfile Note
`src-tauri/Cargo.lock` was not regenerated in this sandbox because `cargo` is not installed in the execution environment. Run the following on a Rust-equipped machine or CI runner to refresh `Cargo.lock` and execute the full Rust integration test suite:

```bash
cd src-tauri
cargo update --workspace
cargo test nectar_drop
```

## 2. Existing Dependencies Reused

- **Rust**: `tauri = "2.11"`, `serde = "1"`, `serde_json = "1"`, `windows = "0.61"` (`Win32_Storage_FileSystem` for atomic `MoveFileExW` without `MOVEFILE_REPLACE_EXISTING`, `Win32_Security_Cryptography` for `BCryptGenRandom`), Rust `std`, and built-in pure-Rust FIPS 180-4 SHA-256 (`security::Sha256`).
- **Frontend**: `react`, `framer-motion`, `lucide-react`, `@tauri-apps/api`, `@tauri-apps/plugin-dialog` (zero new npm packages).

## 3. Running Automated Tests

- **Node Automated Suite (zero external dependencies, Node 18+)**:
  ```bash
  node --test src/nectar-drop/__tests__/nectarDrop.test.mjs
  ```
- **Rust Unit & Integration Tests** (`src-tauri/src/main.rs` compiles `nectar_drop` under `#[cfg(all(windows, test))]`, keeping it out of production builds):
  ```bash
  cd src-tauri && cargo test nectar_drop
  ```
