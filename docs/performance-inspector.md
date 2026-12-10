# Nectar Performance Inspector

The built-in Performance Inspector (`Settings › Performance`) provides demand-driven telemetry for the complete Nectar process tree (`nectar.exe`, all `msedgewebview2.exe` child/descendant processes, and any helper children).

## Architecture & Invariants

- **Demand-driven sampling**: No background threads or timers run while the Performance tab is closed. Sampling runs only while the tab is mounted and visible (`setVisibleInterval`).
- **No working-set trimming**: The inspector opens child processes with minimal `PROCESS_QUERY_LIMITED_INFORMATION` rights and never calls `EmptyWorkingSet` or `SetProcessWorkingSetSize`. Leak detection operates exclusively on **Private Committed Memory** (`PROCESS_MEMORY_COUNTERS_EX.PrivateUsage`), while displaying Working Set alongside it for context.
- **PID-reuse safety**: Process deltas are keyed by `(PID, CreationTime)`, matching `scripts/Measure-Nectar.ps1`.
- **Bounded memory**: Historical charts use a fixed-size ring buffer (`MAX_HISTORY_SAMPLES = 120`), and optional benchmarking sessions are kept in memory with explicit clipboard JSON copy (zero automatic disk writes).

## Performance Profiles

| Profile | Inspector Cadence | Animation Tier | Glass Budget | Notes |
| --- | --- | --- | --- | --- |
| **Eco** | 4.0 s | Minimal | Light | Skips GPU NVML query during inspector sampling |
| **Balanced** | 2.5 s | Standard | Balanced | Default profile for low idle overhead |
| **Smooth** | 1.5 s | Fluid | Full | Faster chart cadence for high-refresh displays |
| **Adaptive** | 2.5 s | Adaptive | Adaptive | Pairs with fullscreen/gaming animation reduction |

## Measurement Limitations

1. **Observer effect**: Viewing the Performance Inspector keeps the Settings WebView2 window open, which adds its own WebView2 renderer process to the tree. For unbiased long-term idle validation (e.g., 8-hour private memory soak), run `scripts/Measure-Nectar.ps1` or `scripts/benchmark-windows.ps1` from an external PowerShell window while Settings is closed.
2. **I/O counters**: Windows `GetProcessIoCounters` (`ReadTransferCount` / `WriteTransferCount`) counts all process I/O transfers, including pipes, sockets, and IPC—not exclusively physical disk writes. Use ETW / Windows Performance Recorder (WPR) for definitive disk-only write attribution.
3. **GPU utilization**: When an NVIDIA GPU with `nvml.dll` is present, GPU utilization and VRAM reflect **system-wide** NVML readings (`gpuScope: "system-nvml"`), not per-PID D3D engine counters. On non-NVIDIA GPUs without NVML, GPU utilization is reported as `N/A`.
4. **Short-lived children**: Processes that spawn and exit between two sample intervals are not captured in CPU or I/O deltas, making tree totals lower bounds during heavy process churn.
