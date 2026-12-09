import { useCallback, useEffect, useRef, useState } from "react";
import { invoke } from "@tauri-apps/api/core";
import { listen } from "@tauri-apps/api/event";
import type { UnifiedNotification } from "../notifications/verificationCode";
import { isSurfaceVisible, subscribeSurfaceVisibility } from "./visibleInterval";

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

export function useGmailInbox(enabled: boolean, paused: boolean, intervalMs: number) {
  const [messages, setMessages] = useState<GmailMessageSummary[]>([]);
  const [error, setError] = useState<string | null>(null);
  const [dismissed, setDismissed] = useState<Set<string>>(() => new Set());
  const [revision, setRevision] = useState(0);
  const inFlight = useRef(false);
  const refresh = useCallback(() => setRevision((n) => n + 1), []);

  useEffect(() => {
    if (!enabled) {
      setMessages([]);
      setError(null);
      setDismissed(new Set());
      return;
    }
    let active = true;
    const stop = listen("gmail-connection-changed", () => {
      if (!active) return;
      setMessages([]);
      setError(null);
      setDismissed(new Set());
      refresh();
    });
    return () => {
      active = false;
      void stop.then((unlisten) => unlisten()).catch(() => {});
    };
  }, [enabled, refresh]);

  useEffect(() => {
    if (!enabled || paused) return;
    let active = true;
    let timer: number | undefined;
    const clearTimer = () => {
      if (timer !== undefined) {
        window.clearTimeout(timer);
        timer = undefined;
      }
    };
    const schedule = (ms: number) => {
      clearTimer();
      if (active && isSurfaceVisible()) {
        timer = window.setTimeout(() => {
          timer = undefined;
          void poll();
        }, ms);
      }
    };
    const poll = async () => {
      if (!active || !isSurfaceVisible()) return;
      if (inFlight.current) {
        schedule(1000);
        return;
      }
      inFlight.current = true;
      try {
        const connected = await invoke<boolean>("integration_has_secret", { service: "gmail", account: "refresh-token" });
        if (!active) return;
        if (!connected) {
          setMessages([]);
          setError(null);
          return;
        }
        const list = await invoke<GmailMessageSummary[]>("gmail_recent_messages", { limit: 8 });
        if (active) {
          const next = Array.isArray(list) ? list : [];
          setMessages(next);
          setError(null);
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
        }
      } catch {
        if (active) {
          setError("Gmail refresh failed. Check your connection in Settings.");
        }
      } finally {
        inFlight.current = false;
        schedule(intervalMs);
      }
    };
    const onOnline = () => {
      if (active && isSurfaceVisible() && !inFlight.current) {
        clearTimer();
        void poll();
      }
    };
    const unsubscribeVisibility = subscribeSurfaceVisibility(() => {
      if (!active) return;
      if (!isSurfaceVisible()) {
        clearTimer();
      } else if (!inFlight.current) {
        clearTimer();
        void poll();
      }
    });
    window.addEventListener("online", onOnline);
    if (isSurfaceVisible()) {
      void poll();
    }
    return () => {
      active = false;
      unsubscribeVisibility();
      window.removeEventListener("online", onOnline);
      clearTimer();
    };
  }, [enabled, paused, intervalMs, revision]);

  const dismiss = useCallback((ids: string[]) => {
    setDismissed((prev) => new Set([...prev, ...ids]));
  }, []);
  return { messages, error, dismissed, dismiss, refresh };
}
