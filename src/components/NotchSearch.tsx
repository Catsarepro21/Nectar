import { invoke } from "@tauri-apps/api/core";
import { emit } from "@tauri-apps/api/event";
import { openPath, openUrl } from "@tauri-apps/plugin-opener";
import {
  AppWindow,
  ArrowRight,
  ExternalLink,
  FileText,
  Globe,
  Search,
  SlidersHorizontal,
  X,
  Zap,
} from "lucide-react";
import { useCallback, useEffect, useMemo, useRef, useState } from "react";
import { useT } from "../i18n";
import "./panels.css";
import {
  buildSearchUrl,
  type DesktopSearchResult,
  rankDesktopResults,
  type SearchableApp,
  type SearchableFile,
  type SearchCategory,
} from "../search/desktopSearch";

export { buildSearchUrl };

const CATEGORIES: SearchCategory[] = [
  "all",
  "apps",
  "files",
  "settings",
  "actions",
  "web",
];
const APP_CACHE_TTL_MS = 60_000;
const APP_CACHE_MAX = 250;

let cachedApps: SearchableApp[] = [];
let cachedAppsAt = 0;

interface NotchSearchProps {
  onClose?: () => void;
}

export function NotchSearch({ onClose }: NotchSearchProps) {
  const t = useT();
  const inputRef = useRef<HTMLInputElement>(null);
  const [query, setQuery] = useState("");
  const [category, setCategory] = useState<SearchCategory>("all");
  const [apps, setApps] = useState<SearchableApp[]>(cachedApps);
  const [files, setFiles] = useState<SearchableFile[]>([]);
  const [selectedIdx, setSelectedIdx] = useState<number>(0);

  useEffect(() => {
    const setFocus = (enabled: boolean) =>
      invoke("set_window_keyboard_focus", { enabled }).catch(() => {});
    void setFocus(true).finally(() => inputRef.current?.focus());
    const now = Date.now();
    if (cachedApps.length > 0 && now - cachedAppsAt < APP_CACHE_TTL_MS) {
      setApps(cachedApps);
      return () => {
        void setFocus(false);
      };
    }
    let cancelled = false;
    invoke<SearchableApp[]>("get_installed_apps")
      .then((list) => {
        if (cancelled || !Array.isArray(list)) return;
        const bounded = list.slice(0, APP_CACHE_MAX);
        cachedApps = bounded;
        cachedAppsAt = Date.now();
        setApps(bounded);
      })
      .catch(() => {});
    return () => {
      cancelled = true;
      void setFocus(false);
    };
  }, []);

  // Bounded, debounced on-demand local file search (no background watcher).
  useEffect(() => {
    const trimmed = query.trim();
    if (trimmed.length < 2 || (category !== "all" && category !== "files")) {
      setFiles([]);
      return;
    }
    let cancelled = false;
    const handle = window.setTimeout(() => {
      invoke<SearchableFile[]>("search_local_files", {
        query: trimmed,
        limit: 8,
      })
        .then((res) => {
          if (!cancelled && Array.isArray(res)) setFiles(res);
        })
        .catch(() => {
          if (!cancelled) setFiles([]);
        });
    }, 140);
    return () => {
      cancelled = true;
      window.clearTimeout(handle);
    };
  }, [query, category]);

  const results = useMemo(
    () => rankDesktopResults({ query, category, apps, files, limit: 8 }),
    [query, category, apps, files],
  );

  useEffect(() => {
    void query;
    void category;
    setSelectedIdx(0);
  }, [query, category]);

  const triggerNativeFallback = useCallback(() => {
    void invoke("open_native_windows_search").catch(() => {});
    onClose?.();
  }, [onClose]);

  const executeResult = useCallback(
    (item: DesktopSearchResult) => {
      const p = item.payload;
      switch (p.kind) {
        case "app":
          void invoke("open_app", { appName: p.path }).catch(() => {});
          break;
        case "file":
          void openPath(p.path).catch(() => {});
          break;
        case "win-setting":
          void invoke("open_windows_settings_uri", { uri: p.uri }).catch(
            () => {},
          );
          break;
        case "nectar-setting":
          void invoke("open_settings_window", { tab: p.tab }).catch(() => {
            void invoke("open_settings_window").catch(() => {});
          });
          break;
        case "action":
          if (p.actionId === "open-calendar") {
            void invoke("open_calendar_window").catch(() => {});
          } else if (p.actionId === "open-notifications") {
            void emit("open-notification-center", {});
          } else if (p.actionId === "open-hardware") {
            void emit("open-hardware-monitor", {});
          } else if (p.actionId === "open-settings") {
            void invoke("open_settings_window").catch(() => {});
          } else if (p.actionId === "toggle-dnd") {
            const next = localStorage.getItem("nectar-dnd") !== "true";
            localStorage.setItem("nectar-dnd", String(next));
            void emit("nectar-dnd-changed", { enabled: next });
          } else if (p.actionId === "show-desktop") {
            void invoke("show_desktop").catch(() => {});
          } else if (p.actionId === "native-windows-search") {
            void invoke("open_native_windows_search").catch(() => {});
          }
          break;
        case "web":
          void openUrl(p.url).catch(() => {});
          break;
      }
      setQuery("");
      onClose?.();
    },
    [onClose],
  );

  const iconFor = (cat: DesktopSearchResult["category"]) => {
    switch (cat) {
      case "apps":
        return <AppWindow size={12} />;
      case "files":
        return <FileText size={12} />;
      case "settings":
        return <SlidersHorizontal size={12} />;
      case "actions":
        return <Zap size={12} />;
      case "web":
        return <Globe size={12} />;
    }
  };

  return (
    <div
      role="application"
      onKeyDown={(e) => e.stopPropagation()}
      className="ns-panel ns-panel--desktop"
      onClick={(e) => e.stopPropagation()}
    >
      <form
        className="ns-form"
        onSubmit={(e) => {
          e.preventDefault();
          const chosen = results[selectedIdx] ?? results[0];
          if (chosen) {
            executeResult(chosen);
          } else {
            const url = buildSearchUrl(query);
            if (url) {
              void openUrl(url).catch(() => {});
              setQuery("");
              onClose?.();
            }
          }
        }}
      >
        <Search size={13} className="ns-icon" />
        <input
          ref={inputRef}
          type="text"
          className="ns-input"
          value={query}
          onMouseDown={() =>
            void invoke("set_window_keyboard_focus", { enabled: true })
              .catch(() => {})
              .finally(() => inputRef.current?.focus())
          }
          onBlur={() =>
            void invoke("set_window_keyboard_focus", { enabled: false }).catch(
              () => {},
            )
          }
          onChange={(e) => setQuery(e.target.value)}
          onKeyDown={(e) => {
            if (e.altKey && e.key === "Enter") {
              e.preventDefault();
              triggerNativeFallback();
              return;
            }
            if (e.key === "ArrowDown" && results.length > 0) {
              e.preventDefault();
              setSelectedIdx((i) => (i + 1) % results.length);
            } else if (e.key === "ArrowUp" && results.length > 0) {
              e.preventDefault();
              setSelectedIdx((i) => (i <= 0 ? results.length - 1 : i - 1));
            } else if (e.key === "Tab") {
              e.preventDefault();
              setCategory((cur) => {
                const idx = CATEGORIES.indexOf(cur);
                return CATEGORIES[
                  (idx + (e.shiftKey ? CATEGORIES.length - 1 : 1)) %
                    CATEGORIES.length
                ];
              });
            } else if (e.key === "Escape") {
              if (query) {
                setQuery("");
              } else {
                onClose?.();
              }
            }
          }}
          placeholder={t("search.desktopPlaceholder")}
          aria-label={t("search.desktopPlaceholder")}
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
          disabled={results.length === 0 && !query.trim()}
          aria-label={t("search.go")}
        >
          <ArrowRight size={12} />
        </button>
      </form>

      <div className="ns-cats" role="tablist" aria-label={t("panel.search")}>
        {CATEGORIES.map((cat) => (
          <button
            key={cat}
            type="button"
            role="tab"
            aria-selected={category === cat}
            className={`ns-cat-pill${category === cat ? " ns-cat-pill--active" : ""}`}
            onClick={() => setCategory(cat)}
          >
            {t(`search.cat.${cat}`)}
          </button>
        ))}
      </div>

      {results.length > 0 && (
        <div
          className="ns-results"
          role="listbox"
          aria-label={t("panel.search")}
        >
          {results.map((item, idx) => (
            <button
              key={item.id}
              type="button"
              role="option"
              aria-selected={selectedIdx === idx}
              className={`ns-result-row${selectedIdx === idx ? " ns-result-row--active" : ""}`}
              onMouseEnter={() => setSelectedIdx(idx)}
              onClick={() => executeResult(item)}
            >
              <span className="ns-result-icon">{iconFor(item.category)}</span>
              <span className="ns-result-text">
                <span className="ns-result-title">{item.title}</span>
                <span className="ns-result-sub">{item.subtitle}</span>
              </span>
              <span className="ns-result-badge">
                {t(`search.cat.${item.category}`)}
              </span>
            </button>
          ))}
        </div>
      )}

      <div className="ns-footer">
        <span className="ns-hint">{t("search.hintKeys")}</span>
        <button
          type="button"
          className="ns-fallback-btn"
          onClick={triggerNativeFallback}
          title={t("search.nativeFallbackTitle")}
        >
          <ExternalLink size={10} />
          <span>{t("search.nativeFallback")}</span>
        </button>
      </div>
    </div>
  );
}
