/**
 * Zero-dependency automated test suite for Nectar's polish & integration features.
 * Run with: node --test scripts/test-features.mjs
 */
import test from "node:test";
import assert from "node:assert/strict";
import fs from "node:fs";
import path from "node:path";
import { stripTypeScriptTypes } from "node:module";
import { fileURLToPath, pathToFileURL } from "node:url";

const ROOT = path.resolve(path.dirname(fileURLToPath(import.meta.url)), "..");

function read(rel) {
  return fs.readFileSync(path.join(ROOT, rel), "utf8");
}

function loadTsFunction(rel, startMarker, endMarker, fnName) {
  const src = read(rel);
  const start = src.indexOf(startMarker);
  assert.notEqual(start, -1, `Missing start marker ${startMarker} in ${rel}`);
  const end = endMarker ? src.indexOf(endMarker, start) : src.length;
  assert.notEqual(end, -1, `Missing end marker ${endMarker} in ${rel}`);
  const snippet = src.slice(start, end).replace(/\bexport\s+/g, "");
  const js = stripTypeScriptTypes(snippet);
  return new Function(`${js}; return ${fnName};`)();
}

test("clipboard sensitive-data detector blocks secrets and allows benign text", () => {
  const detectSensitiveText = loadTsFunction(
    "src/hooks/useClipboardHistory.ts",
    "function passesLuhn",
    "function loadStoredItems",
    "detectSensitiveText"
  );

  assert.equal(detectSensitiveText("-----BEGIN RSA PRIVATE KEY-----\nMIIE..."), "private-key");
  assert.equal(detectSensitiveText("Bearer eyJhbGciOiJIUzI1NiIsInR5cCI6IkpXVCJ9"), "auth-token");
  assert.equal(detectSensitiveText("ghp_1234567890abcdefghij1234567890"), "auth-token");
  assert.equal(detectSensitiveText("github_pat_1234567890abcdefghij123456"), "auth-token");
  assert.equal(detectSensitiveText("sk-proj-1234567890abcdef123456"), "auth-token");
  assert.equal(detectSensitiveText("eyJhbGciOiJIUzI1NiJ9.eyJzdWIiOiIxMjM0NTY3OCJ9.SflKxwRJSMeKKF2QT4fwpMeJf36POk6yJV_adQssw5c"), "jwt");
  assert.equal(detectSensitiveText("123-45-6789"), "ssn");
  assert.equal(detectSensitiveText("4532 0151 1283 0366"), "payment-card");
  assert.equal(detectSensitiveText("482910"), "otp");
  assert.equal(detectSensitiveText("1234 5678 9012 3456"), null);
  assert.equal(detectSensitiveText("Nectar clipboard test https://github.com/Catsarepro21/Nectar"), null);
});

test("SignalRGB documented application URL helpers encode safely", () => {
  const buildSignalRgbViewUrl = loadTsFunction(
    "src/integrations/signalrgbUrls.ts",
    "export function buildSignalRgbViewUrl",
    "export function buildSignalRgbEffectUrl",
    "buildSignalRgbViewUrl"
  );
  const buildSignalRgbEffectUrl = loadTsFunction(
    "src/integrations/signalrgbUrls.ts",
    "export function buildSignalRgbEffectUrl",
    "export function parseSignalRgbFavorites",
    "buildSignalRgbEffectUrl"
  );

  assert.equal(buildSignalRgbViewUrl("dashboard"), "signalrgb://view/dashboard");
  assert.equal(buildSignalRgbViewUrl("devices"), "signalrgb://view/devices");
  assert.equal(buildSignalRgbEffectUrl("Neon Shift"), "signalrgb://effect/apply/Neon%20Shift");
  assert.equal(buildSignalRgbEffectUrl("   "), null);
});

test("Dock folder creation groups pinned apps cleanly without duplicates", () => {
  const createFolderFromApps = loadTsFunction(
    "src/dockFolders.ts",
    "export function createFolderFromApps",
    "export function renameDockFolder",
    "createFolderFromApps"
  );
  const renameDockFolder = loadTsFunction(
    "src/dockFolders.ts",
    "export function renameDockFolder",
    null,
    "renameDockFolder"
  );

  assert.equal(createFolderFromApps([], "start", "C:\\app.exe"), null);
  assert.equal(createFolderFromApps([], "C:\\a.exe", "C:\\a.exe"), null);

  const res = createFolderFromApps([], "C:\\a.exe", "C:\\b.exe", "Folder");
  assert.ok(res);
  assert.equal(res.created.name, "Folder");
  assert.deepEqual(res.created.appPaths, ["C:\\a.exe", "C:\\b.exe"]);

  const renamed = renameDockFolder(res.folders, res.created.id, "Dev Tools");
  assert.equal(renamed[0].name, "Dev Tools");
});

test("Google Search URL builder supports Google and bang shortcuts", () => {
  const buildSearchUrl = loadTsFunction(
    "src/search/desktopSearch.ts",
    "export function buildSearchUrl",
    "export function scoreMatch",
    "buildSearchUrl"
  );

  assert.equal(buildSearchUrl("   "), null);
  assert.equal(buildSearchUrl("tauri 2"), "https://www.google.com/search?q=tauri%202");
  assert.equal(buildSearchUrl("gh:nectar"), "https://github.com/search?q=nectar");
  assert.equal(buildSearchUrl("yt:lo-fi"), "https://www.youtube.com/results?search_query=lo-fi");
  assert.equal(buildSearchUrl("mdn:color-mix"), "https://developer.mozilla.org/en-US/search?q=color-mix");
});

