import { useEffect, useRef, useState } from "react";
import { openUrl } from "@tauri-apps/plugin-opener";
import { Search, ArrowRight, X } from "lucide-react";
import { useT } from "../i18n";

interface NotchSearchProps {
  onClose?: () => void;
}

export function NotchSearch({ onClose }: NotchSearchProps) {
  const t = useT();
  const inputRef = useRef<HTMLInputElement>(null);
  const [query, setQuery] = useState("");
  const [recent, setRecent] = useState<string[]>([]);

  useEffect(() => {
    inputRef.current?.focus();
  }, []);

  const runSearch = (raw: string) => {
    const trimmed = raw.trim();
    if (!trimmed) return;
    const url = `https://www.google.com/search?q=${encodeURIComponent(trimmed)}`;
    void openUrl(url).catch(() => {});
    setRecent((prev) => [trimmed, ...prev.filter((q) => q !== trimmed)].slice(0, 4));
    setQuery("");
  };

  return (
    <div className="ns-panel" onClick={(e) => e.stopPropagation()}>
      <form
        className="ns-form"
        onSubmit={(e) => {
          e.preventDefault();
          runSearch(query);
        }}
      >
        <Search size={13} className="ns-icon" />
        <input
          ref={inputRef}
          type="text"
          className="ns-input"
          value={query}
          onChange={(e) => setQuery(e.target.value)}
          onKeyDown={(e) => {
            if (e.key === "Escape") {
              if (query) setQuery("");
              else onClose?.();
            }
          }}
          placeholder={t("search.placeholder")}
          aria-label={t("search.placeholder")}
        />
        {query && (
          <button
            type="button"
            className="clip-icon-btn"
            onClick={() => setQuery("")}
            aria-label={t("search.clear")}
          >
            <X size={11} />
          </button>
        )}
        <button
          type="submit"
          className="ns-submit"
          disabled={!query.trim()}
          aria-label={t("search.go")}
        >
          <ArrowRight size={12} />
        </button>
      </form>

      {recent.length > 0 && (
        <div className="ns-recent">
          {recent.map((item) => (
            <button
              key={item}
              type="button"
              className="ns-chip"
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
