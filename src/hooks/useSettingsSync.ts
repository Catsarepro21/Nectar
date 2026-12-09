import { useEffect, useRef } from "react";
import { invoke } from "@tauri-apps/api/core";
import { listen } from "@tauri-apps/api/event";

export interface SettingsChangeEvent {
  key: string;
  value: any;
  external: boolean;
}

type SettingsChangeListener = (event: SettingsChangeEvent) => void;

let cachedSettingsPromise: Promise<Record<string, any>> | null = null;
const subscribers = new Set<SettingsChangeListener>();
let busGeneration = 0;
let unlistenSettingsChanged: Promise<() => void> | null = null;
let unlistenExternalChanged: Promise<() => void> | null = null;

export function invalidateSettingsCache(): void {
  cachedSettingsPromise = null;
}

/**
 * Shared per-window cached `load_settings` IPC helper.
 * Deduplicates concurrent and repeated startup reads into a single IPC call per window,
 * and automatically invalidates when `settings-changed` or `settings-external-changed` fires.
 */
export function loadSettings(): Promise<Record<string, any>> {
  if (!cachedSettingsPromise) {
    const pending = invoke<Record<string, any>>("load_settings")
      .then((res) => (res && typeof res === "object" ? res : {}))
      .catch((err) => {
        if (cachedSettingsPromise === pending) {
          cachedSettingsPromise = null;
        }
        throw err;
      });
    cachedSettingsPromise = pending;
  }
  return cachedSettingsPromise;
}

function startSettingsBus() {
  if (unlistenSettingsChanged || unlistenExternalChanged) return;
  const gen = ++busGeneration;

  unlistenSettingsChanged = listen<{ key: string; value: any }>(
    "settings-changed",
    (event) => {
      if (gen !== busGeneration) return;
      invalidateSettingsCache();
      const { key, value } = event.payload;
      for (const listener of [...subscribers]) {
        listener({ key, value, external: false });
      }
    }
  );

  unlistenExternalChanged = listen<{ key: string; value: any }>(
    "settings-external-changed",
    (event) => {
      if (gen !== busGeneration) return;
      invalidateSettingsCache();
      const { key, value } = event.payload;

      if (typeof localStorage !== "undefined") {
        if (value !== null && value !== undefined) {
          localStorage.setItem(key, String(value));
        } else {
          localStorage.removeItem(key);
        }
      }

      for (const listener of [...subscribers]) {
        listener({ key, value, external: true });
      }
    }
  );
}

function stopSettingsBus() {
  busGeneration++;
  const sc = unlistenSettingsChanged;
  const sec = unlistenExternalChanged;
  unlistenSettingsChanged = null;
  unlistenExternalChanged = null;
  sc?.then((fn) => fn());
  sec?.then((fn) => fn());
}

/**
 * Subscribe to the ref-counted per-window settings event bus.
 * Registers at most one `settings-changed` and one `settings-external-changed` Tauri listener per window.
 */
export function subscribeSettingsChanges(listener: SettingsChangeListener): () => void {
  const wasEmpty = subscribers.size === 0;
  subscribers.add(listener);
  if (wasEmpty) {
    startSettingsBus();
  }
  return () => {
    if (!subscribers.delete(listener)) return;
    if (subscribers.size === 0) {
      stopSettingsBus();
    }
  };
}

function convertSettingValue(value: any): any {
  if (value === "true") return true;
  if (value === "false") return false;
  if (typeof value === "string" && !isNaN(Number(value))) return Number(value);
  return value;
}

/**
 * Centralized settings sync hook. Subscribes to the shared per-window settings bus for:
 * - `settings-changed` — emitted by save_setting (nectar keys, native values)
 * - `settings-external-changed` — emitted by file watcher for external edits (nectar keys, string values)
 *
 * Both events use the same nectar-prefixed keys (e.g. "nectar-dock-enabled").
 * Values may pass through String() conversion in the frontend, producing
 * "true"/"false" strings — the hook auto-converts these to booleans.
 *
 * Uses a ref for handlers so listeners are registered once (not re-registered
 * on every render when a new object literal is passed).
 *
 * @param handlers - Map of nectar-prefixed key → setter
 * @param deps - Optional additional dependency array
 */
export function useSettingsSync(
  handlers: Record<string, (value: any) => void>,
  deps?: React.DependencyList
) {
  const handlersRef = useRef(handlers);
  handlersRef.current = handlers;

  useEffect(() => {
    return subscribeSettingsChanges(({ key, value }) => {
      const handler = handlersRef.current[key];
      if (handler && value !== null && value !== undefined) {
        handler(convertSettingValue(value));
      }
    });
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, deps ?? []);
}
