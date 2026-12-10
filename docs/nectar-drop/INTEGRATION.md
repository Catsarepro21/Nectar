# Nectar Drop — Integration Guide

Because `gemini-drop` was developed in parallel with other Nectar sessions, **no shared files were modified** (`App.tsx`, `Dock.tsx`, `surfaces.css`, `Settings.tsx`, `main.rs`, `main_windows.rs`, `Cargo.toml`, `package.json`, or CI workflows).

Apply the minimal patches below during branch integration to wire Nectar Drop into Nectar.

---

## 1. Rust Backend Integration

### `src-tauri/src/main.rs`
Add the module declaration under shared modules:
```rust
mod nectar_drop;
```

### `src-tauri/src/main_windows.rs` (and `src-tauri/src/linux/app.rs` if enabling on Linux)
1. Register managed state during Tauri builder setup (starts strictly **disabled** — zero sockets, zero threads, zero disk writes):
```rust
let trusted_path = app_data_dir.map(|d| d.join("nectar-drop-trusted.json"));
builder = builder.manage(crate::nectar_drop::NectarDropState::new(trusted_path));
```

2. Add the Nectar Drop commands to `tauri::generate_handler![...]`:
```rust
crate::nectar_drop::nectar_drop_status,
crate::nectar_drop::nectar_drop_enable,
crate::nectar_drop::nectar_drop_disable,
crate::nectar_drop::nectar_drop_start_discovery,
crate::nectar_drop::nectar_drop_stop_discovery,
crate::nectar_drop::nectar_drop_get_peers,
crate::nectar_drop::nectar_drop_send_files,
crate::nectar_drop::nectar_drop_respond_incoming,
crate::nectar_drop::nectar_drop_cancel_transfer,
crate::nectar_drop::nectar_drop_list_trusted,
crate::nectar_drop::nectar_drop_trust_device,
crate::nectar_drop::nectar_drop_untrust_device,
crate::nectar_drop::nectar_drop_set_config,
```

3. On clean app exit, call `state.disable(None)` to ensure any active transfer cancels cleanly and all sockets close immediately.

---

## 2. Frontend & Dynamic Island Integration

### Mounting the Full Panel
```tsx
import { NectarDropPanel } from "./nectar-drop";

<NectarDropPanel onClose={() => setActivePanel(null)} />
```

### Mounting Reusable Dynamic Island Transfer Widgets (`src/App.tsx`)
```tsx
import {
  DynamicIslandTransferCompact,
  DynamicIslandTransferExpanded,
  useNectarDrop,
} from "./nectar-drop";
import "./nectar-drop/nectarDrop.css";

const { dynamicIslandState, cancelSession, respondToIncoming } = useNectarDrop({
  stopDiscoveryOnUnmount: false,
});

// Collapsed Dynamic Island pill:
{dynamicIslandState && (
  <DynamicIslandTransferCompact
    transfer={dynamicIslandState}
    onExpand={() => openNotchPanel("drop")}
  />
)}

// Expanded Dynamic Island card:
{dynamicIslandState && (
  <DynamicIslandTransferExpanded
    transfer={dynamicIslandState}
    onCancel={(id) => void cancelSession(id)}
    onAccept={() => void respondToIncoming({ accepted: true })}
    onDecline={() => void respondToIncoming({ accepted: false })}
    onOpenPanel={() => openNotchPanel("drop")}
  />
)}
```

---

## 3. Windows 11 Firewall & Network Notes

- LocalSend v2.2 uses **UDP port `53317`** (multicast group `224.0.0.167`) for discovery and **TCP port `53317`** for file transfers.
- Because Nectar Drop stays disabled until explicitly enabled, Windows Defender Firewall will not prompt on app launch — only when the user first enables Nectar Drop.
- Ensure the Windows network profile is set to **Private** so inbound LAN discovery and transfers are permitted.
