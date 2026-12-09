import { useCallback, useEffect, useMemo, useRef, useState } from "react";
import { invoke } from "@tauri-apps/api/core";
import { emit } from "@tauri-apps/api/event";
import { openPath, openUrl } from "@tauri-apps/plugin-opener";
import {
  Search,
  ArrowRight,
  X,
  AppWindow,
  FileText,
  SlidersHorizontal,
  Zap,
  Globe,
  ExternalLink,
  Calculator,
  Clipboard,
  Monitor,
  Lock,
  Moon,
  RotateCw,
  Power,
  Files,
  Image as ImageIcon,
} from "lucide-react";
import { useT } from "../i18n";
import type { ClipboardEntry } from "../hooks/useClipboardHistory";
import "./panels.css";
import {
  buildSearchUrl,
  rankDesktopResults,
  type DesktopSearchResult,
  type SearchCategory,
  type SearchableApp,
  type SearchableFile,
  type SearchableWindow,
} from "../search/desktopSearch";

export { buildSearchUrl };

const CATEGORIES: SearchCategory[] = [
  "all",
  "apps",
  "files",
  "windows",
  "clipboard",
  "settings",
  "actions",
  "web",
];
const APP_CACHE_TTL_MS = 60_000;
const APP_CACHE_MAX = 250;

let cachedApps: SearchableApp[] = [];
let cachedAppsAt = 0;

interface ActiveWindowAppInfo {
  name: string;
  path: string;
  hwnd?: number | null;
  executable?: string | null;
  all_hwnds?: [number, string][] | null;
}

interface NotchSearchProps {
  onClose?: () => void;
  clipboardItems?: ClipboardEntry[];
  onPasteClipboardItem?: (id: string) => Promise<boolean>;
}

