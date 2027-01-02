import { invoke } from "@tauri-apps/api/core";
import { listen } from "@tauri-apps/api/event";
import { open } from "@tauri-apps/plugin-dialog";
import {
  AlertTriangle,
  ChevronDown,
  ChevronRight,
  FolderOpen,
  GitBranch,
  Hammer,
  RefreshCw,
  Terminal,
} from "lucide-react";
import { useEffect, useRef, useState } from "react";

const LOCAL_REPO_STORAGE_KEY = "nectar-local-repo-path";
const MAX_LOG_LINES = 500;

interface ToolchainStatus {
  git: boolean;
  bun: boolean;
  cargo: boolean;
}

interface LocalUpdateStatus {
  repo_path: string;
  current_branch: string;
  local_sha: string;
  remote_sha: string;
  commits_behind: number;
  latest_commit_message: string;
  latest_commit_date: string;
  is_dirty: boolean;
  toolchain: ToolchainStatus;
}

interface LocalBuildResult {
  success: boolean;
  built_exe_path: string;
  relaunching: boolean;
  old_sha: string;
  new_sha: string;
}

type BuildStage =
  | "idle"
  | "fetching"
  | "pulling"
  | "installing"
  | "building"
  | "swapping"
  | "done"
  | "error";

const STAGE_LABELS: Record<BuildStage, string> = {
  idle: "Ready",
  fetching: "Fetching",
  pulling: "Pulling",
  installing: "Installing",
  building: "Building",
  swapping: "Relaunching",
  done: "Complete",
  error: "Error",
};

