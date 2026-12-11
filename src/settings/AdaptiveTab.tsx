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
import {
  LOCAL_AI_KEYS,
  clampLocalAiCooldownMinutes,
  loadLocalAiConfig,
  normalizeLoopbackEndpoint,
  testLocalAiConnection,
  type LocalAiConfig,
} from "../adaptive/localAiAdvisor";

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
  const [localAi, setLocalAi] = useState<LocalAiConfig>(() => loadLocalAiConfig());
  const [aiStatus, setAiStatus] = useState<{ kind: "idle" | "busy" | "ok" | "err"; text: string }>({ kind: "idle", text: "" });
  const [srgbEffects, setSrgbEffects] = useState<string[]>(() => {
    try {
      const raw = JSON.parse(localStorage.getItem("nectar-signalrgb-cached-effects") || "[]");
      return Array.isArray(raw) ? raw.filter((v): v is string => typeof v === "string") : [];
    } catch {
      return [];
    }
  });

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
  const loadSignalRgbEffects = useCallback(async () => {
    try {
      const baseUrl = localStorage.getItem("nectar-int-signalrgb-url") || null;
      const list = await invoke<{ id: string; name: string }[]>("signalrgb_list_effects", { baseUrl });
      const names = Array.from(new Set(list.map((e) => e.name.trim()).filter(Boolean))).slice(0, 60);
      if (names.length > 0) {
        setSrgbEffects(names);
        localStorage.setItem("nectar-signalrgb-cached-effects", JSON.stringify(names));
      }
    } catch {
      // SignalRGB offline or not installed — non-fatal
    }
  }, []);

  useEffect(() => {
    void loadSignalRgbEffects();
  }, [loadSignalRgbEffects]);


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


  const saveLocalAi = (patch: Partial<LocalAiConfig>) => {
    const next: LocalAiConfig = {
      ...localAi,
      ...patch,
      cooldownMinutes: clampLocalAiCooldownMinutes(patch.cooldownMinutes ?? localAi.cooldownMinutes),
    };
    setLocalAi(next);
    localStorage.setItem(LOCAL_AI_KEYS.enabled, String(next.enabled));
    localStorage.setItem(LOCAL_AI_KEYS.endpoint, next.endpoint);
    localStorage.setItem(LOCAL_AI_KEYS.model, next.model);
    localStorage.setItem(LOCAL_AI_KEYS.cooldownMin, String(next.cooldownMinutes));
    invoke("save_setting", { key: LOCAL_AI_KEYS.enabled, value: String(next.enabled) }).catch(() => {});
    invoke("save_setting", { key: LOCAL_AI_KEYS.endpoint, value: next.endpoint }).catch(() => {});
    invoke("save_setting", { key: LOCAL_AI_KEYS.model, value: next.model }).catch(() => {});
    invoke("save_setting", { key: LOCAL_AI_KEYS.cooldownMin, value: String(next.cooldownMinutes) }).catch(() => {});
    emit("adaptive-local-ai-changed", next).catch(() => {});
  };

  const handleTestLocalAi = async () => {
    if (!normalizeLoopbackEndpoint(localAi.endpoint)) {
      setAiStatus({ kind: "err", text: t("adaptive.localAi.loopbackOnly") });
      return;
    }
    setAiStatus({ kind: "busy", text: t("adaptive.localAi.testing") });
    const res = await testLocalAiConnection(localAi.endpoint);
    setAiStatus(
      res.ok
        ? { kind: "ok", text: `${t("adaptive.localAi.ok")} (${res.detail})` }
        : { kind: "err", text: `${t("adaptive.localAi.fail")} (${res.detail})` },
    );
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
          <span className="slider" />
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
                    list="nectar-signalrgb-effects"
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
        <datalist id="nectar-signalrgb-effects">
          {srgbEffects.map((fx) => (
            <option key={fx} value={fx} />
          ))}
        </datalist>
        <div className="perf-header-actions" style={{ marginTop: 8 }}>
          <button type="button" className="perf-pill-btn" onClick={() => void loadSignalRgbEffects()}>
            <RefreshCw size={12} />
            <span>{t("adaptive.refreshEffects")}{srgbEffects.length > 0 ? ` (${srgbEffects.length})` : ""}</span>
          </button>
        </div>
      </div>

      {/* Opt-in Local AI Advisor (Ollama / llama.cpp on loopback) */}
      <div className="setting-group-label setting-group-label--spaced">{t("adaptive.localAi.title")}</div>
      <div className="perf-bench-card liquid-glass-panel">
        <div className="perf-bench-controls">
          <div className="perf-header-info">
            <div className="perf-worker-name">
              <Sparkles size={13} />
              <span>{t("adaptive.localAi.title")}</span>
            </div>
            <div className="perf-worker-detail">{t("adaptive.localAi.desc")}</div>
          </div>
          <label className="toggle-switch">
            <input
              type="checkbox"
              checked={localAi.enabled}
              onChange={() => saveLocalAi({ enabled: !localAi.enabled })}
            />
            <span className="slider" />
          </label>
        </div>

        <div className="adaptive-ai-grid">
          <div className="adaptive-ai-field">
            <label htmlFor="adaptive-ai-endpoint">{t("adaptive.localAi.endpoint")}</label>
            <input
              id="adaptive-ai-endpoint"
              type="text"
              className="adaptive-effect-input"
              value={localAi.endpoint}
              placeholder="http://127.0.0.1:11434/v1"
              onChange={(e) => setLocalAi((prev) => ({ ...prev, endpoint: e.target.value }))}
              onBlur={(e) => saveLocalAi({ endpoint: e.target.value.trim() })}
            />
          </div>
          <div className="adaptive-ai-field">
            <label htmlFor="adaptive-ai-model">{t("adaptive.localAi.model")}</label>
            <input
              id="adaptive-ai-model"
              type="text"
              className="adaptive-effect-input"
              value={localAi.model}
              placeholder="qwen2.5:0.5b"
              onChange={(e) => setLocalAi((prev) => ({ ...prev, model: e.target.value }))}
              onBlur={(e) => saveLocalAi({ model: e.target.value.trim() })}
            />
          </div>
        </div>

        <div className="adaptive-cooldown-row" style={{ marginTop: 8 }}>
          <span>{t("adaptive.localAi.cooldown", { min: String(localAi.cooldownMinutes) })}</span>
          <input
            type="range"
            min={5}
            max={30}
            step={5}
            value={localAi.cooldownMinutes}
            onChange={(e) => setLocalAi((prev) => ({ ...prev, cooldownMinutes: clampLocalAiCooldownMinutes(Number(e.target.value)) }))}
            onBlur={(e) => saveLocalAi({ cooldownMinutes: Number(e.target.value) })}
            onPointerUp={(e) => saveLocalAi({ cooldownMinutes: Number(e.currentTarget.value) })}
          />
        </div>

        <div className="perf-header-actions">
          <button
            type="button"
            className="perf-pill-btn"
            disabled={aiStatus.kind === "busy"}
            onClick={() => void handleTestLocalAi()}
          >
            <RefreshCw size={12} />
            <span>{aiStatus.kind === "busy" ? t("adaptive.localAi.testing") : t("adaptive.localAi.test")}</span>
          </button>
        </div>

        {aiStatus.text && (
          <div className={`adaptive-ai-status${aiStatus.kind === "ok" ? " adaptive-ai-status--ok" : aiStatus.kind === "err" ? " adaptive-ai-status--err" : ""}`}>
            {aiStatus.text}
          </div>
        )}
      </div>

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
            <span className="slider" />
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

        <div className="perf-healthy-banner" style={{ padding: "8px 10px" }}>
          <ShieldCheck size={14} />
          <span>{t("adaptive.privacyPledge")}</span>
        </div>
      </div>
    </div>
  );
}
