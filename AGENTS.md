# AGENTS.md

Instructions for coding agents and contributors working in the Nectar repository.

## CI Verification Commands

Run these commands locally to mirror `.github/workflows/ci.yml` before pushing changes.

### Frontend verification (Linux / macOS / Windows)

```bash
bun install --frozen-lockfile
bun run typecheck
bun run test
bun run build
```

- `bun run typecheck` runs `tsc --noEmit`.
- `bun run test` runs `node --test scripts/test-features.mjs src/nectar-drop/__tests__/nectarDrop.test.mjs`.
- `bun run build` runs `tsc && vite build` and outputs the bundle to `dist/`.

### Windows & Rust verification (Windows)

Validate the PowerShell benchmark script syntax:

```powershell
$tokens = $null
$errors = $null
[void][System.Management.Automation.Language.Parser]::ParseFile((Join-Path $PWD 'scripts/Measure-Nectar.ps1'), [ref]$tokens, [ref]$errors)
if ($errors.Count -gt 0) { $errors | Format-List; throw 'Benchmark script syntax errors' }
```

Build the Windows desktop target (also populates `dist/` via `beforeBuildCommand`):

```bash
bun run tauri build --no-bundle
```

Run the Rust test suites from `src-tauri/`:

```bash
cd src-tauri
cargo test --locked --bin nectar -- --skip nectar_drop::
cargo test --locked --bin nectar nectar_drop:: -- --test-threads=1
```

## Guidelines

- Keep `nectar_drop::` Rust tests in a separate single-threaded invocation (`--test-threads=1`) to preserve test isolation.
- Do not add `paths` filters to `.github/workflows/ci.yml` so required status checks always report on every pull request.
- Do not skip or weaken existing frontend (`scripts/test-features.mjs`, `src/nectar-drop/__tests__/nectarDrop.test.mjs`) or Rust test suites.
- If you add or change a `nectar-*` setting, document it in `SETTINGS.md` in the same pull request.
