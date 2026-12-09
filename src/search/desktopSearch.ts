export type SearchCategory =
  | "all"
  | "apps"
  | "files"
  | "settings"
  | "actions"
  | "web";

export interface SearchableApp {
  name: string;
  path: string;
  executable?: string;
}

export interface SearchableFile {
  name: string;
  path: string;
  folder: string;
  isDir: boolean;
}

export interface DesktopSearchResult {
  id: string;
  category: Exclude<SearchCategory, "all">;
  title: string;
  subtitle: string;
  score: number;
  payload:
    | { kind: "app"; path: string; name: string }
    | { kind: "file"; path: string; isDir: boolean }
    | { kind: "win-setting"; uri: string }
    | { kind: "nectar-setting"; tab: string }
    | { kind: "action"; actionId: string }
    | { kind: "web"; url: string; query: string };
}

export interface StaticSettingEntry {
  id: string;
  title: string;
  subtitle: string;
  keywords: string[];
  payload:
    | { kind: "win-setting"; uri: string }
    | { kind: "nectar-setting"; tab: string };
}

export interface StaticActionEntry {
  id: string;
  title: string;
  subtitle: string;
  keywords: string[];
  actionId: string;
}

export const BUILTIN_SETTINGS_ENTRIES: StaticSettingEntry[] = [
  {
    id: "win-display",
    title: "Display Settings",
    subtitle: "Windows Settings",
    keywords: ["monitor", "resolution", "hdr", "scale", "refresh"],
    payload: { kind: "win-setting", uri: "ms-settings:display" },
  },
  {
    id: "win-sound",
    title: "Sound & Audio",
    subtitle: "Windows Settings",
    keywords: ["volume", "microphone", "speakers", "headphones"],
    payload: { kind: "win-setting", uri: "ms-settings:sound" },
  },
  {
    id: "win-bluetooth",
    title: "Bluetooth & Devices",
    subtitle: "Windows Settings",
    keywords: ["pair", "wireless", "mouse", "keyboard", "headset"],
    payload: { kind: "win-setting", uri: "ms-settings:bluetooth" },
  },
  {
    id: "win-wifi",
    title: "Wi-Fi & Network",
    subtitle: "Windows Settings",
    keywords: ["internet", "wlan", "network", "connection"],
    payload: { kind: "win-setting", uri: "ms-settings:network-wifi" },
  },
  {
    id: "win-update",
    title: "Windows Update",
    subtitle: "Windows Settings",
    keywords: ["updates", "patch", "security"],
    payload: { kind: "win-setting", uri: "ms-settings:windowsupdate" },
  },
  {
    id: "win-apps",
    title: "Installed Apps",
    subtitle: "Windows Settings",
    keywords: ["uninstall", "programs", "applications"],
    payload: { kind: "win-setting", uri: "ms-settings:appsfeatures" },
  },
  {
    id: "win-power",
    title: "Power & Battery",
    subtitle: "Windows Settings",
    keywords: ["sleep", "energy", "performance", "plan"],
    payload: { kind: "win-setting", uri: "ms-settings:powersleep" },
  },
  {
    id: "win-wallpaper",
    title: "Background & Wallpaper",
    subtitle: "Windows Settings",
    keywords: ["theme", "personalization", "desktop"],
    payload: {
      kind: "win-setting",
      uri: "ms-settings:personalization-background",
    },
  },
  {
    id: "win-notif",
    title: "Windows Notifications",
    subtitle: "Windows Settings",
    keywords: ["alerts", "banners", "focus", "dnd"],
    payload: { kind: "win-setting", uri: "ms-settings:notifications" },
  },
  {
    id: "nectar-appearance",
    title: "Nectar Appearance & Liquid Glass",
    subtitle: "Nectar Settings",
    keywords: ["theme", "glass", "amethyst", "liquid", "frosted"],
    payload: { kind: "nectar-setting", tab: "appearance" },
  },
  {
    id: "nectar-dock",
    title: "Nectar Dock & Taskbar",
    subtitle: "Nectar Settings",
    keywords: ["dock", "taskbar", "tray", "clock", "folders", "win key"],
    payload: { kind: "nectar-setting", tab: "dock" },
  },
  {
    id: "nectar-notch",
    title: "Nectar Island & Widgets",
    subtitle: "Nectar Settings",
    keywords: ["island", "notch", "widgets", "control center"],
    payload: { kind: "nectar-setting", tab: "notch" },
  },
  {
    id: "nectar-integrations",
    title: "Nectar Integrations",
    subtitle: "Nectar Settings",
    keywords: ["bluebubbles", "signalrgb", "fancontrol", "clipboard"],
    payload: { kind: "nectar-setting", tab: "integrations" },
  },
];

