import { useState } from "react";
import { motion } from "framer-motion";
import { Check, FileIcon, ShieldCheck, X } from "lucide-react";
import { CONTROL_SPRING, PANEL_SPRING } from "../../motion";
import { formatBytes, shortFingerprint } from "../transferMath";
import type { IncomingTransferPrompt } from "../types";

export interface IncomingTransferSheetProps {
  prompt: IncomingTransferPrompt;
  onRespond: (opts: {
    accepted: boolean;
    trustDevice: boolean;
    autoAcceptFuture: boolean;
  }) => void;
}

export function IncomingTransferSheet({ prompt, onRespond }: IncomingTransferSheetProps) {
  const [trustDevice, setTrustDevice] = useState(prompt.isTrusted);
  const [autoAcceptFuture, setAutoAcceptFuture] = useState(false);

  return (
    <motion.div
      className="nd-incoming-sheet"
      role="dialog"
      aria-modal="false"
      aria-label={`Incoming transfer from ${prompt.senderAlias}`}
      initial={{ opacity: 0, y: 12, scale: 0.96 }}
      animate={{ opacity: 1, y: 0, scale: 1 }}
      exit={{ opacity: 0, y: 10, scale: 0.96 }}
      transition={PANEL_SPRING}
    >
      <div className="nd-incoming-header">
        <div>
          <div className="nd-incoming-eyebrow">Incoming Nectar Drop</div>
          <div className="nd-incoming-sender">
            <span>{prompt.senderAlias}</span>
            {prompt.isTrusted && (
              <span className="nd-trusted-pill">
                <ShieldCheck size={12} /> Trusted
              </span>
            )}
          </div>
          <div className="nd-incoming-sub">
            {prompt.senderDeviceModel ?? prompt.senderDeviceType} · {prompt.senderIp} · ID{" "}
            {shortFingerprint(prompt.senderFingerprint)}
          </div>
        </div>
        <div className="nd-incoming-size">{formatBytes(prompt.totalBytes)}</div>
      </div>

      <ul className="nd-incoming-files">
        {prompt.files.slice(0, 5).map((file) => (
          <li key={file.id} className="nd-incoming-file-row">
            <FileIcon size={13} className="nd-file-icon" />
            <span className="nd-incoming-file-name">{file.fileName}</span>
            <span className="nd-incoming-file-size">{formatBytes(file.size)}</span>
          </li>
        ))}
        {prompt.files.length > 5 && (
          <li className="nd-incoming-more">+{prompt.files.length - 5} additional files</li>
        )}
      </ul>

      <div className="nd-incoming-trust-options">
        <label className="nd-checkbox-row">
          <input
            type="checkbox"
            checked={trustDevice}
            onChange={(e) => {
              setTrustDevice(e.target.checked);
              if (!e.target.checked) setAutoAcceptFuture(false);
            }}
          />
          <span>Remember as Trusted Device</span>
        </label>
        {trustDevice && (
          <label className="nd-checkbox-row nd-checkbox-row--indent">
            <input
              type="checkbox"
              checked={autoAcceptFuture}
              onChange={(e) => setAutoAcceptFuture(e.target.checked)}
            />
            <span>Auto-accept future files from this fingerprint</span>
          </label>
        )}
      </div>

      <div className="nd-incoming-actions">
        <motion.button
          type="button"
          className="nd-btn nd-btn--ghost"
          whileHover={{ scale: 1.02 }}
          whileTap={{ scale: 0.97 }}
          transition={CONTROL_SPRING}
          onClick={() =>
            onRespond({ accepted: false, trustDevice: false, autoAcceptFuture: false })
          }
        >
          <X size={14} /> Decline
        </motion.button>
        <motion.button
          type="button"
          className="nd-btn nd-btn--primary"
          whileHover={{ scale: 1.02 }}
          whileTap={{ scale: 0.97 }}
          transition={CONTROL_SPRING}
          onClick={() =>
            onRespond({ accepted: true, trustDevice, autoAcceptFuture })
          }
        >
          <Check size={14} /> Accept {prompt.files.length === 1 ? "File" : `${prompt.files.length} Files`}
        </motion.button>
      </div>
    </motion.div>
  );
}
