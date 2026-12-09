import { invoke } from "@tauri-apps/api/core";
import { openUrl } from "@tauri-apps/plugin-opener";
import {
  Bell,
  Check,
  Copy,
  ExternalLink,
  Mail,
  MessageSquare,
  Power,
  RefreshCw,
  Shuffle,
  SkipBack,
  SkipForward,
  Sparkles,
  X,
} from "lucide-react";
import { useCallback, useEffect, useState } from "react";
import { type GmailMessageSummary, safeGmailUrl } from "../hooks/useGmailInbox";
import { useT } from "../i18n";
import {
  buildSignalRgbEffectUrl,
  buildSignalRgbViewUrl,
  parseSignalRgbFavorites,
  SIGNALRGB_FAVORITES_KEY,
  SIGNALRGB_VIEWS,
} from "../integrations/signalrgbUrls";
import { getEphemeralCode } from "../notifications/verificationCode";
import "./panels.css";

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

interface SignalRgbStatus {
  state: "connected" | "pro_required" | "offline";
  effect_name?: string | null;
  enabled?: boolean | null;
  brightness?: number | null;
  message?: string | null;
}

interface NotchIntegrationsProps {
  bbEnabled: boolean;
  bbUrl: string;
  bbStreamStatus: string;
  bbLiveMessages: BlueBubblesNotification[];
  srgbEnabled: boolean;
  srgbUrl: string;
  winNotifEnabled: boolean;
  winNotifications: NativeNotificationItem[];
  onDismissWinNotif: (id: string) => void;
  paused: boolean;
  gmailEnabled: boolean;
  gmailMessages: GmailMessageSummary[];
  gmailError: string | null;
  onRefreshGmail: () => void;
}

