import { invoke } from "@tauri-apps/api/core";

export interface NativeGlassConfig {
  enabled: boolean;
  excludeFromCapture: boolean;
  refractionStrength: number;
  chromaticDispersion: number;
  blurRadius: number;
  tintOpacity: number;
  edgeHighlight: number;
  ecoMode: boolean;
  lightMode: boolean;
}

export interface NativeGlassSurfaceRect {
  id: string;
  windowLabel: string;
  x: number;
  y: number;
  width: number;
  height: number;
  cornerRadius: number;
  visible: boolean;
  isPill: boolean;
  isScreenCoords?: boolean;
}

export interface NativeGlassMetrics {
  backend: string;
  active: boolean;
  gpuAdapter: string;
  captureActive: boolean;
  renderFps: number;
  surfaceCount: number;
  monitorCount: number;
  excludeFromCapture: boolean;
  ecoPaused: boolean;
  fullscreenPaused: boolean;
  idleThrottled: boolean;
  diagnosticVisible: boolean;
  frameTimeMs: number;
  lastError: string | null;
}

export const DEFAULT_NATIVE_GLASS_CONFIG: NativeGlassConfig = {
  enabled: true,
  excludeFromCapture: true,
  refractionStrength: 0.68,
  chromaticDispersion: 0.35,
  blurRadius: 28,
  tintOpacity: 0.22,
  edgeHighlight: 0.72,
  ecoMode: false,
  lightMode: false,
};

const STORAGE_KEY = "nectar-native-glass-config";

export function loadNativeGlassConfig(): NativeGlassConfig {
  try {
    const raw = localStorage.getItem(STORAGE_KEY);
    if (!raw) return { ...DEFAULT_NATIVE_GLASS_CONFIG };
    return { ...DEFAULT_NATIVE_GLASS_CONFIG, ...JSON.parse(raw) };
  } catch {
    return { ...DEFAULT_NATIVE_GLASS_CONFIG };
  }
}

export async function applyNativeGlassConfig(
  config: NativeGlassConfig,
): Promise<NativeGlassMetrics | null> {
  try {
    localStorage.setItem(STORAGE_KEY, JSON.stringify(config));
  } catch {
    // ignore storage quota errors
  }
  try {
    return await invoke<NativeGlassMetrics>("native_glass_set_config", { config });
  } catch {
    return null;
  }
}

export async function getNativeGlassStatus(): Promise<NativeGlassMetrics | null> {
  try {
    return await invoke<NativeGlassMetrics>("native_glass_get_status");
  } catch {
    return null;
  }
}

export async function updateNativeGlassSurface(
  surface: NativeGlassSurfaceRect,
): Promise<void> {
  try {
    await invoke("native_glass_update_surface", { surface });
  } catch {
    // non-fatal fallback to CSS glass
  }
}

export async function removeNativeGlassSurface(id: string): Promise<void> {
  try {
    await invoke("native_glass_remove_surface", { id });
  } catch {
    // ignore
  }
}

export async function toggleNativeGlassDiagnostic(
  show: boolean,
): Promise<NativeGlassMetrics | null> {
  try {
    return await invoke<NativeGlassMetrics>("native_glass_toggle_diagnostic", { show });
  } catch {
    return null;
  }
}
