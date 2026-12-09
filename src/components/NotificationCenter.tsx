import { useCallback, useEffect, useMemo, useRef, useState } from "react";
import { motion, AnimatePresence } from "framer-motion";
import { invoke } from "@tauri-apps/api/core";
import { openUrl } from "@tauri-apps/plugin-opener";
import {
  Bell,
  Mail,
  MessageSquare,
  ChevronDown,
  ChevronRight,
  Copy,
  Check,
  X,
  ShieldAlert,
  ExternalLink,
  Trash2,
  RefreshCw,
} from "lucide-react";
import { PANEL_SPRING, PANEL_EXIT } from "../motion";
import {
  getEphemeralCode,
  groupNotificationsByApp,
  type UnifiedNotification,
} from "../notifications/verificationCode";
import { useT, dateLocale } from "../i18n";
import { safeGmailUrl } from "../hooks/useGmailInbox";
import "./panels.css";

type FilterMode = "all" | "windows" | "bluebubbles" | "gmail" | "codes";

export interface BlueBubblesNotification {
  guid: string;
  chat_guid: string;
  sender: string;
  text: string;
  date_ms: number;
}

export interface NativeNotificationItem {
  id: string;
  app_name: string;
  title: string;
  hwnd: number;
  timestamp_ms: number;
}

interface BlueBubblesChat {
  guid: string;
  display_name: string;
  address: string;
  last_message: string;
  last_date_ms: number;
  is_from_me: boolean;
}

interface NotificationCenterProps {
  items: UnifiedNotification[];
  winAccessStatus: string;
  bbUrl: string;
  bbEnabled?: boolean;
  bbStreamStatus?: string;
  paused?: boolean;
  onRequestWinAccess: () => void;
  onDismiss: (item: UnifiedNotification) => void;
  onDismissGroup: (appName: string, source: "windows" | "bluebubbles" | "gmail") => void;
  onClearAll: () => void;
}

function isSafeHttpOrigin(url: string): boolean {
  try {
    const u = new URL(url.trim());
    const loopback = u.hostname === "localhost" || u.hostname === "127.0.0.1" || u.hostname === "[::1]";
    return u.protocol === "https:" || (u.protocol === "http:" && loopback);
  } catch {
    return false;
  }
}