test("Security invariants from integration-review remain intact", () => {
  const intRs = read("src-tauri/src/integrations.rs");
  const intCodeOnly = intRs
    .split("\n")
    .filter((l) => !l.trimStart().startsWith("//"))
    .join("\n");
  assert.ok(intRs.includes('const KEYRING_PREFIX: &str = "nectar-dev-integration";'));
  assert.ok(intRs.includes(".redirect(reqwest::redirect::Policy::none())"));
  assert.ok(intRs.includes(".no_proxy()"));
  assert.ok(!intCodeOnly.includes("/read"), "BlueBubbles code must never send automatic read receipts");

  const clipRs = read("src-tauri/src/clipboard_listener.rs");
  assert.ok(clipRs.includes("GlobalSize(handle)"), "Clipboard listener must bound memory reads via GlobalSize");
  assert.ok(clipRs.includes("ExcludeClipboardContentFromMonitorProcessing"));
  assert.ok(clipRs.includes("CanIncludeInClipboardHistory"));
  assert.ok(clipRs.includes("handle.thread.join()"), "Clipboard listener must join thread cleanly on stop");
});

test("All 8 locales parse cleanly and contain required polish/integration keys", () => {
  const required = [
    "tabs.integrations",
    "panel.clipboard",
    "panel.search",
    "panel.integrations",
    "integrations.winNotif.title",
    "integrations.winNotif.enable",
    "integrations.bluebubbles.enable",
    "integrations.signalrgb.enable",
    "dock.folders.title",
  ];
  for (const code of ["en", "ar", "de", "es", "fr", "pl", "tr", "zh"]) {
    const data = JSON.parse(read(`src/locales/${code}.json`));
    for (const k of required) {
      assert.equal(typeof data[k], "string", `Missing ${k} in ${code}.json`);
      assert.ok(data[k].length > 0, `Empty ${k} in ${code}.json`);
    }
  }
});

test("Outlook and BlueBubbles verification-code extraction is accurate and ephemeral", () => {
  const isVerificationSource = loadTsFunction(
    "src/notifications/verificationCode.ts",
    "export function isVerificationSource",
    "export function extractVerificationCode",
    "isVerificationSource"
  );
  const extractVerificationCode = loadTsFunction(
    "src/notifications/verificationCode.ts",
    "export function extractVerificationCode",
    "export function getEphemeralCode",
    "extractVerificationCode"
  );
  const groupNotificationsByApp = loadTsFunction(
    "src/notifications/verificationCode.ts",
    "export function groupNotificationsByApp",
    null,
    "groupNotificationsByApp"
  );

  assert.equal(isVerificationSource("Microsoft Outlook", "", "windows"), true);
  assert.equal(isVerificationSource("Alex", "", "bluebubbles"), true);
  assert.equal(isVerificationSource("Discord", "", "windows"), false);

  assert.equal(extractVerificationCode("Your Microsoft security code is 482910"), "482910");
  assert.equal(extractVerificationCode("One-time verification code: 739-412"), "739412");
  assert.equal(extractVerificationCode("Your login OTP is 98451234. Do not share."), "98451234");
  assert.equal(extractVerificationCode("Meeting moved to 14:30 in room 2048"), null);
  assert.equal(extractVerificationCode("Order total $1299.00 arriving Friday"), null);

  const groups = groupNotificationsByApp([
    { id: "1", source: "windows", appName: "Outlook", title: "Code", body: "123456", timestampMs: 100 },
    { id: "2", source: "bluebubbles", appName: "Alex", title: "Alex", body: "Hi", timestampMs: 300 },
    { id: "3", source: "windows", appName: "Outlook", title: "Mail", body: "Hello", timestampMs: 200 },
  ]);
  assert.equal(groups.length, 2);
  assert.equal(groups[0].appName, "Alex");
  assert.equal(groups[1].appName, "Outlook");
  assert.equal(groups[1].items.length, 2);

  // Verify verificationCode.ts never persists or logs codes
  const vcSrc = read("src/notifications/verificationCode.ts");
  assert.ok(!vcSrc.includes("localStorage"), "Verification codes must never touch localStorage");
  assert.ok(!vcSrc.includes("console."), "Verification codes must never be logged");
});

test("Native notification, hardware monitor, quick actions, and benchmark invariants hold", () => {
  const notifRs = read("src-tauri/src/notifications.rs");
  const notifCodeOnly = notifRs.split("\n").filter((l) => !l.trimStart().startsWith("//")).join("\n");
  assert.ok(notifRs.includes("UserNotificationListener::Current()"));
  assert.ok(notifRs.includes("RequestAccessAsync"));
  assert.ok(!notifCodeOnly.toLowerCase().includes("wpndatabase"), "Must never scrape undocumented notification DB");

  const hwRs = read("src-tauri/src/hardware_monitor.rs");
  assert.ok(hwRs.includes("OnceLock<Option<NvmlApi>>"), "NVML library handle must be cached without leaking");
  assert.ok(!hwRs.includes("std::thread::spawn"), "Hardware monitor must remain strictly demand-driven");

  const qaRs = read("src-tauri/src/quick_actions.rs");
  assert.ok(qaRs.includes("is_safe_profile_filename"));
  assert.ok(qaRs.includes("is_valid_guid"));
  assert.ok(qaRs.includes('args(["-c", profile_name.trim()])'));
  assert.ok(!qaRs.includes("std::fs::write"), "Must never overwrite FanControl config files");

  const bench = read("scripts/benchmark-windows.ps1");
  assert.ok(bench.includes("PrivateMemorySize64"));
  assert.ok(!bench.includes("EmptyWorkingSet("), "Benchmark must never trim working set");
});


