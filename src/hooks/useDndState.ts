import { useCallback, useEffect, useState } from "react";
import { emit, listen } from "@tauri-apps/api/event";

export const DND_STORAGE_KEY = "nectar-dnd";
export const DND_EVENT_NAME = "nectar-dnd-changed";
const DND_LOCAL_EVENT = "nectar-dnd-local-changed";

export function readStoredDnd(): boolean {
  try {
    return localStorage.getItem(DND_STORAGE_KEY) === "true";
  } catch {
    return false;
  }
}

export function writeStoredDnd(enabled: boolean): void {
  try {
    localStorage.setItem(DND_STORAGE_KEY, String(enabled));
  } catch {
    // Ignore storage errors in restricted environments
  }
}

export function broadcastDndState(enabled: boolean): void {
  writeStoredDnd(enabled);
  try {
    window.dispatchEvent(new CustomEvent(DND_LOCAL_EVENT, { detail: { enabled } }));
  } catch {
    // Ignore if window is unavailable
  }
  try {
    void Promise.resolve(emit(DND_EVENT_NAME, { enabled })).catch(() => {});
  } catch {
    // Ignore when running outside Tauri runtime
  }
}

export function useDndState() {
  const [dndActive, setDndActiveState] = useState<boolean>(readStoredDnd);

  useEffect(() => {
    const onLocal = (event: Event) => {
      const detail = (event as CustomEvent<{ enabled?: boolean }>).detail;
      if (typeof detail?.enabled === "boolean") {
        setDndActiveState(detail.enabled);
      } else {
        setDndActiveState(readStoredDnd());
      }
    };

    const onStorage = (event: StorageEvent) => {
      if (event.key === DND_STORAGE_KEY) {
        setDndActiveState(event.newValue === "true");
      }
    };

    window.addEventListener(DND_LOCAL_EVENT, onLocal);
    window.addEventListener("storage", onStorage);

    let disposed = false;
    let unlisten: (() => void) | undefined;

    try {
      void Promise.resolve(
        listen<{ enabled?: boolean }>(DND_EVENT_NAME, (event) => {
          if (disposed) return;
          const next =
            typeof event.payload?.enabled === "boolean"
              ? event.payload.enabled
              : readStoredDnd();
          writeStoredDnd(next);
          setDndActiveState(next);
        }),
      )
        .then((fn) => {
          if (disposed) fn();
          else unlisten = fn;
        })
        .catch(() => {});
    } catch {
      // Ignore when running outside Tauri runtime
    }

    return () => {
      disposed = true;
      window.removeEventListener(DND_LOCAL_EVENT, onLocal);
      window.removeEventListener("storage", onStorage);
      unlisten?.();
    };
  }, []);

  const setDnd = useCallback((next: boolean) => {
    setDndActiveState(next);
    broadcastDndState(next);
  }, []);

  const toggleDnd = useCallback(() => {
    const next = !readStoredDnd();
    setDndActiveState(next);
    broadcastDndState(next);
    return next;
  }, []);

  return { dndActive, setDnd, toggleDnd };
}
