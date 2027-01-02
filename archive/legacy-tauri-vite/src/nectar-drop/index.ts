export { NectarDropPanel } from "./NectarDropPanel";
export type { NectarDropPanelProps } from "./NectarDropPanel";

export {
  DynamicIslandTransferCompact,
  DynamicIslandTransferExpanded,
} from "./components/DynamicIslandTransferPill";
export type {
  DynamicIslandTransferCompactProps,
  DynamicIslandTransferExpandedProps,
} from "./components/DynamicIslandTransferPill";

export { TransferProgressRing } from "./components/TransferProgressRing";
export type { TransferProgressRingProps } from "./components/TransferProgressRing";

export { DeviceRadar } from "./components/DeviceRadar";
export { IncomingTransferSheet } from "./components/IncomingTransferSheet";
export { TrustedDevicesDrawer } from "./components/TrustedDevicesDrawer";

export { useNectarDrop } from "./useNectarDrop";
export type { UseNectarDropOptions } from "./useNectarDrop";

export {
  computeEtaSeconds,
  computeProgressFraction,
  formatBytes,
  formatEta,
  formatSpeed,
  inferDevicePlatform,
  shortFingerprint,
  toDynamicIslandState,
  updateEwmaSpeed,
  validateFilenameClient,
  validateTransferBatch,
} from "./transferMath";

export type {
  DevicePlatform,
  DeviceType,
  DiscoveredPeer,
  DynamicIslandTransferState,
  FileMetadata,
  FileTransferProgress,
  IncomingTransferPrompt,
  NectarDropStatus,
  StagedFile,
  TransferDirection,
  TransferSnapshot,
  TransferStatus,
  TrustedDevice,
} from "./types";