test("desktopSearch: ranks apps, settings, actions, files, and web bangs cleanly", async () => {
  const mod = await import(pathToFileURL(path.join(ROOT, "src/search/desktopSearch.ts")).href);
  assert.equal(mod.buildSearchUrl("w:Rust"), "https://en.wikipedia.org/w/index.php?search=Rust");
  assert.equal(mod.buildSearchUrl("gh:nectar"), "https://github.com/search?q=nectar");

  const apps = [
    { name: "Visual Studio Code", path: "C:\\Code.exe", executable: "Code.exe" },
    { name: "Spotify", path: "C:\\Spotify.exe", executable: "Spotify.exe" },
  ];
  const files = [
    { name: "roadmap-notes.md", path: "C:\\Users\\Me\\Documents\\roadmap-notes.md", folder: "Documents", isDir: false },
  ];

  const appRes = mod.rankDesktopResults({ query: "spot", category: "all", apps, files });
  assert.equal(appRes[0].category, "apps");
  assert.equal(appRes[0].title, "Spotify");

  const fileRes = mod.rankDesktopResults({ query: "roadmap", category: "files", apps, files });
  assert.equal(fileRes.length, 1);
  assert.equal(fileRes[0].category, "files");

  const setRes = mod.rankDesktopResults({ query: "bluetooth", category: "settings", apps, files });
  assert.ok(setRes.some((r) => r.payload.kind === "win-setting" && r.payload.uri === "ms-settings:bluetooth"));

  const emptyActions = mod.rankDesktopResults({ query: "", category: "all", apps, files });
  assert.ok(emptyActions.length >= 4 && emptyActions.every((r) => r.category === "actions"));
});

test("dockClockUtils: month grid, agenda filtering, countdown formatting, and wallpaper contrast", async () => {
  const mod = await import(pathToFileURL(path.join(ROOT, "src/dockClockUtils.ts")).href);
  const grid = mod.buildMonthGrid(2026, 11, 0, new Date(2026, 11, 7)); // Dec 2026
  assert.equal(grid.length, 42);
  assert.equal(grid.filter((c) => c.inMonth).length, 31);
  assert.equal(grid.filter((c) => c.isToday).length, 1);
  assert.equal(grid.find((c) => c.isToday).dateKey, "2026-12-07");

  const evs = [
    { id: "1", title: "Standup", start: "2026-12-07T09:30:00" },
    { id: "2", title: "Other Day", start: "2026-12-08T11:00:00" },
  ];
  const todayEvs = mod.filterEventsForDate(evs, "2026-12-07");
  assert.equal(todayEvs.length, 1);
  assert.equal(todayEvs[0].title, "Standup");

  assert.equal(mod.formatCountdown(0), "00:00");
  assert.equal(mod.formatCountdown(65), "01:05");
  assert.equal(mod.formatCountdown(3661), "1:01:01");

  assert.equal(mod.classifyWallpaperContrast(0.85).tone, "light");
  assert.equal(mod.classifyWallpaperContrast(0.50).tone, "mid");
  assert.equal(mod.classifyWallpaperContrast(0.15).tone, "dark");
});

test("win_search.rs & wallpaper.rs: safety, hook cleanup, allowlist, and bounded search invariants", () => {
  const ws = read("src-tauri/src/win_search.rs");
  assert.match(ws, /UnhookWindowsHookEx/);
  assert.match(ws, /ALLOWED_MS_SETTINGS_URIS/);
  assert.match(ws, /FILE_SEARCH_BUDGET_MS/);
  assert.match(ws, /FILE_SEARCH_MAX_RESULTS/);
  assert.doesNotMatch(ws, /EmptyWorkingSet/);

  const wp = read("src-tauri/src/wallpaper.rs");
  assert.match(wp, /luminance_top/);
  assert.match(wp, /luminance_bottom/);
});

test("locales: all 8 locale files contain new desktop search and dock clock keys", () => {
  const required = [
    "dock.clockAgenda",
    "dock.winKeySearch",
    "search.desktopPlaceholder",
    "search.nativeFallback",
    "dock.timers",
  ];
  for (const loc of ["en", "ar", "de", "es", "fr", "pl", "tr", "zh"]) {
    const json = JSON.parse(read(`src/locales/${loc}.json`));
    for (const key of required) {
      assert.ok(typeof json[key] === "string" && json[key].length > 0, `Missing ${key} in ${loc}.json`);
    }
  }
});


