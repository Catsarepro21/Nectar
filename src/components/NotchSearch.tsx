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
  Copy,
  Check,
  Calendar,
  Clock,
  FolderUp,
  Play,
  Pause,
  RotateCcw,
} from "lucide-react";
import { useT } from "../i18n";
import "./panels.css";
import {
  buildSearchUrl,
  rankDesktopResults,
  type DesktopSearchResult,
  type SearchCategory,
  type SearchableApp,
  type SearchableFile,
} from "../search/desktopSearch";

export { buildSearchUrl };

const CATEGORIES: SearchCategory[] = ["all", "apps", "files", "settings", "actions", "web"];
const APP_CACHE_TTL_MS = 60_000;
const APP_CACHE_MAX = 250;

let cachedApps: SearchableApp[] = [];
let cachedAppsAt = 0;

export interface SearchClipboardPreview {
  id: string;
  text: string;
  timestamp?: number;
}

export interface SearchAgendaPreview {
  id: string;
  title: string;
  timeLabel: string;
  location?: string;
}

export interface SearchShelfPreview {
  id: string;
  name: string;
}

export interface SearchTimerState {
  seconds: number;
  totalSeconds: number;
  running: boolean;
  onToggle: () => void;
  onReset: () => void;
}

interface NotchSearchProps {
  onClose?: () => void;
  clipboardItems?: SearchClipboardPreview[];
  onCopyClipboard?: (item: SearchClipboardPreview) => void;
  agendaEvents?: SearchAgendaPreview[];
  shelfItems?: SearchShelfPreview[];
  onOpenDrop?: () => void;
  timerState?: SearchTimerState;
}

function fmtClockShort(sec: number): string {
  const s = Math.max(0, Math.floor(sec));
  const m = Math.floor(s / 60);
  const rem = s % 60;
  return `${String(m).padStart(2, "0")}:${String(rem).padStart(2, "0")}`;
}

