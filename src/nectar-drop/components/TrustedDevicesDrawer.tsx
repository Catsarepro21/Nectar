import { motion } from "framer-motion";
import { ShieldCheck, Trash2 } from "lucide-react";
import { CONTROL_SPRING, PANEL_SPRING } from "../../motion";
import { shortFingerprint } from "../transferMath";
import type { TrustedDevice } from "../types";

export interface TrustedDevicesDrawerProps {
  devices: TrustedDevice[];
  onToggleAutoAccept: (device: TrustedDevice, autoAccept: boolean) => void;
  onRemove: (fingerprint: string) => void;
  onClose: () => void;
}

export function TrustedDevicesDrawer({
  devices,
  onToggleAutoAccept,
  onRemove,
  onClose,
}: TrustedDevicesDrawerProps) {
  return (
    <motion.div
      className="nd-trusted-drawer"
      initial={{ opacity: 0, y: 8 }}
      animate={{ opacity: 1, y: 0 }}
      exit={{ opacity: 0, y: 8 }}
      transition={PANEL_SPRING}
    >
      <div className="nd-trusted-header">
        <div className="nd-trusted-title">
          <ShieldCheck size={15} />
          <span>Trusted Devices ({devices.length})</span>
        </div>
        <button type="button" className="nd-link-btn" onClick={onClose}>
          Done
        </button>
      </div>

      {devices.length === 0 ? (
        <div className="nd-trusted-empty">
          No trusted devices yet. Trust a device from the radar or when accepting a transfer.
        </div>
      ) : (
        <ul className="nd-trusted-list">
          {devices.map((dev) => (
            <li key={dev.fingerprint} className="nd-trusted-item">
              <div className="nd-trusted-info">
                <div className="nd-trusted-name">{dev.alias}</div>
                <div className="nd-trusted-meta">
                  {dev.deviceModel ?? "LocalSend"} · ID {shortFingerprint(dev.fingerprint)}
                </div>
              </div>

              <label className="nd-auto-toggle" title="Automatically accept incoming files from this device">
                <input
                  type="checkbox"
                  checked={dev.autoAccept}
                  onChange={(e) => onToggleAutoAccept(dev, e.target.checked)}
                />
                <span>Auto-accept</span>
              </label>

              <motion.button
                type="button"
                className="nd-icon-btn nd-icon-btn--danger"
                whileTap={{ scale: 0.92 }}
                transition={CONTROL_SPRING}
                onClick={() => onRemove(dev.fingerprint)}
                aria-label={`Remove ${dev.alias} from trusted devices`}
              >
                <Trash2 size={13} />
              </motion.button>
            </li>
          ))}
        </ul>
      )}
    </motion.div>
  );
}
