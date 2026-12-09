/**
 * Automated unit tests for surface-visibility scheduler, minute-aligned clocks,
 * DockClockAgenda month-grid memoization, and Dock activeOrder reference stability.
 * Run with: node --test scripts/test-surface-visibility.mjs
 */
import test from "node:test";
import assert from "node:assert/strict";
import fs from "node:fs";
import path from "node:path";
import vm from "node:vm";
import { stripTypeScriptTypes } from "node:module";
import { fileURLToPath } from "node:url";

const ROOT = path.resolve(path.dirname(fileURLToPath(import.meta.url)), "..");

function read(rel) {
  return fs.readFileSync(path.join(ROOT, rel), "utf8");
}

function createFakeBrowserEnv(initialNowMs = Date.UTC(2026, 11, 9, 12, 0, 15, 250)) {
  let nowMs = initialNowMs;
  let nextId = 1;
  const intervals = new Map();
  const timeouts = new Map();
  const docListeners = new Map();

  class FakeDate extends Date {
    constructor(...args) {
      if (args.length === 0) super(nowMs);
      else super(...args);
    }
    static now() {
      return nowMs;
    }
  }

  const documentObj = {
    hidden: false,
    addEventListener(type, fn) {
      if (!docListeners.has(type)) docListeners.set(type, new Set());
      docListeners.get(type).add(fn);
    },
    removeEventListener(type, fn) {
      docListeners.get(type)?.delete(fn);
    },
    dispatchEvent(type) {
      for (const fn of Array.from(docListeners.get(type) ?? [])) fn();
    },
  };

  const windowObj = {
    setInterval(fn, ms) {
      const id = nextId++;
      intervals.set(id, { id, fn, ms, nextRunAt: nowMs + ms });
      return id;
    },
    clearInterval(id) {
      intervals.delete(id);
    },
    setTimeout(fn, ms) {
      const id = nextId++;
      timeouts.set(id, { id, fn, ms, nextRunAt: nowMs + ms });
      return id;
    },
    clearTimeout(id) {
      timeouts.delete(id);
    },
  };

  function advanceBy(deltaMs) {
    const target = nowMs + deltaMs;
    while (true) {
      let earliest = null;
      let kind = null;
      for (const t of timeouts.values()) {
        if (t.nextRunAt <= target && (!earliest || t.nextRunAt < earliest.nextRunAt)) {
          earliest = t;
          kind = "timeout";
        }
      }
      for (const i of intervals.values()) {
        if (i.nextRunAt <= target && (!earliest || i.nextRunAt < earliest.nextRunAt)) {
          earliest = i;
          kind = "interval";
        }
      }
      if (!earliest) break;
      nowMs = earliest.nextRunAt;
      if (kind === "timeout") {
        timeouts.delete(earliest.id);
        earliest.fn();
      } else {
        earliest.nextRunAt = nowMs + earliest.ms;
        earliest.fn();
      }
    }
    nowMs = target;
  }

  function setDocumentHidden(hidden) {
    documentObj.hidden = hidden;
    documentObj.dispatchEvent("visibilitychange");
  }

  return {
    windowObj,
    documentObj,
    FakeDate,
    intervals,
    timeouts,
    docListeners,
    advanceBy,
    setDocumentHidden,
    getNow: () => nowMs,
  };
}

function loadTsModuleInFakeEnv(rel, env) {
  const tsSrc = read(rel);
  const jsRaw = stripTypeScriptTypes(tsSrc, { mode: "transform" });
  const exported = [];
  const js = jsRaw.replace(/\bexport\s+(function|const|let|var)\s+(\w+)/g, (_, kind, name) => {
    exported.push(name);
    return `${kind} ${name}`;
  });
  const wrapped = `${js}\nmodule.exports = { ${exported.join(", ")} };`;
  const sandbox = {
    module: { exports: {} },
    exports: {},
    window: env.windowObj,
    document: env.documentObj,
    Date: env.FakeDate,
    Set,
    Array,
    Boolean,
    Math,
    Number,
    String,
  };
  vm.runInNewContext(wrapped, sandbox, { filename: rel });
  return sandbox.module.exports;
}

