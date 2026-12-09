import React from "react";
import { t } from "../i18n";
import { detectWindowLabel, reportFrontendCrash } from "../crashBridge";
import "./ErrorBoundary.css";

export interface WidgetErrorBoundaryProps {
  /** Human-readable fallback name, e.g. "Clock widget" or "Calendar widget" */
  widgetName: string;
  /** Optional i18n key for widgetName */
  widgetNameKey?: string;
  /** Window label for crash reporting (e.g. "dock" or "main") */
  windowLabel?: string;
  /** "inline" for compact Dock widgets; "panel" for Notch sub-panels */
  variant?: "inline" | "panel";
  /** Optional key that resets the boundary when changed */
  resetKey?: string | number;
  children: React.ReactNode;
}

interface WidgetErrorBoundaryState {
  hasError: boolean;
  retryCount: number;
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
    // Ignore i18n failures inside fallback UI
  }
  if (!params) return fallback;
  return fallback.replace(/\{(\w+)\}/g, (m, name) =>
    name in params ? String(params[name]) : m,
  );
}

function WarningTriangleIcon() {
  return (
    <svg
      width="15"
      height="15"
      viewBox="0 0 24 24"
      fill="none"
      stroke="currentColor"
      strokeWidth="2"
      strokeLinecap="round"
      strokeLinejoin="round"
      aria-hidden="true"
    >
      <path d="M10.29 3.86L1.82 18a2 2 0 0 0 1.71 3h16.94a2 2 0 0 0 1.71-3L13.71 3.86a2 2 0 0 0-3.42 0z" />
      <line x1="12" y1="9" x2="12" y2="13" />
      <line x1="12" y1="17" x2="12.01" y2="17" />
    </svg>
  );
}

export class WidgetErrorBoundary extends React.Component<
  WidgetErrorBoundaryProps,
  WidgetErrorBoundaryState
> {
  constructor(props: WidgetErrorBoundaryProps) {
    super(props);
    this.state = { hasError: false, retryCount: 0 };
  }

  static getDerivedStateFromError(): Partial<WidgetErrorBoundaryState> {
    return { hasError: true };
  }

  componentDidUpdate(prevProps: WidgetErrorBoundaryProps): void {
    if (
      this.state.hasError &&
      this.props.resetKey !== undefined &&
      prevProps.resetKey !== this.props.resetKey
    ) {
      this.setState((prev) => ({
        hasError: false,
        retryCount: prev.retryCount + 1,
      }));
    }
  }

  componentDidCatch(error: Error, info: React.ErrorInfo): void {
    const windowLabel = detectWindowLabel(this.props.windowLabel || "unknown");
    const message = error?.message || String(error || "Widget render error");
    const stack = info?.componentStack || error?.stack || "";

    void reportFrontendCrash({
      windowLabel,
      message,
      componentStack: stack,
      isRoot: false,
      source: `react-widget:${this.props.widgetName}`,
    });
  }

  private handleRetry = (e: React.MouseEvent<HTMLButtonElement>): void => {
    e.stopPropagation();
    this.setState((prev) => ({
      hasError: false,
      retryCount: prev.retryCount + 1,
    }));
  };

  render(): React.ReactNode {
    if (!this.state.hasError) {
      return (
        <React.Fragment key={this.state.retryCount}>
          {this.props.children}
        </React.Fragment>
      );
    }

    const label = this.props.widgetNameKey
      ? safeTranslate(this.props.widgetNameKey, this.props.widgetName)
      : this.props.widgetName;
    const pausedText = safeTranslate(
      "recovery.widget.paused",
      "{widget} paused",
      { widget: label },
    );
    const retryText = safeTranslate("recovery.action.retry", "Retry");

    if (this.props.variant === "inline") {
      return (
        <div
          className="nectar-widget-chip"
          role="status"
          data-nectar-widget-fallback={this.props.widgetName}
          onClick={(e) => e.stopPropagation()}
        >
          <span className="nectar-widget-chip-icon">
            <WarningTriangleIcon />
          </span>
          <span>{pausedText}</span>
          <button
            type="button"
            className="nectar-widget-chip-btn"
            onClick={this.handleRetry}
          >
            {retryText}
          </button>
        </div>
      );
    }

    return (
      <div
        className="nectar-widget-panel-fallback"
        role="status"
        data-nectar-widget-fallback={this.props.widgetName}
        onClick={(e) => e.stopPropagation()}
      >
        <div className="nectar-widget-panel-copy">
          <span className="nectar-widget-chip-icon">
            <WarningTriangleIcon />
          </span>
          <div>
            <p className="nectar-widget-panel-title">{pausedText}</p>
            <p className="nectar-widget-panel-hint">
              {safeTranslate(
                "recovery.widget.panelHint",
                "This panel ran into a display error.",
              )}
            </p>
          </div>
        </div>
        <button
          type="button"
          className="nectar-widget-chip-btn"
          onClick={this.handleRetry}
        >
          {retryText}
        </button>
      </div>
    );
  }
}
