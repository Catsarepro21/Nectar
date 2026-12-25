import { useEffect, useState } from "react";
import { getCurrentWebviewWindow } from "@tauri-apps/api/webviewWindow";
import { useT } from "../i18n";
import "./WindowControls.css";

export function WindowControls() {
  const t = useT();
  const [focused, setFocused] = useState(true);
  const [maximized, setMaximized] = useState(false);

  useEffect(() => {
    const win = getCurrentWebviewWindow();
    win.isMaximized().then(setMaximized).catch(() => {});
    const unlistenFocus = win.onFocusChanged(({ payload }) => setFocused(payload));
    const unlistenResize = win.onResized(() => {
      win.isMaximized().then(setMaximized).catch(() => {});
    });
    return () => {
      unlistenFocus.then((fn) => fn());
      unlistenResize.then((fn) => fn());
    };
  }, []);

  const win = getCurrentWebviewWindow();

  return (
    <div className={`wc wc-win11${focused ? "" : " blurred"}`} role="group" aria-label="Window controls">
      <button
        type="button"
        className="wc-btn minimize"
        aria-label={t("window.minimize")}
        title={t("window.minimize")}
        onClick={() => win.minimize().catch(() => {})}
      >
        <svg width="10" height="10" viewBox="0 0 10 10" aria-hidden="true">
          <line x1="1" y1="5" x2="9" y2="5" stroke="currentColor" strokeWidth="1.2" strokeLinecap="round" />
        </svg>
      </button>
      <button
        type="button"
        className="wc-btn maximize"
        aria-label={maximized ? "Restore" : "Maximize"}
        title={maximized ? "Restore" : "Maximize"}
        onClick={() => win.toggleMaximize().then(() => win.isMaximized().then(setMaximized)).catch(() => {})}
      >
        {maximized ? (
          <svg width="10" height="10" viewBox="0 0 10 10" aria-hidden="true">
            <rect x="2.5" y="1.5" width="6" height="6" rx="1" fill="none" stroke="currentColor" strokeWidth="1.1" />
            <rect x="1.5" y="2.5" width="6" height="6" rx="1" fill="none" stroke="currentColor" strokeWidth="1.1" />
          </svg>
        ) : (
          <svg width="10" height="10" viewBox="0 0 10 10" aria-hidden="true">
            <rect x="1.5" y="1.5" width="7" height="7" rx="1.2" fill="none" stroke="currentColor" strokeWidth="1.15" />
          </svg>
        )}
      </button>
      <button
        type="button"
        className="wc-btn close"
        aria-label={t("window.close")}
        title={t("window.close")}
        onClick={() => win.hide().catch(() => {})}
      >
        <svg width="10" height="10" viewBox="0 0 10 10" aria-hidden="true">
          <path d="M1.75 1.75L8.25 8.25M8.25 1.75L1.75 8.25" stroke="currentColor" strokeWidth="1.2" strokeLinecap="round" />
        </svg>
      </button>
    </div>
  );
}
