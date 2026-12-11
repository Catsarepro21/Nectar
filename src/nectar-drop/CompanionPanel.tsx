import { useCallback, useEffect, useRef, useState } from "react";
import { invoke } from "@tauri-apps/api/core";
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
  X,
  Send,
} from "lucide-react";
import { TransferProgressRing } from "./components/TransferProgressRing";
import { getOfflineBackoffMs, isStandaloneConflictError, shouldContinueOfflinePolling, shouldKeepSnapshotOnError } from "./companionState";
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

type Snapshot = {
  state: string;
  looking: boolean;
  devices: Peer[];
  pendingIncomingCount: number;
  sendToSupported: boolean;
  sendFilesSupported?: boolean;
};

type ConnectionStatus = "connecting" | "connected" | "offline" | "disconnected";
type DropViewTab = "send" | "incoming";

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
  if (/ipad|tablet/.test(m)) return <Tablet size={21} strokeWidth={1.7} />;
  if (/iphone|phone|pixel|galaxy|android|mobile/.test(m)) {
    return <Smartphone size={21} strokeWidth={1.7} />;
  }
  if (/imac|studio|desktop|pc/.test(m)) return <Monitor size={21} strokeWidth={1.7} />;
  return <Laptop size={21} strokeWidth={1.7} />;
}

