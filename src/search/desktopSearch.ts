export type SearchCategory =
  | "all"
  | "apps"
  | "files"
  | "windows"
  | "clipboard"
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

export interface SearchableWindow {
  hwnd: number;
  title: string;
  appName: string;
  executable?: string;
  path?: string;
}

export interface SearchableClipboardItem {
  id: string;
  kind?: "text" | "image" | "files";
  text: string;
  pinned?: boolean;
  createdAt?: number;
  imageDataUrl?: string;
  imageWidth?: number;
  imageHeight?: number;
  filePaths?: string[];
}

export interface DesktopSearchResult {
  id: string;
  category: Exclude<SearchCategory, "all">;
  title: string;
  subtitle: string;
  score: number;
  isFuzzy?: boolean;
  thumbnailUrl?: string;
  payload:
    | { kind: "app"; path: string; name: string }
    | { kind: "file"; path: string; isDir: boolean }
    | { kind: "window"; hwnd: number; title: string }
    | { kind: "clipboard"; id: string; itemKind: "text" | "image" | "files"; text: string }
    | { kind: "calculator"; expression: string; result: string }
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
  { id: "win-display", title: "Display Settings", subtitle: "Windows Settings", keywords: ["monitor", "resolution", "hdr", "scale", "refresh"], payload: { kind: "win-setting", uri: "ms-settings:display" } },
  { id: "win-sound", title: "Sound & Audio", subtitle: "Windows Settings", keywords: ["volume", "microphone", "speakers", "headphones"], payload: { kind: "win-setting", uri: "ms-settings:sound" } },
  { id: "win-bluetooth", title: "Bluetooth & Devices", subtitle: "Windows Settings", keywords: ["pair", "wireless", "mouse", "keyboard", "headset"], payload: { kind: "win-setting", uri: "ms-settings:bluetooth" } },
  { id: "win-wifi", title: "Wi-Fi & Network", subtitle: "Windows Settings", keywords: ["internet", "wlan", "network", "connection"], payload: { kind: "win-setting", uri: "ms-settings:network-wifi" } },
  { id: "win-update", title: "Windows Update", subtitle: "Windows Settings", keywords: ["updates", "patch", "security"], payload: { kind: "win-setting", uri: "ms-settings:windowsupdate" } },
  { id: "win-apps", title: "Installed Apps", subtitle: "Windows Settings", keywords: ["uninstall", "programs", "applications"], payload: { kind: "win-setting", uri: "ms-settings:appsfeatures" } },
  { id: "win-power", title: "Power & Battery", subtitle: "Windows Settings", keywords: ["sleep", "energy", "performance", "plan"], payload: { kind: "win-setting", uri: "ms-settings:powersleep" } },
  { id: "win-wallpaper", title: "Background & Wallpaper", subtitle: "Windows Settings", keywords: ["theme", "personalization", "desktop"], payload: { kind: "win-setting", uri: "ms-settings:personalization-background" } },
  { id: "win-notif", title: "Windows Notifications", subtitle: "Windows Settings", keywords: ["alerts", "banners", "focus", "dnd"], payload: { kind: "win-setting", uri: "ms-settings:notifications" } },
  { id: "nectar-appearance", title: "Nectar Appearance & Liquid Glass", subtitle: "Nectar Settings", keywords: ["theme", "glass", "amethyst", "liquid", "frosted"], payload: { kind: "nectar-setting", tab: "appearance" } },
  { id: "nectar-dock", title: "Nectar Dock & Taskbar", subtitle: "Nectar Settings", keywords: ["dock", "taskbar", "tray", "clock", "folders", "win key"], payload: { kind: "nectar-setting", tab: "dock" } },
  { id: "nectar-notch", title: "Nectar Island & Widgets", subtitle: "Nectar Settings", keywords: ["island", "notch", "widgets", "control center"], payload: { kind: "nectar-setting", tab: "notch" } },
  { id: "nectar-integrations", title: "Nectar Integrations", subtitle: "Nectar Settings", keywords: ["bluebubbles", "signalrgb", "fancontrol", "clipboard"], payload: { kind: "nectar-setting", tab: "integrations" } },
];

