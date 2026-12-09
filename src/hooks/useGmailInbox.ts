import { useCallback, useEffect, useRef, useState } from "react";
import { invoke } from "@tauri-apps/api/core";
import { emit, listen } from "@tauri-apps/api/event";
import type { UnifiedNotification } from "../notifications/verificationCode";
import {
  GMAIL_INBOX_REFRESH_EVENT,
  GMAIL_INBOX_REQUEST_SYNC_EVENT,
  GMAIL_INBOX_SYNC_EVENT,
} from "./notchCoordinator";

export interface GmailMessageSummary {
  id: string;
  thread_id: string;
  from: string;
  subject: string;
  snippet: string;
  date_ms: number;
  unread: boolean;
  web_url: string;
}

export interface GmailInboxSyncPayload {
  messages: GmailMessageSummary[];
  error: string | null;
}

export function gmailPollIntervalMs(value: unknown): number {
  const seconds = Number(value);
  return [30, 60, 120, 300].includes(seconds) ? seconds * 1000 : 60000;
}

export function safeGmailUrl(value?: string): string {
  try {
    const url = new URL(value || "");
    if (url.origin === "https://mail.google.com" && !url.username && !url.password) {
      return url.href;
    }
  } catch {}
  return "https://mail.google.com/mail/u/0/#inbox";
}

export function gmailNotificationItems(messages: GmailMessageSummary[], dismissed: ReadonlySet<string>): UnifiedNotification[] {
  const seen = new Set<string>();
  return messages.filter((m) => {
    if (!m.id || !m.unread || dismissed.has(m.id) || seen.has(m.id)) return false;
    seen.add(m.id);
    return true;
  }).map((m) => ({
    id: "gmail-" + m.id,
    source: "gmail",
    appName: "Gmail",
    title: m.subject || m.from || "Gmail",
    body: [m.from, m.snippet].filter(Boolean).join(" · "),
    timestampMs: m.date_ms,
    webUrl: safeGmailUrl(m.web_url),
  }));
}

export function useGmailInbox(
  enabled: boolean,
  paused: boolean,
  intervalMs: number,
  isPrimary = true,
) {
  const [messages, setMessages] = useState<GmailMessageSummary[]>([]);
  const [error, setError] = useState<string | null>(null);
  const [dismissed, setDismissed] = useState<Set<string>>(() => new Set());
  const [revision, setRevision] = useState(0);
  const inFlight = useRef(false);
  const latestPayloadRef = useRef<GmailInboxSyncPayload>({ messages: [], error: null });

  const refresh = useCallback(() => {
    if (isPrimary) {
      setRevision((n) => n + 1);
    } else {
      void emit(GMAIL_INBOX_REFRESH_EVENT).catch(() => {});
    }
  }, [isPrimary]);

  const applySyncPayload = useCallback((payload: GmailInboxSyncPayload) => {
    const next = Array.isArray(payload?.messages) ? payload.messages : [];
    const nextError = typeof payload?.error === "string" ? payload.error : null;
    latestPayloadRef.current = { messages: next, error: nextError };
    setMessages(next);
    setError(nextError);
    const validIds = new Set(next.map((m) => m.id));
    setDismissed((prev) => {
      if (prev.size === 0) return prev;
      let changed = false;
      const pruned = new Set<string>();
      for (const id of prev) {
        if (validIds.has(id)) pruned.add(id);
        else changed = true;
      }
      return changed ? pruned : prev;
    });
  }, []);

  useEffect(() => {
    if (!enabled) {
      latestPayloadRef.current = { messages: [], error: null };
      setMessages([]);
      setError(null);
      setDismissed(new Set());
      if (isPrimary) {
        void emit(GMAIL_INBOX_SYNC_EVENT, latestPayloadRef.current).catch(() => {});
      }
      return;
    }
    let active = true;
    const stopConn = listen("gmail-connection-changed", () => {
      if (!active) return;
      latestPayloadRef.current = { messages: [], error: null };
      setMessages([]);
      setError(null);
      setDismissed(new Set());
      if (isPrimary) {
        refresh();
      }
    });

    if (!isPrimary) {
      const stopSync = listen<GmailInboxSyncPayload>(GMAIL_INBOX_SYNC_EVENT, (ev) => {
        if (!active || !ev.payload) return;
        applySyncPayload(ev.payload);
      });
      void emit(GMAIL_INBOX_REQUEST_SYNC_EVENT).catch(() => {});
      return () => {
        active = false;
        void stopConn.then((unlisten) => unlisten()).catch(() => {});
        void stopSync.then((unlisten) => unlisten()).catch(() => {});
      };
    }

    const stopRefreshReq = listen(GMAIL_INBOX_REFRESH_EVENT, () => {
      if (active) refresh();
    });
    const stopSyncReq = listen(GMAIL_INBOX_REQUEST_SYNC_EVENT, () => {
      if (active) {
        void emit(GMAIL_INBOX_SYNC_EVENT, latestPayloadRef.current).catch(() => {});
      }
    });
    return () => {
      active = false;
      void stopConn.then((unlisten) => unlisten()).catch(() => {});
      void stopRefreshReq.then((unlisten) => unlisten()).catch(() => {});
      void stopSyncReq.then((unlisten) => unlisten()).catch(() => {});
    };
  }, [enabled, isPrimary, refresh, applySyncPayload]);

  useEffect(() => {
    if (!enabled || paused) return;
    if (!isPrimary) return;
    let active = true;
    let timer: number | undefined;
    const schedule = (ms: number) => {
      if (active) timer = window.setTimeout(() => void poll(), ms);
    };
    const poll = async () => {
      if (!active) return;
      if (inFlight.current) {
        schedule(1000);
        return;
      }
      inFlight.current = true;
      try {
        const connected = await invoke<boolean>("integration_has_secret", { service: "gmail", account: "refresh-token" });
        if (!active) return;
        if (!connected) {
          const emptyPayload: GmailInboxSyncPayload = { messages: [], error: null };
          latestPayloadRef.current = emptyPayload;
          setMessages([]);
          setError(null);
          void emit(GMAIL_INBOX_SYNC_EVENT, emptyPayload).catch(() => {});
          return;
        }
        const list = await invoke<GmailMessageSummary[]>("gmail_recent_messages", { limit: 8 });
        if (active) {
          const next = Array.isArray(list) ? list : [];
          const payload: GmailInboxSyncPayload = { messages: next, error: null };
          applySyncPayload(payload);
          void emit(GMAIL_INBOX_SYNC_EVENT, payload).catch(() => {});
        }
      } catch {
        if (active) {
          const errMsg = "Gmail refresh failed. Check your connection in Settings.";
          latestPayloadRef.current = { messages: latestPayloadRef.current.messages, error: errMsg };
          setError(errMsg);
          void emit(GMAIL_INBOX_SYNC_EVENT, latestPayloadRef.current).catch(() => {});
        }
      } finally {
        inFlight.current = false;
        schedule(intervalMs);
      }
    };
    const onOnline = () => {
      if (active && !inFlight.current) {
        if (timer !== undefined) window.clearTimeout(timer);
        void poll();
      }
    };
    window.addEventListener("online", onOnline);
    void poll();
    return () => {
      active = false;
      window.removeEventListener("online", onOnline);
      if (timer !== undefined) window.clearTimeout(timer);
    };
  }, [enabled, paused, intervalMs, revision, isPrimary, applySyncPayload]);

  const dismiss = useCallback((ids: string[]) => {
    setDismissed((prev) => new Set([...prev, ...ids]));
  }, []);
  return { messages, error, dismissed, dismiss, refresh };
}
