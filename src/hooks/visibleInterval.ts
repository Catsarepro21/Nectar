export interface GuardedIntervalOptions {
  /** Skip ticks while `document.hidden` is true (default: true). */
  pauseWhenHidden?: boolean;
  /** Skip ticks while `setSurfacePaused(true)` is active (default: true). */
  pauseWhenSurfacePaused?: boolean;
  /** Invoke the handler immediately before scheduling the first delayed tick (default: false). */
  immediate?: boolean;
}

let surfacePaused = false;

export function setSurfacePaused(paused: boolean): void {
  surfacePaused = paused;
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

  const isPaused = () =>
    (pauseWhenHidden && typeof document !== "undefined" && document.hidden) ||
    (pauseWhenSurfacePaused && surfacePaused);

  const schedule = () => {
    if (stopped) return;
    timer = setTimeout(run, ms);
  };

  const run = () => {
    timer = undefined;
    if (stopped || inFlight) return;
    if (isPaused()) {
      schedule();
      return;
    }

    inFlight = true;
    let result: unknown;
    try {
      result = handler();
    } catch {
      inFlight = false;
      schedule();
      return;
    }

    Promise.resolve(result).then(
      () => {
        inFlight = false;
        schedule();
      },
      () => {
        inFlight = false;
        schedule();
      },
    );
  };

  if (immediate) {
    run();
  } else {
    schedule();
  }

  return () => {
    stopped = true;
    if (timer !== undefined) {
      clearTimeout(timer);
      timer = undefined;
    }
  };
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
