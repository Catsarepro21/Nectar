import { open } from "@tauri-apps/plugin-dialog";
import { AnimatePresence, motion } from "framer-motion";
import {
  FileUp,
  Power,
  Radar,
  Radio,
  Shield,
  Sparkles,
  Upload,
  Wifi,
  X,
} from "lucide-react";
import { type DragEvent, useState } from "react";
import { CONTROL_SPRING, PANEL_SPRING } from "../motion";
import { DeviceRadar } from "./components/DeviceRadar";
import { DynamicIslandTransferExpanded } from "./components/DynamicIslandTransferPill";
import { IncomingTransferSheet } from "./components/IncomingTransferSheet";
import { TrustedDevicesDrawer } from "./components/TrustedDevicesDrawer";
import { isTauriRuntime } from "./dropBridge";
import { formatBytes, toDynamicIslandState } from "./transferMath";
import type { DiscoveredPeer, StagedFile } from "./types";
import { useNectarDrop } from "./useNectarDrop";
import "./nectarDrop.css";

function extractBaseName(path: string): string {
  const parts = path.split(/[\\/]/).filter(Boolean);
  return parts[parts.length - 1] ?? path;
}

export interface NectarDropPanelProps {
  onClose?: () => void;
}

/**
 * Nectar Drop — Apple AirDrop-inspired Liquid Glass nearby file-sharing panel.
 *
 * Architecture:
 * - Primary provider: External NekoDrop service (\\.\pipe\nekodrop) for native Apple AirDrop
 *   and Android sharing (Quick Share, MTA v2, Xiaomi Share, Huawei Share).
 * - Optional fallback: LocalSend v2.2 HTTPS with SHA-256 certificate fingerprint pinning.
 *
 * All integrations stay strictly disabled until the user explicitly enables them.
 * Nectar never installs drivers, elevates privileges, or modifies system networking.
 */
