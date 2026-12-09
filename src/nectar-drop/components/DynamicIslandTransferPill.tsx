import { motion } from "framer-motion";
import { Check, Laptop, Monitor, Smartphone, X } from "lucide-react";
import { CONTROL_SPRING, PANEL_SPRING } from "../../motion";
import type { DevicePlatform, DynamicIslandTransferState } from "../types";
import { TransferProgressRing } from "./TransferProgressRing";

function PlatformGlyph({
  platform,
  size = 14,
}: {
  platform: DevicePlatform;
  size?: number;
}) {
  switch (platform) {
    case "iphone":
    case "android":
      return <Smartphone size={size} strokeWidth={1.9} />;
    case "macos":
      return <Laptop size={size} strokeWidth={1.9} />;
    default:
      return <Monitor size={size} strokeWidth={1.9} />;
  }
}

export interface DynamicIslandTransferCompactProps {
  transfer: DynamicIslandTransferState;
  onExpand?: () => void;
}

export function DynamicIslandTransferCompact({
  transfer,
  onExpand,
}: DynamicIslandTransferCompactProps) {
  return (
    <motion.button
      type="button"
      className={`nd-island-compact nd-island-compact--${transfer.status}`}
      onClick={onExpand}
      whileHover={{ scale: 1.02 }}
      whileTap={{ scale: 0.98 }}
      transition={CONTROL_SPRING}
      title={`${transfer.direction === "send" ? "Sending to" : "Receiving from"} ${transfer.peerAlias}`}
    >
      <TransferProgressRing
        progress={transfer.progress}
        status={transfer.status}
        direction={transfer.direction}
        size={22}
        strokeWidth={2.5}
      />
      <span className="nd-island-compact-label">{transfer.peerAlias}</span>
      <span className="nd-island-compact-metric">
        {transfer.status === "completed"
          ? "Done"
          : transfer.status === "transferring"
            ? `${transfer.percent}%`
            : transfer.etaLabel}
      </span>
    </motion.button>
  );
}

export interface DynamicIslandTransferExpandedProps {
  transfer: DynamicIslandTransferState;
  onCancel?: (sessionId: string) => void;
  onAccept?: (sessionId: string) => void;
  onDecline?: (sessionId: string) => void;
  onOpenPanel?: () => void;
}

export function DynamicIslandTransferExpanded({
  transfer,
  onCancel,
  onAccept,
  onDecline,
  onOpenPanel,
}: DynamicIslandTransferExpandedProps) {
  const fileSummary =
    transfer.fileCount > 1
      ? `${transfer.primaryFileName} +${transfer.fileCount - 1} more`
      : transfer.primaryFileName;

  return (
    <motion.div
      className="nd-island-expanded"
      initial={{ opacity: 0, scale: 0.96, y: -4 }}
      animate={{ opacity: 1, scale: 1, y: 0 }}
      exit={{ opacity: 0, scale: 0.96, y: -4 }}
      transition={PANEL_SPRING}
    >
      <div className="nd-island-expanded-row">
        <div
          role="menuitem"
          tabIndex={0}
          onKeyDown={(e) => {
            if (e.key === "Enter" || e.key === " ") {
              e.preventDefault();
              e.currentTarget.click();
            }
          }}
          className="nd-island-avatar"
          onClick={onOpenPanel}
        >
          <TransferProgressRing
            progress={transfer.progress}
            status={transfer.status}
            direction={transfer.direction}
            size={42}
            strokeWidth={3}
          />
        </div>

        <div
          role="menuitem"
          tabIndex={0}
          onKeyDown={(e) => {
            if (e.key === "Enter" || e.key === " ") {
              e.preventDefault();
              e.currentTarget.click();
            }
          }}
          className="nd-island-meta"
          onClick={onOpenPanel}
        >
          <div className="nd-island-title-row">
            <span className="nd-island-platform-chip">
              <PlatformGlyph platform={transfer.peerPlatform} size={12} />
            </span>
            <span className="nd-island-peer">{transfer.peerAlias}</span>
            <span className="nd-island-direction">
              {transfer.direction === "send" ? "Sending" : "Receiving"}
            </span>
          </div>
          <div className="nd-island-file">{fileSummary}</div>
          <div className="nd-island-stats">
            <span>{transfer.bytesLabel}</span>
            {transfer.status === "transferring" && (
              <>
                <span className="nd-dot">•</span>
                <span>{transfer.speedLabel}</span>
              </>
            )}
            <span className="nd-dot">•</span>
            <span>{transfer.etaLabel}</span>
          </div>
        </div>

        <div className="nd-island-actions">
          {transfer.status === "pending_confirmation" &&
          onAccept &&
          onDecline ? (
            <>
              <motion.button
                type="button"
                className="nd-icon-btn nd-icon-btn--accept"
                whileHover={{ scale: 1.06 }}
                whileTap={{ scale: 0.94 }}
                transition={CONTROL_SPRING}
                onClick={() => onAccept(transfer.sessionId)}
                aria-label="Accept transfer"
              >
                <Check size={15} />
              </motion.button>
              <motion.button
                type="button"
                className="nd-icon-btn nd-icon-btn--danger"
                whileHover={{ scale: 1.06 }}
                whileTap={{ scale: 0.94 }}
                transition={CONTROL_SPRING}
                onClick={() => onDecline(transfer.sessionId)}
                aria-label="Decline transfer"
              >
                <X size={15} />
              </motion.button>
            </>
          ) : transfer.isActive && onCancel ? (
            <motion.button
              type="button"
              className="nd-icon-btn nd-icon-btn--danger"
              whileHover={{ scale: 1.06 }}
              whileTap={{ scale: 0.94 }}
              transition={CONTROL_SPRING}
              onClick={() => onCancel(transfer.sessionId)}
              aria-label="Cancel transfer"
              title="Cancel transfer"
            >
              <X size={15} />
            </motion.button>
          ) : null}
        </div>
      </div>

      <div className="nd-island-bar-track" aria-hidden="true">
        <motion.div
          className={`nd-island-bar-fill nd-island-bar-fill--${transfer.status}`}
          initial={false}
          animate={{ width: `${Math.round(transfer.progress * 100)}%` }}
          transition={{ type: "spring", stiffness: 200, damping: 28 }}
        />
      </div>
    </motion.div>
  );
}