export function NotchSearch({
  onClose,
  clipboardItems = [],
  onPasteClipboardItem,
}: NotchSearchProps) {
  const t = useT();
  const inputRef = useRef<HTMLInputElement>(null);
  const [query, setQuery] = useState("");
  const [category, setCategory] = useState<SearchCategory>("all");
  const [apps, setApps] = useState<SearchableApp[]>(cachedApps);
  const [files, setFiles] = useState<SearchableFile[]>([]);
  const [openWindows, setOpenWindows] = useState<SearchableWindow[]>([]);
  const [selectedIdx, setSelectedIdx] = useState<number>(0);

  useEffect(() => {
    const setFocus = (enabled: boolean) => invoke("set_window_keyboard_focus", { enabled }).catch(() => {});
    void setFocus(true).finally(() => inputRef.current?.focus());

    let cancelled = false;

    // Fetch currently open windows on demand for window switching.
    invoke<ActiveWindowAppInfo[]>("get_active_windows")
      .then((list) => {
        if (cancelled || !Array.isArray(list)) return;
        const flattened: SearchableWindow[] = [];
        const seen = new Set<number>();
        for (const item of list) {
          if (Array.isArray(item.all_hwnds) && item.all_hwnds.length > 0) {
            for (const [hwnd, title] of item.all_hwnds) {
              if (!hwnd || seen.has(hwnd)) continue;
              seen.add(hwnd);
              flattened.push({
                hwnd,
                title: title || item.name,
                appName: item.name,
                executable: item.executable ?? undefined,
                path: item.path,
              });
            }
          } else if (item.hwnd && !seen.has(item.hwnd)) {
            seen.add(item.hwnd);
            flattened.push({
              hwnd: item.hwnd,
              title: item.name,
              appName: item.name,
              executable: item.executable ?? undefined,
              path: item.path,
            });
          }
        }
        setOpenWindows(flattened.slice(0, 60));
      })
      .catch(() => {});

    const now = Date.now();
    if (cachedApps.length > 0 && now - cachedAppsAt < APP_CACHE_TTL_MS) {
      setApps(cachedApps);
      return () => {
        cancelled = true;
        void setFocus(false);
      };
    }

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
      invoke<SearchableFile[]>("search_local_files", { query: trimmed, limit: 8 })
        .then((res) => {
          if (!cancelled && Array.isArray(res)) setFiles(res);
        })
        .catch(() => {
          if (!cancelled) setFiles([]);
        });
    }, 120);
    return () => {
      cancelled = true;
      window.clearTimeout(handle);
    };
  }, [query, category]);

  const results = useMemo(
    () =>
      rankDesktopResults({
        query,
        category,
        apps,
        files,
        windows: openWindows,
        clipboardItems,
        limit: 8,
      }),
    [query, category, apps, files, openWindows, clipboardItems],
  );

  useEffect(() => {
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
        case "calculator":
          if (navigator.clipboard?.writeText) {
            void navigator.clipboard.writeText(p.result).catch(() => {});
          }
          break;
        case "app":
          void invoke("open_app", { appName: p.path }).catch(() => {});
          break;
        case "window":
          void invoke("bring_window_forward", { hwnd: p.hwnd }).catch(() => {
            void invoke("focus_window", { hwnd: p.hwnd }).catch(() => {});
          });
          break;
        case "clipboard":
          if (onPasteClipboardItem) {
            void onPasteClipboardItem(p.id).catch(() => {});
          } else if (p.itemKind === "text" && navigator.clipboard?.writeText) {
            void navigator.clipboard.writeText(p.text).catch(() => {});
          }
          break;
        case "file":
          void openPath(p.path).catch(() => {});
          break;
        case "win-setting":
          void invoke("open_windows_settings_uri", { uri: p.uri }).catch(() => {});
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
          } else if (p.actionId === "power-lock") {
            void invoke("execute_power_action", { action: "lock" }).catch(() => {});
          } else if (p.actionId === "power-sleep") {
            void invoke("execute_power_action", { action: "sleep" }).catch(() => {});
          } else if (p.actionId === "power-restart") {
            void invoke("execute_power_action", { action: "restart" }).catch(() => {});
          } else if (p.actionId === "power-shutdown") {
            void invoke("execute_power_action", { action: "shutdown" }).catch(() => {});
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
    [onClose, onPasteClipboardItem],
  );

  const iconFor = (item: DesktopSearchResult) => {
    if (item.payload.kind === "calculator") {
      return <Calculator size={13} />;
    }
    if (item.payload.kind === "clipboard") {
      if (item.thumbnailUrl) {
        return (
          <img
            src={item.thumbnailUrl}
            alt=""
            className="ns-result-thumb"
            draggable={false}
          />
        );
      }
      if (item.payload.itemKind === "image") return <ImageIcon size={13} />;
      if (item.payload.itemKind === "files") return <Files size={13} />;
      return <Clipboard size={13} />;
    }
    if (item.payload.kind === "action") {
      if (item.payload.actionId === "power-lock") return <Lock size={13} />;
      if (item.payload.actionId === "power-sleep") return <Moon size={13} />;
      if (item.payload.actionId === "power-restart") return <RotateCw size={13} />;
      if (item.payload.actionId === "power-shutdown") return <Power size={13} />;
    }
    switch (item.category) {
      case "apps":
        return <AppWindow size={13} />;
      case "windows":
        return <Monitor size={13} />;
      case "clipboard":
        return <Clipboard size={13} />;
      case "files":
        return <FileText size={13} />;
      case "settings":
        return <SlidersHorizontal size={13} />;
      case "actions":
        return <Zap size={13} />;
      case "web":
        return <Globe size={13} />;
    }
  };

  return (
    <div className="ns-panel ns-panel--desktop" onClick={(e) => e.stopPropagation()}>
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
          onMouseDown={() => void invoke("set_window_keyboard_focus", { enabled: true }).catch(() => {}).finally(() => inputRef.current?.focus())}
          onBlur={() => void invoke("set_window_keyboard_focus", { enabled: false }).catch(() => {})}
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
                return CATEGORIES[(idx + (e.shiftKey ? CATEGORIES.length - 1 : 1)) % CATEGORIES.length];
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
        <div className="ns-results" role="listbox" aria-label={t("panel.search")}>
          {results.map((item, idx) => {
            const isActive = selectedIdx === idx;
            return (
              <button
                key={item.id}
                type="button"
                role="option"
                aria-selected={isActive}
                className={`ns-result-row${isActive ? " ns-result-row--active" : ""}`}
                onMouseEnter={() => setSelectedIdx(idx)}
                onClick={() => executeResult(item)}
              >
                <span className={`ns-result-icon${item.thumbnailUrl ? " ns-result-icon--thumb" : ""}`}>
                  {iconFor(item)}
                </span>
                <span className="ns-result-text">
                  <span className="ns-result-title">{item.title}</span>
                  <span className="ns-result-sub">{item.subtitle}</span>
                </span>
                <span className="ns-result-meta">
                  <span className="ns-result-badge">{t(`search.cat.${item.category}`)}</span>
                  {isActive && <span className="ns-keycap">Enter</span>}
                </span>
              </button>
            );
          })}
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
