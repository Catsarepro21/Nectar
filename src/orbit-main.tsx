import { useEffect, useState, useRef, useCallback, useMemo } from "react";
import { createRoot } from "react-dom/client";
import { motion, MotionConfig, AnimatePresence } from "framer-motion";
import { invoke } from "@tauri-apps/api/core";
import { listen } from "@tauri-apps/api/event";
import { ChevronLeft, ChevronRight, X, LayoutGrid, List, Monitor, Search, Minus, Power } from "lucide-react";
import { initTheme } from "./theme";
import "./orbit.css";

export type OrbitEntry = {
  hwnd: number;
  name: string;
  title: string;
  path: string;
  icon: string | null;
  focused_at: number;
  current: boolean;
  monitor_id: string;
};

type OrbitSnapshot = {
  entries: OrbitEntry[];
  active_monitor_id: string;
  default_layout: string;
  default_scope: string;
};

type DisplayScope = "current" | "all";
type WindowAction = "minimize" | "close" | "quit";

export const PAGE_SIZE = 8;
const wrap = (n: number, total: number) => (total > 0 ? ((n % total) + total) % total : 0);

export function filterOrbitEntries(
  entries: OrbitEntry[],
  scope: DisplayScope,
  activeMonitorId: string,
  query: string
): OrbitEntry[] {
  const scoped =
    scope === "current" && activeMonitorId
      ? entries.filter((item) => item.monitor_id === activeMonitorId)
      : entries;
  const q = query.trim().toLowerCase();
  if (!q) return scoped;
  return scoped.filter(
    (item) =>
      item.name.toLowerCase().includes(q) ||
      item.title.toLowerCase().includes(q)
  );
}

export function resolveDigitShortcut(
  key: string,
  code: string,
  altKey: boolean,
  ctrlKey: boolean,
  metaKey: boolean,
  shiftKey: boolean,
  query: string
): number | null {
  if (ctrlKey || metaKey) return null;
  let digit: number | null = null;
  if (/^[1-8]$/.test(key)) {
    digit = Number(key);
  } else if (/^Digit[1-8]$/.test(code)) {
    digit = Number(code.slice(5));
  }
  if (digit === null) return null;
  const trimmed = query.length > 0;
  if (!trimmed && !shiftKey) return digit - 1;
  if (trimmed && altKey) return digit - 1;
  return null;
}

