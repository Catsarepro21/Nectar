import { invoke } from "@tauri-apps/api/core";
import { listen, type UnlistenFn } from "@tauri-apps/api/event";
import type {
  DiscoveredPeer,
  IncomingTransferPrompt,
  NectarDropStatus,
  TransferSnapshot,
  TrustedDevice,
} from "./types";

export const DROP_EVENTS = {
  STATUS: "nectar-drop://status",
  PEERS: "nectar-drop://peers",
  INCOMING: "nectar-drop://incoming",
  TRANSFER: "nectar-drop://transfer",
} as const;

export const DEFAULT_DISABLED_STATUS: NectarDropStatus = {
  enabled: false,
  activeProvider: null,
  nekodrop: {
    enabled: false,
    connected: false,
    serviceState: "disconnected",
    networkMode: null,
    detectedCard: null,
    transferIpcSupported: false,
    supportedProtocols: [
      "air_drop",
      "quick_share",
      "android_mta",
      "xiaomi_share",
      "huawei_share",
    ],
    lastError: null,
  },
  localsendEnabled: false,
  discovering: false,
  alias: "Nectar PC",
  fingerprint: "",
  port: 53317,
  protocol: "https",
  downloadDir: "",
  pinProtected: false,
  peerCount: 0,
  trustedCount: 0,
};

export const DROP_BACKEND_UNAVAILABLE_MESSAGE =
  "Direct Nectar Drop / LocalSend backend commands are not enabled in this build. Use the NekoDrop companion panel for native sharing.";

export class DropBackendUnavailableError extends Error {
  readonly code = "DROP_BACKEND_UNAVAILABLE";
  readonly command: string;

  constructor(command: string) {
    super(DROP_BACKEND_UNAVAILABLE_MESSAGE);
    this.name = "DropBackendUnavailableError";
    this.command = command;
  }
}

let dropBackendUnavailable = false;

export function isTauriRuntime(): boolean {
  return typeof window !== "undefined" && "__TAURI_INTERNALS__" in window;
}

export function isDropBackendUnavailable(): boolean {
  return dropBackendUnavailable;
}

export function resetDropBackendAvailabilityForTest(): void {
  dropBackendUnavailable = false;
}

export function isUnregisteredCommandError(err: unknown): boolean {
  const msg = (err instanceof Error ? err.message : String(err ?? "")).toLowerCase();
  return (
    (msg.includes("command") && msg.includes("not found")) ||
    msg.includes("unknown command") ||
    msg.includes("not registered")
  );
}

async function invokeDropRead<T>(
  command: string,
  fallback: T,
  args?: Record<string, unknown>
): Promise<T> {
  if (!isTauriRuntime() || dropBackendUnavailable) return fallback;
  try {
    return await invoke<T>(command, args);
  } catch (err) {
    if (isUnregisteredCommandError(err)) {
      dropBackendUnavailable = true;
      return fallback;
    }
    throw err;
  }
}

async function invokeDropMutation<T>(
  command: string,
  args?: Record<string, unknown>
): Promise<T> {
  if (!isTauriRuntime() || dropBackendUnavailable) {
    throw new DropBackendUnavailableError(command);
  }
  try {
    return await invoke<T>(command, args);
  } catch (err) {
    if (isUnregisteredCommandError(err)) {
      dropBackendUnavailable = true;
      throw new DropBackendUnavailableError(command);
    }
    throw err;
  }
}

export async function fetchDropStatus(): Promise<NectarDropStatus> {
  return invokeDropRead<NectarDropStatus>("nectar_drop_status", DEFAULT_DISABLED_STATUS);
}

export async function probeNekoDrop(): Promise<boolean> {
  return invokeDropRead<boolean>("nectar_drop_probe_nekodrop", false);
}

export async function enableNekoDrop(): Promise<NectarDropStatus> {
  return invokeDropMutation<NectarDropStatus>("nectar_drop_enable_nekodrop");
}

export async function disableNekoDrop(): Promise<NectarDropStatus> {
  return invokeDropMutation<NectarDropStatus>("nectar_drop_disable_nekodrop");
}

export async function enableLocalSendFallback(): Promise<NectarDropStatus> {
  return invokeDropMutation<NectarDropStatus>("nectar_drop_enable_localsend");
}

export async function disableLocalSendFallback(): Promise<NectarDropStatus> {
  return invokeDropMutation<NectarDropStatus>("nectar_drop_disable_localsend");
}

export async function enableDropService(): Promise<NectarDropStatus> {
  return invokeDropMutation<NectarDropStatus>("nectar_drop_enable");
}

