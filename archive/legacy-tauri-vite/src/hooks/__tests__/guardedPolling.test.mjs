/**
 * Automated regression suite for guarded polling, surface visibility gate,
 * dock drag listener stability, and startup visibility cancellation.
 * Zero external dependencies; uses Node's TypeScript stripping.
 * Run with: node --test src/hooks/__tests__/guardedPolling.test.mjs
 */

import test from "node:test";
import assert from "node:assert/strict";
import fs from "node:fs";
import { stripTypeScriptTypes } from "node:module";
import path from "node:path";
import vm from "node:vm";
import { fileURLToPath } from "node:url";

const __dirname = path.dirname(fileURLToPath(import.meta.url));
const hooksDir = path.resolve(__dirname, "..");
const srcDir = path.resolve(hooksDir, "..");

function sleep(ms) {
  return new Promise((resolve) => setTimeout(resolve, ms));
}

function createDeferred() {
  let resolve;
  let reject;
  const promise = new Promise((res, rej) => {
    resolve = res;
    reject = rej;
  });
  return { promise, resolve, reject };
}

/**
 * Loads `src/hooks/visibleInterval.ts` into an isolated VM context with
 * controllable `document.hidden` and `window` timers.
 */
function loadVisibleIntervalModule(initialHidden = false) {
  const tsPath = path.join(hooksDir, "visibleInterval.ts");
  let src = stripTypeScriptTypes(fs.readFileSync(tsPath, "utf8"));

  // Track exported functions and strip `export`.
  const exportedNames = [];
  src = src.replace(/export function (\w+)/g, (_, name) => {
    exportedNames.push(name);
    return `function ${name}`;
  });

  let hidden = initialHidden;
  const doc = new EventTarget();
  Object.defineProperty(doc, "hidden", {
    get: () => hidden,
    set: (value) => {
      if (hidden === value) return;
      hidden = value;
      doc.dispatchEvent(new Event("visibilitychange"));
    },
  });
  const win = {
    setInterval: globalThis.setInterval.bind(globalThis),
    clearInterval: globalThis.clearInterval.bind(globalThis),
    setTimeout: globalThis.setTimeout.bind(globalThis),
    clearTimeout: globalThis.clearTimeout.bind(globalThis),
  };

  const sandbox = {
    module: { exports: {} },
    exports: {},
    document: doc,
    window: win,
    setTimeout: globalThis.setTimeout.bind(globalThis),
    clearTimeout: globalThis.clearTimeout.bind(globalThis),
    setInterval: globalThis.setInterval.bind(globalThis),
    clearInterval: globalThis.clearInterval.bind(globalThis),
    Promise,
  };

  const wrapped = `${src}\nmodule.exports = { ${exportedNames.join(", ")} };`;
  vm.runInNewContext(wrapped, sandbox, { filename: "visibleInterval.ts" });
  return { mod: sandbox.module.exports, document: doc };
}

test("setGuardedInterval keeps at most one in-flight call with slow promises", async () => {
  const { mod } = loadVisibleIntervalModule(false);
  let inFlight = 0;
  let maxInFlight = 0;
  let calls = 0;
  const gates = [createDeferred(), createDeferred()];

  const stop = mod.setGuardedInterval(
    async () => {
      const idx = calls++;
      inFlight++;
      maxInFlight = Math.max(maxInFlight, inFlight);
      try {
        if (gates[idx]) {
          await gates[idx].promise;
        }
      } finally {
        inFlight--;
      }
    },
    15,
    { immediate: true },
  );

  // First call started immediately and is still pending well past 4x interval.
  await sleep(75);
  assert.equal(calls, 1, "must not start a second call while first promise is pending");
  assert.equal(inFlight, 1);
  assert.equal(maxInFlight, 1);

  // Resolve first call; next call should start only after interval delay.
  gates[0].resolve();
  await sleep(45);
  assert.equal(calls, 2, "second call should fire after first settles plus interval");
  assert.equal(inFlight, 1);
  assert.equal(maxInFlight, 1);

  // Resolve second call and stop cleanly.
  gates[1].resolve();
  stop();
  await sleep(45);
  assert.equal(calls, 2, "no third call should be scheduled after stop()");
});

