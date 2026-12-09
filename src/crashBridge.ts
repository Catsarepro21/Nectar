import { invoke } from "@tauri-apps/api/core";
import { getCurrentWebviewWindow } from "@tauri-apps/api/webviewWindow";

export interface FrontendCrashPayload {
  windowLabel?: string;
  message: string;
  componentStack?: string;
  isRoot?: boolean;
  source?: string;
}

export interface FrontendCrashResult {
  logged: boolean;
  rateLimited: boolean;
  taskbarRestored: boolean;
}

export interface FallbackRect {
  x: number;
  y: number;
  width: number;
  height: number;
}

const MAX_CLIENT_MSG_LEN = 512;
const MAX_CLIENT_STACK_LEN = 2048;
const CLIENT_DEDUP_MS = 4000;

let listenersInstalled = false;
const recentErrors = new Map<string, number>();

function trimText(value: unknown, maxLen: number): string {
  const str = typeof value === "string" ? value : String(value ?? "");
  return str.length > maxLen ? `${str.slice(0, maxLen - 3)}...` : str;
}

export function detectWindowLabel(fallback = "unknown"): string {
  try {
    const win = getCurrentWebviewWindow();
    if (win && typeof win.label === "string" && win.label.trim().length > 0) {
      return win.label;
    }
  } catch {
    // Running outside Tauri (e.g. browser preview or tests)
  }
  try {
    const path = window.location?.pathname?.toLowerCase() || "";
    if (path.includes("dock")) return "dock";
    if (path.includes("settings")) return "settings";
    if (path.includes("calendar")) return "calendar";
    if (path.includes("orbit")) return "orbit";
    if (path.includes("overlay")) return "overlay";
    if (path === "/" || path.includes("index")) return "main";
  } catch {
    // Ignore
  }
  return fallback;
}

function shouldSendClientEvent(key: string): boolean {
  const now = Date.now();
  const prev = recentErrors.get(key);
  if (prev !== undefined && now - prev < CLIENT_DEDUP_MS) {
    return false;
  }
  if (recentErrors.size > 40) {
    for (const [k, ts] of recentErrors) {
      if (now - ts >= CLIENT_DEDUP_MS) recentErrors.delete(k);
    }
  }
  recentErrors.set(key, now);
  return true;
}

export async function reportFrontendCrash(
  payload: FrontendCrashPayload,
): Promise<FrontendCrashResult> {
  const windowLabel = payload.windowLabel || detectWindowLabel("unknown");
  const message = trimText(payload.message || "Unknown frontend error", MAX_CLIENT_MSG_LEN);
  const componentStack = payload.componentStack
    ? trimText(payload.componentStack, MAX_CLIENT_STACK_LEN)
    : undefined;
  const isRoot = Boolean(payload.isRoot);
  const source = payload.source || "frontend";

  try {
    const result = await invoke<FrontendCrashResult>("report_frontend_crash", {
      windowLabel,
      message,
      componentStack,
      isRoot,
      source,
    });
    if (result && typeof result === "object") {
      return result;
    }
    return { logged: true, rateLimited: false, taskbarRestored: isRoot && (windowLabel === "dock" || windowLabel.startsWith("dock-")) };
  } catch {
    return { logged: false, rateLimited: false, taskbarRestored: false };
  }
}

export async function restoreTaskbar(): Promise<boolean> {
  try {
    await invoke("restore_taskbar");
    return true;
  } catch {
    return false;
  }
}

export async function copyDiagnosticsReport(fallbackSummary?: string): Promise<boolean> {
  let report = "";
  try {
    report = await invoke<string>("get_diagnostics");
  } catch {
    report = fallbackSummary || "Nectar diagnostics unavailable (IPC offline).";
  }

  try {
    if (navigator.clipboard && typeof navigator.clipboard.writeText === "function") {
      await navigator.clipboard.writeText(report);
      return true;
    }
  } catch {
    // Fall through to execCommand fallback
  }

  try {
    const textarea = document.createElement("textarea");
    textarea.value = report;
    textarea.setAttribute("readonly", "true");
    textarea.style.position = "fixed";
    textarea.style.left = "-9999px";
    textarea.style.top = "0";
    document.body.appendChild(textarea);
    textarea.select();
    const ok = document.execCommand("copy");
    document.body.removeChild(textarea);
    return ok;
  } catch {
    return false;
  }
}

export async function quitNectar(): Promise<void> {
  try {
    await invoke("quit_nectar");
  } catch {
    // Ignore when running outside Tauri
  }
}

export async function hideOverlayWindow(): Promise<void> {
  try {
    await invoke("hide_overlay");
  } catch {
    // Ignore when running outside Tauri
  }
}

export function enableFallbackInteraction(
  variant: "dock" | "notch" | "settings" | "calendar" | "orbit" | "overlay",
  rect?: FallbackRect | null,
): void {
  if (variant === "dock" || variant === "notch" || variant === "overlay") {
    void invoke("set_ignore_cursor_events", { ignore: false }).catch(() => {});
  }
  if (variant === "notch") {
    void invoke("set_notch_hidden", { hidden: false }).catch(() => {});
  }
  if (!rect || rect.width <= 0 || rect.height <= 0) return;

  const rounded: FallbackRect = {
    x: Math.round(rect.x),
    y: Math.round(rect.y),
    width: Math.round(rect.width),
    height: Math.round(rect.height),
  };

  if (variant === "dock") {
    void invoke("update_dock_rect", { rect: rounded, expanded: true }).catch(() => {});
  } else if (variant === "notch") {
    void invoke("update_notch_rect", { rect: rounded }).catch(() => {});
  }
}

function formatUnknownReason(reason: unknown): { message: string; stack?: string } {
  if (reason instanceof Error) {
    return {
      message: reason.message || reason.name || "Unhandled rejection",
      stack: reason.stack,
    };
  }
  if (typeof reason === "string") {
    return { message: reason };
  }
  try {
    return { message: JSON.stringify(reason) || "Unhandled rejection" };
  } catch {
    return { message: String(reason) };
  }
}

export function installGlobalErrorListeners(): void {
  if (listenersInstalled || typeof window === "undefined") return;
  listenersInstalled = true;

  window.addEventListener("error", (event: ErrorEvent) => {
    const err = event.error;
    const message =
      (err instanceof Error && err.message) ||
      event.message ||
      "Uncaught window error";
    const location = event.filename
      ? `${event.filename}:${event.lineno || 0}:${event.colno || 0}`
      : undefined;
    const stack = (err instanceof Error && err.stack) || location;
    const windowLabel = detectWindowLabel("unknown");
    const dedupKey = `error|${windowLabel}|${message}`;
    if (!shouldSendClientEvent(dedupKey)) return;

    void reportFrontendCrash({
      windowLabel,
      message,
      componentStack: stack,
      isRoot: false,
      source: "window.error",
    });
  });

  window.addEventListener("unhandledrejection", (event: PromiseRejectionEvent) => {
    const { message, stack } = formatUnknownReason(event.reason);
    const windowLabel = detectWindowLabel("unknown");
    const dedupKey = `rejection|${windowLabel}|${message}`;
    if (!shouldSendClientEvent(dedupKey)) return;

    void reportFrontendCrash({
      windowLabel,
      message,
      componentStack: stack,
      isRoot: false,
      source: "window.unhandledrejection",
    });
  });
}