export function NotchSearch({
  onClose,
  clipboardItems = [],
  onCopyClipboard,
  agendaEvents = [],
  shelfItems = [],
  onOpenDrop,
  timerState,
}: NotchSearchProps) {
  const t = useT();
  const inputRef = useRef<HTMLInputElement>(null);
  const [query, setQuery] = useState("");
  const [category, setCategory] = useState<SearchCategory>("all");
  const [apps, setApps] = useState<SearchableApp[]>(cachedApps);
  const [files, setFiles] = useState<SearchableFile[]>([]);
  const [selectedIdx, setSelectedIdx] = useState<number>(0);
  const [copiedId, setCopiedId] = useState<string | null>(null);

  useEffect(() => {
    const setFocus = (enabled: boolean) => invoke("set_window_keyboard_focus", { enabled }).catch(() => {});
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
      invoke<SearchableFile[]>("search_local_files", { query: trimmed, limit: 8 })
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

  const showProductivityDashboard = query.trim().length === 0 && category === "all";
  const topApps = apps.slice(0, 3);
  const topClip = clipboardItems.slice(0, 3);
  const topAgenda = agendaEvents.slice(0, 3);
  const timerSec = timerState?.seconds ?? 1500;
  const timerTotal = Math.max(1, timerState?.totalSeconds ?? 1500);
  const timerPct = Math.min(1, Math.max(0, timerSec / timerTotal));
  const ringRadius = 24;
  const ringCircumference = 2 * Math.PI * ringRadius;
  const ringOffset = ringCircumference * (1 - timerPct);

  return (
    <div className="ns-panel ns-panel--desktop dfr-spotlight" onClick={(e) => e.stopPropagation()}>
      <form
        className="ns-form dfr-spotlight-bar"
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
        <Search size={14} className="ns-icon" />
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
        <span className="dfr-kbd-badge">Alt + Space</span>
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

      {showProductivityDashboard ? (
        <div className="dfr-prod-grid">
          <div className="dfr-prod-col">
            <div className="dfr-prod-card">
              <div className="dfr-prod-head">Applications</div>
              <div className="dfr-prod-list">
                {topApps.length > 0 ? (
                  topApps.map((app) => (
                    <button
                      key={app.path}
                      type="button"
                      className="dfr-prod-item"
                      onClick={() => {
                        void invoke("open_app", { appName: app.path }).catch(() => {});
                        onClose?.();
                      }}
                    >
                      <AppWindow size={13} className="dfr-prod-ico" />
                      <span className="dfr-prod-item-text">
                        <strong>{app.name}</strong>
                        <small>{app.executable}</small>
                      </span>
                    </button>
                  ))
                ) : (
                  <div className="dfr-prod-empty">Type to search installed apps</div>
                )}
              </div>
            </div>

            <div className="dfr-prod-card">
              <div className="dfr-prod-head">Clipboard History</div>
              <div className="dfr-prod-list">
                {topClip.length > 0 ? (
                  topClip.map((clip) => (
                    <div key={clip.id} className="dfr-clip-row">
                      <span className="dfr-clip-text">{clip.text}</span>
                      <button
                        type="button"
                        className="dfr-copy-btn"
                        onClick={() => {
                          onCopyClipboard?.(clip);
                          setCopiedId(clip.id);
                          window.setTimeout(() => setCopiedId((cur) => (cur === clip.id ? null : cur)), 1400);
                        }}
                      >
                        {copiedId === clip.id ? <Check size={10} /> : <Copy size={10} />}
                        <span>{copiedId === clip.id ? "Copied" : "Copy"}</span>
                      </button>
                    </div>
                  ))
                ) : (
                  <div className="dfr-prod-empty">Recent clipboard items appear here</div>
                )}
              </div>
            </div>
          </div>

          <div className="dfr-prod-col">
            <div className="dfr-prod-card">
              <div className="dfr-prod-head"><Calendar size={11} /> Today&apos;s Agenda</div>
              <div className="dfr-prod-list">
                {topAgenda.length > 0 ? (
                  topAgenda.map((ev) => (
                    <div key={ev.id} className="dfr-agenda-row">
                      <span className="dfr-agenda-dot" aria-hidden="true" />
                      <span className="dfr-prod-item-text">
                        <strong>{ev.timeLabel} — {ev.title}</strong>
                        {ev.location && <small>{ev.location}</small>}
                      </span>
                    </div>
                  ))
                ) : (
                  <div className="dfr-prod-empty">No remaining events today</div>
                )}
              </div>
            </div>

            <div className="dfr-prod-card dfr-timer-card">
              <div className="dfr-prod-head"><Clock size={11} /> Focus Timer</div>
              <div className="dfr-timer-body">
                <svg className="dfr-timer-ring" width="60" height="60" viewBox="0 0 60 60" aria-hidden="true">
                  <circle cx="30" cy="30" r={ringRadius} className="dfr-timer-track" />
                  <circle
                    cx="30"
                    cy="30"
                    r={ringRadius}
                    className="dfr-timer-fill"
                    strokeDasharray={ringCircumference}
                    strokeDashoffset={ringOffset}
                  />
                </svg>
                <div className="dfr-timer-meta">
                  <strong className="dfr-timer-clock">{fmtClockShort(timerSec)}</strong>
                  <div className="dfr-timer-actions">
                    <button
                      type="button"
                      className="dfr-timer-btn"
                      onClick={() => timerState?.onToggle()}
                      disabled={!timerState}
                    >
                      {timerState?.running ? <Pause size={10} /> : <Play size={10} />}
                      <span>{timerState?.running ? "Pause" : "Start"}</span>
                    </button>
                    <button
                      type="button"
                      className="dfr-timer-btn"
                      onClick={() => timerState?.onReset()}
                      disabled={!timerState}
                    >
                      <RotateCcw size={10} />
                      <span>Reset</span>
                    </button>
                  </div>
                </div>
              </div>
            </div>
          </div>

          <div className="dfr-shelf-strip">
            <div className="dfr-shelf-info">
              <FolderUp size={12} />
              <span>
                {shelfItems.length > 0
                  ? `File Shelf · ${shelfItems.map((s) => s.name).slice(0, 3).join(", ")}`
                  : "File Shelf · Stage files for quick sharing or NekoDrop"}
              </span>
            </div>
            <button
              type="button"
              className="dfr-nekodrop-all"
              onClick={() => onOpenDrop?.()}
            >
              NekoDrop All
            </button>
          </div>
        </div>
      ) : (
        results.length > 0 && (
          <div className="ns-results" role="listbox" aria-label={t("panel.search")}>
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
                <span className="ns-result-badge">{t(`search.cat.${item.category}`)}</span>
              </button>
            ))}
          </div>
        )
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
