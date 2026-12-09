import { invoke } from "@tauri-apps/api/core";
import { emit } from "@tauri-apps/api/event";

export interface DockFolder {
  id: string;
  name: string;
  appPaths: string[];
}

export const DOCK_FOLDERS_KEY = "nectar-dock-folders";

export function parseDockFolders(raw: string | null | undefined): DockFolder[] {
  if (!raw) return [];
  try {
    const parsed = JSON.parse(raw);
    if (!Array.isArray(parsed)) return [];
    const seen = new Set<string>();
    const out: DockFolder[] = [];
    for (const item of parsed) {
      if (
        !item ||
        typeof item.id !== "string" ||
        typeof item.name !== "string" ||
        !Array.isArray(item.appPaths)
      ) {
        continue;
      }
      const id = item.id.trim();
      const name = item.name.trim();
      if (!id || !name || seen.has(id)) continue;
      seen.add(id);
      const appPaths = Array.from(
        new Set<string>(
          (item.appPaths as unknown[]).filter(
            (p: unknown): p is string =>
              typeof p === "string" && p.trim().length > 0,
          ),
        ),
      );
      out.push({ id, name, appPaths });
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

/**
 * Creates a new folder from two pinned app paths (target + dragged),
 * removing either app from any prior folder so no duplicates exist.
 */
export function createFolderFromApps(
  folders: DockFolder[],
  targetPath: string,
  draggedPath: string,
  baseName = "Folder",
): { folders: DockFolder[]; created: DockFolder } | null {
  const t = targetPath.trim();
  const d = draggedPath.trim();
  if (!t || !d || t === d || t === "start" || d === "start") return null;

  const cleaned = folders
    .map((f) => ({
      ...f,
      appPaths: f.appPaths.filter((p) => p !== t && p !== d),
    }))
    .filter((f) => f.appPaths.length > 0);

  const nextIndex = cleaned.length + 1;
  const name = nextIndex === 1 ? baseName : `${baseName} ${nextIndex}`;
  const created: DockFolder = {
    id: `folder-${Date.now()}-${Math.random().toString(36).slice(2, 6)}`,
    name,
    appPaths: [t, d],
  };
  return { folders: [...cleaned, created], created };
}

export function renameDockFolder(
  folders: DockFolder[],
  folderId: string,
  newName: string,
): DockFolder[] {
  const trimmed = newName.trim();
  if (!trimmed) return folders;
  return folders.map((f) => (f.id === folderId ? { ...f, name: trimmed } : f));
}
