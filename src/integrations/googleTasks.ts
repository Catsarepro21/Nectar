/**
 * Google Tasks API v1 adapter and local-todo merge utilities.
 * Uses strict origin locking (`https://tasks.googleapis.com`) and maps Google Tasks
 * items onto Nectar's local Todo shape so local & synced tasks render seamlessly.
 */
import type { Todo } from "../hooks/useTodos";

export const GOOGLE_TASKS_API_ORIGIN = "https://tasks.googleapis.com";
export const GOOGLE_TASKS_SCOPE = "https://www.googleapis.com/auth/tasks";

export interface GoogleTaskItem {
  id: string;
  title?: string;
  status?: "needsAction" | "completed" | string;
  due?: string;
  updated?: string;
  deleted?: boolean;
  hidden?: boolean;
}

export interface GoogleTasksListResponse {
  items?: GoogleTaskItem[];
}

export function safeGoogleTasksUrl(path: string): string | null {
  const trimmed = path.trim();
  if (!trimmed.startsWith("/tasks/v1/")) return null;
  try {
    const url = new URL(trimmed, GOOGLE_TASKS_API_ORIGIN);
    if (url.origin !== GOOGLE_TASKS_API_ORIGIN) return null;
    if (!url.pathname.startsWith("/tasks/v1/")) return null;
    return url.toString();
  } catch {
    return null;
  }
}

export function mapGoogleTaskToTodo(item: GoogleTaskItem): Todo | null {
  if (!item || typeof item.id !== "string" || !item.id.trim()) return null;
  if (item.deleted || item.hidden) return null;
  const text = (item.title ?? "").trim().slice(0, 200);
  if (!text) return null;
  const dueMs = item.due ? Date.parse(item.due) : NaN;
  const updatedMs = item.updated ? Date.parse(item.updated) : NaN;
  return {
    id: `gtask:${item.id.trim()}`,
    text,
    done: item.status === "completed",
    due: Number.isFinite(dueMs) ? dueMs : null,
    createdAt: Number.isFinite(updatedMs) ? updatedMs : Date.now(),
  };
}

export function mergeLocalAndGoogleTasks(local: Todo[], remote: GoogleTaskItem[]): Todo[] {
  const mappedRemote = remote
    .map(mapGoogleTaskToTodo)
    .filter((t): t is Todo => t !== null);
  const seen = new Set<string>();
  const merged: Todo[] = [];
  for (const item of [...local, ...mappedRemote]) {
    const key = `${item.id}::${item.text.toLowerCase()}`;
    if (seen.has(key)) continue;
    seen.add(key);
    merged.push(item);
  }
  return merged.sort((a, b) => Number(a.done) - Number(b.done) || b.createdAt - a.createdAt);
}
