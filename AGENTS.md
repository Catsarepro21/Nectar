# Repository Guidelines

## Rust Crate Layout

Nectar maintains two standalone Rust crates rather than a single Cargo workspace so `[patch.crates-io]` in `src-tauri/Cargo.toml` and `tauri-action` continue working cleanly:

- `src-tauri` — desktop application (`nectar`)
- `installer-app/src-tauri` — custom Windows installer (`nectar-installer`)

## Local Verification (CI Parity)

Before opening a pull request or tagging a release, run the same checks enforced by `.github/workflows/windows-dev.yml` and `.github/workflows/release.yml`.

### Prerequisites for Rust checks

- Ensure `dist` and `installer-app/dist` exist so `tauri::generate_context!()` succeeds (empty directories are sufficient if you have not built the frontend yet):
  ```powershell
  New-Item -ItemType Directory -Force -Path dist, installer-app/dist | Out-Null
  ```
- `installer-app/src-tauri/build.rs` automatically generates a placeholder `payload.zip` when absent, so linting the installer crate does not require building `nectar.exe`.

### Rust formatting and Clippy

Run via `package.json` scripts:

```bash
# Desktop crate (from repo root)
bun run rust:fmt:check
bun run rust:clippy

# Installer crate (from installer-app/)
cd installer-app
npm run rust:fmt:check
npm run rust:clippy
```

Or run the underlying Cargo commands directly:

```bash
cd src-tauri && cargo fmt --check && cargo clippy --locked --all-targets -- -D warnings
cd installer-app/src-tauri && cargo fmt --check && cargo clippy --locked --all-targets -- -D warnings
```

To auto-format both crates:

```bash
bun run rust:fmt
npm --prefix installer-app run rust:fmt
```

### Frontend & Rust tests

```bash
npx tsc --noEmit
node --test scripts/test-features.mjs
node --test src/nectar-drop/__tests__/nectarDrop.test.mjs
cd src-tauri && cargo test --locked --bin nectar -- --skip nectar_drop::
```

## Lint Guardrails

- Fix Clippy and compiler warnings directly; do not add `#[allow(clippy::...)]`, `--cap-lints`, or `continue-on-error: true` to bypass checks.
- Keep `src-tauri/Cargo.toml` and `installer-app/src-tauri/Cargo.toml` as standalone crates.
