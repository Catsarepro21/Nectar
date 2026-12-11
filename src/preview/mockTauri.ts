// Browser-based Tauri v2 mock layer for Nectar UI preview harness & Playwright visual QA.
// Provides realistic desktop state across Notch, Dock, Settings, Calendar, Overlays,
// Hardware Monitor, Notifications, Nectar Drop, Adaptive Intelligence, and Performance Inspector.

function svgDataUrl(svg: string): string {
  return `data:image/svg+xml;charset=utf-8,${encodeURIComponent(svg.trim())}`;
}

function appIcon(bg1: string, bg2: string, inner: string): string {
  return svgDataUrl(`
    <svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 64 64">
      <defs>
        <linearGradient id="g" x1="0" y1="0" x2="1" y2="1">
          <stop offset="0%" stop-color="${bg1}"/>
          <stop offset="100%" stop-color="${bg2}"/>
        </linearGradient>
      </defs>
      <rect x="2" y="2" width="60" height="60" rx="15" fill="url(#g)"/>
      <rect x="2.5" y="2.5" width="59" height="59" rx="14.5" fill="none" stroke="rgba(255,255,255,0.28)" stroke-width="1"/>
      ${inner}
    </svg>
  `);
}

export const MOCK_ALBUM_ART = svgDataUrl(`
  <svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 240 240">
    <defs>
      <linearGradient id="sky" x1="0" y1="0" x2="1" y2="1">
        <stop offset="0%" stop-color="#0f172a"/>
        <stop offset="50%" stop-color="#312e81"/>
        <stop offset="100%" stop-color="#be185d"/>
      </linearGradient>
      <radialGradient id="sun" cx="65%" cy="38%" r="42%">
        <stop offset="0%" stop-color="#fde68a" stop-opacity="0.95"/>
        <stop offset="45%" stop-color="#f472b6" stop-opacity="0.55"/>
        <stop offset="100%" stop-color="#312e81" stop-opacity="0"/>
      </radialGradient>
    </defs>
    <rect width="240" height="240" fill="url(#sky)"/>
    <circle cx="156" cy="92" r="76" fill="url(#sun)"/>
    <path d="M0 172 Q60 132 120 156 T240 144 L240 240 L0 240 Z" fill="rgba(15,23,42,0.72)"/>
    <path d="M0 198 Q80 168 160 190 T240 182 L240 240 L0 240 Z" fill="rgba(9,13,26,0.88)"/>
  </svg>
`);

