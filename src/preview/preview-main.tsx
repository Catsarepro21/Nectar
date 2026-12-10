import "./preview.css";
import { installTauriMock, emitMockEvent } from "./mockTauri";

const win = window as unknown as Record<string, unknown>;
win.__NECTAR_PREVIEW_HOST__ = true;

const params = new URLSearchParams(window.location.search);
const initialSurface = (params.get("surface") || "notch") as "notch" | "dock" | "settings" | "calendar" | "overlay";
const initialExpanded = params.get("expanded") !== "0";
const bare = params.get("bare") === "1";

// Install Tauri mock BEFORE importing Nectar surfaces
installTauriMock({ surface: initialSurface });

// Apply Liquid Glass dark theme defaults cleanly on html
document.documentElement.classList.add("style-liquid");

import React, { useEffect, useState } from "react";
import ReactDOM from "react-dom/client";
import { MotionConfig } from "framer-motion";
import { ShellErrorBoundary } from "../components/ShellErrorBoundary";

const NotchApp = React.lazy(() => import("../App"));
const DockApp = React.lazy(() => import("../Dock"));
const SettingsSurface = React.lazy(() => import("../Settings").then((m) => ({ default: m.SettingsApp })));
const CalendarSurface = React.lazy(() => import("../Calendar").then((m) => ({ default: m.CalendarWindow })));
const OverlaySurface = React.lazy(() => import("../Overlay").then((m) => ({ default: m.OverlayApp })));

function PreviewHarness() {
  const [surface] = useState<typeof initialSurface>(initialSurface);

  useEffect(() => {
    if (surface === "overlay") {
      const t = setTimeout(() => {
        emitMockEvent("volume-change", { volume: 68, muted: false });
      }, 280);
      return () => clearTimeout(t);
    }
    if (surface === "notch" && initialExpanded) {
      const t = setTimeout(() => {
        emitMockEvent("native-notification", {
          id: "notif-1",
          app_name: "GitHub",
          title: "Windows CI Passed",
          body: "nectar-premium-ui built Nectar-Dev.exe in 4m 18s",
          timestamp: Date.now() - 120_000,
        });
        emitMockEvent("native-notification", {
          id: "notif-2",
          app_name: "Messages",
          title: "Security Verification",
          body: "Your one-time verification code is 482910. Expires in 10 minutes.",
          timestamp: Date.now() - 240_000,
        });
        emitMockEvent("native-notification", {
          id: "notif-3",
          app_name: "Discord",
          title: "Rohan · #software",
          body: "Can we test the new telemetry dashboard at 6 PM?",
          timestamp: Date.now() - 540_000,
        });
      }, 300);
      return () => clearTimeout(t);
    }
  }, [surface]);

  const switchSurface = (next: typeof initialSurface) => {
    const nextUrl = new URL(window.location.href);
    nextUrl.searchParams.set("surface", next);
    nextUrl.searchParams.delete("tab");
    window.location.href = nextUrl.toString();
  };

  return (
    <div className="preview-stage" data-preview-surface={surface}>
      <MotionConfig reducedMotion="user">
        <React.Suspense fallback={null}>
          {surface === "notch" && (
            <div className="preview-surface-layer">
              <ShellErrorBoundary surfaceName="Notch">
                <NotchApp />
              </ShellErrorBoundary>
            </div>
          )}

          {surface === "dock" && (
            <div className="preview-dock-stage">
              <ShellErrorBoundary surfaceName="Dock">
                <DockApp />
              </ShellErrorBoundary>
            </div>
          )}

          {surface === "settings" && (
            <div className="preview-surface-layer preview-surface-layer--centered">
              <div className="preview-window-frame">
                <ShellErrorBoundary surfaceName="Settings">
                  <SettingsSurface />
                </ShellErrorBoundary>
              </div>
            </div>
          )}

          {surface === "calendar" && (
            <div className="preview-surface-layer preview-surface-layer--centered">
              <div className="preview-window-frame preview-window-frame--calendar">
                <ShellErrorBoundary surfaceName="Calendar">
                  <CalendarSurface />
                </ShellErrorBoundary>
              </div>
            </div>
          )}

          {surface === "overlay" && (
            <div className="preview-surface-layer">
              <ShellErrorBoundary surfaceName="Overlay">
                <OverlaySurface />
              </ShellErrorBoundary>
            </div>
          )}
        </React.Suspense>
      </MotionConfig>

      {!bare && (
        <div className="preview-switcher" role="toolbar" aria-label="Nectar Surface Switcher">
          {(["notch", "dock", "settings", "calendar", "overlay"] as const).map((s) => (
            <button
              key={s}
              type="button"
              className={surface === s ? "active" : ""}
              onClick={() => switchSurface(s)}
            >
              {s.charAt(0).toUpperCase() + s.slice(1)}
            </button>
          ))}
        </div>
      )}
    </div>
  );
}

ReactDOM.createRoot(document.getElementById("root") as HTMLElement).render(
  <React.StrictMode>
    <PreviewHarness />
  </React.StrictMode>
);
