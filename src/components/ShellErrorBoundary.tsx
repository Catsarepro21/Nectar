import React from "react";
import { t } from "../i18n";
import {
  copyDiagnosticsReport,
  detectWindowLabel,
  enableFallbackInteraction,
  hideOverlayWindow,
  quitNectar,
  reportFrontendCrash,
  restoreTaskbar,
} from "../crashBridge";
import "./ErrorBoundary.css";

export type ShellBoundaryVariant =
  | "dock"
  | "notch"
  | "settings"
  | "calendar"
  | "orbit"
  | "overlay";

export interface ShellErrorBoundaryProps {
  windowLabel: string;
  variant: ShellBoundaryVariant;
  children: React.ReactNode;
}

interface ShellErrorBoundaryState {
  hasError: boolean;
  errorMessage: string;
  taskbarRestored: boolean;
  taskbarRestoreFailed: boolean;
  copied: boolean;
}

function safeTranslate(
  key: string,
  fallback: string,
  params?: Record<string, string | number>,
): string {
  try {
    const value = t(key, params);
    if (value && value !== key) return value;
  } catch {
    // Fall back to static English copy if i18n fails
  }
  if (!params) return fallback;
  return fallback.replace(/\{(\w+)\}/g, (m, name) =>
    name in params ? String(params[name]) : m,
  );
}

function PauseCircleIcon() {
  return (
    <svg
      width="20"
      height="20"
      viewBox="0 0 24 24"
      fill="none"
      stroke="currentColor"
      strokeWidth="1.9"
      strokeLinecap="round"
      strokeLinejoin="round"
      aria-hidden="true"
    >
      <circle cx="12" cy="12" r="9.5" />
      <line x1="10" y1="8.75" x2="10" y2="15.25" />
      <line x1="14" y1="8.75" x2="14" y2="15.25" />
    </svg>
  );
}

export class ShellErrorBoundary extends React.Component<
  ShellErrorBoundaryProps,
  ShellErrorBoundaryState
