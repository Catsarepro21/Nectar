import { useEffect, useRef, useState } from "react";
import { invoke } from "@tauri-apps/api/core";
import { listen } from "@tauri-apps/api/event";

export type NotchDragPosition = {
  x: number;
  y: number;
};

export type NotchDropPayload = {
  paths?: string[];
  text?: string;
  position?: NotchDragPosition;
};

export type NotchDragDropCallbacks = {
  onDragEnter: (payload: NotchDropPayload) => void;
  onDragLeave: () => void;
  onDrop: (payload: NotchDropPayload) => void;
};

export function useNotchDragDrop(
  windowLabel: string,
  enabled: boolean,
  callbacks: NotchDragDropCallbacks
) {
  const [dropActive, setDropActive] = useState(false);
  const [dragPosition, setDragPosition] = useState<NotchDragPosition | null>(null);
  const [dragFileCount, setDragFileCount] = useState(0);
  const cbRef = useRef(callbacks);
  cbRef.current = callbacks;

  useEffect(() => {
    if (!enabled || !windowLabel) {
      setDropActive(false);
      setDragPosition(null);
      setDragFileCount(0);
      return;
    }
    const isNotch = windowLabel === "main" || windowLabel.startsWith("main-");
    if (!isNotch) return;

    invoke("setup_shelf_drop").catch(() => {});

    const unlistens: Promise<() => void>[] = [
      listen<{ label: string; paths?: string[]; text?: string; position?: NotchDragPosition }>(
        "shelf-drag-enter",
        (e) => {
          if (e.payload.label === windowLabel) {
            setDropActive(true);
            setDragPosition(e.payload.position ?? null);
            setDragFileCount(e.payload.paths?.length ?? 0);
            cbRef.current.onDragEnter({
              paths: e.payload.paths,
              text: e.payload.text,
              position: e.payload.position,
            });
          }
        }
      ),
      listen<{ label: string; position?: NotchDragPosition }>("shelf-drag-over", (e) => {
        if (e.payload.label === windowLabel) {
          setDragPosition(e.payload.position ?? null);
        }
      }),
      listen<{ label: string }>("shelf-drag-leave", (e) => {
        if (e.payload.label === windowLabel) {
          setDropActive(false);
          setDragPosition(null);
          setDragFileCount(0);
          cbRef.current.onDragLeave();
        }
      }),
      listen<{ label: string; paths?: string[]; text?: string; position?: NotchDragPosition }>(
        "shelf-drag-drop",
        (e) => {
          setDropActive(false);
          setDragPosition(null);
          setDragFileCount(0);
          if (e.payload.label === windowLabel) {
            cbRef.current.onDrop({
              paths: e.payload.paths,
              text: e.payload.text,
              position: e.payload.position,
            });
          }
        }
      ),
    ];

    return () => {
      unlistens.forEach((u) => u.then((fn) => fn()));
    };
  }, [enabled, windowLabel]);

  return { dropActive, dragPosition, dragFileCount };
}
