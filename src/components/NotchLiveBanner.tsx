import { useEffect, useMemo, useRef, useState } from "react";
import { motion } from "framer-motion";
import { invoke } from "@tauri-apps/api/core";
import { openUrl } from "@tauri-apps/plugin-opener";
import {
  ArrowUp,
  Bell,
  Check,
  Copy,
  Mail,
  MessageSquare,
  Reply,
  Share2,
  X,
} from "lucide-react";
import { getEphemeralCode, type UnifiedNotification } from "../notifications/verificationCode";
import { safeGmailUrl } from "../hooks/useGmailInbox";
import { getLiquidGlassBackdrop } from "../utils/liquidGlass";

export interface LiveNotifBanner {
  id: string;
  appName: string;
  appId?: string;
  nativeId?: number;
  messageGuid?: string;
  chatGuid?: string;
  webUrl?: string;
  title: string;
  body: string;
  source: "windows" | "bluebubbles" | "gmail";
  timestampMs?: number;
}

const TAPBACKS: ReadonlyArray<{ id: string; symbol: string; label: string }> = [
  { id: "love", symbol: "❤️", label: "Love" },
  { id: "like", symbol: "👍", label: "Like" },
  { id: "dislike", symbol: "👎", label: "Dislike" },
  { id: "laugh", symbol: "😂", label: "Laugh" },
  { id: "emphasize", symbol: "‼️", label: "Emphasize" },
  { id: "question", symbol: "?", label: "Question" },
];

const ISLAND_SPRING = { type: "spring" as const, stiffness: 460, damping: 34, mass: 0.9 };
const ISLAND_EXIT = { duration: 0.14, ease: [0.32, 0.72, 0, 1] as const };

export function liveNotifHasActions(banner: LiveNotifBanner | null): boolean {
  if (!banner) return false;
  if (banner.source === "bluebubbles" && Boolean(banner.chatGuid)) return true;
  const unified: UnifiedNotification = {
    id: banner.id,
    source: banner.source,
    nativeId: banner.nativeId,
    chatGuid: banner.chatGuid,
    webUrl: banner.webUrl,
    appName: banner.appName,
    appId: banner.appId,
    title: banner.title,
    body: banner.body,
    timestampMs: banner.timestampMs ?? Date.now(),
  };
  return Boolean(getEphemeralCode(unified));
}

function isSafeHttpOrigin(url: string): boolean {
  const trimmed = url.trim();
  if (!trimmed) return false;
  try {
    const parsed = new URL(trimmed);
    return parsed.protocol === "http:" || parsed.protocol === "https:";
  } catch {
    return false;
  }
}

interface NotchNotificationBannerProps {
  banner: LiveNotifBanner;
  bluebubblesUrl: string;
  replyOpen: boolean;
  onReplyOpenChange: (open: boolean) => void;
  onDismiss: (dismissNative?: boolean) => void;
  onOpenNotificationsPanel: () => void;
}

