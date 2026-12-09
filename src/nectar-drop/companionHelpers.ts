export type CompanionErrorCode =
  | "missing_helper"
  | "starting"
  | "offline"
  | "busy"
  | "timeout"
  | "protocol_mismatch"
  | "invalid_paths"
  | "invalid_peer"
  | "device_unavailable"
  | "shutting_down"
  | "launch_failed"
  | "io_error";

export type CompanionRecoveryAction = "retry" | "reinstall" | "refresh" | "clear";

export type MappedCompanionError = {
  code: CompanionErrorCode;
  message: string;
  action?: CompanionRecoveryAction;
  actionLabel?: string;
};

const KNOWN_CODES = new Set<CompanionErrorCode>([
  "missing_helper",
  "starting",
  "offline",
  "busy",
  "timeout",
  "protocol_mismatch",
  "invalid_paths",
  "invalid_peer",
  "device_unavailable",
  "shutting_down",
  "launch_failed",
  "io_error",
]);

const ERROR_COPY: Record<CompanionErrorCode, Omit<MappedCompanionError, "code">> = {
  missing_helper: {
    message: "Nectar Drop files are missing. Reinstall Nectar to restore sharing.",
    action: "reinstall",
    actionLabel: "Reinstall Nectar",
  },
  starting: {
    message: "Nectar Drop is starting up. Retrying automatically in a moment.",
    action: "retry",
    actionLabel: "Retry",
  },
  offline: {
    message: "Nectar Drop isn't running right now. Try reconnecting in a moment.",
    action: "retry",
    actionLabel: "Retry",
  },
  busy: {
    message: "A confirmation window is already open. Finish or close it first.",
    action: "retry",
    actionLabel: "Try Again",
  },
  timeout: {
    message: "Nectar Drop took too long to respond. Try again.",
    action: "retry",
    actionLabel: "Retry",
  },
  protocol_mismatch: {
    message: "Nectar Drop is out of date for this version of Nectar. Reinstall Nectar to update it.",
    action: "reinstall",
    actionLabel: "Reinstall Nectar",
  },
  invalid_paths: {
    message: "Some dropped items can't be shared. Drop regular files from this PC.",
    action: "clear",
    actionLabel: "Clear Files",
  },
  invalid_peer: {
    message: "That device is no longer available. Refresh nearby devices and try again.",
    action: "refresh",
    actionLabel: "Refresh",
  },
  device_unavailable: {
    message: "That device is no longer available. Refresh nearby devices and try again.",
    action: "refresh",
    actionLabel: "Refresh",
  },
  shutting_down: {
    message: "Nectar is closing.",
  },
  launch_failed: {
    message: "Nectar Drop couldn't start. Close any other sharing app and try again.",
    action: "retry",
    actionLabel: "Retry",
  },
  io_error: {
    message: "Nectar Drop ran into a connection issue. Try again.",
    action: "retry",
    actionLabel: "Retry",
  },
};

export function parseCompanionErrorCode(cause: unknown): CompanionErrorCode {
  if (cause && typeof cause === "object" && "code" in cause) {
    const raw = (cause as { code?: unknown }).code;
    if (typeof raw === "string" && KNOWN_CODES.has(raw as CompanionErrorCode)) {
      return raw as CompanionErrorCode;
    }
  }
  if (typeof cause === "string") {
    const trimmed = cause.trim();
    if (KNOWN_CODES.has(trimmed as CompanionErrorCode)) {
      return trimmed as CompanionErrorCode;
    }
    try {
      const parsed = JSON.parse(trimmed) as { code?: unknown };
      if (parsed && typeof parsed.code === "string" && KNOWN_CODES.has(parsed.code as CompanionErrorCode)) {
        return parsed.code as CompanionErrorCode;
      }
    } catch {
      // Fall through to safe default
    }
  }
  return "io_error";
}

export function mapCompanionError(cause: unknown): MappedCompanionError {
  const code = parseCompanionErrorCode(cause);
  return {
    code,
    ...ERROR_COPY[code],
  };
}

export function getFileName(filePath: string): string {
  const parts = filePath.split(/[\\/]/).filter(Boolean);
  return parts[parts.length - 1] ?? filePath;
}

export function mergeStagedPaths(existing: string[], incoming: string[], maxFiles = 50): string[] {
  const seen = new Set<string>();
  const merged: string[] = [];
  for (const raw of [...existing, ...incoming]) {
    const trimmed = raw.trim();
    if (!trimmed) continue;
    const key = trimmed.toLowerCase();
    if (seen.has(key)) continue;
    seen.add(key);
    merged.push(trimmed);
    if (merged.length >= maxFiles) break;
  }
  return merged;
}

function fileUriToPath(uri: string): string | null {
  const trimmed = uri.trim();
  if (!trimmed || trimmed.startsWith("#")) return null;
  if (!/^file:\/\//i.test(trimmed)) return null;
  try {
    const parsed = new URL(trimmed);
    if (parsed.protocol !== "file:") return null;
    if (parsed.hostname && parsed.hostname.toLowerCase() !== "localhost") {
      return null;
    }
    let decoded = decodeURIComponent(parsed.pathname);
    if (/^\/[A-Za-z]:\//.test(decoded)) {
      decoded = decoded.slice(1).replace(/\//g, "\\");
    }
    return decoded || null;
  } catch {
    return null;
  }
}

function isLocalAbsolutePath(value: string): boolean {
  const trimmed = value.trim();
  return /^[A-Za-z]:[\\/]/.test(trimmed) || trimmed.startsWith("/");
}

type FileWithPath = File & { path?: string };

export function extractDroppedPaths(dataTransfer: DataTransfer | null | undefined): string[] {
  if (!dataTransfer) return [];
  const extracted: string[] = [];

  if (dataTransfer.files && dataTransfer.files.length > 0) {
    for (let i = 0; i < dataTransfer.files.length; i++) {
      const file = dataTransfer.files[i] as FileWithPath | undefined;
      if (file && typeof file.path === "string" && file.path.trim()) {
        extracted.push(file.path.trim());
      }
    }
  }

  if (extracted.length === 0 && typeof dataTransfer.getData === "function") {
    const uriList = dataTransfer.getData("text/uri-list");
    if (uriList) {
      for (const line of uriList.split(/\r?\n/)) {
        const path = fileUriToPath(line);
        if (path) extracted.push(path);
      }
    }
  }

  if (extracted.length === 0 && typeof dataTransfer.getData === "function") {
    const plain = dataTransfer.getData("text/plain");
    if (plain) {
      for (const line of plain.split(/\r?\n/)) {
        const trimmed = line.trim();
        if (isLocalAbsolutePath(trimmed)) {
          extracted.push(trimmed);
        }
      }
    }
  }

  return mergeStagedPaths([], extracted);
}