test("setGuardedInterval suppresses ticks when surfacePaused or document.hidden is true", async () => {
  const { mod, document } = loadVisibleIntervalModule(false);
  let calls = 0;

  mod.setSurfacePaused(true);
  assert.equal(mod.isSurfacePaused(), true);

  const stop = mod.setGuardedInterval(() => {
    calls++;
  }, 15, { immediate: true });

  await sleep(60);
  assert.equal(calls, 0, "surfacePaused must suppress all ticks including immediate");

  // Unpause surface, but hide document.
  document.hidden = true;
  mod.setSurfacePaused(false);
  await sleep(60);
  assert.equal(calls, 0, "document.hidden must suppress all ticks");

  // Unhide document -> polling resumes.
  document.hidden = false;
  await sleep(45);
  stop();
  assert.ok(calls >= 1, `expected polling to resume when visible & unpaused, got ${calls}`);
});

test("setGuardedInterval stop() prevents post-stop callbacks from scheduling new ticks and handles rejections", async () => {
  const { mod } = loadVisibleIntervalModule(false);
  let calls = 0;
  const firstCall = createDeferred();

  const stop = mod.setGuardedInterval(
    () => {
      calls++;
      if (calls === 1) return firstCall.promise;
      return Promise.reject(new Error("transient IPC failure"));
    },
    15,
    { immediate: true },
  );

  assert.equal(calls, 1);
  // Stop while the first call is still in-flight.
  stop();
  firstCall.reject(new Error("aborted"));
  await sleep(60);
  assert.equal(calls, 1, "settling an in-flight promise after stop() must not schedule another tick");

  // Also verify rejected promises during active polling keep the loop alive without unhandled rejections.
  let retryCalls = 0;
  const stopRetry = mod.setGuardedInterval(
    () => {
      retryCalls++;
      return Promise.reject(new Error("IPC error"));
    },
    15,
    { immediate: true },
  );
  await sleep(65);
  stopRetry();
  assert.ok(retryCalls >= 2, `expected polling to continue after rejected promise, got ${retryCalls}`);
});

test("setVisibleInterval remains backward-compatible for synchronous callers", async () => {
  const { mod, document } = loadVisibleIntervalModule(false);
  let ticks = 0;

  const id = mod.setVisibleInterval(() => {
    ticks++;
  }, 15);

  await sleep(50);
  const beforeHide = ticks;
  assert.ok(beforeHide >= 1, "setVisibleInterval should tick while visible");

  document.hidden = true;
  await sleep(50);
  assert.equal(ticks, beforeHide, "setVisibleInterval should skip ticks while document.hidden is true");

  clearInterval(id);
});

test("createStartupVisibilityPoller cancels immediately on true and prevents overlapping isVisible() calls", async () => {
  const { mod } = loadVisibleIntervalModule(false);

  // Case 1: immediate true cancels the 100ms interval and triggers onVisible once.
  let immediateProbes = 0;
  let immediateShown = 0;
  const stopImmediate = mod.createStartupVisibilityPoller(
    async () => {
      immediateProbes++;
      return true;
    },
    () => {
      immediateShown++;
    },
    15,
  );

  await sleep(60);
  stopImmediate();
  assert.equal(immediateProbes, 1, "immediate true must cancel interval so no extra probes run");
  assert.equal(immediateShown, 1, "onVisible must run exactly once");

  // Case 2: slow isVisible() never overlaps across interval ticks.
  let slowInFlight = 0;
  let slowMaxInFlight = 0;
  let slowProbes = 0;
  let slowShown = 0;
  const firstProbe = createDeferred();
  const secondProbe = createDeferred();

  const stopSlow = mod.createStartupVisibilityPoller(
    async () => {
      const idx = slowProbes++;
      slowInFlight++;
      slowMaxInFlight = Math.max(slowMaxInFlight, slowInFlight);
      try {
        if (idx === 0) return await firstProbe.promise;
        return await secondProbe.promise;
      } finally {
        slowInFlight--;
      }
    },
    () => {
      slowShown++;
    },
    15,
  );

  await sleep(65);
  assert.equal(slowProbes, 1, "slow initial probe must block overlapping interval ticks");
  assert.equal(slowMaxInFlight, 1);

  firstProbe.resolve(false);
  await sleep(40);
  assert.equal(slowProbes, 2, "second probe should start after first resolves false");
  assert.equal(slowMaxInFlight, 1);
  assert.equal(slowShown, 0);

  secondProbe.resolve(true);
  await sleep(45);
  stopSlow();
  assert.equal(slowProbes, 2, "interval must clear once probe resolves true");
  assert.equal(slowShown, 1);

  // Case 3: stop() while probe is pending suppresses onVisible.
  let lateShown = 0;
  const lateProbe = createDeferred();
  const stopLate = mod.createStartupVisibilityPoller(
    () => lateProbe.promise,
    () => {
      lateShown++;
    },
    15,
  );
  stopLate();
  lateProbe.resolve(true);
  await sleep(30);
  assert.equal(lateShown, 0, "onVisible must not fire after stop()");
});