export function LocalSourceBuilderCard() {
  const [repoPath, setRepoPath] = useState<string>(() => {
    try {
      return localStorage.getItem(LOCAL_REPO_STORAGE_KEY) || "";
    } catch {
      return "";
    }
  });
  const [savedPath, setSavedPath] = useState<string>(repoPath);
  const [status, setStatus] = useState<LocalUpdateStatus | null>(null);
  const [checking, setChecking] = useState(false);
  const [building, setBuilding] = useState(false);
  const [stage, setStage] = useState<BuildStage>("idle");
  const [logs, setLogs] = useState<string[]>([]);
  const [consoleOpen, setConsoleOpen] = useState(false);
  const [errorMessage, setErrorMessage] = useState<string | null>(null);
  const logViewportRef = useRef<HTMLDivElement | null>(null);

  useEffect(() => {
    let alive = true;
    const initialSaved = repoPath.trim() || null;
    void invoke<string | null>("detect_local_repo_path", { savedPath: initialSaved })
      .then((detected) => {
        if (!alive || !detected) return;
        setRepoPath((prev) => (prev.trim() ? prev : detected));
        setSavedPath((prev) => (prev.trim() ? prev : detected));
      })
      .catch(() => {});
    return () => {
      alive = false;
    };
  }, []);

  useEffect(() => {
    let unlistenStage: (() => void) | null = null;
    let unlistenLog: (() => void) | null = null;

    void listen<string>("local-build-stage", (event) => {
      const next = (event.payload || "idle") as BuildStage;
      setStage(next);
      if (next !== "idle") {
        setConsoleOpen(true);
      }
    }).then((fn) => {
      unlistenStage = fn;
    });

    void listen<string>("local-build-log", (event) => {
      const line = event.payload ?? "";
      setLogs((prev) => {
        const next = [...prev, line];
        return next.length > MAX_LOG_LINES ? next.slice(next.length - MAX_LOG_LINES) : next;
      });
    }).then((fn) => {
      unlistenLog = fn;
    });

    return () => {
      unlistenStage?.();
      unlistenLog?.();
    };
  }, []);

  useEffect(() => {
    if (!consoleOpen || !logViewportRef.current) return;
    logViewportRef.current.scrollTop = logViewportRef.current.scrollHeight;
  }, [logs, consoleOpen]);

  const persistPath = (nextPath: string) => {
    const trimmed = nextPath.trim();
    setRepoPath(trimmed);
    setSavedPath(trimmed);
    try {
      if (trimmed) {
        localStorage.setItem(LOCAL_REPO_STORAGE_KEY, trimmed);
      } else {
        localStorage.removeItem(LOCAL_REPO_STORAGE_KEY);
      }
    } catch {
      // ignore storage errors
    }
  };

  const handleBrowse = async () => {
    try {
      const selected = await open({
        directory: true,
        multiple: false,
        defaultPath: repoPath.trim() || undefined,
      });
      if (typeof selected === "string" && selected.trim()) {
        persistPath(selected);
        setErrorMessage(null);
      }
    } catch (err) {
      setErrorMessage(String(err || "Unable to open folder picker."));
    }
  };

  const handleCheckLatest = async () => {
    const target = repoPath.trim();
    if (!target || checking || building) return;
    persistPath(target);
    setChecking(true);
    setErrorMessage(null);
    try {
      const result = await invoke<LocalUpdateStatus>("check_local_updates", {
        repoPath: target,
        branch: null,
      });
      setStatus(result);
    } catch (err) {
      setErrorMessage(String(err || "Failed to check local repository updates."));
    } finally {
      setChecking(false);
    }
  };

  const handlePullAndBuild = async () => {
    const target = repoPath.trim();
    if (!target || building) return;
    persistPath(target);
    setBuilding(true);
    setErrorMessage(null);
    setLogs([]);
    setConsoleOpen(true);
    setStage("fetching");
    try {
      const result = await invoke<LocalBuildResult>("run_local_build", {
        repoPath: target,
        branch: status?.current_branch ?? null,
        autoRelaunch: true,
      });
      if (result.relaunching) {
        setStage("swapping");
      } else {
        setStage("done");
      }
    } catch (err) {
      setStage("error");
      setErrorMessage(String(err || "Local build failed."));
    } finally {
      setBuilding(false);
    }
  };

  const missingTools: string[] = [];
  if (status) {
    if (!status.toolchain.git) missingTools.push("git");
    if (!status.toolchain.bun) missingTools.push("bun");
    if (!status.toolchain.cargo) missingTools.push("cargo");
  }

  const hasUnsavedPath = repoPath.trim() !== savedPath.trim();
  const buildDisabled =
    building ||
    checking ||
    !repoPath.trim() ||
    Boolean(status?.is_dirty) ||
    missingTools.length > 0;

  return (
    <div className="local-builder-card" data-stage={stage}>
      <div className="local-builder-header">
        <div className="local-builder-title-wrap">
          <Hammer size={15} className="local-builder-icon" />
          <div>
            <div className="local-builder-title">Local Source Builder</div>
            <div className="local-builder-subtitle">
              Pull commits from your local checkout and build incrementally with Cargo cache
            </div>
          </div>
        </div>
        <span className={`local-builder-stage-pill stage-${stage}`}>
          {STAGE_LABELS[stage]}
        </span>
      </div>

      <div className="local-builder-row">
        <label className="local-builder-label" htmlFor="local-builder-repo-input">
          Repo Path
        </label>
        <div className="local-builder-path-controls">
          <input
            id="local-builder-repo-input"
            type="text"
            className="local-builder-input"
            value={repoPath}
            onChange={(e) => setRepoPath(e.target.value)}
            placeholder="C:\Users\...\Nectar"
            disabled={building}
          />
          {hasUnsavedPath && (
            <button
              type="button"
              className="local-builder-btn secondary"
              onClick={() => persistPath(repoPath)}
              disabled={building}
            >
              Save
            </button>
          )}
          <button
            type="button"
            className="local-builder-btn secondary"
            onClick={() => void handleBrowse()}
            disabled={building}
          >
            <FolderOpen size={13} />
            Browse
          </button>
        </div>
      </div>

      <div className="local-builder-row local-builder-status-row">
        <div className="local-builder-branch-meta">
          <GitBranch size={13} className="local-builder-branch-icon" />
          {status ? (
            <>
              <span className="local-builder-branch-pill">{status.current_branch}</span>
              <span className="local-builder-sha">{status.local_sha}</span>
              {status.commits_behind > 0 ? (
                <span className="local-builder-behind-pill">
                  {status.commits_behind} new {status.commits_behind === 1 ? "commit" : "commits"} on{" "}
                  {status.current_branch}
                </span>
              ) : (
                <span className="local-builder-uptodate">Up to date</span>
              )}
            </>
          ) : (
            <span className="local-builder-muted">
              Click Check Latest to inspect branch status and toolchain
            </span>
          )}
        </div>
        {status?.latest_commit_message && (
          <div className="local-builder-commit-msg" title={status.latest_commit_message}>
            {status.latest_commit_message}
            {status.latest_commit_date ? ` · ${status.latest_commit_date}` : ""}
          </div>
        )}
      </div>

      {status?.is_dirty && (
        <div className="local-builder-callout warning" role="alert">
          <AlertTriangle size={14} />
          <span>
            Uncommitted changes detected in working tree. Commit or stash your local edits before pulling.
          </span>
        </div>
      )}

      {missingTools.length > 0 && (
        <div className="local-builder-callout error" role="alert">
          <AlertTriangle size={14} />
          <span>
            Missing required toolchain on PATH: <strong>{missingTools.join(", ")}</strong>.
          </span>
        </div>
      )}

      {errorMessage && (
        <div className="local-builder-callout error" role="alert">
          <AlertTriangle size={14} />
          <span>{errorMessage}</span>
        </div>
      )}

      <div className="local-builder-actions">
        <button
          type="button"
          className="local-builder-btn secondary"
          onClick={() => void handleCheckLatest()}
          disabled={checking || building || !repoPath.trim()}
        >
          <RefreshCw size={13} className={checking ? "spin" : undefined} />
          {checking ? "Checking..." : "Check Latest"}
        </button>
        <button
          type="button"
          className="local-builder-btn primary"
          onClick={() => void handlePullAndBuild()}
          disabled={buildDisabled}
        >
          <Hammer size={13} />
          {building ? `${STAGE_LABELS[stage]}...` : "Pull & Build Locally"}
        </button>
      </div>

      <div className="local-builder-console-wrap">
        <button
          type="button"
          className="local-builder-console-toggle"
          onClick={() => setConsoleOpen((openState) => !openState)}
        >
          {consoleOpen ? <ChevronDown size={13} /> : <ChevronRight size={13} />}
          <Terminal size={13} />
          <span>Live Build Console</span>
          <span className="local-builder-console-count">{logs.length} lines</span>
        </button>
        {consoleOpen && (
          <div className="local-builder-console" ref={logViewportRef}>
            {logs.length === 0 ? (
              <div className="local-builder-console-empty">
                Waiting for build output...
              </div>
            ) : (
              logs.map((line, idx) => (
                <div key={idx} className="local-builder-log-line">
                  {line}
                </div>
              ))
            )}
          </div>
        )}
      </div>
    </div>
  );
}
