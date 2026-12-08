/**
 * TypeScript contracts for Nectar Drop (LocalSend v2.2 compatible)
 * and reusable Dynamic Island transfer progress components.
 */

export type DeviceType = "mobile" | "desktop" | "web" | "headless" | "server";

export type DevicePlatform = "windows" | "iphone" | "android" | "macos" | "linux" | "unknown";

export type TransportProtocol = "http" | "https";

export type TransferDirection = "send" | "receive";

export type TransferStatus =
  | "pending_confirmation"
  | "connecting"
  | "transferring"
  | "completed"
  | "cancelled"
  | "rejected"
  | "failed";

export interface DiscoveredPeer {
  fingerprint: string;
  alias: string;
  version: string;
  deviceModel?: string | null;
  deviceType: DeviceType;
  ip: string;
  port: number;
  protocol: TransportProtocol;
  download: boolean;
  trusted: boolean;
  lastSeenMs: number;
}

export interface FileMetadata {
  id: string;
  fileName: string;
  size: number;
  fileType: string;
  sha256?: string | null;
  preview?: string | null;
}

export interface FileTransferProgress {
  fileId: string;
  fileName: string;
  totalBytes: number;
  transferredBytes: number;
  status: TransferStatus;
  savedPath?: string | null;
  error?: string | null;
}

export interface TransferSnapshot {
  sessionId: string;
  remoteSessionId?: string | null;
  direction: TransferDirection;
  peerAlias: string;
  peerFingerprint: string;
  peerDeviceType: DeviceType;
  peerDeviceModel?: string | null;
  status: TransferStatus;
  files: FileTransferProgress[];
  totalBytes: number;
  transferredBytes: number;
  bytesPerSecond: number;
  etaSeconds?: number | null;
  startedAtMs: number;
  error?: string | null;
}

export interface IncomingTransferPrompt {
  sessionId: string;
  senderAlias: string;
  senderIp: string;
  senderFingerprint: string;
  senderDeviceType: DeviceType;
  senderDeviceModel?: string | null;
  isTrusted: boolean;
  peerAuthenticated?: boolean;
  totalBytes: number;
  files: FileMetadata[];
  receivedAtMs: number;
}

export interface TrustedDevice {
  fingerprint: string;
  alias: string;
  deviceModel?: string | null;
  autoAccept: boolean;
  addedAtMs: number;
}

export interface NectarDropStatus {
  enabled: boolean;
  discovering: boolean;
  alias: string;
  fingerprint: string;
  port: number;
  protocol: TransportProtocol;
  downloadDir: string;
  pinProtected: boolean;
  peerCount: number;
  trustedCount: number;
}

export interface StagedFile {
  path: string;
  name: string;
  size?: number;
}

export interface DynamicIslandTransferState {
  sessionId: string;
  direction: TransferDirection;
  peerAlias: string;
  peerPlatform: DevicePlatform;
  status: TransferStatus;
  progress: number;
  percent: number;
  fileCount: number;
  primaryFileName: string;
  speedLabel: string;
  etaLabel: string;
  bytesLabel: string;
  isActive: boolean;
  error?: string | null;
}
