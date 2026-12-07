import { useCallback, useEffect, useState } from "react";
import { invoke } from "@tauri-apps/api/core";
import { openUrl } from "@tauri-apps/plugin-opener";
import {
  MessageSquare,
  Sparkles,
  RefreshCw,
  ExternalLink,
  SkipBack,
  SkipForward,
  Shuffle,
  Power,
} from "lucide-react";
import { useT } from "../i18n";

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
  srgbEnabled: boolean;
  srgbUrl: string;
  paused: boolean;
}

export function NotchIntegrations({
  bbEnabled,
  bbUrl,
  srgbEnabled,
  srgbUrl,
  paused,
}: NotchIntegrationsProps) {
  const t = useT();
  const [chats, setChats] = useState<BlueBubblesChat[]>([]);
  const [bbError, setBbError] = useState<string | null>(null);
  const [srgbStatus, setSrgbStatus] = useState<SignalRgbStatus | null>(null);
  const [loading, setLoading] = useState(false);

  const refresh = useCallback(async () => {
    if (paused) return;
    setLoading(true);
    try {
      if (bbEnabled && bbUrl.trim()) {
        try {
          const list = await invoke<BlueBubblesChat[]>("bluebubbles_recent_chats", {
            serverUrl: bbUrl,
            limit: 4,
          });
          setChats(Array.isArray(list) ? list : []);
          setBbError(null);
        } catch (e) {
          setBbError(String(e));
        }
      }
      if (srgbEnabled) {
        try {
          const st = await invoke<SignalRgbStatus>("signalrgb_status", { baseUrl: srgbUrl });
          setSrgbStatus(st);
        } catch (e) {
          setSrgbStatus({ state: "offline", message: String(e) });
        }
      }
    } finally {
      setLoading(false);
    }
  }, [bbEnabled, bbUrl, srgbEnabled, srgbUrl, paused]);

  // Fetch on-demand when the panel mounts/opens (zero continuous background polling).
  useEffect(() => {
    void refresh();
  }, [refresh]);

  const openChat = (chat: BlueBubblesChat) => {
    const clean = bbUrl.trim().replace(/\/+$/, "");
    if (!clean) return;
    const target = `${clean}/?chat=${encodeURIComponent(chat.guid)}`;
    void openUrl(target).catch(() => {});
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
      await invoke("signalrgb_set_enabled", { baseUrl: srgbUrl, enabled: next });
      setSrgbStatus((prev) => (prev ? { ...prev, enabled: next } : prev));
    } catch {}
  };

  return (
    <div className="ni-panel" onClick={(e) => e.stopPropagation()}>
      <div className="ni-head">
        <span className="ni-title">{t("tabs.integrations")}</span>
        <button
          type="button"
          className="clip-icon-btn"
          disabled={loading}
          onClick={() => void refresh()}
          title={t("integrations.refresh")}
          aria-label={t("integrations.refresh")}
        >
          <RefreshCw size={11} />
        </button>
      </div>

      {bbEnabled && (
        <div className="ni-card">
          <div className="ni-card-head">
            <span className="ni-card-title">
              <MessageSquare size={12} />
              BlueBubbles
            </span>
            {bbUrl.trim() && (
              <button
                type="button"
                className="clip-icon-btn"
                onClick={() => void openUrl(bbUrl.trim()).catch(() => {})}
                title={t("integrations.openApp")}
              >
                <ExternalLink size={11} />
              </button>
            )}
          </div>
          {bbError ? (
            <div className="ni-muted">{bbError}</div>
          ) : chats.length === 0 ? (
            <div className="ni-muted">{t("integrations.bluebubbles.empty")}</div>
          ) : (
            <div className="ni-chat-list">
              {chats.map((chat) => (
                <button
                  key={chat.guid}
                  type="button"
                  className="ni-chat-row"
                  onClick={() => openChat(chat)}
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
              <span className={`ni-dot ni-dot--${srgbStatus?.state ?? "offline"}`} />
            </span>
            <button
              type="button"
              className="clip-icon-btn"
              onClick={() => void openUrl("signalrgb://view/dashboard").catch(() => {})}
              title="signalrgb://view/dashboard"
            >
              <ExternalLink size={11} />
            </button>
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
                <button type="button" className="clip-icon-btn" onClick={() => void toggleSrgbCanvas()} title={t("integrations.signalrgb.toggle")}>
                  <Power size={11} />
                </button>
                <button type="button" className="clip-icon-btn" onClick={() => void runSrgbAction("previous")} title={t("integrations.signalrgb.prev")}>
                  <SkipBack size={11} />
                </button>
                <button type="button" className="clip-icon-btn" onClick={() => void runSrgbAction("next")} title={t("integrations.signalrgb.next")}>
                  <SkipForward size={11} />
                </button>
                <button type="button" className="clip-icon-btn" onClick={() => void runSrgbAction("shuffle")} title={t("integrations.signalrgb.shuffle")}>
                  <Shuffle size={11} />
                </button>
              </div>
            )}
          </div>
        </div>
      )}
    </div>
  );
}