export async function disableDropService(): Promise<NectarDropStatus> {
  return invokeDropMutation<NectarDropStatus>("nectar_drop_disable");
}

export async function startDropDiscovery(): Promise<NectarDropStatus> {
  return invokeDropMutation<NectarDropStatus>("nectar_drop_start_discovery");
}

export async function stopDropDiscovery(): Promise<NectarDropStatus> {
  return invokeDropRead<NectarDropStatus>("nectar_drop_stop_discovery", DEFAULT_DISABLED_STATUS);
}

export async function fetchDropPeers(): Promise<DiscoveredPeer[]> {
  return invokeDropRead<DiscoveredPeer[]>("nectar_drop_get_peers", []);
}

export async function sendFilesToPeer(params: {
  peerFingerprint: string;
  filePaths: string[];
  pin?: string;
}): Promise<string> {
  return invokeDropMutation<string>("nectar_drop_send_files", {
    peerFingerprint: params.peerFingerprint,
    filePaths: params.filePaths,
    pin: params.pin ?? null,
  });
}

export async function respondIncomingTransfer(params: {
  sessionId: string;
  accepted: boolean;
  acceptedFileIds?: string[];
  trustDevice?: boolean;
  autoAcceptFuture?: boolean;
}): Promise<boolean> {
  return invokeDropMutation<boolean>("nectar_drop_respond_incoming", {
    sessionId: params.sessionId,
    accepted: params.accepted,
    acceptedFileIds: params.acceptedFileIds ?? null,
    trustDevice: params.trustDevice ?? false,
    autoAcceptFuture: false,
  });
}

export async function cancelTransfer(sessionId: string): Promise<boolean> {
  return invokeDropMutation<boolean>("nectar_drop_cancel_transfer", { sessionId });
}

export async function listTrustedDevices(): Promise<TrustedDevice[]> {
  return invokeDropRead<TrustedDevice[]>("nectar_drop_list_trusted", []);
}

export async function trustDevice(params: {
  fingerprint: string;
  alias: string;
  deviceModel?: string | null;
  autoAccept: boolean;
}): Promise<TrustedDevice[]> {
  return invokeDropMutation<TrustedDevice[]>("nectar_drop_trust_device", {
    fingerprint: params.fingerprint,
    alias: params.alias,
    deviceModel: params.deviceModel ?? null,
    autoAccept: false,
  });
}

export async function untrustDevice(fingerprint: string): Promise<TrustedDevice[]> {
  return invokeDropMutation<TrustedDevice[]>("nectar_drop_untrust_device", { fingerprint });
}

export async function updateDropConfig(params: {
  alias?: string;
  downloadDir?: string;
  pin?: string | null;
}): Promise<NectarDropStatus> {
  return invokeDropMutation<NectarDropStatus>("nectar_drop_set_config", {
    alias: params.alias ?? null,
    downloadDir: params.downloadDir ?? null,
    pin: params.pin ?? null,
  });
}

export interface DropEventHandlers {
  onStatus?: (status: NectarDropStatus) => void;
  onPeers?: (peers: DiscoveredPeer[]) => void;
  onIncoming?: (prompt: IncomingTransferPrompt) => void;
  onTransfer?: (snapshot: TransferSnapshot) => void;
}

export function subscribeDropEvents(handlers: DropEventHandlers): () => void {
  if (!isTauriRuntime() || dropBackendUnavailable) {
    return () => {};
  }

  let disposed = false;
  const unlisteners: UnlistenFn[] = [];

  const register = <T,>(event: string, cb?: (payload: T) => void) => {
    if (!cb) return;
    listen<T>(event, (ev) => {
      if (!disposed) cb(ev.payload);
    })
      .then((unlisten) => {
        if (disposed) {
          unlisten();
        } else {
          unlisteners.push(unlisten);
        }
      })
      .catch(() => {});
  };

  register<NectarDropStatus>(DROP_EVENTS.STATUS, handlers.onStatus);
  register<DiscoveredPeer[]>(DROP_EVENTS.PEERS, handlers.onPeers);
  register<IncomingTransferPrompt>(DROP_EVENTS.INCOMING, handlers.onIncoming);
  register<TransferSnapshot>(DROP_EVENTS.TRANSFER, handlers.onTransfer);

  return () => {
    disposed = true;
    for (const fn of unlisteners) {
      try {
        fn();
      } catch {
        // ignore double-unlisten
      }
    }
    unlisteners.length = 0;
  };
}
