import { useCallback, useEffect, useState } from "react";
import { invoke } from "@tauri-apps/api/core";
import { listen } from "@tauri-apps/api/event";

export interface ClipboardEntry {
  id: string;
  text: string;
  pinned: boolean;
  createdAt: number;
}

export type SensitiveReason =
  | "private-key"
  | "auth-token"
  | "jwt"
  | "ssn"
  | "payment-card"
  | "otp";

const STORAGE_KEY = "nectar-clipboard-items";
const MAX_ENTRIES = 20;
const MAX_TEXT_LENGTH = 4000;

function passesLuhn(digits: string): boolean {
  let sum = 0;
  let alt = false;
  for (let i = digits.length - 1; i >= 0; i--) {
    let n = digits.charCodeAt(i) - 48;
    if (alt) {
      n *= 2;
      if (n > 9) n -= 9;
    }
    sum += n;
    alt = !alt;
  }
  return sum % 10 === 0;
}

/**
 * Local heuristic detector for common secrets and sensitive personal data.
 * Runs synchronously in memory so flagged items are never stored.
 */
export function detectSensitiveText(raw: string): SensitiveReason | null {
  const text = raw.trim();
  if (!text) return null;

  if (/-----BEGIN [A-Z0-9 ]*PRIVATE KEY-----/.test(text)) {
    return "private-key";
  }

  if (
    /\b(Bearer\s+[A-Za-z0-9._\-]{16,}|ak_[A-Za-z0-9_-]{16,}|gh[pousr]_[A-Za-z0-9]{20,}|github_pat_[A-Za-z0-9_]{20,}|sk-[A-Za-z0-9\-_]{16,}|sk_(?:live|test)_[A-Za-z0-9]{16,}|AIza[0-9A-Za-z\-_]{30,}|AKIA[0-9A-Z]{16}|xox[baprs]-[A-Za-z0-9\-]{10,})\b/.test(
      text
    )
  ) {
    return "auth-token";
  }

  if (/^eyJ[A-Za-z0-9_-]{8,}\.eyJ[A-Za-z0-9_-]{8,}\.[A-Za-z0-9_-]{8,}$/.test(text)) {
    return "jwt";
  }

  if (/\b\d{3}-\d{2}-\d{4}\b/.test(text)) {
    return "ssn";
  }

  const cardCandidate = text.replace(/[\s-]/g, "");
  if (/^\d{13,19}$/.test(cardCandidate) && passesLuhn(cardCandidate)) {
    return "payment-card";
  }

  if (/^\d{6,8}$/.test(text)) {
    return "otp";
  }

  return null;
}

function loadStoredItems(): ClipboardEntry[] {
  try {
    const raw = localStorage.getItem(STORAGE_KEY);
    if (!raw) return [];
    const parsed = JSON.parse(raw);
    if (!Array.isArray(parsed)) return [];
    return parsed
      .filter(
        (x): x is ClipboardEntry =>
          x &&
          typeof x.id === "string" &&
          typeof x.text === "string" &&
          typeof x.pinned === "boolean" &&
          typeof x.createdAt === "number"
      )
      .filter((x) => x.text.length <= MAX_TEXT_LENGTH && detectSensitiveText(x.text) === null)
      .slice(0, MAX_ENTRIES);
  } catch {
    return [];
  }
}

interface UseClipboardHistoryOptions {
  enabled: boolean;
  persist: boolean;
  isOpen: boolean;
  paused?: boolean;
}

