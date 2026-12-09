let surfaceVisible = true;
const visibilityListeners = new Set<() => void>();
let docListenerAttached = false;

function notifyVisibilityListeners() {
  for (const listener of Array.from(visibilityListeners)) {
    listener();
  }
}

function attachDocumentVisibilityListener() {
  if (docListenerAttached || typeof document === "undefined") return;
  document.addEventListener("visibilitychange", notifyVisibilityListeners);
  docListenerAttached = true;
}

function detachDocumentVisibilityListenerIfIdle() {
  if (!docListenerAttached || visibilityListeners.size > 0 || typeof document === "undefined") return;
  document.removeEventListener("visibilitychange", notifyVisibilityListeners);
  docListenerAttached = false;
}

export function isSurfaceVisible(): boolean {
  return surfaceVisible && (typeof document === "undefined" || !document.hidden);
}

export function setSurfaceVisible(visible: boolean): void {
  const next = Boolean(visible);
  if (next === surfaceVisible) return;
  surfaceVisible = next;
  notifyVisibilityListeners();
}

export function subscribeSurfaceVisibility(listener: () => void): () => void {
  visibilityListeners.add(listener);
  attachDocumentVisibilityListener();
  return () => {
    visibilityListeners.delete(listener);
    detachDocumentVisibilityListenerIfIdle();
  };
}

export interface SurfaceIntervalOptions {
  immediate?: boolean;
  immediateOnResume?: boolean;
}

export function setSurfaceInterval(
  handler: () => void,
  ms: number,
  options: SurfaceIntervalOptions = {},
): () => void {
  const { immediate = false, immediateOnResume = true } = options;
  let intervalId: number | undefined;
  let disposed = false;
  let paused = false;

  const stop = () => {
    if (intervalId !== undefined) {
      window.clearInterval(intervalId);
      intervalId = undefined;
    }
  };

  const start = () => {
    if (disposed || intervalId !== undefined) return;
    intervalId = window.setInterval(() => {
      if (!isSurfaceVisible()) {
        paused = true;
        stop();
        return;
      }
      handler();
    }, ms);
  };

  const sync = () => {
    if (disposed) return;
    if (isSurfaceVisible()) {
      const resuming = paused;
      paused = false;
      start();
      if (resuming && immediateOnResume) {
        handler();
      }
    } else {
      paused = true;
      stop();
    }
  };

  if (isSurfaceVisible()) {
    start();
    if (immediate) handler();
  } else {
    paused = true;
  }

  const unsubscribe = subscribeSurfaceVisibility(sync);

  return () => {
    if (disposed) return;
    disposed = true;
    stop();
    unsubscribe();
  };
}

export function msUntilNextMinute(nowMs: number = Date.now()): number {
  const rem = ((nowMs % 60_000) + 60_000) % 60_000;
  return 60_000 - rem;
}

export function scheduleSurfaceMinuteAligned(
  handler: () => void,
  options: SurfaceIntervalOptions = {},
): () => void {
  const { immediate = false, immediateOnResume = true } = options;
  let timeoutId: number | undefined;
  let disposed = false;
  let paused = false;

  const stop = () => {
    if (timeoutId !== undefined) {
      window.clearTimeout(timeoutId);
      timeoutId = undefined;
    }
  };

  const scheduleNext = () => {
    if (disposed || timeoutId !== undefined || !isSurfaceVisible()) return;
    timeoutId = window.setTimeout(() => {
      timeoutId = undefined;
      if (disposed) return;
      if (!isSurfaceVisible()) {
        paused = true;
        return;
      }
      handler();
      scheduleNext();
    }, msUntilNextMinute(Date.now()));
  };

  const sync = () => {
    if (disposed) return;
    if (isSurfaceVisible()) {
      const resuming = paused;
      paused = false;
      if (resuming && immediateOnResume) {
        handler();
      }
      scheduleNext();
    } else {
      paused = true;
      stop();
    }
  };

  if (isSurfaceVisible()) {
    if (immediate) handler();
    scheduleNext();
  } else {
    paused = true;
  }

  const unsubscribe = subscribeSurfaceVisibility(sync);

  return () => {
    if (disposed) return;
    disposed = true;
    stop();
    unsubscribe();
  };
}

export function setVisibleInterval(handler: () => void, ms: number): number {
  return window.setInterval(() => {
    if (!isSurfaceVisible()) return;
    handler();
  }, ms);
}

