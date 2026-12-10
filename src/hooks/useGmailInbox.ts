import { useCallback, useEffect, useRef, useState } from "react";
import { invoke } from "@tauri-apps/api/core";
import { listen } from "@tauri-apps/api/event";
import type { UnifiedNotification } from "../notifications/verificationCode";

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
  const inFlightGen = useRef<number | null>(null);
  const requestGeneration = useRef(0);
  const refresh = useCallback(() => {
    requestGeneration.current += 1;
    setRevision((n) => n + 1);
  }, []);

  useEffect(() => {
    if (!enabled) {
      requestGeneration.current += 1;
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
    const schedule = (ms: number) => {
      if (active) timer = window.setTimeout(() => void poll(), ms);
    };
    const poll = async () => {
      if (!active) return;
      const request = requestGeneration.current;
      if (inFlightGen.current === request) {
        schedule(1000);
        return;
      }
      inFlightGen.current = request;
      const isCurrent = () => active && request === requestGeneration.current;
      try {
        const connected = await invoke<boolean>("integration_has_secret", { service: "gmail", account: "refresh-token" });
        if (!isCurrent()) return;
        if (!connected) {
          setMessages([]);
          setError(null);
          return;
        }
        const list = await invoke<GmailMessageSummary[]>("gmail_recent_messages", { limit: 8 });
        if (isCurrent()) {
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
        if (isCurrent()) {
          setError("Gmail refresh failed. Check your connection in Settings.");
        }
      } finally {
        if (inFlightGen.current === request) {
          inFlightGen.current = null;
        }
        if (isCurrent()) {
          schedule(intervalMs);
        }
      }
    };
    const onOnline = () => {
      if (active && inFlightGen.current !== requestGeneration.current) {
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
  }, [enabled, paused, intervalMs, revision]);

  const dismiss = useCallback((ids: string[]) => {
    setDismissed((prev) => new Set([...prev, ...ids]));
  }, []);
  return { messages, error, dismissed, dismiss, refresh };
}