test("startup visibility awaits signals, coalesces overlapping probes, and stops after the dock becomes visible", async () => {
  const { mod } = loadVisibleIntervalModule(false);
  const firstProbe = createDeferred();
  const secondProbe = createDeferred();
  let probes = 0;
  let shown = 0;
  const startup = mod.createStartupVisibilityCheck(
    () => (++probes === 1 ? firstProbe.promise : secondProbe.promise),
    () => { shown++; },
  );
  assert.equal(probes, 0);
  const pending = startup.check();
  await Promise.all([startup.check(), startup.check()]);
  assert.equal(probes, 1);
  firstProbe.resolve(false);
  await sleep(0);
  assert.equal(probes, 2);
  secondProbe.resolve(true);
  await pending;
  await startup.check();
  assert.equal(probes, 2);
  assert.equal(shown, 1);
});

test("stopping a startup visibility check suppresses an outstanding probe", async () => {
  const { mod } = loadVisibleIntervalModule(false);
  const result = createDeferred();
  const startup = mod.createStartupVisibilityCheck(() => result.promise, () => {
    assert.fail("a disposed dock must not start animating");
  });
  const pending = startup.check();
  startup.stop();
  result.resolve(true);
  await pending;
});

test("Dock ref-based drag handling keeps listeners registered and catches rejected get_active_windows", async () => {
  const { mod } = loadVisibleIntervalModule(false);

  // Behavioral simulation of the Dock listener effect with isDraggingRef.
  const isDraggingRef = { current: false };
  const listenerRegistrations = new Map();
  const listeners = new Map();
  let invokeCalls = 0;
  let shouldReject = false;

  const listen = (event, cb) => {
    listenerRegistrations.set(event, (listenerRegistrations.get(event) ?? 0) + 1);
    listeners.set(event, cb);
    return Promise.resolve(() => {
      listeners.delete(event);
    });
  };

  const invoke = async (cmd) => {
    assert.equal(cmd, "get_active_windows");
    invokeCalls++;
    if (shouldReject) throw new Error("IPC bridge busy");
    return [{ path: "C:/app.exe", name: "App", hwnd: 1, is_running: true }];
  };

  let pollSeq = 0;
  const poll = async () => {
    if (isDraggingRef.current) return;
    const seq = ++pollSeq;
    let running;
    try {
      running = await invoke("get_active_windows");
    } catch {
      return;
    }
    if (seq !== pollSeq) return;
    return running;
  };

  // Mount once (empty dependency array -> registered once for component lifetime).
  await poll();
  const unlistenWindowChange = listen("windows-changed", () => void poll());
  const unlistenSettingsReset = listen("settings-reset", () => {});
  const unlistenIconCache = listen("icon-cache-cleared", () => {});
  const unlistenAttention = listen("app-attention", () => {});
  const stopPoll = mod.setGuardedInterval(poll, 30);

  // Simulate 10 drag start/end cycles: zero listener re-registrations, skipped polls while dragging.
  for (let i = 0; i < 10; i++) {
    isDraggingRef.current = true;
    listeners.get("windows-changed")();
    isDraggingRef.current = false;
  }
  assert.equal(listenerRegistrations.get("windows-changed"), 1);
  assert.equal(listenerRegistrations.get("settings-reset"), 1);
  assert.equal(listenerRegistrations.get("icon-cache-cleared"), 1);
  assert.equal(listenerRegistrations.get("app-attention"), 1);
  assert.equal(invokeCalls, 1, "windows-changed during drag must skip get_active_windows");

  // Rejected get_active_windows must not throw unhandled rejection.
  shouldReject = true;
  await assert.doesNotReject(() => poll());
  assert.equal(invokeCalls, 2);

  stopPoll();
  (await unlistenWindowChange)();
  (await unlistenSettingsReset)();
  (await unlistenIconCache)();
  (await unlistenAttention)();

  // Static invariant verification against src/Dock.tsx.
  const dockSrc = fs.readFileSync(path.join(srcDir, "Dock.tsx"), "utf8");
  assert.match(dockSrc, /const isDraggingRef = useRef\(isDragging\);/);
  assert.match(dockSrc, /if \(isDraggingRef\.current\) \{\s*skippedDragPollRef\.current = true;\s*return;/);
  assert.match(dockSrc, /try\s*\{\s*const running = await invoke<AppInfo\[\]>\('get_active_windows'\);/);
  assert.match(dockSrc, /if \(disposed \|\| isSurfacePaused\(\) \|\| document.hidden\) return;/);
  assert.match(dockSrc, /if \(polling\) \{\s*pollPending = true;\s*return;/);
  assert.match(dockSrc, /const stopPoll = setGuardedInterval\(poll, 10000\);/);
  assert.doesNotMatch(
    dockSrc,
    /unlistenIconCache\.then\(f => f\(\)\);\s*\};\s*\}, \[isDragging\]\);/,
    "Dock listener effect must not depend on isDragging",
  );
});

