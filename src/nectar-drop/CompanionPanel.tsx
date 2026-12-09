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
} from "lucide-react";
import { TransferProgressRing } from "./components/TransferProgressRing";
import { useT } from "../i18n";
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
  const t = useT();
  const [status, setStatus] = useState<ConnectionStatus>("connecting");
  const [manualDisconnect, setManualDisconnect] = useState(false);
  const [snapshot, setSnapshot] = useState<Snapshot | null>(null);
  const [error, setError] = useState("");
  const [hint, setHint] = useState("");
  const [busy, setBusy] = useState(false);
  const [dropTargetId, setDropTargetId] = useState<string | null>(null);
  const [dropzoneActive, setDropzoneActive] = useState(false);

  const alive = useRef(false);
  const inFlight = useRef(false);
  const manualDisconnectRef = useRef(false);
  manualDisconnectRef.current = manualDisconnect;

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
      setError("");
    } catch {
      if (!alive.current || manualDisconnectRef.current) return;
      setSnapshot(null);
      setStatus("offline");
      if (!opts?.silent) {
        setError(t("drop.errorUnavailable"));
      }
    } finally {
      inFlight.current = false;
      if (alive.current) setBusy(false);
    }
  }, [t]);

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
    setError("");
    setHint("");
  };

  const handleConnect = () => {
    setManualDisconnect(false);
    setStatus("connecting");
    setError("");
    void refresh();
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
      setHint(t("drop.hintConfirmDialog"));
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
            ? t("drop.errorPickerBusy")
            : t("drop.errorOpenDialog")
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
      setHint(t("drop.hintBridgeUpdate"));
      await runAction("companion_send_to", peer.id, true);
      return;
    }
    inFlight.current = true;
    setBusy(true);
    setError("");
    setHint(t("drop.hintConfirmSend", { count: paths.length, peer: peer.name || t("drop.nearbyDevice") }));
    try {
      await invoke("companion_send_files", { peer: peer.id, paths });
      onClearStagedPaths?.();
    } catch (e) {
      if (alive.current) {
        const msg = String(e || "");
        setError(
          msg.includes("busy")
            ? t("drop.errorConfirmBusy")
            : t("drop.errorHandoff")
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
        ? t("drop.status.discovering")
        : t("drop.status.connected")
      : status === "connecting"
        ? t("drop.status.connecting")
        : status === "offline"
          ? t("drop.status.offline")
          : t("drop.status.disconnected");

  return (
    <section
      className="nd-shell nd-companion"
      aria-label={t("drop.title")}
      onClick={(e) => e.stopPropagation()}
    >
      <header className="nd-header">
        <div className="nd-brand">
          <div className={`nd-brand-orb${connected ? " nd-brand-orb--on" : ""}`}>
            <Radio size={16} strokeWidth={2} />
          </div>
          <div className="nd-brand-text">
            <div className="nd-title-row">
              <h2 className="nd-title">{t("drop.title")}</h2>
              <span className={`nd-status-pill nd-status-pill--${status}`}>
                <span className="nd-status-dot" />
                {statusLabel}
              </span>
            </div>
            <p className="nd-subtitle">{t("drop.subtitle")}</p>
          </div>
        </div>

        <div className="nd-header-actions">
          {connected && (
            <button
              className="nd-chip-btn"
              type="button"
              disabled={busy}
              onClick={() => void refresh()}
              title={t("drop.refreshTitle")}
              aria-label={t("drop.refreshTitle")}
            >
              <RefreshCw size={12} className={busy ? "nd-spin-icon" : ""} />
              <span>{t("drop.refresh")}</span>
            </button>
          )}
          {connected || status === "connecting" || status === "offline" ? (
            <button
              className="nd-chip-btn"
              type="button"
              onClick={handleDisconnect}
              title={t("drop.disconnectTitle")}
            >
              <Unplug size={12} />
              <span>{t("drop.disconnect")}</span>
            </button>
          ) : (
            <button
              className="nd-chip-btn nd-chip-btn--active"
              type="button"
              disabled={busy}
              onClick={handleConnect}
            >
              <PlugZap size={12} />
              <span>{t("drop.connect")}</span>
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
          <button type="button" aria-label={t("drop.dismissError")} onClick={() => setError("")}>
            <X size={12} />
          </button>
        </div>
      )}

      {hint && (
        <div className="nd-hint-banner" role="status">
          <CheckCircle2 size={12} />
          <span>{hint}</span>
          <button type="button" aria-label={t("drop.dismissHint")} onClick={() => setHint("")}>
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
              ? t("drop.gate.connecting")
              : status === "offline"
                ? t("drop.gate.offline")
                : t("drop.gate.disconnected")}
          </h3>
          <p>
            {status === "offline"
              ? t("drop.gate.offlineDesc")
              : t("drop.gate.connectDesc")}
          </p>
          <button
            className="nd-btn nd-btn--primary"
            type="button"
            disabled={busy}
            onClick={handleConnect}
          >
            <PlugZap size={13} />
            <span>{status === "connecting" ? t("drop.retryNow") : t("drop.connect")}</span>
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
                    ? t("drop.incomingOne")
                    : t("drop.incomingMany", { count: incomingCount })}
                </span>
              </div>
              <button
                type="button"
                className="nd-btn nd-btn--primary nd-btn--sm"
                disabled={busy}
                onClick={() => void runAction("companion_open_receive")}
              >
                {t("drop.reviewAction")}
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
              <Upload size={13} />
              <span>{t("drop.findSend")}</span>
            </button>
            <button
              className={`nd-btn nd-btn--sm${incomingCount > 0 ? " nd-chip-btn--active" : ""}`}
              type="button"
              disabled={busy}
              onClick={() => void runAction("companion_open_receive")}
            >
              <Download size={13} />
              <span>{t("drop.incomingCount", { count: incomingCount })}</span>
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
              <Upload size={12} />
              <span>{t("drop.dropzone")}</span>
            </div>
          </div>

          <div className={`nd-radar nd-companion-radar${snapshot?.looking ? " nd-radar--scanning" : ""}`}>
            <div className="nd-radar-rings" aria-hidden="true">
              <span className="nd-radar-ring nd-radar-ring--1" />
              <span className="nd-radar-ring nd-radar-ring--2" />
            </div>
          {stagedPaths.length > 0 && (
            <div className="nd-hint-banner" role="status">
              <span>
                {stagedPaths.length === 1
                  ? t("drop.stagedOne")
                  : t("drop.stagedMany", { count: stagedPaths.length })}
              </span>
              {onClearStagedPaths && (
                <button type="button" className="nd-icon-btn" onClick={onClearStagedPaths} title={t("drop.clearStaged")}>
                  <X size={13} />
                </button>
              )}
            </div>
          )}

            {snapshot?.devices.length ? (
              <div className="nd-peers-grid">
                {snapshot.devices.map((peer) => {
                  const pct = Math.round(peer.progress * 100);
                  const protoLabel =
                    PROTOCOL_LABELS[peer.protocol.toLowerCase()] ?? (peer.protocol || t("drop.nearby"));
                  const isDropTarget = dropTargetId === peer.id;
                  return (
                    <button
                      key={peer.id}
                      type="button"
                      className={`nd-peer-card${isDropTarget ? " nd-peer-card--drop" : ""}`}
                      disabled={busy || peer.busy || !snapshot.sendToSupported}
                      title={`${peer.name || t("drop.nearbyDevice")} (${protoLabel})`}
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
                            size={54}
                            strokeWidth={3}
                          />
                        )}
                      </div>
                      <div className="nd-peer-name">{peer.name || t("drop.nearbyDevice")}</div>
                      <span className="nd-peer-meta">{protoLabel}</span>
                      <span className="nd-peer-state">
                        {peer.busy ? `${pct}%` : peer.state || t("drop.ready")}
                      </span>
                    </button>
                  );
                })}
              </div>
            ) : (
              <div className="nd-radar-empty">
                <span className="nd-radar-self-name">{t("drop.thisPc", { state: snapshot?.state || t("drop.ready") })}</span>
                <p>
                  {snapshot?.looking
                    ? t("drop.scanning")
                    : t("drop.noDevices")}
                </p>
              </div>
            )}
          </div>
        </>
      )}
    </section>
  );
}
