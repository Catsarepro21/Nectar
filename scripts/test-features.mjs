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
  const intWithoutExplicitMarkRead = intCodeOnly.replace(
    /#\[tauri::command\][\s\S]*?pub async fn bluebubbles_mark_chat_read\([\s\S]*?\n\}/,
    ""
  );
  assert.ok(intCodeOnly.includes("pub async fn bluebubbles_mark_chat_read("));
  assert.ok(
    !intWithoutExplicitMarkRead.includes("/read"),
    "BlueBubbles code must never send automatic read receipts outside explicit mark-read command"
  );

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
  assert.doesNotMatch(ws, /SetWindowsHookEx/);
  assert.match(ws, /pub fn stop_hook\(/);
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
  const policy = read("src-tauri/src/settings_policy.rs");
  for (const key of ["password", "token", "secret", "credential", "api-key", "api_key", "apikey", "client-id", "client_id", "cookie", "bearer", "caldav", "weather-lat", "weather-lon", "weather-city", "location"]) {
    assert.ok(policy.includes('"' + key + '"'), "Missing sensitive pattern for " + key);
  }
  for (const forbidden of ["nectar-caldav-url", "nectar-caldav-username", "nectar-caldav-enabled", "nectar-agent-api", "nectar-update-channel", "nectar-auto-update", "nectar-ping-host", "nectar-weather-city", "nectar-weather-lat", "nectar-weather-lon"]) {
    const start = policy.indexOf("pub const PORTABLE_KEYS");
    const end = policy.indexOf("];", start);
    assert.ok(start >= 0 && end > start);
    const allowlist = policy.slice(start, end);
    assert.ok(!allowlist.includes('"' + forbidden + '"'), "Forbidden key in PORTABLE_KEYS: " + forbidden);
  }
  for (const file of ["src-tauri/src/commands.rs", "src-tauri/src/linux/commands.rs"]) {
    const source = read(file);
    assert.ok(source.includes("crate::settings_policy::filter_for_export"), file + " must use filter_for_export");
    assert.ok(source.includes("crate::settings_policy::merge_imported"), file + " must use merge_imported");
  }
  const diagnostics = read("src-tauri/src/diagnostics.rs");
  assert.ok(diagnostics.includes("crate::settings_policy::is_sensitive_key"), "diagnostics.rs must use settings_policy::is_sensitive_key");

  const caldav = read("src-tauri/src/caldav.rs");
  assert.ok(caldav.includes("fn keyring_account(url: &str, username: &str)"), "caldav.rs must key credentials by origin and username");
  assert.ok(caldav.includes("fn entry(url: &str, username: &str)"), "caldav::entry must take url and username");
  assert.ok(caldav.includes("is_loopback_host"), "caldav::normalize_base must restrict plain HTTP to loopback hosts");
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
  assert.match(read("src/App.tsx"), /const tabHeaderHeight = 38;/);
  assert.match(studio, /height: 38px; flex-basis: 38px;/);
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

function loadTsModule(rel, exportNames) {
  const src = read(rel).replace(/\bexport\s+/g, "");
  const js = stripTypeScriptTypes(src);
  return new Function(`${js}; return { ${exportNames.join(", ")} };`)();
}

test("musicThemeCache (64) and solidIconCache (256) use compact FNV-1a hash keys with LRU eviction", () => {
  const { hashCacheKey, HashedLruCache } = loadTsModule("src/utils/boundedCache.ts", [
    "hashCacheKey",
    "HashedLruCache",
  ]);

  // musicThemeCache cap = 64
  const musicCache = new HashedLruCache(64);
  const base64Prefix = "data:image/png;base64," + "A".repeat(4096);
  const firstTrack = `${base64Prefix}-track-0`;
  musicCache.set(firstTrack, { accent: "#111111" });
  for (let i = 1; i < 64; i++) {
    musicCache.set(`${base64Prefix}-track-${i}`, { accent: `#0000${i.toString(16).padStart(2, "0")}` });
  }
  assert.equal(musicCache.size, 64);

  // Touch track-0 so track-1 becomes least-recently-used.
  assert.deepEqual(musicCache.get(firstTrack), { accent: "#111111" });
  musicCache.set(`${base64Prefix}-track-64`, { accent: "#ffffff" });
  assert.equal(musicCache.size, 64);
  assert.equal(musicCache.has(firstTrack), true);
  assert.equal(musicCache.has(`${base64Prefix}-track-1`), false);
  assert.equal(musicCache.has(`${base64Prefix}-track-64`), true);

  // Keys must be compact hashes (<length>:<16-hex>), never raw base64 payloads.
  for (const key of musicCache.keys()) {
    assert.match(key, /^\d+:[0-9a-f]{16}$/);
    assert.ok(key.length < 32, `Expected compact key, got length ${key.length}`);
    assert.ok(!key.includes("data:image/"));
  }
  assert.equal(hashCacheKey(firstTrack), hashCacheKey(firstTrack));

  // solidIconCache cap = 256
  const solidCache = new HashedLruCache(256);
  for (let i = 0; i < 310; i++) {
    solidCache.set(`${base64Prefix}-icon-${i}`, i % 2 === 0);
  }
  assert.equal(solidCache.size, 256);
  assert.equal(solidCache.has(`${base64Prefix}-icon-0`), false);
  assert.equal(solidCache.has(`${base64Prefix}-icon-53`), false);
  assert.equal(solidCache.has(`${base64Prefix}-icon-54`), true);
  assert.equal(solidCache.has(`${base64Prefix}-icon-309`), true);
  for (const key of solidCache.keys()) {
    assert.match(key, /^\d+:[0-9a-f]{16}$/);
  }
});

test("Dock poll pruning removes closed window icons and previewOrder entries and caps iconsRef at 256", () => {
  const { pruneDockCaches, nextPreviewOrder } = loadTsModule("src/utils/boundedCache.ts", [
    "pruneDockCaches",
    "nextPreviewOrder",
  ]);
  const isHost = (p) => p.toLowerCase().includes("chrome.exe") || p.toLowerCase().includes("msedge.exe");

  const icons = {
    "C:\\Apps\\pinned.exe": "data:image/png;base64,pinned",
    "C:\\Apps\\app1.exe": "data:image/png;base64,app1",
    "C:\\Apps\\app1.exe-1001": "data:image/png;base64,w1001",
    "C:\\Apps\\app2.exe-1002": "data:image/png;base64,w1002",
    "C:\\Apps\\app3.exe-1003": "data:image/png;base64,w1003",
  };
  const previewOrder = new Map([
    [1001, 0],
    [1002, 1],
    [1003, 2],
  ]);
  const pinnedApps = [{ path: "C:\\Apps\\pinned.exe", name: "Pinned" }];
  const runningApps = [
    { path: "C:\\Apps\\app1.exe", name: "App 1", hwnd: 1001, all_hwnds: [[1001, "App 1"]] },
  ];

  // Next poll after windows 1002 and 1003 close.
  pruneDockCaches(icons, previewOrder, runningApps, pinnedApps, isHost, 256);

  assert.equal(icons["C:\\Apps\\pinned.exe"], "data:image/png;base64,pinned");
  assert.equal(icons["C:\\Apps\\app1.exe"], "data:image/png;base64,app1");
  assert.equal(icons["C:\\Apps\\app1.exe-1001"], "data:image/png;base64,w1001");
  assert.equal("C:\\Apps\\app2.exe-1002" in icons, false);
  assert.equal("C:\\Apps\\app3.exe-1003" in icons, false);
  assert.deepEqual([...previewOrder.keys()], [1001]);
  assert.equal(nextPreviewOrder(previewOrder), 1);

  // Exceed 256 entries in iconsRef and verify cap is enforced while keeping live pinned/active paths.
  for (let i = 0; i < 320; i++) {
    icons[`C:\\Temp\\stale_${i}.exe`] = `data:image/png;base64,${i}`;
  }
  pruneDockCaches(icons, previewOrder, runningApps, pinnedApps, isHost, 256);
  assert.equal(Object.keys(icons).length, 256);
  assert.equal(icons["C:\\Apps\\pinned.exe"], "data:image/png;base64,pinned");
  assert.equal(icons["C:\\Apps\\app1.exe-1001"], "data:image/png;base64,w1001");
});

test("timerChime closes AudioContext after playback, clears ref, suspends on pause/reset, and recreates cleanly", () => {
  const src = read("src/utils/timerChime.ts").replace(/\bexport\s+/g, "");
  const js = stripTypeScriptTypes(src);

  const createdContexts = [];
  const timers = new Map();
  let nextTimerId = 1;

  class MockAudioContext {
    constructor() {
      this.state = "running";
      this.currentTime = 0;
      this.destination = {};
      this.suspendCount = 0;
      this.resumeCount = 0;
      this.closeCount = 0;
      this.oscillatorsStarted = 0;
      createdContexts.push(this);
    }
    resume() {
      this.resumeCount++;
      this.state = "running";
      return Promise.resolve();
    }
    suspend() {
      this.suspendCount++;
      this.state = "suspended";
      return Promise.resolve();
    }
    close() {
      this.closeCount++;
      this.state = "closed";
      return Promise.resolve();
    }
    createGain() {
      return {
        gain: {
          value: 0,
          setValueAtTime() {},
          exponentialRampToValueAtTime() {},
        },
        connect() {},
      };
    }
    createOscillator() {
      const ctx = this;
      return {
        type: "sine",
        frequency: { value: 0 },
        connect() {},
        start() {
          ctx.oscillatorsStarted++;
        },
        stop() {},
      };
    }
  }

  const fakeSetTimeout = (fn, delay) => {
    const id = nextTimerId++;
    timers.set(id, { fn, delay });
    return id;
  };
  const fakeClearTimeout = (id) => {
    timers.delete(id);
  };

  const mod = new Function(
    "AudioContext",
    "setTimeout",
    "clearTimeout",
    `${js}; return { getTimerChimeCtx, suspendTimerChimeCtx, closeTimerChimeCtx, playTimerChime, getActiveTimerChimeCtx };`
  )(MockAudioContext, fakeSetTimeout, fakeClearTimeout);

  // Start unlocks context; Pause suspends it; Resume resumes it.
  const ctx1 = mod.getTimerChimeCtx();
  assert.equal(createdContexts.length, 1);
  assert.equal(ctx1.state, "running");

  mod.suspendTimerChimeCtx();
  assert.equal(ctx1.state, "suspended");
  assert.equal(ctx1.suspendCount, 1);

  mod.getTimerChimeCtx();
  assert.equal(ctx1.state, "running");
  assert.equal(ctx1.resumeCount, 1);

  // playTimerChime starts oscillators and schedules close after 2000ms.
  mod.playTimerChime();
  assert.equal(ctx1.oscillatorsStarted, 6);
  assert.equal(timers.size, 1);
  const [firstTimerId, firstTimer] = [...timers.entries()][0];
  assert.equal(firstTimer.delay, 2000);

  // Re-triggering chime before 2s cancels the pending close and reschedules.
  mod.playTimerChime();
  assert.equal(timers.has(firstTimerId), false);
  assert.equal(timers.size, 1);
  assert.equal(ctx1.closeCount, 0);

  // Fire the 2s close timer: context closes and module reference is cleared.
  const [, activeTimer] = [...timers.entries()][0];
  timers.clear();
  activeTimer.fn();
  assert.equal(ctx1.closeCount, 1);
  assert.equal(ctx1.state, "closed");
  assert.equal(mod.getActiveTimerChimeCtx(), null);

  // Next timer start creates a brand new AudioContext cleanly.
  const ctx2 = mod.getTimerChimeCtx();
  assert.equal(createdContexts.length, 2);
  assert.notEqual(ctx2, ctx1);
  assert.equal(ctx2.state, "running");

  // Unmount closes any live context immediately.
  mod.closeTimerChimeCtx();
  assert.equal(ctx2.closeCount, 1);
  assert.equal(ctx2.state, "closed");
  assert.equal(mod.getActiveTimerChimeCtx(), null);
});

test("Bounded caches, pruning, and AudioContext cleanup are wired across frontend and backend", () => {
  const app = read("src/App.tsx");
  const dock = read("src/Dock.tsx");
  const stateRs = read("src-tauri/src/state.rs");
  const utilsRs = read("src-tauri/src/utils.rs");
  const commandsRs = read("src-tauri/src/commands.rs");
  const servicesRs = read("src-tauri/src/services.rs");
  const orbitRs = read("src-tauri/src/orbit.rs");
  const linuxStateRs = read("src-tauri/src/linux/state.rs");

  assert.match(app, /new HashedLruCache<ArtTheme>\(64\)/);
  assert.match(app, /suspendTimerChimeCtx\(\)/);
  assert.match(app, /closeTimerChimeCtx\(\)/);
  assert.match(dock, /new HashedLruCache<boolean>\(256\)/);
  assert.match(dock, /pruneDockCaches\(/);
  assert.match(dock, /capRecordEntries\(iconsRef\.current, 256\)/);

  assert.match(stateRs, /ICON_CACHE: OnceLock<Mutex<HashMap<String, \(String, i64\)>>>/);
  assert.match(stateRs, /PROCESS_NAME_CACHE: OnceLock<Mutex<HashMap<String, \(Option<String>, i64\)>>>/);
  assert.doesNotMatch(utilsRs, /static CACHE:/);
  assert.match(utilsRs, /PROCESS_NAME_CACHE/);
  assert.match(commandsRs, /icon_cache_to_plain_map/);
  assert.match(commandsRs, /icon_cache_from_plain_map/);
  assert.match(commandsRs, /prune_focus_timestamps_with_live_set/);
  assert.match(servicesRs, /record_focus_timestamp_and_prune/);
  assert.match(orbitRs, /prune_focus_timestamps_with_live_set/);
  assert.match(linuxStateRs, /ICON_CACHE: OnceLock<Mutex<HashMap<String, \(String, i64\)>>>/);
});


test("Idle animations are bounded and nested backdrop-filter layers are flattened", () => {
  const appTsx = read("src/App.tsx");
  const appCss = read("src/App.css");
  const dockCss = read("src/Dock.css");
  const studioCss = read("src/studio.css");
  const surfacesCss = read("src/surfaces.css");
  const settingsCss = read("src/Settings.css");
  const calendarCss = read("src/Calendar.css");
  const nectarDropCss = read("src/nectar-drop/nectarDrop.css");

  // 1. UpdateActivity uses finite repeat instead of Infinity
  const updateActivityMatch = appTsx.match(/function UpdateActivity\(\)\s*\{[\s\S]*?\n\}/);
  assert.ok(updateActivityMatch, "UpdateActivity function must exist in src/App.tsx");
  assert.doesNotMatch(updateActivityMatch[0], /repeat:\s*Infinity/);
  assert.match(updateActivityMatch[0], /repeat:\s*\d+/);

  // 2. .agent-dot animations are finite and disabled in eco mode and reduced motion
  const agentDotSection = appCss.match(/\.agent-dot\.working[\s\S]*?\.agent-panel\s*\{/);
  assert.ok(agentDotSection, ".agent-dot animation section must exist in src/App.css");
  assert.doesNotMatch(agentDotSection[0], /animation:[^;]*infinite/);
  assert.match(appCss, /:root\[data-perf-profile="eco"\]\s+\.agent-dot\s*\{[^}]*animation:\s*none/s);
  assert.match(appCss, /@media\s*\(prefers-reduced-motion:\s*reduce\)\s*\{[^}]*\.agent-dot\s*\{[^}]*animation:\s*none/s);

  // 3. Nectar Drop radar rings are finite and animations stop in gaming/eco mode
  assert.doesNotMatch(nectarDropCss, /\.nd-radar--scanning\s+\.nd-radar-ring\s*\{[^}]*infinite/);
  assert.match(nectarDropCss, /:root\.gaming-mode\s+\.nd-radar--scanning\s+\.nd-radar-ring/);
  assert.match(nectarDropCss, /:root\[data-perf-profile="eco"\]\s+\.nd-radar--scanning\s+\.nd-radar-ring/);

  // 4. Visualizer has no duplicate will-change and gates will-change on .is-playing
  const barRule = appCss.match(/\.visualizer-horizontal\s+\.bar-horizontal\s*\{[^}]*\}/);
  assert.ok(barRule, ".visualizer-horizontal .bar-horizontal rule must exist");
  assert.doesNotMatch(barRule[0], /will-change\s*:/);
  assert.match(appCss, /\.visualizer-horizontal\.is-playing\s+\.bar-horizontal\s*\{[^}]*will-change:\s*transform/);
  assert.match(appTsx, /className=\{`visualizer-horizontal\$\{isPlaying \? " is-playing" : ""\}`\}/);

  // 5. .album-art-glow-bg is gated on isPlaying || isHovered and hidden in gaming/eco mode
  assert.match(appTsx, /settingsCompactGlowEnabled\s*&&\s*\(isPlaying\s*\|\|\s*isHovered\)/);
  assert.match(appCss, /:root\.gaming-mode\s+\.album-art-glow-bg/);
  assert.match(appCss, /:root\[data-perf-profile="eco"\]\s+\.album-art-glow-bg/);

  // 6. Resting drop-shadow removed from Dock icon images; gaming/eco modes clear filter
  const dockImgRule = dockCss.match(/\.dock-icon\s+img\s*\{[^}]*\}/);
  assert.ok(dockImgRule, ".dock-icon img rule must exist in src/Dock.css");
  assert.doesNotMatch(dockImgRule[0], /filter:\s*drop-shadow/);
  assert.doesNotMatch(studioCss, /:root\s+\.dock\s+\.dock-icon-wrapper\s+\.dock-icon\s+img:not\(\.nectar-icon-img\)\s*\{[^}]*drop-shadow/);
  assert.match(dockCss, /\.dock-icon-wrapper:hover\s+\.dock-icon\s+img:not\(\.nectar-icon-img\)\s*\{[^}]*filter:\s*drop-shadow/);
  assert.match(dockCss, /:root\.gaming-mode\s+\.dock\s+\*[\s\S]*?filter:\s*none\s*!important/);
  assert.match(dockCss, /:root\[data-perf-profile="eco"\]\s+\.dock\s+\*[\s\S]*?filter:\s*none\s*!important/);

  // 7. Nested .liquid-glass-panel blur is flattened inside .settings-container and .cw, while standalone keeps blur
  assert.match(surfacesCss, /\.liquid-glass-panel\s*\{[^}]*backdrop-filter:\s*blur\(/s);
  assert.match(surfacesCss, /\.settings-container\s+\.liquid-glass-panel,\s*\.cw\s+\.liquid-glass-panel\s*\{[^}]*backdrop-filter:\s*none/s);

  // 8. Nested popover blur removed from .city-dropdown, .dropdown-menu, and .cw-hover
  for (const [label, css, selector] of [
    ["Settings .city-dropdown", settingsCss, /\.city-dropdown\s*\{[^}]*\}/],
    ["Settings .dropdown-menu", settingsCss, /\.dropdown-menu\s*\{[^}]*\}/],
    ["Calendar .cw-hover", calendarCss, /\.cw-hover\s*\{[^}]*\}/],
  ]) {
    const match = css.match(selector);
    assert.ok(match, `${label} rule must exist`);
    assert.doesNotMatch(match[0], /backdrop-filter:\s*blur\(/, `${label} must not nest backdrop-filter blur`);
  }

  // 9. Eco profile disables root backdrop-filter across Settings, Calendar, surfaces, and Nectar Drop
  assert.match(settingsCss, /:root\[data-perf-profile="eco"\]\s+\.settings-container\s*\{[^}]*backdrop-filter:\s*none/s);
  assert.match(calendarCss, /:root\[data-perf-profile="eco"\]\s+\.cw\s*\{[^}]*backdrop-filter:\s*none/s);
  assert.match(surfacesCss, /:root\[data-perf-profile="eco"\]\s+\.liquid-glass-panel\s*\{[^}]*backdrop-filter:\s*none/s);
  assert.match(nectarDropCss, /:root\[data-perf-profile="eco"\]\s+\.nd-shell\s*\{[^}]*backdrop-filter:\s*none/s);
});