test("perfAnalytics: bounded ring buffer, sustained private memory leak detection, and benchmark summary", async () => {
  const mod = await import(pathToFileURL(path.join(ROOT, "src/performance/perfAnalytics.ts")).href);
  assert.equal(mod.MAX_HISTORY_SAMPLES, 120);

  // Ring buffer strictly bounds length
  let buf = [];
  for (let i = 0; i < 150; i++) {
    buf = mod.appendBoundedSample(buf, i);
  }
  assert.equal(buf.length, 120);
  assert.equal(buf[0], 30);
  assert.equal(buf[119], 149);

  // Monotonic Private Committed Memory leak (even if Working Set drops!) triggers memory-growth alert
  const t0 = 1_700_000_000_000;
  const leaky = Array.from({ length: 8 }, (_, i) => ({
    timestampMs: t0 + i * 60_000, // 1 min apart
    cpuPercent: 0.2,
    privateMiB: 100 + i * 2.5, // +17.5 MiB over 7 min (~150 MiB/hr)
    workingSetMiB: 120 - i * 5, // Working set artificially shrinking must NOT hide private leak
    readKBps: 1,
    writeKBps: 2,
    handles: 400 + i * 30, // +210 handles
    threads: 28,
    gpuPercent: 4,
  }));

  const alerts = mod.analyzePerformanceHealth(leaky);
  assert.ok(alerts.some((a) => a.id === "memory-growth"), "Expected memory-growth alert");
  assert.ok(alerts.some((a) => a.id === "handle-growth"), "Expected handle-growth alert");

  const summary = mod.summarizeBenchmarkSession(leaky);
  assert.equal(summary.sampleCount, 8);
  assert.equal(summary.deltaPrivateMiB, 17.5);
  assert.ok(summary.privateSlopeMiBPerHour > 100);
  assert.equal(summary.handleDelta, 210);

  // Idle CPU > 0.5% triggers high-cpu warning
  const hotCpu = Array.from({ length: 6 }, (_, i) => ({
    timestampMs: t0 + i * 5000,
    cpuPercent: 1.4,
    privateMiB: 90,
    workingSetMiB: 95,
    readKBps: 0,
    writeKBps: 120,
    handles: 300,
    threads: 20,
    gpuPercent: null,
  }));
  const hotAlerts = mod.analyzePerformanceHealth(hotCpu);
  assert.ok(hotAlerts.some((a) => a.id === "high-cpu"), "Expected high-cpu alert");
  assert.ok(hotAlerts.some((a) => a.id === "high-io"), "Expected high-io alert");

  // Profiles normalize safely
  assert.equal(mod.PERF_PROFILES.length, 4);
  assert.equal(mod.normalizePerfProfile("eco"), "eco");
  assert.equal(mod.normalizePerfProfile("adaptive"), "adaptive");
  assert.equal(mod.normalizePerfProfile("unknown"), "balanced");
});

test("performance_inspector.rs: demand-driven, zero working-set trimming, and full tree metrics", () => {
  const rs = read("src-tauri/src/performance_inspector.rs");
  const codeOnly = rs
    .split(/\r?\n/)
    .filter((l) => !l.trim().startsWith("//"))
    .join("\n");
  assert.doesNotMatch(codeOnly, /EmptyWorkingSet/);
  assert.doesNotMatch(codeOnly, /SetProcessWorkingSetSize/);
  assert.doesNotMatch(codeOnly, /PROCESS_SET_QUOTA/);
  assert.doesNotMatch(codeOnly, /std::thread::spawn/);
  assert.match(codeOnly, /PrivateUsage/);
  assert.match(codeOnly, /WorkingSetSize/);
  assert.match(codeOnly, /GetProcessIoCounters/);
  assert.match(codeOnly, /GetProcessHandleCount/);
  assert.match(codeOnly, /GetProcessTimes/);
});

test("locales: all 8 locale files contain Performance Inspector keys", () => {
  const required = [
    "tabs.performance",
    "perf.title",
    "perf.profile.eco",
    "perf.profile.balanced",
    "perf.profile.smooth",
    "perf.profile.adaptive",
    "perf.limitationsTitle",
  ];
  for (const loc of ["en", "ar", "de", "es", "fr", "pl", "tr", "zh"]) {
    const data = JSON.parse(read(`src/locales/${loc}.json`));
    for (const k of required) {
      assert.ok(typeof data[k] === "string" && data[k].length > 0, `Missing ${k} in ${loc}.json`);
    }
  }
});