export const NECTAR_QUICK_ACTIONS: StaticActionEntry[] = [
  { id: "act-calendar", title: "Open Calendar & Agenda", subtitle: "Nectar Quick Action", keywords: ["calendar", "agenda", "events", "schedule"], actionId: "open-calendar" },
  { id: "act-notif", title: "Open Notification Center", subtitle: "Nectar Quick Action", keywords: ["notifications", "alerts", "inbox", "messages"], actionId: "open-notifications" },
  { id: "act-hardware", title: "Open Hardware Monitor", subtitle: "Nectar Quick Action", keywords: ["cpu", "gpu", "ram", "vram", "temps", "telemetry"], actionId: "open-hardware" },
  { id: "act-settings", title: "Open Nectar Settings", subtitle: "Nectar Quick Action", keywords: ["preferences", "config", "options"], actionId: "open-settings" },
  { id: "act-dnd", title: "Toggle Do Not Disturb", subtitle: "Nectar Quick Action", keywords: ["dnd", "quiet", "focus", "mute notifications"], actionId: "toggle-dnd" },
  { id: "act-desktop", title: "Show Desktop", subtitle: "Nectar Quick Action", keywords: ["minimize", "desktop", "clear"], actionId: "show-desktop" },
  { id: "act-power-lock", title: "Lock Screen", subtitle: "System Power Action", keywords: ["lock", "lock screen", "win+l", "security", "power"], actionId: "power-lock" },
  { id: "act-power-sleep", title: "Sleep PC", subtitle: "System Power Action", keywords: ["sleep", "suspend", "standby", "power"], actionId: "power-sleep" },
  { id: "act-power-restart", title: "Restart PC", subtitle: "System Power Action", keywords: ["restart", "reboot", "power"], actionId: "power-restart" },
  { id: "act-power-shutdown", title: "Shut Down PC", subtitle: "System Power Action", keywords: ["shutdown", "shut down", "power off", "turn off"], actionId: "power-shutdown" },
  { id: "act-native-search", title: "Open Native Windows Search", subtitle: "Windows Fallback (Win+S)", keywords: ["windows search", "start", "fallback", "native"], actionId: "native-windows-search" },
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

export function scoreMatch(query: string, target: string, keywords: string[] = []): number {
  const q = query.trim().toLowerCase();
  if (!q) return 0;
  const primary = scoreSingleTarget(q, target);
  let best = primary;
  for (const kw of keywords) {
    const kwScore = scoreKeywordTarget(q, kw);
    if (kwScore > best) best = kwScore;
  }
  return best;
}

function splitWords(text: string): string[] {
  return text
    .toLowerCase()
    .split(/[\s\-_./\\:()]+/)
    .filter(Boolean);
}

function scoreAcronym(q: string, words: string[]): number {
  if (q.length < 2 || words.length < 2) return 0;
  const initials = words.map((w) => w[0]).join("");
  if (initials === q) return 84;
  if (initials.startsWith(q)) return 78;
  // Ordered subsequence across initials (e.g. "vsc" in "Microsoft Visual Studio Code")
  let qi = 0;
  for (let i = 0; i < initials.length && qi < q.length; i++) {
    if (initials[i] === q[qi]) qi++;
  }
  if (qi === q.length) {
    return Math.max(66, 76 - (initials.length - q.length) * 2);
  }
  return 0;
}

function scoreSubsequence(q: string, t: string): number {
  if (q.length < 2 || q.length > t.length) return 0;
  let qi = 0;
  let firstMatch = -1;
  let lastMatch = -1;
  let consecutive = 0;
  let maxConsecutive = 0;
  let boundaryHits = 0;

  for (let i = 0; i < t.length && qi < q.length; i++) {
    if (t[i] === q[qi]) {
      if (firstMatch === -1) firstMatch = i;
      if (lastMatch === i - 1) {
        consecutive++;
      } else {
        consecutive = 1;
      }
      if (consecutive > maxConsecutive) maxConsecutive = consecutive;
      if (i === 0 || /[\s\-_./\\]/.test(t[i - 1])) {
        boundaryHits++;
      }
      lastMatch = i;
      qi++;
    }
  }
  if (qi !== q.length) return 0;

  const span = lastMatch - firstMatch + 1;
  const density = q.length / span;
  // Require reasonable compactness so random scattered characters across long strings don't pollute results.
  if (density < 0.35 && boundaryHits < 2) return 0;

  const score = Math.round(44 + density * 18 + Math.min(maxConsecutive, 4) * 2 + Math.min(boundaryHits, 3) * 2);
  return Math.min(72, score);
}

/**
 * Bounded Damerau-Levenshtein distance (returns maxDist + 1 if exceeded).
 * Supports single-character insertion, deletion, substitution, and adjacent transposition.
 */
function boundedDamerauLevenshtein(a: string, b: string, maxDist: number): number {
  const alen = a.length;
  const blen = b.length;
  if (Math.abs(alen - blen) > maxDist) return maxDist + 1;
  if (a === b) return 0;

  const dp: number[][] = Array.from({ length: alen + 1 }, () => new Array<number>(blen + 1).fill(0));
  for (let i = 0; i <= alen; i++) dp[i][0] = i;
  for (let j = 0; j <= blen; j++) dp[0][j] = j;

  for (let i = 1; i <= alen; i++) {
    let rowMin = maxDist + 1;
    for (let j = 1; j <= blen; j++) {
      const cost = a[i - 1] === b[j - 1] ? 0 : 1;
      let val = Math.min(
        dp[i - 1][j] + 1,
        dp[i][j - 1] + 1,
        dp[i - 1][j - 1] + cost,
      );
      if (i > 1 && j > 1 && a[i - 1] === b[j - 2] && a[i - 2] === b[j - 1]) {
        val = Math.min(val, dp[i - 2][j - 2] + 1);
      }
      dp[i][j] = val;
      if (val < rowMin) rowMin = val;
    }
    if (rowMin > maxDist) return maxDist + 1;
  }
  return dp[alen][blen];
}

function scoreTypo(q: string, t: string, words: string[]): number {
  if (q.length < 3) return 0;
  const maxDist = q.length >= 6 ? 2 : 1;
  let best = 0;

  // Whole-target typo check
  const wholeDist = boundedDamerauLevenshtein(q, t, maxDist);
  if (wholeDist <= maxDist) {
    best = Math.max(best, wholeDist === 1 ? 70 : 56);
  }

  // Per-word typo check (also compare against word prefix of similar length)
  for (const w of words) {
    if (w.length < 3) continue;
    const dist = boundedDamerauLevenshtein(q, w, maxDist);
    if (dist <= maxDist) {
      best = Math.max(best, dist === 1 ? 68 : 54);
      continue;
    }
    if (w.length > q.length + 1) {
      const prefixSlice = w.slice(0, q.length + 1);
      const prefDist = boundedDamerauLevenshtein(q, prefixSlice, 1);
      if (prefDist <= 1) {
        best = Math.max(best, 60);
      }
    }
  }
  return best;
}

function scoreSingleTarget(q: string, target: string): number {
  const t = target.toLowerCase();
  if (!t) return 0;
  if (t === q) return 100;
  if (t.startsWith(q)) return 88;
  const words = splitWords(t);
  if (words.some((w) => w.startsWith(q))) return 76;
  if (t.includes(q)) return 62;

  const acronym = scoreAcronym(q, words);
  const subseq = scoreSubsequence(q, t);
  const typo = scoreTypo(q, t, words);
  return Math.max(acronym, subseq, typo);
}

function scoreKeywordTarget(q: string, keyword: string): number {
  const k = keyword.toLowerCase();
  if (!k) return 0;
  if (k === q) return 72;
  if (k.startsWith(q)) return 60;
  if (k.includes(q)) return 46;
  const words = splitWords(k);
  const fuzzy = Math.max(scoreAcronym(q, words), scoreSubsequence(q, k), scoreTypo(q, k, words));
  return fuzzy > 0 ? Math.max(36, Math.round(fuzzy * 0.72)) : 0;
}

function isExactOrSubstringMatch(query: string, target: string, keywords: string[] = []): boolean {
  const q = query.trim().toLowerCase();
  if (!q) return false;
  if (target.toLowerCase().includes(q)) return true;
  return keywords.some((kw) => kw.toLowerCase().includes(q));
}

/**
 * Safe recursive-descent arithmetic calculator.
 * Never uses eval() or Function(). Supports +, -, *, /, %, ^, parentheses, unary signs,
 * decimals, and unicode × / ÷ operators.
 */
export function evaluateCalculator(raw: string): { expression: string; result: string; numericValue: number } | null {
  const trimmed = raw.trim();
  if (!trimmed || trimmed.length > 80) return null;

  // Normalize unicode operators and optional leading "="
  const normalized = trimmed
    .replace(/^=\s*/, "")
    .replace(/[×xX](?=\s*[\d.(])/g, "*")
    .replace(/÷/g, "/")
    .replace(/−/g, "-");

  // Must contain at least one digit and at least one operator so plain numbers don't trigger calculator
  if (!/\d/.test(normalized) || !/[+\-*/%^()]/.test(normalized)) return null;
  if (!/^[\d\s.+\-*/%^()]+$/.test(normalized)) return null;

  // Reject pure negative numbers like "-42" without any binary operation
  if (/^\s*[+-]?\d+(?:\.\d+)?\s*$/.test(normalized)) return null;

  let pos = 0;
  const skipWs = () => {
    while (pos < normalized.length && normalized[pos] === " ") pos++;
  };

  const parseExpression = (): number => {
    let left = parseTerm();
    while (true) {
      skipWs();
      const ch = normalized[pos];
      if (ch === "+" || ch === "-") {
        pos++;
        const right = parseTerm();
        left = ch === "+" ? left + right : left - right;
      } else {
        break;
      }
    }
    return left;
  };

  const parseTerm = (): number => {
    let left = parsePower();
    while (true) {
      skipWs();
      const ch = normalized[pos];
      if (ch === "*" || ch === "/" || ch === "%") {
        pos++;
        const right = parsePower();
        if (ch === "*") left = left * right;
        else if (ch === "/") {
          if (right === 0) return Number.NaN;
          left = left / right;
        } else {
          if (right === 0) return Number.NaN;
          left = left % right;
        }
      } else {
        break;
      }
    }
    return left;
  };

  const parsePower = (): number => {
    const base = parseUnary();
    skipWs();
    if (normalized[pos] === "^") {
      pos++;
      const exp = parsePower();
      return Math.pow(base, exp);
    }
    return base;
  };

  const parseUnary = (): number => {
    skipWs();
    if (normalized[pos] === "+") {
      pos++;
      return parseUnary();
    }
    if (normalized[pos] === "-") {
      pos++;
      return -parseUnary();
    }
    return parsePrimary();
  };

  const parsePrimary = (): number => {
    skipWs();
    if (normalized[pos] === "(") {
      pos++;
      const val = parseExpression();
      skipWs();
      if (normalized[pos] !== ")") return Number.NaN;
      pos++;
      return val;
    }
    const start = pos;
    let seenDot = false;
    while (pos < normalized.length) {
      const ch = normalized[pos];
      if (ch >= "0" && ch <= "9") {
        pos++;
      } else if (ch === "." && !seenDot) {
        seenDot = true;
        pos++;
      } else {
        break;
      }
    }
    if (pos === start) return Number.NaN;
    const numStr = normalized.slice(start, pos);
    if (numStr === ".") return Number.NaN;
    return Number(numStr);
  };

  const value = parseExpression();
  skipWs();
  if (pos !== normalized.length || !Number.isFinite(value)) return null;

  const rounded = Math.abs(value - Math.round(value)) < 1e-10
    ? String(Math.round(value))
    : Number(value.toPrecision(12)).toString();

  return {
    expression: trimmed.replace(/^=\s*/, ""),
    result: rounded,
    numericValue: value,
  };
}

export function rankDesktopResults(options: {
  query: string;
  category: SearchCategory;
  apps: SearchableApp[];
  files: SearchableFile[];
  windows?: SearchableWindow[];
  clipboardItems?: SearchableClipboardItem[];
  limit?: number;
}): DesktopSearchResult[] {
  const {
    query,
    category,
    apps,
    files,
    windows = [],
    clipboardItems = [],
    limit = 10,
  } = options;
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
    if (category === "windows") {
      for (const win of windows.slice(0, limit)) {
        results.push({
          id: `win:${win.hwnd}`,
          category: "windows",
          title: win.title,
          subtitle: "Open Window · Switch focus",
          score: 50,
          payload: { kind: "window", hwnd: win.hwnd, title: win.title },
        });
      }
    }
    if (category === "clipboard") {
      for (const item of clipboardItems.slice(0, limit)) {
        const itemKind = item.kind ?? "text";
        const label = item.text.replace(/\s+/g, " ").trim();
        results.push({
          id: `clip:${item.id}`,
          category: "clipboard",
          title: label,
          subtitle:
            itemKind === "image"
              ? "Clipboard image · Press Enter to paste"
              : itemKind === "files"
                ? "Clipboard files · Press Enter to paste"
                : "Clipboard text · Press Enter to paste",
          score: 50,
          thumbnailUrl: item.imageDataUrl,
          payload: { kind: "clipboard", id: item.id, itemKind, text: item.text },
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

  // Inline calculator takes top priority when query is a valid math expression.
  if (category === "all" || category === "actions") {
    const calc = evaluateCalculator(trimmed);
    if (calc) {
      results.push({
        id: `calc:${calc.expression}`,
        category: "actions",
        title: `= ${calc.result}`,
        subtitle: `${calc.expression} · Press Enter to copy`,
        score: 120,
        payload: { kind: "calculator", expression: calc.expression, result: calc.result },
      });
    }
  }

  if (category === "all" || category === "apps") {
    for (const app of apps) {
      const kws = app.executable ? [app.executable] : [];
      const s = scoreMatch(trimmed, app.name, kws);
      if (s > 0) {
        const fuzzy = !isExactOrSubstringMatch(trimmed, app.name, kws);
        results.push({
          id: `app:${app.path}`,
          category: "apps",
          title: app.name,
          subtitle: fuzzy ? "Application · Fuzzy match" : app.executable || "Application",
          score: s + 8, // Slight preference for direct app launches
          isFuzzy: fuzzy,
          payload: { kind: "app", path: app.path, name: app.name },
        });
      }
    }
  }

  if (category === "all" || category === "windows") {
    for (const win of windows) {
      const kws = [win.appName, ...(win.executable ? [win.executable] : [])];
      const s = scoreMatch(trimmed, win.title, kws);
      if (s > 0) {
        results.push({
          id: `win:${win.hwnd}`,
          category: "windows",
          title: win.title,
          subtitle: "Open Window · Switch focus",
          score: s + 5,
          isFuzzy: !isExactOrSubstringMatch(trimmed, win.title, kws),
          payload: { kind: "window", hwnd: win.hwnd, title: win.title },
        });
      }
    }
  }

  if (category === "all" || category === "clipboard") {
    for (const item of clipboardItems) {
      const itemKind = item.kind ?? "text";
      const kws = [
        itemKind,
        "clipboard",
        ...(item.filePaths ?? []),
      ];
      const s = scoreMatch(trimmed, item.text, kws);
      if (s > 0) {
        const label = item.text.replace(/\s+/g, " ").trim();
        results.push({
          id: `clip:${item.id}`,
          category: "clipboard",
          title: label,
          subtitle:
            itemKind === "image"
              ? "Clipboard image · Press Enter to paste"
              : itemKind === "files"
                ? "Clipboard files · Press Enter to paste"
                : "Clipboard text · Press Enter to paste",
          score: s + 1,
          thumbnailUrl: item.imageDataUrl,
          payload: { kind: "clipboard", id: item.id, itemKind, text: item.text },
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
          isFuzzy: !isExactOrSubstringMatch(trimmed, act.title, act.keywords),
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
          isFuzzy: !isExactOrSubstringMatch(trimmed, entry.title, entry.keywords),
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
          isFuzzy: !isExactOrSubstringMatch(trimmed, f.name, [f.folder]),
          payload: { kind: "file", path: f.path, isDir: f.isDir },
        });
      }
    }
  }

  if (category === "all" || category === "web") {
    const url = buildSearchUrl(trimmed);
    if (url) {
      const lower = trimmed.toLowerCase();
      const isBang = lower.startsWith("gh:") || lower.startsWith("yt:") || lower.startsWith("mdn:") || lower.startsWith("w:");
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
