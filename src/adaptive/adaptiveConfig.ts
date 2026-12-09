export type ActivityName =
  | "Idle"
  | "Study"
  | "Development"
  | "Gaming"
  | "Creative"
  | "Media"
  | "General";

export const ALL_ACTIVITIES: readonly ActivityName[] = [
  "Idle",
  "Study",
  "Development",
  "Gaming",
  "Creative",
  "Media",
  "General",
] as const;

export const ACTIVITY_LABEL_KEYS: Record<ActivityName, string> = {
  Idle: "adaptive.activity.idle",
  Study: "adaptive.activity.study",
  Development: "adaptive.activity.development",
  Gaming: "adaptive.activity.gaming",
  Creative: "adaptive.activity.creative",
  Media: "adaptive.activity.media",
  General: "adaptive.activity.general",
};

export type DashboardTarget =
  | "status"
  | "media"
  | "calendar"
  | "hardware"
  | "notifications"
  | "quick-actions"
  | "search";

export const DASHBOARD_TARGETS: readonly { id: DashboardTarget; labelKey: string }[] = [
  { id: "status", labelKey: "adaptive.target.status" },
  { id: "hardware", labelKey: "adaptive.target.hardware" },
  { id: "calendar", labelKey: "adaptive.target.calendar" },
  { id: "media", labelKey: "adaptive.target.media" },
  { id: "notifications", labelKey: "adaptive.target.notifications" },
  { id: "quick-actions", labelKey: "adaptive.target.quickActions" },
  { id: "search", labelKey: "adaptive.target.search" },
] as const;

export interface ActivityMapping {
  dashboard: DashboardTarget;
  signalRgbEffect: string;
}

export type ActivityMappingMap = Record<ActivityName, ActivityMapping>;

export const DEFAULT_ADAPTIVE_MAPPINGS: ActivityMappingMap = {
  Idle: { dashboard: "status", signalRgbEffect: "" },
  Study: { dashboard: "calendar", signalRgbEffect: "" },
  Development: { dashboard: "hardware", signalRgbEffect: "" },
  Gaming: { dashboard: "hardware", signalRgbEffect: "" },
  Creative: { dashboard: "quick-actions", signalRgbEffect: "" },
  Media: { dashboard: "media", signalRgbEffect: "" },
  General: { dashboard: "notifications", signalRgbEffect: "" },
};

export interface AdaptivePreferences {
  enabled: boolean; // Default false (strict opt-in)
  mode: "suggestion-only" | "assisted-lighting"; // Always starts in suggestion-only
  cooldownSeconds: number; // Default 45s (15..=300)
  fanControlAutoAllowed: false; // Permanently disabled pending thermal safety validation
}

export const DEFAULT_ADAPTIVE_PREFS: AdaptivePreferences = {
  enabled: false,
  mode: "suggestion-only",
  cooldownSeconds: 45,
  fanControlAutoAllowed: false,
};

export function clampCooldownSeconds(raw: number): number {
  if (!Number.isFinite(raw)) return 45;
  return Math.max(15, Math.min(300, Math.round(raw)));
}

export function parseAdaptiveMappings(raw: string | null | undefined): ActivityMappingMap {
  const out: ActivityMappingMap = { ...DEFAULT_ADAPTIVE_MAPPINGS };
  if (!raw) return out;
  try {
    const parsed = JSON.parse(raw) as Partial<Record<ActivityName, Partial<ActivityMapping>>>;
    const validTargets = new Set<string>(DASHBOARD_TARGETS.map((d) => d.id));
    for (const act of ALL_ACTIVITIES) {
      const entry = parsed?.[act];
      if (!entry || typeof entry !== "object") continue;
      const dash =
        typeof entry.dashboard === "string" && validTargets.has(entry.dashboard)
          ? (entry.dashboard as DashboardTarget)
          : DEFAULT_ADAPTIVE_MAPPINGS[act].dashboard;
      const effect =
        typeof entry.signalRgbEffect === "string" ? entry.signalRgbEffect.trim().slice(0, 64) : "";
      out[act] = { dashboard: dash, signalRgbEffect: effect };
    }
  } catch {
    // Fall back to defaults on invalid JSON
  }
  return out;
}

export interface SuggestionGuardInput {
  enabled: boolean;
  activity: ActivityName;
  confidence: number;
  source: string;
  manualOverride: string | null;
  currentDashboard: string;
  targetDashboard: DashboardTarget;
  lastSuggestedActivity: string | null;
  lastSuggestionAtMs: number;
  nowMs: number;
  cooldownSeconds: number;
  isFullscreen: boolean;
}

/**
 * Pure anti-flap & cooldown guard for Dynamic Island dashboard suggestions.
 */
export function shouldSurfaceSuggestion(input: SuggestionGuardInput): boolean {
  if (!input.enabled) return false;
  if (input.isFullscreen) return false;
  if (input.manualOverride) return false;
  if (input.source === "abstain" || input.confidence < 0.8) return false;
  if (input.targetDashboard === "status" || input.targetDashboard === input.currentDashboard) {
    return false;
  }
  if (input.lastSuggestedActivity === input.activity) return false;
  const elapsedMs = input.nowMs - input.lastSuggestionAtMs;
  if (input.lastSuggestionAtMs > 0 && elapsedMs < clampCooldownSeconds(input.cooldownSeconds) * 1000) {
    return false;
  }
  return true;
}

export interface EffectGuardInput {
  enabled: boolean;
  mode: "suggestion-only" | "assisted-lighting";
  effectName: string;
  lastAppliedEffect: string | null;
  lastEffectAtMs: number;
  nowMs: number;
  cooldownSeconds: number;
  manualOverride: string | null;
}

/**
 * Pure cooldown & deduplication guard protecting against repeatedly switching SignalRGB effects.
 */
export function canTriggerSignalRgbEffect(input: EffectGuardInput): boolean {
  if (!input.enabled || input.mode !== "assisted-lighting") return false;
  if (input.manualOverride) return false;
  const trimmed = input.effectName.trim();
  if (!trimmed) return false;
  if (input.lastAppliedEffect && input.lastAppliedEffect.toLowerCase() === trimmed.toLowerCase()) {
    return false;
  }
  const elapsedMs = input.nowMs - input.lastEffectAtMs;
  if (input.lastEffectAtMs > 0 && elapsedMs < clampCooldownSeconds(input.cooldownSeconds) * 1000) {
    return false;
  }
  return true;
}
