export const GMAIL_INBOX_SYNC_EVENT = "gmail-inbox-sync";
export const GMAIL_INBOX_REFRESH_EVENT = "gmail-inbox-refresh";
export const GMAIL_INBOX_REQUEST_SYNC_EVENT = "gmail-inbox-request-sync";
export const SYSTEM_METRICS_SYNC_EVENT = "notch-system-metrics-sync";
export const PING_MS_SYNC_EVENT = "notch-ping-ms-sync";
export const ADAPTIVE_SUGGESTION_SYNC_EVENT = "notch-adaptive-suggestion-sync";
export const NOTCH_SYNC_REQUEST_EVENT = "notch-coordinator-sync-request";

export interface SystemMetricsSnapshot {
  cpu: number;
  ram: number;
  disk_free_gb: number;
  net_up: number;
  net_down: number;
}

export interface AdaptiveSuggestionPayload {
  activity: string;
  target: string;
  confidence: number;
}

export function isPrimaryNotchWindow(windowLabel: string): boolean {
  return windowLabel === "main";
}

export function isNotchWindowLabel(windowLabel: string): boolean {
  return windowLabel === "main" || windowLabel.startsWith("main-");
}

export function shouldPausePrimaryPolling(
  allNotchesFullscreen: boolean,
  adaptiveGaming: boolean,
): boolean {
  return allNotchesFullscreen && adaptiveGaming;
}

export function shouldRunPrimaryPoller(
  windowLabel: string,
  enabled: boolean,
  primaryPaused: boolean,
): boolean {
  return isPrimaryNotchWindow(windowLabel) && enabled && !primaryPaused;
}

export interface PollingCoordinatorDeps<T> {
  windowLabel: string;
  enabled: boolean;
  primaryPaused: boolean;
  intervalMs: number;
  eventName: string;
  requestEventName?: string;
  poll: () => Promise<T>;
  onUpdate: (value: T) => void;
  emit: (event: string, payload?: unknown) => Promise<void>;
  listen: <P>(event: string, handler: (event: { payload: P }) => void) => Promise<() => void>;
  setIntervalFn: (fn: () => void, ms: number) => number;
  clearIntervalFn: (id: number) => void;
}

/**
 * Coordinates a polled integration across multi-monitor notch windows:
 * - Only `main` schedules timers and invokes the poll callback, broadcasting results via `emit`.
 * - Secondary notches (`main-*`) never schedule timers; they subscribe to broadcasts and request initial state.
 */
export function startNotchPollingCoordinator<T>(deps: PollingCoordinatorDeps<T>): () => void {
  const {
    windowLabel,
    enabled,
    primaryPaused,
    intervalMs,
    eventName,
    requestEventName = NOTCH_SYNC_REQUEST_EVENT,
    poll,
    onUpdate,
    emit,
    listen,
    setIntervalFn,
    clearIntervalFn,
  } = deps;

  if (!isNotchWindowLabel(windowLabel) || !enabled) {
    return () => {};
  }

  let active = true;

  if (!isPrimaryNotchWindow(windowLabel)) {
    const unlistenPromise = listen<T>(eventName, (ev) => {
      if (active) onUpdate(ev.payload);
    });
    void emit(requestEventName).catch(() => {});
    return () => {
      active = false;
      void unlistenPromise.then((u) => u()).catch(() => {});
    };
  }

  let latest: { hasValue: boolean; value?: T } = { hasValue: false };
  const unlistenReq = listen<void>(requestEventName, () => {
    if (active && latest.hasValue) {
      void emit(eventName, latest.value).catch(() => {});
    }
  });

  if (primaryPaused) {
    return () => {
      active = false;
      void unlistenReq.then((u) => u()).catch(() => {});
    };
  }

  const runOnce = () => {
    void poll()
      .then((value) => {
        if (!active) return;
        latest = { hasValue: true, value };
        onUpdate(value);
        void emit(eventName, value).catch(() => {});
      })
      .catch(() => {});
  };

  runOnce();
  const intervalId = setIntervalFn(runOnce, intervalMs);

  return () => {
    active = false;
    clearIntervalFn(intervalId);
    void unlistenReq.then((u) => u()).catch(() => {});
  };
}