test("adaptiveConfig: defaults, mappings, cooldown anti-flap, override lock, and fan safety lock", async () => {
  const mod = await import(pathToFileURL(path.join(ROOT, "src/adaptive/adaptiveConfig.ts")).href);

  // Safe defaults: disabled, suggestion-only, automatic fan control locked off
  assert.equal(mod.DEFAULT_ADAPTIVE_PREFS.enabled, false);
  assert.equal(mod.DEFAULT_ADAPTIVE_PREFS.mode, "suggestion-only");
  assert.equal(mod.DEFAULT_ADAPTIVE_PREFS.fanControlAutoAllowed, false);

  // Mapping parser handles custom valid JSON and falls back cleanly on malformed input
  const parsed = mod.parseAdaptiveMappings(
    JSON.stringify({ Development: { dashboard: "hardware", signalRgbEffect: "Amethyst Pulse" } }),
  );
  assert.equal(parsed.Development.dashboard, "hardware");
  assert.equal(parsed.Development.signalRgbEffect, "Amethyst Pulse");
  assert.equal(mod.parseAdaptiveMappings("not-json").Gaming.dashboard, "hardware");

  const now = 1_700_000_100_000;
  // Surfaces suggestion when enabled, confident, non-fullscreen, off cooldown
  assert.equal(
    mod.shouldSurfaceSuggestion({
      enabled: true,
      activity: "Development",
      confidence: 0.88,
      source: "model",
      manualOverride: null,
      currentDashboard: "status",
      targetDashboard: "hardware",
      lastSuggestedActivity: null,
      lastSuggestionAtMs: 0,
      nowMs: now,
      cooldownSeconds: 45,
      isFullscreen: false,
    }),
    true,
  );

  // Blocked by manual override, fullscreen, low confidence, or active cooldown
  assert.equal(
    mod.shouldSurfaceSuggestion({
      enabled: true,
      activity: "Development",
      confidence: 0.92,
      source: "model",
      manualOverride: "Study",
      currentDashboard: "status",
      targetDashboard: "hardware",
      lastSuggestedActivity: null,
      lastSuggestionAtMs: 0,
      nowMs: now,
      cooldownSeconds: 45,
      isFullscreen: false,
    }),
    false,
  );
  assert.equal(
    mod.shouldSurfaceSuggestion({
      enabled: true,
      activity: "Development",
      confidence: 0.92,
      source: "model",
      manualOverride: null,
      currentDashboard: "status",
      targetDashboard: "hardware",
      lastSuggestedActivity: "Study",
      lastSuggestionAtMs: now - 10_000, // 10s < 45s cooldown
      nowMs: now,
      cooldownSeconds: 45,
      isFullscreen: false,
    }),
    false,
  );

  // SignalRGB effect guard: blocked in suggestion-only, blocked on duplicate effect, blocked during cooldown
  assert.equal(
    mod.canTriggerSignalRgbEffect({
      enabled: true,
      mode: "suggestion-only",
      effectName: "Amethyst",
      lastAppliedEffect: null,
      lastEffectAtMs: 0,
      nowMs: now,
      cooldownSeconds: 45,
      manualOverride: null,
    }),
    false,
  );
  assert.equal(
    mod.canTriggerSignalRgbEffect({
      enabled: true,
      mode: "assisted-lighting",
      effectName: "Amethyst",
      lastAppliedEffect: "amethyst",
      lastEffectAtMs: 0,
      nowMs: now,
      cooldownSeconds: 45,
      manualOverride: null,
    }),
    false,
  );
  assert.equal(
    mod.canTriggerSignalRgbEffect({
      enabled: true,
      mode: "assisted-lighting",
      effectName: "Cyberpunk",
      lastAppliedEffect: "Amethyst",
      lastEffectAtMs: now - 60_000,
      nowMs: now,
      cooldownSeconds: 45,
      manualOverride: null,
    }),
    true,
  );
});

test("adaptive_controller.rs: strict privacy, thermal safety lock, atomic bounded persistence, zero polling", () => {
  const rs = read("src-tauri/src/adaptive_controller.rs");
  const codeOnly = rs
    .split(/\r?\n/)
    .filter((l) => !l.trim().startsWith("//"))
    .join("\n");
  assert.doesNotMatch(codeOnly, /GetWindowText/);
  assert.doesNotMatch(codeOnly, /SetWindowsHookEx/);
  assert.doesNotMatch(codeOnly, /switch_fancontrol_profile/);
  assert.doesNotMatch(codeOnly, /std::thread::spawn/);
  assert.match(codeOnly, /fan_control_auto_allowed:\s*false/);
  assert.match(codeOnly, /MODEL_SCHEMA_VERSION/);
  assert.match(codeOnly, /std::fs::rename/);
});

test("locales: all 8 locale files contain Adaptive Intelligence keys", () => {
  const required = [
    "tabs.adaptive",
    "adaptive.title",
    "adaptive.mode.suggestionOnly",
    "adaptive.fanSafetyTitle",
    "adaptive.privacyPledge",
  ];
  for (const loc of ["en", "ar", "de", "es", "fr", "pl", "tr", "zh"]) {
    const data = JSON.parse(read(`src/locales/${loc}.json`));
    for (const k of required) {
      assert.ok(typeof data[k] === "string" && data[k].length > 0, `Missing ${k} in ${loc}.json`);
    }
  }
});


test("Gmail interval is restricted to supported settings", () => {
  const interval = loadTsFunction("src/hooks/useGmailInbox.ts", "export function gmailPollIntervalMs", "export function safeGmailUrl", "gmailPollIntervalMs");
  for (const seconds of [30, 60, 120, 300]) assert.equal(interval(String(seconds)), seconds * 1000);
  for (const invalid of [null, "", 0, 1, -1, "oops", Infinity]) assert.equal(interval(invalid), 60000);
});

test("Gmail URLs cannot open an unrelated origin", () => {
  const safe = loadTsFunction("src/hooks/useGmailInbox.ts", "export function safeGmailUrl", "export function gmailNotificationItems", "safeGmailUrl");
  const inbox = "https://mail.google.com/mail/u/0/#inbox";
  const good = inbox + "/abc123";
  assert.equal(safe(good), good);
  for (const invalid of [undefined, "", "http://mail.google.com/", "https://mail.google.com.evil.test/", "https://mail.google.com@evil.test/", "https://user:password@mail.google.com/", "javascript:alert(1)"]) {
    assert.equal(safe(invalid), inbox);
  }
});

