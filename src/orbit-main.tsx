import { invoke } from "@tauri-apps/api/core";
import { AnimatePresence, MotionConfig, motion } from "framer-motion";
import {
  ChevronLeft,
  ChevronRight,
  LayoutGrid,
  Monitor,
  X,
} from "lucide-react";
import { useCallback, useEffect, useRef, useState } from "react";
import { createRoot } from "react-dom/client";
import { initTheme } from "./theme";
import "./orbit.css";

type Entry = {
  hwnd: number;
  name: string;
  title: string;
  path: string;
  icon: string | null;
  focused_at: number;
  current: boolean;
};
const PAGE_SIZE = 8;
const wrap = (n: number, total: number) =>
  total > 0 ? ((n % total) + total) % total : 0;
function Orbit() {
  const [items, setItems] = useState<Entry[]>([]);
  const [selected, setSelected] = useState(0);
  const [icons, setIcons] = useState<Record<number, string>>({});
  const [preview, setPreview] = useState<{ hwnd: number; src: string } | null>(
    null,
  );
  const [error, setError] = useState("");
  const [ready, setReady] = useState(false);
  const [list, setList] = useState(false);
  const busy = useRef(false);
  const closing = useRef(false);
  const openAt = useRef(0);
  const selection = items[selected];
  const page = Math.floor(selected / PAGE_SIZE);
  const visible = items.slice(page * PAGE_SIZE, (page + 1) * PAGE_SIZE);
  const pageCount = Math.max(1, Math.ceil(items.length / PAGE_SIZE));
  const close = useCallback(() => {
    if (closing.current || busy.current) return;
    closing.current = true;
    void invoke("orbit_close").catch(() => {
      closing.current = false;
    });
  }, []);
  const activate = useCallback(async (item: Entry | undefined) => {
    if (!item || busy.current || closing.current) return;
    busy.current = true;
    try {
      await invoke("orbit_select", { hwnd: item.hwnd });
    } catch {
      setError("That window is no longer available. Choose another.");
      busy.current = false;
    }
  }, []);
  useEffect(() => initTheme(), []);
  useEffect(() => {
    let alive = true;
    void invoke<Entry[]>("orbit_entries")
      .then((rows) => {
        if (!alive) return;
        setItems(rows);
        setSelected(rows.length > 1 && rows[0].current ? 1 : 0);
      })
      .catch(() => {
        if (alive) setError("Could not enumerate windows.");
      })
      .finally(() => {
        if (!alive) return;
        setReady(true);
        requestAnimationFrame(() =>
          requestAnimationFrame(() => {
            if (alive) {
              openAt.current = Date.now();
              void invoke("orbit_ready").catch(() => close());
            }
          }),
        );
      });
    return () => {
      alive = false;
    };
  }, [close]);
  useEffect(() => {
    let alive = true;
    // Only fetch icons for the currently visible page. Existing native icon cache is shared.
    for (const item of items.slice(page * PAGE_SIZE, (page + 1) * PAGE_SIZE)) {
      if (item.icon) continue;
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
  }, [items, page]);
  useEffect(() => {
    let alive = true;
    if (selection)
      void invoke<string | null>("orbit_preview", { hwnd: selection.hwnd })
        .then((src) => {
          if (alive) setPreview(src ? { hwnd: selection.hwnd, src } : null);
        })
        .catch(() => {
          if (alive) setPreview(null);
        });
    return () => {
      alive = false;
    };
  }, [selection]);
  useEffect(() => {
    const key = (e: KeyboardEvent) => {
      if (e.key === "Escape") {
        e.preventDefault();
        close();
        return;
      }
      if (e.key === "Enter") {
        e.preventDefault();
        void activate(selection);
        return;
      }
      if (
        ["Tab", "ArrowRight", "ArrowDown", "ArrowLeft", "ArrowUp"].includes(
          e.key,
        )
      ) {
        e.preventDefault();
        const delta =
          (e.shiftKey && e.key === "Tab") ||
          e.key === "ArrowLeft" ||
          e.key === "ArrowUp"
            ? -1
            : 1;
        setSelected((i) => wrap(i + delta, items.length));
      }
      if (e.key === "Home") {
        e.preventDefault();
        setSelected(0);
      }
      if (e.key === "End") {
        e.preventDefault();
        setSelected(Math.max(0, items.length - 1));
      }
    };
    const blur = () => {
      if (ready && openAt.current && Date.now() - openAt.current > 350) close();
    };
    window.addEventListener("keydown", key);
    window.addEventListener("blur", blur);
    return () => {
      window.removeEventListener("keydown", key);
      window.removeEventListener("blur", blur);
    };
  }, [activate, close, items.length, selection, ready]);
  const iconFor = (entry: Entry, size = 30) => {
    const src = entry.icon || icons[entry.hwnd];
    return src ? (
      <img src={src} width={size} height={size} alt="" draggable={false} />
    ) : (
      <Monitor size={size * 0.7} aria-hidden="true" />
    );
  };
  return (
    <MotionConfig reducedMotion="user">
      <motion.main
        className="orbit"
        initial={{ opacity: 0, scale: 0.96 }}
        animate={{ opacity: 1, scale: 1 }}
        transition={{ type: "spring", stiffness: 360, damping: 32 }}
        onWheel={(e) => {
          if (Math.abs(e.deltaY) > 0)
            setSelected((i) => wrap(i + (e.deltaY > 0 ? 1 : -1), items.length));
        }}
      >
        <header className="orbit-header">
          <span>
            Nectar <strong>Orbit</strong>
          </span>
          <div>
            <button
              type="button"
              title="Change layout"
              aria-label="Change layout"
              aria-pressed={list}
              onClick={() => setList((v) => !v)}
            >
              <LayoutGrid size={17} />
            </button>
            <button
              type="button"
              title="Close"
              aria-label="Close"
              onClick={close}
            >
              <X size={18} />
            </button>
          </div>
        </header>
        {!items.length ? (
          <div className="orbit-empty">
            <Monitor size={38} />
            <strong>{error || "No open windows"}</strong>
            <button type="button" onClick={close}>
              Close
            </button>
          </div>
        ) : list ? (
          <div className="orbit-list" role="listbox" aria-label="Open windows">
            {items.map((item, i) => (
              <button
                type="button"
                key={item.hwnd}
                role="option"
                aria-selected={i === selected}
                onMouseEnter={() => setSelected(i)}
                onClick={() => void activate(item)}
              >
                {iconFor(item, 28)}
                <span>
                  <strong>{item.name}</strong>
                  <small>{item.title}</small>
                </span>
              </button>
            ))}
          </div>
        ) : (
          <fieldset
            className="orbit-wheel"
            aria-label="Open windows"
            style={{ border: 0, margin: 0, padding: 0 }}
          >
            <div className="orbit-rim" />
            {visible.map((item, i) => {
              const index = page * PAGE_SIZE + i;
              const angle = (i * 2 * Math.PI) / visible.length - Math.PI / 2;
              const x = 50 + 38 * Math.cos(angle),
                y = 50 + 38 * Math.sin(angle);
              return (
                <button
                  type="button"
                  key={item.hwnd}
                  className={
                    "orbit-node" + (selected === index ? " selected" : "")
                  }
                  style={{ left: x + "%", top: y + "%" }}
                  aria-label={item.title || item.name}
                  aria-pressed={selected === index}
                  title={item.title}
                  onMouseEnter={() => setSelected(index)}
                  onFocus={() => setSelected(index)}
                  onClick={() => void activate(item)}
                >
                  {iconFor(item, 36)}
                </button>
              );
            })}
            <button
              type="button"
              className="orbit-center"
              onClick={() => void activate(selection)}
              aria-label={
                selection ? "Switch to " + selection.title : "Switch window"
              }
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
                  {selection && preview?.hwnd === selection.hwnd ? (
                    <img className="orbit-thumbnail" src={preview.src} alt="" />
                  ) : (
                    selection && (
                      <div className="orbit-hero-icon">
                        {iconFor(selection, 65)}
                      </div>
                    )
                  )}
                </motion.div>
              </AnimatePresence>
              <strong>{selection?.name}</strong>
              <small>{selection?.title}</small>
            </button>
          </fieldset>
        )}
        <footer className="orbit-footer">
          <div className="orbit-pages">
            <button
              type="button"
              aria-label="Previous page"
              disabled={pageCount < 2}
              onClick={() => setSelected(wrap(page - 1, pageCount) * PAGE_SIZE)}
            >
              <ChevronLeft size={16} />
            </button>
            <span>
              {page + 1} / {pageCount}
            </span>
            <button
              type="button"
              aria-label="Next page"
              disabled={pageCount < 2}
              onClick={() => setSelected(wrap(page + 1, pageCount) * PAGE_SIZE)}
            >
              <ChevronRight size={16} />
            </button>
          </div>
          <span>Tab / arrows · Enter · Esc</span>
          <span>{items.length} windows</span>
        </footer>
        {error && items.length > 0 && (
          <div role="status" className="orbit-error">
            {error}
          </div>
        )}
      </motion.main>
    </MotionConfig>
  );
}
createRoot(document.getElementById("root")!).render(<Orbit />);