test("Static invariants: backdrop teardown and zero unguarded async setVisibleInterval calls in target files", () => {
  const backdropSrc = fs.readFileSync(path.join(srcDir, "backdrop.ts"), "utf8");
  const themeSrc = fs.readFileSync(path.join(srcDir, "theme.ts"), "utf8");
  const appSrc = fs.readFileSync(path.join(srcDir, "App.tsx"), "utf8");
  const dockSrc = fs.readFileSync(path.join(srcDir, "Dock.tsx"), "utf8");
  const overlaySrc = fs.readFileSync(path.join(srcDir, "Overlay.tsx"), "utf8");
  const connectionsSrc = fs.readFileSync(path.join(srcDir, "components", "ConnectionsView.tsx"), "utf8");

  // Backdrop watch uses setGuardedInterval and theme.ts cleans it up via stopBackdropWatch.
  assert.match(backdropSrc, /export function stopBackdropWatch\(/);
  assert.match(backdropSrc, /setGuardedInterval\(\(\) => checkCovered\(root\), 600/);
  assert.doesNotMatch(backdropSrc, /setVisibleInterval/);
  assert.match(themeSrc, /stopBackdropWatch\(\);/);

  // Overlay & ConnectionsView have zero setVisibleInterval calls.
  assert.doesNotMatch(overlaySrc, /setVisibleInterval/);
  assert.doesNotMatch(connectionsSrc, /setVisibleInterval/);

  // App.tsx & Dock.tsx sync surface pause gate and gate updateRect.
  assert.match(appSrc, /setSurfacePaused\(!isVisible \|\| isHidden \|\| gamingPaused\)/);
  assert.match(appSrc, /if \(isHidden \|\| gamingPaused\) return;/);
  assert.match(appSrc, /createStartupVisibilityPoller\(/);
  assert.match(dockSrc, /setSurfacePaused\(isHidden \|\| dockGamingPaused\)/);
  assert.match(dockSrc, /updateRect\(\);\s*if \(isHidden\) return;/);

  assert.doesNotMatch(dockSrc, /setVisibleInterval\(/);
  assert.match(dockSrc, /createStartupVisibilityCheck\(/);
  assert.match(dockSrc, /onAnimationComplete=\{\(\) => updateDockBounds\.current\?\.\(\)\}/);
  assert.doesNotMatch(appSrc, /setVisibleInterval\(/);
  assert.match(appSrc, /onAnimationComplete=\{\(\) => updateNotchBounds\.current\?\.\(\)\}/);
});