export function useClipboardHistory({
  enabled,
  persist,
  isOpen,
  paused = false,
}: UseClipboardHistoryOptions) {
  const [items, setItems] = useState<ClipboardEntry[]>(() =>
    enabled && persist ? loadStoredItems() : []
  );
  const [skippedSensitiveCount, setSkippedSensitiveCount] = useState(0);

  // Clear local storage whenever disabled or persistence is turned off.
  useEffect(() => {
    if (!enabled) {
      setItems([]);
      setSkippedSensitiveCount(0);
      try {
        localStorage.removeItem(STORAGE_KEY);
      } catch {}
      return;
    }
    if (!persist) {
      try {
        localStorage.removeItem(STORAGE_KEY);
      } catch {}
      return;
    }
    try {
      localStorage.setItem(STORAGE_KEY, JSON.stringify(items.slice(0, MAX_ENTRIES)));
    } catch {}
  }, [enabled, persist, items]);

  const addText = useCallback(
    (rawText: string) => {
      if (!enabled) return false;
      const trimmed = rawText.trim();
      if (!trimmed) return false;
      if (detectSensitiveText(trimmed) !== null) {
        setSkippedSensitiveCount((c) => c + 1);
        return false;
      }
      if (trimmed.length > MAX_TEXT_LENGTH) return false;
      const bounded = trimmed;
      setItems((prev) => {
        const existing = prev.find((e) => e.text === bounded);
        const pinned = existing?.pinned ?? false;
        const without = prev.filter((e) => e.text !== bounded);
        const next: ClipboardEntry = {
          id: existing?.id ?? `${Date.now()}-${Math.random().toString(36).slice(2, 7)}`,
          text: bounded,
          pinned,
          createdAt: Date.now(),
        };
        const merged = [next, ...without];
        const pinnedItems = merged.filter((e) => e.pinned);
        const unpinnedItems = merged.filter((e) => !e.pinned);
        return [...pinnedItems, ...unpinnedItems].slice(0, MAX_ENTRIES);
      });
      return true;
    },
    [enabled]
  );

  // On-demand capture: reads system clipboard only when panel opens or user triggers capture.
  const captureNow = useCallback(async () => {
    if (!enabled || typeof navigator === "undefined" || !navigator.clipboard?.readText) return;
    try {
      const text = await navigator.clipboard.readText();
      if (text) addText(text);
    } catch {
      // Clipboard read can be denied when window is unfocused; ignore silently.
    }
  }, [enabled, addText]);

  // Event-driven OS clipboard listener (Windows WM_CLIPBOARDUPDATE, zero polling).
  // Releasing the lease while paused (e.g. fullscreen gaming) preserves captured history.
  const listenerActive = enabled && !paused;
  useEffect(() => {
    let cancelled = false;
    invoke<boolean>("set_clipboard_listener_enabled", { enabled: listenerActive }).catch(() => {});
    if (!listenerActive) return;

    const unlistenPromise = listen<string>("clipboard-updated", (event) => {
      if (!cancelled && typeof event.payload === "string") {
        addText(event.payload);
      }
    });

    return () => {
      cancelled = true;
      void unlistenPromise.then((unlisten) => unlisten());
      invoke<boolean>("set_clipboard_listener_enabled", { enabled: false }).catch(() => {});
    };
  }, [listenerActive, addText]);

  // Fallback on-demand capture when the panel opens (useful on platforms without native listener).
  useEffect(() => {
    if (!enabled || !isOpen) return;
    void captureNow();
  }, [enabled, isOpen, captureNow]);

  const copyItem = useCallback(async (id: string) => {
    const found = items.find((e) => e.id === id);
    if (!found || !navigator.clipboard?.writeText) return false;
    try {
      await navigator.clipboard.writeText(found.text);
      return true;
    } catch {
      return false;
    }
  }, [items]);

  const togglePin = useCallback((id: string) => {
    setItems((prev) => {
      const updated = prev.map((e) => (e.id === id ? { ...e, pinned: !e.pinned } : e));
      const pinned = updated.filter((e) => e.pinned);
      const unpinned = updated.filter((e) => !e.pinned);
      return [...pinned, ...unpinned];
    });
  }, []);

  const removeItem = useCallback((id: string) => {
    setItems((prev) => prev.filter((e) => e.id !== id));
  }, []);

  const clearUnpinned = useCallback(() => {
    setItems((prev) => prev.filter((e) => e.pinned));
  }, []);

  const clearAll = useCallback(() => {
    setItems([]);
    setSkippedSensitiveCount(0);
    try {
      localStorage.removeItem(STORAGE_KEY);
    } catch {}
  }, []);

  return {
    items,
    skippedSensitiveCount,
    captureNow,
    copyItem,
    togglePin,
    removeItem,
    clearUnpinned,
    clearAll,
  };
}