export function NotchIntegrations({
  bbEnabled,
  bbUrl,
  bbStreamStatus,
  bbLiveMessages,
  srgbEnabled,
  srgbUrl,
  winNotifEnabled,
  winNotifications,
  onDismissWinNotif,
  paused,
  gmailEnabled,
  gmailMessages,
  gmailError,
  onRefreshGmail,
}: NotchIntegrationsProps) {
  const t = useT();
  const [chats, setChats] = useState<BlueBubblesChat[]>([]);
  const [bbError, setBbError] = useState<string | null>(null);
  const [srgbStatus, setSrgbStatus] = useState<SignalRgbStatus | null>(null);
  const [copiedCodeId, setCopiedCodeId] = useState<string | null>(null);
  const [loading, setLoading] = useState(false);
  const favorites = parseSignalRgbFavorites(
    localStorage.getItem(SIGNALRGB_FAVORITES_KEY),
  );

  const refresh = useCallback(async () => {
    if (paused) return;
    setLoading(true);
    try {
      if (bbEnabled && bbUrl.trim()) {
        try {
          const list = await invoke<BlueBubblesChat[]>(
            "bluebubbles_recent_chats",
            {
              serverUrl: bbUrl,
              limit: 4,
            },
          );
          setChats(Array.isArray(list) ? list : []);
          setBbError(null);
        } catch (e) {
          setBbError(String(e));
        }
      }
      if (srgbEnabled) {
        try {
          const st = await invoke<SignalRgbStatus>("signalrgb_status", {
            baseUrl: srgbUrl,
          });
          setSrgbStatus(st);
        } catch (e) {
          setSrgbStatus({ state: "offline", message: String(e) });
        }
      }
    } finally {
      setLoading(false);
    }
  }, [bbEnabled, bbUrl, srgbEnabled, srgbUrl, paused]);

  // On-demand fetch when panel opens (zero continuous REST polling).
  useEffect(() => {
    void refresh();
  }, [refresh]);

  const openChatGuid = (guid: string) => {
    const clean = bbUrl.trim().replace(/\/+$/, "");
    if (!clean) return;
    const target = guid ? `${clean}/?chat=${encodeURIComponent(guid)}` : clean;
    void openUrl(target).catch(() => {});
  };

  const activateWinNotif = async (notif: NativeNotificationItem) => {
    try {
      const focused = await invoke<boolean>("activate_notification_source", {
        hwnd: notif.hwnd,
      });
      if (!focused) {
        await invoke("open_notification_center").catch(() => {});
      }
    } catch {
      await invoke("open_notification_center").catch(() => {});
    }
    onDismissWinNotif(notif.id);
  };

  const runSrgbAction = async (action: "previous" | "next" | "shuffle") => {
    try {
      await invoke("signalrgb_action", { baseUrl: srgbUrl, action });
      await refresh();
    } catch {}
  };

  const toggleSrgbCanvas = async () => {
    const next = !(srgbStatus?.enabled ?? true);
    try {
      await invoke("signalrgb_set_enabled", {
        baseUrl: srgbUrl,
        enabled: next,
      });
      setSrgbStatus((prev) => (prev ? { ...prev, enabled: next } : prev));
    } catch {}
  };

  const openSignalRgb = (url: string) => {
    invoke("signalrgb_open_url", { url }).catch(() => {
      void openUrl(url).catch(() => {});
    });
  };

  const applyFavoriteEffect = (name: string) => {
    const url = buildSignalRgbEffectUrl(name);
    if (url) openSignalRgb(url);
  };

  const copyGmailCode = async (id: string, code: string) => {
    try {
      await navigator.clipboard.writeText(code);
      setCopiedCodeId(id);
      window.setTimeout(
        () => setCopiedCodeId((c) => (c === id ? null : c)),
        1400,
      );
    } catch {}
  };

  return (
    <div
      role="application"
      onKeyDown={(e) => e.stopPropagation()}
      className="ni-panel"
      onClick={(e) => e.stopPropagation()}
    >
      <div className="ni-head">
        <span className="ni-title">{t("tabs.integrations")}</span>
        <button
          type="button"
          className="clip-icon-btn"
          disabled={loading || paused}
          onClick={() => {
            if (gmailEnabled) onRefreshGmail();
            void refresh();
          }}
          title={t("integrations.refresh")}
          aria-label={t("integrations.refresh")}
        >
          <RefreshCw size={11} />
        </button>
      </div>

      {winNotifEnabled && (
        <div className="ni-card">
          <div className="ni-card-head">
            <span className="ni-card-title">
              <Bell size={12} />
              {t("integrations.winNotif.title")}
            </span>
            <button
              type="button"
              className="clip-icon-btn"
              onClick={() =>
                void invoke("open_notification_center").catch(() => {})
              }
              title={t("integrations.openApp")}
            >
              <ExternalLink size={11} />
            </button>
          </div>
          {winNotifications.length === 0 ? (
            <div className="ni-muted">{t("integrations.winNotif.empty")}</div>
          ) : (
            <div className="ni-chat-list">
              {winNotifications.slice(0, 4).map((n) => (
                <div key={n.id} className="ni-notif-item">
                  <button
                    type="button"
                    className="ni-chat-row"
                    onClick={() => void activateWinNotif(n)}
                    title={n.title}
                  >
                    <span className="ni-chat-name">{n.app_name}</span>
                    <span className="ni-chat-msg">{n.title}</span>
                  </button>
                  <button
                    type="button"
                    className="clip-icon-btn"
                    onClick={() => onDismissWinNotif(n.id)}
                    aria-label={t("clipboard.delete")}
                  >
                    <X size={10} />
                  </button>
                </div>
              ))}
            </div>
          )}
        </div>
      )}

      {bbEnabled && (
        <div className="ni-card">
          <div className="ni-card-head">
            <span className="ni-card-title">
              <MessageSquare size={12} />
              BlueBubbles
              <span
                className={`ni-dot ni-dot--${bbStreamStatus === "connected" ? "connected" : bbStreamStatus === "reconnecting" ? "pro_required" : "offline"}`}
                title={`Socket.IO: ${bbStreamStatus}`}
              />
            </span>
            {bbUrl.trim() && (
              <button
                type="button"
                className="clip-icon-btn"
                onClick={() => openChatGuid("")}
                title={t("integrations.openApp")}
              >
                <ExternalLink size={11} />
              </button>
            )}
          </div>
          {bbError && bbLiveMessages.length === 0 ? (
            <div className="ni-muted">{bbError}</div>
          ) : bbLiveMessages.length === 0 && chats.length === 0 ? (
            <div className="ni-muted">
              {t("integrations.bluebubbles.empty")}
            </div>
          ) : (
            <div className="ni-chat-list">
              {bbLiveMessages.slice(0, 3).map((m) => (
                <button
                  key={`live-${m.guid}`}
                  type="button"
                  className="ni-chat-row ni-chat-row--live"
                  onClick={() => openChatGuid(m.chat_guid)}
                  title={m.text}
                >
                  <span className="ni-chat-name">{m.sender}</span>
                  <span className="ni-chat-msg">{m.text}</span>
                </button>
              ))}
              {chats.map((chat) => (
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
      )}

      {srgbEnabled && (
        <div className="ni-card">
          <div className="ni-card-head">
            <span className="ni-card-title">
              <Sparkles size={12} />
              SignalRGB
              <span
                className={`ni-dot ni-dot--${srgbStatus?.state ?? "offline"}`}
              />
            </span>
            <div className="ni-srgb-controls">
              {SIGNALRGB_VIEWS.slice(0, 3).map((view) => (
                <button
                  key={view}
                  type="button"
                  className="ni-view-chip"
                  onClick={() => openSignalRgb(buildSignalRgbViewUrl(view))}
                  title={`signalrgb://view/${view}`}
                >
                  {view}
                </button>
              ))}
            </div>
          </div>

          <div className="ni-srgb-row">
            <span className="ni-srgb-effect">
              {srgbStatus?.state === "connected"
                ? srgbStatus.effect_name || t("integrations.connected")
                : srgbStatus?.state === "pro_required"
                  ? t("integrations.signalrgb.freeTier")
                  : t("integrations.offline")}
            </span>
            {srgbStatus?.state === "connected" && (
              <div className="ni-srgb-controls">
                <button
                  type="button"
                  className="clip-icon-btn"
                  onClick={() => void toggleSrgbCanvas()}
                  title={t("integrations.signalrgb.toggle")}
                >
                  <Power size={11} />
                </button>
                <button
                  type="button"
                  className="clip-icon-btn"
                  onClick={() => void runSrgbAction("previous")}
                  title={t("integrations.signalrgb.prev")}
                >
                  <SkipBack size={11} />
                </button>
                <button
                  type="button"
                  className="clip-icon-btn"
                  onClick={() => void runSrgbAction("next")}
                  title={t("integrations.signalrgb.next")}
                >
                  <SkipForward size={11} />
                </button>
                <button
                  type="button"
                  className="clip-icon-btn"
                  onClick={() => void runSrgbAction("shuffle")}
                  title={t("integrations.signalrgb.shuffle")}
                >
                  <Shuffle size={11} />
                </button>
              </div>
            )}
          </div>

          <div className="ni-fav-row">
            {favorites.slice(0, 4).map((name) => (
              <button
                key={name}
                type="button"
                className="ns-chip"
                onClick={() => applyFavoriteEffect(name)}
                title={`signalrgb://effect/apply/${name}`}
              >
                {name}
              </button>
            ))}
          </div>
        </div>
      )}

      {gmailEnabled && (
        <div className="ni-card">
          <div className="ni-card-head">
            <span className="ni-card-title">
              <Mail size={12} />
              Gmail
            </span>
            <button
              type="button"
              className="clip-icon-btn"
              onClick={() =>
                void openUrl("https://mail.google.com/mail/u/0/#inbox").catch(
                  () => {},
                )
              }
              title="Open Gmail"
            >
              <ExternalLink size={11} />
            </button>
          </div>
          {gmailError && <div className="ni-error">{gmailError}</div>}
          {gmailMessages.length === 0 ? (
            <div className="ni-muted">No recent inbox messages</div>
          ) : (
            <div className="ni-chat-list">
              {gmailMessages.slice(0, 4).map((m) => {
                const code = getEphemeralCode({
                  id: m.id,
                  source: "gmail",
                  appName: "Gmail",
                  title: m.subject,
                  body: m.snippet,
                  timestampMs: m.date_ms,
                });
                return (
                  <div
                    role="menuitem"
                    tabIndex={0}
                    onKeyDown={(e) => {
                      if (e.key === "Enter" || e.key === " ") {
                        e.preventDefault();
                        e.currentTarget.click();
                      }
                    }}
                    key={m.id}
                    className="ni-chat-row"
                    onClick={() =>
                      void openUrl(safeGmailUrl(m.web_url)).catch(() => {})
                    }
                  >
                    <span className="ni-chat-sender">
                      {m.from.replace(/<.*>/, "").trim() || m.from}
                    </span>
                    <span className="ni-chat-msg">
                      {m.subject || m.snippet}
                    </span>
                    {code && (
                      <button
                        type="button"
                        className="nc-otp-btn"
                        onClick={(e) => {
                          e.stopPropagation();
                          void copyGmailCode(m.id, code);
                        }}
                        title={`Copy code ${code}`}
                      >
                        {copiedCodeId === m.id ? (
                          <Check size={10} />
                        ) : (
                          <Copy size={10} />
                        )}
                        <span>{code}</span>
                      </button>
                    )}
                  </div>
                );
              })}
            </div>
          )}
        </div>
      )}
    </div>
  );
}
