/**
 * Zero-dependency automated test suite for Nectar's polish & integration features.
 * Run with: node --test scripts/test-features.mjs
 */
import test from "node:test";
import assert from "node:assert/strict";
import fs from "node:fs";
import path from "node:path";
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
  const js = src
    .slice(start, end)
    .replace(/export\s+/g, "")
    .replace(/:\s*SensitiveReason\s*\|\s*null/g, "")
    .replace(/:\s*SignalRgbView/g, "")
    .replace(/:\s*DockFolder\[\]/g, "")
    .replace(/:\s*\{\s*folders:\s*DockFolder\[\];\s*created:\s*DockFolder\s*\}\s*\|\s*null/g, "")
    .replace(/:\s*DockFolder\b/g, "")
    .replace(/:\s*string\s*\|\s*null(\s*\|\s*undefined)?/g, "")
    .replace(/:\s*string\[\]/g, "")
    .replace(/:\s*string\b/g, "")
    .replace(/:\s*boolean\b/g, "")
    .replace(/<string>/g, "")
    .replace(/\(p:\s*unknown\):\s*p\s+is\s+string/g, "(p)")
    .replace(/\(s\):\s*s\s+is\s+string/g, "(s)");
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
  assert.ok(intRs.includes('const KEYRING_PREFIX: &str = "nectar-dev-integration";'));
  assert.ok(intRs.includes(".redirect(reqwest::redirect::Policy::none())"));
  assert.ok(intRs.includes(".no_proxy()"));
  assert.ok(!intRs.includes("/read"), "BlueBubbles must never send automatic read receipts");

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
