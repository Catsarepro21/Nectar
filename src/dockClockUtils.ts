export interface CalendarDayCell {
  dateKey: string; // YYYY-MM-DD
  day: number;
  inMonth: boolean;
  isToday: boolean;
}

export interface AgendaEventLike {
  id?: string;
  title?: string;
  summary?: string;
  start?: string;
  end?: string;
  all_day?: boolean;
  allDay?: boolean;
  color?: string;
  calendar?: string;
}

export function toDateKey(d: Date): string {
  const y = d.getFullYear();
  const m = String(d.getMonth() + 1).padStart(2, "0");
  const day = String(d.getDate()).padStart(2, "0");
  return `${y}-${m}-${day}`;
}

/**
 * Builds a 42-cell (6x7) calendar month grid starting on `weekStartDay` (0 = Sunday, 1 = Monday).
 */
export function buildMonthGrid(
  year: number,
  monthZeroBased: number,
  weekStartDay: number = 0,
  today: Date = new Date(),
): CalendarDayCell[] {
  const firstOfMonth = new Date(year, monthZeroBased, 1);
  const firstDow = firstOfMonth.getDay();
  const offset = (firstDow - weekStartDay + 7) % 7;
  const startDate = new Date(year, monthZeroBased, 1 - offset);
  const todayKey = toDateKey(today);

  const cells: CalendarDayCell[] = [];
  for (let i = 0; i < 42; i++) {
    const cur = new Date(
      startDate.getFullYear(),
      startDate.getMonth(),
      startDate.getDate() + i,
    );
    const key = toDateKey(cur);
    cells.push({
      dateKey: key,
      day: cur.getDate(),
      inMonth: cur.getMonth() === monthZeroBased && cur.getFullYear() === year,
      isToday: key === todayKey,
    });
  }
  return cells;
}

export function eventDateKey(ev: AgendaEventLike): string | null {
  if (!ev.start) return null;
  const parsed = new Date(ev.start);
  if (Number.isNaN(parsed.getTime())) {
    const m = /^(\d{4}-\d{2}-\d{2})/.exec(ev.start);
    return m ? m[1] : null;
  }
  return toDateKey(parsed);
}

export function filterEventsForDate<T extends AgendaEventLike>(
  events: T[],
  dateKey: string,
): T[] {
  return events
    .filter((ev) => eventDateKey(ev) === dateKey)
    .sort((a, b) => String(a.start ?? "").localeCompare(String(b.start ?? "")));
}

export function formatCountdown(remainingSeconds: number): string {
  const clamped = Math.max(0, Math.floor(remainingSeconds));
  const hrs = Math.floor(clamped / 3600);
  const mins = Math.floor((clamped % 3600) / 60);
  const secs = clamped % 60;
  const pad = (n: number) => String(n).padStart(2, "0");
  return hrs > 0
    ? `${hrs}:${pad(mins)}:${pad(secs)}`
    : `${pad(mins)}:${pad(secs)}`;
}

export type WallpaperTone = "dark" | "mid" | "light";

export function classifyWallpaperContrast(luminance: number): {
  tone: WallpaperTone;
  scrimAlpha: number;
} {
  const clamped = Number.isFinite(luminance)
    ? Math.max(0, Math.min(1, luminance))
    : 0.2;
  if (clamped > 0.62) {
    return { tone: "light", scrimAlpha: 0.72 };
  }
  if (clamped >= 0.38) {
    return { tone: "mid", scrimAlpha: 0.64 };
  }
  return { tone: "dark", scrimAlpha: 0.56 };
}
