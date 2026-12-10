import React from "react";
import "./ErrorBoundary.css";

export interface ShellErrorBoundaryProps {
  surfaceName: string;
  children: React.ReactNode;
}

interface ShellErrorBoundaryState {
  hasError: boolean;
  retryCount: number;
}

/**
 * Isolates fatal React render exceptions per shell surface (Notch, Dock, Orbit)
 * without mutating native Windows taskbar state automatically.
 */
export class ShellErrorBoundary extends React.Component<
  ShellErrorBoundaryProps,
  ShellErrorBoundaryState
> {
  constructor(props: ShellErrorBoundaryProps) {
    super(props);
    this.state = { hasError: false, retryCount: 0 };
  }

  static getDerivedStateFromError(): Partial<ShellErrorBoundaryState> {
    return { hasError: true };
  }

  componentDidCatch(error: Error, info: React.ErrorInfo): void {
    console.error(`[Nectar:${this.props.surfaceName}] Render error caught:`, error, info.componentStack);
  }

  private handleRetry = (): void => {
    this.setState((prev) => ({ hasError: false, retryCount: prev.retryCount + 1 }));
  };

  private handleReload = (): void => {
    window.location.reload();
  };

  render(): React.ReactNode {
    if (this.state.hasError) {
      return (
        <div className="nectar-eb-shell" role="alert">
          <div className="nectar-eb-shell-title">{this.props.surfaceName} hit an unexpected error</div>
          <div className="nectar-eb-shell-actions">
            <button type="button" className="nectar-eb-btn" onClick={this.handleRetry}>
              Retry
            </button>
            <button type="button" className="nectar-eb-btn" onClick={this.handleReload}>
              Reload surface
            </button>
          </div>
        </div>
      );
    }
    return <React.Fragment key={this.state.retryCount}>{this.props.children}</React.Fragment>;
  }
}
