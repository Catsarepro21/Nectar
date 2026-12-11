import { useCallback, useEffect, useMemo, useState } from "react";
import { invoke } from "@tauri-apps/api/core";
import { useTodos, type Todo } from "./useTodos";
import { mergeLocalAndGoogleTasks, type GoogleTaskItem } from "../integrations/googleTasks";

interface GmailStatusLike {
  connected: boolean;
}

export interface UnifiedTasksState {
  tasks: Todo[];
  googleConnected: boolean;
  needsReconnect: boolean;
  syncing: boolean;
  refresh: () => Promise<void>;
  addTask: (text: string) => Promise<void>;
  toggleTask: (task: Todo) => Promise<void>;
  deleteLocalTask: (id: string) => Promise<void>;
  clearLocalDone: () => Promise<void>;
}

export function useGoogleTasks(): UnifiedTasksState {
  const localTodos = useTodos();
  const [remoteItems, setRemoteItems] = useState<GoogleTaskItem[]>([]);
  const [googleConnected, setGoogleConnected] = useState(false);
  const [needsReconnect, setNeedsReconnect] = useState(false);
  const [syncing, setSyncing] = useState(false);

  const refresh = useCallback(async () => {
    setSyncing(true);
    try {
      const status = await invoke<GmailStatusLike>("gmail_status").catch(() => ({ connected: false }));
      if (!status?.connected) {
        setGoogleConnected(false);
        setNeedsReconnect(false);
        setRemoteItems([]);
        return;
      }
      const items = await invoke<GoogleTaskItem[]>("google_tasks_list", { limit: 25 });
      setGoogleConnected(true);
      setNeedsReconnect(false);
      setRemoteItems(Array.isArray(items) ? items : []);
    } catch (err) {
      const msg = String(err ?? "");
      if (msg.toLowerCase().includes("scope missing") || msg.includes("403")) {
        setGoogleConnected(false);
        setNeedsReconnect(true);
      }
    } finally {
      setSyncing(false);
    }
  }, []);

  useEffect(() => {
    void refresh();
  }, [refresh]);

  const tasks = useMemo(
    () => mergeLocalAndGoogleTasks(localTodos, remoteItems),
    [localTodos, remoteItems],
  );

  const addTask = useCallback(
    async (raw: string) => {
      const text = raw.trim();
      if (!text) return;
      if (googleConnected) {
        try {
          const created = await invoke<GoogleTaskItem>("google_tasks_add", { title: text });
          setRemoteItems((prev) => [created, ...prev]);
          return;
        } catch {
          // Fall back to local task store if offline
        }
      }
      await invoke("todo_add", { text, due: null }).catch(() => {});
    },
    [googleConnected],
  );

  const toggleTask = useCallback(async (task: Todo) => {
    if (task.id.startsWith("gtask:")) {
      const remoteId = task.id.slice("gtask:".length);
      const nextDone = !task.done;
      setRemoteItems((prev) =>
        prev.map((item) =>
          item.id === remoteId ? { ...item, status: nextDone ? "completed" : "needsAction" } : item,
        ),
      );
      try {
        const updated = await invoke<GoogleTaskItem>("google_tasks_set_completed", {
          taskId: remoteId,
          completed: nextDone,
        });
        setRemoteItems((prev) => prev.map((item) => (item.id === remoteId ? updated : item)));
      } catch {
        setRemoteItems((prev) =>
          prev.map((item) =>
            item.id === remoteId ? { ...item, status: task.done ? "completed" : "needsAction" } : item,
          ),
        );
      }
      return;
    }
    await invoke("todo_set_done", { id: task.id, done: !task.done }).catch(() => {});
  }, []);

  const deleteLocalTask = useCallback(async (id: string) => {
    if (id.startsWith("gtask:")) return;
    await invoke("todo_delete", { id }).catch(() => {});
  }, []);

  const clearLocalDone = useCallback(async () => {
    await invoke("todo_clear_done").catch(() => {});
  }, []);

  return {
    tasks,
    googleConnected,
    needsReconnect,
    syncing,
    refresh,
    addTask,
    toggleTask,
    deleteLocalTask,
    clearLocalDone,
  };
}
