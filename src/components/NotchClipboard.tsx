import { useCallback, useEffect, useRef, useState } from "react";
import {
  Clipboard,
  Check,
  Pin,
  Trash2,
  ShieldCheck,
  RefreshCw,
  Files,
  Image as ImageIcon,
} from "lucide-react";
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
  onPaste?: (id: string) => Promise<boolean>;
  onClose?: () => void;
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
  onPaste,
  onClose,
  onTogglePin,
  onRemove,
  onClear,
}: NotchClipboardProps) {
  const t = useT();
  const [query, setQuery] = useState("");
  const [copiedId, setCopiedId] = useState<string | null>(null);
  const [selectedIdx, setSelectedIdx] = useState<number>(0);
  const copyTimerRef = useRef<number | null>(null);
  const panelRef = useRef<HTMLDivElement>(null);
  const searchRef = useRef<HTMLInputElement>(null);
  const rowRefs = useRef<(HTMLDivElement | null)[]>([]);

  useEffect(() => {
    const setFocus = (enabled: boolean) =>
      invoke("set_window_keyboard_focus", { enabled }).catch(() => {});
    void setFocus(true).finally(() => {
      if (searchRef.current) {
        searchRef.current.focus();
      } else {
        panelRef.current?.focus();
      }
    });
    return () => {
      if (copyTimerRef.current !== null) {
        window.clearTimeout(copyTimerRef.current);
      }
      void setFocus(false);
    };
  }, []);

  const normalized = query.trim().toLowerCase();
  const visible = normalized
    ? items.filter((item) => {
        if (item.text.toLowerCase().includes(normalized)) return true;
        if (item.filePaths?.some((p) => p.toLowerCase().includes(normalized))) return true;
        return false;
      })
    : items;

  useEffect(() => {
    setSelectedIdx((cur) => {
      if (visible.length === 0) return 0;
      return Math.min(cur, visible.length - 1);
    });
  }, [visible.length]);

  useEffect(() => {
    setSelectedIdx(0);
  }, [query]);

  useEffect(() => {
    rowRefs.current[selectedIdx]?.scrollIntoView({ block: "nearest" });
  }, [selectedIdx]);

  const handleActivate = useCallback(
    async (id: string) => {
      const ok = onPaste ? await onPaste(id) : await onCopy(id);
      if (ok) {
        if (onPaste && onClose) {
          onClose();
          return;
        }
        setCopiedId(id);
        if (copyTimerRef.current !== null) window.clearTimeout(copyTimerRef.current);
        copyTimerRef.current = window.setTimeout(() => {
          copyTimerRef.current = null;
          setCopiedId((cur) => (cur === id ? null : cur));
        }, 1100);
      }
    },
    [onPaste, onCopy, onClose],
  );

  const handleKeyDown = (e: React.KeyboardEvent) => {
    if (e.key === "ArrowDown" && visible.length > 0) {
      e.preventDefault();
      setSelectedIdx((i) => (i + 1) % visible.length);
    } else if (e.key === "ArrowUp" && visible.length > 0) {
      e.preventDefault();
      setSelectedIdx((i) => (i <= 0 ? visible.length - 1 : i - 1));
    } else if (e.key === "Enter" && visible.length > 0) {
      e.preventDefault();
      const chosen = visible[selectedIdx] ?? visible[0];
      if (chosen) {
        void handleActivate(chosen.id);
      }
    } else if (e.key === "Escape") {
      e.preventDefault();
      if (query) {
        setQuery("");
      } else {
        onClose?.();
      }
    }
  };

  return (
    <div
      ref={panelRef}
      tabIndex={-1}
      className="clip-panel"
      onClick={(e) => e.stopPropagation()}
      onKeyDown={handleKeyDown}
    >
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
        <input
          ref={searchRef}
          type="text"
          className="clip-search"
          value={query}
          onMouseDown={() =>
            void invoke("set_window_keyboard_focus", { enabled: true })
              .catch(() => {})
              .finally(() => searchRef.current?.focus())
          }
          onChange={(e) => setQuery(e.target.value)}
          placeholder={t("clipboard.search")}
          aria-label={t("clipboard.search")}
        />
      )}

      {visible.length === 0 ? (
        <div className="clip-empty">
          <span>{t("clipboard.empty")}</span>
        </div>
      ) : (
        <div className="clip-list" role="listbox" aria-label={t("clipboard.title")}>
          {visible.map((item, idx) => {
            const isSelected = idx === selectedIdx;
            const itemKind = item.kind ?? "text";
            const tooltip =
              itemKind === "files" && item.filePaths?.length
                ? item.filePaths.join("\n")
                : item.text;
            return (
              <div
                key={item.id}
                ref={(el) => {
                  rowRefs.current[idx] = el;
                }}
                role="option"
                aria-selected={isSelected}
                className={`clip-row${item.pinned ? " clip-row--pinned" : ""}${
                  isSelected ? " clip-row--active" : ""
                }`}
                onMouseEnter={() => setSelectedIdx(idx)}
              >
                <button
                  type="button"
                  className="clip-row-main"
                  onClick={() => void handleActivate(item.id)}
                  title={tooltip}
                >
                  {itemKind === "image" && (
                    <span className="clip-row-media">
                      {item.imageDataUrl ? (
                        <img
                          src={item.imageDataUrl}
                          alt=""
                          className="clip-row-thumb"
                          draggable={false}
                        />
                      ) : (
                        <ImageIcon size={13} />
                      )}
                    </span>
                  )}
                  {itemKind === "files" && (
                    <span className="clip-row-media">
                      <Files size={13} />
                    </span>
                  )}
                  <span className="clip-row-content">
                    <span className="clip-row-text">{item.text.replace(/\s+/g, " ")}</span>
                    {itemKind === "image" && item.imageWidth && item.imageHeight && (
                      <span className="clip-row-sub">
                        {item.imageWidth}×{item.imageHeight} · {t("clipboard.pasteHint")}
                      </span>
                    )}
                    {itemKind === "files" && item.filePaths && item.filePaths.length > 0 && (
                      <span className="clip-row-sub">
                        {item.filePaths.length === 1
                          ? item.filePaths[0]
                          : `${item.filePaths.length} files · ${t("clipboard.pasteHint")}`}
                      </span>
                    )}
                  </span>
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
            );
          })}
        </div>
      )}
    </div>
  );
}
