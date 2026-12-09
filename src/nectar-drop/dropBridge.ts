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

export function isTauriRuntime(): boolean {
  return typeof window !== "undefined" && "__TAURI_INTERNALS__" in window;
}

export async function fetchDropStatus(): Promise<NectarDropStatus> {
  if (!isTauriRuntime()) return DEFAULT_DISABLED_STATUS;
  return invoke<NectarDropStatus>("nectar_drop_status");
}

export async function probeNekoDrop(): Promise<boolean> {
  if (!isTauriRuntime()) return false;
  return invoke<boolean>("nectar_drop_probe_nekodrop");
}

export async function enableNekoDrop(): Promise<NectarDropStatus> {
  return invoke<NectarDropStatus>("nectar_drop_enable_nekodrop");
}

export async function disableNekoDrop(): Promise<NectarDropStatus> {
  return invoke<NectarDropStatus>("nectar_drop_disable_nekodrop");
}

export async function enableLocalSendFallback(): Promise<NectarDropStatus> {
  return invoke<NectarDropStatus>("nectar_drop_enable_localsend");
}

export async function disableLocalSendFallback(): Promise<NectarDropStatus> {
  return invoke<NectarDropStatus>("nectar_drop_disable_localsend");
}

export async function enableDropService(): Promise<NectarDropStatus> {
  return invoke<NectarDropStatus>("nectar_drop_enable");
}

export async function disableDropService(): Promise<NectarDropStatus> {
  return invoke<NectarDropStatus>("nectar_drop_disable");
}

export async function startDropDiscovery(): Promise<NectarDropStatus> {
  return invoke<NectarDropStatus>("nectar_drop_start_discovery");
}

export async function stopDropDiscovery(): Promise<NectarDropStatus> {
  return invoke<NectarDropStatus>("nectar_drop_stop_discovery");
}

export async function fetchDropPeers(): Promise<DiscoveredPeer[]> {
  if (!isTauriRuntime()) return [];
  return invoke<DiscoveredPeer[]>("nectar_drop_get_peers");
}

export async function sendFilesToPeer(params: {
  peerFingerprint: string;
  filePaths: string[];
  pin?: string;
}): Promise<string> {
  return invoke<string>("nectar_drop_send_files", {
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
  return invoke<boolean>("nectar_drop_respond_incoming", {
    sessionId: params.sessionId,
    accepted: params.accepted,
    acceptedFileIds: params.acceptedFileIds ?? null,
    trustDevice: params.trustDevice ?? false,
    autoAcceptFuture: false,
  });
}

export async function cancelTransfer(sessionId: string): Promise<boolean> {
  return invoke<boolean>("nectar_drop_cancel_transfer", { sessionId });
}

export async function listTrustedDevices(): Promise<TrustedDevice[]> {
  if (!isTauriRuntime()) return [];
  return invoke<TrustedDevice[]>("nectar_drop_list_trusted");
}

export async function trustDevice(params: {
  fingerprint: string;
  alias: string;
  deviceModel?: string | null;
  autoAccept: boolean;
}): Promise<TrustedDevice[]> {
  return invoke<TrustedDevice[]>("nectar_drop_trust_device", {
    fingerprint: params.fingerprint,
    alias: params.alias,
    deviceModel: params.deviceModel ?? null,
    autoAccept: false,
  });
}

export async function untrustDevice(
  fingerprint: string,
): Promise<TrustedDevice[]> {
  return invoke<TrustedDevice[]>("nectar_drop_untrust_device", { fingerprint });
}

export async function updateDropConfig(params: {
  alias?: string;
  downloadDir?: string;
  pin?: string | null;
}): Promise<NectarDropStatus> {
  return invoke<NectarDropStatus>("nectar_drop_set_config", {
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
  if (!isTauriRuntime()) {
    return () => {};
  }

  let disposed = false;
  const unlisteners: UnlistenFn[] = [];

  const register = <T>(event: string, cb?: (payload: T) => void) => {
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
