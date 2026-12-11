import "./preview.css";
import { installTauriMock, emitMockEvent } from "./mockTauri";

const win = window as unknown as Record<string, unknown>;
win.__NECTAR_PREVIEW_HOST__ = true;

const params = new URLSearchParams(window.location.search);
const initialSurface = (params.get("surface") || "notch") as "notch" | "dock" | "orbit" | "settings" | "calendar" | "overlay";
const initialExpanded = params.get("expanded") !== "0";
const bare = params.get("bare") === "1";
const themeParam = (params.get("theme") === "light" ? "light" : "dark") as "dark" | "light";
const wallParam = params.get("wall") || (themeParam === "light" ? "seaday" : "abyssal");

// Install Tauri mock BEFORE importing Nectar surfaces
installTauriMock({ surface: initialSurface, theme: themeParam });

// Apply Dynamic Fluid Ribbon theme defaults cleanly on html
document.documentElement.classList.add("style-liquid");
if (themeParam === "light") document.documentElement.classList.add("light-mode");

import React, { useEffect, useState } from "react";
import ReactDOM from "react-dom/client";
import { MotionConfig } from "framer-motion";
import { ShellErrorBoundary } from "../components/ShellErrorBoundary";

const NotchApp = React.lazy(() => import("../App"));
const DockApp = React.lazy(() => import("../Dock"));
const SettingsSurface = React.lazy(() => import("../Settings").then((m) => ({ default: m.SettingsApp })));
const CalendarSurface = React.lazy(() => import("../Calendar").then((m) => ({ default: m.CalendarWindow })));
const OverlaySurface = React.lazy(() => import("../Overlay").then((m) => ({ default: m.OverlayApp })));
const OrbitSurface = React.lazy(() => import("../orbit-main").then((m) => ({ default: m.Orbit })));

function PreviewHarness() {
  const [surface] = useState<typeof initialSurface>(initialSurface);

  useEffect(() => {
    if (surface === "overlay") {
      const fire = () => {
        emitMockEvent("hud-volume-edge-hover", true);
        emitMockEvent("hud-volume-change", { volume: 0.68, is_muted: false });
      };
      const t1 = setTimeout(fire, 350);
      const t2 = setTimeout(fire, 850);
      return () => {
        clearTimeout(t1);
        clearTimeout(t2);
      };
    }
    if (surface === "notch" && initialExpanded) {
      const t = setTimeout(() => {
        emitMockEvent("native-notifications-sync", [
          {
            id: "notif-1",
            app_name: "GitHub",
            title: "Windows CI Passed",
            body: "nectar-premium-ui built Nectar-Dev.exe in 4m 18s",
            native_id: 1001,
            timestamp_ms: Date.now() - 120_000,
          },
          {
            id: "notif-2",
            app_name: "Messages",
            title: "Security Verification",
            body: "Your one-time verification code is 482910. Expires in 10 minutes.",
            native_id: 1002,
            timestamp_ms: Date.now() - 240_000,
          },
          {
            id: "notif-3",
            app_name: "Discord",
            title: "Rohan · #software",
            body: "Can we test the new telemetry dashboard at 6 PM?",
            native_id: 1003,
            timestamp_ms: Date.now() - 540_000,
          },
        ]);
        emitMockEvent("clipboard-updated", "Meeting notes: Dynamic Fluid Ribbon dock curve");
        emitMockEvent("clipboard-updated", "#18B8C0 — Aqua Sea-Glass");
        emitMockEvent("clipboard-updated", "https://github.com/Catsarepro21/Nectar");
      }, 350);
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
    <div className="preview-stage" data-preview-surface={surface} data-wallpaper={wallParam}>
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

          {surface === "orbit" && (
            <div className="preview-orbit-stage">
              <ShellErrorBoundary surfaceName="Orbit">
                <OrbitSurface />
              </ShellErrorBoundary>
            </div>
          )}
        </React.Suspense>
      </MotionConfig>

      {!bare && (
        <div className="preview-switcher" role="toolbar" aria-label="Nectar Surface Switcher">
          {(["notch", "dock", "orbit", "settings", "calendar", "overlay"] as const).map((s) => (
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