test("setSurfaceInterval clears window.setInterval on setSurfaceVisible(false) and catches up on reveal", () => {
  const env = createFakeBrowserEnv();
  const mod = loadTsModuleInFakeEnv("src/hooks/visibleInterval.ts", env);

  let ticks = 0;
  const dispose = mod.setSurfaceInterval(() => {
    ticks += 1;
  }, 500, { immediate: true, immediateOnResume: true });

  // Immediate tick on start + 1 active interval handle
  assert.equal(ticks, 1);
  assert.equal(env.intervals.size, 1);

  env.advanceBy(1000);
  assert.equal(ticks, 3);

  // Hiding the surface clears the underlying window.setInterval handle
  mod.setSurfaceVisible(false);
  assert.equal(env.intervals.size, 0);

  // Advancing 60 seconds while hidden produces zero timer callbacks
  env.advanceBy(60_000);
  assert.equal(ticks, 3);

  // Revealing the surface restarts the interval and runs a single immediate catch-up tick
  mod.setSurfaceVisible(true);
  assert.equal(env.intervals.size, 1);
  assert.equal(ticks, 4);

  env.advanceBy(500);
  assert.equal(ticks, 5);

  // Disposing clears handle and prevents any future resume callbacks
  dispose();
  assert.equal(env.intervals.size, 0);
  assert.equal(env.docListeners.get("visibilitychange")?.size ?? 0, 0);

  mod.setSurfaceVisible(false);
  mod.setSurfaceVisible(true);
  env.advanceBy(5000);
  assert.equal(ticks, 5);
});

test("setSurfaceInterval also clears on document.hidden and respects immediateOnResume: false", () => {
  const env = createFakeBrowserEnv();
  const mod = loadTsModuleInFakeEnv("src/hooks/visibleInterval.ts", env);

  let ticks = 0;
  const dispose = mod.setSurfaceInterval(() => {
    ticks += 1;
  }, 1000, { immediate: false, immediateOnResume: false });

  assert.equal(ticks, 0);
  assert.equal(env.intervals.size, 1);

  env.setDocumentHidden(true);
  assert.equal(env.intervals.size, 0);
  env.advanceBy(10_000);
  assert.equal(ticks, 0);

  // Resume without immediate catch-up tick
  env.setDocumentHidden(false);
  assert.equal(env.intervals.size, 1);
  assert.equal(ticks, 0);

  env.advanceBy(1000);
  assert.equal(ticks, 1);

  dispose();
  assert.equal(env.intervals.size, 0);
});

test("setVisibleInterval stays backward-compatible and suppresses callbacks when surface or document is hidden", () => {
  const env = createFakeBrowserEnv();
  const mod = loadTsModuleInFakeEnv("src/hooks/visibleInterval.ts", env);

  let ticks = 0;
  const id = mod.setVisibleInterval(() => {
    ticks += 1;
  }, 1000);

  env.advanceBy(2000);
  assert.equal(ticks, 2);

  mod.setSurfaceVisible(false);
  env.advanceBy(5000);
  assert.equal(ticks, 2);

  mod.setSurfaceVisible(true);
  env.setDocumentHidden(true);
  env.advanceBy(5000);
  assert.equal(ticks, 2);

  env.setDocumentHidden(false);
  env.advanceBy(1000);
  assert.equal(ticks, 3);

  env.windowObj.clearInterval(id);
});

