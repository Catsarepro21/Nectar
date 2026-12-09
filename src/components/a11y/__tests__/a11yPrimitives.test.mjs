import { describe, test, expect, beforeEach, mock } from "bun:test";
import fs from "node:fs";
import path from "node:path";
import { fileURLToPath } from "node:url";

const invokeCalls = [];

mock.module("@tauri-apps/api/core", () => ({
  invoke: async (cmd, args) => {
    invokeCalls.push({ cmd, args });
    return undefined;
  },
}));

const {
  setWindowKeyboardFocus,
  acquireWindowKeyboardFocus,
  releaseWindowKeyboardFocus,
  getActiveKeyboardFocusCount,
  resetWindowKeyboardFocusForTest,
} = await import("../../../hooks/useWindowKeyboardFocus.ts");

const { computeNextSliderValue } = await import("../AccessibleSlider.tsx");

const __dirname = path.dirname(fileURLToPath(import.meta.url));
const srcRoot = path.resolve(__dirname, "..", "..", "..");

describe("useWindowKeyboardFocus", () => {
  beforeEach(() => {
    invokeCalls.length = 0;
    resetWindowKeyboardFocusForTest();
  });

  test("setWindowKeyboardFocus invokes set_window_keyboard_focus with { enabled }", async () => {
    await setWindowKeyboardFocus(true);
    await setWindowKeyboardFocus(false);
    expect(invokeCalls).toEqual([
      { cmd: "set_window_keyboard_focus", args: { enabled: true } },
      { cmd: "set_window_keyboard_focus", args: { enabled: false } },
    ]);
  });

  test("overlapping consumers keep focus active until the last consumer releases", async () => {
    const tokenA = Symbol("popover-a");
    const tokenB = Symbol("popover-b");

    await acquireWindowKeyboardFocus(tokenA);
    expect(getActiveKeyboardFocusCount()).toBe(1);
    expect(invokeCalls).toEqual([
      { cmd: "set_window_keyboard_focus", args: { enabled: true } },
    ]);

    await acquireWindowKeyboardFocus(tokenB);
    expect(getActiveKeyboardFocusCount()).toBe(2);

    // Releasing first consumer must NOT disable keyboard focus yet
    await releaseWindowKeyboardFocus(tokenA);
    expect(getActiveKeyboardFocusCount()).toBe(1);
    expect(invokeCalls.filter((c) => c.args.enabled === false).length).toBe(0);

    // Releasing last consumer restores WS_EX_NOACTIVATE (enabled: false)
    await releaseWindowKeyboardFocus(tokenB);
    expect(getActiveKeyboardFocusCount()).toBe(0);
    expect(invokeCalls.at(-1)).toEqual({
      cmd: "set_window_keyboard_focus",
      args: { enabled: false },
    });

    // Releasing an already-released token is a no-op
    const prevCount = invokeCalls.length;
    await releaseWindowKeyboardFocus(tokenB);
    expect(invokeCalls.length).toBe(prevCount);
  });
});

describe("AccessibleSlider keyboard value calculation", () => {
  test("handles Arrow, Page, Home, and End keys with clamping", () => {
    expect(computeNextSliderValue(50, "ArrowUp", 0, 100, 2, 10)).toBe(52);
    expect(computeNextSliderValue(50, "ArrowRight", 0, 100, 2, 10)).toBe(52);
    expect(computeNextSliderValue(50, "ArrowDown", 0, 100, 2, 10)).toBe(48);
    expect(computeNextSliderValue(50, "ArrowLeft", 0, 100, 2, 10)).toBe(48);
    expect(computeNextSliderValue(50, "PageUp", 0, 100, 2, 10)).toBe(60);
    expect(computeNextSliderValue(50, "PageDown", 0, 100, 2, 10)).toBe(40);
    expect(computeNextSliderValue(50, "Home", 0, 100, 2, 10)).toBe(0);
    expect(computeNextSliderValue(50, "End", 0, 100, 2, 10)).toBe(100);
    expect(computeNextSliderValue(99, "ArrowUp", 0, 100, 2, 10)).toBe(100);
    expect(computeNextSliderValue(1, "ArrowDown", 0, 100, 2, 10)).toBe(0);
    expect(computeNextSliderValue(50, "Enter", 0, 100, 2, 10)).toBeNull();
  });
});

describe("Source code invariants", () => {
  test("zero { focused: payloads remain and all set_window_keyboard_focus calls use the typed helper", () => {
    const walk = (dir) => {
      const files = [];
      for (const entry of fs.readdirSync(dir, { withFileTypes: true })) {
        if (entry.name === "__tests__") continue;
        const full = path.join(dir, entry.name);
        if (entry.isDirectory()) files.push(...walk(full));
        else if (/\.(ts|tsx)$/.test(entry.name)) files.push(full);
      }
      return files;
    };

    const files = walk(srcRoot);
    for (const file of files) {
      const content = fs.readFileSync(file, "utf8");
      expect(content.includes("{ focused:")).toBe(false);
      if (content.includes("set_window_keyboard_focus")) {
        expect(path.basename(file)).toBe("useWindowKeyboardFocus.ts");
      }
    }
  });
});
