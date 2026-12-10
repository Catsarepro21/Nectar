# AGENTS.md

Instructions for contributors and coding agents working in the Nectar repository.

## Repository layout

- Root (`src/`, `src-tauri/`): Main Nectar desktop application (Tauri v2 + React/TypeScript, built with Bun and Cargo).
- `installer-app/` (`installer-app/src/`, `installer-app/src-tauri/`): Standalone Windows custom installer application (Tauri v2 + React/TypeScript + Win32 Rust APIs, built with npm and Cargo).

## Local verification

### `installer-app`

Run these commands inside `installer-app` to match `.github/workflows/installer-app.yml`:

```bash
cd installer-app
npm ci
npm run build
npm run tauri build -- --no-bundle
```

What each step verifies:

- `npm ci`: Installs exact dependencies from `installer-app/package-lock.json`.
- `npm run build`: Runs `tsc && vite build` to verify TypeScript types and the Vite frontend bundle.
- `npm run tauri build -- --no-bundle`: Compiles the Tauri v2 and Win32 Rust backend on Windows. If `installer-app/src-tauri/payload.zip` is absent, `installer-app/src-tauri/build.rs` automatically creates an empty placeholder `payload.zip` so compilation checks succeed without building the main app first.

After `npm run tauri build -- --no-bundle` finishes on Windows, confirm the compiled binary exists at:

```text
installer-app/src-tauri/target/release/nectar-installer.exe
```

To package a real release payload instead of the placeholder, run `./installer-app/scripts/build-payload.ps1` from the repository root before building the installer.

### Main desktop app

See `CONTRIBUTING.md` and `.github/workflows/windows-dev.yml` for main app setup and checks:

```bash
bun install --frozen-lockfile
node --test scripts/test-features.mjs
npx tsc --noEmit
bun run tauri build --no-bundle
cd src-tauri && cargo test --locked --bin nectar -- --skip nectar_drop::
```