export const NECTAR_QUICK_ACTIONS: StaticActionEntry[] = [
  {
    id: "act-calendar",
    title: "Open Calendar & Agenda",
    subtitle: "Nectar Quick Action",
    keywords: ["calendar", "agenda", "events", "schedule"],
    actionId: "open-calendar",
  },
  {
    id: "act-notif",
    title: "Open Notification Center",
    subtitle: "Nectar Quick Action",
    keywords: ["notifications", "alerts", "inbox", "messages"],
    actionId: "open-notifications",
  },
  {
    id: "act-hardware",
    title: "Open Hardware Monitor",
    subtitle: "Nectar Quick Action",
    keywords: ["cpu", "gpu", "ram", "vram", "temps", "telemetry"],
    actionId: "open-hardware",
  },
  {
    id: "act-settings",
    title: "Open Nectar Settings",
    subtitle: "Nectar Quick Action",
    keywords: ["preferences", "config", "options"],
    actionId: "open-settings",
  },
  {
    id: "act-dnd",
    title: "Toggle Do Not Disturb",
    subtitle: "Nectar Quick Action",
    keywords: ["dnd", "quiet", "focus", "mute notifications"],
    actionId: "toggle-dnd",
  },
  {
    id: "act-desktop",
    title: "Show Desktop",
    subtitle: "Nectar Quick Action",
    keywords: ["minimize", "desktop", "clear"],
    actionId: "show-desktop",
  },
  {
    id: "act-native-search",
    title: "Open Native Windows Search",
    subtitle: "Windows Fallback (Win+S)",
    keywords: ["windows search", "start", "fallback", "native"],
    actionId: "native-windows-search",
  },
];

export function buildSearchUrl(raw: string): string | null {
  const trimmed = raw.trim();
  if (!trimmed) return null;
  const lower = trimmed.toLowerCase();
  if (lower.startsWith("gh:") && trimmed.length > 3) {
    return `https://github.com/search?q=${encodeURIComponent(trimmed.slice(3).trim())}`;
  }
  if (lower.startsWith("yt:") && trimmed.length > 3) {
    return `https://www.youtube.com/results?search_query=${encodeURIComponent(trimmed.slice(3).trim())}`;
  }
  if (lower.startsWith("mdn:") && trimmed.length > 4) {
    return `https://developer.mozilla.org/en-US/search?q=${encodeURIComponent(trimmed.slice(4).trim())}`;
  }
  if (lower.startsWith("w:") && trimmed.length > 2) {
    return `https://en.wikipedia.org/w/index.php?search=${encodeURIComponent(trimmed.slice(2).trim())}`;
  }
  return `https://www.google.com/search?q=${encodeURIComponent(trimmed)}`;
}

