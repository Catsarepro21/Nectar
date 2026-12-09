import { motion } from "framer-motion";
import { ArrowDown, ArrowUp, Check, X } from "lucide-react";
import type { TransferDirection, TransferStatus } from "../types";

export interface TransferProgressRingProps {
  progress: number;
  status: TransferStatus;
  direction?: TransferDirection;
  size?: number;
  strokeWidth?: number;
  ringOnly?: boolean;
  className?: string;
}

export function TransferProgressRing({
  progress,
  status,
  direction = "send",
  size = 40,
  strokeWidth = 3,
  ringOnly = false,
  className = "",
}: TransferProgressRingProps) {
  const clamped = Math.max(0, Math.min(1, progress));
  const radius = (size - strokeWidth) / 2;
  const circumference = 2 * Math.PI * radius;
  const dashOffset =
    status === "completed"
      ? 0
      : status === "connecting" || status === "pending_confirmation"
        ? circumference * 0.72
        : circumference * (1 - clamped);

  const isSpinning =
    status === "connecting" || status === "pending_confirmation";
  const isError =
    status === "failed" || status === "rejected" || status === "cancelled";
  const iconSize = Math.max(12, Math.round(size * 0.4));

  return (
    <div
      className={`nd-ring nd-ring--${status} ${className}`.trim()}
      style={{ width: size, height: size }}
      role="progressbar"
      aria-valuemin={0}
      aria-valuemax={100}
      aria-valuenow={Math.round(clamped * 100)}
      aria-label={`Transfer ${status.replace("_", " ")} ${Math.round(clamped * 100)}%`}
    >
      <svg
        aria-hidden="true"
        width={size}
        height={size}
        viewBox={`0 0 ${size} ${size}`}
        className={isSpinning ? "nd-ring-svg nd-ring-svg--spin" : "nd-ring-svg"}
      >
        <circle
          cx={size / 2}
          cy={size / 2}
          r={radius}
          fill="none"
          strokeWidth={strokeWidth}
          className="nd-ring-track"
        />
        <motion.circle
          cx={size / 2}
          cy={size / 2}
          r={radius}
          fill="none"
          strokeWidth={strokeWidth}
          strokeLinecap="round"
          strokeDasharray={circumference}
          initial={false}
          animate={{ strokeDashoffset: dashOffset }}
          transition={{
            type: "spring",
            stiffness: 220,
            damping: 28,
            mass: 0.7,
          }}
          className="nd-ring-fill"
          transform={`rotate(-90 ${size / 2} ${size / 2})`}
        />
      </svg>

      {!ringOnly && (
        <span className="nd-ring-center" aria-hidden="true">
          {status === "completed" ? (
            <Check size={iconSize} strokeWidth={2.5} />
          ) : isError ? (
            <X size={iconSize} strokeWidth={2.5} />
          ) : direction === "receive" ? (
            <ArrowDown size={iconSize} strokeWidth={2.2} />
          ) : (
            <ArrowUp size={iconSize} strokeWidth={2.2} />
          )}
        </span>
      )}
    </div>
  );
}
