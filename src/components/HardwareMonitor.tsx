import { useCallback, useEffect, useRef, useState } from "react";
import { invoke } from "@tauri-apps/api/core";
import {
  AlertTriangle,
  ArrowUpDown,
  Cpu,
  Gauge,
  HardDrive,
  MemoryStick,
  Moon,
  RefreshCw,
  Thermometer,
} from "lucide-react";
import { useT } from "../i18n";
import "./panels.css";

export interface HardwareTelemetry {
  cpu_percent: number;
  cpu_temp_c: number | null;
  ram_percent: number;
  ram_used_mb: number;
  ram_total_mb: number;
  gpu_name: string | null;
  gpu_percent: number | null;
  gpu_temp_c: number | null;
  gpu_power_w: number | null;
  vram_used_mb: number | null;
  vram_total_mb: number | null;
  disk_free_gb: number;
  net_up_bps: number;
  net_down_bps: number;
}

function fmtGb(mb: number): string {
  return `${(mb / 1024).toFixed(1)} GB`;
}

function fmtSpeed(bps: number): string {
  if (bps < 1024) return `${bps} B/s`;
  if (bps < 1024 * 1024) return `${(bps / 1024).toFixed(0)} KB/s`;
  return `${(bps / (1024 * 1024)).toFixed(1)} MB/s`;
}

interface HardwareMonitorProps {
  paused: boolean;
  intervalMs?: number;
  dndActive?: boolean;
}

