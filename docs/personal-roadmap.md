# Nectar personal roadmap

Goal: replace WinUltra and the Windows taskbar with a polished, low-overhead personal desktop experience. All selected features are release scope; implementation and verification are separate.

## Release scope

| Phase | Feature | Acceptance |
| --- | --- | --- |
| 1 | Taskbar replacement | Pins, running apps, folders, tray, previews, fullscreen and multi-monitor behavior; reliable taskbar restoration |
| 1 | Clock, calendar and agenda | Date/time, accessible calendar and agenda, timer controls |
| 1 | Windows key search | Optional Win-tap search with standard Win shortcuts and native fallback preserved |
| 1 | Liquid Glass | Consistent restrained glass styling, wallpaper contrast, reduced motion, no idle rendering loops |
| 2 | Notification center | Permission-based native notifications, Outlook/BlueBubbles previews, grouping, dismissal, explicit local code copying with no secret persistence |
| 2 | Nectar Drop | LocalSend-compatible nearby sharing, consent, safe receive paths, transfer progress; genuine AirDrop interoperability is research only |
| 2 | Live download and transfer indicators | Progress, cancellation where supported, completion; no unsupported browser interception |
| 3 | Adaptive AI engine | Opt-in local classifier, feedback, prediction for dashboards, manual overrides, bounded state |
| 3 | Hardware monitoring and fan presets | Demand-driven telemetry; only user-approved FanControl profiles, thermal protections unchanged |
| 3 | Performance inspector | Process-tree CPU, private memory, I/O, threads and handles; bounded on-demand measurement |

Integration manager and quick actions support these features. Do not expand into unrelated server dashboards, Apple dashboards or plugin marketplaces.

## Release gates

- Windows frontend compilation, Rust compilation and tests, and reproducible artifact/checksum.
- Smoke test with existing WinUltra closed; native taskbar recovery and startup isolation verified.
- Test each opt-in integration independently; disabled workers stop.
- Idle CPU target below 0.5% of system capacity, negligible idle GPU and disk activity, no sustained private memory growth over eight hours. Targets are not measured results.
- Test gaming/fullscreen, monitor changes, repeated open/close, sleep/resume, clipboard and notification permissions, and file-transfer cancellation.
- No secrets in logs or settings exports. Notification code capture requires explicit permission and must not bypass authentication or policy.
- Keep original main untouched until validation and user approval.

## Development ownership

Gemini: UI, dock/clock/calendar/search, notification and control center polish.
ChatGPT: build integration, reliability, adaptive model, performance tooling and transfer architecture.
Use isolated branches and merge through a validation branch; never overwrite in-progress work.