test("scheduleSurfaceMinuteAligned aligns to minute boundaries, pauses when hidden, and catches up on reveal", () => {
  // 12:00:15.250 UTC -> 44,750ms until 12:01:00.000
  const env = createFakeBrowserEnv(Date.UTC(2026, 11, 9, 12, 0, 15, 250));
  const mod = loadTsModuleInFakeEnv("src/hooks/visibleInterval.ts", env);

  assert.equal(mod.msUntilNextMinute(Date.UTC(2026, 11, 9, 12, 0, 15, 250)), 44_750);
  assert.equal(mod.msUntilNextMinute(Date.UTC(2026, 11, 9, 12, 1, 0, 0)), 60_000);

  let ticks = 0;
  const dispose = mod.scheduleSurfaceMinuteAligned(() => {
    ticks += 1;
  }, { immediate: true, immediateOnResume: true });

  assert.equal(ticks, 1);
  assert.equal(env.timeouts.size, 1);
  const firstTimer = Array.from(env.timeouts.values())[0];
  assert.equal(firstTimer.ms, 44_750);

  // Just before minute boundary: no extra tick
  env.advanceBy(44_749);
  assert.equal(ticks, 1);

  // Crossing minute boundary fires once and schedules 60,000ms for the next minute
  env.advanceBy(1);
  assert.equal(ticks, 2);
  assert.equal(env.timeouts.size, 1);
  assert.equal(Array.from(env.timeouts.values())[0].ms, 60_000);

  // Hide surface -> pending timeout cleared, zero ticks over 5 minutes
  mod.setSurfaceVisible(false);
  assert.equal(env.timeouts.size, 0);
  env.advanceBy(5 * 60_000);
  assert.equal(ticks, 2);

  // Reveal surface -> immediate catch-up tick + minute-aligned timeout scheduled
  mod.setSurfaceVisible(true);
  assert.equal(ticks, 3);
  assert.equal(env.timeouts.size, 1);

  dispose();
  assert.equal(env.timeouts.size, 0);
});

test("DockClockAgenda skips buildMonthGrid while closed and memoizes by toDateKey(now) across minute ticks", () => {
  const env = createFakeBrowserEnv(Date.UTC(2026, 11, 9, 10, 0, 0));
  const utils = loadTsModuleInFakeEnv("src/dockClockUtils.ts", env);

  let buildCount = 0;
  let lastDeps = null;
  let lastCells = [];

  function computeMonthCells(open, viewDate, now) {
    const todayKey = utils.toDateKey(now);
    const viewYear = viewDate.getFullYear();
    const viewMonth = viewDate.getMonth();
    if (
      lastDeps &&
      lastDeps.open === open &&
      lastDeps.viewYear === viewYear &&
      lastDeps.viewMonth === viewMonth &&
      lastDeps.todayKey === todayKey
    ) {
      return lastCells;
    }
    lastDeps = { open, viewYear, viewMonth, todayKey };
    if (!open) {
      lastCells = [];
      return lastCells;
    }
    buildCount += 1;
    const [y, m, d] = todayKey.split("-").map(Number);
    lastCells = utils.buildMonthGrid(viewYear, viewMonth, 0, new Date(y, m - 1, d));
    return lastCells;
  }

  const viewDate = new Date(2026, 11, 9);
  // Closed popover -> buildMonthGrid skipped completely
  assert.deepEqual(computeMonthCells(false, viewDate, new Date(2026, 11, 9, 10, 0)), []);
  assert.equal(buildCount, 0);

  // Opened -> builds once
  const first = computeMonthCells(true, viewDate, new Date(2026, 11, 9, 10, 0));
  assert.equal(first.length, 42);
  assert.equal(buildCount, 1);

  // Subsequent minute ticks on the same calendar day -> zero recomputations, same reference
  const second = computeMonthCells(true, viewDate, new Date(2026, 11, 9, 10, 1));
  const third = computeMonthCells(true, viewDate, new Date(2026, 11, 9, 23, 59));
  assert.strictEqual(second, first);
  assert.strictEqual(third, first);
  assert.equal(buildCount, 1);

  // Midnight rollover -> recomputes once
  const nextDay = computeMonthCells(true, viewDate, new Date(2026, 11, 10, 0, 0));
  assert.notStrictEqual(nextDay, first);
  assert.equal(buildCount, 2);

  // Verify DockClockAgenda.tsx implements the same guard & memoization
  const agendaSrc = read("src/components/DockClockAgenda.tsx");
  assert.ok(agendaSrc.includes("scheduleSurfaceMinuteAligned"));
  assert.ok(agendaSrc.includes("const todayKey = toDateKey(now);"));
  assert.ok(agendaSrc.includes("if (!open) return [];"));
  assert.ok(agendaSrc.includes("[open, viewYear, viewMonth, todayKey]"));
});

