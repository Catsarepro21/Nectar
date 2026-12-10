# Verification status

This branch consolidates the desktop, performance, adaptive and experimental file-sharing work. It is not a release. Main remains unchanged.

## Initial confirmed CI results

- Alpha Performance run 47952645796: passed Windows build and automated tests.
- Alpha Adaptive run 47953752630: failed TypeScript because media and control were not valid Island mode identifiers. Corrected to music and command-center.
- Alpha Drop Review run 47952926005: frontend and executable build passed; Rust test compilation failed on three borrowing/lifetime errors. The newer secure Drop source supersedes that revision and needs fresh compilation.
- The consolidated build and all subsequent fixes require new CI results.

## Release blockers

- The experimental Drop backend is compiled only in Windows test builds. No production commands, driver changes or network service activation. Resolve TLS dependency lockfile, audit candidate lockfile and commit it before reproducible release builds.
- NekoDrop's currently reported supervisor interface lacks the full transfer IPC contract. Native AirDrop/Android transfer control must not be advertised as working until actual supported integration is demonstrated. Pipe path restriction is not service identity authentication. Verify pipe ownership, bounded read/write, cancellation, shutdown and permissions before exposing it.
- Verify LocalSend TLS, trust decisions, rate limits, partial file cleanup, collision handling and shutdown in real devices and automated tests.
- Adaptive prediction must be opt-in; no automatic fan switching. Verify settings persistence, disable races, manual overrides, correct dashboard mappings and actual sampling overhead.
- Native notification access requires OS permission and may not work in an unpackaged build. Verify support and avoid retaining sensitive notification contents.
- Taskbar restoration, Win-key shortcuts, Explorer restart, multiple monitors and fullscreen remain unverified on actual Windows hardware.
- Browser download indicators remain incomplete.

## Resource fixes in this pass

- Adaptive sampling uses CPU/GPU utilization only, not full temperature, WMI, disk and network telemetry.
- Adaptive text/slider edits defer settings persistence until editing completes; unchanged values skip writes.
- Automatic working-set reclaim worker is not started in verification builds, to avoid distorting memory measurements. The old RAM saver UI may still be visible; reconcile it before release.

## Runtime acceptance

Use an isolated portable build with WinUltra closed and the native taskbar recoverable. Do not install drivers, change security settings, or enable startup automatically. Test all features independently, then together. Record process-tree private committed memory, CPU normalized to system capacity, handles, threads, and I/O; use ETW/WPR for attributable disk writes and GPU activity. Compare idle after warm-up, repeated panel open/close, fullscreen games, sleep/resume and extended eight-hour sessions. Verify no sustained memory growth, near-zero idle writes, no orphan processes, and no workers/network activity from disabled integrations. Target idle CPU below 0.5%; targets are not measured results. Check hardware monitoring against known tools; fan curves remain owned by FanControl.

No claim of complete bug freedom or hardware safety is made without runtime evidence.
