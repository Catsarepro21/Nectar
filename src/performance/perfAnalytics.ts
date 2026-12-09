export const MAX_HISTORY_SAMPLES = 120;

export type PerfProfileId = "eco" | "balanced" | "smooth" | "adaptive";

export interface PerfProfileSpec {
  id: PerfProfileId;
  labelKey: string;
  descKey: string;
  sampleIntervalMs: number;
  animationMode: "minimal" | "standard" | "fluid" | "adaptive";
  glassTier: "light" | "balanced" | "full" | "adaptive";
}

export const PERF_PROFILES: PerfProfileSpec[] = [
  {
    id: "eco",
    labelKey: "perf.profile.eco",
    descKey: "perf.profile.ecoDesc",
    sampleIntervalMs: 4000,
    animationMode: "minimal",
    glassTier: "light",
  },
  {
    id: "balanced",
    labelKey: "perf.profile.balanced",
    descKey: "perf.profile.balancedDesc",
    sampleIntervalMs: 2500,
    animationMode: "standard",
    glassTier: "balanced",
  },
  {
    id: "smooth",
    labelKey: "perf.profile.smooth",
    descKey: "perf.profile.smoothDesc",
    sampleIntervalMs: 1500,
    animationMode: "fluid",
    glassTier: "full",
  },
  {
    id: "adaptive",
    labelKey: "perf.profile.adaptive",
    descKey: "perf.profile.adaptiveDesc",
    sampleIntervalMs: 2500,
    animationMode: "adaptive",
    glassTier: "adaptive",
  },
];

export function normalizePerfProfile(
  raw: string | null | undefined,
): PerfProfileId {
  if (
    raw === "eco" ||
    raw === "balanced" ||
    raw === "smooth" ||
    raw === "adaptive"
  ) {
    return raw;
  }
  return "balanced";
}

export interface ProcessMetrics {
  pid: number;
  parentPid: number;
  name: string;
  role: "nectar" | "webview2" | "child" | string;
  cpuPercent: number;
  privateBytes: number;
  workingSetBytes: number;
  readBps: number;
  writeBps: number;
  handles: number;
  threads: number;
}

export interface ProcessTreeSnapshot {
  timestampMs: number;
  rootPid: number;
  sampleElapsedSec: number;
  logicalCpus: number;
  totalProcesses: number;
  webview2Processes: number;
  totalCpuPercent: number;
  totalPrivateBytes: number;
  totalWorkingSetBytes: number;
  totalReadBps: number;
  totalWriteBps: number;
  totalHandles: number;
  totalThreads: number;
  gpuPercent: number | null;
  gpuName: string | null;
  gpuVramUsedMb: number | null;
  gpuVramTotalMb: number | null;
  gpuScope: "system-nvml" | "unavailable" | string;
  processes: ProcessMetrics[];
}

export interface PerfSamplePoint {
  timestampMs: number;
  cpuPercent: number;
  privateMiB: number;
  workingSetMiB: number;
  readKBps: number;
  writeKBps: number;
  handles: number;
  threads: number;
  gpuPercent: number | null;
}

export interface HealthAlert {
  id: "memory-growth" | "high-cpu" | "handle-growth" | "high-io";
  severity: "info" | "warn" | "critical";
  title: string;
  detail: string;
}

export interface BenchmarkSummary {
  sampleCount: number;
  durationSeconds: number;
  avgCpuPercent: number;
  p95CpuPercent: number;
  maxCpuPercent: number;
  startPrivateMiB: number;
  endPrivateMiB: number;
  deltaPrivateMiB: number;
  peakPrivateMiB: number;
  privateSlopeMiBPerHour: number;
  peakWorkingSetMiB: number;
  peakHandles: number;
  handleDelta: number;
  peakThreads: number;
  avgReadKBps: number;
  avgWriteKBps: number;
  alerts: HealthAlert[];
}

export function bytesToMiB(bytes: number): number {
  return Math.round((bytes / 1048576) * 100) / 100;
}

