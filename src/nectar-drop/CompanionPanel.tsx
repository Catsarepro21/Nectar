import { useCallback, useEffect, useRef, useState } from "react";
import { invoke } from "@tauri-apps/api/core";
import { openUrl } from "@tauri-apps/plugin-opener";
import {
  Laptop,
  Monitor,
  Radio,
  Smartphone,
  Tablet,
  RefreshCw,
  Upload,
  Download,
  PlugZap,
  Unplug,
  Inbox,
  CheckCircle2,
  AlertCircle,
  ExternalLink,
  FolderOpen,
  X,
} from "lucide-react";
import { TransferProgressRing } from "./components/TransferProgressRing";
import { getOfflineBackoffMs, isMissingCompanionError, isStandaloneConflictError, shouldContinueOfflinePolling, shouldKeepSnapshotOnError } from "./companionState";
import { fetchDropPeers, sendFilesToPeer } from "./dropBridge";
import type { DiscoveredPeer } from "./types";
import "./nectarDrop.css";

type Peer = {
  id: string;
  name: string;
  model: string;
  protocol: string;
  busy: boolean;
  state: string;
  progress: number;
};

type RadarPeer = Peer & {
  source: "companion" | "lan";
};

type Snapshot = {
  state: string;
  looking: boolean;
  devices: Peer[];
  pendingIncomingCount: number;
  sendToSupported: boolean;
  sendFilesSupported?: boolean;
};

type ConnectionStatus = "connecting" | "connected" | "offline" | "disconnected";

const PROTOCOL_LABELS: Record<string, string> = {
  airdrop: "AirDrop",
  quickshare: "Quick Share",
  "quick-share": "Quick Share",
  qs: "Quick Share",
  mta2: "Android MTA",
  localsend: "LocalSend",
  xiaomi: "Xiaomi Share",
  huawei: "Huawei Share",
};

function DeviceIcon({ model }: { model: string }) {
  const m = model.toLowerCase();
  if (/ipad|tablet/.test(m)) return <Tablet size={20} strokeWidth={1.75} />;
  if (/iphone|phone|pixel|galaxy|android|mobile/.test(m)) {
    return <Smartphone size={20} strokeWidth={1.75} />;
  }
  if (/imac|studio|desktop|pc/.test(m)) return <Monitor size={20} strokeWidth={1.75} />;
  return <Laptop size={20} strokeWidth={1.75} />;
}

