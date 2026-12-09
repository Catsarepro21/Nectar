import type { CSSProperties } from "react";
import type { LucideIcon } from "lucide-react";

export const ICON_STROKE_WIDTH = 1.75;

export const ICON_SIZES = {
  xs: 12,
  sm: 14,
  md: 16,
  lg: 18,
  xl: 20,
  dock: 22,
} as const;

export type IconSize = keyof typeof ICON_SIZES | number;

export interface NectarIconProps {
  icon: LucideIcon;
  size?: IconSize;
  strokeWidth?: number;
  className?: string;
  style?: CSSProperties;
  color?: string;
  opacity?: number;
  "aria-hidden"?: boolean | "true" | "false";
  "aria-label"?: string;
}

export function resolveIconSize(size: IconSize = "md"): number {
  return typeof size === "number" ? size : ICON_SIZES[size];
}

export function NectarIcon({
  icon: Icon,
  size = "md",
  strokeWidth = ICON_STROKE_WIDTH,
  className,
  style,
  color,
  opacity,
  "aria-hidden": ariaHidden = true,
  "aria-label": ariaLabel,
}: NectarIconProps) {
  return (
    <Icon
      size={resolveIconSize(size)}
      strokeWidth={strokeWidth}
      className={className}
      style={opacity !== undefined ? { opacity, ...style } : style}
      color={color}
      aria-hidden={ariaLabel ? undefined : ariaHidden}
      aria-label={ariaLabel}
    />
  );
}