test("Gmail notification mapping keeps only distinct unread undismissed messages", () => {
  const map = loadTsFunction("src/hooks/useGmailInbox.ts", "export function safeGmailUrl", "export function useGmailInbox", "gmailNotificationItems");
  const base = { id: "one", thread_id: "thread", from: "Example", subject: "Hello", snippet: "Example body", date_ms: 1, unread: true, web_url: "https://mail.google.com/mail/u/0/#inbox/thread" };
  const items = map([base, base, {...base, id: "two", unread: false}, {...base, id: "three"}, {...base, id: ""}], new Set(["three"]));
  assert.equal(items.length, 1);
  assert.equal(items[0].id, "gmail-one");
  assert.equal(items[0].source, "gmail");
  assert.equal(items[0].webUrl, base.web_url);
});

test("Gmail has one shared inbox poller and local notification dismissal", () => {
  const app = read("src/App.tsx");
  const panel = read("src/components/NotchIntegrations.tsx");
  const hook = read("src/hooks/useGmailInbox.ts");
  assert.ok(app.includes("intWinNotif || intBlueBubbles || intGmail"));
  assert.ok(app.includes("intBlueBubbles || intSignalRgb || intWinNotif || intGmail"));
  assert.ok(app.includes("...gmailItems"));
  assert.ok(app.includes("gmail.dismiss("));
  assert.ok(!panel.includes('"gmail_recent_messages"'));
  assert.ok(hook.includes("if (!enabled || paused) return;"));
  assert.ok(hook.includes("schedule(intervalMs)"));
  assert.ok(!hook.includes("localStorage"));
});

test("Settings export strips additional sensitive credential key patterns", () => {
  const source = read("src-tauri/src/commands.rs");
  const start = source.indexOf("pub fn export_settings(");
  const end = source.indexOf("pub async fn export_settings_dialog", start);
  assert.ok(start >= 0 && end > start);
  const body = source.slice(start, end);
  for (const key of ["password", "token", "secret", "credential", "api-key", "api_key", "apikey", "client-id", "client_id", "cookie", "bearer"]) {
    assert.ok(body.includes('!low.contains("' + key + '")'), "Missing redaction for " + key);
  }
});


