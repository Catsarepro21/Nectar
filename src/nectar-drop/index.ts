export { CompanionPanel } from "./CompanionPanel";
export type { CompanionPanelProps, NativeDropEvent, Peer, Snapshot } from "./CompanionPanel";

export { TransferProgressRing } from "./components/TransferProgressRing";
export type { TransferProgressRingProps } from "./components/TransferProgressRing";

export {
  extractDroppedPaths,
  getFileName,
  mapCompanionError,
  mergeStagedPaths,
  parseCompanionErrorCode,
} from "./companionHelpers";
export type {
  CompanionErrorCode,
  CompanionRecoveryAction,
  MappedCompanionError,
} from "./companionHelpers";

export type { TransferDirection, TransferStatus } from "./types";