export function scoreMatch(
  query: string,
  target: string,
  keywords: string[] = [],
): number {
  const q = query.trim().toLowerCase();
  if (!q) return 0;
  const t = target.toLowerCase();
  if (t === q) return 100;
  if (t.startsWith(q)) return 88;
  const words = t.split(/[\s\-_./\\]+/);
  if (words.some((w) => w.startsWith(q))) return 76;
  if (t.includes(q)) return 62;
  for (const kw of keywords) {
    const k = kw.toLowerCase();
    if (k === q) return 72;
    if (k.startsWith(q)) return 60;
    if (k.includes(q)) return 46;
  }
  return 0;
}

export function rankDesktopResults(options: {
  query: string;
  category: SearchCategory;
  apps: SearchableApp[];
  files: SearchableFile[];
  limit?: number;
}): DesktopSearchResult[] {
  const { query, category, apps, files, limit = 10 } = options;
  const trimmed = query.trim();
  const results: DesktopSearchResult[] = [];

  if (!trimmed) {
    if (category === "all" || category === "actions") {
      for (const act of NECTAR_QUICK_ACTIONS.slice(0, 5)) {
        results.push({
          id: act.id,
          category: "actions",
          title: act.title,
          subtitle: act.subtitle,
          score: 50,
          payload: { kind: "action", actionId: act.actionId },
        });
      }
    }
    if (category === "settings") {
      for (const s of BUILTIN_SETTINGS_ENTRIES.slice(0, 6)) {
        results.push({
          id: s.id,
          category: "settings",
          title: s.title,
          subtitle: s.subtitle,
          score: 50,
          payload: s.payload,
        });
      }
    }
    return results.slice(0, limit);
  }

  if (category === "all" || category === "apps") {
    for (const app of apps) {
      const s = scoreMatch(
        trimmed,
        app.name,
        app.executable ? [app.executable] : [],
      );
      if (s > 0) {
        results.push({
          id: `app:${app.path}`,
          category: "apps",
          title: app.name,
          subtitle: app.executable || "Application",
          score: s + 8, // Slight preference for direct app launches
          payload: { kind: "app", path: app.path, name: app.name },
        });
      }
    }
  }

  if (category === "all" || category === "actions") {
    for (const act of NECTAR_QUICK_ACTIONS) {
      const s = scoreMatch(trimmed, act.title, act.keywords);
      if (s > 0) {
        results.push({
          id: act.id,
          category: "actions",
          title: act.title,
          subtitle: act.subtitle,
          score: s + 4,
          payload: { kind: "action", actionId: act.actionId },
        });
      }
    }
  }

  if (category === "all" || category === "settings") {
    for (const entry of BUILTIN_SETTINGS_ENTRIES) {
      const s = scoreMatch(trimmed, entry.title, entry.keywords);
      if (s > 0) {
        results.push({
          id: entry.id,
          category: "settings",
          title: entry.title,
          subtitle: entry.subtitle,
          score: s,
          payload: entry.payload,
        });
      }
    }
  }

  if (category === "all" || category === "files") {
    for (const f of files) {
      const s = scoreMatch(trimmed, f.name, [f.folder]);
      if (s > 0) {
        results.push({
          id: `file:${f.path}`,
          category: "files",
          title: f.name,
          subtitle: f.folder,
          score: s - 2,
          payload: { kind: "file", path: f.path, isDir: f.isDir },
        });
      }
    }
  }

  if (category === "all" || category === "web") {
    const url = buildSearchUrl(trimmed);
    if (url) {
      const lower = trimmed.toLowerCase();
      const isBang =
        lower.startsWith("gh:") ||
        lower.startsWith("yt:") ||
        lower.startsWith("mdn:") ||
        lower.startsWith("w:");
      results.push({
        id: `web:${trimmed}`,
        category: "web",
        title: isBang ? `Search ${trimmed}` : `Search web for "${trimmed}"`,
        subtitle: isBang ? "Web Bang" : "Google Search",
        score: isBang ? 95 : 25,
        payload: { kind: "web", url, query: trimmed },
      });
    }
  }

  results.sort((a, b) => b.score - a.score || a.title.localeCompare(b.title));
  return results.slice(0, limit);
}