test("Reliability invariants: Gmail non-blocking OAuth, mid-loop 401 retry, BlueBubbles stream gen, HardwareMonitor hidden guard", () => {
  const integrations = read("src-tauri/src/integrations.rs");
  const gmailHook = read("src/hooks/useGmailInbox.ts");
  const hw = read("src/components/HardwareMonitor.tsx");
  assert.match(integrations, /BB_STREAM_GEN/);
  assert.match(integrations, /GMAIL_OAUTH_IN_PROGRESS/);
  assert.match(integrations, /did_refresh/);
  assert.match(gmailHook, /addEventListener\("online"/);
  assert.match(gmailHook, /const validIds = new Set/);
  assert.match(hw, /document\.hidden/);
  assert.match(hw, /inFlight/);
});

test("Studio UI is shared by all three surfaces and preserves measured notch geometry", () => {
  const studio = read("src/studio.css");
  for (const file of ["src/App.tsx", "src/Dock.tsx", "src/Settings.tsx"]) {
    assert.match(read(file), /import ["']\.\/studio\.css["']/);
  }
  assert.match(read("src/App.tsx"), /const tabHeaderHeight = 64;/);
  assert.match(studio, /height: 64px; flex-basis: 64px;/);
  assert.match(studio, /prefers-reduced-motion:reduce/);
  assert.match(studio, /:root\.light-mode/);
  assert.match(studio, /focus-visible/);
  assert.doesNotMatch(studio, /@import|url\(\s*["']?https?:/i);
});


test("Studio playback supports keyboard seeking and bounded progress", () => {
  const player = read("src/CompactMediaPlayer.tsx");
  assert.match(player, /if \(!isSeekingRef\.current\) commitSeek\(value\)/);
  assert.match(player, /onPointerUp=\{handleSeekEnd\}/);
  assert.match(player, /onPointerCancel=\{cancelSeek\}/);
  assert.match(player, /aria-label=\{t\("media.seek"\)\}/);
  assert.match(player, /Math\.max\(0, Math\.min\(100,/);
  assert.doesNotMatch(player, /rotateY: 90/);
});

test("Dock magnification composes with motion transforms and batches layout reads", () => {
  const dockCss = read("src/Dock.css");
  const dock = read("src/Dock.tsx");
  const studio = read("src/studio.css");
  assert.match(dockCss, /translate: 0 var\(--mag-lift, 0px\)/);
  assert.match(dockCss, /scale: var\(--mag-scale, 1\)/);
  assert.doesNotMatch(dockCss, /transform: translateY\(var\(--mag-lift/);
  assert.match(dock, /items\.forEach\(\(\{ el, centerX \}\)/);
  assert.match(studio, /gaming-mode \.dock-magnify/);
});

test("Notification timeline retains controls, source counts and chronological ordering", () => {
  const panel = read("src/components/NotificationCenter.tsx");
  assert.match(panel, /counts\[f\]/);
  assert.match(panel, /b\.timestampMs - a\.timestampMs/);
  assert.match(panel, /studio-nc-time/);
  assert.match(panel, /onDismiss\(item\)/);
  assert.match(panel, /copyCode\(item\.id, code\)/);
});

test("Orbit is bundled and uses opt-in alternate hotkey with bounded on-demand lifecycle", () => {
  const native = read("src-tauri/src/orbit.rs");
  const hotkeys = read("src-tauri/src/hotkeys.rs");
  assert.match(read("vite.config.ts"), /orbit: "orbit.html"/);
  assert.match(read("src-tauri/src/main_windows.rs"), /orbit::orbit_select/);
  assert.match(native, /get_active_windows\(\)\.await/);
  assert.match(native, /CURRENT_FOREGROUND_FULLSCREEN/);
  assert.match(native, /pid_for\(hwnd\) == Some\(\*p\)/);
  assert.match(native, /window\.destroy\(\)/);
  assert.match(hotkeys, /nectar-orbit-hotkey-enabled/);
  assert.match(hotkeys, /MOD_CONTROL \| MOD_ALT \| MOD_NOREPEAT, VK_SPACE/);
  assert.match(read("src/orbit-main.tsx"), /PAGE_SIZE = 8/);
});

test("Unified settings registry consolidates 7 primary tabs with zero orphaned tab exports", async () => {
  const reg = await import(pathToFileURL(path.join(ROOT, "src/settings/searchIndex.ts")).href);

  // Exactly 7 primary tabs in core (4) + advanced (3) groups
  const tabIds = reg.SETTINGS_REGISTRY.map((t) => t.id);
  assert.deepEqual(tabIds, ["general", "appearance", "notch", "dock", "integrations", "adaptive", "system"]);
  assert.deepEqual(
    reg.SETTINGS_REGISTRY.filter((t) => t.group === "core").map((t) => t.id),
    ["general", "appearance", "notch", "dock"],
  );
  assert.deepEqual(
    reg.SETTINGS_REGISTRY.filter((t) => t.group === "advanced").map((t) => t.id),
    ["integrations", "adaptive", "system"],
  );

  // Unique entry IDs and valid tabs
  const seen = new Set();
  for (const entry of reg.SEARCH_ENTRIES) {
    assert.ok(!seen.has(entry.id), `Duplicate registry entry id: ${entry.id}`);
    seen.add(entry.id);
    assert.ok(tabIds.includes(entry.tab), `Entry ${entry.id} references unknown tab ${entry.tab}`);
  }

  // ProcessesTab and superseded tabs are removed; index.ts has zero orphaned exports
  for (const removed of ["ProcessesTab.tsx", "OverlaysTab.tsx", "AboutTab.tsx", "PerformanceTab.tsx", "DiagnosticsTab.tsx"]) {
    assert.equal(fs.existsSync(path.join(ROOT, "src/settings", removed)), false, `${removed} should be deleted`);
  }
  const indexSrc = read("src/settings/index.ts");
  for (const orphan of ["ProcessesTab", "OverlaysTab", "AboutTab", "PerformanceTab", "DiagnosticsTab"]) {
    assert.ok(!indexSrc.includes(orphan), `Orphaned export ${orphan} found in src/settings/index.ts`);
  }

  // Moved controls live in their consolidated tabs
  const generalSrc = read("src/settings/GeneralTab.tsx");
  const systemSrc = read("src/settings/SystemTab.tsx");
  const integrationsSrc = read("src/settings/IntegrationsTab.tsx");
  const adaptiveSrc = read("src/settings/AdaptiveTab.tsx");
  assert.ok(!generalSrc.includes("ramSaver"), "ramSaver should be moved out of GeneralTab");
  assert.ok(!generalSrc.includes("ramUltra"), "ramUltra should be moved out of GeneralTab");
  assert.ok(systemSrc.includes("ramSaver") && systemSrc.includes("ramUltra"), "ramSaver & ramUltra should live in SystemTab");
  assert.ok(systemSrc.includes("fork.memory.measure"), "Memory snapshot tool should live in SystemTab");
  assert.ok(!integrationsSrc.includes("nectar-adaptive-gaming-enabled"), "int-gaming should be moved out of IntegrationsTab");
  assert.ok(adaptiveSrc.includes("nectar-adaptive-gaming-enabled"), "int-gaming should live in AdaptiveTab");

  // Every SettingRow and data-setting-id across active settings tabs maps to SETTINGS_REGISTRY
  const settingsDir = path.join(ROOT, "src/settings");
  const tsxFiles = fs
    .readdirSync(settingsDir)
    .filter((f) => f.endsWith(".tsx") && f !== "CalendarSyncPage.tsx" && f !== "SettingRow.tsx" && f !== "SettingsSearch.tsx");

  const renderedIds = new Set();
  for (const file of tsxFiles) {
    const src = read(`src/settings/${file}`);
    // Verify every <SettingRow ...> tag includes settingId=
    const rowTags = src.match(/<SettingRow\b[\s\S]*?>/g) ?? [];
    for (const tag of rowTags) {
      assert.match(tag, /\bsettingId=/, `<SettingRow> missing settingId in src/settings/${file}: ${tag.slice(0, 80)}`);
    }
    for (const m of src.matchAll(/\b(?:settingId|data-setting-id)="([^"]+)"/g)) {
      renderedIds.add(m[1]);
      assert.ok(Object.hasOwn(reg.REGISTRY_BY_ID, m[1]), `Rendered settingId "${m[1]}" in src/settings/${file} is missing from SETTINGS_REGISTRY`);
    }
  }
  // Sanity check that we verified a substantial set of rendered controls across all 7 tabs
  assert.ok(renderedIds.size >= 45, `Expected at least 45 rendered settingIds, found ${renderedIds.size}`);
});

test("Settings search engine shares LAZY_LOCALES and ranks all 8 locales including Polish and CJK", async () => {
  const i18nSrc = read("src/i18n.ts");
  const engineSrc = read("src/settings/searchEngine.ts");
  assert.match(i18nSrc, /export const LAZY_LOCALES\b/);
  assert.match(engineSrc, /import\s*\{\s*LAZY_LOCALES\s*\}\s*from\s*["']\.\.\/i18n["']/);

  const reg = await import(pathToFileURL(path.join(ROOT, "src/settings/searchIndex.ts")).href);
  const locales = ["en", "tr", "de", "ar", "es", "fr", "pl", "zh"];
  const cats = Object.fromEntries(locales.map((loc) => [loc, JSON.parse(read(`src/locales/${loc}.json`))]));

  // Compile pure searchEngine helpers with injected registry & catalogs
  const start = engineSrc.indexOf("const CJK_RE");
  const snippet = engineSrc
    .slice(start)
    .replace(/export function loadCatalogs[\s\S]*?\n\}\n/, "")
    .replace(/\bexport\s+/g, "");
  const js = stripTypeScriptTypes(snippet);
  const { normalize, tokenScore, runSearch } = new Function(
    "SEARCH_ENTRIES",
    "TAB_ENTRIES",
    "TAB_KEYS",
    `${js}; return { normalize, tokenScore, runSearch };`,
  )(reg.SEARCH_ENTRIES, reg.TAB_ENTRIES, reg.TAB_KEYS);

  // Polish ł normalization and CJK unspaced substring scoring
  assert.equal(normalize("Wyłącz"), "wylacz");
  assert.ok(tokenScore("剪贴板", normalize("剪贴板历史记录")) >= 0.78, "CJK substring should match unspaced Han text");
  assert.ok(tokenScore("悬停放大", normalize("悬停放大")) === 1, "Exact CJK match should score 1");

  // Representative queries across all 8 locales return ranked hits
  const localeChecks = [
    ["en", "notch", "notch.enabled"],
    ["en", "clipboard", "clipboard.enable"],
    ["en", "orbit", "general.orbit.shortcut"],
    ["en", "magnification", "dock.magnification"],
    ["en", "gmail", "integrations.gmail.enable"],
    ["en", "gaming", "integrations.gaming.enable"],
    ["en", "ram saver", "general.ramSaver"],
    ["en", "memory", "fork.memory.measure"],
    ["zh", "剪贴板", "clipboard.enable"],
    ["zh", "性能", "perf.title"],
    ["zh", "内存", "general.ramSaver"],
    ["zh", "悬停放大", "dock.magnification"],
    ["zh", "游戏", "integrations.gaming.enable"],
    ["pl", "schowka", "clipboard.enable"],
    ["pl", "powiekszenie", "dock.magnification"],
    ["pl", "wydajnosc", "perf.title"],
    ["de", "zwischenablage", "clipboard.enable"],
    ["fr", "presse", "clipboard.enable"],
    ["es", "portapapeles", "clipboard.enable"],
    ["tr", "pano", "clipboard.enable"],
    ["ar", "الحافظة", "clipboard.enable"],
  ];

  for (const [lang, query, expectedId] of localeChecks) {
    const hits = runSearch(cats, lang, query);
    assert.ok(hits.length > 0, `Expected search hits for [${lang}] "${query}"`);
    assert.ok(
      hits.some((h) => h.entry.id === expectedId),
      `Expected [${lang}] "${query}" to include "${expectedId}", got: ${hits.map((h) => h.entry.id).join(", ")}`,
    );
  }
});

test("locales: all 8 locale files contain unified settings, Orbit, Dock magnification, Gmail, and System keys", () => {
  const required = [
    "tabs.system",
    "general.orbit.section",
    "general.orbit.shortcut",
    "general.orbit.shortcut.desc",
    "general.orbit.open",
    "dock.iconSize",
    "dock.iconSize.desc",
    "dock.magnification",
    "dock.magnification.desc",
    "dock.magnificationScale",
    "dock.magnificationScale.desc",
    "integrations.gmail.title",
    "integrations.gmail.enable",
    "integrations.gmail.desc",
    "system.memory.group",
    "system.profile.group",
    "system.telemetry.group",
    "system.diagnostics.group",
    "system.about.group",
  ];
  for (const loc of ["en", "ar", "de", "es", "fr", "pl", "tr", "zh"]) {
    const data = JSON.parse(read(`src/locales/${loc}.json`));
    for (const k of required) {
      assert.ok(typeof data[k] === "string" && data[k].length > 0, `Missing ${k} in ${loc}.json`);
    }
  }
});

