export interface GuardedIntervalOptions {
  /** Skip ticks while `document.hidden` is true (default: true). */
  pauseWhenHidden?: boolean;
  /** Skip ticks while `setSurfacePaused(true)` is active (default: true). */
  pauseWhenSurfacePaused?: boolean;
  /** Invoke the handler immediately before scheduling the first delayed tick (default: false). */
  immediate?: boolean;
  /** Align future ticks to wall-clock minute boundaries. */
  minuteAligned?: boolean;
}

let surfacePaused = false;
const visibilitySubscribers = new Set<() => void>();
const notifyVisibility = () => { for (const fn of [...visibilitySubscribers]) fn(); };

function subscribeVisibility(fn: () => void): () => void {
  if (visibilitySubscribers.size === 0 && typeof document !== "undefined") document.addEventListener("visibilitychange", notifyVisibility);
  visibilitySubscribers.add(fn);
  return () => {
    visibilitySubscribers.delete(fn);
    if (visibilitySubscribers.size === 0 && typeof document !== "undefined") document.removeEventListener("visibilitychange", notifyVisibility);
  };
}

export function setSurfacePaused(paused: boolean): void {
  if (surfacePaused === paused) return;
  surfacePaused = paused;
  notifyVisibility();
}

export function isSurfacePaused(): boolean {
  return surfacePaused;
}

export function setVisibleInterval(handler: () => void, ms: number): number {
  return window.setInterval(() => {
    if (document.hidden) return;
    handler();
  }, ms);
}

export function setGuardedInterval(
  handler: () => unknown | Promise<unknown>,
  ms: number,
  options?: GuardedIntervalOptions,
): () => void {
  const pauseWhenHidden = options?.pauseWhenHidden ?? true;
  const pauseWhenSurfacePaused = options?.pauseWhenSurfacePaused ?? true;
  const immediate = options?.immediate ?? false;
  let stopped = false;
  let inFlight = false;
  let timer: ReturnType<typeof setTimeout> | undefined;
  let resumePending = false;
  const isPaused = () =>
    (pauseWhenHidden && typeof document !== "undefined" && document.hidden) ||
    (pauseWhenSurfacePaused && surfacePaused);
  let wasPaused = isPaused();
  const clear = () => {
    if (timer !== undefined) { clearTimeout(timer); timer = undefined; }
  };
  const schedule = () => {
    if (stopped || inFlight || isPaused() || timer !== undefined) return;
    const delay = options?.minuteAligned ? 60_000 - ((Date.now() % 60_000 + 60_000) % 60_000) : ms;
    timer = setTimeout(run, delay);
  };
  const finish = () => {
    inFlight = false;
    if (resumePending && !isPaused() && !stopped) {
      resumePending = false;
      run();
    } else schedule();
  };
  function run() {
    clear();
    if (stopped || inFlight || isPaused()) return;
    inFlight = true;
    resumePending = false;
    try { Promise.resolve(handler()).then(finish, finish); }
    catch { finish(); }
  }
  const sync = () => {
    if (stopped) return;
    const paused = isPaused();
    if (paused) {
      clear();
      resumePending = false;
    } else if (wasPaused) {
      if (inFlight) resumePending = true;
      else run();
    } else schedule();
    wasPaused = paused;
  };
  const unsubscribe = subscribeVisibility(sync);
  if (immediate && !wasPaused) run();
  else schedule();
  return () => {
    stopped = true;
    clear();
    unsubscribe();
  };
}

export function scheduleMinuteAligned(handler: () => void, options?: GuardedIntervalOptions): () => void {
  return setGuardedInterval(handler, 60_000, { immediate: true, ...options, minuteAligned: true });
}

// Native visibility and document events can arrive during an IPC round trip.
// Keep one follow-up probe rather than letting their results race.
export function createStartupVisibilityCheck(
  checkVisible: () => Promise<boolean>,
  onVisible: () => void,
) {
  let stopped = false;
  let inFlight = false;
  let pending = false;

  const check = async () => {
    if (stopped) return;
    if (inFlight) {
      pending = true;
      return;
    }
    inFlight = true;
    do {
      pending = false;
      const visible = await checkVisible().catch(() => false);
      if (!stopped && visible) {
        stopped = true;
        onVisible();
      }
    } while (!stopped && pending);
    inFlight = false;
  };

  return { check, stop: () => { stopped = true; } };
}

export function createStartupVisibilityPoller(
  checkVisible: () => Promise<boolean>,
  onVisible: () => void,
  intervalMs = 100,
): () => void {
  let stopped = false;
  let inFlight = false;
  let attempts = 0;
  let interval: ReturnType<typeof setInterval> | undefined;

  const stop = () => {
    stopped = true;
    if (interval !== undefined) {
      clearInterval(interval);
      interval = undefined;
    }
  };

  const runCheck = async () => {
    if (stopped || inFlight) return false;
    inFlight = true;
    try {
      const visible = await checkVisible();
      if (visible && !stopped) {
        stop();
        onVisible();
        return true;
      }
    } catch {
      // Ignore transient visibility probe failures and retry on the next tick.
    } finally {
      inFlight = false;
    }
    return false;
  };

  interval = setInterval(() => {
    if (stopped) return;
    attempts++;
    if (attempts > 50 && attempts % 10 !== 0) return;
    void runCheck();
  }, intervalMs);

  void runCheck();

  return stop;
}
