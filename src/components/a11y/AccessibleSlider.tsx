import type React from "react";

export interface AccessibleSliderProps {
  value: number;
  min: number;
  max: number;
  step?: number;
  pageStep?: number;
  onChange: (value: number) => void;
  ariaLabel: string;
  ariaValueText?: string;
  orientation?: "vertical" | "horizontal";
  className?: string;
  style?: React.CSSProperties;
  title?: string;
  sliderRef?: React.Ref<HTMLDivElement>;
  onMouseDown?: React.MouseEventHandler<HTMLDivElement>;
  onTouchStart?: React.TouchEventHandler<HTMLDivElement>;
  onWheel?: React.WheelEventHandler<HTMLDivElement>;
  children?: React.ReactNode;
}

export function computeNextSliderValue(
  current: number,
  key: string,
  min: number,
  max: number,
  step: number,
  pageStep: number,
): number | null {
  let next: number;
  switch (key) {
    case "ArrowUp":
    case "ArrowRight":
      next = current + step;
      break;
    case "ArrowDown":
    case "ArrowLeft":
      next = current - step;
      break;
    case "PageUp":
      next = current + pageStep;
      break;
    case "PageDown":
      next = current - pageStep;
      break;
    case "Home":
      next = min;
      break;
    case "End":
      next = max;
      break;
    default:
      return null;
  }
  const clamped = Math.max(min, Math.min(max, next));
  // Avoid floating-point drift for fractional steps.
  return Math.round(clamped * 10000) / 10000;
}

export function AccessibleSlider({
  value,
  min,
  max,
  step = 1,
  pageStep = step * 10,
  onChange,
  ariaLabel,
  ariaValueText,
  orientation = "vertical",
  className,
  style,
  title,
  sliderRef,
  onMouseDown,
  onTouchStart,
  onWheel,
  children,
}: AccessibleSliderProps) {
  const handleKeyDown = (e: React.KeyboardEvent<HTMLDivElement>) => {
    const next = computeNextSliderValue(value, e.key, min, max, step, pageStep);
    if (next === null) return;
    e.preventDefault();
    e.stopPropagation();
    if (next !== value) {
      onChange(next);
    }
  };

  return (
    <div
      ref={sliderRef}
      role="slider"
      tabIndex={0}
      aria-valuemin={min}
      aria-valuemax={max}
      aria-valuenow={value}
      aria-valuetext={ariaValueText}
      aria-label={ariaLabel}
      aria-orientation={orientation}
      className={className}
      style={style}
      title={title}
      onMouseDown={onMouseDown}
      onTouchStart={onTouchStart}
      onWheel={onWheel}
      onKeyDown={handleKeyDown}
    >
      {children}
    </div>
  );
}