export const MOCK_APPS = [
  {
    name: "Explorer",
    path: "C:\\Windows\\explorer.exe",
    executable: "explorer.exe",
    icon: appIcon("#38bdf8", "#0284c7", '<rect x="15" y="21" width="34" height="24" rx="5" fill="#fff" opacity="0.95"/><path d="M15 26h14l4-5h-13a5 5 0 0 0-5 5z" fill="#e0f2fe"/>'),
    is_running: true,
    is_pinned: true,
    hwnd: 1001,
    all_hwnds: [[1001, "Projects — File Explorer"]],
  },
  {
    name: "Chrome",
    path: "C:\\Program Files\\Google\\Chrome\\Application\\chrome.exe",
    executable: "chrome.exe",
    icon: appIcon("#3b82f6", "#1d4ed8", '<circle cx="32" cy="32" r="15" fill="#fff" opacity="0.92"/><circle cx="32" cy="32" r="7" fill="#2563eb"/>'),
    is_running: true,
    is_pinned: true,
    hwnd: 1002,
    all_hwnds: [[1002, "Nectar — GitHub"], [1003, "Google Stitch"]],
  },
  {
    name: "VS Code",
    path: "C:\\Users\\Rehan\\AppData\\Local\\Programs\\Microsoft VS Code\\Code.exe",
    executable: "Code.exe",
    icon: appIcon("#0ea5e9", "#0369a1", '<path d="M43 16l-18 16 18 16 6-3V19l-6-3zM21 25l-6 7 6 7 4-3-4-4 4-4-4-3z" fill="#fff"/>'),
    is_running: true,
    is_pinned: true,
    hwnd: 1004,
    all_hwnds: [[1004, "App.tsx — Nectar"]],
  },
  {
    name: "Terminal",
    path: "C:\\Program Files\\WindowsApps\\Microsoft.WindowsTerminal\\wt.exe",
    executable: "wt.exe",
    icon: appIcon("#1e293b", "#0f172a", '<path d="M19 24l9 8-9 8" stroke="#38bdf8" stroke-width="4" stroke-linecap="round" stroke-linejoin="round" fill="none"/><line x1="32" y1="40" x2="45" y2="40" stroke="#e2e8f0" stroke-width="4" stroke-linecap="round"/>'),
    is_running: true,
    is_pinned: true,
    hwnd: 1005,
    all_hwnds: [[1005, "PowerShell — Nectar"]],
  },
  {
    name: "Spotify",
    path: "C:\\Users\\Rehan\\AppData\\Roaming\\Spotify\\Spotify.exe",
    executable: "Spotify.exe",
    icon: appIcon("#22c55e", "#15803d", '<path d="M20 26c8-3 18-2 25 2M22 34c6-2 14-1 20 2M24 41c5-1.5 11-1 16 1.5" stroke="#fff" stroke-width="3.4" stroke-linecap="round" fill="none"/>'),
    is_running: true,
    is_pinned: true,
    hwnd: 1006,
    all_hwnds: [[1006, "Midnight City — M83"]],
  },
  {
    name: "Discord",
    path: "C:\\Users\\Rehan\\AppData\\Local\\Discord\\Discord.exe",
    executable: "Discord.exe",
    icon: appIcon("#6366f1", "#4338ca", '<rect x="17" y="21" width="30" height="22" rx="8" fill="#fff" opacity="0.95"/><circle cx="26" cy="32" r="3" fill="#4338ca"/><circle cx="38" cy="32" r="3" fill="#4338ca"/>'),
    is_running: true,
    is_pinned: true,
    hwnd: 1007,
    all_hwnds: [[1007, "#general — Valence Robotics"]],
  },
  {
    name: "Figma",
    path: "C:\\Users\\Rehan\\AppData\\Local\\Figma\\Figma.exe",
    executable: "Figma.exe",
    icon: appIcon("#27272a", "#18181b", '<circle cx="27" cy="22" r="6" fill="#f43f5e"/><circle cx="37" cy="22" r="6" fill="#fb923c"/><circle cx="27" cy="32" r="6" fill="#a855f7"/><circle cx="37" cy="32" r="6" fill="#38bdf8"/><circle cx="27" cy="42" r="6" fill="#22c55e"/>'),
    is_running: false,
    is_pinned: true,
  },
  {
    name: "Obsidian",
    path: "C:\\Users\\Rehan\\AppData\\Local\\Obsidian\\Obsidian.exe",
    executable: "Obsidian.exe",
    icon: appIcon("#7c3aed", "#4c1d95", '<polygon points="32,14 46,28 38,49 22,45 18,26" fill="#ddd6fe" opacity="0.95"/>'),
    is_running: false,
    is_pinned: true,
  },
];