export function CompanionPanel({ stagedPaths = [], onClearStagedPaths, paused = false }: { stagedPaths?: string[]; onClearStagedPaths?: () => void; paused?: boolean } = {}) {
  const [status, setStatus] = useState<ConnectionStatus>(() => sessionStorage.getItem("nectar-drop-manual-disconnect") === "true" ? "disconnected" : "connecting");
  const [manualDisconnect, setManualDisconnect] = useState(() => sessionStorage.getItem("nectar-drop-manual-disconnect") === "true");
  const [snapshot, setSnapshot] = useState<Snapshot | null>(null);
  const [error, setError] = useState("");
  const [hint, setHint] = useState("");
  const [busy, setBusy] = useState(false);
  const [dropTargetId, setDropTargetId] = useState<string | null>(null);
  const [visibility, setVisibility] = useState<"everyone" | "contacts">("everyone");
  const [lanPeers, setLanPeers] = useState<DiscoveredPeer[]>([]);
  const [pollEpoch, setPollEpoch] = useState(0);

  const alive = useRef(false);
  const inFlight = useRef(false);
  const manualDisconnectRef = useRef(manualDisconnect);
  const connectionGenerationRef = useRef(0);
  const manualConnectPendingRef = useRef(false);
  const disconnectPendingRef = useRef<Promise<unknown> | null>(null);
  const hasValidSnapshotRef = useRef(false);
  const consecutiveFailuresRef = useRef(0);
  const offlineRetriesRef = useRef(0);
  const conflictPausedRef = useRef(false);
  const statusRef = useRef<ConnectionStatus>(status);
  statusRef.current = status;

  useEffect(() => {
    alive.current = true;
    return () => {
      alive.current = false;
      connectionGenerationRef.current += 1;
    };
  }, []);

  const refresh = useCallback(async (opts?: { silent?: boolean; manual?: boolean }) => {
    if (inFlight.current || manualDisconnectRef.current) return;
    const generation = connectionGenerationRef.current;
    inFlight.current = true;
    if (!opts?.silent) setBusy(true);
    try {
      if (disconnectPendingRef.current) await disconnectPendingRef.current;
      if (!alive.current || manualDisconnectRef.current || generation !== connectionGenerationRef.current) return;
      const next = await invoke<Snapshot>("companion_snapshot", { manual: Boolean(opts?.manual) });
      if (!alive.current || manualDisconnectRef.current || generation !== connectionGenerationRef.current) return;
      hasValidSnapshotRef.current = true;
      consecutiveFailuresRef.current = 0;
      offlineRetriesRef.current = 0;
      conflictPausedRef.current = false;
      setSnapshot(next);
      statusRef.current = "connected";
      setStatus("connected");
      setError("");
    } catch (cause) {
      if (!alive.current || manualDisconnectRef.current || generation !== connectionGenerationRef.current) return;
      const msg = typeof cause === "string" ? cause : "Nectar Drop is unavailable. Check the bundled files and existing NekoDrop radio setup.";
      const isConflict = isStandaloneConflictError(msg);
      if (isConflict) conflictPausedRef.current = true;
      consecutiveFailuresRef.current += 1;
      const keepSnapshot = shouldKeepSnapshotOnError(hasValidSnapshotRef.current, statusRef.current, consecutiveFailuresRef.current, Boolean(opts?.manual), isConflict);
      if (!keepSnapshot) {
        hasValidSnapshotRef.current = false;
        setSnapshot(null);
        statusRef.current = "offline";
        setStatus("offline");
        offlineRetriesRef.current += 1;
      }
      if (!opts?.silent || isConflict || !keepSnapshot) setError(msg);
    } finally {
      inFlight.current = false;
      if (alive.current) setBusy(false);
    }
  }, []);

  useEffect(() => {
    if (manualDisconnect || paused) return;
    let active = true;
    let timer: number | undefined;
    const run = async () => {
      if (!active || document.hidden || inFlight.current || manualDisconnectRef.current) return;
      const manual = manualConnectPendingRef.current;
      manualConnectPendingRef.current = false;
      await refresh({ silent: !manual, manual });
    };
    const schedule = () => {
      if (!active) return;
      if (!manualConnectPendingRef.current && statusRef.current !== "connected" &&
          !shouldContinueOfflinePolling(offlineRetriesRef.current, conflictPausedRef.current)) return;
      const delay = manualConnectPendingRef.current ? 250 :
        statusRef.current === "connected" ? 2500 : getOfflineBackoffMs(Math.max(0, offlineRetriesRef.current - 1));
      timer = window.setTimeout(async () => {
        if (!active) return;
        await run();
        schedule();
      }, delay);
    };
    void run().finally(schedule);
    return () => {
      active = false;
      if (timer !== undefined) window.clearTimeout(timer);
    };
  }, [manualDisconnect, paused, pollEpoch, refresh]);

  const handleDisconnect = () => {
    manualDisconnectRef.current = true;
    sessionStorage.setItem("nectar-drop-manual-disconnect", "true");
    connectionGenerationRef.current += 1;
    manualConnectPendingRef.current = false;
    hasValidSnapshotRef.current = false;
    consecutiveFailuresRef.current = 0;
    offlineRetriesRef.current = 0;
    conflictPausedRef.current = false;
    setManualDisconnect(true);
    statusRef.current = "disconnected";
    setStatus("disconnected");
    setSnapshot(null);
    setError("");
    setHint("");
    disconnectPendingRef.current = invoke("companion_disconnect").catch(() => {});
  };

  const handleConnect = () => {
    manualDisconnectRef.current = false;
    sessionStorage.removeItem("nectar-drop-manual-disconnect");
    connectionGenerationRef.current += 1;
    manualConnectPendingRef.current = true;
    consecutiveFailuresRef.current = 0;
    offlineRetriesRef.current = 0;
    conflictPausedRef.current = false;
    setManualDisconnect(false);
    setPollEpoch((n) => n + 1);
    statusRef.current = "connecting";
    setStatus("connecting");
    setError("");
  };

  async function runAction(
    command: "companion_open_send" | "companion_open_receive" | "companion_send_to",
    peer?: string,
    fromDrop?: boolean
  ) {
    if (inFlight.current) return;
    inFlight.current = true;
    setBusy(true);
    setError("");
    if (fromDrop) {
      setHint("Confirm your files in the native NekoDrop dialog to send securely.");
    } else {
      setHint("");
    }
    try {
      await invoke(command, peer ? { peer } : {});
    } catch (e) {
      if (alive.current) {
        const msg = String(e || "");
        setError(
          msg.includes("busy")
            ? "A NekoDrop file picker is already open."
            : "NekoDrop could not open the dialog. Refresh and try again."
        );
      }
    } finally {
      inFlight.current = false;
      if (alive.current) setBusy(false);
    }
  }

  async function runSendFiles(peer: Peer, paths: string[]) {
    if (inFlight.current || paths.length === 0) return;
    if (!snapshot?.sendFilesSupported) {
      setHint("Companion bridge update needed for direct drop handoff; confirm files in the native NekoDrop dialog.");
      await runAction("companion_send_to", peer.id, true);
      return;
    }
    inFlight.current = true;
    setBusy(true);
    setError("");
    setHint(`Confirm sending ${paths.length} dropped file(s) to ${peer.name} in NekoDrop.`);
    try {
      await invoke("companion_send_files", { peer: peer.id, paths });
      onClearStagedPaths?.();
    } catch (e) {
      if (alive.current) {
        const msg = String(e || "");
        setError(
          msg.includes("busy")
            ? "A NekoDrop confirmation dialog is already open."
            : msg || "NekoDrop could not hand off the dropped files."
        );
      }
    } finally {
      inFlight.current = false;
      if (alive.current) setBusy(false);
    }
  }
  useEffect(() => {
    if (paused) return;
    let active = true;
    const loadLan = () => {
      fetchDropPeers()
        .then((peers) => {
          if (active && Array.isArray(peers)) setLanPeers(peers);
        })
        .catch(() => {});
    };
    loadLan();
    const timer = window.setInterval(loadLan, 4000);
    return () => {
      active = false;
      window.clearInterval(timer);
    };
  }, [paused]);

  const connected = status === "connected";
  const incomingCount = snapshot?.pendingIncomingCount ?? 0;
  const missingCompanion = !connected && status !== "disconnected" && isMissingCompanionError(error);

  const handleOpenReleases = async () => {
    try {
      await openUrl("https://github.com/Catsarepro21/Nectar/releases/latest");
      setHint("Opened Nectar releases — install the latest package or place nekodrop.exe in your companion folder. Auto-checking…");
      offlineRetriesRef.current = 0;
      conflictPausedRef.current = false;
      manualDisconnectRef.current = false;
      setManualDisconnect(false);
    } catch {
      setError("Could not open browser. Visit github.com/Catsarepro21/Nectar/releases/latest");
    }
  };

  const handleOpenCompanionFolder = async () => {
    try {
      const folder = await invoke<string>("companion_open_folder");
      setHint(`Opened ${folder} — drop nekodrop.exe here and click Check Again.`);
    } catch (cause) {
      setError(typeof cause === "string" ? cause : "Could not open companion folder.");
    }
  };

  const unifiedPeers: RadarPeer[] = (() => {
    const out: RadarPeer[] = [];
    const seen = new Set<string>();
    for (const dev of snapshot?.devices ?? []) {
      const key = (dev.id || dev.name).trim().toLowerCase();
      if (key) seen.add(key);
      out.push({ ...dev, source: "companion" });
    }
    for (const lan of lanPeers) {
      const key = (lan.fingerprint || lan.alias).trim().toLowerCase();
      if (key && seen.has(key)) continue;
      if (key) seen.add(key);
      out.push({
        id: lan.fingerprint,
        name: lan.alias,
        model: lan.deviceModel || lan.deviceType || "desktop",
        protocol: lan.protocol || "localsend",
        busy: false,
        state: "",
        progress: 0,
        source: "lan",
      });
    }
    return out;
  })();

  const arcPeers = unifiedPeers.slice(0, 4);
  const overflowPeers = unifiedPeers.slice(4);
  const activeTransferPeer = unifiedPeers.find((peer) => peer.busy);

  const handlePeerTrigger = async (peer: RadarPeer, viaDrop = false) => {
    if (peer.source === "lan") {
      if (stagedPaths.length > 0) {
        try {
          setBusy(true);
          await sendFilesToPeer({ peerFingerprint: peer.id, filePaths: stagedPaths });
          setHint(`Sent ${stagedPaths.length} file${stagedPaths.length === 1 ? "" : "s"} to ${peer.name} over LAN.`);
          onClearStagedPaths?.();
        } catch (cause) {
          setError(typeof cause === "string" ? cause : "LAN transfer failed.");
        } finally {
          if (alive.current) setBusy(false);
        }
      } else {
        setHint(`Drop files onto ${peer.name} to send over LAN.`);
      }
      return;
    }
    if (stagedPaths.length > 0) {
      await runSendFiles(peer, stagedPaths);
    } else {
      await runAction("companion_send_to", peer.id, viaDrop);
    }
  };

  const renderRadarPeerPill = (peer: RadarPeer, slotIndex?: number) => {
    const pct = Math.round(peer.progress * 100);
    const protoLabel =
      PROTOCOL_LABELS[peer.protocol.toLowerCase()] ?? (peer.source === "lan" ? "LAN" : peer.protocol || "Nearby");
    const isDropTarget = dropTargetId === peer.id;
    const canSend = peer.source === "lan" || Boolean(snapshot?.sendToSupported);
    const slotClass = slotIndex !== undefined ? ` nd-radar-pill--slot-${slotIndex}` : "";
    return (
      <button
        key={`${peer.source}:${peer.id}`}
        type="button"
        className={`nd-radar-pill${slotClass}${isDropTarget ? " nd-radar-pill--drop" : ""}`}
        disabled={busy || peer.busy || !canSend}
        title={`${peer.name || "Nearby device"} (${protoLabel})`}
        onClick={() => void handlePeerTrigger(peer, false)}
        onDragOver={(e) => {
          if (peer.busy || !canSend) return;
          e.preventDefault();
          setDropTargetId(peer.id);
        }}
        onDragLeave={() => {
          setDropTargetId((cur) => (cur === peer.id ? null : cur));
        }}
        onDrop={(e) => {
          e.preventDefault();
          setDropTargetId(null);
          if (!peer.busy && canSend) {
            void handlePeerTrigger(peer, true);
          }
        }}
      >
        <div className="nd-radar-pill-avatar">
          <DeviceIcon model={peer.model || peer.name} />
          {peer.busy && (
            <TransferProgressRing
              progress={peer.progress}
              status="transferring"
              size={34}
              strokeWidth={2.5}
            />
          )}
        </div>
        <div className="nd-radar-pill-copy">
          <span className="nd-radar-pill-name">{peer.name || "Nearby device"}</span>
          <span className="nd-radar-pill-sub">
            {isDropTarget
              ? "Release to send"
              : peer.busy
                ? `Sending ${pct}%`
                : peer.state && peer.state.toLowerCase() !== "ready"
                  ? peer.state
                  : peer.source === "lan"
                    ? "LAN · Nearby"
                    : "Nearby"}
          </span>
        </div>
      </button>
    );
  };

  const footerStatusText = activeTransferPeer
    ? `Sending to ${activeTransferPeer.name} (${Math.round(activeTransferPeer.progress * 100)}%)…`
    : stagedPaths.length > 0
      ? `${stagedPaths.length} file${stagedPaths.length === 1 ? "" : "s"} staged — click or drop on a device`
      : unifiedPeers.length > 0
        ? `${unifiedPeers.length} nearby device${unifiedPeers.length === 1 ? "" : "s"} found`
        : "Searching for nearby devices...";

  const showSetupCard = !connected && missingCompanion && unifiedPeers.length === 0;

  return (
    <section
      className="nd-shell nd-companion"
      aria-label="AirDrop"
      onClick={(e) => e.stopPropagation()}
    >
      <header className="nd-header">
        <div className="nd-brand">
          <div className={`nd-brand-orb${connected ? " nd-brand-orb--on" : ""}`} aria-hidden="true">
            <Radio size={15} strokeWidth={1.9} />
          </div>
          <div className="nd-brand-text">
            <h2 className="nd-title">AirDrop</h2>
            <p className="nd-subtitle">Drop files onto a device</p>
          </div>
        </div>

        <div className="nd-header-actions">
          <button
            className="nd-chip-btn nd-visibility-pill"
            type="button"
            onClick={() => setVisibility((prev) => (prev === "everyone" ? "contacts" : "everyone"))}
            title="Toggle AirDrop visibility"
            aria-label={`Visibility: ${visibility === "everyone" ? "Everyone" : "Contacts"}`}
          >
            <span>{visibility === "everyone" ? "Everyone" : "Contacts"}</span>
          </button>
          {connected && (
            <button
              className="nd-chip-btn"
              type="button"
              disabled={busy}
              onClick={() => void refresh()}
              title="Refresh nearby devices"
              aria-label="Refresh nearby devices"
            >
              <RefreshCw size={12} className={busy ? "nd-spin-icon" : ""} />
            </button>
          )}
          {connected || status === "connecting" || status === "offline" ? (
            <button
              className="nd-chip-btn"
              type="button"
              onClick={handleDisconnect}
              title="Disconnect AirDrop helper"
              aria-label="Disconnect"
            >
              <Unplug size={12} />
            </button>
          ) : (
            <button
              className="nd-chip-btn"
              type="button"
              disabled={busy}
              onClick={handleConnect}
              title="Reconnect AirDrop helper"
            >
              <PlugZap size={12} />
              <span>Connect</span>
            </button>
          )}
        </div>
      </header>

      {error && !missingCompanion && (
        <div className="nd-error-banner" role="status">
          <span className="nd-error-text">
            <AlertCircle size={13} />
            <span>{error}</span>
          </span>
          <button type="button" aria-label="Dismiss error" onClick={() => setError("")}>
            <X size={12} />
          </button>
        </div>
      )}

      {hint && (
        <div className="nd-hint-banner" role="status">
          <CheckCircle2 size={12} />
          <span>{hint}</span>
          <button type="button" aria-label="Dismiss hint" onClick={() => setHint("")}>
            <X size={11} />
          </button>
        </div>
      )}

      {showSetupCard ? (
        <div className="nd-disabled-gate nd-companion-gate">
          <div className="nd-disabled-orb">
            <Radio size={20} />
          </div>
          <h3>Enable Native AirDrop</h3>
          <p>
            AirDrop &amp; Android Nearby Share require the NekoDrop helper. Download the latest Nectar release (with bundled companion) or drop nekodrop.exe into your companion folder.
          </p>
          <div className="nd-setup-actions">
            <button
              className="nd-btn nd-btn--primary"
              type="button"
              disabled={busy}
              onClick={() => void handleOpenReleases()}
            >
              <ExternalLink size={13} />
              <span>Get Companion</span>
            </button>
            <button
              className="nd-btn"
              type="button"
              disabled={busy}
              onClick={() => void handleOpenCompanionFolder()}
            >
              <FolderOpen size={13} />
              <span>Open Folder</span>
            </button>
            <button
              className="nd-btn"
              type="button"
              disabled={busy}
              onClick={handleConnect}
            >
              <RefreshCw size={13} className={busy ? "nd-spin-icon" : ""} />
              <span>Check Again</span>
            </button>
          </div>
        </div>
      ) : (
        <>
          {incomingCount > 0 && (
            <div className="nd-incoming-card nd-companion-incoming">
              <div className="nd-incoming-head">
                <Inbox size={14} />
                <span>
                  {incomingCount} incoming transfer{incomingCount === 1 ? "" : "s"} waiting for your confirmation
                </span>
              </div>
              <div className="nd-incoming-actions">
                <button
                  className="nd-btn nd-btn--primary nd-btn--sm"
                  type="button"
                  disabled={busy}
                  onClick={() => void runAction("companion_open_receive")}
                >
                  <Download size={12} />
                  <span>Review &amp; Accept / Decline</span>
                </button>
              </div>
            </div>
          )}

          <div className="nd-semicircle-radar">
            <svg
              className="nd-radar-svg"
              viewBox="0 0 560 220"
              preserveAspectRatio="xMidYMin slice"
              aria-hidden="true"
            >
              <circle cx="280" cy="0" r="76" fill="none" stroke="rgba(255, 255, 255, 0.12)" strokeWidth="1" />
              <circle cx="280" cy="0" r="138" fill="none" stroke="rgba(255, 255, 255, 0.10)" strokeWidth="1" />
              <circle cx="280" cy="0" r="200" fill="none" stroke="rgba(255, 255, 255, 0.08)" strokeWidth="1" />
            </svg>

            <div className="nd-radar-arc-peers">
              {arcPeers.map((peer, idx) => renderRadarPeerPill(peer, idx))}
            </div>

            {overflowPeers.length > 0 && (
              <div className="nd-radar-overflow-row">
                {overflowPeers.map((peer) => renderRadarPeerPill(peer))}
              </div>
            )}
          </div>

          <footer className="nd-radar-footer">
            <span>{footerStatusText}</span>
            {stagedPaths.length > 0 && onClearStagedPaths && (
              <button
                type="button"
                className="nd-radar-footer-clear"
                onClick={onClearStagedPaths}
                title="Clear staged files"
              >
                Clear
              </button>
            )}
            {connected && (
              <button
                type="button"
                className="nd-radar-footer-send"
                disabled={busy}
                onClick={() => void runAction("companion_open_send")}
              >
                <Upload size={11} />
                <span>Choose files</span>
              </button>
            )}
          </footer>
        </>
      )}
    </section>
  );
}
