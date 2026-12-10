/**
 * Compact deterministic 64-bit FNV-1a hash paired with string length.
 * Used as Map keys in place of multi-kilobyte base64 data URIs.
 */
export function hashCacheKey(input: string): string {
  let hash = 0xcbf29ce484222325n;
  const prime = 0x100000001b3n;
  const mask = 0xffffffffffffffffn;
  for (let i = 0; i < input.length; i++) {
    const code = input.charCodeAt(i);
    hash ^= BigInt(code & 0xff);
    hash = (hash * prime) & mask;
    if (code > 0xff) {
      hash ^= BigInt((code >>> 8) & 0xff);
      hash = (hash * prime) & mask;
    }
  }
  return `${input.length}:${hash.toString(16).padStart(16, "0")}`;
}

/**
 * Bounded LRU cache backed by a JS Map (insertion order = recency order)
 * keyed by compact 64-bit FNV-1a + length hashes so raw base64 strings are never retained as keys.
 */
export class HashedLruCache<V> {
  private readonly map = new Map<string, V>();
  readonly maxEntries: number;
  private lastRawKey: string | undefined;
  private lastHash = "";

  private key(rawKey: string): string {
    if (rawKey !== this.lastRawKey) {
      this.lastHash = hashCacheKey(rawKey);
      this.lastRawKey = rawKey;
    }
    return this.lastHash;
  }

  constructor(maxEntries: number) {
    this.maxEntries = Math.max(1, maxEntries);
  }

  get size(): number {
    return this.map.size;
  }

  has(rawKey: string): boolean {
    return this.map.has(this.key(rawKey));
  }

  get(rawKey: string): V | undefined {
    const key = this.key(rawKey);
    if (!this.map.has(key)) return undefined;
    const value = this.map.get(key)!;
    // Refresh recency in Map insertion order.
    this.map.delete(key);
    this.map.set(key, value);
    return value;
  }

  set(rawKey: string, value: V): void {
    const key = this.key(rawKey);
    if (this.map.has(key)) {
      this.map.delete(key);
    }
    this.map.set(key, value);
    while (this.map.size > this.maxEntries) {
      const oldest = this.map.keys().next().value;
      if (oldest === undefined) break;
      this.map.delete(oldest);
    }
  }

  clear(): void {
    this.map.clear();
    this.lastRawKey = undefined;
    this.lastHash = "";
  }

  keys(): IterableIterator<string> {
    return this.map.keys();
  }
}

export interface DockAppSnapshot {
  path: string;
  name?: string;
  hwnd?: number;
  all_hwnds?: [number, string][];
}

const WINDOW_ICON_KEY_RE = /^(.+)-(-?\d+)$/;

/**
 * Enforce an upper bound on a plain Record cache by removing the oldest keys first.
 */
export function capRecordEntries(
  record: Record<string, string>,
  maxEntries = 256,
  protectedKeys?: ReadonlySet<string>,
): void {
  const keys = Object.keys(record);
  if (keys.length <= maxEntries) return;

  let remaining = keys.length;
  if (protectedKeys && protectedKeys.size > 0) {
    for (const key of keys) {
      if (remaining <= maxEntries) return;
      if (!protectedKeys.has(key)) {
        delete record[key];
        remaining--;
      }
    }
  }

  for (const key of Object.keys(record)) {
    if (remaining <= maxEntries) return;
    delete record[key];
    remaining--;
  }
}

/**
 * Prune closed `${path}-${hwnd}` entries from `icons`, closed HWNDs from `previewOrder`,
 * and cap `icons` at `maxIcons` entries while preserving pinned and active app paths.
 */
export function pruneDockCaches(
  icons: Record<string, string>,
  previewOrder: Map<number, number>,
  runningApps: readonly DockAppSnapshot[],
  pinnedApps: readonly DockAppSnapshot[],
  isHostPath: (path: string) => boolean,
  maxIcons = 256,
): void {
  const liveHwnds = new Set<number>();
  const livePaths = new Set<string>();
  const liveWindowKeys = new Set<string>();

  for (const app of pinnedApps) {
    if (!app.path) continue;
    livePaths.add(app.path);
    if (isHostPath(app.path) && app.name) {
      livePaths.add(`${app.path}:${app.name.toLowerCase()}`);
    }
  }

  for (const app of runningApps) {
    if (app.path) {
      livePaths.add(app.path);
      if (isHostPath(app.path) && app.name) {
        livePaths.add(`${app.path}:${app.name.toLowerCase()}`);
      }
    }
    if (typeof app.hwnd === "number") {
      liveHwnds.add(app.hwnd);
      if (app.path) liveWindowKeys.add(`${app.path}-${app.hwnd}`);
    }
    if (app.all_hwnds) {
      for (const [hwnd] of app.all_hwnds) {
        liveHwnds.add(hwnd);
        if (app.path) liveWindowKeys.add(`${app.path}-${hwnd}`);
      }
    }
  }

  for (const key of Object.keys(icons)) {
    if (livePaths.has(key) || liveWindowKeys.has(key)) continue;
    const match = WINDOW_ICON_KEY_RE.exec(key);
    if (match) {
      const hwnd = Number(match[2]);
      if (!liveHwnds.has(hwnd)) {
        delete icons[key];
      }
    }
  }

  for (const hwnd of Array.from(previewOrder.keys())) {
    if (!liveHwnds.has(hwnd)) {
      previewOrder.delete(hwnd);
    }
  }

  const protectedKeys = new Set<string>([...livePaths, ...liveWindowKeys]);
  capRecordEntries(icons, maxIcons, protectedKeys);
}

/**
 * Compute the next strictly increasing order index for `previewOrderRef`.
 */
export function nextPreviewOrder(order: ReadonlyMap<number, number>): number {
  let next = 0;
  for (const value of order.values()) {
    if (value >= next) next = value + 1;
  }
  return next;
}
