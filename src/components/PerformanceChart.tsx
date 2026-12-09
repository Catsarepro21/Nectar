import { useId, useMemo } from "react";

interface PerformanceChartProps {
  title: string;
  unit: string;
  values: number[];
  secondaryValues?: number[];
  secondaryLabel?: string;
  accent?: string;
  decimals?: number;
  minCeiling?: number;
}

export function PerformanceChart({
  title,
  unit,
  values,
  secondaryValues,
  secondaryLabel,
  accent = "var(--nectar-accent, #a78bfa)",
  decimals = 1,
  minCeiling = 1,
}: PerformanceChartProps) {
  const gradId = useId();
  const width = 260;
  const height = 74;
  const padX = 2;
  const padY = 6;

  const { linePath, areaPath, secondaryPath, current, peak } = useMemo(() => {
    const all = secondaryValues ? [...values, ...secondaryValues] : values;
    const maxVal = Math.max(minCeiling, ...all, 0.001);
    const cur = values.length > 0 ? values[values.length - 1] : 0;
    const pk = values.length > 0 ? Math.max(...values) : 0;

    const toPoints = (series: number[]) => {
      if (series.length === 0) return [];
      const denom = Math.max(1, series.length - 1);
      return series.map((v, i) => {
        const x = padX + (i / denom) * (width - padX * 2);
        const y =
          height - padY - (Math.max(0, v) / maxVal) * (height - padY * 2);
        return [Number(x.toFixed(1)), Number(y.toFixed(1))] as const;
      });
    };

    const pts = toPoints(values);
    const line =
      pts.length > 1
        ? pts.map(([x, y], i) => `${i === 0 ? "M" : "L"}${x},${y}`).join(" ")
        : pts.length === 1
          ? `M${padX},${pts[0][1]} L${width - padX},${pts[0][1]}`
          : "";
    const area =
      pts.length > 1
        ? `${line} L${pts[pts.length - 1][0]},${height - padY} L${pts[0][0]},${height - padY} Z`
        : "";

    const secPts = secondaryValues ? toPoints(secondaryValues) : [];
    const secLine =
      secPts.length > 1
        ? secPts.map(([x, y], i) => `${i === 0 ? "M" : "L"}${x},${y}`).join(" ")
        : "";

    return {
      linePath: line,
      areaPath: area,
      secondaryPath: secLine,
      current: cur,
      peak: pk,
    };
  }, [values, secondaryValues, minCeiling]);

  return (
    <div className="perf-chart-card liquid-glass-panel">
      <div className="perf-chart-head">
        <span className="perf-chart-title">{title}</span>
        <span className="perf-chart-val">
          {current.toFixed(decimals)}
          <span className="perf-chart-unit">{unit}</span>
        </span>
      </div>
      <svg
        className="perf-chart-svg"
        viewBox={`0 0 ${width} ${height}`}
        preserveAspectRatio="none"
        role="img"
        aria-label={`${title}: ${current.toFixed(decimals)} ${unit}`}
      >
        <defs>
          <linearGradient id={gradId} x1="0" y1="0" x2="0" y2="1">
            <stop offset="0%" stopColor={accent} stopOpacity="0.34" />
            <stop offset="100%" stopColor={accent} stopOpacity="0.02" />
          </linearGradient>
        </defs>
        <line
          x1={padX}
          y1={height / 2}
          x2={width - padX}
          y2={height / 2}
          stroke="currentColor"
          strokeOpacity="0.12"
          strokeDasharray="3 3"
        />
        {areaPath && <path d={areaPath} fill={`url(#${gradId})`} />}
        {secondaryPath && (
          <path
            d={secondaryPath}
            fill="none"
            stroke="rgba(255,255,255,0.35)"
            strokeWidth="1.2"
            strokeDasharray="3 2"
          />
        )}
        {linePath && (
          <path
            d={linePath}
            fill="none"
            stroke={accent}
            strokeWidth="1.8"
            strokeLinecap="round"
            strokeLinejoin="round"
          />
        )}
      </svg>
      <div className="perf-chart-foot">
        <span>
          Peak: {peak.toFixed(decimals)} {unit}
        </span>
        {secondaryLabel && (
          <span className="perf-chart-legend">{secondaryLabel}</span>
        )}
        <span>{values.length} samples</span>
      </div>
    </div>
  );
}