test("Shared settings bus deduplicates concurrent reads and native keyboard dispatch", () => {
  const sync = read("src/hooks/useSettingsSync.ts");
  const services = read("src-tauri/src/services.rs");
  const ws = read("src-tauri/src/win_search.rs");
  assert.match(sync, /export function loadSettings\(/);
  assert.match(sync, /export function subscribeSettingsChanges\(/);
  assert.match(sync, /\.finally\(\(\) =>/);
  assert.match(sync, /invalidateSettingsCache\(\)/);
  assert.match(services, /win_search::handle_keyboard_event/);
  assert.doesNotMatch(ws, /SetWindowsHookEx/);
  assert.match(services, /if !is_top_level_window_event\(hwnd, id_object, id_child\) \{ return; \}/);
});


test("Guarded surface timers park without wakeups and resume without overlapping work", async () => {
  const js = stripTypeScriptTypes(read("src/hooks/visibleInterval.ts").replace(/\bexport\s+/g, ""));
  const timers = new Map();
  let timerId = 0;
  const listeners = new Set();
  const document = { hidden: false, addEventListener: (_event, fn) => listeners.add(fn), removeEventListener: (_event, fn) => listeners.delete(fn) };
  const setTimeout = (fn, delay) => { const id = ++timerId; timers.set(id, { fn, delay }); return id; };
  const clearTimeout = (id) => timers.delete(id);
  const scheduler = new Function("document", "setTimeout", "clearTimeout", js + "; return { setGuardedInterval, setSurfacePaused, scheduleMinuteAligned };")(document, setTimeout, clearTimeout);
  let calls = 0;
  let resolveWork;
  const stop = scheduler.setGuardedInterval(() => { calls++; return new Promise(resolve => { resolveWork = resolve; }); }, 500, { immediate: true });
  assert.equal(calls, 1);
  assert.equal(timers.size, 0);
  scheduler.setSurfacePaused(true);
  scheduler.setSurfacePaused(false);
  assert.equal(calls, 1, "resume must not overlap outstanding work");
  resolveWork();
  await Promise.resolve();
  assert.equal(calls, 2, "resume should trigger exactly one follow-up");
  resolveWork();
  await Promise.resolve();
  assert.equal(timers.size, 1);
  scheduler.setSurfacePaused(true);
  assert.equal(timers.size, 0, "hidden surface must have no scheduled wakeup");
  stop();
  assert.equal(listeners.size, 0, "last interval must remove visibility listener");
  scheduler.setSurfacePaused(false);
  let minuteCalls = 0;
  const stopClock = scheduler.scheduleMinuteAligned(() => { minuteCalls++; });
  await Promise.resolve();
  assert.equal(minuteCalls, 1);
  assert.equal(timers.size, 1);
  const { delay } = [...timers.values()][0];
  assert.ok(delay > 0 && delay <= 60000);
  document.hidden = true;
  for (const fn of listeners) fn();
  assert.equal(timers.size, 0);
  document.hidden = false;
  for (const fn of listeners) fn();
  await Promise.resolve();
  assert.equal(minuteCalls, 2);
  stopClock();
  assert.equal(timers.size, 0);
  assert.equal(listeners.size, 0);
});

test("Orbit radial view is transparent and shares theme tokens while preserving list mode", () => {
  const main = read("src/orbit-main.tsx");
  const css = read("src/orbit.css");
  assert.match(main, /import "\.\/surfaces\.css"/);
  assert.match(main, /orbit-radial/);
  assert.match(main, /setList\(v=>!v\)/);
  assert.match(css, /\.orbit\.orbit-radial[\s\S]*?background:\s*transparent/);
  assert.match(css, /\.orbit-radial \.orbit-header, \.orbit-radial \.orbit-footer \{ display: none; \}/);
  assert.match(css, /--nectar-bg-panel/);
});


test("Abyssal Mist tokens, presets, grouped Settings sidebar, and CSS bugfixes hold", () => {
  const tokens = read("src/tokens.css");
  const tokensCode = tokens.replace(/\/\*[\s\S]*?\*\//g, "");
  assert.match(tokensCode, /--nectar-surface-canvas/);
  assert.match(tokensCode, /--nectar-radius-shell/);
  assert.doesNotMatch(tokensCode, /@import|url\(\s*["']?https?:/i);
  for (const file of ["src/App.tsx", "src/Dock.tsx", "src/Settings.tsx"]) {
    assert.match(read(file), /import ["']\.\/tokens\.css["']/);
  }
  const theme = read("src/theme.ts");
  for (const preset of ["AbyssalMist", "DeepAbyssal", "DaylightSea"]) {
    assert.ok(theme.includes(`name: "${preset}"`), `Missing preset ${preset}`);
  }
  const appCss = read("src/App.css");
  assert.doesNotMatch(appCss, /fonts\.googleapis\.com/);
  const settingsCss = read("src/Settings.css");
  assert.doesNotMatch(settingsCss, /\.3scubic-bezier/);
  const adaptiveTab = read("src/settings/AdaptiveTab.tsx");
  assert.doesNotMatch(adaptiveTab, /toggle-slider/);
  for (const code of ["en", "ar", "de", "es", "fr", "pl", "tr", "zh"]) {
    const loc = JSON.parse(read(`src/locales/${code}.json`));
    for (const k of ["appearance.preset.abyssalmist", "calendar.view.tasks", "adaptive.localAi.title"]) {
      assert.ok(typeof loc[k] === "string" && loc[k].length > 0, `Missing ${k} in ${code}.json`);
    }
  }
});

test("Local AI advisor enforces loopback-only endpoints, allowlisted RGB effects, and strict JSON", () => {
  const normalizeLoopbackEndpoint = loadTsFunction(
    "src/adaptive/localAiAdvisor.ts",
    "export function normalizeLoopbackEndpoint",
    "export function loadLocalAiConfig",
    "normalizeLoopbackEndpoint",
  );
  assert.equal(normalizeLoopbackEndpoint("http://127.0.0.1:11434/v1/"), "http://127.0.0.1:11434/v1");
  assert.equal(normalizeLoopbackEndpoint("http://localhost:8080/v1"), "http://localhost:8080/v1");
  assert.equal(normalizeLoopbackEndpoint("https://evil.example.com/v1"), null);
  assert.equal(normalizeLoopbackEndpoint("http://192.168.1.50:11434/v1"), null);

  const parseLocalAiAdvice = loadTsFunction(
    "src/adaptive/localAiAdvisor.ts",
    "export function parseLocalAiAdvice",
    "export async function testLocalAiConnection",
    "parseLocalAiAdvice",
  );
  const parsed = parseLocalAiAdvice(
    '```json\n{"shouldNudge":true,"nudgeMessage":"Finish lab report","rgbEffect":"aurora wave"}\n```',
    ["Aurora Wave", "Quiet Rain"],
  );
  assert.deepEqual(parsed, {
    shouldNudge: true,
    nudgeMessage: "Finish lab report",
    rgbEffect: "Aurora Wave",
  });
  const blocked = parseLocalAiAdvice(
    '{"shouldNudge":false,"nudgeMessage":null,"rgbEffect":"rm -rf /"}',
    ["Aurora Wave"],
  );
  assert.equal(blocked.rgbEffect, null);
});

test("Google Tasks adapter locks origin and merges remote tasks with local todos", () => {
  const safeGoogleTasksUrl = loadTsFunction(
    "src/integrations/googleTasks.ts",
    "export const GOOGLE_TASKS_API_ORIGIN",
    "export function mapGoogleTaskToTodo",
    "safeGoogleTasksUrl",
  );
  assert.equal(
    safeGoogleTasksUrl("/tasks/v1/lists/@default/tasks"),
    "https://tasks.googleapis.com/tasks/v1/lists/@default/tasks",
  );
  assert.equal(safeGoogleTasksUrl("https://evil.example/tasks/v1/"), null);
  assert.equal(safeGoogleTasksUrl("/other/path"), null);
});


test("Google Tasks Rust commands, panel registry, SignalRGB effect picker, and CI workflow exist", () => {
  const intRs = read("src-tauri/src/integrations.rs");
  assert.ok(intRs.includes("https://www.googleapis.com/auth/tasks"));
  assert.ok(intRs.includes("pub async fn google_tasks_list"));
  assert.ok(intRs.includes("pub async fn google_tasks_add"));
  assert.ok(intRs.includes("pub async fn google_tasks_set_completed"));
  const winMain = read("src-tauri/src/main_windows.rs");
  assert.ok(winMain.includes("integrations::google_tasks_list"));
  const linuxApp = read("src-tauri/src/linux/app.rs");
  assert.ok(linuxApp.includes("crate::integrations::google_tasks_list"));

  const registry = read("src/panels/registry.ts");
  assert.ok(registry.includes("STUDIO_TAB_ICONS"));
  assert.ok(registry.includes("NOTCH_PANEL_REGISTRY"));
  assert.match(read("src/App.tsx"), /from ["']\.\/panels\/registry["']/);

  const adaptiveTab = read("src/settings/AdaptiveTab.tsx");
  assert.ok(adaptiveTab.includes("signalrgb_list_effects"));
  assert.ok(adaptiveTab.includes('id="nectar-signalrgb-effects"'));

  const ci = read(".github/workflows/ci.yml");
  assert.ok(ci.includes("pull_request:"));
  assert.ok(ci.includes("bunx tsc --noEmit"));
  assert.ok(ci.includes("cargo test"));
});


test("v1.12.1 fixes: Launch at Login, Orbit lock-free hook, right-side dock utilities, Thin Line mode, and Notch-only toasts", () => {
  const startupRs = read("src-tauri/src/startup.rs");
  assert.match(startupRs, /pub const PORTABLE_DEV:\s*bool\s*=\s*false;/);
  const generalTab = read("src/settings/GeneralTab.tsx");
  assert.ok(generalTab.includes("onChange={toggleAutostart}"));

  const holdRs = read("src-tauri/src/orbit/hold.rs");
  assert.ok(holdRs.includes("ORBIT_ALT_TAB_ENABLED"));
  const orbitRs = read("src-tauri/src/orbit.rs");
  assert.ok(orbitRs.includes('title == "Settings"'));

  const dockTsx = read("src/Dock.tsx");
  assert.ok(dockTsx.includes("renderUtilityBtn"));
  const dockCss = read("src/Dock.css");
  assert.ok(dockCss.includes(".dock-utility-btn"));
  assert.match(dockCss, /\.dock-clock-pill[\s\S]*?tabular-nums/);

  const appTsx = read("src/App.tsx");
  assert.ok(appTsx.includes("isThinLine"));
  assert.ok(appTsx.includes("set_windows_toast_suppression"));
  const nclk = read("src/components/NotchClock.tsx");
  assert.ok(nclk.includes("<NotchTasks"));
});


test("v1.12.1 part 2 fixes: split-view layout, single-step wheel, BlueBubbles fallback, full-size Recycle Bin & reorderable utilities", () => {
  const appTsx = read("src/App.tsx");
  assert.ok(appTsx.includes("WHEEL_STEP_COOLDOWN_MS"));
  assert.ok(appTsx.includes("timer-column-wrap"));

  const dockTsx = read("src/Dock.tsx");
  assert.ok(dockTsx.includes("data-dock-recycle"));
  assert.ok(dockTsx.includes("moveUtilityLeft"));

  const intRs = read("src-tauri/src/integrations.rs");
  assert.ok(intRs.includes("read_bluebubbles_password"));
});


test("one-click update action in Settings About tab", () => {
  const aboutTsx = read("src/settings/AboutTab.tsx");
  assert.ok(aboutTsx.includes("handleOneClickUpdate"));
  assert.ok(aboutTsx.includes('invoke("install_update")'));
});


test("Recycle Bin has colored liquid-glass SVG and lid hover/drop animation", () => {
  const dockTsx = read("src/Dock.tsx");
  const dockCss = read("src/Dock.css");
  assert.ok(dockTsx.includes("nectarBinBodyGrad"));
  assert.ok(dockTsx.includes("nectar-bin-lid"));
  assert.ok(dockCss.includes("nectarBinDropPulse"));
});


test("Orbit preview fallback capture and slightly larger center thumbnail", () => {
  const orbTsx = read("src/orbit-main.tsx");
  const orbCss = read("src/orbit.css");
  const utilsSrc = read("src-tauri/src/utils.rs");
  assert.ok(orbTsx.includes("capture_window_thumbnail"));
  assert.ok(orbCss.includes("height: 106px"));
  assert.ok(!utilsSrc.includes("TOTAL.load(Ordering::Relaxed) >= 12"));
});


test("Release workflow stages companion next to nectar.exe when built", () => {
  const relYml = read(".github/workflows/release.yml");
  assert.ok(relYml.includes("Stage NekoDrop companion next to release binary"));
  assert.ok(relYml.includes("companion"));
});


test("bundled fixes: Orbit startup Alt+Tab sync & fast commit, Dynamic Island notification banner, native 3D Recycle Bin file drop, Tailscale BlueBubbles & single install_update", () => {
  const utilsRs = read("src-tauri/src/utils.rs");
  assert.ok(utilsRs.includes("ORBIT_ALT_TAB_ENABLED.store(orbit_alt_tab"));
  assert.ok(utilsRs.includes("WGC_WINDOW_COOLDOWN_MS: i64 = 30_000"));

  const holdRs = read("src-tauri/src/orbit/hold.rs");
  assert.ok(holdRs.includes("session.finish(Phase::Committed)"));

  const notifRs = read("src-tauri/src/notifications.rs");
  assert.ok(notifRs.includes("PushNotifications"));
  assert.ok(notifRs.includes("WM_SETTINGCHANGE"));

  const shelfRs = read("src-tauri/src/shelf.rs");
  assert.ok(shelfRs.includes("dock-file-drop"));

  const cmdRs = read("src-tauri/src/commands.rs");
  assert.ok(cmdRs.includes("pub async fn get_recycle_bin_state"));
  assert.ok(cmdRs.includes("pub async fn recycle_files"));
  assert.ok(cmdRs.includes("pub async fn empty_recycle_bin"));

  const intRs = read("src-tauri/src/integrations.rs");
  assert.ok(intRs.includes("is_tailscale_cgnat_ipv4"));

  const appTsx = read("src/App.tsx");
  assert.ok(appTsx.includes("<NotchNotificationBanner"));
  assert.ok(appTsx.includes("pushNotifBanner"));

  const dockTsx = read("src/Dock.tsx");
  assert.ok(dockTsx.includes("get_recycle_bin_state"));
  assert.ok(dockTsx.includes("recycle_files"));
  assert.ok(dockTsx.includes("dock-recycle-3d-img"));

  const aboutTsx = read("src/settings/AboutTab.tsx");
  assert.ok(!aboutTsx.includes("installUpdate();"));
});


test("QoL and UI improvements: DND persistence/sync, Settings deep-linking & Ctrl+K, Hardware load/thermal states, Clipboard clear & Tasks progress", () => {
  const cmdRs = read("src-tauri/src/commands.rs");
  assert.ok(cmdRs.includes(".0 as u16"));

  const appTsx = read("src/App.tsx");
  assert.ok(appTsx.includes("nectar-dnd-changed"));

  const settingsTsx = read("src/Settings.tsx");
  assert.ok(settingsTsx.includes("validTabs.has(e.payload)"));

  const searchTsx = read("src/settings/SettingsSearch.tsx");
  assert.ok(searchTsx.includes('e.key.toLowerCase() === "k"'));

  const hwTsx = read("src/components/HardwareMonitor.tsx");
  assert.ok(hwTsx.includes("hw-level--"));
  assert.ok(hwTsx.includes("hw-temp--"));

  const clipTsx = read("src/components/NotchClipboard.tsx");
  assert.ok(clipTsx.includes("clip-search-clear"));

  const tasksTsx = read("src/components/NotchTasks.tsx");
  assert.ok(tasksTsx.includes("notch-task-progress"));
});

test("fix recycle bin menu hit-test, notch scroll tab order, auto-expanding clickable notch notifications, and NekoDrop global file drag in notch", () => {
  const dockTsx = read("src/Dock.tsx");
  const appTsx = read("src/App.tsx");
  const notchLiveBannerTsx = read("src/components/NotchLiveBanner.tsx");
  const appCss = read("src/App.css");
  const notifRs = read("src-tauri/src/notifications.rs");
  const servicesRs = read("src-tauri/src/services.rs");
  const mainWinRs = read("src-tauri/src/main_windows.rs");
  const linuxAppRs = read("src-tauri/src/linux/app.rs");

  // 1. Recycle Bin context menu hoisted + registered with set_menu_open hit-testing
  assert.ok(dockTsx.includes("recycleMenuRef"));
  assert.ok(dockTsx.includes("|| !!recycleMenu ||"));
  assert.ok(dockTsx.includes("else if (recycleMenu && recycleMenuRef.current)"));

  // 2. Notch scroll aligns with visual tab order and normalizes wheel deltas
  assert.ok(appTsx.includes("DEFAULT_NOTCH_TAB_ORDER"));
  assert.ok(appTsx.includes("e.deltaMode"));
  assert.ok(appTsx.includes("const WHEEL_STEP_THRESHOLD = 75"));

  // 3. Auto-expanding clickable notch notification card + native Windows toast cloaking + app focus
  assert.ok(appTsx.includes("showNotifCard"));
  assert.ok(appTsx.includes("<NotchNotificationBanner"));
  assert.ok(notchLiveBannerTsx.includes("icn-notif-card"));
  assert.ok(notchLiveBannerTsx.includes("activate_notification_app"));
  assert.ok(appCss.includes(".icn-notif-glyph"));
  assert.ok(notifRs.includes("pub fn activate_notification_app"));
  assert.ok(notifRs.includes("DWMWA_CLOAK"));
  assert.ok(notifRs.includes("pub fn restore_on_exit"));
  assert.ok(mainWinRs.includes("notifications::activate_notification_app"));
  assert.ok(mainWinRs.includes("crate::notifications::restore_on_exit"));
  assert.ok(linuxAppRs.includes("crate::notifications::activate_notification_app"));

  // 4. Global file drag auto-opens NekoDrop drop bar inside the notch + release grace + NekoDrop corner cloak
  assert.ok(servicesRs.includes("EVENT_SYSTEM_DRAGDROPSTART"));
  assert.ok(servicesRs.includes("SysDragImage"));
  assert.ok(servicesRs.includes("global-file-drag-start"));
  assert.ok(servicesRs.includes("GLOBAL_DRAG_RELEASE_GRACE_MS"));
  assert.ok(servicesRs.includes("schedule_global_file_drag_end"));
  assert.ok(servicesRs.includes("cloak_nekodrop_drag_float_window"));
  assert.ok(servicesRs.includes("restore_nekodrop_floats_on_exit"));
  assert.ok(mainWinRs.includes("crate::services::restore_nekodrop_floats_on_exit"));
  assert.ok(appTsx.includes("global-file-drag-start"));
  assert.ok(appTsx.includes("dropDragLatched"));
  assert.ok(appTsx.includes("<NotchDropBanner"));
  assert.ok(notchLiveBannerTsx.includes("Drop files onto a device"));
  assert.ok(appCss.includes(".notch-drop-banner") && appCss.includes(".icn-drop-pill"));
});

test("Apple Liquid Glass overhaul: consolidated glass layer, one-time v2 migration, safe liquidGlass utils, and Step 2 guards", () => {
  const tokens = read("src/tokens.css");
  const surfaces = read("src/surfaces.css");
  const studio = read("src/studio.css");
  const theme = read("src/theme.ts");
  const liquidGlass = read("src/utils/liquidGlass.ts");

  // 1. Tokens use Apple Liquid Glass obsidian/frosted defaults and preserve Inter/SF Pro + zero external CSS URLs
  assert.match(tokens, /--nectar-font-sans:.*Inter/);
  assert.match(tokens, /rgba\(20, 20, 24,/);
  assert.match(tokens, /rgba\(248, 249, 252,/);
  assert.match(tokens, /#0a84ff/i);
  assert.doesNotMatch(tokens.replace(/\/\*[\s\S]*?\*\//g, ""), /@import|url\(\s*["']?https?:/i);

  // 2. One-time profile migration v2 exists and migrates to liquid + #0a84ff + wallpaper backdrop
  assert.ok(theme.includes("nectar-ui-migration-v2"));
  assert.match(theme, /"nectar-theme-style":\s*"liquid"/);
  assert.match(theme, /"nectar-glass-wallpaper":\s*"true"/);
  assert.match(theme, /DEFAULT_ACCENT_COLOR\s*=\s*"#0a84ff"/i);

  // 3. No conflicting surface-fill overrides in studio.css; pink-flash guard preserved in surfaces.css
  assert.doesNotMatch(studio, /:root\.style-liquid[^{]*\.surface-fill\s*\{/);
  assert.match(surfaces, /:root:is\(\.style-frosted, \.style-liquid\):not\(\.has-backdrop\) \.dock > \.surface-fill\s*\{[^}]*background-image:\s*none;[^}]*box-shadow:\s*none;/s);

  // 4. liquidGlass.ts avoids SVG chromatic aberration feDisplacementMap filters
  assert.doesNotMatch(liquidGlass, /feDisplacementMap/);
  assert.doesNotMatch(liquidGlass, /feColorMatrix/);
});

test("Notch Status Hero, customizable Liquid Glass accent highlights, and Drop banner ergonomics", () => {
  const appTsx = read("src/App.tsx");
  const appCss = read("src/App.css");
  const studio = read("src/studio.css");
  const dropCss = read("src/nectar-drop/nectarDrop.css");

  // 1. Status screen renders structured two-column hero with snug height and no +40px dead void
  assert.match(appTsx, /className="nectar-status-hero"/);
  assert.match(appTsx, /if \(nectarMode === 'status'\) return tabsVisible \? 92 : 36;/);
  assert.doesNotMatch(appTsx, /nectarMode === 'status' \? 40 : 0/);
  assert.match(appTsx, /className="nectar-tab-group"/);
  assert.match(appTsx, /className="nectar-tab-divider"/);
  assert.match(appCss, /\.nectar\.is-impacted\s*\{[^}]*padding:\s*0px 18px;/s);

  // 2. Customizable --nectar-accent / --studio-accent tinting via color-mix on active tabs, pills, and top glint
  assert.match(studio, /:root \.nectar-tab-bar \.nectar-tab\.active\s*\{[^}]*color-mix\(in srgb, var\(--nectar-accent, #0a84ff\) 22%/s);
  assert.doesNotMatch(studio, /\.nectar-content-frame::before/);
  assert.match(appCss, /\.icn-drop-status\s*\{[^}]*color-mix\(in srgb, var\(--nectar-accent, #0a84ff\)/s);

  // 3. Text selection disabled on notch shell, tab bar, drop banner, and Nectar Drop shell; generous drop dimensions
  assert.match(appCss, /\.nectar\s*\{[^}]*user-select:\s*none;/s);
  assert.match(appCss, /\.icn-drop-pill\s*\{[^}]*user-select:\s*none;/s);
  assert.match(studio, /:root \.nectar-tabbed \.nectar-tab-bar\s*\{[^}]*user-select:\s*none;/s);
  assert.match(dropCss, /\.nd-shell\s*\{[^}]*user-select:\s*none;/s);
  assert.match(appTsx, /if \(nectarMode === 'drop'\) return 620;/);
  assert.match(appTsx, /if \(nectarMode === 'drop'\) return 400;/);
});

test("Windows-native Liquid Glass media pill, Control Center, Dock bars, Settings chrome, and DWM accent sync", () => {
  const appTsx = read("src/App.tsx");
  const mediaTsx = read("src/CompactMediaPlayer.tsx");
  const studio = read("src/studio.css");
  const dockCss = read("src/Dock.css");
  const wcTsx = read("src/components/WindowControls.tsx");
  const wcCss = read("src/components/WindowControls.css");
  const themeTs = read("src/theme.ts");
  const appearanceTsx = read("src/settings/AppearanceTab.tsx");
  const commandsRs = read("src-tauri/src/commands.rs");
  const mainWinRs = read("src-tauri/src/main_windows.rs");

  // 1. Unfocused compact media pill (album art + waveform only) + single-band expanded media view
  assert.match(appTsx, /const showCompactMediaPill =/);
  assert.match(appTsx, /className="compact-media-pill"/);
  assert.match(mediaTsx, /className="cmp cmp-single-band"/);
  assert.match(mediaTsx, /get_audio_devices/);

  // 2. Two-column Control Center layout (2x2 toggle grid + stacked pill sliders)
  assert.match(appTsx, /className="cc-two-col"/);
  assert.match(studio, /:root \.nectar-tab-content \.cc-two-col\s*\{/);
  assert.match(studio, /:root \.nectar-tab-content \.cc-pill-tile\.active\s*\{[^}]*color-mix\(in srgb, var\(--nectar-accent, #3b82f6\) 22%/s);

  // 3. Windows-native horizontal Dock pill indicators (12px running, 16px focused, 3px height, 999px radius, no neon glow)
  assert.match(dockCss, /\.active-indicator\s*\{[^}]*width:\s*12px;[^}]*height:\s*3px;[^}]*border-radius:\s*999px;[^}]*box-shadow:\s*none;/s);
  assert.match(dockCss, /\.window-dots\.is-focused \.active-indicator[^}]*width:\s*16px;/s);

  // 4. Windows 11 Settings window controls (minimize, maximize, close; no macOS traffic light colors)
  assert.match(wcTsx, /className="wc-btn maximize"/);
  assert.doesNotMatch(wcCss, /#ff5f57|#febc2e|#28c840/i);

  // 5. Windows 11 DWM accent sync + 5 swatches + no colored top-edge glow seam
  assert.match(commandsRs, /pub fn get_windows_accent_color\(\) -> String/);
  assert.match(commandsRs, /Software\\\\Microsoft\\\\Windows\\\\DWM/);
  assert.match(mainWinRs, /get_windows_accent_color,/);
  assert.match(themeTs, /ACCENT_SWATCHES/);
  for (const hex of ["#f59e0b", "#3b82f6", "#10b981", "#8b5cf6", "#6b7280"]) {
    assert.ok(themeTs.includes(hex), `Expected accent swatch ${hex} in src/theme.ts`);
  }
  assert.match(themeTs, /nectar-accent-sync-windows/);
  assert.match(appearanceTsx, /Match Windows Accent/);
  assert.doesNotMatch(studio, /\.nectar-content-frame::before/);
});


test("In-app Local Source Builder backend registration, CREATE_NO_WINDOW, and Settings UI", () => {
  const mainRs = read("src-tauri/src/main.rs");
  const mainWinRs = read("src-tauri/src/main_windows.rs");
  const builderRs = read("src-tauri/src/local_builder.rs");
  const aboutTsx = read("src/settings/AboutTab.tsx");
  const cardTsx = read("src/settings/LocalSourceBuilderCard.tsx");
  const settingsCss = read("src/Settings.css");

  assert.match(mainRs, /mod local_builder;/);
  assert.match(mainWinRs, /local_builder::detect_local_repo_path,/);
  assert.match(mainWinRs, /local_builder::check_local_updates,/);
  assert.match(mainWinRs, /local_builder::run_local_build,/);

  assert.match(builderRs, /const CREATE_NO_WINDOW: u32 = 0x08000000;/);
  assert.match(builderRs, /#\[cfg\(target_os = "windows"\)\]/);
  assert.match(builderRs, /cmd\.creation_flags\(CREATE_NO_WINDOW\)/);
  assert.match(builderRs, /local-build-stage/);
  assert.match(builderRs, /local-build-log/);
  assert.match(builderRs, /nectar-local-swap\.ps1/);

  assert.match(aboutTsx, /<LocalSourceBuilderCard \/>/);
  assert.match(cardTsx, /Local Source Builder/);
  assert.match(cardTsx, /check_local_updates/);
  assert.match(cardTsx, /run_local_build/);
  assert.match(cardTsx, /Live Build Console/);
  assert.match(settingsCss, /\.local-builder-card\s*\{/);
});


test("Polish pass: trimmed tab rail, clean Control Center, media persistence, accent pills, NekoDrop cloak, and Dock DWMWA_CLOAK", () => {
  const appTsx = read("src/App.tsx");
  const studio = read("src/studio.css");
  const appCss = read("src/App.css");
  const settingsCss = read("src/Settings.css");
  const bannerTsx = read("src/components/NotchLiveBanner.tsx");
  const servicesRs = read("src-tauri/src/services.rs");
  const companionRs = read("src-tauri/src/nekodrop_companion.rs");
  const commandsRs = read("src-tauri/src/commands.rs");
  const mainWinRs = read("src-tauri/src/main_windows.rs");
  const dockCss = read("src/Dock.css");
  const dockTsx = read("src/Dock.tsx");

  // 1. Trimmed tab rail with overflow popover & clean Control Center without circular row or scrollbar
  assert.match(appTsx, /const CORE_NOTCH_TABS/);
  assert.match(appTsx, /nectar-tab-overflow-popover/);
  assert.doesNotMatch(appTsx, /cc-circular-actions-row/);
  assert.match(appTsx, /\(nectarMode === 'command-center' && isHovered\) \? null/);
  assert.match(studio, /\.cc-layout-root\s*\{[^}]*overflow:\s*hidden\s*!important;/s);

  // 2. Expanded media height, no ambient glow box, compact media pill persistence in Smart mode
  assert.doesNotMatch(appTsx, /className="notch-ambient-glow"/);
  assert.match(appTsx, /notchMode === 'smart' && !isPlaying && isOverlapped/);
  assert.match(appTsx, /let h = 108;/);

  // 3. Visible accent tint on active notch tab pill and unified Settings sidebar
  assert.match(studio, /:root \.nectar-tab-bar \.nectar-tab\.active\s*\{[^}]*color-mix\(in srgb, var\(--nectar-accent, #0a84ff\) 22%/s);
  assert.match(settingsCss, /\.sidebar-tab\.active\s*\{[^}]*color-mix\(in srgb, var\(--nectar-accent\) 22%/s);

  // 4. Seamless Drop peek banner without box-in-box border or redundant badge, plus process-wide NekoDrop cloaking
  assert.doesNotMatch(bannerTsx, /className="icn-drop-status"/);
  assert.match(appCss, /\.icn-drop-pill\s*\{[^}]*border:\s*none;[^}]*background:\s*transparent;/s);
  assert.match(servicesRs, /is_nekodrop_process_path\(&exe_path\)/);
  assert.match(companionRs, /non-bridged upstream NekoDrop companion/);

  // 5. Native Dock DWMWA_CLOAK anti-flash + transparent !important
  assert.match(dockCss, /background:\s*transparent\s*!important;/);
  assert.match(commandsRs, /pub fn set_dock_cloaked/);
  assert.match(mainWinRs, /set_dock_cloaked,/);
  assert.match(dockTsx, /invoke\('set_dock_cloaked'/);
});