> {
  private barRef = React.createRef<HTMLDivElement>();
  private resizeObserver: ResizeObserver | null = null;
  private copyTimer: number | null = null;
  private mounted = false;

  constructor(props: ShellErrorBoundaryProps) {
    super(props);
    this.state = {
      hasError: false,
      errorMessage: "",
      taskbarRestored: props.variant === "dock",
      taskbarRestoreFailed: false,
      copied: false,
    };
  }

  static getDerivedStateFromError(error: Error): Partial<ShellErrorBoundaryState> {
    return {
      hasError: true,
      errorMessage: error?.message || String(error || "Render error"),
    };
  }

  componentDidMount(): void {
    this.mounted = true;
    if (this.state.hasError) {
      this.attachHitboxSync();
    }
  }

  componentDidUpdate(_prevProps: ShellErrorBoundaryProps, prevState: ShellErrorBoundaryState): void {
    if (!prevState.hasError && this.state.hasError) {
      this.attachHitboxSync();
    }
  }

  componentWillUnmount(): void {
    this.mounted = false;
    this.detachHitboxSync();
    if (this.copyTimer !== null) {
      window.clearTimeout(this.copyTimer);
      this.copyTimer = null;
    }
  }

  componentDidCatch(error: Error, info: React.ErrorInfo): void {
    const label = detectWindowLabel(this.props.windowLabel);
    const message = error?.message || String(error || "Uncaught render error");
    const stack = info?.componentStack || error?.stack || "";

    if (this.props.variant === "overlay") {
      void hideOverlayWindow();
    }

    // Immediately ensure click-through windows become clickable.
    enableFallbackInteraction(this.props.variant);

    void reportFrontendCrash({
      windowLabel: label,
      message,
      componentStack: stack,
      isRoot: true,
      source: "react-root",
    }).then((result) => {
      if (!this.mounted || this.props.variant !== "dock") return;
      if (result.taskbarRestored) {
        this.setState({ taskbarRestored: true, taskbarRestoreFailed: false });
      } else if (!result.logged && !result.rateLimited) {
        this.setState({ taskbarRestored: false, taskbarRestoreFailed: true });
      }
    });
  }

  private syncFallbackRect = (): void => {
    const el = this.barRef.current;
    const rect = el ? el.getBoundingClientRect() : null;
    enableFallbackInteraction(this.props.variant, rect);
  };

  private attachHitboxSync(): void {
    this.detachHitboxSync();
    this.syncFallbackRect();
    if (typeof window !== "undefined") {
      window.addEventListener("resize", this.syncFallbackRect);
    }
    if (typeof ResizeObserver !== "undefined" && this.barRef.current) {
      this.resizeObserver = new ResizeObserver(this.syncFallbackRect);
      this.resizeObserver.observe(this.barRef.current);
    }
  }

  private detachHitboxSync(): void {
    if (typeof window !== "undefined") {
      window.removeEventListener("resize", this.syncFallbackRect);
    }
    if (this.resizeObserver) {
      this.resizeObserver.disconnect();
      this.resizeObserver = null;
    }
  }

  private handleReload = (): void => {
    try {
      window.location.reload();
    } catch {
      this.setState({ hasError: false, errorMessage: "" });
    }
  };

  private handleRestoreTaskbar = (): void => {
    void restoreTaskbar().then((ok) => {
      if (!this.mounted) return;
      this.setState({ taskbarRestored: ok, taskbarRestoreFailed: !ok });
    });
  };

  private handleCopyDiagnostics = (): void => {
    const label = detectWindowLabel(this.props.windowLabel);
    const fallbackSummary = `Nectar frontend crash (${label}): ${this.state.errorMessage}`;
    void copyDiagnosticsReport(fallbackSummary).then((ok) => {
      if (!this.mounted || !ok) return;
      this.setState({ copied: true });
      if (this.copyTimer !== null) window.clearTimeout(this.copyTimer);
      this.copyTimer = window.setTimeout(() => {
        if (this.mounted) this.setState({ copied: false });
      }, 1600);
    });
  };

  private handleQuit = (): void => {
    void quitNectar();
  };

  private getCopy(): { title: string; subtitle: string } {
    const { variant } = this.props;
    if (variant === "dock") {
      return {
        title: safeTranslate("recovery.dock.title", "Nectar Dock paused"),
        subtitle: this.state.taskbarRestoreFailed
          ? safeTranslate(
              "recovery.dock.subtitleFallback",
              "A display error paused Nectar Dock. Restore your taskbar or reload to continue.",
            )
          : safeTranslate(
              "recovery.dock.subtitleRestored",
              "Your Windows taskbar has been restored automatically.",
            ),
      };
    }
    if (variant === "notch") {
      return {
        title: safeTranslate("recovery.notch.title", "Nectar Notch paused"),
        subtitle: safeTranslate(
          "recovery.notch.subtitle",
          "A display error paused the Notch. Reload to restore it.",
        ),
      };
    }
    const surfaceMap: Record<Exclude<ShellBoundaryVariant, "dock" | "notch">, [string, string]> = {
      settings: ["recovery.surface.settings", "Settings"],
      calendar: ["recovery.surface.calendar", "Calendar"],
      orbit: ["recovery.surface.orbit", "Orbit"],
      overlay: ["recovery.surface.overlay", "Overlay"],
    };
    const [surfaceKey, surfaceFallback] = surfaceMap[variant];
    const surfaceName = safeTranslate(surfaceKey, surfaceFallback);
    return {
      title: safeTranslate("recovery.window.title", "Nectar {surface} paused", {
        surface: surfaceName,
      }),
      subtitle: safeTranslate(
        "recovery.window.subtitle",
        "An unexpected display error occurred. Reload to continue.",
      ),
    };
  }

  render(): React.ReactNode {
    if (!this.state.hasError) {
      return this.props.children;
    }

    const { variant } = this.props;
    const { title, subtitle } = this.getCopy();
    const layoutClass =
      variant === "dock"
        ? "nectar-recovery-root--dock"
        : variant === "notch"
          ? "nectar-recovery-root--notch"
          : variant === "overlay"
            ? "nectar-recovery-root--overlay"
            : "nectar-recovery-root--window";

    const showRestoreTaskbarButton =
      variant === "dock" && this.state.taskbarRestoreFailed;

    return (
      <div
        className={`nectar-recovery-root ${layoutClass}`}
        role="alert"
        aria-live="assertive"
        data-nectar-recovery-root={variant}
      >
        <div className="nectar-recovery-bar" ref={this.barRef}>
          <div className="nectar-recovery-info">
            <div className="nectar-recovery-icon">
              <PauseCircleIcon />
            </div>
            <div className="nectar-recovery-copy">
              <h1 className="nectar-recovery-title">{title}</h1>
              <p className="nectar-recovery-subtitle">{subtitle}</p>
            </div>
          </div>

          <div className="nectar-recovery-actions">
            <button
              type="button"
              className="nectar-recovery-btn nectar-recovery-btn--primary"
              onClick={this.handleReload}
            >
              {safeTranslate("recovery.action.reload", "Reload")}
            </button>

            {showRestoreTaskbarButton && (
              <button
                type="button"
                className="nectar-recovery-btn nectar-recovery-btn--secondary"
                onClick={this.handleRestoreTaskbar}
              >
                {this.state.taskbarRestored
                  ? safeTranslate("recovery.action.taskbarRestored", "Taskbar restored")
                  : safeTranslate("recovery.action.restoreTaskbar", "Restore taskbar")}
              </button>
            )}

            <button
              type="button"
              className="nectar-recovery-btn nectar-recovery-btn--secondary"
              onClick={this.handleCopyDiagnostics}
            >
              {this.state.copied
                ? safeTranslate("recovery.action.copied", "Copied")
                : safeTranslate("recovery.action.copyDiagnostics", "Copy diagnostics")}
            </button>

            <button
              type="button"
              className="nectar-recovery-btn nectar-recovery-btn--ghost"
              onClick={this.handleQuit}
            >
              {safeTranslate("recovery.action.quit", "Quit Nectar")}
            </button>
          </div>
        </div>
      </div>
    );
  }
}