export function HardwareMonitor({ paused, intervalMs = 2500, dndActive = false }: HardwareMonitorProps) {
  const t = useT();
  const [data, setData] = useState<HardwareTelemetry | null>(null);
  const [error, setError] = useState<string | null>(null);
  const [retrying, setRetrying] = useState(false);
  const activeRef = useRef(true);
  const inFlightRef = useRef(false);

  const sample = useCallback(
    (manual = false) => {
      if (!activeRef.current || inFlightRef.current) return;
      if (!manual && (paused || document.hidden)) return;
      inFlightRef.current = true;
      if (manual) setRetrying(true);
      invoke<HardwareTelemetry>("get_hardware_telemetry")
        .then((res) => {
          if (!activeRef.current) return;
          setData(res);
          setError(null);
        })
        .catch(() => {
          if (!activeRef.current) return;
          setError(t("hw.error"));
        })
        .finally(() => {
          inFlightRef.current = false;
          if (activeRef.current) setRetrying(false);
        });
    },
    [paused, t],
  );

  useEffect(() => {
    activeRef.current = true;
    return () => {
      activeRef.current = false;
    };
  }, []);

  useEffect(() => {
    if (paused) return;
    sample(false);
    const id = window.setInterval(() => sample(false), Math.max(1500, intervalMs));
    return () => {
      window.clearInterval(id);
    };
  }, [paused, intervalMs, sample]);

  const handleRetry = () => {
    sample(true);
  };

  if (!data && error) {
    return (
      <div className="hw-error-wrap" onClick={(e) => e.stopPropagation()}>
        <div className="hw-header">
          <div className="hw-header-title">
            <span className="hw-status-dot hw-status-dot--error" aria-hidden="true" />
            <span>{t("hw.title")}</span>
          </div>
          {dndActive && (
            <span className="hw-dnd-badge" title={t("dnd.activeTitle")}>
              <Moon size={10} />
              <span>{t("dnd.badge")}</span>
            </span>
          )}
        </div>
        <div className="hw-error-card" role="alert">
          <div className="hw-error-body">
            <AlertTriangle size={14} className="hw-error-icon" aria-hidden="true" />
            <p className="hw-error-text">{error}</p>
          </div>
          <button
            type="button"
            className="hw-retry-btn"
            disabled={retrying}
            onClick={handleRetry}
          >
            {retrying ? t("hw.retrying") : t("hw.retry")}
          </button>
        </div>
      </div>
    );
  }

  if (!data) {
    return <div className="hw-loading">{t("hw.loading")}</div>;
  }

  const vramPct =
    data.vram_used_mb !== null && data.vram_total_mb
      ? Math.min(100, Math.round((data.vram_used_mb / data.vram_total_mb) * 100))
      : null;

  return (
    <div className="hw-grid" onClick={(e) => e.stopPropagation()}>
      {dndActive && !error && (
        <div className="hw-header hw-header--inline">
          <div className="hw-header-title">
            <span className="hw-status-dot" aria-hidden="true" />
            <span>{t("hw.title")}</span>
          </div>
          <span className="hw-dnd-badge" title={t("dnd.activeTitle")}>
            <Moon size={10} />
            <span>{t("dnd.badge")}</span>
          </span>
        </div>
      )}

      {error && (
        <div className="hw-stale-strip" role="alert">
          <span className="hw-stale-msg">
            <AlertTriangle size={11} aria-hidden="true" />
            <span>{t("hw.staleError")}</span>
          </span>
          <button
            type="button"
            className="hw-retry-btn hw-retry-btn--compact"
            disabled={retrying}
            onClick={handleRetry}
          >
            <RefreshCw size={10} className={retrying ? "spin" : ""} aria-hidden="true" />
            <span>{retrying ? t("hw.retrying") : t("hw.retry")}</span>
          </button>
        </div>
      )}
      <div className="hw-card">
        <div className="hw-card-top">
          <span className="hw-label"><Cpu size={12} /> CPU</span>
          <span className="hw-val">{data.cpu_percent}%</span>
        </div>
        <div className="hw-bar"><span style={{ width: `${Math.min(100, data.cpu_percent)}%` }} /></div>
        <div className="hw-sub">
          <Thermometer size={10} />
          {data.cpu_temp_c !== null ? `${data.cpu_temp_c.toFixed(0)}°C` : t("hw.na")}
        </div>
      </div>

      <div className="hw-card">
        <div className="hw-card-top">
          <span className="hw-label"><Gauge size={12} /> GPU</span>
          <span className="hw-val">{data.gpu_percent !== null ? `${data.gpu_percent}%` : t("hw.na")}</span>
        </div>
        <div className="hw-bar"><span style={{ width: `${data.gpu_percent ?? 0}%` }} /></div>
        <div className="hw-sub">
          {data.gpu_temp_c !== null ? `${data.gpu_temp_c}°C` : t("hw.na")}
          {data.gpu_power_w !== null ? ` · ${data.gpu_power_w.toFixed(0)}W` : ""}
        </div>
      </div>

      <div className="hw-card">
        <div className="hw-card-top">
          <span className="hw-label"><MemoryStick size={12} /> RAM</span>
          <span className="hw-val">{Math.round(data.ram_percent)}%</span>
        </div>
        <div className="hw-bar"><span style={{ width: `${Math.min(100, Math.round(data.ram_percent))}%` }} /></div>
        <div className="hw-sub">
          {fmtGb(data.ram_used_mb)} / {fmtGb(data.ram_total_mb)}
        </div>
      </div>

      <div className="hw-card">
        <div className="hw-card-top">
          <span className="hw-label"><HardDrive size={12} /> VRAM</span>
          <span className="hw-val">{vramPct !== null ? `${vramPct}%` : t("hw.na")}</span>
        </div>
        <div className="hw-bar"><span style={{ width: `${vramPct ?? 0}%` }} /></div>
        <div className="hw-sub">
          {data.vram_used_mb !== null && data.vram_total_mb
            ? `${fmtGb(data.vram_used_mb)} / ${fmtGb(data.vram_total_mb)}`
            : `${data.disk_free_gb} GB ${t("hw.diskFree")}`}
        </div>
      </div>

      <div className="hw-footer">
        <span><HardDrive size={10} /> {data.disk_free_gb} GB {t("hw.diskFree")}</span>
        <span><ArrowUpDown size={10} /> ↑{fmtSpeed(data.net_up_bps)} ↓{fmtSpeed(data.net_down_bps)}</span>
      </div>
    </div>
  );
}
