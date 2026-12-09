import { useCallback, useEffect, useMemo, useRef, useState } from "react";
import { invoke } from "@tauri-apps/api/core";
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
  Info,
} from "lucide-react";
import { useT } from "../i18n";
import { SettingSection } from "./SettingSection";
import { SettingRow } from "./SettingRow";
import { setVisibleInterval } from "../hooks/visibleInterval";
import { PerformanceChart } from "../components/PerformanceChart";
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

const BENCH_PRESETS_SEC = [30, 60, 300];

export function PerformanceTab() {
  const t = useT();
  const [profile, setProfile] = useState<PerfProfileId>(() =>
    normalizePerfProfile(localStorage.getItem("nectar-performance-profile")),
  );
  const [liveEnabled, setLiveEnabled] = useState(true);
  const [snapshot, setSnapshot] = useState<ProcessTreeSnapshot | null>(null);
  const [history, setHistory] = useState<PerfSamplePoint[]>([]);
  const [workers, setWorkers] = useState<IntegrationWorkerState[]>([]);
  const [benchCommands, setBenchCommands] = useState<BenchmarkCommands | null>(null);
  const [copiedKey, setCopiedKey] = useState<string | null>(null);

  // Optional bounded benchmarking session (in-memory only, zero automatic disk writes)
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
  useEffect(() => {
    mounted.current = true;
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

  // Demand-driven lifecycle: samples ONLY while PerformanceTab is mounted & visible.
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

  return (
    <div className="perf-tab">
      {/* Performance Profiles: Eco, Balanced, Smooth, Adaptive */}
      <SettingSection id="perf-profiles" title={t("perf.profilesTitle")} defaultOpen>
        {PERF_PROFILES.map((spec, idx) => {
          const active = spec.id === profile;
          return (
            <div key={spec.id} className={active ? "perf-profile-row perf-profile-row--active" : "perf-profile-row"}>
              <SettingRow
                icon={Gauge}
                label={t(spec.labelKey)}
                desc={t(spec.descKey)}
                action
                divider={idx < PERF_PROFILES.length - 1}
                onClick={() => selectProfile(spec.id)}
              >
                <span className={`perf-profile-badge${active ? " perf-profile-badge--active" : ""}`}>
                  {active && <Check size={11} />}
                  {(spec.sampleIntervalMs / 1000).toFixed(1)}s · {spec.animationMode}
                </span>
              </SettingRow>
            </div>
          );
        })}
      </SettingSection>

      {/* Live Summary & Demand-Driven Controls */}
      <SettingSection id="perf-live" title={t("perf.title")} defaultOpen>
        <SettingRow icon={Activity} label={t("perf.title")} desc={t("perf.subtitle")} stacked>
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
        </SettingRow>

        {healthAlerts.length > 0 ? (
          <div className="perf-section-pad">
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
            <div className="adaptive-inline-note adaptive-inline-note--safe">
              <ShieldCheck size={14} />
              <span>{t("perf.healthyStatus")}</span>
            </div>
          )
        )}

        <div className="perf-summary-grid">
          <div className="perf-summary-cell liquid-glass-panel">
            <div className="perf-kpi-label"><Cpu size={12} /> {t("perf.kpi.cpu")}</div>
            <div className="perf-kpi-value">{snapshot ? `${snapshot.totalCpuPercent.toFixed(2)}%` : "—"}</div>
            <div className="perf-kpi-sub">
              {snapshot ? `${snapshot.totalProcesses} procs (${snapshot.webview2Processes} WebView2)` : t("perf.waiting")}
            </div>
          </div>
          <div className="perf-summary-cell liquid-glass-panel">
            <div className="perf-kpi-label"><Activity size={12} /> {t("perf.kpi.privateMem")}</div>
            <div className="perf-kpi-value">
              {snapshot ? `${bytesToMiB(snapshot.totalPrivateBytes).toFixed(1)} MiB` : "—"}
            </div>
            <div className="perf-kpi-sub">
              {snapshot ? `WS: ${bytesToMiB(snapshot.totalWorkingSetBytes).toFixed(1)} MiB` : t("perf.noTrimNote")}
            </div>
          </div>
          <div className="perf-summary-cell liquid-glass-panel">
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
          <div className="perf-summary-cell liquid-glass-panel">
            <div className="perf-kpi-label"><HardDrive size={12} /> {t("perf.kpi.io")}</div>
            <div className="perf-kpi-value">
              {snapshot ? `${(snapshot.totalWriteBps / 1024).toFixed(1)} KB/s` : "—"}
            </div>
            <div className="perf-kpi-sub">
              {snapshot ? `Read: ${(snapshot.totalReadBps / 1024).toFixed(1)} KB/s` : t("perf.waiting")}
            </div>
          </div>
          <div className="perf-summary-cell perf-summary-cell--wide liquid-glass-panel">
            <div className="perf-kpi-label"><Layers size={12} /> {t("perf.kpi.handlesThreads")}</div>
            <div className="perf-kpi-value">
              {snapshot ? `${snapshot.totalHandles}` : "—"}
            </div>
            <div className="perf-kpi-sub">
              {snapshot ? `${snapshot.totalThreads} threads` : t("perf.waiting")}
            </div>
          </div>
        </div>
      </SettingSection>

      {/* Collapsible Historical Charts (max 120 samples) */}
      <SettingSection id="perf-charts" title={t("perf.chart.privateMem")} defaultOpen={false}>
        <div className="perf-charts-stack">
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
      </SettingSection>

      {/* Collapsible Benchmarking Session */}
      <SettingSection id="perf-bench" title={t("perf.benchTitle")} defaultOpen={false}>
        <SettingRow icon={Timer} label={t("perf.benchTitle")} stacked divider={Boolean(benchRunning || benchSummary || benchCommands)}>
          <div className="perf-bench-controls">
            <div className="perf-bench-presets">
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
        </SettingRow>

        {(benchRunning || benchSummary || benchCommands) && (
          <div className="perf-section-pad">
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
        )}
      </SettingSection>

      {/* Collapsible Integration Workers */}
      <SettingSection id="perf-workers" title={t("perf.workersTitle")} defaultOpen={false}>
        {workers.length > 0 ? (
          workers.map((w, idx) => (
            <SettingRow
              key={w.id}
              icon={Plug}
              label={w.name}
              desc={w.detail}
              divider={idx < workers.length - 1}
            >
              <span className={`perf-status-badge perf-status-badge--${w.status}`}>{w.status}</span>
            </SettingRow>
          ))
        ) : (
          <div className="perf-empty-row">{t("perf.waiting")}</div>
        )}
      </SettingSection>

      {/* Collapsible Condensed Process List */}
      <SettingSection id="perf-processes" title={t("perf.processTreeTitle")} defaultOpen={false}>
        {snapshot && snapshot.processes.length > 0 ? (
          <div className="perf-process-list">
            {snapshot.processes.map((p) => (
              <div key={p.pid} className="perf-process-row">
                <div className="perf-process-main">
                  <div className="perf-process-head">
                    <span className="perf-process-name">{p.name}</span>
                    <span className={`perf-role-tag perf-role-tag--${p.role}`}>{p.role}</span>
                  </div>
                  <div className="perf-process-meta">
                    PID {p.pid} · {p.handles} handles · {p.threads} threads
                  </div>
                </div>
                <div className="perf-process-metrics">
                  <span>{bytesToMiB(p.privateBytes).toFixed(1)} MiB · {p.cpuPercent.toFixed(2)}%</span>
                  <span className="perf-process-submetric">
                    WS {bytesToMiB(p.workingSetBytes).toFixed(1)} MiB
                  </span>
                </div>
              </div>
            ))}
          </div>
        ) : (
          <div className="perf-empty-row">{t("perf.waiting")}</div>
        )}
      </SettingSection>

      {/* Transparent Measurement Limitations */}
      <SettingSection id="perf-limitations" title={t("perf.limitationsTitle")} defaultOpen={false}>
        <SettingRow
          icon={Info}
          label={t("perf.limitationsTitle")}
          desc={t("perf.limitationsBody")}
          divider={false}
        />
      </SettingSection>
    </div>
  );
}
