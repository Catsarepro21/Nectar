export const OFFLINE_BACKOFF_STEPS_MS = [5000, 10000, 20000, 30000] as const;
export const MAX_OFFLINE_AUTO_RETRIES = 6;

export function getOfflineBackoffMs(retryCount: number): number {
  const index = Math.max(0, Math.min(retryCount, OFFLINE_BACKOFF_STEPS_MS.length - 1));
  return OFFLINE_BACKOFF_STEPS_MS[index];
}

export function isStandaloneConflictError(message: string): boolean {
  const lower = message.toLowerCase();
  return lower.includes("standalone nekodrop") || lower.includes("another standalone");
}

export function isMissingCompanionError(message: string): boolean {
  const lower = message.toLowerCase();
  return (
    lower.includes("not installed") ||
    lower.includes("missing") ||
    lower.includes("not found") ||
    lower.includes("no companion")
  );
}

export function shouldKeepSnapshotOnError(
  hasSnapshot: boolean,
  status: string,
  consecutiveFailures: number,
  isManual: boolean,
  isConflict: boolean
): boolean {
  return (
    !isManual &&
    !isConflict &&
    hasSnapshot &&
    status === "connected" &&
    consecutiveFailures === 1
  );
}

export function shouldContinueOfflinePolling(
  offlineRetries: number,
  conflictPaused: boolean
): boolean {
  return !conflictPaused && offlineRetries < MAX_OFFLINE_AUTO_RETRIES;
}
