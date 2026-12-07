/**
 * Zero-dependency automated test suite for Nectar's polish & integration features.
 * Run with: node --test scripts/test-features.mjs
 */
import test from "node:test";
import assert from "node:assert/strict";
import fs from "node:fs";
import path from "node:path";
import { stripTypeScriptTypes } from "node:module";
import { fileURLToPath } from "node:url";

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
    "src/components/NotchSearch.tsx",
    "export function buildSearchUrl",
    "interface NotchSearchProps",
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
