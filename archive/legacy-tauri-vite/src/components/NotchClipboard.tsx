import { useEffect, useRef, useState } from "react";
import { Clipboard, Check, Pin, Trash2, ShieldCheck, RefreshCw, X } from "lucide-react";
import type { ClipboardEntry } from "../hooks/useClipboardHistory";
import { useT } from "../i18n";
import { invoke } from "@tauri-apps/api/core";
import "./panels.css";

interface NotchClipboardProps {
  items: ClipboardEntry[];
  filterSensitive: boolean;
  skippedSensitiveCount: number;
  onCapture: () => void;
  onCopy: (id: string) => Promise<boolean>;
  onTogglePin: (id: string) => void;
  onRemove: (id: string) => void;
  onClear: () => void;
}

export function NotchClipboard({
  items,
  filterSensitive,
  skippedSensitiveCount,
  onCapture,
  onCopy,
  onTogglePin,
  onRemove,
  onClear,
}: NotchClipboardProps) {
  const t = useT();
  const [query, setQuery] = useState("");
  const [copiedId, setCopiedId] = useState<string | null>(null);
  const copyTimerRef = useRef<number | null>(null);
  const searchRef = useRef<HTMLInputElement>(null);

  useEffect(() => {
    return () => {
      if (copyTimerRef.current !== null) {
        window.clearTimeout(copyTimerRef.current);
      }
      void invoke("set_window_keyboard_focus", { enabled: false }).catch(() => {});
    };
  }, []);

  const normalized = query.trim().toLowerCase();
  const visible = normalized
    ? items.filter((item) => item.text.toLowerCase().includes(normalized))
    : items;

  const handleCopy = async (id: string) => {
    const ok = await onCopy(id);
    if (ok) {
      setCopiedId(id);
      if (copyTimerRef.current !== null) window.clearTimeout(copyTimerRef.current);
      copyTimerRef.current = window.setTimeout(() => {
        copyTimerRef.current = null;
        setCopiedId((cur) => (cur === id ? null : cur));
      }, 1100);
    }
  };

  return (
    <div className="clip-panel" onClick={(e) => e.stopPropagation()}>
      <div className="clip-header">
        <div className="clip-title-group">
          <Clipboard size={13} strokeWidth={2} />
          <span className="clip-title">{t("clipboard.title")}</span>
          {filterSensitive && (
            <span
              className="clip-shield"
              title={
                skippedSensitiveCount > 0
                  ? `${t("clipboard.shield")} (${skippedSensitiveCount})`
                  : t("clipboard.shield")
              }
            >
              <ShieldCheck size={11} />
              {skippedSensitiveCount > 0 && <span>{skippedSensitiveCount}</span>}
            </span>
          )}
        </div>
        <div className="clip-header-actions">
          <button
            type="button"
            className="clip-icon-btn"
            onClick={onCapture}
            title={t("clipboard.capture")}
            aria-label={t("clipboard.capture")}
          >
            <RefreshCw size={11} />
          </button>
          {items.length > 0 && (
            <button
              type="button"
              className="clip-icon-btn clip-icon-btn--danger"
              onClick={onClear}
              title={t("clipboard.clear")}
              aria-label={t("clipboard.clear")}
            >
              <Trash2 size={11} />
            </button>
          )}
        </div>
      </div>

      {items.length >= 2 && (
        <div className="clip-search-wrap">
          <input
            ref={searchRef}
            type="text"
            className="clip-search"
            value={query}
            onMouseDown={() => void invoke("set_window_keyboard_focus", { enabled: true }).catch(() => {}).finally(() => searchRef.current?.focus())}
            onBlur={() => void invoke("set_window_keyboard_focus", { enabled: false }).catch(() => {})}
            onKeyDown={(e) => {
              if (e.key === "Escape") {
                e.stopPropagation();
                if (query) setQuery("");
                else searchRef.current?.blur();
              }
            }}
            onChange={(e) => setQuery(e.target.value)}
            placeholder={t("clipboard.search")}
            aria-label={t("clipboard.search")}
          />
          {query && (
            <button
              type="button"
              className="clip-search-clear"
              onClick={() => {
                setQuery("");
                searchRef.current?.focus();
              }}
              aria-label="Clear search"
            >
              <X size={11} />
            </button>
          )}
        </div>
      )}

      {visible.length === 0 ? (
        <div className="clip-empty">
          <span>{t("clipboard.empty")}</span>
        </div>
      ) : (
        <div className="clip-list">
          {visible.map((item) => (
            <div key={item.id} className={`clip-row${item.pinned ? " clip-row--pinned" : ""}`}>
              <button
                type="button"
                className="clip-row-main"
                onClick={() => void handleCopy(item.id)}
                title={item.text}
              >
                <span className="clip-row-text">{item.text.replace(/\s+/g, " ")}</span>
                {copiedId === item.id && (
                  <span className="clip-copied">
                    <Check size={11} />
                  </span>
                )}
              </button>
              <div className="clip-row-actions">
                <button
                  type="button"
                  className={`clip-icon-btn${item.pinned ? " active" : ""}`}
                  onClick={() => onTogglePin(item.id)}
                  title={item.pinned ? t("clipboard.unpin") : t("clipboard.pin")}
                  aria-label={item.pinned ? t("clipboard.unpin") : t("clipboard.pin")}
                >
                  <Pin size={10} />
                </button>
                <button
                  type="button"
                  className="clip-icon-btn clip-icon-btn--danger"
                  onClick={() => onRemove(item.id)}
                  title={t("clipboard.delete")}
                  aria-label={t("clipboard.delete")}
                >
                  <Trash2 size={10} />
                </button>
              </div>
            </div>
          ))}
        </div>
      )}
    </div>
  );
}
