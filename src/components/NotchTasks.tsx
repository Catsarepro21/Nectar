import { useEffect, useMemo, useRef, useState } from "react";
import { invoke } from "@tauri-apps/api/core";
import { useGoogleTasks } from "../hooks/useGoogleTasks";
import { useT } from "../i18n";
import "./panels.css";

export function NotchTasks() {
  const t = useT();
  const state = useGoogleTasks();
  const [draft, setDraft] = useState("");
  const inputRef = useRef<HTMLInputElement>(null);

  useEffect(() => {
    return () => {
      void invoke("set_window_keyboard_focus", { enabled: false }).catch(() => {});
    };
  }, []);

  const localDoneCount = useMemo(
    () => state.tasks.filter((item) => item.done && !item.id.startsWith("gtask:")).length,
    [state.tasks],
  );
  const openCount = useMemo(
    () => state.tasks.filter((item) => !item.done).length,
    [state.tasks],
  );

  const onSubmit = (e: React.FormEvent) => {
    e.preventDefault();
    const text = draft.trim();
    if (!text) return;
    setDraft("");
    void state.addTask(text);
  };

  return (
    <div className="notch-tasks" onClick={(e) => e.stopPropagation()}>
      <form className="notch-task-form" onSubmit={onSubmit}>
        <input
          ref={inputRef}
          type="text"
          className="notch-task-input"
          value={draft}
          maxLength={200}
          placeholder={t("tasks.placeholder")}
          onMouseDown={() =>
            void invoke("set_window_keyboard_focus", { enabled: true })
              .catch(() => {})
              .finally(() => inputRef.current?.focus())
          }
          onBlur={() => void invoke("set_window_keyboard_focus", { enabled: false }).catch(() => {})}
          onKeyDown={(e) => {
            if (e.key === "Escape") {
              e.stopPropagation();
              if (draft) setDraft("");
              else inputRef.current?.blur();
            }
          }}
          onChange={(e) => setDraft(e.target.value)}
        />
        <button type="submit" className="notch-task-add-btn">
          {t("tasks.add")}
        </button>
      </form>

      {state.needsReconnect && (
        <div className="notch-task-sync-note">{t("tasks.googleReconnect")}</div>
      )}

      {state.tasks.length > 0 && (
        <div className="notch-task-progress" aria-hidden="true">
          <span
            style={{
              width: `${Math.round(((state.tasks.length - openCount) / state.tasks.length) * 100)}%`,
            }}
          />
        </div>
      )}

      {state.tasks.length === 0 ? (
        <div className="cal-empty">{t("tasks.empty")}</div>
      ) : (
        <div className="notch-task-list">
          {state.tasks.map((item) => {
            const isGoogle = item.id.startsWith("gtask:");
            return (
              <div key={item.id} className={`notch-task-row${item.done ? " done" : ""}`}>
                <button
                  type="button"
                  className="notch-task-check"
                  aria-pressed={item.done}
                  aria-label={item.text}
                  onClick={() => void state.toggleTask(item)}
                >
                  {item.done ? "✓" : ""}
                </button>
                <span className="notch-task-text" title={item.text}>
                  {item.text}
                </span>
                {isGoogle ? (
                  <span className="notch-task-source" title="Google Tasks">G</span>
                ) : (
                  <button
                    type="button"
                    className="notch-task-del"
                    aria-label="Delete"
                    onClick={() => void state.deleteLocalTask(item.id)}
                  >
                    ×
                  </button>
                )}
              </div>
            );
          })}
        </div>
      )}

      <div className="notch-task-footer">
        <span>
          {t("tasks.count", { open: String(openCount) })}
          {state.googleConnected ? " · Google Tasks" : ""}
        </span>
        <span className="notch-task-footer-actions">
          <button
            type="button"
            className="notch-task-clear"
            disabled={state.syncing}
            onClick={() => void state.refresh()}
          >
            {state.syncing ? "…" : t("tasks.syncGoogle")}
          </button>
          {localDoneCount > 0 && (
            <button
              type="button"
              className="notch-task-clear"
              onClick={() => void state.clearLocalDone()}
            >
              {t("tasks.clearDone")}
            </button>
          )}
        </span>
      </div>
    </div>
  );
}
