import { useEffect, useRef, type RefObject } from "react";
import { invoke } from "@tauri-apps/api/core";

export type WindowKeyboardFocusPayload = {
  enabled: boolean;
};

const activeConsumers = new Set<symbol>();

/**
 * Typed wrapper around the native `set_window_keyboard_focus` Tauri command.
 * Always passes `{ enabled: boolean }` matching `src-tauri/src/commands.rs`.
 */
export function setWindowKeyboardFocus(enabled: boolean): Promise<void> {
  const payload: WindowKeyboardFocusPayload = { enabled };
  return invoke("set_window_keyboard_focus", payload).then(
    () => undefined,
    () => undefined,
  );
}

/**
 * Acquires native keyboard focus for a consumer token in the current window.
 * Keeps `WS_EX_NOACTIVATE` cleared while at least one consumer is active.
 */
export function acquireWindowKeyboardFocus(token: symbol): Promise<void> {
  activeConsumers.add(token);
  return setWindowKeyboardFocus(true);
}

/**
 * Releases native keyboard focus for a consumer token in the current window.
 * Only re-applies `WS_EX_NOACTIVATE` (`enabled: false`) once the last active
 * consumer releases.
 */
export function releaseWindowKeyboardFocus(token: symbol): Promise<void> {
  const removed = activeConsumers.delete(token);
  if (!removed || activeConsumers.size > 0) {
    return Promise.resolve();
  }
  return setWindowKeyboardFocus(false);
}

export function getActiveKeyboardFocusCount(): number {
  return activeConsumers.size;
}

export function resetWindowKeyboardFocusForTest(): void {
  activeConsumers.clear();
}

export interface UseWindowKeyboardFocusOptions {
  /** Element to focus once native keyboard focus has been acquired. */
  focusRef?: RefObject<HTMLElement | null>;
  /** Select text if `focusRef` points to an input or textarea. */
  selectOnFocus?: boolean;
  /** Restore focus to the previously focused trigger element on close (default: true). */
  restoreFocus?: boolean;
}

/**
 * Acquires native keyboard focus while `active` is true, tracks overlapping
 * consumers per window so `WS_EX_NOACTIVATE` is only restored when the last
 * consumer closes, and returns focus to the trigger element on close.
 */
export function useWindowKeyboardFocus(
  active: boolean,
  options: UseWindowKeyboardFocusOptions = {},
): void {
  const { focusRef, selectOnFocus = false, restoreFocus = true } = options;
  const focusRefLatest = useRef(focusRef);
  focusRefLatest.current = focusRef;
  const selectOnFocusRef = useRef(selectOnFocus);
  selectOnFocusRef.current = selectOnFocus;
  const restoreFocusRef = useRef(restoreFocus);
  restoreFocusRef.current = restoreFocus;

  useEffect(() => {
    if (!active) return;

    const token = Symbol("window-keyboard-focus");
    const triggerEl =
      restoreFocusRef.current && document.activeElement instanceof HTMLElement
        ? document.activeElement
        : null;
    let cancelled = false;

    void acquireWindowKeyboardFocus(token).finally(() => {
      if (cancelled) return;
      const target = focusRefLatest.current?.current;
      if (target) {
        target.focus();
        if (
          selectOnFocusRef.current &&
          (target instanceof HTMLInputElement || target instanceof HTMLTextAreaElement)
        ) {
          target.select();
        }
      }
    });

    return () => {
      cancelled = true;
      void releaseWindowKeyboardFocus(token);
      if (
        restoreFocusRef.current &&
        triggerEl &&
        triggerEl.isConnected &&
        triggerEl !== document.body
      ) {
        triggerEl.focus();
      }
    };
  }, [active]);
}