test("reconcileActiveOrder preserves previous array reference when app identities are unchanged", () => {
  const env = createFakeBrowserEnv();
  const mod = loadTsModuleInFakeEnv("src/dockOrderUtils.ts", env);

  const prev = ["c:\\code.exe", "c:\\chrome.exe", "c:\\spotify.exe"];
  // Exact same identities -> must return exact same reference
  assert.strictEqual(mod.reconcileActiveOrder(prev, ["c:\\code.exe", "c:\\chrome.exe", "c:\\spotify.exe"]), prev);
  // Same identities returned in a different OS z-order -> keeps user order and exact same reference
  assert.strictEqual(mod.reconcileActiveOrder(prev, ["c:\\spotify.exe", "c:\\code.exe", "c:\\chrome.exe"]), prev);

  // Added app -> returns new array with new app appended
  const withAdded = mod.reconcileActiveOrder(prev, ["c:\\code.exe", "c:\\chrome.exe", "c:\\spotify.exe", "c:\\slack.exe"]);
  assert.notStrictEqual(withAdded, prev);
  assert.deepEqual(Array.from(withAdded), ["c:\\code.exe", "c:\\chrome.exe", "c:\\spotify.exe", "c:\\slack.exe"]);

  // Removed app -> returns new array without closed app
  const withRemoved = mod.reconcileActiveOrder(prev, ["c:\\code.exe", "c:\\spotify.exe"]);
  assert.notStrictEqual(withRemoved, prev);
  assert.deepEqual(Array.from(withRemoved), ["c:\\code.exe", "c:\\spotify.exe"]);
});

test("App, Dock, backdrop, AdaptiveSuggestionBanner, and useGmailInbox wire surface visibility cleanly", () => {
  const app = read("src/App.tsx");
  const dock = read("src/Dock.tsx");
  const backdrop = read("src/backdrop.ts");
  const banner = read("src/components/AdaptiveSuggestionBanner.tsx");
  const gmail = read("src/hooks/useGmailInbox.ts");

  // 500ms updateRect polling removed; onAnimationComplete hooks added
  assert.ok(!app.includes("setVisibleInterval(updateRect, 500)"));
  assert.ok(!dock.includes("setVisibleInterval(updateRect, 500)"));
  assert.ok(app.includes("onAnimationComplete={updateNotchRect}"));
  assert.ok(dock.includes("onAnimationComplete={updateDockRect}"));

  // Surface visibility published from App and Dock
  assert.ok(app.includes("setSurfaceVisible(notchSurfaceVisible)"));
  assert.ok(dock.includes("setSurfaceVisible(dockSurfaceVisible)"));

  // TimeDisplay and dual clock aligned to minute boundaries
  assert.ok(app.includes("scheduleSurfaceMinuteAligned"));
  assert.ok(app.includes("if (!settingsDualClockEnabled) return;"));

  // Backdrop uses setSurfaceInterval
  assert.ok(backdrop.includes("setSurfaceInterval("));
  assert.ok(!backdrop.includes("setVisibleInterval("));

  // Dock activeOrder uses reconcileActiveOrder and DockClockAgenda receives visible prop
  assert.ok(dock.includes("reconcileActiveOrder(prev, newPaths)"));
  assert.ok(dock.includes("visible={dockSurfaceVisible}"));

  // AdaptiveSuggestionBanner gates on visible && enabled && !isFullscreen
  assert.ok(banner.includes("if (!enabled || isFullscreen)"));
  assert.ok(banner.includes("if (!visible) return;"));
  assert.ok(banner.includes("setSurfaceInterval("));

  // useGmailInbox pauses when surface/document hidden
  assert.ok(gmail.includes("subscribeSurfaceVisibility"));
  assert.ok(gmail.includes("isSurfaceVisible()"));
});
