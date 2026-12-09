import { useCallback, useEffect, useState } from "react";
import { invoke } from "@tauri-apps/api/core";
import { emit } from "@tauri-apps/api/event";
import {
  AlertTriangle,
  Sparkles,
  RefreshCw,
  Lock,
  Unlock,
  ShieldAlert,
  ShieldCheck,
  RotateCcw,
  Copy,
  Check,
  Database,
  Sliders,
  X,
} from "lucide-react";
import { useT } from "../i18n";
import {
  ALL_ACTIVITIES,
  DASHBOARD_TARGETS,
  clampCooldownSeconds,
  parseAdaptiveMappings,
  type ActivityMappingMap,
  type ActivityName,
  type DashboardTarget,
} from "../adaptive/adaptiveConfig";

interface CoarseSignals {
  appCategoryBin: number;
  cpuBand: number;
  gpuBand: number;
  fullscreen: boolean;
  idleBand: number;
  mediaPlaying: boolean;
  timeBucket: number;
}

interface AdaptiveStateSnapshot {
  activity: ActivityName;
  confidence: number;
  source: "model" | "rules" | "manual-override" | "abstain" | string;
  nextActivity: ActivityName | null;
  nextConfidence: number | null;
  manualOverride: ActivityName | null;
  totalSamples: number;
  classCounts: [string, number][];
  persistenceEnabled: boolean;
  fanControlAutoAllowed: boolean;
  signals: CoarseSignals;
  updatedAtMs: number;
}