function Orbit() {
  const [items, setItems] = useState<OrbitEntry[]>([]);
  const [activeMonitorId, setActiveMonitorId] = useState("");
  const [scope, setScope] = useState<DisplayScope>("all");
  const [query, setQuery] = useState("");
  const [selected, setSelected] = useState(0);
  const [icons, setIcons] = useState<Record<number, string>>({});
  const [previews, setPreviews] = useState<Record<number, string>>({});
  const [error, setError] = useState("");
  const [ready, setReady] = useState(false);
  const [list, setList] = useState(false);
  const busy = useRef(false);
  const closing = useRef(false);
  const openAt = useRef(0);
  const searchInputRef = useRef<HTMLInputElement>(null);

  const filtered = useMemo(
    () => filterOrbitEntries(items, scope, activeMonitorId, query),
    [items, scope, activeMonitorId, query]
  );
  const safeSelected = filtered.length > 0 ? Math.min(selected, filtered.length - 1) : 0;
  const selection = filtered[safeSelected];
  const page = Math.floor(safeSelected / PAGE_SIZE);
  const visible = filtered.slice(page * PAGE_SIZE, (page + 1) * PAGE_SIZE);
  const pageCount = Math.max(1, Math.ceil(filtered.length / PAGE_SIZE));

  const close = useCallback(() => {
    if (closing.current || busy.current) return;
    closing.current = true;
    setPreviews({});
    void invoke("orbit_close").catch(() => {
      closing.current = false;
    });
  }, []);

  const activate = useCallback(async (item: OrbitEntry | undefined) => {
    if (!item || busy.current || closing.current) return;
    busy.current = true;
    try {
      setPreviews({});
      await invoke("orbit_select", { hwnd: item.hwnd });
    } catch {
      setError("That window is no longer available. Choose another.");
      busy.current = false;
    }
  }, []);

  const loadSnapshot = useCallback(
    async (applyDefaults: boolean, signalReady: boolean) => {
      try {
        const raw = await invoke<OrbitSnapshot | OrbitEntry[]>("orbit_entries");
        const snapshot: OrbitSnapshot = Array.isArray(raw)
          ? { entries: raw, active_monitor_id: "", default_layout: "radial", default_scope: "all" }
          : raw;
        setItems(snapshot.entries);
        setActiveMonitorId(snapshot.active_monitor_id || "");
        if (applyDefaults) {
          setList(snapshot.default_layout === "list");
          const nextScope: DisplayScope = snapshot.default_scope === "current" ? "current" : "all";
          setScope(nextScope);
          setQuery("");
          const initialFiltered = filterOrbitEntries(
            snapshot.entries,
            nextScope,
            snapshot.active_monitor_id || "",
            ""
          );
          setSelected(initialFiltered.length > 1 && initialFiltered[0].current ? 1 : 0);
        }
        setError("");
      } catch {
        setError("Could not enumerate windows.");
      } finally {
        if (signalReady) {
          busy.current = false;
          closing.current = false;
          setReady(true);
          requestAnimationFrame(() =>
            requestAnimationFrame(() => {
              openAt.current = Date.now();
              void invoke("orbit_ready").catch(() => close());
            })
          );
        }
      }
    },
    [close]
  );

  const performAction = useCallback(
    async (action: WindowAction, item: OrbitEntry | undefined) => {
      if (!item || busy.current || closing.current) return;
      const command =
        action === "minimize"
          ? "orbit_minimize_window"
          : action === "close"
            ? "orbit_close_window"
            : "orbit_quit_window";
      try {
        await invoke(command, { hwnd: item.hwnd });
        setError("");
        if (action === "close" || action === "quit") {
          setItems((prev) => prev.filter((entry) => entry.hwnd !== item.hwnd));
          setPreviews((prev) => {
            if (!(item.hwnd in prev)) return prev;
            const next = { ...prev };
            delete next[item.hwnd];
            return next;
          });
          window.setTimeout(() => {
            void loadSnapshot(false, false);
          }, 140);
        } else {
          void loadSnapshot(false, false);
        }
      } catch {
        setError("That window is no longer available.");
        void loadSnapshot(false, false);
      }
    },
    [loadSnapshot]
  );

  useEffect(() => initTheme(), []);

  useEffect(() => {
    void loadSnapshot(true, true);
  }, [loadSnapshot]);

  useEffect(() => {
    let unlistenRefresh: (() => void) | undefined;
    let unlistenHidden: (() => void) | undefined;
    let alive = true;

    void listen("orbit-refresh", () => {
      if (!alive) return;
      busy.current = false;
      closing.current = false;
      setReady(false);
      setPreviews({});
      void loadSnapshot(true, true);
    }).then((fn) => {
      if (alive) unlistenRefresh = fn;
      else fn();
    });

    void listen("orbit-hidden", () => {
      if (!alive) return;
      setPreviews({});
      setQuery("");
      setError("");
      busy.current = false;
      closing.current = false;
    }).then((fn) => {
      if (alive) unlistenHidden = fn;
      else fn();
    });

    return () => {
      alive = false;
      unlistenRefresh?.();
      unlistenHidden?.();
    };
  }, [loadSnapshot]);

  useEffect(() => {
    if (selected !== safeSelected) {
      setSelected(safeSelected);
    }
  }, [selected, safeSelected]);

  useEffect(() => {
    let alive = true;
    for (const item of visible) {
      if (item.icon || icons[item.hwnd]) continue;
      void invoke<string | null>("get_app_icon", {
        path: item.path,
        name: item.name,
        hwnd: item.hwnd,
      })
        .then((src) => {
          if (alive && src) setIcons((prev) => ({ ...prev, [item.hwnd]: src }));
        })
        .catch(() => {});
    }
    return () => {
      alive = false;
    };
  }, [visible, icons]);

  // Fetch selected window preview immediately, then pre-warm visible page entries asynchronously.
  useEffect(() => {
    if (!ready) return;
    let alive = true;
    const hwnds: number[] = [];
    if (selection && !previews[selection.hwnd]) {
      hwnds.push(selection.hwnd);
    }
    for (const entry of visible) {
      if (!previews[entry.hwnd] && !hwnds.includes(entry.hwnd)) {
        hwnds.push(entry.hwnd);
      }
    }
    if (!hwnds.length) return;

    void (async () => {
      for (const hwnd of hwnds) {
        if (!alive) break;
        try {
          const src = await invoke<string | null>("orbit_preview", { hwnd });
          if (alive && src) {
            setPreviews((prev) => (prev[hwnd] === src ? prev : { ...prev, [hwnd]: src }));
          }
        } catch {
          // Keep app icon fallback on capture errors.
        }
      }
    })();

    return () => {
      alive = false;
    };
  }, [ready, selection, visible, previews]);

  useEffect(() => {
    const onKeyDown = (e: KeyboardEvent) => {
      const inInput = document.activeElement === searchInputRef.current;

      if (e.key === "Escape") {
        e.preventDefault();
        if (query) {
          setQuery("");
          setSelected(0);
        } else {
          close();
        }
        return;
      }

      if (e.key === "Enter") {
        e.preventDefault();
        void activate(selection);
        return;
      }

      const digitIndex = resolveDigitShortcut(
        e.key,
        e.code,
        e.altKey,
        e.ctrlKey,
        e.metaKey,
        e.shiftKey,
        query
      );
      if (digitIndex !== null) {
        const target = visible[digitIndex];
        if (target) {
          e.preventDefault();
          void activate(target);
        }
        return;
      }

      if (e.altKey && !e.ctrlKey && !e.metaKey) {
        const lower = e.key.toLowerCase();
        if (lower === "m" && selection) {
          e.preventDefault();
          void performAction("minimize", selection);
          return;
        }
        if (lower === "w" && selection) {
          e.preventDefault();
          void performAction("close", selection);
          return;
        }
        if (lower === "q" && selection) {
          e.preventDefault();
          void performAction("quit", selection);
          return;
        }
      }

      if (e.key === "Delete" && !inInput && !query && selection) {
        e.preventDefault();
        void performAction("close", selection);
        return;
      }

      if (["Tab", "ArrowRight", "ArrowDown", "ArrowLeft", "ArrowUp"].includes(e.key)) {
        if (inInput && (e.key === "ArrowLeft" || e.key === "ArrowRight")) {
          return;
        }
        e.preventDefault();
        const delta =
          (e.shiftKey && e.key === "Tab") || e.key === "ArrowLeft" || e.key === "ArrowUp" ? -1 : 1;
        setSelected((i) => wrap(i + delta, filtered.length));
        return;
      }

      if (e.key === "Home" && !inInput) {
        e.preventDefault();
        setSelected(0);
        return;
      }

      if (e.key === "End" && !inInput) {
        e.preventDefault();
        setSelected(Math.max(0, filtered.length - 1));
        return;
      }

      // Type-to-filter without clicking the search input first.
      if (!inInput && !e.ctrlKey && !e.metaKey && !e.altKey) {
        if (e.key === "Backspace" && query.length > 0) {
          e.preventDefault();
          setQuery((prev) => prev.slice(0, -1));
          setSelected(0);
          searchInputRef.current?.focus();
          return;
        }
        if (e.key.length === 1 && !/^\s$/.test(e.key)) {
          e.preventDefault();
          setQuery((prev) => prev + e.key);
          setSelected(0);
          searchInputRef.current?.focus();
        }
      }
    };

    const onBlur = () => {
      if (ready && openAt.current && Date.now() - openAt.current > 350) close();
    };

    window.addEventListener("keydown", onKeyDown);
    window.addEventListener("blur", onBlur);
    return () => {
      window.removeEventListener("keydown", onKeyDown);
      window.removeEventListener("blur", onBlur);
    };
  }, [activate, close, filtered.length, performAction, query, ready, selection, visible]);

  const iconFor = (entry: OrbitEntry, size = 30) => {
    const src = entry.icon || icons[entry.hwnd];
    return src ? (
      <img src={src} width={size} height={size} alt="" draggable={false} />
    ) : (
      <Monitor size={size * 0.72} aria-hidden="true" />
    );
  };

  const selectedPreview = selection ? previews[selection.hwnd] : undefined;
  const showDigitHint = !query ? "1-8" : "Alt+1-8";

  return (
    <MotionConfig reducedMotion="user">
      <motion.main
        className="orbit"
        initial={{ opacity: 0, scale: 0.96 }}
        animate={{ opacity: 1, scale: 1 }}
        transition={{ type: "spring", stiffness: 360, damping: 32 }}
        onWheel={(e) => {
          if (Math.abs(e.deltaY) > 0 && filtered.length > 0) {
            setSelected((i) => wrap(i + (e.deltaY > 0 ? 1 : -1), filtered.length));
          }
        }}
      >
        <header className="orbit-header">
          <span className="orbit-brand">
            Nectar <strong>Orbit</strong>
          </span>

          <div className="orbit-segment" role="group" aria-label="Display filter">
            <button
              type="button"
              className={"orbit-segment-btn" + (scope === "current" ? " active" : "")}
              aria-pressed={scope === "current"}
              onClick={() => {
                setScope("current");
                setSelected(0);
              }}
            >
              Current display
            </button>
            <button
              type="button"
              className={"orbit-segment-btn" + (scope === "all" ? " active" : "")}
              aria-pressed={scope === "all"}
              onClick={() => {
                setScope("all");
                setSelected(0);
              }}
            >
              All displays
            </button>
          </div>

          <div className="orbit-header-actions">
            <button
              type="button"
              title={list ? "Switch to radial view" : "Switch to list view"}
              aria-label="Toggle layout"
              aria-pressed={list}
              onClick={() => setList((v) => !v)}
            >
              {list ? <LayoutGrid size={16} /> : <List size={16} />}
            </button>
            <button type="button" title="Close" aria-label="Close" onClick={close}>
              <X size={17} />
            </button>
          </div>
        </header>

        <div className="orbit-search-wrap">
          <div className="orbit-search">
            <Search size={15} className="orbit-search-icon" aria-hidden="true" />
            <input
              ref={searchInputRef}
              type="text"
              className="orbit-search-input"
              value={query}
              placeholder="Search windows..."
              aria-label="Search open windows"
              onChange={(e) => {
                setQuery(e.target.value);
                setSelected(0);
              }}
            />
            {query ? (
              <button
                type="button"
                className="orbit-search-clear"
                aria-label="Clear search"
                onClick={() => {
                  setQuery("");
                  setSelected(0);
                }}
              >
                <X size={13} />
              </button>
            ) : (
              <span className="orbit-search-hint">Type to filter</span>
            )}
          </div>
        </div>

        {!filtered.length ? (
          <div className="orbit-empty">
            <Monitor size={36} />
            <strong>
              {error
                ? error
                : query
                  ? `No windows matching "${query}"`
                  : scope === "current" && items.length > 0
                    ? "No open windows on this display"
                    : "No open windows"}
            </strong>
            <div className="orbit-empty-actions">
              {query && (
                <button
                  type="button"
                  onClick={() => {
                    setQuery("");
                    setSelected(0);
                  }}
                >
                  Clear search
                </button>
              )}
              {!query && scope === "current" && items.length > 0 && (
                <button
                  type="button"
                  onClick={() => {
                    setScope("all");
                    setSelected(0);
                  }}
                >
                  Show all displays
                </button>
              )}
              <button type="button" onClick={close}>
                Close
              </button>
            </div>
          </div>
        ) : list ? (
          <div className="orbit-list" role="listbox" aria-label="Open windows">
            {filtered.map((item, i) => {
              const isSelected = i === safeSelected;
              const pageOffset = i - page * PAGE_SIZE;
              const badgeNum = pageOffset >= 0 && pageOffset < PAGE_SIZE ? pageOffset + 1 : null;
              return (
                <div
                  key={item.hwnd}
                  role="option"
                  aria-selected={isSelected}
                  className={"orbit-list-row" + (isSelected ? " selected" : "")}
                  onMouseEnter={() => setSelected(i)}
                  onClick={() => void activate(item)}
                >
                  <span
                    className={
                      "orbit-list-badge" +
                      (isSelected ? " active" : "") +
                      (badgeNum === null ? " empty" : "")
                    }
                    aria-hidden="true"
                  >
                    {badgeNum ?? ""}
                  </span>
                  <div className="orbit-list-icon">{iconFor(item, 24)}</div>
                  <div className="orbit-list-meta">
                    <strong>{item.name}</strong>
                    <small>{item.title}</small>
                  </div>
                  <div className="orbit-row-actions">
                    <button
                      type="button"
                      className="orbit-action-btn"
                      title="Minimize (Alt+M)"
                      aria-label={`Minimize ${item.name}`}
                      onClick={(e) => {
                        e.stopPropagation();
                        void performAction("minimize", item);
                      }}
                    >
                      <Minus size={13} />
                    </button>
                    <button
                      type="button"
                      className="orbit-action-btn"
                      title="Close window (Alt+W)"
                      aria-label={`Close ${item.name}`}
                      onClick={(e) => {
                        e.stopPropagation();
                        void performAction("close", item);
                      }}
                    >
                      <X size={13} />
                    </button>
                    <button
                      type="button"
                      className="orbit-action-btn danger"
                      title="Quit application (Alt+Q)"
                      aria-label={`Quit ${item.name}`}
                      onClick={(e) => {
                        e.stopPropagation();
                        void performAction("quit", item);
                      }}
                    >
                      <Power size={13} />
                    </button>
                  </div>
                </div>
              );
            })}
          </div>
        ) : (
          <section className="orbit-stage">
            <div className="orbit-wheel" role="group" aria-label="Open windows">
              <div className="orbit-rim" />
              <div className="orbit-rim-inner" />
              {visible.map((item, i) => {
                const index = page * PAGE_SIZE + i;
                const isSelected = safeSelected === index;
                const angle = (i * 2 * Math.PI) / visible.length - Math.PI / 2;
                const x = 50 + 42.5 * Math.cos(angle);
                const y = 50 + 42.5 * Math.sin(angle);
                return (
                  <button
                    key={item.hwnd}
                    type="button"
                    className={"orbit-node" + (isSelected ? " selected" : "")}
                    style={{ left: x + "%", top: y + "%" }}
                    aria-label={`${i + 1}: ${item.title || item.name}`}
                    aria-pressed={isSelected}
                    title={item.title || item.name}
                    onMouseEnter={() => setSelected(index)}
                    onFocus={() => setSelected(index)}
                    onClick={() => void activate(item)}
                  >
                    {iconFor(item, 30)}
                    <span
                      className={"orbit-badge" + (isSelected ? " active" : "")}
                      aria-hidden="true"
                    >
                      {i + 1}
                    </span>
                  </button>
                );
              })}

              <div className="orbit-center" role="region" aria-label="Selected window">
                <button
                  type="button"
                  className="orbit-center-trigger"
                  onClick={() => void activate(selection)}
                  aria-label={selection ? `Switch to ${selection.title || selection.name}` : "Switch window"}
                >
                  <AnimatePresence mode="wait" initial={false}>
                    <motion.div
                      key={selection?.hwnd}
                      className="orbit-preview"
                      initial={{ opacity: 0, scale: 0.98 }}
                      animate={{ opacity: 1, scale: 1 }}
                      exit={{ opacity: 0 }}
                      transition={{ duration: 0.12 }}
                    >
                      {selection && selectedPreview ? (
                        <img className="orbit-thumbnail" src={selectedPreview} alt="" />
                      ) : (
                        selection && <div className="orbit-hero-icon">{iconFor(selection, 44)}</div>
                      )}
                    </motion.div>
                  </AnimatePresence>
                  <strong>{selection?.name}</strong>
                  <small>{selection?.title}</small>
                </button>

                {selection && (
                  <div className="orbit-center-actions">
                    <button
                      type="button"
                      className="orbit-action-btn"
                      title="Minimize (Alt+M)"
                      aria-label="Minimize window"
                      onClick={(e) => {
                        e.stopPropagation();
                        void performAction("minimize", selection);
                      }}
                    >
                      <Minus size={14} />
                    </button>
                    <button
                      type="button"
                      className="orbit-action-btn"
                      title="Close window (Alt+W)"
                      aria-label="Close window"
                      onClick={(e) => {
                        e.stopPropagation();
                        void performAction("close", selection);
                      }}
                    >
                      <X size={14} />
                    </button>
                    <button
                      type="button"
                      className="orbit-action-btn danger"
                      title="Quit application (Alt+Q)"
                      aria-label="Quit application"
                      onClick={(e) => {
                        e.stopPropagation();
                        void performAction("quit", selection);
                      }}
                    >
                      <Power size={14} />
                    </button>
                  </div>
                )}
              </div>
            </div>
          </section>
        )}

        <footer className="orbit-footer">
          <div className="orbit-pages">
            <button
              type="button"
              aria-label="Previous page"
              disabled={pageCount < 2}
              onClick={() => setSelected(wrap(page - 1, pageCount) * PAGE_SIZE)}
            >
              <ChevronLeft size={15} />
            </button>
            <span className="orbit-page-label">
              {page + 1} / {pageCount}
            </span>
            <button
              type="button"
              aria-label="Next page"
              disabled={pageCount < 2}
              onClick={() => setSelected(wrap(page + 1, pageCount) * PAGE_SIZE)}
            >
              <ChevronRight size={15} />
            </button>
          </div>
          <span className="orbit-hints">Tab / arrows · {showDigitHint} · Enter · Esc</span>
          <span className="orbit-count">
            {filtered.length} {filtered.length === 1 ? "window" : "windows"}
          </span>
        </footer>

        {error && filtered.length > 0 && (
          <div role="status" className="orbit-error">
            {error}
          </div>
        )}
      </motion.main>
    </MotionConfig>
  );
}

const rootEl = document.getElementById("root");
if (rootEl) {
  createRoot(rootEl).render(<Orbit />);
}
