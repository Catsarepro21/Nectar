import { useCallback, useEffect, useMemo, useRef, useState } from "react";
import {
  cancelTransfer,
  DEFAULT_DISABLED_STATUS,
  disableDropService,
  disableLocalSendFallback,
  disableNekoDrop,
  enableLocalSendFallback,
  enableNekoDrop,
  fetchDropPeers,
  fetchDropStatus,
  listTrustedDevices,
  probeNekoDrop,
  respondIncomingTransfer,
  sendFilesToPeer,
  startDropDiscovery,
  stopDropDiscovery,
  subscribeDropEvents,
  trustDevice,
  untrustDevice,
  updateDropConfig,
} from "./dropBridge";
import { toDynamicIslandState, validateTransferBatch } from "./transferMath";
import type {
  DiscoveredPeer,
  DynamicIslandTransferState,
  IncomingTransferPrompt,
  NectarDropStatus,
  StagedFile,
  TransferSnapshot,
  TrustedDevice,
} from "./types";

const MAX_TRACKED_TRANSFERS = 12;

export interface UseNectarDropOptions {
  stopDiscoveryOnUnmount?: boolean;
}

export function useNectarDrop(options: UseNectarDropOptions = {}) {
  const { stopDiscoveryOnUnmount = true } = options;

  const [status, setStatus] = useState<NectarDropStatus>(
    DEFAULT_DISABLED_STATUS,
  );
  const [nekoDropAvailable, setNekoDropAvailable] = useState<boolean>(false);
  const [peers, setPeers] = useState<DiscoveredPeer[]>([]);
  const [trustedDevices, setTrustedDevices] = useState<TrustedDevice[]>([]);
  const [stagedFiles, setStagedFiles] = useState<StagedFile[]>([]);
  const [transfers, setTransfers] = useState<TransferSnapshot[]>([]);
  const [incomingPrompt, setIncomingPrompt] =
    useState<IncomingTransferPrompt | null>(null);
  const [errorMessage, setErrorMessage] = useState<string | null>(null);
  const [busy, setBusy] = useState(false);

  const discoveringRef = useRef(false);
  discoveringRef.current = status.discovering;

  useEffect(() => {
    let active = true;
    Promise.all([
      fetchDropStatus(),
      fetchDropPeers(),
      listTrustedDevices(),
      probeNekoDrop(),
    ])
      .then(([s, p, t, nkAvail]) => {
        if (!active) return;
        setStatus(s);
        setPeers(p);
        setTrustedDevices(t);
        setNekoDropAvailable(nkAvail);
      })
      .catch(() => {});

    const unsubscribe = subscribeDropEvents({
      onStatus: (s) => setStatus(s),
      onPeers: (p) => setPeers(p),
      onIncoming: (prompt) => setIncomingPrompt(prompt),
      onTransfer: (snap) => {
        setTransfers((prev) => {
          const rest = prev.filter((item) => item.sessionId !== snap.sessionId);
          return [snap, ...rest].slice(0, MAX_TRACKED_TRANSFERS);
        });
      },
    });

    return () => {
      active = false;
      unsubscribe();
      if (stopDiscoveryOnUnmount && discoveringRef.current) {
        stopDropDiscovery().catch(() => {});
      }
    };
  }, [stopDiscoveryOnUnmount]);

  const toggleNekoDrop = useCallback(async (nextEnabled: boolean) => {
    setBusy(true);
    setErrorMessage(null);
    try {
      const next = nextEnabled
        ? await enableNekoDrop()
        : await disableNekoDrop();
      setStatus(next);
      if (nextEnabled) {
        const disc = await startDropDiscovery();
        setStatus(disc);
      }
    } catch (err) {
      setErrorMessage(err instanceof Error ? err.message : String(err));
    } finally {
      setBusy(false);
    }
  }, []);

  const toggleLocalSendFallback = useCallback(async (nextEnabled: boolean) => {
    setBusy(true);
    setErrorMessage(null);
    try {
      const next = nextEnabled
        ? await enableLocalSendFallback()
        : await disableLocalSendFallback();
      setStatus(next);
      if (nextEnabled) {
        const disc = await startDropDiscovery();
        setStatus(disc);
      }
    } catch (err) {
      setErrorMessage(err instanceof Error ? err.message : String(err));
    } finally {
      setBusy(false);
    }
  }, []);

  const toggleEnabled = useCallback(async (nextEnabled: boolean) => {
    setBusy(true);
    setErrorMessage(null);
    try {
      if (nextEnabled) {
        const avail = await probeNekoDrop();
        setNekoDropAvailable(avail);
        if (avail) {
          const next = await enableNekoDrop();
          setStatus(next);
          const disc = await startDropDiscovery();
          setStatus(disc);
        } else {
          setErrorMessage(
            "NekoDrop service is not running. Start NekoDrop for native AirDrop & Android sharing, or explicitly enable LocalSend fallback below.",
          );
        }
      } else {
        const next = await disableDropService();
        setStatus(next);
        setPeers([]);
        setIncomingPrompt(null);
      }
    } catch (err) {
      setErrorMessage(err instanceof Error ? err.message : String(err));
    } finally {
      setBusy(false);
    }
  }, []);

  const toggleDiscovery = useCallback(async (active: boolean) => {
    setErrorMessage(null);
    try {
      const next = active
        ? await startDropDiscovery()
        : await stopDropDiscovery();
      setStatus(next);
    } catch (err) {
      setErrorMessage(err instanceof Error ? err.message : String(err));
    }
  }, []);

  const stageFiles = useCallback((files: StagedFile[]) => {
    setErrorMessage(null);
    setStagedFiles((prev) => {
      const seen = new Set(prev.map((f) => f.path));
      const merged = [...prev];
      for (const f of files) {
        if (!seen.has(f.path)) {
          seen.add(f.path);
          merged.push(f);
        }
      }
      const validation = validateTransferBatch(merged);
      if (!validation.valid) {
        setErrorMessage(validation.error ?? "Invalid file selection");
        return prev;
      }
      return merged;
    });
  }, []);

  const removeStagedFile = useCallback((path: string) => {
    setStagedFiles((prev) => prev.filter((f) => f.path !== path));
  }, []);

  const clearStagedFiles = useCallback(() => {
    setStagedFiles([]);
    setErrorMessage(null);
  }, []);

  const sendToPeer = useCallback(
    async (
      peer: DiscoveredPeer,
      filesOverride?: StagedFile[],
      pin?: string,
    ) => {
      const files = filesOverride ?? stagedFiles;
      const validation = validateTransferBatch(files);
      if (!validation.valid) {
        setErrorMessage(validation.error ?? "Invalid files");
        return false;
      }
      setErrorMessage(null);
      try {
        await sendFilesToPeer({
          peerFingerprint: peer.fingerprint,
          filePaths: files.map((f) => f.path),
          pin,
        });
        if (!filesOverride) {
          setStagedFiles([]);
        }
        return true;
      } catch (err) {
        setErrorMessage(err instanceof Error ? err.message : String(err));
        return false;
      }
    },
    [stagedFiles],
  );

  const respondToIncoming = useCallback(
    async (opts: {
      accepted: boolean;
      acceptedFileIds?: string[];
      trustDevice?: boolean;
      autoAcceptFuture?: boolean;
    }) => {
      if (!incomingPrompt) return;
      const sessionId = incomingPrompt.sessionId;
      setIncomingPrompt(null);
      try {
        await respondIncomingTransfer({
          sessionId,
          accepted: opts.accepted,
          acceptedFileIds: opts.acceptedFileIds,
          trustDevice: opts.trustDevice,
          autoAcceptFuture: false,
        });
        if (opts.trustDevice) {
          const updated = await listTrustedDevices();
          setTrustedDevices(updated);
        }
      } catch (err) {
        setErrorMessage(err instanceof Error ? err.message : String(err));
      }
    },
    [incomingPrompt],
  );

  const cancelSession = useCallback(async (sessionId: string) => {
    try {
      await cancelTransfer(sessionId);
    } catch (err) {
      setErrorMessage(err instanceof Error ? err.message : String(err));
    }
  }, []);

  const setDeviceTrust = useCallback(
    async (
      peer: { fingerprint: string; alias: string; deviceModel?: string | null },
      _autoAccept: boolean,
    ) => {
      try {
        const updated = await trustDevice({
          fingerprint: peer.fingerprint,
          alias: peer.alias,
          deviceModel: peer.deviceModel,
          autoAccept: false,
        });
        setTrustedDevices(updated);
      } catch (err) {
        setErrorMessage(err instanceof Error ? err.message : String(err));
      }
    },
    [],
  );

  const revokeDeviceTrust = useCallback(async (fingerprint: string) => {
    try {
      const updated = await untrustDevice(fingerprint);
      setTrustedDevices(updated);
    } catch (err) {
      setErrorMessage(err instanceof Error ? err.message : String(err));
    }
  }, []);

  const saveConfig = useCallback(
    async (params: {
      alias?: string;
      downloadDir?: string;
      pin?: string | null;
    }) => {
      try {
        const next = await updateDropConfig(params);
        setStatus(next);
      } catch (err) {
        setErrorMessage(err instanceof Error ? err.message : String(err));
      }
    },
    [],
  );

  const activeTransfer = useMemo(
    () =>
      transfers.find(
        (t) =>
          t.status === "transferring" ||
          t.status === "connecting" ||
          t.status === "pending_confirmation",
      ) ?? null,
    [transfers],
  );

  const dynamicIslandState: DynamicIslandTransferState | null = useMemo(() => {
    const target = activeTransfer ?? transfers[0] ?? null;
    return target ? toDynamicIslandState(target) : null;
  }, [activeTransfer, transfers]);

  return {
    status,
    nekoDropAvailable,
    peers,
    trustedDevices,
    stagedFiles,
    transfers,
    activeTransfer,
    incomingPrompt,
    dynamicIslandState,
    errorMessage,
    busy,
    toggleEnabled,
    toggleNekoDrop,
    toggleLocalSendFallback,
    toggleDiscovery,
    stageFiles,
    removeStagedFile,
    clearStagedFiles,
    sendToPeer,
    respondToIncoming,
    cancelSession,
    setDeviceTrust,
    revokeDeviceTrust,
    saveConfig,
    dismissError: () => setErrorMessage(null),
  };
}
