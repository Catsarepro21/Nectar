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
  File,
  FileImage,
  FileText,
  Film,
  Plus,
  X,
} from "lucide-react";
import { TransferProgressRing } from "./components/TransferProgressRing";
import {
  extractDroppedPaths,
  getFileName,
  mapCompanionError,
  mergeStagedPaths,
  type MappedCompanionError,
} from "./companionHelpers";
import type { NotchDragPosition } from "../hooks/useNotchDragDrop";
import "./nectarDrop.css";

const REINSTALL_URL = "https://github.com/Catsarepro21/Nectar/releases";

export type Peer = {
  id: string;
  name: string;
  model: string;
  protocol: string;
  busy: boolean;
  state: string;
  progress: number;
};

export type Snapshot = {
  state: string;
  looking: boolean;
  devices: Peer[];
  pendingIncomingCount: number;
  sendToSupported: boolean;
  sendFilesSupported?: boolean;
};

type ConnectionStatus = "connecting" | "connected" | "offline" | "disconnected";

export type NativeDropEvent = {
  id: number;
  paths: string[];
  position?: NotchDragPosition;
};

export type CompanionPanelProps = {
  stagedPaths?: string[];
  onStagePaths?: (paths: string[]) => void;
  onRemoveStagedPath?: (path: string) => void;
  onClearStagedPaths?: () => void;
  nativeDrop?: NativeDropEvent | null;
  nativeDragPosition?: NotchDragPosition | null;
  nativeDragCount?: number;
  paused?: boolean;
};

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

function FileChipIcon({ name }: { name: string }) {
  const lower = name.toLowerCase();
  if (/\.(mp4|mov|mkv|avi|webm)$/.test(lower)) return <Film size={13} strokeWidth={2} />;
  if (/\.(png|jpe?g|gif|webp|heic|svg|bmp)$/.test(lower)) return <FileImage size={13} strokeWidth={2} />;
  if (/\.(pdf|docx?|txt|md|rtf|csv|xlsx?|pptx?)$/.test(lower)) return <FileText size={13} strokeWidth={2} />;
  return <File size={13} strokeWidth={2} />;
}

function hitTestPeerId(position?: NotchDragPosition | null): string | null {
  if (!position || typeof document === "undefined" || typeof document.elementFromPoint !== "function") {
    return null;
  }
  const dpr = typeof window !== "undefined" && window.devicePixelRatio > 0 ? window.devicePixelRatio : 1;
  const el = document.elementFromPoint(position.x / dpr, position.y / dpr);
  const card = el?.closest<HTMLElement>("[data-peer-id]");
  return card?.dataset.peerId ?? null;
}