export function NotificationCenter({
  items,
  winAccessStatus,
  bbUrl,
  bbEnabled = false,
  bbStreamStatus = "disconnected",
  paused = false,
  onRequestWinAccess,
  onDismiss,
  onDismissGroup,
  onClearAll,
}: NotificationCenterProps) {
  const t = useT();
  const [filter, setFilter] = useState<FilterMode>("all");
  const [collapsed, setCollapsed] = useState<Record<string, boolean>>({});
  const [copiedId, setCopiedId] = useState<string | null>(null);
  const [bbChats, setBbChats] = useState<BlueBubblesChat[]>([]);
  const [bbChatsError, setBbChatsError] = useState<string | null>(null);
  const [bbChatsLoading, setBbChatsLoading] = useState(false);
  const timerRef = useRef<number | null>(null);

  useEffect(() => {
    return () => {
      if (timerRef.current !== null) window.clearTimeout(timerRef.current);
    };
  }, []);

  const refreshBbChats = useCallback(async () => {
    if (!bbEnabled || !bbUrl.trim() || paused) return;
    setBbChatsLoading(true);
    try {
      const list = await invoke<BlueBubblesChat[]>("bluebubbles_recent_chats", {
        serverUrl: bbUrl,
        limit: 4,
      });
      setBbChats(Array.isArray(list) ? list : []);
      setBbChatsError(null);
    } catch (e) {
      setBbChatsError(String(e));
    } finally {
      setBbChatsLoading(false);
    }
  }, [bbEnabled, bbUrl, paused]);

  // On-demand fetch only when the BlueBubbles filter is opened (zero continuous REST polling).
  useEffect(() => {
    if (filter !== "bluebubbles" || !bbEnabled || !bbUrl.trim() || paused) return;
    void refreshBbChats();
  }, [filter, bbEnabled, bbUrl, paused, refreshBbChats]);

  const openChatGuid = (guid: string) => {
    if (!isSafeHttpOrigin(bbUrl)) return;
    const base = bbUrl.trim().replace(/\/+$/, "");
    const target = guid ? `${base}/?chat=${encodeURIComponent(guid)}` : base;
    void openUrl(target).catch(() => {});
  };

  const enriched = useMemo(
    () =>
      items.map((item) => ({
        item,
        code: getEphemeralCode(item),
      })),
    [items]
  );

  const codeCount = useMemo(() => enriched.filter((e) => e.code !== null).length, [enriched]);
  const counts = useMemo(() => ({
    all: items.length,
    windows: items.filter((item) => item.source === "windows").length,
    bluebubbles: items.filter((item) => item.source === "bluebubbles").length,
    gmail: items.filter((item) => item.source === "gmail").length,
    codes: codeCount,
  }), [items, codeCount]);
  const locale = dateLocale();
  const timeFormatter = useMemo(() => new Intl.DateTimeFormat(locale, {
    hour: "numeric", minute: "2-digit",
  }), [locale]);

  const filteredItems = useMemo(() => {
    if (filter === "windows") return enriched.filter((e) => e.item.source === "windows");
    if (filter === "bluebubbles") return enriched.filter((e) => e.item.source === "bluebubbles");
    if (filter === "gmail") return enriched.filter((e) => e.item.source === "gmail");
    if (filter === "codes") return enriched.filter((e) => e.code !== null);
    return enriched;
  }, [enriched, filter]);

  const codeMap = useMemo(() => {
    const m = new Map<string, string>();
    for (const e of filteredItems) {
      if (e.code) m.set(e.item.id, e.code);
    }
    return m;
  }, [filteredItems]);

  const groups = useMemo(
    () => groupNotificationsByApp(filteredItems.map((e) => e.item)),
    [filteredItems]
  );

  const copyCode = async (id: string, code: string) => {
    if (!navigator.clipboard?.writeText) return;
    try {
      await navigator.clipboard.writeText(code);
      setCopiedId(id);
      if (timerRef.current !== null) window.clearTimeout(timerRef.current);
      timerRef.current = window.setTimeout(() => {
        timerRef.current = null;
        setCopiedId((cur) => (cur === id ? null : cur));
      }, 1400);
    } catch {}
  };

  const openNotificationApp = (item: UnifiedNotification) => {
    if (item.source === "gmail") {
      void openUrl(safeGmailUrl(item.webUrl)).catch(() => {});
      return;
    }
    if (item.source === "bluebubbles") {
      if (!isSafeHttpOrigin(bbUrl)) return;
      const base = bbUrl.trim().replace(/\/+$/, "");
      const target = item.chatGuid ? `${base}/?chat=${encodeURIComponent(item.chatGuid)}` : base;
      void openUrl(target).catch(() => {});
      return;
    }
    void invoke("open_notification_center").catch(() => {});
  };

  const renderAppIcon = (appName: string, source: "windows" | "bluebubbles" | "gmail") => {
    if (source === "bluebubbles") return <MessageSquare size={12} />;
    if (source === "gmail" || appName.toLowerCase().includes("outlook")) return <Mail size={12} />;
    return <Bell size={12} />;
  };

  return (
    <div className="nc-panel" onClick={(e) => e.stopPropagation()}>
      <div className="studio-nc-heading"><Bell size={14} aria-hidden="true" /><span>{t("nc.title")}</span><span className="studio-nc-total">{items.length}</span></div>
      <div className="nc-header">
        <div className="nc-filters" role="group" aria-label={t("nc.title")}>
          {(["all", "windows", "bluebubbles", "gmail", "codes"] as const).map((f) => (
            <button
              key={f}
              type="button"
              aria-pressed={filter === f}
              className={`nc-filter-chip${filter === f ? " active" : ""}`}
              onClick={() => setFilter(f)}
            >
              {t(`nc.filter.${f}`)}
              {counts[f] > 0 && <span className="nc-count">{counts[f]}</span>}
            </button>
          ))}
        </div>
        {items.length > 0 && (
          <button
            type="button"
            className="clip-icon-btn clip-icon-btn--danger"
            onClick={onClearAll}
            title={t("nc.clearAll")}
            aria-label={t("nc.clearAll")}
          >
            <Trash2 size={11} />
          </button>
        )}
      </div>

      {winAccessStatus !== "allowed" && winAccessStatus !== "unsupported" && (
        <div className="nc-perm-banner">
          <span className="nc-perm-text">
            <ShieldAlert size={12} />
            {t("nc.permissionNeeded")}
          </span>
          <button type="button" className="nc-perm-btn" onClick={onRequestWinAccess}>
            {t("nc.grantPermission")}
          </button>
        </div>
      )}

      {groups.length === 0 && !(filter === "bluebubbles" && bbEnabled && bbUrl.trim()) ? (
        <div className="nc-empty studio-nc-empty"><span className="studio-nc-empty-icon"><Bell size={22} strokeWidth={1.5} aria-hidden="true" /></span><span>{t("nc.empty")}</span></div>
      ) : (
        <div className="nc-groups">
          {groups.map((group) => {
            const groupKey = `${group.source}:${group.appName}`;
            const isCollapsed = !!collapsed[groupKey];
            return (
              <div key={groupKey} className="nc-group">
                <div className="nc-group-head">
                  <button
                    type="button"
                    className="nc-group-toggle"
                    onClick={() => setCollapsed((prev) => ({ ...prev, [groupKey]: !prev[groupKey] }))}
                    aria-expanded={!isCollapsed}
                  >
                    {isCollapsed ? <ChevronRight size={11} /> : <ChevronDown size={11} />}
                    <span className="nc-app-badge">{renderAppIcon(group.appName, group.source)}</span>
                    <span className="nc-app-name">{group.appName}</span>
                    <span className="nc-count">{group.items.length}</span>
                  </button>
                  <button
                    type="button"
                    className="clip-icon-btn"
                    onClick={() => onDismissGroup(group.appName, group.source)}
                    title={t("nc.dismissGroup")}
                    aria-label={t("nc.dismissGroup")}
                  >
                    <X size={10} />
                  </button>
                </div>

                <AnimatePresence initial={false}>
                  {!isCollapsed && (
                    <motion.div
                      className="nc-group-list"
                      initial={{ opacity: 0, height: 0 }}
                      animate={{ opacity: 1, height: "auto" }}
                      exit={{ opacity: 0, height: 0, transition: PANEL_EXIT }}
                      transition={PANEL_SPRING}
                    >
                      {group.items.slice().sort((a, b) => b.timestampMs - a.timestampMs).map((item) => {
                        const code = codeMap.get(item.id);
                        return (
                          <motion.div key={item.id} className="nc-card" initial={{opacity: 0, y: 3}} animate={{opacity: 1, y: 0}} transition={{duration: 0.16}}>
                            <button
                              type="button"
                              className="nc-card-main"
                              onClick={() => openNotificationApp(item)}
                              title={t("nc.openApp")}
                            >
                              <span className="studio-nc-title-row"><span className="nc-card-title">{item.title}</span>{Number.isFinite(item.timestampMs) && item.timestampMs > 0 && item.timestampMs <= 8640000000000000 && <time className="studio-nc-time" dateTime={new Date(item.timestampMs).toISOString()}>{timeFormatter.format(item.timestampMs)}</time>}</span>
                              {item.body && <span className="nc-card-body">{item.body}</span>}
                            </button>
                            <div className="nc-card-actions">
                              {code && (
                                <button
                                  type="button"
                                  className="nc-otp-btn"
                                  onClick={() => void copyCode(item.id, code)}
                                  title={t("nc.copyCode")}
                                  aria-label={t("nc.copyCode")}
                                >
                                  {copiedId === item.id ? <Check size={10} /> : <Copy size={10} />}
                                  <span>{copiedId === item.id ? t("nc.copied") : code}</span>
                                </button>
                              )}
                              <button
                                type="button"
                                className="clip-icon-btn"
                                onClick={() => openNotificationApp(item)}
                                title={t("nc.openApp")}
                                aria-label={t("nc.openApp")}
                              >
                                <ExternalLink size={10} />
                              </button>
                              <button
                                type="button"
                                className="clip-icon-btn"
                                onClick={() => onDismiss(item)}
                                title={t("nc.dismiss")}
                                aria-label={t("nc.dismiss")}
                              >
                                <X size={10} />
                              </button>
                            </div>
                          </motion.div>
                        );
                      })}
                    </motion.div>
                  )}
                </AnimatePresence>
              </div>
            );
          })}

          {filter === "bluebubbles" && bbEnabled && bbUrl.trim() && (
            <div className="nc-group nc-recent-chats">
              <div className="nc-group-head">
                <span className="ni-card-title">
                  <MessageSquare size={12} />
                  Recent Chats
                  <span
                    className={`ni-dot ni-dot--${bbStreamStatus === "connected" ? "connected" : bbStreamStatus === "reconnecting" ? "pro_required" : "offline"}`}
                    title={`Socket.IO: ${bbStreamStatus}`}
                  />
                </span>
                <div className="ni-srgb-controls">
                  <button
                    type="button"
                    className="clip-icon-btn"
                    disabled={bbChatsLoading || paused}
                    onClick={() => void refreshBbChats()}
                    title={t("integrations.refresh")}
                    aria-label={t("integrations.refresh")}
                  >
                    <RefreshCw size={10} />
                  </button>
                  <button
                    type="button"
                    className="clip-icon-btn"
                    onClick={() => openChatGuid("")}
                    title={t("integrations.openApp")}
                    aria-label={t("integrations.openApp")}
                  >
                    <ExternalLink size={10} />
                  </button>
                </div>
              </div>
              <div className="nc-group-list">
                {bbChatsError && bbChats.length === 0 ? (
                  <div className="ni-muted">{bbChatsError}</div>
                ) : bbChats.length === 0 ? (
                  <div className="ni-muted">{t("integrations.bluebubbles.empty")}</div>
                ) : (
                  <div className="ni-chat-list">
                    {bbChats.map((chat) => (
                      <button
                        key={chat.guid}
                        type="button"
                        className="ni-chat-row"
                        onClick={() => openChatGuid(chat.guid)}
                        title={chat.last_message || chat.display_name}
                      >
                        <span className="ni-chat-name">{chat.display_name}</span>
                        <span className="ni-chat-msg">
                          {chat.is_from_me ? `${t("integrations.you")}: ` : ""}
                          {chat.last_message || "…"}
                        </span>
                      </button>
                    ))}
                  </div>
                )}
              </div>
            </div>
          )}
        </div>
      )}
    </div>
  );
}