export function AdaptiveTab() {
  const t = useT();
  const [enabled, setEnabled] = useState(
    () => localStorage.getItem("nectar-adaptive-enabled") === "true",
  );
  const [mode, setMode] = useState<"suggestion-only" | "assisted-lighting">(() =>
    localStorage.getItem("nectar-adaptive-mode") === "assisted-lighting"
      ? "assisted-lighting"
      : "suggestion-only",
  );
  const [cooldownSec, setCooldownSec] = useState(() =>
    clampCooldownSeconds(Number(localStorage.getItem("nectar-adaptive-cooldown") || 45)),
  );
  const [mappings, setMappings] = useState<ActivityMappingMap>(() =>
    parseAdaptiveMappings(localStorage.getItem("nectar-adaptive-mappings")),
  );
  const [state, setState] = useState<AdaptiveStateSnapshot | null>(null);
  const [busy, setBusy] = useState(false);
  const [feedbackNotice, setFeedbackNotice] = useState<string | null>(null);
  const [copiedModel, setCopiedModel] = useState(false);
  const [configError, setConfigError] = useState<{ message: string; retry?: () => void } | null>(null);
  const [detectionError, setDetectionError] = useState<{ message: string; retry?: () => void } | null>(null);
  const [mappingsError, setMappingsError] = useState<{ message: string; retry?: () => void } | null>(null);
  const [modelError, setModelError] = useState<{ message: string; retry?: () => void } | null>(null);

  const loadState = useCallback(async (evaluateNow: boolean) => {
    setBusy(true);
    setDetectionError(null);
    try {
      const snap = evaluateNow
        ? await invoke<AdaptiveStateSnapshot>("evaluate_adaptive_context", {
            mediaPlaying: false,
            isFullscreen: false,
          })
        : await invoke<AdaptiveStateSnapshot>("get_adaptive_state");
      setState(snap);
    } catch {
      setDetectionError({
        message: t("adaptive.error.load"),
        retry: () => void loadState(evaluateNow),
      });
    } finally {
      setBusy(false);
    }
  }, [t]);

  useEffect(() => {
    void loadState(enabled);
  }, [enabled, loadState]);

  const persistSetting = (
    key: string,
    value: string,
    setErr: (err: { message: string; retry?: () => void } | null) => void,
    retry: () => void,
  ) => {
    setErr(null);
    invoke("save_setting", { key, value }).catch(() => {
      setErr({ message: t("adaptive.error.save"), retry });
    });
  };

  const toggleEnabled = () => {
    const next = !enabled;
    setEnabled(next);
    localStorage.setItem("nectar-adaptive-enabled", String(next));
    persistSetting(
      "nectar-adaptive-enabled",
      String(next),
      setConfigError,
      () => persistSetting("nectar-adaptive-enabled", String(next), setConfigError, () => {}),
    );
    emit("adaptive-config-changed", { enabled: next, mode, cooldownSec }).catch(() => {});
  };

  const changeMode = (next: "suggestion-only" | "assisted-lighting") => {
    setMode(next);
    localStorage.setItem("nectar-adaptive-mode", next);
    persistSetting(
      "nectar-adaptive-mode",
      next,
      setConfigError,
      () => persistSetting("nectar-adaptive-mode", next, setConfigError, () => {}),
    );
    emit("adaptive-config-changed", { enabled, mode: next, cooldownSec }).catch(() => {});
  };

  const changeCooldown = (raw: number) => {
    const clamped = clampCooldownSeconds(raw);
    setCooldownSec(clamped);
    if (localStorage.getItem("nectar-adaptive-cooldown") === String(clamped)) return;
    localStorage.setItem("nectar-adaptive-cooldown", String(clamped));
    persistSetting(
      "nectar-adaptive-cooldown",
      String(clamped),
      setMappingsError,
      () => persistSetting("nectar-adaptive-cooldown", String(clamped), setMappingsError, () => {}),
    );
    emit("adaptive-config-changed", { enabled, mode, cooldownSec: clamped }).catch(() => {});
  };

  const updateMapping = (act: ActivityName, patch: Partial<{ dashboard: DashboardTarget; signalRgbEffect: string }>) => {
    const next: ActivityMappingMap = {
      ...mappings,
      [act]: { ...mappings[act], ...patch },
    };
    setMappings(next);
    const serialized = JSON.stringify(next);
    if (localStorage.getItem("nectar-adaptive-mappings") === serialized) return;
    localStorage.setItem("nectar-adaptive-mappings", serialized);
    persistSetting(
      "nectar-adaptive-mappings",
      serialized,
      setMappingsError,
      () => persistSetting("nectar-adaptive-mappings", serialized, setMappingsError, () => {}),
    );
    emit("adaptive-mappings-changed", next).catch(() => {});
  };

  const handleFeedback = async (label: ActivityName) => {
    setDetectionError(null);
    try {
      const snap = await invoke<AdaptiveStateSnapshot>("submit_adaptive_feedback", {
        label,
        confirmTransition: true,
      });
      setState(snap);
      setFeedbackNotice(t("adaptive.trainedNotice", { activity: label }));
      window.setTimeout(() => setFeedbackNotice(null), 2500);
    } catch {
      setDetectionError({
        message: t("adaptive.error.feedback"),
        retry: () => void handleFeedback(label),
      });
    }
  };

  const handleOverride = async (activity: ActivityName | null) => {
    setDetectionError(null);
    try {
      const snap = await invoke<AdaptiveStateSnapshot>("set_adaptive_override", { activity });
      setState(snap);
      emit("adaptive-override-changed", { activity }).catch(() => {});
    } catch {
      setDetectionError({
        message: t("adaptive.error.override"),
        retry: () => void handleOverride(activity),
      });
    }
  };

  const togglePersistence = async () => {
    if (!state) return;
    const next = !state.persistenceEnabled;
    setModelError(null);
    localStorage.setItem("nectar-adaptive-persist-model", String(next));
    try {
      await invoke("save_setting", { key: "nectar-adaptive-persist-model", value: String(next) });
      const snap = await invoke<AdaptiveStateSnapshot>("set_adaptive_persistence", { enabled: next });
      setState(snap);
    } catch {
      setModelError({
        message: t("adaptive.error.persistence"),
        retry: () => void togglePersistence(),
      });
    }
  };

  const handleResetModel = async () => {
    setModelError(null);
    try {
      const snap = await invoke<AdaptiveStateSnapshot>("reset_adaptive_model");
      setState(snap);
      setFeedbackNotice(t("adaptive.modelResetNotice"));
      window.setTimeout(() => setFeedbackNotice(null), 2500);
    } catch {
      setModelError({
        message: t("adaptive.error.resetModel"),
        retry: () => void handleResetModel(),
      });
    }
  };

  const handleExportModel = async () => {
    setModelError(null);
    try {
      const json = await invoke<string>("export_adaptive_model");
      await navigator.clipboard.writeText(json);
      setCopiedModel(true);
      window.setTimeout(() => setCopiedModel(false), 2000);
    } catch {
      setModelError({
        message: t("adaptive.error.exportModel"),
        retry: () => void handleExportModel(),
      });
    }
  };

  const confPct = state ? Math.round(state.confidence * 100) : 0;

  return (
    <div className="perf-tab adaptive-tab">
      {/* Header & Opt-In Master Control */}
      <div className="perf-header-bar liquid-glass-panel">
        <div className="perf-header-info">
          <div className="perf-header-title">
            <Sparkles size={16} />
            <span>{t("adaptive.title")}</span>
          </div>
          <div className="perf-header-sub">{t("adaptive.subtitle")}</div>
        </div>
        <label className="toggle-switch">
          <input type="checkbox" checked={enabled} onChange={toggleEnabled} />
          <span className="toggle-slider" />
        </label>
      </div>

      {/* Mode Selection + Thermal Safety Lock */}
      <div className="adaptive-mode-grid">
        <button
          type="button"
          className={`perf-profile-card liquid-glass-panel${mode === "suggestion-only" ? " perf-profile-card--active" : ""}`}
          onClick={() => changeMode("suggestion-only")}
        >
          <div className="perf-profile-name">{t("adaptive.mode.suggestionOnly")}</div>
          <div className="perf-profile-desc">{t("adaptive.mode.suggestionOnlyDesc")}</div>
        </button>
        <button
          type="button"
          className={`perf-profile-card liquid-glass-panel${mode === "assisted-lighting" ? " perf-profile-card--active" : ""}`}
          onClick={() => changeMode("assisted-lighting")}
        >
          <div className="perf-profile-name">{t("adaptive.mode.assistedLighting")}</div>
          <div className="perf-profile-desc">{t("adaptive.mode.assistedLightingDesc")}</div>
        </button>
      </div>

      {configError && (
        <div className="settings-inline-alert" role="alert">
          <div className="settings-inline-alert-body">
            <AlertTriangle size={13} aria-hidden="true" />
            <span>{configError.message}</span>
          </div>
          <div className="settings-inline-alert-actions">
            {configError.retry && (
              <button type="button" className="settings-inline-retry-btn" onClick={configError.retry}>
                {t("common.retry")}
              </button>
            )}
            <button
              type="button"
              className="settings-inline-dismiss-btn"
              onClick={() => setConfigError(null)}
              aria-label={t("common.dismiss")}
            >
              <X size={11} />
            </button>
          </div>
        </div>
      )}

      <div className="perf-alert-card liquid-glass-panel perf-alert-card--warn">
        <ShieldAlert size={15} />
        <div>
          <div className="perf-alert-title">{t("adaptive.fanSafetyTitle")}</div>
          <div className="perf-alert-detail">{t("adaptive.fanSafetyDesc")}</div>
        </div>
      </div>

      {/* Current Activity Detection & Confidence */}
      <div className="setting-group-label">{t("adaptive.detectionTitle")}</div>
      <div className="adaptive-status-card liquid-glass-panel">
        <div className="adaptive-status-top">
          <div>
            <div className="adaptive-activity-row">
              <span className="adaptive-activity-name">{state?.activity ?? "General"}</span>
              <span className="perf-status-badge perf-status-badge--idle">
                {state?.source ?? "abstain"}
              </span>
            </div>
            <div className="adaptive-conf-label">
              {t("adaptive.confidenceScore", { pct: String(confPct) })}
              {state?.nextActivity && (
                <span> · {t("adaptive.nextPredicted", { activity: state.nextActivity })}</span>
              )}
            </div>
          </div>
          <div className="perf-header-actions">
            <button
              type="button"
              className="perf-pill-btn"
              disabled={busy}
              onClick={() => void loadState(true)}
            >
              <RefreshCw size={12} />
              <span>{t("adaptive.refresh")}</span>
            </button>
            {state?.manualOverride ? (
              <button
                type="button"
                className="perf-pill-btn perf-pill-btn--active"
                onClick={() => void handleOverride(null)}
              >
                <Unlock size={12} />
                <span>{t("adaptive.releaseOverride")}</span>
              </button>
            ) : (
              <button
                type="button"
                className="perf-pill-btn"
                onClick={() => void handleOverride(state?.activity ?? "General")}
              >
                <Lock size={12} />
                <span>{t("adaptive.lockOverride")}</span>
              </button>
            )}
          </div>
        </div>

        <div className="perf-progress-track">
          <div className="perf-progress-fill" style={{ width: `${confPct}%` }} />
        </div>

        {state && (
          <div className="adaptive-signals-row">
            <span>CPU band {state.signals.cpuBand}/4</span>
            <span>GPU band {state.signals.gpuBand}/4</span>
            <span>{state.signals.fullscreen ? "Fullscreen" : "Windowed"}</span>
            <span>{state.signals.mediaPlaying ? "Media active" : "No media"}</span>
            <span>Time bucket {state.signals.timeBucket}/7</span>
          </div>
        )}

        {/* 1-Click Manual Correction & Incremental Local Training */}
        <div className="adaptive-train-block">
          <div className="adaptive-train-label">{t("adaptive.correctPrompt")}</div>
          <div className="adaptive-chip-row">
            {ALL_ACTIVITIES.map((act) => (
              <button
                key={act}
                type="button"
                className={`perf-pill-btn${state?.activity === act ? " perf-pill-btn--active" : ""}`}
                onClick={() => void handleFeedback(act)}
              >
                {act}
              </button>
            ))}
          </div>
          {feedbackNotice && <div className="adaptive-feedback-toast">{feedbackNotice}</div>}
        </div>

        {detectionError && (
          <div className="settings-inline-alert" role="alert">
            <div className="settings-inline-alert-body">
              <AlertTriangle size={13} aria-hidden="true" />
              <span>{detectionError.message}</span>
            </div>
            <div className="settings-inline-alert-actions">
              {detectionError.retry && (
                <button type="button" className="settings-inline-retry-btn" onClick={detectionError.retry}>
                  {t("common.retry")}
                </button>
              )}
              <button
                type="button"
                className="settings-inline-dismiss-btn"
                onClick={() => setDetectionError(null)}
                aria-label={t("common.dismiss")}
              >
                <X size={11} />
              </button>
            </div>
          </div>
        )}
      </div>

      {/* Custom Activity-to-Dashboard & SignalRGB Mappings */}
      <div className="setting-group-label setting-group-label--spaced">{t("adaptive.mappingsTitle")}</div>
      <div className="perf-table-wrap liquid-glass-panel">
        <div className="adaptive-cooldown-row">
          <span className="adaptive-cooldown-label">
            <Sliders size={12} />
            {t("adaptive.cooldownLabel", { sec: String(cooldownSec) })}
          </span>
          <input
            type="range"
            min={15}
            max={300}
            step={5}
            value={cooldownSec}
            onChange={(e) => setCooldownSec(clampCooldownSeconds(Number(e.target.value)))}
            onBlur={(e) => changeCooldown(Number(e.target.value))}
            onPointerUp={(e) => changeCooldown(Number(e.currentTarget.value))}
            onKeyUp={(e) => changeCooldown(Number(e.currentTarget.value))}
          />
        </div>
        <table className="perf-table">
          <thead>
            <tr>
              <th>{t("adaptive.colActivity")}</th>
              <th>{t("adaptive.colDashboard")}</th>
              <th>{t("adaptive.colSignalRgb")}</th>
            </tr>
          </thead>
          <tbody>
            {ALL_ACTIVITIES.map((act) => (
              <tr key={act}>
                <td className="perf-td-name">{act}</td>
                <td>
                  <select
                    className="adaptive-select"
                    value={mappings[act].dashboard}
                    onChange={(e) =>
                      updateMapping(act, { dashboard: e.target.value as DashboardTarget })
                    }
                  >
                    {DASHBOARD_TARGETS.map((d) => (
                      <option key={d.id} value={d.id}>
                        {d.label}
                      </option>
                    ))}
                  </select>
                </td>
                <td>
                  <input
                    type="text"
                    className="adaptive-effect-input"
                    value={mappings[act].signalRgbEffect}
                    placeholder={t("adaptive.effectPlaceholder")}
                    maxLength={64}
                    onChange={(e) => { const value = e.target.value; setMappings((prev) => ({ ...prev, [act]: { ...prev[act], signalRgbEffect: value } })); }}
                    onBlur={(e) => updateMapping(act, { signalRgbEffect: e.target.value.trim() })}
                  />
                </td>
              </tr>
            ))}
          </tbody>
        </table>
      </div>

      {mappingsError && (
        <div className="settings-inline-alert" role="alert">
          <div className="settings-inline-alert-body">
            <AlertTriangle size={13} aria-hidden="true" />
            <span>{mappingsError.message}</span>
          </div>
          <div className="settings-inline-alert-actions">
            {mappingsError.retry && (
              <button type="button" className="settings-inline-retry-btn" onClick={mappingsError.retry}>
                {t("common.retry")}
              </button>
            )}
            <button
              type="button"
              className="settings-inline-dismiss-btn"
              onClick={() => setMappingsError(null)}
              aria-label={t("common.dismiss")}
            >
              <X size={11} />
            </button>
          </div>
        </div>
      )}

      {/* Bounded Local Model Persistence & Privacy */}
      <div className="setting-group-label setting-group-label--spaced">{t("adaptive.modelTitle")}</div>
      <div className="perf-bench-card liquid-glass-panel">
        <div className="perf-bench-controls">
          <div className="perf-header-info">
            <div className="perf-worker-name">
              <Database size={13} />
              <span>{t("adaptive.persistLabel")}</span>
            </div>
            <div className="perf-worker-detail">
              {t("adaptive.persistDesc", { samples: String(state?.totalSamples ?? 0) })}
            </div>
          </div>
          <label className="toggle-switch">
            <input
              type="checkbox"
              checked={state?.persistenceEnabled ?? false}
              onChange={() => void togglePersistence()}
            />
            <span className="toggle-slider" />
          </label>
        </div>

        <div className="perf-header-actions">
          <button type="button" className="perf-pill-btn" onClick={() => void handleExportModel()}>
            {copiedModel ? <Check size={12} /> : <Copy size={12} />}
            <span>{copiedModel ? t("perf.copied") : t("adaptive.exportModel")}</span>
          </button>
          <button type="button" className="perf-pill-btn perf-pill-btn--danger" onClick={() => void handleResetModel()}>
            <RotateCcw size={12} />
            <span>{t("adaptive.resetModel")}</span>
          </button>
        </div>

        {modelError && (
          <div className="settings-inline-alert" role="alert">
            <div className="settings-inline-alert-body">
              <AlertTriangle size={13} aria-hidden="true" />
              <span>{modelError.message}</span>
            </div>
            <div className="settings-inline-alert-actions">
              {modelError.retry && (
                <button type="button" className="settings-inline-retry-btn" onClick={modelError.retry}>
                  {t("common.retry")}
                </button>
              )}
              <button
                type="button"
                className="settings-inline-dismiss-btn"
                onClick={() => setModelError(null)}
                aria-label={t("common.dismiss")}
              >
                <X size={11} />
              </button>
            </div>
          </div>
        )}

        <div className="perf-healthy-banner" style={{ padding: "8px 10px" }}>
          <ShieldCheck size={14} />
          <span>{t("adaptive.privacyPledge")}</span>
        </div>
      </div>
    </div>
  );
}
