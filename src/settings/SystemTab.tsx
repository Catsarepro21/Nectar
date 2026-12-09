import { useCallback, useEffect, useMemo, useRef, useState } from "react";
import { invoke } from "@tauri-apps/api/core";
import { emit } from "@tauri-apps/api/event";
import { openUrl } from "@tauri-apps/plugin-opener";
import {
  Activity,
  Cpu,
  HardDrive,
  Gauge,
  Layers,
  Play,
  Pause,
  RotateCcw,
  Timer,
  Copy,
  Check,
  AlertTriangle,
  ShieldCheck,
  Plug,
  Terminal,
  MemoryStick,
  Zap,
  ClipboardCopy,
  FolderOpen,
  Crosshair,
  Image as ImageIcon,
  Compass,
  Download,
  FileDown,
  Upload,
} from "lucide-react";
import { isLinux } from "../platform";
import { useT } from "../i18n";
import { setVisibleInterval } from "../hooks/visibleInterval";
import { PerformanceChart } from "../components/PerformanceChart";
import { SettingRow } from "./SettingRow";
import { SettingSection } from "./SettingSection";
import {
  MAX_HISTORY_SAMPLES,
  PERF_PROFILES,
  analyzePerformanceHealth,
  appendBoundedSample,
  bytesToMiB,
  normalizePerfProfile,
  snapshotToSample,
  summarizeBenchmarkSession,
  type BenchmarkSummary,
  type PerfProfileId,
  type PerfSamplePoint,
  type ProcessTreeSnapshot,
} from "../performance/perfAnalytics";

interface IntegrationWorkerState {
  id: string;
  name: string;
  enabled: boolean;
  status: "active" | "idle" | "stopped" | "permission-required" | string;
  detail: string;
}

interface BenchmarkCommands {
  rootPid: number;
  measureNectarCmd: string;
  benchmarkWindowsCmd: string;
}

interface MemorySnapshot {
  processes_found: number;
  processes_measured: number;
  working_set_bytes: number;
  private_commit_bytes: number;
}

type ForkRelease = {
  currentBuild: string | null;
  latestBuild: string | null;
  status: "no-release" | "available" | "up-to-date" | "unknown-build";
  releaseUrl: string;
};

const BENCH_PRESETS_SEC = [30, 60, 300];
const mib = (bytes: number) => (bytes / 1048576).toFixed(1);

interface SystemTabProps {
  ramSaver: boolean;
  toggleRamSaver: () => void;
  ramUltra: boolean;
  toggleRamUltra: () => void;
  appVersion: string;
  exportStatus: string;
  importStatus: string;
  handleExportSettings: () => void;
  handleImportSettings: () => void;
  resetStatus: string;
  handleResetSettings: () => void;
}