export function snapshotToSample(s: ProcessTreeSnapshot): PerfSamplePoint {
  return {
    timestampMs: s.timestampMs,
    cpuPercent: s.totalCpuPercent,
    privateMiB: bytesToMiB(s.totalPrivateBytes),
    workingSetMiB: bytesToMiB(s.totalWorkingSetBytes),
    readKBps: Math.round((s.totalReadBps / 1024) * 10) / 10,
    writeKBps: Math.round((s.totalWriteBps / 1024) * 10) / 10,
    handles: s.totalHandles,
    threads: s.totalThreads,
    gpuPercent: s.gpuPercent,
  };
}

export function appendBoundedSample<T>(
  history: readonly T[],
  next: T,
  maxLen: number = MAX_HISTORY_SAMPLES,
): T[] {
  const cap = Math.max(1, maxLen);
  if (history.length < cap) {
    return [...history, next];
  }
  return [...history.slice(history.length - cap + 1), next];
}

/**
 * Computes ordinary least-squares slope of `privateMiB` in MiB/hour.
 * Explicitly operates on Private Committed Memory (never Working Set).
 */
export function computePrivateMemorySlopeMiBPerHour(
  samples: readonly PerfSamplePoint[],
): number {
  if (samples.length < 3) return 0;
  const t0 = samples[0].timestampMs;
  const spanMs = samples[samples.length - 1].timestampMs - t0;
  if (spanMs <= 0) return 0;

  let sumX = 0;
  let sumY = 0;
  let sumXX = 0;
  let sumXY = 0;
  const n = samples.length;

  for (const s of samples) {
    const xHours = (s.timestampMs - t0) / 3_600_000;
    const y = s.privateMiB;
    sumX += xHours;
    sumY += y;
    sumXX += xHours * xHours;
    sumXY += xHours * y;
  }

  const denom = n * sumXX - sumX * sumX;
  if (Math.abs(denom) < 1e-12) return 0;
  return Math.round(((n * sumXY - sumX * sumY) / denom) * 100) / 100;
}

export function percentile(values: readonly number[], p: number): number {
  if (values.length === 0) return 0;
  const sorted = [...values].sort((a, b) => a - b);
  const idx = Math.min(
    sorted.length - 1,
    Math.max(0, Math.ceil((p / 100) * sorted.length) - 1),
  );
  return sorted[idx];
}

/**
 * Identifies sustained Private Committed Memory growth and excessive CPU / handle / I/O usage.
 */
export function analyzePerformanceHealth(
  samples: readonly PerfSamplePoint[],
): HealthAlert[] {
  if (samples.length < 2) return [];
  const alerts: HealthAlert[] = [];

  const first = samples[0];
  const last = samples[samples.length - 1];
  const deltaPrivate =
    Math.round((last.privateMiB - first.privateMiB) * 100) / 100;
  const slopePerHour = computePrivateMemorySlopeMiBPerHour(samples);

  let nonDecreasingSteps = 0;
  for (let i = 1; i < samples.length; i++) {
    if (samples[i].privateMiB >= samples[i - 1].privateMiB - 0.1) {
      nonDecreasingSteps++;
    }
  }
  const monotonicRatio = nonDecreasingSteps / (samples.length - 1);

  if (
    samples.length >= 6 &&
    ((deltaPrivate >= 4 && slopePerHour >= 6 && monotonicRatio >= 0.7) ||
      deltaPrivate >= 16)
  ) {
    alerts.push({
      id: "memory-growth",
      severity: deltaPrivate >= 16 || slopePerHour >= 25 ? "critical" : "warn",
      title: "Sustained Private Memory Growth",
      detail: `+${deltaPrivate.toFixed(1)} MiB private commit (${slopePerHour.toFixed(1)} MiB/hr trend). Inspect WebView2 sub-processes and enabled integrations.`,
    });
  }

  const cpuSamples = samples.slice(1).map((s) => s.cpuPercent);
  const avgCpu =
    cpuSamples.length > 0
      ? cpuSamples.reduce((a, b) => a + b, 0) / cpuSamples.length
      : last.cpuPercent;
  if (samples.length >= 4 && avgCpu > 0.5) {
    alerts.push({
      id: "high-cpu",
      severity: avgCpu > 2.5 ? "critical" : "warn",
      title: "Elevated Process-Tree CPU",
      detail: `Average ${avgCpu.toFixed(2)}% system CPU (idle target < 0.50%). Consider Eco profile or disabling unused integrations.`,
    });
  }

  const handleDelta = last.handles - first.handles;
  if (samples.length >= 6 && handleDelta >= 150) {
    alerts.push({
      id: "handle-growth",
      severity: handleDelta >= 500 ? "critical" : "warn",
      title: "Sustained Handle Growth",
      detail: `Open handles grew by +${handleDelta} across the window (total ${last.handles}).`,
    });
  }

  const avgWriteKBps =
    samples.slice(1).reduce((a, b) => a + b.writeKBps, 0) /
    Math.max(1, samples.length - 1);
  if (samples.length >= 4 && avgWriteKBps > 50) {
    alerts.push({
      id: "high-io",
      severity: avgWriteKBps > 250 ? "critical" : "warn",
      title: "High I/O Write Activity",
      detail: `Average ${avgWriteKBps.toFixed(1)} KB/s write transfer (includes non-disk IPC I/O).`,
    });
  }

  return alerts;
}

