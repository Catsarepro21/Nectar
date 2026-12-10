import React from "react";
import "./ErrorBoundary.css";

export interface WidgetErrorBoundaryProps {
  widgetName: string;
  resetKey?: string | number;
  children: React.ReactNode;
}

interface WidgetErrorBoundaryState {
  hasError: boolean;
  retryCount: number;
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
      this.setState((prev) => ({ hasError: false, retryCount: prev.retryCount + 1 }));
    }
  }

  componentDidCatch(error: Error, info: React.ErrorInfo): void {
    console.error(`[Nectar:Widget:${this.props.widgetName}] Render error caught:`, error, info.componentStack);
  }

  private handleRetry = (): void => {
    this.setState((prev) => ({ hasError: false, retryCount: prev.retryCount + 1 }));
  };

  render(): React.ReactNode {
    if (this.state.hasError) {
      return (
        <div className="nectar-eb-widget" role="alert">
          <span>{this.props.widgetName} paused after an error.</span>
          <button type="button" className="nectar-eb-btn" onClick={this.handleRetry}>
            Retry
          </button>
        </div>
      );
    }
    return <React.Fragment key={this.state.retryCount}>{this.props.children}</React.Fragment>;
  }
}
