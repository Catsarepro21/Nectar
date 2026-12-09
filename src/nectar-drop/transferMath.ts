/**
 * Pure, side-effect-free transfer math, platform inference, formatting,
 * client-side security pre-validation, and Dynamic Island state projection.
 */

import type {
  DevicePlatform,
  DeviceType,
  DynamicIslandTransferState,
  TransferSnapshot,
} from "./types";

export const DEFAULT_MAX_FILES_PER_SESSION = 500;
export const DEFAULT_MAX_SINGLE_FILE_BYTES = 4 * 1024 * 1024 * 1024;
export const DEFAULT_MAX_SESSION_TOTAL_BYTES = 10 * 1024 * 1024 * 1024;
export const MAX_FILENAME_LENGTH = 200;

const WINDOWS_RESERVED_NAMES = new Set([
  "CON",
  "PRN",
  "AUX",
  "NUL",
  "COM1",
  "COM2",
  "COM3",
  "COM4",
  "COM5",
  "COM6",
  "COM7",
  "COM8",
  "COM9",
  "LPT1",
  "LPT2",
  "LPT3",
  "LPT4",
  "LPT5",
  "LPT6",
  "LPT7",
  "LPT8",
  "LPT9",
]);

const BIDI_CONTROL_REGEX = /[\u200E\u200F\u202A-\u202E\u2066-\u2069\u061C]/;
const FORBIDDEN_FILENAME_CHAR_REGEX = /[<>:"/\\|?*]/;

function hasAsciiControlChar(value: string): boolean {
  for (let i = 0; i < value.length; i++) {
    const code = value.charCodeAt(i);
    if (code <= 0x1f || code === 0x7f) return true;
  }
  return false;
}

export interface FilenameValidationResult {
  valid: boolean;
  reason?: string;
}

export function validateFilenameClient(raw: string): FilenameValidationResult {
  if (!raw || raw.length === 0) {
    return { valid: false, reason: "Filename is empty" };
  }
  if (raw.length > MAX_FILENAME_LENGTH) {
    return {
      valid: false,
      reason: `Filename exceeds ${MAX_FILENAME_LENGTH} characters`,
    };
  }
  if (
    raw === "." ||
    raw === ".." ||
    raw.includes("..") ||
    raw.includes("/") ||
    raw.includes("\\")
  ) {
    return { valid: false, reason: "Path traversal sequence rejected" };
  }
  if (BIDI_CONTROL_REGEX.test(raw)) {
    return { valid: false, reason: "Unicode BiDi control character rejected" };
  }
  if (FORBIDDEN_FILENAME_CHAR_REGEX.test(raw) || hasAsciiControlChar(raw)) {
    return {
      valid: false,
      reason: "Filename contains forbidden or control characters",
    };
  }
  if (raw.trim() !== raw || raw.endsWith(".")) {
    return {
      valid: false,
      reason:
        "Filename cannot have leading/trailing whitespace or trailing dot",
    };
  }
  const stem = raw.split(".")[0].toUpperCase();
  if (WINDOWS_RESERVED_NAMES.has(stem)) {
    return {
      valid: false,
      reason: `Reserved Windows device name "${stem}" rejected`,
    };
  }
  return { valid: true };
}

export function validateTransferBatch(
  files: ReadonlyArray<{ name: string; size?: number }>,
  limits = {
    maxFiles: DEFAULT_MAX_FILES_PER_SESSION,
    maxSingleBytes: DEFAULT_MAX_SINGLE_FILE_BYTES,
    maxTotalBytes: DEFAULT_MAX_SESSION_TOTAL_BYTES,
  },
): { valid: boolean; error?: string } {
  if (files.length === 0) {
    return { valid: false, error: "Select at least one file to send." };
  }
  if (files.length > limits.maxFiles) {
    return {
      valid: false,
      error: `Maximum ${limits.maxFiles} files per transfer.`,
    };
  }
  let total = 0;
  for (const file of files) {
    const check = validateFilenameClient(file.name);
    if (!check.valid) {
      return { valid: false, error: `${file.name}: ${check.reason}` };
    }
    const size = file.size ?? 0;
    if (size < 0 || !Number.isFinite(size)) {
      return { valid: false, error: `${file.name}: invalid file size` };
    }
    if (size > limits.maxSingleBytes) {
      return {
        valid: false,
        error: `${file.name} exceeds single-file limit (${formatBytes(limits.maxSingleBytes)}).`,
      };
    }
    total += size;
    if (total > limits.maxTotalBytes) {
      return {
        valid: false,
        error: `Total transfer exceeds ${formatBytes(limits.maxTotalBytes)} session limit.`,
      };
    }
  }
  return { valid: true };
}

export function updateEwmaSpeed(
  previousBps: number,
  instantBps: number,
  alpha = 0.25,
): number {
  if (!Number.isFinite(instantBps) || instantBps < 0)
    return Math.max(0, previousBps);
  if (previousBps <= 0) return instantBps;
  return alpha * instantBps + (1 - alpha) * previousBps;
}

export function computeEtaSeconds(
  transferredBytes: number,
  totalBytes: number,
  bytesPerSecond: number,
): number | null {
  if (totalBytes <= 0 || transferredBytes >= totalBytes) return 0;
  if (!Number.isFinite(bytesPerSecond) || bytesPerSecond < 1) return null;
  const remaining = totalBytes - transferredBytes;
  return Math.min(86_400, remaining / bytesPerSecond);
}

export function computeProgressFraction(
  transferredBytes: number,
  totalBytes: number,
): number {
  if (totalBytes <= 0) return 0;
  return Math.max(0, Math.min(1, transferredBytes / totalBytes));
}

export function formatBytes(bytes: number): string {
  if (!Number.isFinite(bytes) || bytes <= 0) return "0 B";
  const units = ["B", "KB", "MB", "GB", "TB"];
  let value = bytes;
  let idx = 0;
  while (value >= 1024 && idx < units.length - 1) {
    value /= 1024;
    idx += 1;
  }
  const decimals = idx === 0 ? 0 : value >= 100 ? 0 : value >= 10 ? 1 : 2;
  return `${value.toFixed(decimals)} ${units[idx]}`;
}

export function formatSpeed(bytesPerSecond: number): string {
  if (!Number.isFinite(bytesPerSecond) || bytesPerSecond <= 0) return "—";
  return `${formatBytes(bytesPerSecond)}/s`;
}

export function formatEta(etaSeconds?: number | null): string {
  if (etaSeconds == null || !Number.isFinite(etaSeconds)) return "Estimating…";
  if (etaSeconds <= 0.5) return "Done";
  if (etaSeconds < 60) return `${Math.ceil(etaSeconds)}s left`;
  const mins = Math.floor(etaSeconds / 60);
  const secs = Math.ceil(etaSeconds % 60);
  if (mins < 60) {
    return secs === 60 ? `${mins + 1}m left` : `${mins}m ${secs}s left`;
  }
  const hours = Math.floor(mins / 60);
  const remMins = mins % 60;
  return `${hours}h ${remMins}m left`;
}

export function inferDevicePlatform(
  deviceModel?: string | null,
  deviceType?: DeviceType,
  alias?: string,
): DevicePlatform {
  const haystack = `${deviceModel ?? ""} ${alias ?? ""}`.toLowerCase();
  if (
    haystack.includes("iphone") ||
    haystack.includes("ipad") ||
    haystack.includes("ios")
  ) {
    return "iphone";
  }
  if (
    haystack.includes("mac") ||
    haystack.includes("darwin") ||
    haystack.includes("imac")
  ) {
    return "macos";
  }
  if (
    haystack.includes("android") ||
    haystack.includes("pixel") ||
    haystack.includes("samsung") ||
    haystack.includes("galaxy") ||
    haystack.includes("oneplus") ||
    haystack.includes("xiaomi")
  ) {
    return "android";
  }
  if (
    haystack.includes("windows") ||
    haystack.includes("win11") ||
    haystack.includes("pc")
  ) {
    return "windows";
  }
  if (
    haystack.includes("linux") ||
    haystack.includes("ubuntu") ||
    haystack.includes("fedora")
  ) {
    return "linux";
  }
  if (deviceType === "mobile") return "android";
  if (deviceType === "desktop") return "windows";
  return "unknown";
}

export function shortFingerprint(fingerprint: string): string {
  if (!fingerprint) return "—";
  const clean = fingerprint.replace(/[^a-zA-Z0-9]/g, "").toUpperCase();
  if (clean.length <= 8) return clean;
  return `${clean.slice(0, 4)}·${clean.slice(-4)}`;
}

export function toDynamicIslandState(
  snapshot: TransferSnapshot,
): DynamicIslandTransferState {
  const progress =
    snapshot.status === "completed"
      ? 1
      : computeProgressFraction(snapshot.transferredBytes, snapshot.totalBytes);
  const percent = Math.round(progress * 100);
  const primaryFileName = snapshot.files[0]?.fileName ?? "Transfer";
  const isActive =
    snapshot.status === "connecting" ||
    snapshot.status === "transferring" ||
    snapshot.status === "pending_confirmation";

  return {
    sessionId: snapshot.sessionId,
    direction: snapshot.direction,
    peerAlias: snapshot.peerAlias,
    peerPlatform: inferDevicePlatform(
      snapshot.peerDeviceModel,
      snapshot.peerDeviceType,
      snapshot.peerAlias,
    ),
    status: snapshot.status,
    progress,
    percent,
    fileCount: snapshot.files.length,
    primaryFileName,
    speedLabel: formatSpeed(snapshot.bytesPerSecond),
    etaLabel:
      snapshot.status === "completed"
        ? "Completed"
        : snapshot.status === "cancelled"
          ? "Cancelled"
          : snapshot.status === "failed" || snapshot.status === "rejected"
            ? (snapshot.error ?? "Failed")
            : formatEta(snapshot.etaSeconds),
    bytesLabel: `${formatBytes(snapshot.transferredBytes)} / ${formatBytes(snapshot.totalBytes)}`,
    isActive,
    error: snapshot.error,
  };
}
