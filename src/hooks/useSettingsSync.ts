import { listen } from "@tauri-apps/api/event";
import { useEffect, useRef } from "react";

function convertSettingValue(value: any): any {
  if (value === "true") return true;
  if (value === "false") return false;
  if (typeof value === "string" && !isNaN(Number(value))) return Number(value);
  return value;
}

/**
 * Centralized settings sync hook. Listens to:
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
  deps?: React.DependencyList,
) {
  const handlersRef = useRef(handlers);
  handlersRef.current = handlers;

  const depsKey = deps ? deps.map((d) => String(d)).join("\u0000") : "";

  useEffect(() => {
    void depsKey;
    const unlistenSC = listen<{ key: string; value: any }>(
      "settings-changed",
      (event) => {
        const { key, value } = event.payload;
        const handler = handlersRef.current[key];
        if (handler && value !== null && value !== undefined) {
          handler(convertSettingValue(value));
        }
      },
    );

    const unlistenSEC = listen<{ key: string; value: any }>(
      "settings-external-changed",
      (event) => {
        const { key, value } = event.payload;

        if (value !== null) {
          localStorage.setItem(key, String(value));
        } else {
          localStorage.removeItem(key);
        }

        const handler = handlersRef.current[key];
        if (handler && value !== null && value !== undefined) {
          handler(convertSettingValue(value));
        }
      },
    );

    return () => {
      unlistenSC.then((fn) => fn());
      unlistenSEC.then((fn) => fn());
    };
  }, [depsKey]);
}
