# Windows release candidate

The `nectar-rc-integration` branch starts at [review-9, `75eebf1`](https://github.com/Catsarepro21/Nectar/commit/75eebf17f57af1482ad31e0ed0e149b0cab66c2f). The [review-9 build](https://github.com/Catsarepro21/Nectar/actions/runs/48432652227) passed Windows CI and produced the [previous portable package](https://github.com/Catsarepro21/Nectar/actions/runs/48432652227/artifacts/16350477410).

[Candidate workflow runs](https://github.com/Catsarepro21/Nectar/actions/workflows/windows-dev.yml?query=branch%3Anectar-rc-integration) identify the exact build and artifact. See [install, integrity verification, and rollback](fork-updates.md).

## Changes since review-9

- Orbit adds a separate opt-in Alt+Tab setting. The switcher tracks the held Alt key, supports Shift+Tab reverse cycling, and commits on Alt release. The existing Orbit shortcut remains available.
- Dock refreshes are coalesced and hidden surfaces park recurring work. Native visibility events and render geometry changes replace the recurring bounds check.
- SignalRGB effect application uses its silent launcher route. Explicit browser and application links remain available.
- NekoDrop checks dragged files before the native confirmation and again before sending. A missing or inaccessible file cancels the batch and prompts the user to select the files again.
- One notch surface owns the BlueBubbles stream. Stop and reconnect cancel the prior worker and fence its events. Gmail’s loopback and connection lifecycle handle cancellation and stale account operations.
- Settings import merges allowlisted portable preferences and preserves existing local accounts. CalDAV credentials are scoped to the server origin; reconnect once to move a legacy username-only entry to its new key.
- Native and standalone uninstaller cleanup pass paths as data to PowerShell and retain the shared-folder file boundary.
- The Windows candidate workflow runs the frontend, guarded polling, Windows Rust, and companion checks and verifies the staged portable bundle before upload.

## Windows acceptance

| Area | What to verify |
| --- | --- |
| Launch and shutdown | Extract the full bundle, run only one Nectar build, quit from the tray, and verify the native taskbar returns and the managed companion exits. Restart after sleep and after disabling Nectar features. |
| Orbit and Windows search | Verify native Alt+Tab with Orbit disabled. When enabled, try a quick tap, multiple Tabs, Shift+Tab, Escape, both Alt keys, Win-key search, fullscreen, and two monitors at mixed DPI. |
| Dock and notch | Test smart/peek hide, dragging, previews, folder opening, magnification, and clickable notch tabs at 100%, 125%, and 150% with bright and dark wallpapers. Open search, notifications, agenda, timers, Control Center, performance, and transfer surfaces. |
| NekoDrop | Stage dragged and picked files. Send and receive with prompts and cancel in each direction. Exercise macOS/iOS, Android, and LocalSend peers. Launch standalone NekoDrop first and verify the conflict message or attachment where the bridge is available. |
| SignalRGB and messaging | While another window is foreground, apply a favorite and an adaptive effect with SignalRGB Free. Verify BlueBubbles unread counts and notifications across disconnect, reconnect, and a secondary notch closing. Test Gmail only if personal OAuth is already configured. |
| Import and calendar | Import a preset and verify appearance changes while configured accounts stay intact. Connect CalDAV over HTTPS and check calendar fetch, disconnect, and credential prompts across a restart. |

## Comparable idle measurements

Run each build separately with the same display layout, wallpaper, power plan, and connected services. Let startup settle for two minutes, keep panels closed, then sample the whole process tree in a separate PowerShell session. Replace `1234` with Nectar’s PID.

```powershell
.\scripts\Measure-Nectar.ps1 -RootProcessId 1234 -DurationSeconds 600 -IntervalSeconds 5 -CsvPath .\nectar-idle.csv
```

Record average system-normalized CPU, median and peak private memory, process count, and idle private-memory trend. Repeat for at least 30 minutes to assess growth, reopen the panels and repeat, and capture GPU engine usage and physical writes with Windows tracing. Published historical readings of 13–16.5% CPU and 401–442 MB lack comparable traces; treat them as reported baseline figures. Goals are below 1% idle CPU, below 150 MB idle memory where practical, and minimal idle GPU and disk activity. Candidate performance remains unmeasured until these samples are collected.