export function NectarDropPanel({ onClose }: NectarDropPanelProps) {
  const {
    status,
    nekoDropAvailable,
    peers,
    trustedDevices,
    stagedFiles,
    transfers,
    activeTransfer,
    incomingPrompt,
    errorMessage,
    busy,
    toggleEnabled,
    toggleNekoDrop,
    toggleLocalSendFallback,
    toggleDiscovery,
    stageFiles,
    removeStagedFile,
    clearStagedFiles,
    sendToPeer,
    respondToIncoming,
    cancelSession,
    setDeviceTrust,
    revokeDeviceTrust,
    dismissError,
  } = useNectarDrop({ stopDiscoveryOnUnmount: true });

  const [dragOverZone, setDragOverZone] = useState(false);
  const [showTrusted, setShowTrusted] = useState(false);

  const handlePickFiles = async () => {
    if (!isTauriRuntime()) return;
    try {
      const selected = await open({ multiple: true, directory: false });
      if (!selected) return;
      const paths = Array.isArray(selected) ? selected : [selected];
      stageFiles(
        paths.map((p) => ({
          path: p,
          name: extractBaseName(p),
        })),
      );
    } catch {
      // dialog cancelled
    }
  };

  const handleDropZone = (e: DragEvent<HTMLButtonElement>) => {
    e.preventDefault();
    setDragOverZone(false);
    const files: StagedFile[] = Array.from(e.dataTransfer.files).map((file) => {
      const maybePath = (file as File & { path?: string }).path;
      return {
        path: maybePath || file.name,
        name: file.name,
        size: file.size,
      };
    });
    if (files.length > 0) {
      stageFiles(files);
    }
  };

  const handleSelectPeer = (peer: DiscoveredPeer) => {
    if (stagedFiles.length === 0) {
      void handlePickFiles();
      return;
    }
    void sendToPeer(peer);
  };

  const handleToggleTrust = (peer: DiscoveredPeer) => {
    if (peer.trusted) {
      void revokeDeviceTrust(peer.fingerprint);
    } else {
      void setDeviceTrust(peer, false);
    }
  };

  const subtitleText = status.nekodrop.connected
    ? status.localsendEnabled
      ? "Native AirDrop & Android (NekoDrop) · LocalSend Fallback"
      : "Native AirDrop & Android via NekoDrop"
    : status.localsendEnabled
      ? "LocalSend v2.2 HTTPS Fallback"
      : "Native AirDrop · Android · LocalSend Fallback";

  const showSupervisorNotice =
    status.nekodrop.enabled &&
    status.nekodrop.connected &&
    !status.nekodrop.transferIpcSupported;

  return (
    <section className="nd-shell" aria-label="Nectar Drop nearby file sharing">
      {/* Liquid Glass Top Header */}
      <header className="nd-header">
        <div className="nd-brand">
          <div
            className={`nd-brand-orb ${status.enabled ? "nd-brand-orb--on" : ""}`}
          >
            <Sparkles size={16} />
          </div>
          <div>
            <h2 className="nd-title">Nectar Drop</h2>
            <p className="nd-subtitle">{subtitleText}</p>
          </div>
        </div>

        <div className="nd-header-actions">
          {status.enabled && (
            <motion.button
              type="button"
              className={`nd-chip-btn ${status.discovering ? "nd-chip-btn--active" : ""}`}
              whileTap={{ scale: 0.96 }}
              transition={CONTROL_SPRING}
              onClick={() => void toggleDiscovery(!status.discovering)}
              title={
                status.discovering
                  ? "Pause device discovery"
                  : "Scan for nearby devices"
              }
            >
              <Radar size={13} />
              <span>{status.discovering ? "Scanning" : "Scan"}</span>
            </motion.button>
          )}

          <motion.button
            type="button"
            className={`nd-chip-btn ${showTrusted ? "nd-chip-btn--active" : ""}`}
            whileTap={{ scale: 0.96 }}
            transition={CONTROL_SPRING}
            onClick={() => setShowTrusted((v) => !v)}
            title="Manage trusted devices"
          >
            <Shield size={13} />
            <span>{trustedDevices.length}</span>
          </motion.button>

          <motion.button
            type="button"
            disabled={busy}
            className={`nd-power-btn ${status.enabled ? "nd-power-btn--on" : ""}`}
            whileTap={{ scale: 0.95 }}
            transition={CONTROL_SPRING}
            onClick={() => void toggleEnabled(!status.enabled)}
            aria-pressed={status.enabled}
          >
            <Power size={13} />
            <span>{status.enabled ? "On" : "Off"}</span>
          </motion.button>

          {onClose && (
            <button
              type="button"
              className="nd-icon-btn"
              onClick={onClose}
              aria-label="Close Nectar Drop"
            >
              <X size={14} />
            </button>
          )}
        </div>
      </header>

      {/* Error banner */}
      <AnimatePresence>
        {errorMessage && (
          <motion.div
            className="nd-error-banner"
            role="alert"
            initial={{ opacity: 0, height: 0 }}
            animate={{ opacity: 1, height: "auto" }}
            exit={{ opacity: 0, height: 0 }}
            transition={PANEL_SPRING}
          >
            <span>{errorMessage}</span>
            <button
              type="button"
              onClick={dismissError}
              aria-label="Dismiss error"
            >
              <X size={13} />
            </button>
          </motion.div>
        )}
      </AnimatePresence>

      {/* Supervisor-only NekoDrop pipe compatibility notice */}
      {showSupervisorNotice && (
        <div
          className="nd-error-banner"
          role="status"
          style={{
            background: "rgba(90, 200, 250, 0.12)",
            borderColor: "rgba(90, 200, 250, 0.28)",
            color: "rgba(230, 246, 255, 0.94)",
          }}
        >
          <span>
            Connected to NekoDrop radio service (
            {status.nekodrop.serviceState || "online"}). This NekoDrop build
            exposes radio control on the named pipe but not external transfer
            IPC yet — use NekoDrop directly for AirDrop or enable LocalSend
            fallback.
          </span>
        </div>
      )}

      {/* Incoming transfer confirmation sheet */}
      <AnimatePresence>
        {incomingPrompt && (
          <IncomingTransferSheet
            prompt={incomingPrompt}
            onRespond={(opts) => void respondToIncoming(opts)}
          />
        )}
      </AnimatePresence>

      {/* Trusted devices drawer */}
      <AnimatePresence>
        {showTrusted && (
          <TrustedDevicesDrawer
            devices={trustedDevices}
            onToggleAutoAccept={(dev, autoAccept) =>
              void setDeviceTrust(dev, autoAccept)
            }
            onRemove={(fp) => void revokeDeviceTrust(fp)}
            onClose={() => setShowTrusted(false)}
          />
        )}
      </AnimatePresence>

      {/* Main Radar or Disabled Opt-In Gate */}
      {!status.enabled ? (
        <div className="nd-disabled-gate">
          <div className="nd-disabled-orb">
            <Power size={24} strokeWidth={1.7} />
          </div>
          <h3>Nectar Drop is Off</h3>
          <p>
            All nearby-sharing services are disabled by default. Enable{" "}
            <strong>NekoDrop</strong> for native Apple AirDrop and Android
            sharing (requires external NekoDrop installed separately from
            official GitHub releases), or turn on{" "}
            <strong>LocalSend v2.2</strong> as a LAN fallback.
          </p>
          <div
            style={{
              display: "flex",
              gap: "8px",
              flexWrap: "wrap",
              justifyContent: "center",
            }}
          >
            <motion.button
              type="button"
              className="nd-btn nd-btn--primary"
              disabled={busy}
              whileHover={{ scale: 1.03 }}
              whileTap={{ scale: 0.97 }}
              transition={CONTROL_SPRING}
              onClick={() => void toggleNekoDrop(true)}
            >
              <Radio size={14} />{" "}
              {nekoDropAvailable
                ? "Enable AirDrop (NekoDrop)"
                : "Connect NekoDrop"}
            </motion.button>

            <motion.button
              type="button"
              className="nd-btn"
              disabled={busy}
              whileHover={{ scale: 1.02 }}
              whileTap={{ scale: 0.97 }}
              transition={CONTROL_SPRING}
              onClick={() => void toggleLocalSendFallback(true)}
            >
              <Wifi size={14} /> Enable LocalSend Fallback
            </motion.button>
          </div>
        </div>
      ) : (
        <>
          {/* Compact Opt-In Provider Strip */}
          <div
            style={{
              display: "flex",
              alignItems: "center",
              justifyContent: "space-between",
              gap: "8px",
              padding: "0 2px",
            }}
          >
            <div style={{ display: "flex", gap: "6px", flexWrap: "wrap" }}>
              <button
                type="button"
                disabled={busy}
                className={`nd-chip-btn ${status.nekodrop.enabled ? "nd-chip-btn--active" : ""}`}
                onClick={() => void toggleNekoDrop(!status.nekodrop.enabled)}
                title="Primary provider: Native Apple AirDrop & Android protocols via external NekoDrop"
              >
                <Radio size={12} />
                <span>
                  AirDrop / NekoDrop
                  {status.nekodrop.connected ? " · Connected" : ""}
                </span>
              </button>

              <button
                type="button"
                disabled={busy}
                className={`nd-chip-btn ${
                  status.localsendEnabled ? "nd-chip-btn--active" : ""
                }`}
                onClick={() =>
                  void toggleLocalSendFallback(!status.localsendEnabled)
                }
                title="Optional LAN fallback using LocalSend v2.2 HTTPS"
              >
                <Wifi size={12} />
                <span>LocalSend Fallback</span>
              </button>
            </div>
          </div>

          <DeviceRadar
            enabled={status.enabled}
            discovering={status.discovering}
            selfAlias={status.alias}
            peers={peers}
            activeTransfer={activeTransfer}
            stagedFileCount={stagedFiles.length}
            onSelectPeer={handleSelectPeer}
            onDropFilesOnPeer={(peer, files) => void sendToPeer(peer, files)}
            onToggleTrust={handleToggleTrust}
          />

          {/* Drag-and-Drop File Staging Zone */}
          <button
            type="button"
            className={`nd-dropzone ${dragOverZone ? "nd-dropzone--active" : ""}`}
            onDragOver={(e) => {
              e.preventDefault();
              setDragOverZone(true);
            }}
            onDragLeave={() => setDragOverZone(false)}
            onDrop={handleDropZone}
            onClick={() => void handlePickFiles()}
          >
            <Upload size={15} />
            <span>
              {stagedFiles.length === 0
                ? "Drop files here or click to choose — then click a device above"
                : `${stagedFiles.length} file${stagedFiles.length === 1 ? "" : "s"} ready — click a device to send`}
            </span>
          </button>

          {stagedFiles.length > 0 && (
            <div className="nd-staged-list">
              {stagedFiles.map((file) => (
                <span key={file.path} className="nd-staged-pill">
                  <FileUp size={12} />
                  <span className="nd-staged-name">{file.name}</span>
                  {file.size != null && (
                    <span className="nd-staged-size">
                      {formatBytes(file.size)}
                    </span>
                  )}
                  <button
                    type="button"
                    onClick={() => removeStagedFile(file.path)}
                    aria-label={`Remove ${file.name}`}
                  >
                    <X size={11} />
                  </button>
                </span>
              ))}
              <button
                type="button"
                className="nd-link-btn"
                onClick={clearStagedFiles}
              >
                Clear
              </button>
            </div>
          )}

          {/* Active & Recent Transfers (reuses the Dynamic Island Expanded card) */}
          {transfers.length > 0 && (
            <div className="nd-transfers-section">
              <div className="nd-section-label">Transfers</div>
              <div className="nd-transfers-list">
                <AnimatePresence initial={false}>
                  {transfers.slice(0, 3).map((t) => (
                    <DynamicIslandTransferExpanded
                      key={t.sessionId}
                      transfer={toDynamicIslandState(t)}
                      onCancel={(id) => void cancelSession(id)}
                    />
                  ))}
                </AnimatePresence>
              </div>
            </div>
          )}
        </>
      )}
    </section>
  );
}
