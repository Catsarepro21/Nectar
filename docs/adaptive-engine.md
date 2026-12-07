# Nectar Adaptive Engine

The current branch adds only a dependency-free classifier and transition predictor. It does not collect live data, write files, or control hardware. Default: disabled.

## Design

- Reuse foreground-app change events and existing hardware telemetry, with a coarse CPU/GPU/fullscreen/idle/media/time representation. Avoid new high-frequency polling, screenshots, window titles, browsing history, URLs, keystrokes, notifications and clipboard data.
- App categories are user-defined; browser-based work is ambiguous unless the user chooses a mode or explicitly configures an allowed site category via a separate permission-based local integration. No general browsing history capture.
- Begin with rules and a user-visible suggestion-only mode. Learn only from confirmed choices or explicit corrections. Keep bounded aggregate model weights in memory, no raw event history. Optional versioned local model persistence with validation, atomic saves only after actual changes, and reset/export controls.
- Use the classifier for current activity and transition counts for next-dashboard suggestions. Unknown or ambiguous context must abstain. Confidence scores are not calibrated probabilities; assess holdout accuracy before automation.
- Only allow user-approved named actions. Lighting and dashboard changes can be opted into individually. FanControl must retain ownership of curves and thermal protection; use only existing validated safe profiles, with temperature guard, hysteresis, dwell time and fail-safe defaults. Never predictively lower cooling, change voltages, or run arbitrary commands.
- Manual override wins until released. No actions while locked; no unexpected dashboard focus changes or repeated effects. Start with suggestion-only mode, then separate opt-ins.
- One shared controller for all monitors. Cancel workers on disable, suspend where appropriate, bound caches, and do not log per-sample events.

## Validation

- Unit tests for cold start, ambiguity, malformed context, bounded model state, and transition learning.
- On Windows, test CPU, private commit, handle counts and disk writes for the full process tree over idle, gaming, development and repeated switches. Target inference under 1ms and negligible idle CPU; measure rather than claim.
- Next work: runtime sampling adapter, Settings controls and feedback UI, verified SignalRGB/FanControl action adapters, dashboard integration, and bounded model persistence.
