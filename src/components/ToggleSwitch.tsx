import type { ChangeEventHandler } from "react";

export interface ToggleSwitchProps {
  checked: boolean;
  onChange: ChangeEventHandler<HTMLInputElement>;
  disabled?: boolean;
  ariaLabel?: string;
  id?: string;
  className?: string;
}

export function ToggleSwitch({
  checked,
  onChange,
  disabled,
  ariaLabel,
  id,
  className,
}: ToggleSwitchProps) {
  return (
    <label className={className ? `toggle-switch ${className}` : "toggle-switch"}>
      <input
        id={id}
        type="checkbox"
        checked={checked}
        disabled={disabled}
        aria-label={ariaLabel}
        onChange={onChange}
      />
      <span className="slider" />
    </label>
  );
}