export function SystemTab({
  ramSaver,
  toggleRamSaver,
  ramUltra,
  toggleRamUltra,
  appVersion,
  exportStatus,
  importStatus,
  handleExportSettings,
  handleImportSettings,
  resetStatus,
  handleResetSettings,
}: SystemTabProps) {
  const t = useT();

  // Performance profile & live telemetry state
  const [profile, setProfile] = useState<PerfProfileId>(() =>
    normalizePerfProfile(localStorage.getItem("nectar-performance-profile")),
  );
  const [liveEnabled, setLiveEnabled] = useState(true);
  const [snapshot, setSnapshot] = useState<ProcessTreeSnapshot | null>(null);
  const [history, setHistory] = useState<PerfSamplePoint[]>([]);
  const [workers, setWorkers] = useState<IntegrationWorkerState[]>([]);
  const [benchCommands, setBenchCommands] = useState<BenchmarkCommands | null>(null);
  const [copiedKey, setCopiedKey] = useState<string | null>(null);
  const [showProcesses, setShowProcesses] = useState(true);

  const [benchDurationSec, setBenchDurationSec] = useState(60);
  const [benchRunning, setBenchRunning] = useState(false);
  const [benchStartedAt, setBenchStartedAt] = useState<number | null>(null);
  const [benchSamples, setBenchSamples] = useState<PerfSamplePoint[]>([]);
  const [benchSummary, setBenchSummary] = useState<BenchmarkSummary | null>(null);
  const benchRunningRef = useRef(false);
  const benchEndAtRef = useRef(0);
  const sampleInFlight = useRef(false);
  const mounted = useRef(false);
  const copyTimer = useRef<number | null>(null);

  // One-shot memory snapshot & diagnostics state
  const [memory, setMemory] = useState<MemorySnapshot | null>(null);
  const [memoryStatus, setMemoryStatus] = useState<"idle" | "working" | "error">("idle");
  const [diagStatus, setDiagStatus] = useState<"idle" | "working" | "copied" | "error">("idle");
  const [hitboxLogging, setHitboxLogging] = useState(false);
  const [iconStatus, setIconStatus] = useState<"idle" | "working" | "done" | "error">("idle");

  // Updates & build metadata state
  const [buildId, setBuildId] = useState<string | null>(null);
  const [release, setRelease] = useState<ForkRelease | null>(null);
  const [checking, setChecking] = useState(false);
  const [checkError, setCheckError] = useState(false);
  const [buildLinkError, setBuildLinkError] = useState(false);
  const releaseInFlight = useRef(false);

  useEffect(() => {
    mounted.current = true;
    invoke<boolean>("get_hitbox_logging").then((val) => { if (mounted.current) setHitboxLogging(val); }).catch(() => {});
    invoke<string | null>("fork_current_build").then((id) => { if (mounted.current) setBuildId(id); }).catch(() => {});
    return () => {
      mounted.current = false;
      benchRunningRef.current = false;
      if (copyTimer.current !== null) window.clearTimeout(copyTimer.current);
    };
  }, []);

  const activeProfileSpec = useMemo(
    () => PERF_PROFILES.find((p) => p.id === profile) ?? PERF_PROFILES[1],
    [profile],
  );

  const selectProfile = useCallback((next: PerfProfileId) => {
    setProfile(next);
    localStorage.setItem("nectar-performance-profile", next);
    document.documentElement.setAttribute("data-perf-profile", next);
    invoke("save_setting", { key: "nectar-performance-profile", value: next }).catch(() => {});
  }, []);

  useEffect(() => {
    document.documentElement.setAttribute("data-perf-profile", profile);
  }, [profile]);

  const sampleOnce = useCallback(async () => {
    if (sampleInFlight.current || document.hidden || !mounted.current) return;
    sampleInFlight.current = true;
    try {
      const snap = await invoke<ProcessTreeSnapshot>("sample_nectar_performance", {
        includeGpu: profile !== "eco",
      });
      if (!mounted.current) return;
      setSnapshot(snap);
      const pt = snapshotToSample(snap);
      setHistory((prev) => appendBoundedSample(prev, pt, MAX_HISTORY_SAMPLES));

      if (benchRunningRef.current) {
        setBenchSamples((prev) => {
          const next = appendBoundedSample(prev, pt, 300);
          if (Date.now() >= benchEndAtRef.current) {
            benchRunningRef.current = false;
            setBenchRunning(false);
            setBenchSummary(summarizeBenchmarkSession(next));
          }
          return next;
        });
      }
    } catch {
      // Non-fatal: keep last valid snapshot
    } finally {
      sampleInFlight.current = false;
    }
  }, [profile]);

  const refreshWorkers = useCallback(() => {
    invoke<IntegrationWorkerState[]>("get_integration_worker_states")
      .then((list) => {
        if (mounted.current && Array.isArray(list)) setWorkers(list);
      })
      .catch(() => {});
  }, []);

  // Demand-driven lifecycle: samples ONLY while SystemTab is mounted & visible.
  useEffect(() => {
    refreshWorkers();
    invoke<BenchmarkCommands>("get_benchmark_commands")
      .then((commands) => { if (mounted.current) setBenchCommands(commands); })
      .catch(() => {});

    if (!liveEnabled && !benchRunning) return;
    void sampleOnce();
    const id = setVisibleInterval(() => {
      void sampleOnce();
    }, activeProfileSpec.sampleIntervalMs);
    return () => {
      window.clearInterval(id);
    };
  }, [liveEnabled, benchRunning, activeProfileSpec.sampleIntervalMs, sampleOnce, refreshWorkers]);

  const measureMemory = async () => {
    if (memoryStatus === "working") return;
    setMemoryStatus("working");
    try {
      const result = await invoke<MemorySnapshot>("memory_snapshot");
      if (!mounted.current) return;
      setMemory(result);
      setMemoryStatus("idle");
    } catch {
      if (!mounted.current) return;
      setMemory(null);
      setMemoryStatus("error");
    }
  };

  const copyDiagnostics = async () => {
    setDiagStatus("working");
    try {
      const report = await invoke<string>("get_diagnostics");
      await navigator.clipboard.writeText(report);
      if (mounted.current) setDiagStatus("copied");
    } catch {
      if (mounted.current) setDiagStatus("error");
    }
    setTimeout(() => { if (mounted.current) setDiagStatus("idle"); }, 2500);
  };

  const refreshIconCache = async () => {
    setIconStatus("working");
    try {
      await invoke("clear_icon_cache");
      if (mounted.current) setIconStatus("done");
    } catch {
      if (mounted.current) setIconStatus("error");
    }
    setTimeout(() => { if (mounted.current) setIconStatus("idle"); }, 2500);
  };

  const toggleHitboxLogging = () => {
    const next = !hitboxLogging;
    setHitboxLogging(next);
    invoke("set_hitbox_logging", { enabled: next }).catch(() => {
      if (mounted.current) setHitboxLogging(!next);
    });
  };

  const checkRelease = async () => {
    if (releaseInFlight.current) return;
    releaseInFlight.current = true;
    setChecking(true);
    setCheckError(false);
    setRelease(null);
    try {
      const result = await invoke<ForkRelease>("check_fork_release");
      if (mounted.current) setRelease(result);
    } catch {
      if (mounted.current) setCheckError(true);
    } finally {
      releaseInFlight.current = false;
      if (mounted.current) setChecking(false);
    }
  };

  const openRelease = async () => {
    const id = release?.latestBuild;
    if (!id || !/^[1-9][0-9]{0,19}$/.test(id)) return;
    try {
      await openUrl(`https://github.com/Catsarepro21/Nectar/releases/tag/nectar-dev-${id}`);
    } catch {
      setBuildLinkError(true);
    }
  };

  const openBuilds = async () => {
    setBuildLinkError(false);
    try {
      await openUrl("https://github.com/Catsarepro21/Nectar/actions");
    } catch {
      setBuildLinkError(true);
    }
  };

  const startBenchmark = () => {
    const now = Date.now();
    benchRunningRef.current = true;
    benchEndAtRef.current = now + benchDurationSec * 1000;
    setBenchStartedAt(now);
    setBenchSamples([]);
    setBenchSummary(null);
    setBenchRunning(true);
    setLiveEnabled(true);
    invoke("reset_performance_baseline").catch(() => {});
  };

  const stopBenchmark = () => {
    benchRunningRef.current = false;
    setBenchRunning(false);
    setBenchSummary(summarizeBenchmarkSession(benchSamples));
  };

  const copyText = (key: string, text: string) => {
    navigator.clipboard.writeText(text).then(() => {
      if (!mounted.current) return;
      setCopiedKey(key);
      if (copyTimer.current !== null) window.clearTimeout(copyTimer.current);
      copyTimer.current = window.setTimeout(() => { setCopiedKey(null); copyTimer.current = null; }, 2000);
    }).catch(() => {});
  };

  const healthAlerts = useMemo(() => analyzePerformanceHealth(history), [history]);
  const benchProgress = useMemo(() => {
    if (!benchRunning || !benchStartedAt || benchDurationSec <= 0) return 0;
    const elapsed = (Date.now() - benchStartedAt) / 1000;
    return Math.min(100, Math.max(0, Math.round((elapsed / benchDurationSec) * 100)));
  }, [benchRunning, benchStartedAt, benchDurationSec, benchSamples.length]);

  const cpuSeries = useMemo(() => history.map((h) => h.cpuPercent), [history]);
  const privateSeries = useMemo(() => history.map((h) => h.privateMiB), [history]);
  const wsSeries = useMemo(() => history.map((h) => h.workingSetMiB), [history]);
  const writeSeries = useMemo(() => history.map((h) => h.writeKBps), [history]);
  const handleSeries = useMemo(() => history.map((h) => h.handles), [history]);

  const diagLabel =
    diagStatus === "working" ? t("about.diagnostics.working")
    : diagStatus === "copied" ? t("about.diagnostics.copied")
    : diagStatus === "error" ? t("about.diagnostics.error")
    : t("about.diagnostics.copy");

  const iconLabel =
    iconStatus === "working" ? t("about.icons.working")
    : iconStatus === "done" ? t("about.icons.done")
    : iconStatus === "error" ? t("about.icons.error")
    : t("about.icons");

  const exportLabel =
    exportStatus === "exporting" ? t("about.export.working")
    : exportStatus === "success" ? t("about.export.done")
    : t("about.export");

  const importLabel =
    importStatus === "importing" ? t("about.import.working")
    : importStatus === "success" ? t("about.import.done")
    : t("about.import");

  const resetLabel =
    resetStatus === "resetting" ? t("about.reset.working")
    : resetStatus === "confirm" ? t("about.confirmAgain")
    : t("about.reset");

  const resetDesc =
    resetStatus === "confirm" ? t("about.reset.confirm.desc") : t("about.reset.desc");

  const liveWs = snapshot
    ? bytesToMiB(snapshot.totalWorkingSetBytes).toFixed(1)
    : memory
      ? mib(memory.working_set_bytes)
      : null;
  const livePrivate = snapshot
    ? bytesToMiB(snapshot.totalPrivateBytes).toFixed(1)
    : memory
      ? mib(memory.private_commit_bytes)
      : null;

  return (
    <div className="perf-tab">
      {/* Memory section: RAM Saver, Ultra RAM Saver, and One-Time Memory Snapshot */}
      <SettingSection id="system-memory" title={t("system.memory.group")} defaultOpen>
        {!isLinux && (
          <>
            <SettingRow
              settingId="general.ramSaver"
              icon={MemoryStick}
              label={t("general.ramSaver")}
              desc={t("general.ramSaver.desc")}
            >
              <label className="toggle-switch">
                <input type="checkbox" checked={ramSaver} onChange={toggleRamSaver} />
                <span className="slider"></span>
              </label>
            </SettingRow>

            <SettingRow
              settingId="general.ramUltra"
              icon={Zap}
              label={t("general.ramUltra")}
              desc={t("general.ramUltra.desc")}
            >
              <label className="toggle-switch">
                <input type="checkbox" checked={ramUltra} onChange={toggleRamUltra} />
                <span className="slider"></span>
              </label>
            </SettingRow>
          </>
        )}

        <SettingRow
          settingId="fork.memory.measure"
          icon={Activity}
          label={t(memoryStatus === "working" ? "about.diagnostics.working" : "fork.memory.measure")}
          desc={
            memory
              ? `${t("fork.memory.result", { working: mib(memory.working_set_bytes), private: mib(memory.private_commit_bytes) })} — ${t("fork.memory.count", { measured: String(memory.processes_measured), total: String(memory.processes_found) })}`
              : memoryStatus === "error"
                ? t("fork.memory.error")
                : t("fork.memory.desc")
          }
          action
          divider={false}
          onClick={measureMemory}
        />
      </SettingSection>

      {/* Performance Profile section */}
      <SettingSection id="system-profile" title={t("system.profile.group")} defaultOpen>
        <div className="system-profile-body" data-setting-id="perf.profilesTitle">
          <div className="perf-profile-grid" role="radiogroup" aria-label={t("perf.profilesTitle")}>
            {PERF_PROFILES.map((spec) => {
              const active = spec.id === profile;
              return (
                <button
                  key={spec.id}
                  type="button"
                  role="radio"
                  aria-checked={active}
                  className={`perf-profile-card liquid-glass-panel${active ? " perf-profile-card--active" : ""}`}
                  onClick={() => selectProfile(spec.id)}
                >
                  <div className="perf-profile-name">{t(spec.labelKey)}</div>
                  <div className="perf-profile-desc">{t(spec.descKey)}</div>
                  <div className="perf-profile-meta">
                    {(spec.sampleIntervalMs / 1000).toFixed(1)}s · {spec.animationMode}
                  </div>
                </button>
              );
            })}
          </div>

          <div className="system-memory-pill">
            <span className="system-memory-dot" aria-hidden="true" />
            <span>
              {liveWs && livePrivate
                ? t("fork.memory.result", { working: liveWs, private: livePrivate })
                : t("perf.waiting")}
            </span>
          </div>
        </div>
      </SettingSection>

      {/* Live Telemetry & Benchmarks */}
      <SettingSection id="system-telemetry" title={t("system.telemetry.group")}>
        <div className="system-telemetry-body" data-setting-id="perf.title">
          <div className="perf-header-bar liquid-glass-panel">
            <div className="perf-header-info">
              <div className="perf-header-title">
                <Gauge size={16} />
                <span>{t("perf.title")}</span>
              </div>
              <div className="perf-header-sub">{t("perf.subtitle")}</div>
            </div>
            <div className="perf-header-actions">
              <button
                type="button"
                className={`perf-pill-btn${liveEnabled ? " perf-pill-btn--active" : ""}`}
                onClick={() => setLiveEnabled((v) => !v)}
              >
                {liveEnabled ? <Pause size={12} /> : <Play size={12} />}
                <span>{liveEnabled ? t("perf.pause") : t("perf.resume")}</span>
              </button>
              <button
                type="button"
                className="perf-pill-btn"
                onClick={() => {
                  setHistory([]);
                  invoke("reset_performance_baseline").catch(() => {});
                  void sampleOnce();
                  refreshWorkers();
                }}
                title={t("perf.reset")}
              >
                <RotateCcw size={12} />
                <span>{t("perf.reset")}</span>
              </button>
            </div>
          </div>

          {healthAlerts.length > 0 ? (
            <div className="perf-alerts">
              {healthAlerts.map((alert) => (
                <div
                  key={alert.id}
                  className={`perf-alert-card liquid-glass-panel perf-alert-card--${alert.severity}`}
                  role="alert"
                >
                  <AlertTriangle size={14} />
                  <div>
                    <div className="perf-alert-title">{alert.title}</div>
                    <div className="perf-alert-detail">{alert.detail}</div>
                  </div>
                </div>
              ))}
            </div>
          ) : (
            history.length >= 4 && (
              <div className="perf-healthy-banner liquid-glass-panel">
                <ShieldCheck size={14} />
                <span>{t("perf.healthyStatus")}</span>
              </div>
            )
          )}

          <div className="perf-kpi-grid">
            <div className="perf-kpi-card liquid-glass-panel">
              <div className="perf-kpi-label"><Cpu size={12} /> {t("perf.kpi.cpu")}</div>
              <div className="perf-kpi-value">{snapshot ? `${snapshot.totalCpuPercent.toFixed(2)}%` : "—"}</div>
              <div className="perf-kpi-sub">
                {snapshot ? `${snapshot.totalProcesses} procs (${snapshot.webview2Processes} WebView2)` : t("perf.waiting")}
              </div>
            </div>
            <div className="perf-kpi-card liquid-glass-panel">
              <div className="perf-kpi-label"><Activity size={12} /> {t("perf.kpi.privateMem")}</div>
              <div className="perf-kpi-value">
                {snapshot ? `${bytesToMiB(snapshot.totalPrivateBytes).toFixed(1)} MiB` : "—"}
              </div>
              <div className="perf-kpi-sub">
                {snapshot ? `WS: ${bytesToMiB(snapshot.totalWorkingSetBytes).toFixed(1)} MiB` : t("perf.noTrimNote")}
              </div>
            </div>
            <div className="perf-kpi-card liquid-glass-panel">
              <div className="perf-kpi-label"><Gauge size={12} /> {t("perf.kpi.gpu")}</div>
              <div className="perf-kpi-value">
                {snapshot?.gpuPercent !== null && snapshot?.gpuPercent !== undefined
                  ? `${snapshot.gpuPercent}%`
                  : t("perf.na")}
              </div>
              <div className="perf-kpi-sub">
                {snapshot?.gpuScope === "system-nvml"
                  ? `${snapshot.gpuName ?? "NVML"} (system)`
                  : t("perf.gpuUnavailable")}
              </div>
            </div>
            <div className="perf-kpi-card liquid-glass-panel">
              <div className="perf-kpi-label"><HardDrive size={12} /> {t("perf.kpi.io")}</div>
              <div className="perf-kpi-value">
                {snapshot ? `${(snapshot.totalWriteBps / 1024).toFixed(1)} KB/s` : "—"}
              </div>
              <div className="perf-kpi-sub">
                {snapshot ? `Read: ${(snapshot.totalReadBps / 1024).toFixed(1)} KB/s` : t("perf.waiting")}
              </div>
            </div>
            <div className="perf-kpi-card liquid-glass-panel">
              <div className="perf-kpi-label"><Layers size={12} /> {t("perf.kpi.handlesThreads")}</div>
              <div className="perf-kpi-value">
                {snapshot ? `${snapshot.totalHandles}` : "—"}
              </div>
              <div className="perf-kpi-sub">
                {snapshot ? `${snapshot.totalThreads} threads` : t("perf.waiting")}
              </div>
            </div>
          </div>

          <div className="perf-charts-grid">
            <PerformanceChart
              title={t("perf.chart.privateMem")}
              unit="MiB"
              values={privateSeries}
              secondaryValues={wsSeries}
              secondaryLabel="Dashed: Working Set"
              minCeiling={64}
            />
            <PerformanceChart
              title={t("perf.chart.cpu")}
              unit="%"
              values={cpuSeries}
              decimals={2}
              minCeiling={2}
            />
            <PerformanceChart
              title={t("perf.chart.ioWrite")}
              unit="KB/s"
              values={writeSeries}
              minCeiling={20}
            />
            <PerformanceChart
              title={t("perf.chart.handles")}
              unit=""
              values={handleSeries}
              decimals={0}
              minCeiling={200}
            />
          </div>

          <div className="setting-group-label setting-group-label--spaced">{t("perf.benchTitle")}</div>
          <div className="perf-bench-card liquid-glass-panel">
            <div className="perf-bench-controls">
              <div className="perf-bench-presets">
                <Timer size={13} />
                {BENCH_PRESETS_SEC.map((sec) => (
                  <button
                    key={sec}
                    type="button"
                    disabled={benchRunning}
                    className={`perf-pill-btn${benchDurationSec === sec ? " perf-pill-btn--active" : ""}`}
                    onClick={() => setBenchDurationSec(sec)}
                  >
                    {sec >= 60 ? `${sec / 60}m` : `${sec}s`}
                  </button>
                ))}
              </div>
              <div className="perf-bench-actions">
                {benchRunning ? (
                  <button type="button" className="perf-pill-btn perf-pill-btn--danger" onClick={stopBenchmark}>
                    <Pause size={12} /> {t("perf.benchStop")} ({benchProgress}%)
                  </button>
                ) : (
                  <button type="button" className="perf-pill-btn perf-pill-btn--active" onClick={startBenchmark}>
                    <Play size={12} /> {t("perf.benchStart")}
                  </button>
                )}
                {benchSummary && (
                  <button
                    type="button"
                    className="perf-pill-btn"
                    onClick={() => copyText("summary", JSON.stringify(benchSummary, null, 2))}
                  >
                    {copiedKey === "summary" ? <Check size={12} /> : <Copy size={12} />}
                    <span>{copiedKey === "summary" ? t("perf.copied") : t("perf.copyJson")}</span>
                  </button>
                )}
              </div>
            </div>

            {benchRunning && (
              <div className="perf-progress-track">
                <div className="perf-progress-fill" style={{ width: `${benchProgress}%` }} />
              </div>
            )}

            {benchSummary && (
              <div className="perf-bench-summary">
                <div><span>Avg / P95 CPU</span><strong>{benchSummary.avgCpuPercent.toFixed(2)}% / {benchSummary.p95CpuPercent.toFixed(2)}%</strong></div>
                <div><span>Private Delta</span><strong>{benchSummary.deltaPrivateMiB >= 0 ? "+" : ""}{benchSummary.deltaPrivateMiB.toFixed(2)} MiB ({benchSummary.privateSlopeMiBPerHour.toFixed(1)} MiB/hr)</strong></div>
                <div><span>Peak Private / WS</span><strong>{benchSummary.peakPrivateMiB.toFixed(1)} / {benchSummary.peakWorkingSetMiB.toFixed(1)} MiB</strong></div>
                <div><span>Handles / Threads</span><strong>{benchSummary.peakHandles} ({benchSummary.handleDelta >= 0 ? "+" : ""}{benchSummary.handleDelta}) · {benchSummary.peakThreads}</strong></div>
              </div>
            )}

            {benchCommands && (
              <div className="perf-scripts-box">
                <div className="perf-scripts-title">
                  <Terminal size={12} />
                  <span>{t("perf.externalScriptsTitle")}</span>
                </div>
                <div className="perf-script-row">
                  <code>{benchCommands.measureNectarCmd}</code>
                  <button
                    type="button"
                    className="perf-pill-btn"
                    onClick={() => copyText("measure", benchCommands.measureNectarCmd)}
                  >
                    {copiedKey === "measure" ? <Check size={11} /> : <Copy size={11} />}
                  </button>
                </div>
                <div className="perf-script-row">
                  <code>{benchCommands.benchmarkWindowsCmd}</code>
                  <button
                    type="button"
                    className="perf-pill-btn"
                    onClick={() => copyText("bench", benchCommands.benchmarkWindowsCmd)}
                  >
                    {copiedKey === "bench" ? <Check size={11} /> : <Copy size={11} />}
                  </button>
                </div>
              </div>
            )}
          </div>

          <div className="setting-group-label setting-group-label--spaced">{t("perf.workersTitle")}</div>
          <div className="perf-workers-grid">
            {workers.map((w) => (
              <div key={w.id} className="perf-worker-card liquid-glass-panel">
                <div className="perf-worker-head">
                  <span className="perf-worker-name"><Plug size={12} /> {w.name}</span>
                  <span className={`perf-status-badge perf-status-badge--${w.status}`}>{w.status}</span>
                </div>
                <div className="perf-worker-detail">{w.detail}</div>
              </div>
            ))}
          </div>

          <div className="perf-table-header">
            <span className="setting-group-label">{t("perf.processTreeTitle")}</span>
            <button
              type="button"
              className="perf-pill-btn"
              onClick={() => setShowProcesses((v) => !v)}
            >
              {showProcesses ? t("perf.hideTable") : t("perf.showTable")}
            </button>
          </div>
          {showProcesses && snapshot && (
            <div className="perf-table-wrap liquid-glass-panel">
              <table className="perf-table">
                <thead>
                  <tr>
                    <th>Process</th>
                    <th>PID</th>
                    <th>Role</th>
                    <th>Private</th>
                    <th>Working Set</th>
                    <th>CPU</th>
                    <th>Handles</th>
                    <th>Threads</th>
                  </tr>
                </thead>
                <tbody>
                  {snapshot.processes.map((p) => (
                    <tr key={p.pid}>
                      <td className="perf-td-name">{p.name}</td>
                      <td>{p.pid}</td>
                      <td><span className={`perf-role-tag perf-role-tag--${p.role}`}>{p.role}</span></td>
                      <td>{bytesToMiB(p.privateBytes).toFixed(1)} MiB</td>
                      <td>{bytesToMiB(p.workingSetBytes).toFixed(1)} MiB</td>
                      <td>{p.cpuPercent.toFixed(2)}%</td>
                      <td>{p.handles}</td>
                      <td>{p.threads}</td>
                    </tr>
                  ))}
                </tbody>
              </table>
            </div>
          )}

          <div className="perf-limitations liquid-glass-panel">
            <strong>{t("perf.limitationsTitle")}</strong>
            <p>{t("perf.limitationsBody")}</p>
          </div>
        </div>
      </SettingSection>

      {/* Diagnostics section (collapsed by default) */}
      <SettingSection id="system-diagnostics" title={t("system.diagnostics.group")}>
        <SettingRow settingId="about.diagnostics.copy" icon={ClipboardCopy} label={diagLabel} desc={t("about.diagnostics.desc")} action onClick={copyDiagnostics} />
        <SettingRow settingId="about.logs" icon={FolderOpen} label={t("about.logs")} desc={t("about.logs.desc")} action onClick={() => invoke("open_log_folder").catch(() => {})} />
        <SettingRow settingId="about.hitbox" icon={Crosshair} label={t("about.hitbox")} desc={t("about.hitbox.desc")}>
          <label className="toggle-switch">
            <input type="checkbox" checked={hitboxLogging} onChange={toggleHitboxLogging} />
            <span className="slider"></span>
          </label>
        </SettingRow>
        <SettingRow settingId="about.icons" icon={ImageIcon} label={iconLabel} desc={t("about.icons.desc")} action divider={false} onClick={refreshIconCache} />
      </SettingSection>

      {/* Updates & Maintenance section (collapsed by default) */}
      <SettingSection id="system-about" title={t("system.about.group")}>
        <div className="about-header" style={{ padding: "14px 12px 10px" }}>
          <img src="/nectar.png" className="about-logo" alt="Nectar Logo" />
          <h2 className="about-title">Nectar Dev</h2>
          <p className="about-version">
            {t("about.version", { version: appVersion || "—" })}
            {buildId ? ` · Build ${buildId}` : ""}
          </p>
        </div>
        <div className="setting-divider" />

        <SettingRow
          settingId="about.update.check"
          icon={Download}
          label={checking ? t("about.update.checking") : t("about.update.check")}
          desc={t("fork.update.desc")}
          action
          onClick={() => void checkRelease()}
        />
        {release && (
          <div style={{ padding: "8px 14px", fontSize: 12 }} role="status">
            {t(`fork.update.${release.status}`)}
            {(release.status === "available" || release.status === "unknown-build") && (
              <button type="button" className="update-pill" onClick={() => void openRelease()}>
                {t("fork.update.download")}
              </button>
            )}
          </div>
        )}
        {checkError && <p role="alert" style={{ padding: "8px 14px" }}>{t("fork.update.error")}</p>}
        <SettingRow settingId="fork.builds" icon={Download} label={t("fork.builds")} desc={t("fork.builds.desc")} action onClick={openBuilds} />
        {buildLinkError && <p role="alert" style={{ padding: "8px 14px" }}>{t("fork.builds.error")}</p>}
        <SettingRow settingId="about.tour" icon={Compass} label={t("about.tour")} desc={t("about.tour.desc")} action onClick={() => emit("start-tour")} />
        <SettingRow settingId="about.export" icon={FileDown} label={exportLabel} desc={t("about.export.desc")} action onClick={handleExportSettings} />
        <SettingRow settingId="about.import" icon={Upload} label={importLabel} desc={t("about.import.desc")} action onClick={handleImportSettings} />
        <SettingRow
          settingId="about.reset"
          icon={RotateCcw}
          label={resetLabel}
          desc={resetDesc}
          action
          danger={resetStatus === "confirm"}
          onClick={handleResetSettings}
        />
        <SettingRow settingId="fork.portable" icon={Compass} label={t("fork.portable")} desc={t("fork.portable.desc")} divider={false} />
        <div className="about-footer" style={{ padding: "8px 12px 12px" }}>
          <p>{t("about.footer")}</p>
        </div>
      </SettingSection>
    </div>
  );
}
