import React, { useCallback, useEffect, useRef } from "react";

function getDirectMenuItems(container: HTMLElement | null): HTMLElement[] {
  if (!container) return [];
  const all = Array.from(container.querySelectorAll<HTMLElement>('[role="menuitem"]:not([disabled])'));
  return all.filter((el) => el.closest('[role="menu"]') === container);
}

function setRovingTabIndex(items: HTMLElement[], activeIndex: number): void {
  items.forEach((item, idx) => {
    item.tabIndex = idx === activeIndex ? 0 : -1;
  });
}

function focusMenuItem(items: HTMLElement[], index: number): void {
  if (items.length === 0) return;
  const wrapped = ((index % items.length) + items.length) % items.length;
  setRovingTabIndex(items, wrapped);
  items[wrapped].focus();
}

export interface AccessibleMenuProps {
  children: React.ReactNode;
  className?: string;
  style?: React.CSSProperties;
  ariaLabel?: string;
  menuRef?: React.RefObject<HTMLDivElement | null>;
  onClose?: () => void;
  autoFocus?: boolean;
  onClick?: React.MouseEventHandler<HTMLDivElement>;
}

export function AccessibleMenu({
  children,
  className,
  style,
  ariaLabel,
  menuRef,
  onClose,
  autoFocus = true,
  onClick,
}: AccessibleMenuProps) {
  const internalRef = useRef<HTMLDivElement>(null);
  const resolvedRef = menuRef ?? internalRef;

  useEffect(() => {
    const container = resolvedRef.current;
    const items = getDirectMenuItems(container);
    if (items.length === 0) return;
    setRovingTabIndex(items, 0);
    if (autoFocus) {
      // Defer slightly so native focus acquisition settles cleanly if needed.
      requestAnimationFrame(() => {
        if (!container?.contains(document.activeElement)) {
          items[0]?.focus();
        }
      });
    }
  }, [autoFocus, resolvedRef]);

  const handleKeyDown = useCallback(
    (e: React.KeyboardEvent<HTMLDivElement>) => {
      const container = resolvedRef.current;
      if (!container) return;
      // Only handle events targeting items directly in this menu, not nested submenus.
      const target = e.target as HTMLElement | null;
      if (target && target.closest('[role="menu"]') !== container) return;

      const items = getDirectMenuItems(container);
      if (items.length === 0) return;
      const currentIndex = Math.max(0, items.indexOf(target as HTMLElement));

      switch (e.key) {
        case "ArrowDown":
          e.preventDefault();
          e.stopPropagation();
          focusMenuItem(items, currentIndex + 1);
          break;
        case "ArrowUp":
          e.preventDefault();
          e.stopPropagation();
          focusMenuItem(items, currentIndex - 1);
          break;
        case "Home":
          e.preventDefault();
          e.stopPropagation();
          focusMenuItem(items, 0);
          break;
        case "End":
          e.preventDefault();
          e.stopPropagation();
          focusMenuItem(items, items.length - 1);
          break;
        case "Escape":
          e.preventDefault();
          e.stopPropagation();
          onClose?.();
          break;
      }
    },
    [onClose, resolvedRef],
  );

  return (
    <div
      ref={resolvedRef}
      role="menu"
      aria-label={ariaLabel}
      className={className}
      style={style}
      onClick={onClick}
      onKeyDown={handleKeyDown}
    >
      {children}
    </div>
  );
}

export interface AccessibleMenuItemProps {
  children: React.ReactNode;
  onSelect: () => void;
  className?: string;
  danger?: boolean;
  disabled?: boolean;
}

export function AccessibleMenuItem({
  children,
  onSelect,
  className = "",
  danger = false,
  disabled = false,
}: AccessibleMenuItemProps) {
  return (
    <button
      type="button"
      role="menuitem"
      tabIndex={-1}
      disabled={disabled}
      className={`menu-item${danger ? " quit" : ""}${className ? ` ${className}` : ""}`}
      onClick={(e) => {
        e.stopPropagation();
        onSelect();
      }}
    >
      {children}
    </button>
  );
}

