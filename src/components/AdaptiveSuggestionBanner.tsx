import { invoke } from "@tauri-apps/api/core";
import { listen } from "@tauri-apps/api/event";
import { openUrl } from "@tauri-apps/plugin-opener";
import { Lock, Sparkles, X } from "lucide-react";
import { useCallback, useEffect, useRef, useState } from "react";
import { useT } from "../i18n";
import "./panels.css";
import {
  type ActivityMappingMap,
  type ActivityName,
  canTriggerSignalRgbEffect,
  clampCooldownSeconds,
  DASHBOARD_TARGETS,
  type DashboardTarget,
  parseAdaptiveMappings,
  shouldSurfaceSuggestion,
} from "../adaptive/adaptiveConfig";
import { setVisibleInterval } from "../hooks/visibleInterval";
import { buildSignalRgbEffectUrl } from "../integrations/signalrgbUrls";

interface AdaptiveSuggestionBannerProps {
  visible?: boolean;
  currentMode: string;
  isFullscreen: boolean;
  mediaPlaying: boolean;
  onSelectDashboard: (target: DashboardTarget) => void;
}

interface AdaptiveSnapshot {
  activity: ActivityName;
  confidence: number;
  source: string;
  manualOverride: ActivityName | null;
}

export function AdaptiveSuggestionBanner({
  visible = true,
  currentMode,
  isFullscreen,
  mediaPlaying,
  onSelectDashboard,
}: AdaptiveSuggestionBannerProps) {
  const t = useT();
  const [enabled, setEnabled] = useState(
    () => localStorage.getItem("nectar-adaptive-enabled") === "true",
  );
  const [mode, setMode] = useState<"suggestion-only" | "assisted-lighting">(
    () =>
      localStorage.getItem("nectar-adaptive-mode") === "assisted-lighting"
        ? "assisted-lighting"
        : "suggestion-only",
  );
  const [cooldownSec, setCooldownSec] = useState(() =>
    clampCooldownSeconds(
      Number(localStorage.getItem("nectar-adaptive-cooldown") || 45),
    ),
  );
  const [mappings, setMappings] = useState<ActivityMappingMap>(() =>
    parseAdaptiveMappings(localStorage.getItem("nectar-adaptive-mappings")),
  );
  const [suggestion, setSuggestion] = useState<{
    activity: ActivityName;
    target: DashboardTarget;
    confidence: number;
  } | null>(null);

  const lastSuggestedActRef = useRef<string | null>(null);
  const lastSuggestionAtRef = useRef<number>(0);
  const lastAppliedEffectRef = useRef<string | null>(null);
  const lastEffectAtRef = useRef<number>(0);
  const inFlight = useRef(false);

  useEffect(() => {
    const u1 = listen<{
      enabled?: boolean;
      mode?: string;
      cooldownSec?: number;
    }>("adaptive-config-changed", (ev) => {
      if (typeof ev.payload?.enabled === "boolean")
        setEnabled(ev.payload.enabled);
      if (
        ev.payload?.mode === "assisted-lighting" ||
        ev.payload?.mode === "suggestion-only"
      ) {
        setMode(ev.payload.mode);
      }
      if (typeof ev.payload?.cooldownSec === "number") {
        setCooldownSec(clampCooldownSeconds(ev.payload.cooldownSec));
      }
    });
    const u2 = listen<ActivityMappingMap>("adaptive-mappings-changed", (ev) => {
      if (ev.payload) setMappings(ev.payload);
    });
    const u3 = listen<{ activity?: string | null }>(
      "adaptive-override-changed",
      () => {
        setSuggestion(null);
      },
    );
    return () => {
      u1.then((f) => f());
      u2.then((f) => f());
      u3.then((f) => f());
    };
  }, []);

  const evaluate = useCallback(
    async (isCurrent: () => boolean) => {
      if (!enabled || isFullscreen) {
        setSuggestion(null);
        return;
      }
      if (inFlight.current || document.hidden) return;
      inFlight.current = true;
      try {
        const snap = await invoke<AdaptiveSnapshot>(
          "evaluate_adaptive_context",
          {
            mediaPlaying,
            isFullscreen,
          },
        );
        if (!isCurrent() || document.hidden) return;
        if (
          snap.source === "abstain" ||
          snap.manualOverride ||
          !Number.isFinite(snap.confidence) ||
          snap.confidence < 0.8
        ) {
          setSuggestion(null);
          return;
        }
        setSuggestion((prev) =>
          prev && prev.activity !== snap.activity ? null : prev,
        );
        const mapping = mappings[snap.activity];
        if (!mapping) return;
        const now = Date.now();

        if (
          shouldSurfaceSuggestion({
            enabled,
            activity: snap.activity,
            confidence: snap.confidence,
            source: snap.source,
            manualOverride: snap.manualOverride,
            currentDashboard: currentMode,
            targetDashboard: mapping.dashboard,
            lastSuggestedActivity: lastSuggestedActRef.current,
            lastSuggestionAtMs: lastSuggestionAtRef.current,
            nowMs: now,
            cooldownSeconds: cooldownSec,
            isFullscreen,
          })
        ) {
          lastSuggestedActRef.current = snap.activity;
          lastSuggestionAtRef.current = now;
          setSuggestion({
            activity: snap.activity,
            target: mapping.dashboard,
            confidence: snap.confidence,
          });
        }

        // Optional SignalRGB effect actuation (strictly opted-in, cooldown + dedupe guarded).
        // Automatic fan control is intentionally never invoked.
        if (
          localStorage.getItem("nectar-int-signalrgb-enabled") === "true" &&
          canTriggerSignalRgbEffect({
            enabled,
            mode,
            effectName: mapping.signalRgbEffect,
            lastAppliedEffect: lastAppliedEffectRef.current,
            lastEffectAtMs: lastEffectAtRef.current,
            nowMs: now,
            cooldownSeconds: cooldownSec,
            manualOverride: snap.manualOverride,
          })
        ) {
          lastAppliedEffectRef.current = mapping.signalRgbEffect;
          lastEffectAtRef.current = now;
          const url = buildSignalRgbEffectUrl(mapping.signalRgbEffect);
          if (url) {
            void openUrl(url).catch(() => {});
          }
        }
      } catch {
        // Silent fail — never interrupt the user
      } finally {
        inFlight.current = false;
      }
    },
    [
      enabled,
      isFullscreen,
      mediaPlaying,
      mappings,
      currentMode,
      cooldownSec,
      mode,
    ],
  );

  // Low-overhead evaluation: runs only when opted in, on state changes or every 30s while visible.
  useEffect(() => {
    if (!enabled) {
      setSuggestion(null);
      return;
    }
    let active = true;
    const isCurrent = () => active;
    void evaluate(isCurrent);
    const id = setVisibleInterval(() => {
      void evaluate(isCurrent);
    }, 30_000);
    return () => {
      active = false;
      window.clearInterval(id);
    };
  }, [enabled, evaluate]);

  if (!visible || !enabled || !suggestion || isFullscreen) return null;

  const targetLabel =
    DASHBOARD_TARGETS.find((d) => d.id === suggestion.target)?.label ??
    suggestion.target;

  return (
    <div
      onKeyDown={(e) => e.stopPropagation()}
      className="adaptive-island-banner liquid-glass-panel"
      onClick={(e) => e.stopPropagation()}
      role="status"
    >
      <Sparkles size={12} className="adaptive-island-icon" />
      <span className="adaptive-island-text">
        <strong>{suggestion.activity}</strong> · {targetLabel}?
      </span>
      <button
        type="button"
        className="adaptive-island-btn adaptive-island-btn--accept"
        onClick={() => {
          onSelectDashboard(suggestion.target);
          setSuggestion(null);
        }}
      >
        {t("adaptive.openSuggested")}
      </button>
      <button
        type="button"
        className="adaptive-island-icon-btn"
        title={t("adaptive.lockOverride")}
        aria-label={t("adaptive.lockOverride")}
        onClick={() => {
          void invoke("set_adaptive_override", {
            activity: suggestion.activity,
          }).catch(() => {});
          setSuggestion(null);
        }}
      >
        <Lock size={10} />
      </button>
      <button
        type="button"
        className="adaptive-island-icon-btn"
        title={t("adaptive.dismiss")}
        aria-label={t("adaptive.dismiss")}
        onClick={() => setSuggestion(null)}
      >
        <X size={10} />
      </button>
    </div>
  );
}
