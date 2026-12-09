import { useCallback, useEffect, useState } from "react";
import { invoke } from "@tauri-apps/api/core";
import { listen } from "@tauri-apps/api/event";

export type ClipboardEntryKind = "text" | "image" | "files";

export interface ClipboardEntry {
  id: string;
  kind: ClipboardEntryKind;
  text: string;
  pinned: boolean;
  createdAt: number;
  imageDataUrl?: string;
  imageWidth?: number;
  imageHeight?: number;
  nativeImageId?: string;
  filePaths?: string[];
}

export type ClipboardPayloadEvent =
  | string
  | { kind: "text"; text: string }
  | {
      kind: "image";
      label: string;
      thumbnailDataUrl: string;
      width: number;
      height: number;
      nativeImageId: string;
    }
  | {
      kind: "files";
      label: string;
      paths: string[];
    };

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
const MAX_STORED_THUMB_LENGTH = 65_536;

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
        (x): x is Partial<ClipboardEntry> & { id: string; text: string; pinned: boolean; createdAt: number } =>
          Boolean(x) &&
          typeof x.id === "string" &&
          typeof x.text === "string" &&
          typeof x.pinned === "boolean" &&
          typeof x.createdAt === "number"
      )
      .map((x): ClipboardEntry => {
        const kind: ClipboardEntryKind =
          x.kind === "image" || x.kind === "files" ? x.kind : "text";
        return {
          id: x.id,
          kind,
          text: x.text,
          pinned: x.pinned,
          createdAt: x.createdAt,
          imageDataUrl:
            kind === "image" &&
            typeof x.imageDataUrl === "string" &&
            x.imageDataUrl.length <= MAX_STORED_THUMB_LENGTH
              ? x.imageDataUrl
              : undefined,
          imageWidth: typeof x.imageWidth === "number" ? x.imageWidth : undefined,
          imageHeight: typeof x.imageHeight === "number" ? x.imageHeight : undefined,
          filePaths:
            kind === "files" && Array.isArray(x.filePaths)
              ? x.filePaths.filter((p): p is string => typeof p === "string").slice(0, 20)
              : undefined,
        };
      })
      .filter(
        (x) =>
          x.text.length <= MAX_TEXT_LENGTH &&
          (x.kind !== "text" || detectSensitiveText(x.text) === null)
      )
      .slice(0, MAX_ENTRIES);
  } catch {
    return [];
  }
}

interface UseClipboardHistoryOptions {
  enabled: boolean;
  persist: boolean;
  isOpen: boolean;
}