export function CompanionPanel({
  stagedPaths = [],
  onStagePaths,
  onRemoveStagedPath,
  onClearStagedPaths,
  nativeDrop = null,
  nativeDragPosition = null,
  nativeDragCount = 0,
  paused = false,
}: CompanionPanelProps = {}) {
  const [status, setStatus] = useState<ConnectionStatus>("connecting");
  const [manualDisconnect, setManualDisconnect] = useState(false);
  const [snapshot, setSnapshot] = useState<Snapshot | null>(null);
  const [bannerError, setBannerError] = useState<MappedCompanionError | null>(null);
  const [gateError, setGateError] = useState<MappedCompanionError | null>(null);
  const [hint, setHint] = useState("");
  const [busy, setBusy] = useState(false);
  const [dropTargetId, setDropTargetId] = useState<string | null>(null);
  const [dropzoneActive, setDropzoneActive] = useState(false);
  const [localStaged, setLocalStaged] = useState<string[]>([]);

  const isControlled = typeof onStagePaths === "function";
  const effectiveStagedPaths = isControlled ? stagedPaths : localStaged;

  const stagePaths = useCallback(
    (incoming: string[]) => {
      if (incoming.length === 0) return;
      if (isControlled) {
        onStagePaths?.(incoming);
      } else {
        setLocalStaged((prev) => mergeStagedPaths(prev, incoming));
      }
      setBannerError(null);
    },
    [isControlled, onStagePaths]
  );

  const removeStagedPath = useCallback(
    (target: string) => {
      if (isControlled) {
        onRemoveStagedPath?.(target);
      } else {
        setLocalStaged((prev) => prev.filter((p) => p !== target));
      }
    },
    [isControlled, onRemoveStagedPath]
  );

  const clearStagedPaths = useCallback(() => {
    if (isControlled) {
      onClearStagedPaths?.();
    } else {
      setLocalStaged([]);
    }
  }, [isControlled, onClearStagedPaths]);

  const alive = useRef(false);
  const inFlight = useRef(false);
  const manualDisconnectRef = useRef(false);
  manualDisconnectRef.current = manualDisconnect;
  const lastHandledDropId = useRef<number | null>(null);

  useEffect(() => {
    alive.current = true;
    return () => {
      alive.current = false;
    };
  }, []);

  const refresh = useCallback(async (opts?: { silent?: boolean }) => {
    if (inFlight.current || manualDisconnectRef.current) return;
    inFlight.current = true;
    if (!opts?.silent) setBusy(true);
    try {
      const next = await invoke<Snapshot>("companion_snapshot");
      if (!alive.current || manualDisconnectRef.current) return;
      setSnapshot(next);
      setStatus("connected");
      setBannerError(null);
      setGateError(null);
    } catch (cause) {
      if (!alive.current || manualDisconnectRef.current) return;
      const mapped = mapCompanionError(cause);
      setSnapshot(null);
      setStatus(mapped.code === "starting" ? "connecting" : "offline");
      setGateError(mapped);
      if (!opts?.silent) {
        setBannerError(mapped);
      }
    } finally {
      inFlight.current = false;
      if (alive.current) setBusy(false);
    }
  }, []);

  const statusRef = useRef<ConnectionStatus>(status);
  statusRef.current = status;

  // Auto-connect on mount, then poll while connected (2.5s) or gently retry when offline (5s),
  // pausing cleanly during adaptive gaming mode without double-fetching on connect.
  useEffect(() => {
    if (manualDisconnect || paused) return;
    let active = true;
    let timer: number | undefined;
    const schedule = () => {
      if (!active) return;
      const delay = statusRef.current === "connected" ? 2500 : 5000;
      timer = window.setTimeout(async () => {
        if (!active) return;
        if (!document.hidden && !inFlight.current && !manualDisconnectRef.current) {
          await refresh({ silent: true });
        }
        schedule();
      }, delay);
    };
    void refresh({ silent: true }).finally(schedule);
    return () => {
      active = false;
      if (timer !== undefined) window.clearTimeout(timer);
    };
  }, [manualDisconnect, paused, refresh]);

  const handleDisconnect = () => {
    setManualDisconnect(true);
    setStatus("disconnected");
    setSnapshot(null);
    setBannerError(null);
    setGateError(null);
    setHint("");
  };

  const handleConnect = useCallback(() => {
    setManualDisconnect(false);
    setStatus("connecting");
    setBannerError(null);
    void refresh();
  }, [refresh]);

  const handleRecoveryAction = useCallback(
    (action?: MappedCompanionError["action"]) => {
      if (action === "reinstall") {
        void openUrl(REINSTALL_URL).catch(() => {});
        return;
      }
      if (action === "clear") {
        clearStagedPaths();
        setBannerError(null);
        return;
      }
      if (action === "refresh") {
        setBannerError(null);
        void refresh();
        return;
      }
      handleConnect();
    },
    [clearStagedPaths, handleConnect, refresh]
  );

  const runAction = useCallback(
    async (
      command: "companion_open_send" | "companion_open_receive" | "companion_send_to",
      peer?: string,
      fromDrop?: boolean
    ) => {
      if (inFlight.current) return;
      inFlight.current = true;
      setBusy(true);
      setBannerError(null);
      if (fromDrop) {
        setHint("Confirm your files in the send window.");
      } else {
        setHint("");
      }
      try {
        await invoke(command, peer ? { peer } : {});
      } catch (cause) {
        if (alive.current) {
          setBannerError(mapCompanionError(cause));
        }
      } finally {
        inFlight.current = false;
        if (alive.current) setBusy(false);
      }
    },
    []
  );

  const runSendFiles = useCallback(
    async (peer: Peer, paths: string[]) => {
      if (inFlight.current || paths.length === 0) return;
      if (!snapshot?.sendFilesSupported) {
        setHint("Choose your files in the send window to share with this device.");
        await runAction("companion_send_to", peer.id, true);
        return;
      }
      inFlight.current = true;
      setBusy(true);
      setBannerError(null);
      setHint(
        `Confirm sending ${paths.length} ${paths.length === 1 ? "file" : "files"} to ${peer.name || "Nearby device"}.`
      );
      try {
        await invoke("companion_send_files", { peer: peer.id, paths });
        clearStagedPaths();
      } catch (cause) {
        if (alive.current) {
          setBannerError(mapCompanionError(cause));
        }
      } finally {
        inFlight.current = false;
        if (alive.current) setBusy(false);
      }
    },
    [clearStagedPaths, runAction, snapshot?.sendFilesSupported]
  );

  // Track native Win32 drag-over position to highlight the hovered peer card or dropzone.
  useEffect(() => {
    if (!nativeDragPosition) {
      setDropTargetId(null);
      setDropzoneActive(false);
      return;
    }
    const peerId = hitTestPeerId(nativeDragPosition);
    if (peerId) {
      const hoveredPeer = snapshot?.devices.find((d) => d.id === peerId);
      if (hoveredPeer && !hoveredPeer.busy && snapshot?.sendToSupported) {
        setDropTargetId(peerId);
        setDropzoneActive(false);
        return;
      }
    }
    setDropTargetId(null);
    setDropzoneActive(true);
  }, [nativeDragPosition, snapshot?.devices, snapshot?.sendToSupported]);

  // Handle native Win32 file drop: send directly if dropped over a ready peer card, otherwise stage.
  useEffect(() => {
    if (!nativeDrop || nativeDrop.id === lastHandledDropId.current) return;
    lastHandledDropId.current = nativeDrop.id;
    setDropTargetId(null);
    setDropzoneActive(false);
    if (nativeDrop.paths.length === 0) return;

    const peerId = hitTestPeerId(nativeDrop.position);
    const targetPeer = peerId ? snapshot?.devices.find((d) => d.id === peerId) : undefined;
    if (targetPeer && !targetPeer.busy && snapshot?.sendToSupported) {
      void runSendFiles(targetPeer, nativeDrop.paths);
    } else {
      stagePaths(nativeDrop.paths);
    }
  }, [nativeDrop, runSendFiles, snapshot?.devices, snapshot?.sendToSupported, stagePaths]);

  const connected = status === "connected";
  const incomingCount = snapshot?.pendingIncomingCount ?? 0;

  const statusLabel =
    status === "connected"
      ? snapshot?.looking
        ? "Discovering"
        : "Connected"
      : status === "connecting"
        ? "Starting…"
        : status === "offline"
          ? "Offline"
          : "Disconnected";

  const activeError = connected ? bannerError : null;
  const gateAction = gateError?.action ?? "retry";
  const gateButtonLabel =
    status === "disconnected"
      ? "Connect"
      : gateError?.actionLabel ?? (status === "connecting" ? "Retry" : "Retry");

  return (
    <section
      className="nd-shell nd-companion"
      aria-label="Nectar Drop"
      onClick={(e) => e.stopPropagation()}
    >
      <header className="nd-header">
        <div className="nd-brand">
          <div className={`nd-brand-orb${connected ? " nd-brand-orb--on" : ""}`}>
            <Radio size={16} strokeWidth={2} />
          </div>
          <div className="nd-brand-text">
            <div className="nd-title-row">
              <h2 className="nd-title">Nectar Drop</h2>
              <span className={`nd-status-pill nd-status-pill--${status}`}>
                <span className="nd-status-dot" />
                {statusLabel}
              </span>
            </div>
            <p className="nd-subtitle">Share with nearby Apple &amp; Android devices</p>
          </div>
        </div>

        <div className="nd-header-actions">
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
              <span>Refresh</span>
            </button>
          )}
          {connected || status === "connecting" || status === "offline" ? (
            <button
              className="nd-chip-btn"
              type="button"
              onClick={handleDisconnect}
              title="Disconnect from Nectar Drop"
            >
              <Unplug size={12} />
              <span>Disconnect</span>
            </button>
          ) : (
            <button
              className="nd-chip-btn nd-chip-btn--active"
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

      {activeError && (
        <div className="nd-error-banner" role="status">
          <span className="nd-error-text">
            <AlertCircle size={13} />
            <span>{activeError.message}</span>
          </span>
          <span className="nd-error-actions">
            {activeError.action && activeError.actionLabel && (
              <button
                type="button"
                className="nd-error-action-btn"
                onClick={() => handleRecoveryAction(activeError.action)}
              >
                {activeError.actionLabel}
              </button>
            )}
            <button
              type="button"
              aria-label="Dismiss error"
              onClick={() => setBannerError(null)}
            >
              <X size={12} />
            </button>
          </span>
        </div>
      )}

      {hint && (
        <div className="nd-hint-banner" role="status">
          <span className="nd-hint-text">
            <CheckCircle2 size={12} />
            <span>{hint}</span>
          </span>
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
              ? "Starting Nectar Drop…"
              : status === "offline"
                ? "Nectar Drop is Offline"
                : "Nectar Drop Disconnected"}
          </h3>
          <p>
            {status === "disconnected"
              ? "Connect to discover nearby Apple & Android devices. You'll always confirm before anything is sent."
              : gateError?.message ??
                "Nectar Drop isn't running right now. Try reconnecting in a moment."}
          </p>
          <button
            className="nd-btn nd-btn--primary"
            type="button"
            disabled={busy}
            onClick={() =>
              status === "disconnected" ? handleConnect() : handleRecoveryAction(gateAction)
            }
          >
            <PlugZap size={13} />
            <span>{gateButtonLabel}</span>
          </button>
        </div>
      ) : (
        <>
          {incomingCount > 0 && (
            <div className="nd-incoming-alert" role="alert">
              <div className="nd-incoming-alert-text">
                <Inbox size={14} />
                <span>
                  {incomingCount === 1
                    ? "1 incoming transfer waiting for your approval"
                    : `${incomingCount} incoming transfers waiting for your approval`}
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

          <div className="nd-companion-actions">
            <button
              className="nd-btn nd-btn--primary nd-btn--sm"
              type="button"
              disabled={busy}
              onClick={() => void runAction("companion_open_send")}
            >
              <Plus size={13} />
              <span>Choose Files</span>
            </button>
            <button
              className={`nd-btn nd-btn--sm${incomingCount > 0 ? " nd-chip-btn--active" : ""}`}
              type="button"
              disabled={busy}
              onClick={() => void runAction("companion_open_receive")}
            >
              <Download size={13} />
              <span>Incoming ({incomingCount})</span>
            </button>
            <div
              className={`nd-dropzone nd-dropzone--compact${dropzoneActive ? " nd-dropzone--active" : ""}`}
              onDragOver={(e) => {
                e.preventDefault();
                setDropzoneActive(true);
              }}
              onDragLeave={() => setDropzoneActive(false)}
              onDrop={(e) => {
                e.preventDefault();
                setDropzoneActive(false);
                const droppedPaths = extractDroppedPaths(e.dataTransfer);
                if (droppedPaths.length > 0) {
                  stagePaths(droppedPaths);
                }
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
              <Upload size={12} />
              <span>Drop files here to stage</span>
            </div>
          </div>

          {effectiveStagedPaths.length > 0 && (
            <div className="nd-staged-bar" role="region" aria-label="Staged files">
              <div className="nd-staged-header">
                <div className="nd-staged-list">
                  {effectiveStagedPaths.map((filePath) => {
                    const fileName = getFileName(filePath);
                    return (
                      <div key={filePath} className="nd-staged-pill" title={filePath}>
                        <span className="nd-staged-icon" aria-hidden="true">
                          <FileChipIcon name={fileName} />
                        </span>
                        <span className="nd-staged-name">{fileName}</span>
                        <button
                          type="button"
                          aria-label={`Remove ${fileName}`}
                          onClick={() => removeStagedPath(filePath)}
                        >
                          <X size={12} />
                        </button>
                      </div>
                    );
                  })}
                </div>
                <button
                  type="button"
                  className="nd-link-btn"
                  onClick={clearStagedPaths}
                >
                  Clear all
                </button>
              </div>
              <p className="nd-staged-caption">Click a device or drop onto a card to send</p>
            </div>
          )}

          <div className={`nd-radar nd-companion-radar${snapshot?.looking ? " nd-radar--scanning" : ""}`}>
            <div className="nd-radar-rings" aria-hidden="true">
              <span className="nd-radar-ring nd-radar-ring--1" />
              <span className="nd-radar-ring nd-radar-ring--2" />
              <span className="nd-radar-ring nd-radar-ring--3" />
            </div>

            {snapshot?.devices.length ? (
              <div className="nd-peers-grid">
                {snapshot.devices.map((peer) => {
                  const pct = Math.round(peer.progress * 100);
                  const protoLabel =
                    PROTOCOL_LABELS[peer.protocol.toLowerCase()] ?? (peer.protocol || "Nearby");
                  const isDropTarget = dropTargetId === peer.id;
                  const dropCount = nativeDragCount || effectiveStagedPaths.length;
                  const stateLabel = peer.busy
                    ? `${pct}%`
                    : isDropTarget
                      ? dropCount > 0
                        ? `Drop to send ${dropCount} ${dropCount === 1 ? "file" : "files"}`
                        : "Drop to send"
                      : peer.state || "Ready";
                  return (
                    <button
                      key={peer.id}
                      data-peer-id={peer.id}
                      type="button"
                      className={`nd-peer-card${isDropTarget ? " nd-peer-card--drop" : ""}`}
                      disabled={busy || peer.busy || !snapshot.sendToSupported}
                      title={`${peer.name || "Nearby device"} (${protoLabel})`}
                      onClick={() => {
                        if (effectiveStagedPaths.length > 0) {
                          void runSendFiles(peer, effectiveStagedPaths);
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
                        if (peer.busy || !snapshot.sendToSupported) return;
                        const droppedPaths = extractDroppedPaths(e.dataTransfer);
                        const pathsToSend =
                          droppedPaths.length > 0 ? droppedPaths : effectiveStagedPaths;
                        if (pathsToSend.length > 0) {
                          void runSendFiles(peer, pathsToSend);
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
                            size={54}
                            strokeWidth={3}
                          />
                        )}
                      </div>
                      <div className="nd-peer-name">{peer.name || "Nearby device"}</div>
                      <span className="nd-peer-meta">{protoLabel}</span>
                      <span
                        className={`nd-peer-state${isDropTarget ? " nd-peer-state--drop" : ""}`}
                      >
                        {stateLabel}
                      </span>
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
                    : "No nearby devices visible yet. Click Choose Files to start discovery."}
                </p>
              </div>
            )}
          </div>
        </>
      )}
    </section>
  );
}
