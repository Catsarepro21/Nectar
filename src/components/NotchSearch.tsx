import { useEffect, useRef, useState } from "react";
import { openUrl } from "@tauri-apps/plugin-opener";
import { Search, ArrowRight, X } from "lucide-react";
import { useT } from "../i18n";

export function buildSearchUrl(raw: string): string | null {
  const trimmed = raw.trim();
  if (!trimmed) return null;
  const lower = trimmed.toLowerCase();
  if (lower.startsWith("gh:") && trimmed.length > 3) {
    return `https://github.com/search?q=${encodeURIComponent(trimmed.slice(3).trim())}`;
  }
  if (lower.startsWith("yt:") && trimmed.length > 3) {
    return `https://www.youtube.com/results?search_query=${encodeURIComponent(trimmed.slice(3).trim())}`;
  }
  if (lower.startsWith("mdn:") && trimmed.length > 4) {
    return `https://developer.mozilla.org/en-US/search?q=${encodeURIComponent(trimmed.slice(4).trim())}`;
  }
  return `https://www.google.com/search?q=${encodeURIComponent(trimmed)}`;
}

interface NotchSearchProps {
  onClose?: () => void;
}

export function NotchSearch({ onClose }: NotchSearchProps) {
  const t = useT();
  const inputRef = useRef<HTMLInputElement>(null);
  const [query, setQuery] = useState("");
  const [recent, setRecent] = useState<string[]>([]);
  const [selectedIdx, setSelectedIdx] = useState<number>(-1);

  useEffect(() => {
    inputRef.current?.focus();
  }, []);

  const runSearch = (raw: string) => {
    const url = buildSearchUrl(raw);
    if (!url) return;
    const trimmed = raw.trim();
    void openUrl(url).catch(() => {});
    setRecent((prev) => [trimmed, ...prev.filter((q) => q !== trimmed)].slice(0, 5));
    setQuery("");
    setSelectedIdx(-1);
  };

  return (
    <div className="ns-panel" onClick={(e) => e.stopPropagation()}>
      <form
        className="ns-form"
        onSubmit={(e) => {
          e.preventDefault();
          if (selectedIdx >= 0 && recent[selectedIdx]) {
            runSearch(recent[selectedIdx]);
          } else {
            runSearch(query);
          }
        }}
      >
        <Search size={13} className="ns-icon" />
        <input
          ref={inputRef}
          type="text"
          className="ns-input"
          value={query}
          onChange={(e) => {
            setQuery(e.target.value);
            setSelectedIdx(-1);
          }}
          onKeyDown={(e) => {
            if (e.key === "ArrowDown" && recent.length > 0) {
              e.preventDefault();
              setSelectedIdx((i) => (i + 1) % recent.length);
            } else if (e.key === "ArrowUp" && recent.length > 0) {
              e.preventDefault();
              setSelectedIdx((i) => (i <= 0 ? recent.length - 1 : i - 1));
            } else if (e.key === "Tab" && selectedIdx >= 0 && recent[selectedIdx]) {
              e.preventDefault();
              setQuery(recent[selectedIdx]);
              setSelectedIdx(-1);
            } else if (e.key === "Escape") {
              if (query || selectedIdx >= 0) {
                setQuery("");
                setSelectedIdx(-1);
              } else {
                onClose?.();
              }
            }
          }}
          placeholder={t("search.placeholder")}
          aria-label={t("search.placeholder")}
          aria-autocomplete="list"
        />
        {query && (
          <button
            type="button"
            className="clip-icon-btn"
            onClick={() => {
              setQuery("");
              inputRef.current?.focus();
            }}
            aria-label={t("search.clear")}
          >
            <X size={11} />
          </button>
        )}
        <button
          type="submit"
          className="ns-submit"
          disabled={!query.trim() && selectedIdx < 0}
          aria-label={t("search.go")}
        >
          <ArrowRight size={12} />
        </button>
      </form>

      {recent.length > 0 && (
        <div className="ns-recent" role="listbox" aria-label={t("panel.search")}>
          {recent.map((item, idx) => (
            <button
              key={item}
              type="button"
              role="option"
              aria-selected={selectedIdx === idx}
              className={`ns-chip${selectedIdx === idx ? " ns-chip--active" : ""}`}
              onClick={() => runSearch(item)}
              title={item}
            >
              {item}
            </button>
          ))}
        </div>
      )}
    </div>
  );
}