export function NotchNotificationBanner({
  banner,
  bluebubblesUrl,
  replyOpen,
  onReplyOpenChange,
  onDismiss,
  onOpenNotificationsPanel,
}: NotchNotificationBannerProps) {
  const [replyText, setReplyText] = useState("");
  const [busyAction, setBusyAction] = useState<string | null>(null);
  const [statusFeedback, setStatusFeedback] = useState<string | null>(null);
  const [copiedCode, setCopiedCode] = useState(false);
  const inputRef = useRef<HTMLInputElement>(null);

  const isBlueBubbles =
    banner.source === "bluebubbles" ||
    banner.appName.toLowerCase().includes("bluebubbles");
  const isGmail =
    banner.source === "gmail" ||
    banner.appName.toLowerCase().includes("gmail");
  const canBlueBubblesAction =
    banner.source === "bluebubbles" &&
    Boolean(banner.chatGuid) &&
    Boolean(bluebubblesUrl.trim());
  const canTapback = canBlueBubblesAction && Boolean(banner.messageGuid);

  const otpCode = useMemo(() => {
    const unified: UnifiedNotification = {
      id: banner.id,
      source: banner.source,
      nativeId: banner.nativeId,
      chatGuid: banner.chatGuid,
      webUrl: banner.webUrl,
      appName: banner.appName,
      appId: banner.appId,
      title: banner.title,
      body: banner.body,
      timestampMs: banner.timestampMs ?? Date.now(),
    };
    return getEphemeralCode(unified);
  }, [banner]);

  const pillGlass = useMemo(
    () => getLiquidGlassBackdrop({ width: 92, height: 28, radius: 14, depth: 4, strength: 14, blur: 8 }),
    []
  );

  useEffect(() => {
    setReplyText("");
    setBusyAction(null);
    setStatusFeedback(null);
    setCopiedCode(false);
  }, [banner.id]);

  useEffect(() => {
    if (replyOpen) {
      const id = window.setTimeout(() => inputRef.current?.focus(), 40);
      return () => window.clearTimeout(id);
    }
  }, [replyOpen]);

  const handleOpenTarget = () => {
    if (replyOpen) return;
    onDismiss(false);

    if (banner.source === "gmail") {
      void openUrl(safeGmailUrl(banner.webUrl)).catch(() => {});
      return;
    }

    if (isBlueBubbles) {
      void invoke<boolean>("open_bluebubbles_chat", {
        chatGuid: banner.chatGuid ?? "",
        messageGuid: banner.messageGuid ?? null,
      })
        .then(async (openedDesktop) => {
          if (openedDesktop) return;
          const focused = await invoke<boolean>("activate_notification_app", {
            appName: "BlueBubbles",
            appId: banner.appId ?? "",
          }).catch(() => false);
          if (focused) return;
          if (isSafeHttpOrigin(bluebubblesUrl)) {
            const base = bluebubblesUrl.trim().replace(/\/+$/, "");
            const target = banner.chatGuid
              ? `${base}/?chat=${encodeURIComponent(banner.chatGuid)}`
              : base;
            void openUrl(target).catch(() => {});
          }
        })
        .catch(() => {
          onOpenNotificationsPanel();
        });
      return;
    }

    void invoke<boolean>("activate_notification_app", {
      appName: banner.appName,
      appId: banner.appId ?? "",
    })
      .then((focused) => {
        if (!focused) {
          void invoke("open_notification_center").catch(() => {});
        }
      })
      .catch(() => {
        void invoke("open_notification_center").catch(() => {});
      });
  };

  const handleCopyCode = () => {
    if (!otpCode) return;
    navigator.clipboard?.writeText(otpCode).catch(() => {});
    setCopiedCode(true);
    window.setTimeout(() => {
      onDismiss(false);
    }, 900);
  };

  const handleMarkRead = async () => {
    if (!canBlueBubblesAction || !banner.chatGuid || busyAction) return;
    setBusyAction("read");
    try {
      await invoke<boolean>("bluebubbles_mark_chat_read", {
        serverUrl: bluebubblesUrl,
        chatGuid: banner.chatGuid,
      });
      setStatusFeedback("Marked read");
      window.setTimeout(() => onDismiss(false), 650);
    } catch {
      setStatusFeedback("Failed");
      setBusyAction(null);
    }
  };

  const handleTapback = async (reactionId: string, symbol: string) => {
    if (!canTapback || !banner.chatGuid || !banner.messageGuid || busyAction) return;
    setBusyAction(reactionId);
    try {
      await invoke<boolean>("bluebubbles_react_message", {
        serverUrl: bluebubblesUrl,
        chatGuid: banner.chatGuid,
        messageGuid: banner.messageGuid,
        reaction: reactionId,
      });
      setStatusFeedback(`Reacted ${symbol}`);
      window.setTimeout(() => onDismiss(false), 700);
    } catch {
      setStatusFeedback("Tapback failed");
      setBusyAction(null);
    }
  };

  const handleSendReply = async () => {
    const trimmed = replyText.trim();
    if (!canBlueBubblesAction || !banner.chatGuid || !trimmed || busyAction) return;
    setBusyAction("reply");
    try {
      await invoke<boolean>("bluebubbles_send_message", {
        serverUrl: bluebubblesUrl,
        chatGuid: banner.chatGuid,
        message: trimmed,
      });
      setReplyText("");
      onReplyOpenChange(false);
      setStatusFeedback("Sent");
      window.setTimeout(() => onDismiss(false), 750);
    } catch {
      setStatusFeedback("Send failed");
      setBusyAction(null);
    }
  };

  const showFooter = Boolean(otpCode || canBlueBubblesAction || statusFeedback);

  return (
    <motion.div
      key={`notif-banner-${banner.id}`}
      className="icn-notif-card"
      initial={{ opacity: 0, scale: 0.96, y: -3 }}
      animate={{ opacity: 1, scale: 1, y: 0 }}
      exit={{ opacity: 0, scale: 0.97, y: -3, transition: ISLAND_EXIT }}
      transition={ISLAND_SPRING}
      role="button"
      tabIndex={0}
      onClick={(e) => {
        e.stopPropagation();
        handleOpenTarget();
      }}
      onKeyDown={(e) => {
        if (e.key === "Enter" && !replyOpen) {
          e.preventDefault();
          handleOpenTarget();
        } else if (e.key === "Escape") {
          e.preventDefault();
          if (replyOpen) onReplyOpenChange(false);
          else onDismiss(false);
        }
      }}
    >
      <div className="icn-notif-main">
        <div
          className={`icn-notif-glyph${
            isBlueBubbles
              ? " icn-notif-glyph--bb"
              : isGmail
                ? " icn-notif-glyph--gmail"
                : ""
          }`}
          aria-hidden="true"
        >
          {isBlueBubbles ? (
            <MessageSquare size={16} strokeWidth={2.2} />
          ) : isGmail ? (
            <Mail size={16} strokeWidth={2.1} />
          ) : (
            <Bell size={16} strokeWidth={2.1} />
          )}
        </div>

        <div className="icn-notif-copy">
          <div className="icn-notif-toprow">
            <span className="icn-notif-title">{banner.title}</span>
            <span className="icn-notif-meta">
              {banner.appName !== banner.title ? `${banner.appName} · ` : ""}now
            </span>
          </div>
          {banner.body && (
            <div className="icn-notif-body">{banner.body}</div>
          )}
        </div>

        <button
          type="button"
          className="icn-notif-close"
          aria-label="Dismiss notification"
          title="Dismiss"
          onClick={(e) => {
            e.stopPropagation();
            onDismiss(true);
          }}
        >
          <X size={13} />
        </button>
      </div>

      {showFooter && (
        <div className="icn-notif-footer" onClick={(e) => e.stopPropagation()}>
          {statusFeedback ? (
            <div className="icn-notif-status">
              <Check size={13} />
              <span>{statusFeedback}</span>
            </div>
          ) : replyOpen && canBlueBubblesAction ? (
            <form
              className="icn-reply-form"
              onSubmit={(e) => {
                e.preventDefault();
                void handleSendReply();
              }}
            >
              <input
                ref={inputRef}
                type="text"
                className="icn-reply-input"
                placeholder={`Reply to ${banner.title}...`}
                value={replyText}
                disabled={busyAction === "reply"}
                onChange={(e) => setReplyText(e.target.value)}
                onKeyDown={(e) => {
                  e.stopPropagation();
                  if (e.key === "Escape") {
                    e.preventDefault();
                    onReplyOpenChange(false);
                  }
                }}
              />
              <button
                type="submit"
                className="icn-reply-send"
                disabled={!replyText.trim() || busyAction === "reply"}
                aria-label="Send reply"
                title="Send"
              >
                <ArrowUp size={14} strokeWidth={2.4} />
              </button>
            </form>
          ) : (
            <div className="icn-action-row">
              {otpCode && (
                <button
                  type="button"
                  className="icn-lg-pill icn-lg-pill--accent"
                  style={{ backdropFilter: pillGlass, WebkitBackdropFilter: pillGlass }}
                  onClick={handleCopyCode}
                >
                  {copiedCode ? <Check size={12} /> : <Copy size={12} />}
                  <span>{copiedCode ? "Copied" : `Copy ${otpCode}`}</span>
                </button>
              )}

              {canBlueBubblesAction && (
                <>
                  <button
                    type="button"
                    className="icn-lg-pill"
                    style={{ backdropFilter: pillGlass, WebkitBackdropFilter: pillGlass }}
                    onClick={() => onReplyOpenChange(true)}
                  >
                    <Reply size={12} />
                    <span>Reply</span>
                  </button>

                  <button
                    type="button"
                    className="icn-lg-pill"
                    style={{ backdropFilter: pillGlass, WebkitBackdropFilter: pillGlass }}
                    disabled={busyAction !== null}
                    onClick={() => void handleMarkRead()}
                  >
                    <Check size={12} />
                    <span>Read</span>
                  </button>

                  {canTapback && (
                    <div className="icn-tapback-rail" role="group" aria-label="Quick tapback reactions">
                      {TAPBACKS.map((tb) => (
                        <button
                          key={tb.id}
                          type="button"
                          className={`icn-tapback-chip${busyAction === tb.id ? " is-busy" : ""}`}
                          title={tb.label}
                          aria-label={tb.label}
                          disabled={busyAction !== null}
                          onClick={() => void handleTapback(tb.id, tb.symbol)}
                        >
                          {tb.symbol}
                        </button>
                      ))}
                    </div>
                  )}
                </>
              )}
            </div>
          )}
        </div>
      )}
    </motion.div>
  );
}

