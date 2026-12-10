import './platform';
import React from "react";
import ReactDOM from "react-dom/client";
import { MotionConfig } from "framer-motion";
import App from "./App";
import { ShellErrorBoundary } from "./components/ShellErrorBoundary";

ReactDOM.createRoot(document.getElementById("root") as HTMLElement).render(
  <React.StrictMode>
    <MotionConfig reducedMotion="user">
      <ShellErrorBoundary surfaceName="Notch">
        <App />
      </ShellErrorBoundary>
    </MotionConfig>
  </React.StrictMode>,
);
