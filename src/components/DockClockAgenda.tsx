import { invoke } from "@tauri-apps/api/core";
import { AnimatePresence, motion } from "framer-motion";
import {
  Calendar as CalendarIcon,
  ChevronLeft,
  ChevronRight,
  ExternalLink,
  Pause,
  Play,
  RotateCcw,
  Timer,
} from "lucide-react";
import { useCallback, useEffect, useMemo, useRef, useState } from "react";
import {
  type AgendaEventLike,
  buildMonthGrid,
  eventDateKey,
  filterEventsForDate,
  formatCountdown,
  toDateKey,
} from "../dockClockUtils";
import { setVisibleInterval } from "../hooks/visibleInterval";
import { useT } from "../i18n";
import { PANEL_EXIT, PANEL_SPRING } from "../motion";

interface DockClockAgendaProps {
  isFullscreen: boolean;
  popupBottom?: number;
  popoverRef?: React.RefObject<HTMLDivElement | null>;
  onOpenChange?: (open: boolean) => void;
}

const TIMER_PRESETS_MIN = [5, 10, 15, 25];

export function DockClockAgenda({
  isFullscreen,
  popoverRef,
  onOpenChange,
}: DockClockAgendaProps) {
  const t = useT();
  const [open, setOpen] = useState(false);
  const [now, setNow] = useState(() => new Date());
  const [use24h] = useState(
    () => localStorage.getItem("nectar-clock-24h") === "true",
  );
  const [showSeconds] = useState(
    () => localStorage.getItem("nectar-clock-seconds") === "true",
  );
  const [viewDate, setViewDate] = useState(() => new Date());
  const [selectedDateKey, setSelectedDateKey] = useState(() =>
    toDateKey(new Date()),
  );
  const [events, setEvents] = useState<AgendaEventLike[]>([]);
  const [loadingEvents, setLoadingEvents] = useState(false);

  // Lightweight in-memory countdown timer (only ticks when running).
  const [timerTotalSec, setTimerTotalSec] = useState<number>(0);
  const [timerRemainingSec, setTimerRemainingSec] = useState<number>(0);
  const [timerRunning, setTimerRunning] = useState<boolean>(false);
  const [timerDone, setTimerDone] = useState<boolean>(false);
  const [customMinutes, setCustomMinutes] = useState<string>("20");
  const rootRef = useRef<HTMLDivElement>(null);
  const deadlineRef = useRef<number | null>(null);

  const setOpenState = useCallback(
    (next: boolean) => {
      setOpen(next);
      onOpenChange?.(next);
    },
    [onOpenChange],
  );

  // Auto-dismiss on fullscreen so games/videos are never obstructed.
  useEffect(() => {
    if (isFullscreen && open) {
      setOpenState(false);
    }
  }, [isFullscreen, open, setOpenState]);

  // Close on Escape or outside click.
  useEffect(() => {
    if (!open) return;
    const onKey = (e: KeyboardEvent) => {
      if (e.key === "Escape") setOpenState(false);
    };
    const onPointerDown = (e: MouseEvent) => {
      if (rootRef.current && !rootRef.current.contains(e.target as Node)) {
        setOpenState(false);
      }
    };
    window.addEventListener("keydown", onKey);
    window.addEventListener("mousedown", onPointerDown);
    return () => {
      window.removeEventListener("keydown", onKey);
      window.removeEventListener("mousedown", onPointerDown);
    };
  }, [open, setOpenState]);

  // Low-overhead clock tick: 1s only when seconds or timer active; otherwise 15s visible check.
  useEffect(() => {
    const period = showSeconds || timerRunning ? 1000 : 15_000;
    const tick = () => {
      setNow(new Date());
      const deadline = deadlineRef.current;
      if (timerRunning && deadline !== null) {
        const remaining = Math.max(
          0,
          Math.ceil((deadline - Date.now()) / 1000),
        );
        setTimerRemainingSec(remaining);
        if (remaining === 0) {
          deadlineRef.current = null;
          setTimerRunning(false);
          setTimerDone(true);
        }
      }
    };
    const id = setVisibleInterval(tick, period);
    document.addEventListener("visibilitychange", tick);
    tick();
    return () => {
      window.clearInterval(id);
      document.removeEventListener("visibilitychange", tick);
    };
  }, [showSeconds, timerRunning]);

  // On-demand agenda fetch from Nectar's existing calendar cache when opened (zero idle polling).
  useEffect(() => {
    if (!open) return;
    let cancelled = false;
    setLoadingEvents(true);
    invoke<{ events?: AgendaEventLike[] } | AgendaEventLike[]>(
      "caldav_get_cache",
    )
      .then((res) => {
        if (cancelled) return;
        const list = Array.isArray(res)
          ? res
          : Array.isArray(res?.events)
            ? res.events
            : [];
        setEvents(list.slice(0, 200));
      })
      .catch(() => {
        if (!cancelled) setEvents([]);
      })
      .finally(() => {
        if (!cancelled) setLoadingEvents(false);
      });
    return () => {
      cancelled = true;
    };
  }, [open]);

  const monthCells = useMemo(
    () => buildMonthGrid(viewDate.getFullYear(), viewDate.getMonth(), 0, now),
    [viewDate, now],
  );

  const eventDateSet = useMemo(() => {
    const set = new Set<string>();
    for (const ev of events) {
      const k = eventDateKey(ev);
      if (k) set.add(k);
    }
    return set;
  }, [events]);

  const dayEvents = useMemo(
    () => filterEventsForDate(events, selectedDateKey).slice(0, 6),
    [events, selectedDateKey],
  );

  const timeStr = useMemo(() => {
    return now.toLocaleTimeString([], {
      hour: "numeric",
      minute: "2-digit",
      ...(showSeconds ? { second: "2-digit" } : {}),
      hour12: !use24h,
    });
  }, [now, use24h, showSeconds]);

  const dateStr = useMemo(() => {
    return now.toLocaleDateString([], {
      weekday: "short",
      month: "short",
      day: "numeric",
    });
  }, [now]);

  const monthLabel = useMemo(() => {
    return viewDate.toLocaleDateString([], { month: "long", year: "numeric" });
  }, [viewDate]);

  const startTimerMinutes = (minutes: number) => {
    const clamped = Math.max(1, Math.min(240, Math.round(minutes)));
    const sec = clamped * 60;
    deadlineRef.current = Date.now() + sec * 1000;
    setTimerTotalSec(sec);
    setTimerRemainingSec(sec);
    setTimerDone(false);
    setTimerRunning(true);
  };

  const timerProgress =
    timerTotalSec > 0
      ? Math.max(0, Math.min(1, timerRemainingSec / timerTotalSec))
      : 0;

  return (
    <div ref={rootRef} className="dock-clock-root">
      <button
        type="button"
        className={`dock-clock-pill${open ? " dock-clock-pill--open" : ""}${timerDone ? " dock-clock-pill--done" : ""}`}
        onClick={(e) => {
          e.stopPropagation();
          setOpenState(!open);
        }}
        aria-expanded={open}
        aria-label={`${timeStr} ${dateStr}`}
        title={t("dock.clockTooltip")}
      >
        <span className="dock-clock-time">{timeStr}</span>
        <span className="dock-clock-date">{dateStr}</span>
        {(timerRunning || timerRemainingSec > 0 || timerDone) && (
          <span className="dock-clock-timer-chip">
            <Timer size={10} />
            <span>
              {timerDone
                ? t("dock.timerDone")
                : formatCountdown(timerRemainingSec)}
            </span>
          </span>
        )}
      </button>

      <AnimatePresence>
        {open && (
          <motion.div
            ref={popoverRef}
            className="dock-agenda-popover liquid-glass-panel"
            initial={{ opacity: 0, y: 10, scale: 0.96 }}
            animate={{ opacity: 1, y: 0, scale: 1 }}
            exit={{ opacity: 0, y: 8, scale: 0.97, transition: PANEL_EXIT }}
            transition={PANEL_SPRING}
            onClick={(e) => e.stopPropagation()}
            role="dialog"
            aria-label={t("dock.agendaTitle")}
          >
            <div className="dock-agenda-header">
              <div className="dock-agenda-month-nav">
                <button
                  type="button"
                  className="dock-agenda-icon-btn"
                  onClick={() =>
                    setViewDate(
                      (d) => new Date(d.getFullYear(), d.getMonth() - 1, 1),
                    )
                  }
                  aria-label={t("dock.prevMonth")}
                >
                  <ChevronLeft size={14} />
                </button>
                <span className="dock-agenda-month">{monthLabel}</span>
                <button
                  type="button"
                  className="dock-agenda-icon-btn"
                  onClick={() =>
                    setViewDate(
                      (d) => new Date(d.getFullYear(), d.getMonth() + 1, 1),
                    )
                  }
                  aria-label={t("dock.nextMonth")}
                >
                  <ChevronRight size={14} />
                </button>
              </div>
              <div className="dock-agenda-header-actions">
                <button
                  type="button"
                  className="dock-agenda-mini-btn"
                  onClick={() => {
                    const today = new Date();
                    setViewDate(today);
                    setSelectedDateKey(toDateKey(today));
                  }}
                >
                  {t("dock.today")}
                </button>
                <button
                  type="button"
                  className="dock-agenda-icon-btn"
                  onClick={() => {
                    void invoke("open_calendar_window").catch(() => {});
                    setOpenState(false);
                  }}
                  title={t("dockmenu.openCalendar")}
                  aria-label={t("dockmenu.openCalendar")}
                >
                  <ExternalLink size={12} />
                </button>
              </div>
            </div>

            <div className="dock-agenda-weekdays">
              {[
                { id: "sun", label: "S" },
                { id: "mon", label: "M" },
                { id: "tue", label: "T" },
                { id: "wed", label: "W" },
                { id: "thu", label: "T" },
                { id: "fri", label: "F" },
                { id: "sat", label: "S" },
              ].map((w) => (
                <span key={w.id} className="dock-agenda-weekday">
                  {w.label}
                </span>
              ))}
            </div>

            <div className="dock-agenda-grid">
              {monthCells.map((cell) => {
                const isSelected = cell.dateKey === selectedDateKey;
                const hasEvents = eventDateSet.has(cell.dateKey);
                return (
                  <button
                    key={cell.dateKey}
                    type="button"
                    className={`dock-agenda-day${cell.inMonth ? "" : " dock-agenda-day--muted"}${cell.isToday ? " dock-agenda-day--today" : ""}${isSelected ? " dock-agenda-day--selected" : ""}`}
                    onClick={() => setSelectedDateKey(cell.dateKey)}
                  >
                    <span>{cell.day}</span>
                    {hasEvents && <span className="dock-agenda-dot" />}
                  </button>
                );
              })}
            </div>

            <div className="dock-agenda-section">
              <div className="dock-agenda-section-title">
                <CalendarIcon size={12} />
                <span>{t("dock.upcomingEvents")}</span>
              </div>
              {loadingEvents ? (
                <div className="dock-agenda-empty">
                  {t("dock.loadingEvents")}
                </div>
              ) : dayEvents.length === 0 ? (
                <div className="dock-agenda-empty">
                  {t("dock.noEventsForDay")}
                </div>
              ) : (
                <div className="dock-agenda-list">
                  {dayEvents.map((ev, idx) => {
                    const startLabel =
                      ev.all_day || ev.allDay
                        ? t("dock.allDay")
                        : ev.start
                          ? new Date(ev.start).toLocaleTimeString([], {
                              hour: "numeric",
                              minute: "2-digit",
                              hour12: !use24h,
                            })
                          : "";
                    return (
                      <div
                        key={ev.id ?? `${ev.start}-${idx}`}
                        className="dock-agenda-event"
                      >
                        <span
                          className="dock-agenda-event-bar"
                          style={{
                            background:
                              ev.color || "var(--nectar-accent, #a78bfa)",
                          }}
                        />
                        <span className="dock-agenda-event-title">
                          {ev.title || ev.summary || t("dock.untitledEvent")}
                        </span>
                        <span className="dock-agenda-event-time">
                          {startLabel}
                        </span>
                      </div>
                    );
                  })}
                </div>
              )}
            </div>

            <div className="dock-agenda-section dock-agenda-timer">
              <div className="dock-agenda-section-title">
                <Timer size={12} />
                <span>{t("dock.timers")}</span>
                {timerTotalSec > 0 && (
                  <span className="dock-timer-readout">
                    {timerDone
                      ? t("dock.timerDone")
                      : formatCountdown(timerRemainingSec)}
                  </span>
                )}
              </div>

              {timerTotalSec > 0 && (
                <div className="dock-timer-bar-track">
                  <div
                    className="dock-timer-bar-fill"
                    style={{ width: `${Math.round(timerProgress * 100)}%` }}
                  />
                </div>
              )}

              <div className="dock-timer-presets">
                {TIMER_PRESETS_MIN.map((m) => (
                  <button
                    key={m}
                    type="button"
                    className="dock-timer-chip"
                    onClick={() => startTimerMinutes(m)}
                  >
                    {m}m
                  </button>
                ))}
                <form
                  className="dock-timer-custom"
                  onSubmit={(e) => {
                    e.preventDefault();
                    const parsed = Number(customMinutes);
                    if (Number.isFinite(parsed) && parsed > 0) {
                      startTimerMinutes(parsed);
                    }
                  }}
                >
                  <input
                    type="number"
                    min={1}
                    max={240}
                    value={customMinutes}
                    onChange={(e) => setCustomMinutes(e.target.value)}
                    className="dock-timer-input"
                    aria-label={t("dock.customMinutes")}
                  />
                  <button type="submit" className="dock-timer-chip">
                    {t("dock.startTimer")}
                  </button>
                </form>
              </div>

              {timerTotalSec > 0 && (
                <div className="dock-timer-controls">
                  <button
                    type="button"
                    className="dock-agenda-mini-btn"
                    onClick={() => {
                      if (timerRunning) {
                        const remaining = Math.max(
                          0,
                          Math.ceil(
                            ((deadlineRef.current ?? Date.now()) - Date.now()) /
                              1000,
                          ),
                        );
                        deadlineRef.current = null;
                        setTimerRemainingSec(remaining);
                        setTimerRunning(false);
                        setTimerDone(remaining === 0);
                      } else {
                        const remaining = timerDone
                          ? timerTotalSec
                          : timerRemainingSec;
                        deadlineRef.current = Date.now() + remaining * 1000;
                        setTimerRemainingSec(remaining);
                        setTimerDone(false);
                        setTimerRunning(true);
                      }
                    }}
                  >
                    {timerRunning ? <Pause size={11} /> : <Play size={11} />}
                    <span>
                      {timerRunning
                        ? t("dock.pauseTimer")
                        : t("dock.resumeTimer")}
                    </span>
                  </button>
                  <button
                    type="button"
                    className="dock-agenda-mini-btn"
                    onClick={() => {
                      deadlineRef.current = null;
                      setTimerRunning(false);
                      setTimerRemainingSec(0);
                      setTimerTotalSec(0);
                      setTimerDone(false);
                    }}
                  >
                    <RotateCcw size={11} />
                    <span>{t("dock.resetTimer")}</span>
                  </button>
                </div>
              )}
            </div>
          </motion.div>
        )}
      </AnimatePresence>
    </div>
  );
}
