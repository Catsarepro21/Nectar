import { useCallback, useEffect, useState } from "react";
import { invoke } from "@tauri-apps/api/core";
import { emit } from "@tauri-apps/api/event";
import {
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
  Activity,
} from "lucide-react";
import { useT } from "../i18n";
import { SettingSection } from "./SettingSection";
import { SettingRow } from "./SettingRow";
import { Dropdown } from "./Dropdown";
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

  const loadState = useCallback(async (evaluateNow: boolean) => {
    setBusy(true);
    try {
      const snap = evaluateNow
        ? await invoke<AdaptiveStateSnapshot>("evaluate_adaptive_context", {
            mediaPlaying: false,
            isFullscreen: false,
          })
        : await invoke<AdaptiveStateSnapshot>("get_adaptive_state");
      setState(snap);
    } catch {
      // Non-fatal
    } finally {
      setBusy(false);
    }
  }, []);

  useEffect(() => {
    void loadState(enabled);
  }, [enabled, loadState]);

  const toggleEnabled = () => {
    const next = !enabled;
    setEnabled(next);
    localStorage.setItem("nectar-adaptive-enabled", String(next));
    invoke("save_setting", { key: "nectar-adaptive-enabled", value: String(next) }).catch(() => {});
    emit("adaptive-config-changed", { enabled: next, mode, cooldownSec }).catch(() => {});
  };

  const changeMode = (next: "suggestion-only" | "assisted-lighting") => {
    setMode(next);
    localStorage.setItem("nectar-adaptive-mode", next);
    invoke("save_setting", { key: "nectar-adaptive-mode", value: next }).catch(() => {});
    emit("adaptive-config-changed", { enabled, mode: next, cooldownSec }).catch(() => {});
  };

  const changeCooldown = (raw: number) => {
    const clamped = clampCooldownSeconds(raw);
    setCooldownSec(clamped);
    if (localStorage.getItem("nectar-adaptive-cooldown") === String(clamped)) return;
    localStorage.setItem("nectar-adaptive-cooldown", String(clamped));
    invoke("save_setting", { key: "nectar-adaptive-cooldown", value: String(clamped) }).catch(() => {});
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
    invoke("save_setting", { key: "nectar-adaptive-mappings", value: serialized }).catch(() => {});
    emit("adaptive-mappings-changed", next).catch(() => {});
  };

  const handleFeedback = async (label: ActivityName) => {
    try {
      const snap = await invoke<AdaptiveStateSnapshot>("submit_adaptive_feedback", {
        label,
        confirmTransition: true,
      });
      setState(snap);
      setFeedbackNotice(t("adaptive.trainedNotice", { activity: label }));
      window.setTimeout(() => setFeedbackNotice(null), 2500);
    } catch {
      // ignore
    }
  };

  const handleOverride = async (activity: ActivityName | null) => {
    try {
      const snap = await invoke<AdaptiveStateSnapshot>("set_adaptive_override", { activity });
      setState(snap);
      emit("adaptive-override-changed", { activity }).catch(() => {});
    } catch {
      // ignore
    }
  };

  const togglePersistence = async () => {
    if (!state) return;
    const next = !state.persistenceEnabled;
    localStorage.setItem("nectar-adaptive-persist-model", String(next));
    invoke("save_setting", { key: "nectar-adaptive-persist-model", value: String(next) }).catch(() => {});
    try {
      const snap = await invoke<AdaptiveStateSnapshot>("set_adaptive_persistence", { enabled: next });
      setState(snap);
    } catch {
      // ignore
    }
  };

  const handleResetModel = async () => {
    try {
      const snap = await invoke<AdaptiveStateSnapshot>("reset_adaptive_model");
      setState(snap);
      setFeedbackNotice(t("adaptive.modelResetNotice"));
      window.setTimeout(() => setFeedbackNotice(null), 2500);
    } catch {
      // ignore
    }
  };

  const handleExportModel = async () => {
    try {
      const json = await invoke<string>("export_adaptive_model");
      await navigator.clipboard.writeText(json);
      setCopiedModel(true);
      window.setTimeout(() => setCopiedModel(false), 2000);
    } catch {
      // ignore
    }
  };

  const confPct = state ? Math.round(state.confidence * 100) : 0;

  return (
    <div className="perf-tab adaptive-tab">
      {/* Section 1: Opt-In Master Control, Operating Mode, Thermal Safety Notice */}
      <SettingSection id="adaptive-core" title={t("adaptive.title")} defaultOpen>
        <SettingRow icon={Sparkles} label={t("adaptive.title")} desc={t("adaptive.subtitle")}>
          <label className="toggle-switch">
            <input type="checkbox" checked={enabled} onChange={toggleEnabled} />
            <span className="slider" />
          </label>
        </SettingRow>

        <SettingRow
          icon={Sliders}
          label="Operating Mode"
          desc={
            mode === "suggestion-only"
              ? t("adaptive.mode.suggestionOnlyDesc")
              : t("adaptive.mode.assistedLightingDesc")
          }
        >
          <Dropdown
            value={mode}
            options={[
              { value: "suggestion-only", label: t("adaptive.mode.suggestionOnly") },
              { value: "assisted-lighting", label: t("adaptive.mode.assistedLighting") },
            ]}
            onChange={(val) =>
              changeMode(val === "assisted-lighting" ? "assisted-lighting" : "suggestion-only")
            }
          />
        </SettingRow>

        <div className="adaptive-inline-note adaptive-inline-note--warn">
          <ShieldAlert size={14} />
          <div>
            <strong>{t("adaptive.fanSafetyTitle")}</strong> — {t("adaptive.fanSafetyDesc")}
          </div>
        </div>
      </SettingSection>

      {/* Section 2: Current Activity Detection & Local Training */}
      <SettingSection id="adaptive-detection" title={t("adaptive.detectionTitle")} defaultOpen>
        <SettingRow
          icon={Activity}
          label={state?.activity ?? "General"}
          desc={
            state?.nextActivity
              ? `${t("adaptive.confidenceScore", { pct: String(confPct) })} · ${t("adaptive.nextPredicted", { activity: state.nextActivity })}`
              : t("adaptive.confidenceScore", { pct: String(confPct) })
          }
          stacked
        >
          <div className="perf-header-actions">
            <span className="perf-status-badge perf-status-badge--idle">
              {state?.source ?? "abstain"}
            </span>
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
        </SettingRow>

        <div className="perf-section-pad">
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
        </div>

        <div className="setting-divider" />

        <SettingRow icon={Sparkles} label={t("adaptive.correctPrompt")} stacked divider={false}>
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
        </SettingRow>
      </SettingSection>

      {/* Section 3: Activity Mappings & Anti-Flap Cooldown */}
      <SettingSection id="adaptive-mappings" title={t("adaptive.mappingsTitle")} defaultOpen>
        <SettingRow
          icon={Sliders}
          label={t("adaptive.cooldownLabel", { sec: String(cooldownSec) })}
        >
          <input
            type="range"
            className="adaptive-cooldown-range"
            min={15}
            max={300}
            step={5}
            value={cooldownSec}
            onChange={(e) => setCooldownSec(clampCooldownSeconds(Number(e.target.value)))}
            onBlur={(e) => changeCooldown(Number(e.target.value))}
            onPointerUp={(e) => changeCooldown(Number(e.currentTarget.value))}
            onKeyUp={(e) => changeCooldown(Number(e.currentTarget.value))}
          />
        </SettingRow>

        {ALL_ACTIVITIES.map((act, idx) => (
          <div key={act}>
            <div className="adaptive-mapping-row">
              <div className="adaptive-mapping-head">
                <span className="adaptive-mapping-name">{act}</span>
              </div>
              <div className="adaptive-mapping-fields">
                <label className="adaptive-mapping-field">
                  <span className="adaptive-mapping-field-label">{t("adaptive.colDashboard")}</span>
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
                </label>
                <label className="adaptive-mapping-field">
                  <span className="adaptive-mapping-field-label">{t("adaptive.colSignalRgb")}</span>
                  <input
                    type="text"
                    className="adaptive-effect-input"
                    value={mappings[act].signalRgbEffect}
                    placeholder={t("adaptive.effectPlaceholder")}
                    maxLength={64}
                    onChange={(e) => {
                      const value = e.target.value;
                      setMappings((prev) => ({
                        ...prev,
                        [act]: { ...prev[act], signalRgbEffect: value },
                      }));
                    }}
                    onBlur={(e) => updateMapping(act, { signalRgbEffect: e.target.value.trim() })}
                  />
                </label>
              </div>
            </div>
            {idx < ALL_ACTIVITIES.length - 1 && <div className="setting-divider" />}
          </div>
        ))}
      </SettingSection>

      {/* Section 4: Bounded Local Model Persistence & Privacy */}
      <SettingSection id="adaptive-model" title={t("adaptive.modelTitle")} defaultOpen>
        <SettingRow
          icon={Database}
          label={t("adaptive.persistLabel")}
          desc={t("adaptive.persistDesc", { samples: String(state?.totalSamples ?? 0) })}
        >
          <label className="toggle-switch">
            <input
              type="checkbox"
              checked={state?.persistenceEnabled ?? false}
              onChange={() => void togglePersistence()}
            />
            <span className="slider" />
          </label>
        </SettingRow>

        <div className="adaptive-action-bar">
          <button type="button" className="perf-pill-btn" onClick={() => void handleExportModel()}>
            {copiedModel ? <Check size={12} /> : <Copy size={12} />}
            <span>{copiedModel ? t("perf.copied") : t("adaptive.exportModel")}</span>
          </button>
          <button
            type="button"
            className="perf-pill-btn perf-pill-btn--danger"
            onClick={() => void handleResetModel()}
          >
            <RotateCcw size={12} />
            <span>{t("adaptive.resetModel")}</span>
          </button>
        </div>

        <div className="setting-divider" />

        <div className="adaptive-inline-note adaptive-inline-note--safe">
          <ShieldCheck size={14} />
          <span>{t("adaptive.privacyPledge")}</span>
        </div>
      </SettingSection>
    </div>
  );
}