const MOCK_SETTINGS: Record<string, string> = {
  "nectar-theme-style": "liquid",
  "nectar-theme-mode": "dark",
  "nectar-theme-preset": "DeepAbyssal",
  "nectar-theme-color": "#0b1c24",
  "nectar-theme-accent": "#18b8c0",
  "nectar-theme-opacity": "0.78",
  "nectar-notch-enabled": "true",
  "nectar-notch-mode": "always",
  "nectar-notch-tabs": "true",
  "nectar-dock-enabled": "true",
  "nectar-dock-mode": "always",
  "nectar-dock-floating": "true",
  "nectar-dock-magnify": "true",
  "nectar-dock-size": "48",
  "nectar-dock-clock": "true",
  "nectar-dock-notif-btn": "true",
  "nectar-weather-enabled": "true",
  "nectar-weather-city": "Morrisville, NC",
  "nectar-weather-unit": "F",
  "nectar-music-layout": "compact",
  "nectar-media-enabled": "true",
  "nectar-calendar-enabled": "true",
  "nectar-shelf-enabled": "true",
  "nectar-clipboard-enabled": "true",
  "nectar-clipboard-persist": "true",
  "nectar-search-enabled": "true",
  "nectar-notifications-enabled": "true",
  "nectar-hardware-enabled": "true",
  "nectar-integrations-enabled": "true",
  "nectar-drop-enabled": "true",
  "nectar-tour-seen": "1",
  "nectar-splash-seen": "1",
  "nectar-adaptive-enabled": "true",
  "nectar-int-win-notif-enabled": "true",
  "nectar-int-hardware-enabled": "true",
  "nectar-int-search-enabled": "true",
  "nectar-int-signalrgb-enabled": "true",
  "nectar-int-gmail-enabled": "true",
  "nectar-int-bluebubbles-enabled": "true",
  "nectar-int-bluebubbles-url": "http://127.0.0.1:1234",
  "nectar-custom-icons": "{}",
  "nectar-dock-names": "{}",
  "nectar-dock-hidden-apps": "[]",
  "nectar-dock-folders": "[]",
};

const listeners = new Map<string, Set<number>>();
const callbacks = new Map<number, (payload: unknown) => void>();
let nextCbId = 1;

export function emitMockEvent(event: string, payload: unknown): void {
  const ids = listeners.get(event);
  if (!ids) return;
  for (const id of ids) {
    const cb = callbacks.get(id);
    if (cb) {
      try {
        cb({ event, id, payload });
      } catch {
        // ignore listener errors in preview
      }
    }
  }
}

const MOCK_ORBIT_PREVIEW = svgDataUrl(`
  <svg xmlns="http://www.w3.org/2000/svg" width="320" height="190" viewBox="0 0 320 190">
    <rect width="320" height="190" rx="10" fill="#091720"/>
    <rect width="320" height="24" rx="10" fill="#102532"/>
    <circle cx="16" cy="12" r="4" fill="#f43f5e"/><circle cx="30" cy="12" r="4" fill="#f59e0b"/><circle cx="44" cy="12" r="4" fill="#10b981"/>
    <text x="64" y="16" font-family="Segoe UI, sans-serif" font-size="10" fill="#94b8c8">App.tsx — Nectar</text>
    <rect x="12" y="34" width="66" height="142" rx="6" fill="#0d1e29"/>
    <rect x="20" y="46" width="46" height="6" rx="3" fill="#18b8c0" opacity="0.7"/>
    <rect x="20" y="60" width="38" height="5" rx="2.5" fill="#476678"/>
    <rect x="20" y="72" width="50" height="5" rx="2.5" fill="#476678"/>
    <rect x="88" y="34" width="220" height="142" rx="6" fill="#0b1b26"/>
    <rect x="100" y="48" width="140" height="7" rx="3.5" fill="#50d9e1"/>
    <rect x="112" y="64" width="170" height="6" rx="3" fill="#38bdf8" opacity="0.75"/>
    <rect x="112" y="78" width="150" height="6" rx="3" fill="#94a3b8" opacity="0.65"/>
    <rect x="100" y="96" width="180" height="6" rx="3" fill="#2dd4bf" opacity="0.8"/>
    <rect x="112" y="110" width="130" height="6" rx="3" fill="#cbd5e1" opacity="0.55"/>
    <rect x="100" y="128" width="160" height="6" rx="3" fill="#50d9e1" opacity="0.65"/>
  </svg>
`);