export function AccessibleMenuDivider() {
  return <div role="separator" className="menu-divider" />;
}

export interface AccessibleSubmenuItemProps {
  label: React.ReactNode;
  open: boolean;
  onOpenChange: (open: boolean) => void;
  children: React.ReactNode;
  className?: string;
  submenuAriaLabel?: string;
}

export function AccessibleSubmenuItem({
  label,
  open,
  onOpenChange,
  children,
  className = "",
  submenuAriaLabel,
}: AccessibleSubmenuItemProps) {
  const triggerRef = useRef<HTMLButtonElement>(null);
  const submenuRef = useRef<HTMLDivElement>(null);
  const focusFirstOnOpenRef = useRef(false);

  useEffect(() => {
    const submenu = submenuRef.current;
    if (!submenu) return;
    const items = getDirectMenuItems(submenu);
    setRovingTabIndex(items, 0);
    if (open && focusFirstOnOpenRef.current) {
      focusFirstOnOpenRef.current = false;
      requestAnimationFrame(() => {
        const currentItems = getDirectMenuItems(submenuRef.current);
        focusMenuItem(currentItems, 0);
      });
    }
  }, [open]);

  const openViaKeyboard = () => {
    focusFirstOnOpenRef.current = true;
    onOpenChange(true);
    // If already open, move focus immediately into the submenu.
    if (open) {
      focusFirstOnOpenRef.current = false;
      const items = getDirectMenuItems(submenuRef.current);
      focusMenuItem(items, 0);
    }
  };

  const closeAndReturnFocus = () => {
    onOpenChange(false);
    triggerRef.current?.focus();
  };

  const handleTriggerKeyDown = (e: React.KeyboardEvent<HTMLButtonElement>) => {
    if (e.key === "ArrowRight" || e.key === "Enter" || e.key === " ") {
      e.preventDefault();
      e.stopPropagation();
      openViaKeyboard();
    } else if (e.key === "ArrowLeft" && open) {
      e.preventDefault();
      e.stopPropagation();
      onOpenChange(false);
    }
  };

  const handleSubmenuKeyDown = (e: React.KeyboardEvent<HTMLDivElement>) => {
    const submenu = submenuRef.current;
    if (!submenu) return;
    const items = getDirectMenuItems(submenu);
    if (items.length === 0) return;
    const target = e.target as HTMLElement | null;
    const currentIndex = Math.max(0, items.indexOf(target as HTMLElement));

    switch (e.key) {
      case "ArrowDown":
        e.preventDefault();
        e.stopPropagation();
        focusMenuItem(items, currentIndex + 1);
        break;
      case "ArrowUp":
        e.preventDefault();
        e.stopPropagation();
        focusMenuItem(items, currentIndex - 1);
        break;
      case "Home":
        e.preventDefault();
        e.stopPropagation();
        focusMenuItem(items, 0);
        break;
      case "End":
        e.preventDefault();
        e.stopPropagation();
        focusMenuItem(items, items.length - 1);
        break;
      case "ArrowLeft":
      case "Escape":
        e.preventDefault();
        e.stopPropagation();
        closeAndReturnFocus();
        break;
    }
  };

  return (
    <div
      className={`has-submenu${open ? " submenu-open" : ""}${className ? ` ${className}` : ""}`}
      onMouseEnter={() => onOpenChange(true)}
      onMouseLeave={() => onOpenChange(false)}
    >
      <button
        ref={triggerRef}
        type="button"
        role="menuitem"
        tabIndex={-1}
        aria-haspopup="menu"
        aria-expanded={open}
        className="menu-item has-submenu-trigger"
        onClick={(e) => {
          e.stopPropagation();
          openViaKeyboard();
        }}
        onKeyDown={handleTriggerKeyDown}
      >
        <span>{label}</span>
        <span className="submenu-arrow" aria-hidden="true">▶</span>
      </button>
      <div
        ref={submenuRef}
        role="menu"
        aria-label={submenuAriaLabel}
        className="submenu"
        onKeyDown={handleSubmenuKeyDown}
      >
        {children}
      </div>
    </div>
  );
}
