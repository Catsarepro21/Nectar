import { AnimatePresence, motion } from "framer-motion";
import { Laptop, Monitor, Radio, ShieldCheck, Smartphone } from "lucide-react";
import { type DragEvent, useState } from "react";
import { CONTROL_SPRING, PANEL_SPRING } from "../../motion";
import {
  computeProgressFraction,
  inferDevicePlatform,
  shortFingerprint,
} from "../transferMath";
import type {
  DevicePlatform,
  DiscoveredPeer,
  ShareProtocol,
  StagedFile,
  TransferSnapshot,
} from "../types";
import { TransferProgressRing } from "./TransferProgressRing";

function PlatformIcon({ platform }: { platform: DevicePlatform }) {
  switch (platform) {
    case "iphone":
    case "android":
      return <Smartphone size={22} strokeWidth={1.7} />;
    case "macos":
      return <Laptop size={22} strokeWidth={1.7} />;
    default:
      return <Monitor size={22} strokeWidth={1.7} />;
  }
}

function protocolBadgeLabel(protocol?: ShareProtocol): string {
  switch (protocol) {
    case "air_drop":
      return "AirDrop";
    case "quick_share":
      return "Quick Share";
    case "android_mta":
      return "Android MTA";
    case "xiaomi_share":
      return "Xiaomi Share";
    case "huawei_share":
      return "Huawei Share";
    default:
      return "LocalSend";
  }
}

export interface DeviceRadarProps {
  enabled: boolean;
  discovering: boolean;
  selfAlias: string;
  activeProtocolSummary?: string;
  peers: DiscoveredPeer[];
  activeTransfer: TransferSnapshot | null;
  stagedFileCount: number;
  onSelectPeer: (peer: DiscoveredPeer) => void;
  onDropFilesOnPeer: (peer: DiscoveredPeer, files: StagedFile[]) => void;
  onToggleTrust: (peer: DiscoveredPeer) => void;
}

/**
 * AirDrop-inspired Liquid Glass device discovery radar.
 * Reused seamlessly across NekoDrop (AirDrop + Android) and LocalSend fallback peers.
 */
export function DeviceRadar({
  enabled,
  discovering,
  selfAlias,
  activeProtocolSummary,
  peers,
  activeTransfer,
  stagedFileCount,
  onSelectPeer,
  onDropFilesOnPeer,
  onToggleTrust,
}: DeviceRadarProps) {
  const [hoveredPeerFp, setHoveredPeerFp] = useState<string | null>(null);

  const handlePeerDrop = (
    peer: DiscoveredPeer,
    e: DragEvent<HTMLDivElement>,
  ) => {
    e.preventDefault();
    e.stopPropagation();
    setHoveredPeerFp(null);

    const dropped: StagedFile[] = [];
    for (const file of Array.from(e.dataTransfer.files)) {
      const maybePath = (file as File & { path?: string }).path;
      dropped.push({
        path: maybePath || file.name,
        name: file.name,
        size: file.size,
      });
    }
    if (dropped.length > 0) {
      onDropFilesOnPeer(peer, dropped);
    } else if (stagedFileCount > 0) {
      onSelectPeer(peer);
    }
  };

  return (
    <div className={`nd-radar ${discovering ? "nd-radar--scanning" : ""}`}>
      <div className="nd-radar-rings" aria-hidden="true">
        <span className="nd-radar-ring nd-radar-ring--1" />
        <span className="nd-radar-ring nd-radar-ring--2" />
        <span className="nd-radar-ring nd-radar-ring--3" />
      </div>

      <div className="nd-radar-self">
        <div className="nd-radar-self-core">
          <Radio size={18} strokeWidth={1.9} />
        </div>
        <span className="nd-radar-self-name">{selfAlias}</span>
        <span className="nd-radar-self-sub">
          {!enabled
            ? "Sharing Off"
            : discovering
              ? (activeProtocolSummary ?? "Discoverable nearby")
              : "Discovery Paused"}
        </span>
      </div>

      <ul
        className="nd-peers-grid"
        aria-label="Nearby devices"
        style={{ listStyle: "none", margin: 0, padding: 0 }}
      >
        <AnimatePresence mode="popLayout">
          {peers.map((peer) => {
            const platform = inferDevicePlatform(
              peer.deviceModel,
              peer.deviceType,
              peer.alias,
            );
            const peerTransfer =
              activeTransfer &&
              activeTransfer.peerFingerprint === peer.fingerprint
                ? activeTransfer
                : null;
            const progress = peerTransfer
              ? computeProgressFraction(
                  peerTransfer.transferredBytes,
                  peerTransfer.totalBytes,
                )
              : 0;
            const isDropTarget = hoveredPeerFp === peer.fingerprint;

            return (
              <motion.div
                key={`${peer.provider ?? "local_send"}-${peer.fingerprint}`}
                role="listitem"
                layout
                initial={{ opacity: 0, scale: 0.84, y: 8 }}
                animate={{ opacity: 1, scale: isDropTarget ? 1.05 : 1, y: 0 }}
                exit={{ opacity: 0, scale: 0.84 }}
                transition={PANEL_SPRING}
                className={`nd-peer-card ${isDropTarget ? "nd-peer-card--drop" : ""} ${
                  peer.trusted ? "nd-peer-card--trusted" : ""
                }`}
                onClick={() => onSelectPeer(peer)}
                onDragOver={(e) => {
                  e.preventDefault();
                  setHoveredPeerFp(peer.fingerprint);
                }}
                onDragLeave={() =>
                  setHoveredPeerFp((cur) =>
                    cur === peer.fingerprint ? null : cur,
                  )
                }
                onDrop={(e) => handlePeerDrop(peer, e)}
                title={
                  stagedFileCount > 0
                    ? `Send ${stagedFileCount} staged file(s) to ${peer.alias}`
                    : `Drop files onto ${peer.alias} to send`
                }
              >
                <div className="nd-peer-avatar-wrap">
                  <div className="nd-peer-avatar">
                    <PlatformIcon platform={platform} />
                  </div>
                  {peerTransfer && (
                    <TransferProgressRing
                      progress={progress}
                      status={peerTransfer.status}
                      direction={peerTransfer.direction}
                      size={58}
                      strokeWidth={3}
                      ringOnly
                      className="nd-peer-ring-overlay"
                    />
                  )}
                  {peer.trusted && (
                    <span className="nd-peer-trust-badge" title="Known device">
                      <ShieldCheck size={12} />
                    </span>
                  )}
                </div>

                <div className="nd-peer-name">{peer.alias}</div>
                <div className="nd-peer-meta">
                  <span>{protocolBadgeLabel(peer.shareProtocol)}</span>
                  <span className="nd-dot">•</span>
                  <span className="nd-peer-fp">
                    {shortFingerprint(peer.fingerprint)}
                  </span>
                </div>

                <motion.button
                  type="button"
                  className="nd-peer-trust-btn"
                  whileTap={{ scale: 0.94 }}
                  transition={CONTROL_SPRING}
                  onClick={(e) => {
                    e.stopPropagation();
                    onToggleTrust(peer);
                  }}
                >
                  {peer.trusted ? "Known" : "Remember"}
                </motion.button>
              </motion.div>
            );
          })}
        </AnimatePresence>
      </ul>

      {enabled && peers.length === 0 && (
        <div className="nd-radar-empty">
          {discovering
            ? "Looking for nearby Apple AirDrop, Android, and LocalSend devices…"
            : "Start discovery to find nearby devices."}
        </div>
      )}
    </div>
  );
}