export function CompanionPanel({ stagedPaths = [], onClearStagedPaths, paused = false }: { stagedPaths?: string[]; onClearStagedPaths?: () => void; paused?: boolean } = {}) {
  const [status, setStatus] = useState<ConnectionStatus>(() => sessionStorage.getItem("nectar-drop-manual-disconnect") === "true" ? "disconnected" : "connecting");
  const [manualDisconnect, setManualDisconnect] = useState(() => sessionStorage.getItem("nectar-drop-manual-disconnect") === "true");
  const [snapshot, setSnapshot] = useState<Snapshot | null>(null);
  const [error, setError] = useState("");
  const [hint, setHint] = useState("");
  const [busy, setBusy] = useState(false);
  const [dropTargetId, setDropTargetId] = useState<string | null>(null);
  const [dropzoneActive, setDropzoneActive] = useState(false);
  const [pollEpoch, setPollEpoch] = useState(0);
  const [activeTab, setActiveTab] = useState<DropViewTab>("send");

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

  const connected = status === "connected";
  const incomingCount = snapshot?.pendingIncomingCount ?? 0;

  const statusLabel =
    status === "connected"
      ? snapshot?.looking
        ? "Discovering"
        : "Ready"
      : status === "connecting"
        ? "Connecting…"
        : status === "offline"
          ? "Companion Offline"
          : "Disconnected";

  return (
    <section
      className="nd-shell nd-companion"
      aria-label="Nectar Drop"
      onClick={(e) => e.stopPropagation()}
    >
      <header className="nd-header">
        <div className="nd-brand">
          <div className={`nd-brand-orb${connected ? " nd-brand-orb--on" : ""}`}>
            <Radio size={15} strokeWidth={1.9} />
          </div>
          <div className="nd-brand-text">
            <div className="nd-title-row">
              <h2 className="nd-title">Nectar Drop</h2>
              <span className={`nd-inline-status nd-inline-status--${status}`}>
                <span className="nd-status-dot" />
                {statusLabel}
              </span>
            </div>
            <p className="nd-subtitle">AirDrop &amp; Nearby Sharing</p>
          </div>
        </div>

        <div className="nd-header-actions">
          {connected && (
            <button
              className="nd-ghost-icon-btn"
              type="button"
              disabled={busy}
              onClick={() => void refresh()}
              title="Refresh nearby devices"
              aria-label="Refresh nearby devices"
            >
              <RefreshCw size={13} className={busy ? "nd-spin-icon" : ""} />
            </button>
          )}
          {connected || status === "connecting" || status === "offline" ? (
            <button
              className="nd-ghost-btn"
              type="button"
              onClick={handleDisconnect}
              title="Disconnect from Nectar Drop"
            >
              <Unplug size={12} />
              <span>Disconnect</span>
            </button>
          ) : (
            <button
              className="nd-ghost-btn nd-ghost-btn--accent"
              type="button"
              disabled={busy}
              onClick={handleConnect}
            >
              <PlugZap size={12} />
              <span>Connect</span>
            </button>
          )}
        </div>
      </header>

      {error && (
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

      {!connected ? (
        <div className="nd-disabled-gate nd-companion-gate">
          <div className="nd-disabled-orb">
            <Radio size={20} />
          </div>
          <h3>
            {status === "connecting"
              ? "Looking for NekoDrop Companion…"
              : status === "offline"
                ? "NekoDrop Companion is Offline"
                : "Nectar Drop Disconnected"}
          </h3>
          <p>
            {status === "offline"
              ? "Nectar starts its bundled transfer helper automatically. Close any conflicting standalone NekoDrop client and retry. Native AirDrop requires the existing compatible radio setup."
              : "Connect to discover nearby Apple & Android devices. Transfers always require your explicit confirmation."}
          </p>
          <button
            className="nd-btn nd-btn--primary"
            type="button"
            disabled={busy}
            onClick={handleConnect}
          >
            <PlugZap size={13} />
            <span>{status === "connecting" ? "Retry Now" : "Connect"}</span>
          </button>
        </div>
      ) : (
        <>
          {/* Clean Segmented Navigation */}
          <div className="nd-seg-row">
            <div className="nd-seg-control" role="tablist" aria-label="Nectar Drop views">
              <button
                type="button"
                role="tab"
                aria-selected={activeTab === "send"}
                className={`nd-seg-tab${activeTab === "send" ? " is-active" : ""}`}
                onClick={() => setActiveTab("send")}
              >
                <Send size={12} />
                <span>Find / Send Files</span>
              </button>
              <button
                type="button"
                role="tab"
                aria-selected={activeTab === "incoming"}
                className={`nd-seg-tab${activeTab === "incoming" ? " is-active" : ""}`}
                onClick={() => setActiveTab("incoming")}
              >
                <Download size={12} />
                <span>Incoming</span>
                {incomingCount > 0 && <span className="nd-seg-badge">{incomingCount}</span>}
              </button>
            </div>

            {activeTab === "send" && (
              <button
                className="nd-ghost-btn"
                type="button"
                disabled={busy}
                onClick={() => void runAction("companion_open_send")}
                title="Open native file picker"
              >
                <Upload size={12} />
                <span>Choose Files</span>
              </button>
            )}
          </div>

          {activeTab === "send" ? (
            <>
              {incomingCount > 0 && (
                <div className="nd-incoming-alert" role="alert">
                  <div className="nd-incoming-alert-text">
                    <Inbox size={14} />
                    <span>
                      {incomingCount === 1
                        ? "1 incoming transfer waiting for approval"
                        : `${incomingCount} incoming transfers waiting for approval`}
                    </span>
                  </div>
                  <button
                    type="button"
                    className="nd-btn nd-btn--primary nd-btn--sm"
                    disabled={busy}
                    onClick={() => void runAction("companion_open_receive")}
                  >
                    Review &amp; Accept / Decline
                  </button>
                </div>
              )}

              <div className={`nd-radar nd-companion-radar${snapshot?.looking ? " nd-radar--scanning" : ""}`}>
                <div className="nd-radar-rings" aria-hidden="true">
                  <span className="nd-radar-ring nd-radar-ring--1" />
                  <span className="nd-radar-ring nd-radar-ring--2" />
                </div>

                {stagedPaths.length > 0 && (
                  <div className="nd-hint-banner" role="status">
                    <span>
                      {stagedPaths.length} file{stagedPaths.length === 1 ? "" : "s"} staged — select a device below to send
                    </span>
                    {onClearStagedPaths && (
                      <button type="button" className="nd-icon-btn" onClick={onClearStagedPaths} title="Clear staged files">
                        <X size={12} />
                      </button>
                    )}
                  </div>
                )}

                {snapshot?.devices.length ? (
                  <div className="nd-peers-stage">
                    {snapshot.devices.map((peer) => {
                      const pct = Math.round(peer.progress * 100);
                      const protoLabel =
                        PROTOCOL_LABELS[peer.protocol.toLowerCase()] ?? (peer.protocol || "Nearby");
                      const isDropTarget = dropTargetId === peer.id;
                      const peerStatus = peer.busy
                        ? `${pct}%`
                        : !peer.state || peer.state.toLowerCase() === "idle"
                          ? "Ready"
                          : peer.state;
                      return (
                        <button
                          key={peer.id}
                          type="button"
                          className={`nd-peer-card${isDropTarget ? " nd-peer-card--drop" : ""}${peer.busy ? " nd-peer-card--busy" : ""}`}
                          disabled={busy || peer.busy || !snapshot.sendToSupported}
                          title={`${peer.name || "Nearby device"} (${protoLabel})`}
                          onClick={() => {
                            if (stagedPaths.length > 0) {
                              void runSendFiles(peer, stagedPaths);
                            } else {
                              void runAction("companion_send_to", peer.id);
                            }
                          }}
                          onDragOver={(e) => {
                            if (peer.busy || !snapshot.sendToSupported) return;
                            e.preventDefault();
                            setDropTargetId(peer.id);
                          }}
                          onDragLeave={() => {
                            setDropTargetId((cur) => (cur === peer.id ? null : cur));
                          }}
                          onDrop={(e) => {
                            e.preventDefault();
                            setDropTargetId(null);
                            if (!peer.busy && snapshot.sendToSupported) {
                              void runAction("companion_send_to", peer.id, true);
                            }
                          }}
                        >
                          <div className="nd-peer-avatar-wrap">
                            <div className="nd-peer-avatar">
                              <DeviceIcon model={peer.model || peer.name} />
                            </div>
                            {peer.busy && (
                              <TransferProgressRing
                                progress={peer.progress}
                                status="transferring"
                                size={56}
                                strokeWidth={3}
                              />
                            )}
                          </div>
                          <div className="nd-peer-name">{peer.name || "Nearby device"}</div>
                          <div className="nd-peer-sub">
                            <span>{protoLabel}</span>
                            <span className="nd-peer-sep">·</span>
                            <span className={peer.busy ? "nd-peer-state--active" : ""}>{peerStatus}</span>
                          </div>
                        </button>
                      );
                    })}
                  </div>
                ) : (
                  <div className="nd-radar-empty">
                    <span className="nd-radar-self-name">This PC · {snapshot?.state || "Ready"}</span>
                    <p>
                      {snapshot?.looking
                        ? "Scanning for nearby Apple & Android devices…"
                        : "No nearby devices visible yet. Click Choose Files or drop files below."}
                    </p>
                  </div>
                )}
              </div>

              {/* Dedicated AirDrop File Drop Target */}
              <div
                className={`nd-dropzone nd-dropzone--stage${dropzoneActive ? " nd-dropzone--active" : ""}`}
                onDragOver={(e) => {
                  e.preventDefault();
                  setDropzoneActive(true);
                }}
                onDragLeave={() => setDropzoneActive(false)}
                onDrop={(e) => {
                  e.preventDefault();
                  setDropzoneActive(false);
                  void runAction("companion_open_send", undefined, true);
                }}
                onClick={() => void runAction("companion_open_send")}
                role="button"
                tabIndex={0}
                onKeyDown={(e) => {
                  if (e.key === "Enter" || e.key === " ") {
                    e.preventDefault();
                    void runAction("companion_open_send");
                  }
                }}
              >
                <div className="nd-dropzone-icon">
                  <Upload size={14} />
                </div>
                <div className="nd-dropzone-copy">
                  <span className="nd-dropzone-title">Drop files here or click to choose</span>
                  <span className="nd-dropzone-sub">
                    {stagedPaths.length > 0
                      ? `${stagedPaths.length} file${stagedPaths.length === 1 ? "" : "s"} ready — tap a device above to send`
                      : "Drag onto any device above or browse to share"}
                  </span>
                </div>
              </div>
            </>
          ) : (
            <div className="nd-incoming-view">
              <div className="nd-incoming-orb">
                <Inbox size={20} strokeWidth={1.7} />
              </div>
              {incomingCount > 0 ? (
                <>
                  <h3 className="nd-incoming-view-title">
                    {incomingCount === 1
                      ? "1 Incoming Transfer Waiting"
                      : `${incomingCount} Incoming Transfers Waiting`}
                  </h3>
                  <p className="nd-incoming-view-desc">
                    Review sender details and choose whether to accept or decline in the NekoDrop dialog.
                  </p>
                  <button
                    type="button"
                    className="nd-btn nd-btn--primary"
                    disabled={busy}
                    onClick={() => void runAction("companion_open_receive")}
                  >
                    Review &amp; Accept / Decline
                  </button>
                </>
              ) : (
                <>
                  <h3 className="nd-incoming-view-title">No Incoming Transfers</h3>
                  <p className="nd-incoming-view-desc">
                    This PC is visible to nearby Apple and Android devices. Incoming files will prompt for your approval.
                  </p>
                  <button
                    type="button"
                    className="nd-ghost-btn"
                    disabled={busy}
                    onClick={() => void runAction("companion_open_receive")}
                  >
                    <Download size={13} />
                    <span>Open Receive Dialog</span>
                  </button>
                </>
              )}
            </div>
          )}
        </>
      )}
    </section>
  );
}
