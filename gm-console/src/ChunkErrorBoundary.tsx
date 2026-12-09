import { Component, type ErrorInfo, type ReactNode } from "react";

type Props = {
  resetKey: string;
  children: ReactNode;
};

type State = {
  failed: boolean;
  message: string;
};

export class ChunkErrorBoundary extends Component<Props, State> {
  state: State = { failed: false, message: "" };

  static getDerivedStateFromError(error: unknown): State {
    const msg = error instanceof Error ? error.message : String(error || "页面模块加载失败");
    return { failed: true, message: msg };
  }

  componentDidUpdate(prevProps: Props) {
    if (this.state.failed && prevProps.resetKey !== this.props.resetKey) {
      this.setState({ failed: false, message: "" });
    }
  }

  componentDidCatch(_error: unknown, _info: ErrorInfo) {
    // Error state is rendered inline with explicit retry/reload controls.
  }

  render() {
    if (!this.state.failed) return this.props.children;
    return (
      <div className="glass content-panel" role="alert">
        <h2>页面模块未能加载</h2>
        <p className="muted">
          可能是网络波动或工作台刚刚发布新版本导致旧资源失效。
          {this.state.message ? `（${this.state.message}）` : ""}
        </p>
        <div className="empty-character-actions">
          <button
            type="button"
            className="primary"
            onClick={() => window.location.reload()}
          >
            刷新页面
          </button>
        </div>
      </div>
    );
  }
}