interface NotchDropBannerProps {
  hovering: boolean;
  onlineCount: number | null;
  onClick: () => void;
}

export function NotchDropBanner({
  hovering,
  onlineCount,
  onClick,
}: NotchDropBannerProps) {
  const badgeGlass = useMemo(
    () => getLiquidGlassBackdrop({ width: 76, height: 26, radius: 13, depth: 4, strength: 14, blur: 8 }),
    []
  );

  return (
    <motion.div
      key="nekodrop-notch-drop-bar"
      className={`icn-drop-pill${hovering ? " is-active" : ""}`}
      initial={{ opacity: 0, scale: 0.96, y: -3 }}
      animate={{ opacity: 1, scale: 1, y: 0 }}
      exit={{ opacity: 0, scale: 0.97, y: -3, transition: ISLAND_EXIT }}
      transition={ISLAND_SPRING}
      onClick={(e) => {
        e.stopPropagation();
        onClick();
      }}
    >
      <div className="icn-drop-disc" aria-hidden="true">
        <Share2 size={15} strokeWidth={2.2} />
      </div>

      <div className="icn-drop-copy">
        <span className="icn-drop-subtitle">
          {hovering ? "Nectar Drop" : "Nearby Share"}
        </span>
        <span className="icn-drop-title">
          {hovering ? "Release to send" : "Drop to send"}
        </span>
      </div>

      <span
        className="icn-drop-status"
        style={{ backdropFilter: badgeGlass, WebkitBackdropFilter: badgeGlass }}
      >
        {onlineCount !== null && onlineCount > 0 ? `${onlineCount} nearby` : "AirDrop"}
      </span>
    </motion.div>
  );
}