export function useClipboardHistory({
  enabled,
  persist,
  isOpen,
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
      const serializable = items.slice(0, MAX_ENTRIES).map((item) => ({
        ...item,
        // Native image cache IDs are session-scoped in Rust memory.
        nativeImageId: undefined,
        imageDataUrl:
          item.imageDataUrl && item.imageDataUrl.length <= MAX_STORED_THUMB_LENGTH
            ? item.imageDataUrl
            : undefined,
      }));
      localStorage.setItem(STORAGE_KEY, JSON.stringify(serializable));
    } catch {}
  }, [enabled, persist, items]);

  const upsertEntry = useCallback(
    (entry: Omit<ClipboardEntry, "id" | "pinned" | "createdAt">, dedupeKey: (e: ClipboardEntry) => boolean) => {
      setItems((prev) => {
        const existing = prev.find(dedupeKey);
        const pinned = existing?.pinned ?? false;
        const without = prev.filter((e) => !dedupeKey(e));
        const next: ClipboardEntry = {
          ...entry,
          id: existing?.id ?? `${Date.now()}-${Math.random().toString(36).slice(2, 7)}`,
          pinned,
          createdAt: Date.now(),
        };
        const merged = [next, ...without];
        const pinnedItems = merged.filter((e) => e.pinned);
        const unpinnedItems = merged.filter((e) => !e.pinned);
        return [...pinnedItems, ...unpinnedItems].slice(0, MAX_ENTRIES);
      });
    },
    []
  );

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
      upsertEntry(
        { kind: "text", text: trimmed },
        (e) => e.kind === "text" && e.text === trimmed
      );
      return true;
    },
    [enabled, upsertEntry]
  );

  const addPayload = useCallback(
    (payload: ClipboardPayloadEvent) => {
      if (!enabled || !payload) return false;
      if (typeof payload === "string") {
        return addText(payload);
      }
      if (payload.kind === "text") {
        return addText(payload.text);
      }
      if (payload.kind === "image") {
        if (!payload.thumbnailDataUrl || payload.thumbnailDataUrl.length > MAX_STORED_THUMB_LENGTH) {
          return false;
        }
        const label = payload.label?.trim() || `Image ${payload.width}×${payload.height}`;
        upsertEntry(
          {
            kind: "image",
            text: label,
            imageDataUrl: payload.thumbnailDataUrl,
            imageWidth: payload.width,
            imageHeight: payload.height,
            nativeImageId: payload.nativeImageId,
          },
          (e) =>
            e.kind === "image" &&
            ((Boolean(payload.nativeImageId) && e.nativeImageId === payload.nativeImageId) ||
              e.imageDataUrl === payload.thumbnailDataUrl)
        );
        return true;
      }
      if (payload.kind === "files") {
        const cleanPaths = Array.isArray(payload.paths)
          ? payload.paths.map((p) => p.trim()).filter(Boolean).slice(0, 20)
          : [];
        if (cleanPaths.length === 0) return false;
        const label =
          payload.label?.trim() ||
          (cleanPaths.length === 1
            ? cleanPaths[0].split(/[\\/]/).pop() || cleanPaths[0]
            : `${cleanPaths.length} files`);
        const sig = cleanPaths.join("\0");
        upsertEntry(
          {
            kind: "files",
            text: label,
            filePaths: cleanPaths,
          },
          (e) => e.kind === "files" && (e.filePaths ?? []).join("\0") === sig
        );
        return true;
      }
      return false;
    },
    [enabled, addText, upsertEntry]
  );

  // On-demand capture: tries native multi-format capture first, then falls back to Web Clipboard API.
  const captureNow = useCallback(async () => {
    if (!enabled) return;
    try {
      const nativePayload = await invoke<ClipboardPayloadEvent | null>("capture_clipboard_now");
      if (nativePayload) {
        addPayload(nativePayload);
        return;
      }
    } catch {
      // Fall back to navigator.clipboard below.
    }
    if (typeof navigator === "undefined" || !navigator.clipboard?.readText) return;
    try {
      const text = await navigator.clipboard.readText();
      if (text) addText(text);
    } catch {
      // Clipboard read can be denied when window is unfocused; ignore silently.
    }
  }, [enabled, addPayload, addText]);

  // Event-driven OS clipboard listener (Windows WM_CLIPBOARDUPDATE, zero polling).
  useEffect(() => {
    let cancelled = false;
    invoke<boolean>("set_clipboard_listener_enabled", { enabled }).catch(() => {});
    if (!enabled) return;

    const unlistenPromise = listen<ClipboardPayloadEvent>("clipboard-updated", (event) => {
      if (!cancelled && event.payload) {
        addPayload(event.payload);
      }
    });

    return () => {
      cancelled = true;
      void unlistenPromise.then((unlisten) => unlisten());
      invoke<boolean>("set_clipboard_listener_enabled", { enabled: false }).catch(() => {});
    };
  }, [enabled, addPayload]);

  // Fallback on-demand capture when the panel opens (useful on platforms without native listener).
  useEffect(() => {
    if (!enabled || !isOpen) return;
    void captureNow();
  }, [enabled, isOpen, captureNow]);

  const copyItem = useCallback(async (id: string) => {
    const found = items.find((e) => e.id === id);
    if (!found) return false;
    if (found.kind === "text" && navigator.clipboard?.writeText) {
      try {
        await navigator.clipboard.writeText(found.text);
        return true;
      } catch {
        return false;
      }
    }
    return false;
  }, [items]);

  const pasteItem = useCallback(async (id: string) => {
    const found = items.find((e) => e.id === id);
    if (!found) return false;
    try {
      const ok = await invoke<boolean>("paste_clipboard_item", {
        kind: found.kind,
        text: found.kind === "text" ? found.text : null,
        nativeImageId: found.nativeImageId ?? null,
        filePaths: found.filePaths ?? null,
      });
      if (ok) return true;
    } catch {
      // Fall back to copyItem on non-Windows or if native paste fails.
    }
    return copyItem(id);
  }, [items, copyItem]);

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
    pasteItem,
    togglePin,
    removeItem,
    clearUnpinned,
    clearAll,
  };
}
