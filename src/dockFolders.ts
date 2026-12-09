import { invoke } from "@tauri-apps/api/core";
import { emit } from "@tauri-apps/api/event";

export type DockFolderKind = "app-group" | "directory";
export type DockStackViewMode = "grid" | "list";
export type DockStackSortBy = "modified" | "name";

export interface DockFolder {
  id: string;
  name: string;
  kind?: DockFolderKind;
  appPaths: string[];
  dirPath?: string;
  viewMode?: DockStackViewMode;
  sortBy?: DockStackSortBy;
}

export const DOCK_FOLDERS_KEY = "nectar-dock-folders";

export function isDirectoryStack(folder: DockFolder): boolean {
  return folder.kind === "directory" && typeof folder.dirPath === "string" && folder.dirPath.trim().length > 0;
}

export function parseDockFolders(raw: string | null | undefined): DockFolder[] {
  if (!raw) return [];
  try {
    const parsed = JSON.parse(raw);
    if (!Array.isArray(parsed)) return [];
    const seen = new Set<string>();
    const out: DockFolder[] = [];
    for (const item of parsed) {
      if (!item || typeof item.id !== "string" || typeof item.name !== "string") {
        continue;
      }
      const id = item.id.trim();
      const name = item.name.trim();
      if (!id || !name || seen.has(id)) continue;

      if (item.kind === "directory") {
        const dirPath = typeof item.dirPath === "string" ? item.dirPath.trim() : "";
        if (!dirPath) continue;
        seen.add(id);
        const viewMode: DockStackViewMode = item.viewMode === "list" ? "list" : "grid";
        const sortBy: DockStackSortBy = item.sortBy === "name" ? "name" : "modified";
        out.push({ id, name, kind: "directory", appPaths: [], dirPath, viewMode, sortBy });
        continue;
      }

      if (!Array.isArray(item.appPaths)) {
        continue;
      }
      seen.add(id);
      const appPaths = Array.from(
        new Set<string>((item.appPaths as unknown[]).filter((p: unknown): p is string => typeof p === "string" && p.trim().length > 0))
      );
      out.push({ id, name, kind: "app-group", appPaths });
    }
    return out;
  } catch {
    return [];
  }
}

export function saveDockFolders(folders: DockFolder[]): void {
  const value = JSON.stringify(folders);
  localStorage.setItem(DOCK_FOLDERS_KEY, value);
  invoke("save_setting", { key: DOCK_FOLDERS_KEY, value }).catch(() => {});
  emit("settings-changed", { key: DOCK_FOLDERS_KEY, value }).catch(() => {});
}

export function createDirectoryStack(
  folders: DockFolder[],
  dirPath: string,
  name?: string,
  viewMode: DockStackViewMode = "grid",
  sortBy: DockStackSortBy = "modified"
): { folders: DockFolder[]; created: DockFolder } | null {
  const trimmedPath = dirPath.trim();
  if (!trimmedPath) return null;
  const normalized = trimmedPath.replace(/[\\/]+$/, "").toLowerCase();
  const existing = folders.find(
    (f) => f.kind === "directory" && (f.dirPath ?? "").replace(/[\\/]+$/, "").toLowerCase() === normalized
  );
  if (existing) {
    return { folders, created: existing };
  }
  const derivedName = (name?.trim() || trimmedPath.replace(/[\\/]+$/, "").split(/[\\/]/).pop() || trimmedPath).trim();
  const created: DockFolder = {
    id: `stack-${Date.now()}-${Math.random().toString(36).slice(2, 6)}`,
    name: derivedName,
    kind: "directory",
    appPaths: [],
    dirPath: trimmedPath,
    viewMode,
    sortBy,
  };
  return { folders: [...folders, created], created };
}

export function setDockFolderViewMode(
  folders: DockFolder[],
  folderId: string,
  viewMode: DockStackViewMode
): DockFolder[] {
  return folders.map((f) => (f.id === folderId ? { ...f, viewMode } : f));
}

export function removeDockFolder(folders: DockFolder[], folderId: string): DockFolder[] {
  return folders.filter((f) => f.id !== folderId);
}

/**
 * Creates a new folder from two pinned app paths (target + dragged),
 * removing either app from any prior folder so no duplicates exist.
 */
export function createFolderFromApps(
  folders: DockFolder[],
  targetPath: string,
  draggedPath: string,
  baseName = "Folder"
): { folders: DockFolder[]; created: DockFolder } | null {
  const t = targetPath.trim();
  const d = draggedPath.trim();
  if (!t || !d || t === d || t === "start" || d === "start") return null;

  const cleaned = folders
    .map((f) => (f.kind === "directory" ? f : { ...f, appPaths: f.appPaths.filter((p) => p !== t && p !== d) }))
    .filter((f) => f.kind === "directory" || f.appPaths.length > 0);

  const nextIndex = cleaned.filter((f) => f.kind !== "directory").length + 1;
  const name = nextIndex === 1 ? baseName : `${baseName} ${nextIndex}`;
  const created: DockFolder = {
    id: `folder-${Date.now()}-${Math.random().toString(36).slice(2, 6)}`,
    name,
    kind: "app-group",
    appPaths: [t, d],
  };
  return { folders: [...cleaned, created], created };
}

export function renameDockFolder(folders: DockFolder[], folderId: string, newName: string): DockFolder[] {
  const trimmed = newName.trim();
  if (!trimmed) return folders;
  return folders.map((f) => (f.id === folderId ? { ...f, name: trimmed } : f));
}
