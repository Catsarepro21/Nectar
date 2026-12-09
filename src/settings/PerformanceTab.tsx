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
  X,
} from "lucide-react";
import { useT } from "../i18n";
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
  const [showProcesses, setShowProcesses] = useState(true);
  const [profileError, setProfileError] = useState<{ message: string; retry: () => void } | null>(null);
  const [sampleError, setSampleError] = useState<{ message: string; retry: () => void } | null>(null);
  const [benchError, setBenchError] = useState<{ message: string; retry?: () => void } | null>(null);
  const [workersError, setWorkersError] = useState<{ message: string; retry: () => void } | null>(null);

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
    setProfileError(null);
    localStorage.setItem("nectar-performance-profile", next);
    document.documentElement.setAttribute("data-perf-profile", next);
    invoke("save_setting", { key: "nectar-performance-profile", value: next }).catch(() => {
      if (!mounted.current) return;
      setProfileError({
        message: t("perf.error.saveProfile"),
        retry: () => selectProfile(next),
      });
    });
  }, [t]);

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
      setSampleError(null);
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
      if (!mounted.current) return;
      setSampleError({
        message: t("perf.error.sample"),
        retry: () => void sampleOnce(),
      });
    } finally {
      sampleInFlight.current = false;
    }
  }, [profile, t]);

  const refreshWorkers = useCallback(() => {
    invoke<IntegrationWorkerState[]>("get_integration_worker_states")
      .then((list) => {
        if (mounted.current && Array.isArray(list)) {
          setWorkers(list);
          setWorkersError(null);
        }
      })
      .catch(() => {
        if (!mounted.current) return;
        setWorkersError({
          message: t("perf.error.workers"),
          retry: () => refreshWorkers(),
        });
      });
  }, [t]);

  const loadBenchCommands = useCallback(() => {
    invoke<BenchmarkCommands>("get_benchmark_commands")
      .then((commands) => {
        if (mounted.current) {
          setBenchCommands(commands);
          setBenchError(null);
        }
      })
      .catch(() => {
        if (!mounted.current) return;
        setBenchError({
          message: t("perf.error.benchCommands"),
          retry: () => loadBenchCommands(),
        });
      });
  }, [t]);

  // Demand-driven lifecycle: samples ONLY while PerformanceTab is mounted & visible.
  useEffect(() => {
    refreshWorkers();
    loadBenchCommands();

    if (!liveEnabled && !benchRunning) return;
    void sampleOnce();
    const id = setVisibleInterval(() => {
      void sampleOnce();
    }, activeProfileSpec.sampleIntervalMs);
    return () => {
      window.clearInterval(id);
    };
  }, [liveEnabled, benchRunning, activeProfileSpec.sampleIntervalMs, sampleOnce, refreshWorkers, loadBenchCommands]);

  const startBenchmark = () => {
    const now = Date.now();
    benchRunningRef.current = true;
    benchEndAtRef.current = now + benchDurationSec * 1000;
    setBenchStartedAt(now);
    setBenchSamples([]);
    setBenchSummary(null);
    setBenchError(null);
    setBenchRunning(true);
    setLiveEnabled(true);
    invoke("reset_performance_baseline").catch(() => {
      if (!mounted.current) return;
      setBenchError({
        message: t("perf.error.resetBaseline"),
        retry: () => {
          setBenchError(null);
          invoke("reset_performance_baseline").catch(() => {
            if (mounted.current) setBenchError({ message: t("perf.error.resetBaseline") });
          });
        },
      });
    });
  };

  const stopBenchmark = () => {
    benchRunningRef.current = false;
    setBenchRunning(false);
    setBenchSummary(summarizeBenchmarkSession(benchSamples));
  };

  const copyText = (key: string, text: string) => {
    setBenchError(null);
    navigator.clipboard.writeText(text).then(() => {
      if (!mounted.current) return;
      setCopiedKey(key);
      if (copyTimer.current !== null) window.clearTimeout(copyTimer.current);
      copyTimer.current = window.setTimeout(() => { setCopiedKey(null); copyTimer.current = null; }, 2000);
    }).catch(() => {
      if (!mounted.current) return;
      setBenchError({
        message: t("perf.error.copy"),
        retry: () => copyText(key, text),
      });
    });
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
      {/* Header & Demand-Driven Controls */}
      <div className="perf-header-bar liquid-glass-panel">
        <div className="perf-header-info">
          <div className="perf-header-title">
            <Gauge size={16} />
            <span>{t("perf.title")}</span>
          </div>
          <div className="perf-header-sub">
            {t("perf.subtitle")}
          </div>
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
              setSampleError(null);
              invoke("reset_performance_baseline").catch(() => {
                if (!mounted.current) return;
                setSampleError({
                  message: t("perf.error.resetBaseline"),
                  retry: () => {
                    setSampleError(null);
                    invoke("reset_performance_baseline").catch(() => {
                      if (mounted.current) {
                        setSampleError({
                          message: t("perf.error.resetBaseline"),
                          retry: () => void sampleOnce(),
                        });
                      }
                    });
                  },
                });
              });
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

      {/* Performance Profiles: Eco, Balanced, Smooth, Adaptive */}
      <div className="setting-group-label">{t("perf.profilesTitle")}</div>
      <div className="perf-profile-grid">
        {PERF_PROFILES.map((spec) => {
          const active = spec.id === profile;
          return (
            <button
              key={spec.id}
              type="button"
              className={`perf-profile-card liquid-glass-panel${active ? " perf-profile-card--active" : ""}`}
              onClick={() => selectProfile(spec.id)}
              aria-pressed={active}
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

      {profileError && (
        <div className="settings-inline-alert" role="alert">
          <div className="settings-inline-alert-body">
            <AlertTriangle size={13} aria-hidden="true" />
            <span>{profileError.message}</span>
          </div>
          <div className="settings-inline-alert-actions">
            <button type="button" className="settings-inline-retry-btn" onClick={profileError.retry}>
              {t("common.retry")}
            </button>
            <button
              type="button"
              className="settings-inline-dismiss-btn"
              onClick={() => setProfileError(null)}
              aria-label={t("common.dismiss")}
            >
              <X size={11} />
            </button>
          </div>
        </div>
      )}

      {sampleError && (
        <div className="settings-inline-alert" role="alert">
          <div className="settings-inline-alert-body">
            <AlertTriangle size={13} aria-hidden="true" />
            <span>{sampleError.message}</span>
          </div>
          <div className="settings-inline-alert-actions">
            <button type="button" className="settings-inline-retry-btn" onClick={sampleError.retry}>
              {t("common.retry")}
            </button>
            <button
              type="button"
              className="settings-inline-dismiss-btn"
              onClick={() => setSampleError(null)}
              aria-label={t("common.dismiss")}
            >
              <X size={11} />
            </button>
          </div>
        </div>
      )}

      {/* Health & Sustained Memory Growth Banner */}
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

      {/* KPI Cards */}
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

      {/* Bounded Historical Charts (max 120 samples) */}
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

      {/* Optional Benchmarking Session */}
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

        {benchError && (
          <div className="settings-inline-alert" role="alert">
            <div className="settings-inline-alert-body">
              <AlertTriangle size={13} aria-hidden="true" />
              <span>{benchError.message}</span>
            </div>
            <div className="settings-inline-alert-actions">
              {benchError.retry && (
                <button type="button" className="settings-inline-retry-btn" onClick={benchError.retry}>
                  {t("common.retry")}
                </button>
              )}
              <button
                type="button"
                className="settings-inline-dismiss-btn"
                onClick={() => setBenchError(null)}
                aria-label={t("common.dismiss")}
              >
                <X size={11} />
              </button>
            </div>
          </div>
        )}
      </div>

      {/* Integration Workers */}
      <div className="setting-group-label setting-group-label--spaced">{t("perf.workersTitle")}</div>
      {workersError && (
        <div className="settings-inline-alert" role="alert">
          <div className="settings-inline-alert-body">
            <AlertTriangle size={13} aria-hidden="true" />
            <span>{workersError.message}</span>
          </div>
          <div className="settings-inline-alert-actions">
            <button type="button" className="settings-inline-retry-btn" onClick={workersError.retry}>
              {t("common.retry")}
            </button>
            <button
              type="button"
              className="settings-inline-dismiss-btn"
              onClick={() => setWorkersError(null)}
              aria-label={t("common.dismiss")}
            >
              <X size={11} />
            </button>
          </div>
        </div>
      )}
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

      {/* Process Tree Breakdown (Nectar + WebView2) */}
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

      {/* Transparent Measurement Limitations */}
      <div className="perf-limitations liquid-glass-panel">
        <strong>{t("perf.limitationsTitle")}</strong>
        <p>{t("perf.limitationsBody")}</p>
      </div>
    </div>
  );
}