export function installTauriMock(options: { surface?: string; mode?: string; theme?: "dark" | "light" } = {}): void {
  const win = window as unknown as Record<string, unknown>;

  // Seed localStorage with clean defaults if empty
  for (const [k, v] of Object.entries(MOCK_SETTINGS)) {
    if (localStorage.getItem(k) === null) {
      localStorage.setItem(k, v);
    }
  }
  if (options.theme === "light") {
    localStorage.setItem("nectar-theme-mode", "light");
    localStorage.setItem("nectar-theme-style", "liquid");
    localStorage.setItem("nectar-theme-accent", "#0e9aa3");
    localStorage.setItem("nectar-theme-opacity", "0.74");
  } else if (options.theme === "dark") {
    localStorage.setItem("nectar-theme-mode", "dark");
    localStorage.setItem("nectar-theme-style", "liquid");
    localStorage.setItem("nectar-theme-accent", "#18b8c0");
    localStorage.setItem("nectar-theme-opacity", "0.78");
  }
  if (localStorage.getItem("nectar-clipboard-enabled") === null) {
    localStorage.setItem("nectar-clipboard-enabled", "true");
  }
  if (localStorage.getItem("nectar-clipboard-items") === null) {
    localStorage.setItem("nectar-clipboard-enabled", "true");
    localStorage.setItem("nectar-clipboard-persist", "true");
    localStorage.setItem("nectar-shelf-persist", "true");
    localStorage.setItem("nectar-clipboard-items", JSON.stringify([
      { id: "clip-1", text: "https://github.com/Catsarepro21/Nectar", pinned: false, createdAt: Date.now() - 480000 },
      { id: "clip-2", text: "#18B8C0 — Aqua Sea-Glass", pinned: false, createdAt: Date.now() - 1320000 },
      { id: "clip-3", text: "Meeting notes: Dynamic Fluid Ribbon dock curve", pinned: false, createdAt: Date.now() - 3600000 },
    ]));
  }
  if (localStorage.getItem("nectar-shelf-items") === null) {
    localStorage.setItem("nectar-shelf-items", JSON.stringify([
      { id: "shelf-1", name: "asset_01.png", path: "C:\\Users\\Rehan\\Pictures\\asset_01.png", size: 1240000 },
      { id: "shelf-2", name: "nectar_ui_spec_v3.pdf", path: "C:\\Users\\Rehan\\Documents\\nectar_ui_spec_v3.pdf", size: 2480000 },
    ]));
  }

  // Seed local calendar events for realistic Calendar view
  const today = new Date();
  const isoDate = (offsetDays: number) => {
    const d = new Date(today);
    d.setDate(d.getDate() + offsetDays);
    return d.toISOString().slice(0, 10);
  };
  if (!localStorage.getItem("nectar-local-events")) {
    localStorage.setItem(
      "nectar-local-events",
      JSON.stringify([
        {
          id: "evt-1",
          title: "Valence Robotics Software Sync",
          date: isoDate(0),
          startTime: "16:30",
          endTime: "17:30",
          color: "#38bdf8",
          notes: "Review autonomous path planner telemetry",
        },
        {
          id: "evt-2",
          title: "Duke Ignite Makers — Water Sensor Demo",
          date: isoDate(0),
          startTime: "18:00",
          endTime: "19:00",
          color: "#a78bfa",
          notes: "Gross Hall Lab B — turbidity calibration",
        },
        {
          id: "evt-3",
          title: "Nectar 2.0 Design Review",
          date: isoDate(1),
          startTime: "14:00",
          endTime: "15:00",
          color: "#34d399",
          notes: "Liquid Glass typography & dock spacing QA",
        },
      ])
    );
  }

  // Seed shelf items
  if (!localStorage.getItem("nectar-shelf-items")) {
    localStorage.setItem(
      "nectar-shelf-items",
      JSON.stringify([
        {
          id: "sh-1",
          name: "Nectar-Design-Spec.pdf",
          path: "C:\\Users\\Rehan\\Documents\\Nectar-Design-Spec.pdf",
          kind: "file",
          size: 2480120,
          addedAt: Date.now() - 1800_000,
        },
        {
          id: "sh-2",
          name: "Tahoe-Liquid-Glass.png",
          path: "C:\\Users\\Rehan\\Pictures\\Tahoe-Liquid-Glass.png",
          kind: "image",
          size: 1840320,
          addedAt: Date.now() - 600_000,
        },
      ])
    );
  }

  // Seed clipboard history
  if (!localStorage.getItem("nectar-clipboard-history")) {
    localStorage.setItem(
      "nectar-clipboard-history",
      JSON.stringify([
        {
          id: "cb-1",
          text: "bun run tauri build --no-bundle -- --locked",
          timestamp: Date.now() - 120_000,
          pinned: true,
        },
        {
          id: "cb-2",
          text: "https://github.com/Catsarepro21/Nectar/tree/nectar-premium-ui",
          timestamp: Date.now() - 480_000,
          pinned: false,
        },
        {
          id: "cb-3",
          text: "backdrop-filter: blur(28px) saturate(180%);",
          timestamp: Date.now() - 1200_000,
          pinned: false,
        },
        {
          id: "cb-4",
          text: "Meeting notes: Verify Playwright CI screenshot artifacts before release.",
          timestamp: Date.now() - 2400_000,
          pinned: false,
        },
      ])
    );
  }

  const label = options.surface === "dock" ? "dock" : options.surface === "settings" ? "settings" : options.surface === "calendar" ? "calendar" : options.surface === "overlay" ? "overlay" : "main";

  win.__TAURI_EVENT_PLUGIN_INTERNALS__ = { unregisterListener() {} };

  win.__TAURI_INTERNALS__ = {
    metadata: {
      currentWindow: { label },
      currentWebview: { label, windowLabel: label },
      windows: [{ label: "main" }, { label: "dock" }, { label: "settings" }, { label: "calendar" }, { label: "overlay" }],
    },
    transformCallback(cb: (payload: unknown) => void) {
      const id = nextCbId++;
      callbacks.set(id, cb);
      return id;
    },
    unregisterCallback(id: number) {
      callbacks.delete(id);
    },
    convertFileSrc(path: string) {
      return path;
    },
    async invoke(cmd: string, args: Record<string, unknown> = {}) {
      // Tauri event plugin
      if (cmd === "plugin:event|listen") {
        const event = String(args.event || "");
        const handler = Number(args.handler || 0);
        if (!listeners.has(event)) listeners.set(event, new Set());
        listeners.get(event)!.add(handler);
        return handler;
      }
      if (cmd === "plugin:event|unlisten") {
        const event = String(args.event || "");
        const eventId = Number(args.eventId || 0);
        listeners.get(event)?.delete(eventId);
        return null;
      }
      if (cmd === "plugin:event|emit") {
        emitMockEvent(String(args.event || ""), args.payload);
        return null;
      }
      if (cmd.startsWith("plugin:window|") || cmd.startsWith("plugin:webview|")) {
        if (cmd.endsWith("is_visible")) return true;
        if (cmd.endsWith("is_focused")) return true;
        if (cmd.endsWith("scale_factor")) return 1;
        if (cmd.endsWith("inner_size") || cmd.endsWith("outer_size")) return { width: 1280, height: 800 };
        if (cmd.endsWith("outer_position")) return { x: 0, y: 0 };
        return null;
      }

      switch (cmd) {
        case "is_splash_finished":
          return true;
        case "load_settings": {
          const out: Record<string, string> = { ...MOCK_SETTINGS };
          for (let i = 0; i < localStorage.length; i++) {
            const k = localStorage.key(i);
            if (k && k.startsWith("nectar-")) out[k] = localStorage.getItem(k) || "";
          }
          return out;
        }
        case "save_setting": {
          if (typeof args.key === "string" && typeof args.value === "string") {
            localStorage.setItem(args.key, args.value);
          }
          return null;
        }
        case "get_system_accent_color":
          return "#60a5fa";
        case "get_wallpaper_backdrop":
          return null;
        case "is_backdrop_covered":
          return false;
        case "get_monitors":
          return [{ name: "Display 1 (Primary)", width: 2560, height: 1440, scale_factor: 1.5, is_primary: true, x: 0, y: 0 }];
        case "get_notch_mode_for_window":
          return "always";
        case "get_dock_mode_for_window":
          return "always";
        case "get_media_info":
          return {
            title: "Midnight City",
            artist: "M83 · Hurry Up, We're Dreaming",
            is_playing: true,
            has_media: true,
            artwork: [MOCK_ALBUM_ART],
            position_ms: 102_000,
            duration_ms: 243_000,
            seek_enabled: true,
            position_updated_at: Date.now(),
          };
        case "get_app_media_sessions":
          return [
            {
              id: "spotify",
              app_id: "Spotify.exe",
              app_name: "Spotify",
              title: "Midnight City",
              artist: "M83",
              is_playing: true,
              is_active: true,
            },
          ];
        case "get_system_metrics":
          return {
            cpu: 18,
            ram: 42,
            disk_free_gb: 518,
            net_up: 142000,
            net_down: 2840000,
          };
        case "get_hardware_telemetry":
          return {
            cpu_percent: 18.4,
            cpu_temp_c: 54,
            ram_percent: 42.1,
            ram_used_mb: 13800,
            ram_total_mb: 32768,
            gpu_name: "RTX 4070 Super",
            gpu_percent: 26.2,
            gpu_temp_c: 49,
            gpu_power_w: 64,
            vram_used_mb: 3420,
            vram_total_mb: 12288,
            disk_free_gb: 518,
            net_up_bps: 142000,
            net_down_bps: 2840000,
          };
        case "get_wifi_status":
          return { enabled: true, connected: true, ssid: "Studio 5G", signal: 92 };
        case "wifi_scan":
          return [
            { ssid: "Studio 5G", signal: 92, secured: true, connected: true },
            { ssid: "Workshop-IoT", signal: 74, secured: true, connected: false },
          ];
        case "get_lan_status":
          return { connected: false, name: "Ethernet" };
        case "get_bluetooth_state":
          return true;
        case "bluetooth_devices":
          return [
            { name: "AirPods Pro", address: "AA:BB:CC:11:22:33", connected: true, battery: 88, kind: "audio" },
            { name: "Keychron Q1 Pro", address: "AA:BB:CC:44:55:66", connected: true, battery: 74, kind: "keyboard" },
          ];
        case "get_volume_state":
          return { volume: 0.68, muted: false };
        case "get_brightness":
          return 82;
        case "has_battery":
          return true;
        case "get_battery_saver_state":
          return false;
        case "get_audio_devices":
          return [
            { id: "dev-1", name: "AirPods Pro Stereo", is_default: true, device_type: "headphones" },
            { id: "dev-2", name: "Studio Display Speakers", is_default: false, device_type: "speaker" },
          ];
        case "get_audio_sessions":
          return [
            { pid: 1006, name: "Spotify", volume: 80, muted: false },
            { pid: 1002, name: "Google Chrome", volume: 65, muted: false },
            { pid: 1007, name: "Discord", volume: 90, muted: false },
          ];
        case "list_power_plans":
          return [
            { guid: "balanced", name: "Balanced", active: true },
            { guid: "high-perf", name: "High Performance", active: false },
            { guid: "eco", name: "Power Saver", active: false },
          ];
        case "list_fancontrol_profiles":
          return { available: true, active: "Quiet Studio", profiles: ["Quiet Studio", "Balanced", "Performance"] };
        case "orbit_entries": {
          const running = MOCK_APPS.filter((a) => a.is_running || a.is_pinned).slice(0, 8);
          return {
            rows: running.map((a, idx) => ({
              hwnd: a.hwnd ?? 2000 + idx,
              name: a.name,
              title: a.all_hwnds?.[0]?.[1] ?? a.name,
              path: a.path,
              icon: a.icon,
              focused_at: Date.now() - idx * 10000,
              current: idx === 0,
            })),
            selection: { index: 0, revision: 1 },
          };
        }
        case "orbit_ready":
          return { index: 0, revision: 1 };
        case "orbit_preview":
          return MOCK_ORBIT_PREVIEW;
        case "orbit_close":
        case "orbit_select":
          return null;
        case "get_active_windows":
          return MOCK_APPS.filter((a) => a.is_running);
        case "load_pinned_apps":
          return MOCK_APPS.filter((a) => a.is_pinned);
        case "get_installed_apps":
          return MOCK_APPS;
        case "get_attention_windows":
          return [1007];
        case "get_custom_icons":
          return {};
        case "get_app_icon": {
          const p = String(args.path || "").toLowerCase();
          const found = MOCK_APPS.find((a) => a.path.toLowerCase() === p);
          return found?.icon || null;
        }
        case "get_notification_access_status":
          return { status: "allowed", granted: true, supported: true, enabled: true };
        case "get_ping_ms":
          return 12;
        case "get_drives":
          return [
            { letter: "C:", label: "Windows NVMe", free_gb: 518, total_gb: 1000 },
            { letter: "D:", label: "Projects SSD", free_gb: 1240, total_gb: 2000 },
          ];
        case "get_autostart":
          return true;
        case "get_hitbox_logging":
          return false;
        case "check_for_updates":
          return { available: false, version: "1.11.7" };
        case "get_update_state":
          return { current_version: "1.11.7", available: false, latest_version: "1.11.7", status: "up_to_date" };
        case "get_diagnostics":
          return {
            version: "1.11.7",
            os: "Windows 11 24H2 (26100)",
            webview2: "131.0.2903.86",
            monitors: 1,
            uptime_seconds: 14820,
          };
        case "sample_nectar_performance":
          return {
            timestamp_ms: Date.now(),
            cpu_percent: 0.9,
            private_mb: 58.4,
            working_set_mb: 94.2,
            gpu_percent: 0.4,
            handles: 412,
            threads: 28,
            io_kbps: 12,
            profile: "Balanced",
            processes: [
              { pid: 4012, name: "nectar.exe", role: "Core", cpu_percent: 0.3, private_mb: 16.2, working_set_mb: 28.4 },
              { pid: 4088, name: "msedgewebview2.exe", role: "Notch", cpu_percent: 0.4, private_mb: 24.8, working_set_mb: 39.6 },
              { pid: 4110, name: "msedgewebview2.exe", role: "Dock", cpu_percent: 0.2, private_mb: 17.4, working_set_mb: 26.2 },
            ],
          };
        case "get_adaptive_state":
          return {
            enabled: true,
            suggestion_only: true,
            current_activity: "coding",
            confidence: 0.91,
            foreground_app: "Code.exe",
            suggested_panel: "hardware",
            suggested_signalrgb: "Focus Cyan",
            overrides_count: 14,
            persistence_enabled: true,
          };
        case "evaluate_adaptive_context":
          return {
            activity: "coding",
            confidence: 0.91,
            suggestion: "Switch to Hardware Monitor while compiling?",
            target_panel: "hardware",
          };
        case "signalrgb_status":
          return { enabled: true, installed: true, running: true, active_effect: "Aurora Borealis" };
        case "gmail_status":
          return { connected: true, email: "rehanhabbu@gmail.com", unread_count: 2 };
        case "gmail_recent_messages":
          return [
            { id: "gm-1", from: "GitHub Actions", subject: "Nectar Windows build succeeded", snippet: "All 42 Rust & frontend tests passed on nectar-premium-ui.", date: "4m ago", unread: true },
            { id: "gm-2", from: "Duke Ignite Makers", subject: "Lab B Demo Schedule", snippet: "Bring your ESP32 sensor rig by 5:50 PM.", date: "38m ago", unread: true },
          ];
        case "bluebubbles_ping":
          return { ok: true, latency_ms: 18 };
        case "bluebubbles_recent_chats":
          return [
            { guid: "bb-1", display_name: "Rohan", last_message: "Calibration looks super clean on the new sensor!", date: Date.now() - 300_000, unread: 1 },
            { guid: "bb-2", display_name: "Valence Software", last_message: "Pushed the swerve telemetry patch.", date: Date.now() - 1800_000, unread: 0 },
          ];
        case "companion_snapshot": {
          const dropState = new URLSearchParams(window.location.search).get("dropState");
          if (dropState === "sending") {
            return {
              state: "ready",
              looking: true,
              devices: [
                { id: "peer-1", name: "Rehan's iPhone 16 Pro", model: "iPhone", protocol: "airdrop", busy: true, state: "Sending", progress: 0.68 },
                { id: "peer-2", name: "MacBook Air Server", model: "MacBook", protocol: "airdrop", busy: false, state: "Ready", progress: 0 },
              ],
              pendingIncomingCount: 0,
              sendToSupported: true,
              sendFilesSupported: true,
            };
          }
          if (dropState === "incoming") {
            return {
              state: "ready",
              looking: true,
              devices: [
                { id: "peer-1", name: "Rehan's iPhone 16 Pro", model: "iPhone", protocol: "airdrop", busy: false, state: "Ready", progress: 0 },
                { id: "peer-2", name: "MacBook Air Server", model: "MacBook", protocol: "airdrop", busy: false, state: "Ready", progress: 0 },
              ],
              pendingIncomingCount: 1,
              sendToSupported: true,
              sendFilesSupported: true,
            };
          }
          return {
            state: "ready",
            looking: true,
            devices: [
              { id: "peer-1", name: "Rehan's iPhone 16 Pro", model: "iPhone", protocol: "airdrop", busy: false, state: "Ready", progress: 0 },
              { id: "peer-2", name: "MacBook Air Server", model: "MacBook", protocol: "airdrop", busy: false, state: "Ready", progress: 0 },
            ],
            pendingIncomingCount: 0,
            sendToSupported: true,
            sendFilesSupported: true,
          };
        }
        case "todo_list":
          return [
            { id: "t-1", text: "Finalize Liquid Glass dock proportions", done: true, due: null, createdAt: Date.now() - 7200_000 },
            { id: "t-2", text: "Verify Playwright screenshot workflow on CI", done: false, due: Date.now() + 86400_000, createdAt: Date.now() - 3600_000 },
            { id: "t-3", text: "Export Windows Nectar-Dev.exe artifact", done: false, due: Date.now() + 172800_000, createdAt: Date.now() - 1800_000 },
          ];
        case "caldav_get_cache": {
          const base = new Date();
          base.setHours(0, 0, 0, 0);
          const t0 = Math.floor(base.getTime() / 1000);
          return {
            connected: true,
            syncedAt: Date.now(),
            account: null,
            links: [],
            calendars: [
              { name: "Personal", color: "#38bdf8" },
              { name: "Robotics", color: "#a78bfa" },
            ],
            events: [
              { uid: "ev-1", calendar: "Robotics", color: "#a78bfa", title: "Valence Robotics Software Sync", location: "Duke Foundry", allDay: false, start: t0 + 16 * 3600 + 1800, end: t0 + 17 * 3600 + 1800 },
              { uid: "ev-2", calendar: "Personal", color: "#38bdf8", title: "Duke Ignite Makers — Sensor Demo", location: "Gross Hall Lab B", allDay: false, start: t0 + 18 * 3600, end: t0 + 19 * 3600 },
              { uid: "ev-3", calendar: "Personal", color: "#34d399", title: "Nectar Liquid Glass Design Review", location: "Studio", allDay: false, start: t0 + 86400 + 14 * 3600, end: t0 + 86400 + 15 * 3600 },
            ],
          };
        }
        case "search_local_files":
          return [
            { name: "App.tsx", path: "C:\\Projects\\Nectar\\src\\App.tsx", kind: "file" },
            { name: "Dock.tsx", path: "C:\\Projects\\Nectar\\src\\Dock.tsx", kind: "file" },
            { name: "DESIGN.md", path: "C:\\Projects\\Nectar\\DESIGN.md", kind: "file" },
          ];
        default:
          return null;
      }
    },
  };
}