export function summarizeBenchmarkSession(
  samples: readonly PerfSamplePoint[],
): BenchmarkSummary {
  if (samples.length === 0) {
    return {
      sampleCount: 0,
      durationSeconds: 0,
      avgCpuPercent: 0,
      p95CpuPercent: 0,
      maxCpuPercent: 0,
      startPrivateMiB: 0,
      endPrivateMiB: 0,
      deltaPrivateMiB: 0,
      peakPrivateMiB: 0,
      privateSlopeMiBPerHour: 0,
      peakWorkingSetMiB: 0,
      peakHandles: 0,
      handleDelta: 0,
      peakThreads: 0,
      avgReadKBps: 0,
      avgWriteKBps: 0,
      alerts: [],
    };
  }

  const first = samples[0];
  const last = samples[samples.length - 1];
  const durationSeconds = Math.max(
    0,
    Math.round(((last.timestampMs - first.timestampMs) / 1000) * 10) / 10,
  );
  const cpus = samples.map((s) => s.cpuPercent);
  const avgCpu = cpus.reduce((a, b) => a + b, 0) / cpus.length;
  const maxCpu = Math.max(...cpus);
  const p95Cpu = percentile(cpus, 95);

  const privates = samples.map((s) => s.privateMiB);
  const ws = samples.map((s) => s.workingSetMiB);
  const handles = samples.map((s) => s.handles);
  const threads = samples.map((s) => s.threads);
  const avgRead = samples.reduce((a, b) => a + b.readKBps, 0) / samples.length;
  const avgWrite =
    samples.reduce((a, b) => a + b.writeKBps, 0) / samples.length;

  return {
    sampleCount: samples.length,
    durationSeconds,
    avgCpuPercent: Math.round(avgCpu * 1000) / 1000,
    p95CpuPercent: Math.round(p95Cpu * 1000) / 1000,
    maxCpuPercent: Math.round(maxCpu * 1000) / 1000,
    startPrivateMiB: first.privateMiB,
    endPrivateMiB: last.privateMiB,
    deltaPrivateMiB:
      Math.round((last.privateMiB - first.privateMiB) * 100) / 100,
    peakPrivateMiB: Math.max(...privates),
    privateSlopeMiBPerHour: computePrivateMemorySlopeMiBPerHour(samples),
    peakWorkingSetMiB: Math.max(...ws),
    peakHandles: Math.max(...handles),
    handleDelta: last.handles - first.handles,
    peakThreads: Math.max(...threads),
    avgReadKBps: Math.round(avgRead * 10) / 10,
    avgWriteKBps: Math.round(avgWrite * 10) / 10,
    alerts: analyzePerformanceHealth(samples),
  };
}
