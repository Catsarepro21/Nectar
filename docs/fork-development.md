# Nectar development fork

Upstream: https://github.com/kua8/Nectar (GPL-3.0-only; retain upstream attribution and license).

## Branches

- main: unchanged upstream baseline
- dev: baseline custom build with upstream updates disabled
- next: experimental feature work; merge into dev only after CI and Windows smoke tests
- portable-safety: independent safety and profile isolation improvements based on next

## Test a build

1. Open Actions and select a successful Windows development build.
2. Download its ZIP artifact and extract it to a dedicated folder (not an installed Nectar directory).
3. Verify the SHA-256 checksum if desired. Keep the original WinUltra installation and settings backed up.
4. Fully quit WinUltra and any upstream Nectar instance before starting Nectar-Dev.exe. Do not enable autostart during initial testing.
5. Check dock, notch, media, fullscreen behavior, settings, restart and clean exit. Confirm the Windows taskbar returns on exit.
6. In Settings > Diagnostics, measure memory; record the process count, summed working set and private commit. Repeat after idle and during playback. Shared working-set pages can be counted more than once, and private commit is not resident RAM.

The portable-safety branch uses a separate Tauri identity and dedicated paths for known configuration, logs, WebView startup settings and agent data. Startup migration, native uninstall and automatic agent-hook installation are disabled. The shared Windows desktop/taskbar and single-instance mutex still require running only one shell at a time. Full path isolation remains to be verified in Windows smoke tests. Portable test builds are unsigned, not installers. Review source and CI results before running. Automatic update checks and installs are intentionally disabled until a fork-owned signed update channel is available.

## Next milestones

- Establish successful baseline and experimental Windows builds.
- Test UI and memory snapshots on real Windows hardware.
- Audit licenses and features of other candidate projects before importing anything.
- Design opt-in BlueBubbles, Gmail verification-code, SignalRGB and Google integrations once the old WinUltra source is available. Keep credentials in local secure storage; never commit them.
- Preserve native Windows behavior, avoid constant polling, and measure resource usage before adding additional background services.
