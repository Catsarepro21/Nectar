import { describe, expect, test } from "bun:test";
import fs from "node:fs";
import path from "node:path";
import {
  getOfflineBackoffMs,
  isStandaloneConflictError,
  MAX_OFFLINE_AUTO_RETRIES,
  shouldContinueOfflinePolling,
  shouldKeepSnapshotOnError,
} from "../nectar-drop/companionState";

const ROOT = path.resolve(import.meta.dir, "../..");

function walkFiles(dir, exts) {
  const out = [];
  for (const entry of fs.readdirSync(dir, { withFileTypes: true })) {
    const full = path.join(dir, entry.name);
    if (entry.isDirectory()) {
      if (entry.name === "preview" || entry.name === "__tests__" || entry.name === "node_modules") {
        continue;
      }
      out.push(...walkFiles(full, exts));
    } else if (exts.some((ext) => entry.name.endsWith(ext))) {
      out.push(full);
    }
  }
  return out;
}

describe("Release readiness behavioral & IPC regressions", () => {
  test("every frontend invoke() command in production src is registered in main_windows.rs", () => {
    const mainWin = fs.readFileSync(
      path.join(ROOT, "src-tauri/src/main_windows.rs"),
      "utf8",
    );
    const handlerMatch = mainWin.match(/tauri::generate_handler!\[([\s\S]*?)\]\)/);
    expect(handlerMatch).not.toBeNull();

    const registered = new Set(
      handlerMatch[1]
        .split(",")
        .map((s) => s.trim())
        .filter((s) => s && !s.startsWith("//"))
        .map((s) => s.split("::").pop().trim()),
    );

    const files = walkFiles(path.join(ROOT, "src"), [".ts", ".tsx"]);
    const missing = [];
    const invokeRe = /\binvoke(?:<[^>]*>)?\(\s*["']([a-zA-Z0-9_]+)["']/g;

    for (const file of files) {
      const content = fs.readFileSync(file, "utf8");
      for (const m of content.matchAll(invokeRe)) {
        const cmd = m[1];
        if (!registered.has(cmd)) {
          missing.push({ file: path.relative(ROOT, file), cmd });
        }
      }
    }

    expect(missing).toEqual([]);
  });

  test("production entrypoints never import preview mock modules", () => {
    const prodFiles = walkFiles(path.join(ROOT, "src"), [".ts", ".tsx"]);
    const offenders = [];
    for (const file of prodFiles) {
      const content = fs.readFileSync(file, "utf8");
      if (/from\s+["'][^"']*preview\/|mockTauri/.test(content)) {
        offenders.push(path.relative(ROOT, file));
      }
    }
    expect(offenders).toEqual([]);
  });

  test("NekoDrop companion backoff, conflict detection, and polling caps behave cleanly", () => {
    expect(getOfflineBackoffMs(0)).toBe(5000);
    expect(getOfflineBackoffMs(1)).toBe(10000);
    expect(getOfflineBackoffMs(10)).toBe(30000);

    expect(isStandaloneConflictError("Another standalone NekoDrop client is already running.")).toBe(true);
    expect(isStandaloneConflictError("NekoDrop companion is not connected")).toBe(false);

    expect(shouldKeepSnapshotOnError(true, "connected", 1, false, false)).toBe(true);
    expect(shouldKeepSnapshotOnError(true, "connected", 2, false, false)).toBe(false);
    expect(shouldKeepSnapshotOnError(true, "connected", 1, false, true)).toBe(false);
    expect(shouldKeepSnapshotOnError(true, "connected", 1, true, false)).toBe(false);

    expect(shouldContinueOfflinePolling(0, false)).toBe(true);
    expect(shouldContinueOfflinePolling(MAX_OFFLINE_AUTO_RETRIES, false)).toBe(false);
    expect(shouldContinueOfflinePolling(0, true)).toBe(false);
  });

  test("Dynamic Island quick media uses media_previous and reactive perfProfile state", () => {
    const appSrc = fs.readFileSync(path.join(ROOT, "src/App.tsx"), "utf8");
    expect(appSrc).not.toContain('invoke("media_prev")');
    expect(appSrc).toContain('invoke("media_previous")');
    expect(appSrc).toContain("const [perfProfile, setPerfProfile]");
    expect(appSrc).not.toContain("setNectarMode((m) => m)");
  });
});
