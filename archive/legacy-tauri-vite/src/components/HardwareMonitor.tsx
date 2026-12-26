import { useEffect, useState } from "react";
import { invoke } from "@tauri-apps/api/core";
import { Cpu, Gauge, HardDrive, MemoryStick, ArrowUpDown, Thermometer } from "lucide-react";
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

function loadLevel(pct: number | null): "ok" | "warm" | "hot" {
  if (pct === null) return "ok";
  if (pct >= 88) return "hot";
  if (pct >= 70) return "warm";
  return "ok";
}

function tempLevel(temp: number | null): "ok" | "warm" | "hot" {
  if (temp === null) return "ok";
  if (temp >= 88) return "hot";
  if (temp >= 76) return "warm";
  return "ok";
}

interface HardwareMonitorProps {
  paused: boolean;
  intervalMs?: number;
}

export function HardwareMonitor({ paused, intervalMs = 2500 }: HardwareMonitorProps) {
  const t = useT();
  const [data, setData] = useState<HardwareTelemetry | null>(null);

  useEffect(() => {
    if (paused) return;
    let active = true;
    let inFlight = false;
    const sample = () => {
      if (!active || inFlight || document.hidden) return;
      inFlight = true;
      invoke<HardwareTelemetry>("get_hardware_telemetry")
        .then((res) => {
          if (active) setData(res);
        })
        .catch(() => {})
        .finally(() => {
          inFlight = false;
        });
    };
    sample();
    const id = window.setInterval(sample, Math.max(1500, intervalMs));
    return () => {
      active = false;
      window.clearInterval(id);
    };
  }, [paused, intervalMs]);

  if (!data) {
    return <div className="hw-loading">{t("hw.loading")}</div>;
  }

  const vramPct =
    data.vram_used_mb !== null && data.vram_total_mb
      ? Math.min(100, Math.round((data.vram_used_mb / data.vram_total_mb) * 100))
      : null;

  return (
    <div className="hw-grid" onClick={(e) => e.stopPropagation()}>
      <div className={`hw-card hw-level--${loadLevel(data.cpu_percent)}`}>
        <div className="hw-card-top">
          <span className="hw-label"><Cpu size={12} /> CPU</span>
          <span className="hw-val">{data.cpu_percent}%</span>
        </div>
        <div className="hw-bar"><span style={{ width: `${Math.min(100, data.cpu_percent)}%` }} /></div>
        <div className={`hw-sub hw-temp--${tempLevel(data.cpu_temp_c)}`}>
          <Thermometer size={10} />
          {data.cpu_temp_c !== null ? `${data.cpu_temp_c.toFixed(0)}°C` : t("hw.na")}
        </div>
      </div>

      <div className={`hw-card hw-level--${loadLevel(data.gpu_percent)}`}>
        <div className="hw-card-top">
          <span className="hw-label"><Gauge size={12} /> GPU</span>
          <span className="hw-val">{data.gpu_percent !== null ? `${data.gpu_percent}%` : t("hw.na")}</span>
        </div>
        <div className="hw-bar"><span style={{ width: `${data.gpu_percent ?? 0}%` }} /></div>
        <div className={`hw-sub hw-temp--${tempLevel(data.gpu_temp_c)}`}>
          {data.gpu_temp_c !== null ? `${data.gpu_temp_c}°C` : t("hw.na")}
          {data.gpu_power_w !== null ? ` · ${data.gpu_power_w.toFixed(0)}W` : ""}
        </div>
      </div>

      <div className={`hw-card hw-level--${loadLevel(data.ram_percent)}`}>
        <div className="hw-card-top">
          <span className="hw-label"><MemoryStick size={12} /> RAM</span>
          <span className="hw-val">{Math.round(data.ram_percent)}%</span>
        </div>
        <div className="hw-bar"><span style={{ width: `${Math.min(100, Math.round(data.ram_percent))}%` }} /></div>
        <div className="hw-sub">
          {fmtGb(data.ram_used_mb)} / {fmtGb(data.ram_total_mb)}
        </div>
      </div>

      <div className={`hw-card hw-level--${loadLevel(vramPct)}`}>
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
