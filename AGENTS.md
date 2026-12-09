# AGENTS.md — Local Verification Parity

This file documents the local checks contributors and AI agents must run before committing or opening a pull request in Nectar.

> Note: `docs/agents.md` documents the Notch UI feature for external AI agents and is separate from these local repository verification rules.

## Setup

Install dependencies at the repository root (and in `installer-app/` when working on the installer):

```bash
bun install
bun install --cwd installer-app
```

Running `bun install` at the repository root executes the `prepare` script (`lefthook install`), which installs the Git `pre-commit` hook defined in `lefthook.yml` into `.git/hooks/pre-commit`.

## Pre-commit Hooks (Lefthook)

Every `git commit` automatically runs:

- `bun run biome check --no-errors-on-unmatched {staged_files}` on staged `.ts`, `.tsx`, `.js`, `.mjs`, `.json`, and `.css` files
- `bun run typecheck` when TypeScript files in `src/` are staged
- `bun run --cwd installer-app typecheck` when TypeScript files in `installer-app/src/` are staged

Do not bypass hooks with `--no-verify`, do not disable Biome lint rules in `biome.json`, and do not weaken strict compiler flags in `tsconfig.json` or `installer-app/tsconfig.json`.

## Root Verification Commands

Run the full frontend verification suite from the repository root:

```bash
bun run check
```

Individual root scripts (defined in `package.json`):

```bash
bun run lint          # Biome strict lint across src/ and installer-app/src/
bun run format        # Format src/ and installer-app/src/ with Biome
bun run format:check  # Verify formatting without modifying files
bun run typecheck     # Run tsc --noEmit for the main app
bun run check         # Run biome check + root typecheck + installer-app typecheck
```

## Installer App Verification Commands

From `installer-app/` (defined in `installer-app/package.json`):

```bash
cd installer-app
bun run lint          # Biome strict lint on installer-app/src/
bun run format        # Format installer-app/src/ with Biome
bun run format:check  # Verify formatting on installer-app/src/
bun run typecheck     # Run tsc --noEmit for installer-app/
```

Or from the repository root using Bun:

```bash
bun run --cwd installer-app lint
bun run --cwd installer-app format
bun run --cwd installer-app format:check
bun run --cwd installer-app typecheck
```

## Rust Backend Tests

Run the Rust unit tests before pushing backend changes:

```bash
cd src-tauri && cargo test --bin nectar
```
