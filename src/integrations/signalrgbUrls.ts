export const SIGNALRGB_VIEWS = [
  "dashboard",
  "devices",
  "layouts",
  "customize",
  "cooling",
] as const;

export type SignalRgbView = (typeof SIGNALRGB_VIEWS)[number];

export const SIGNALRGB_FAVORITES_KEY = "nectar-int-signalrgb-favorites";

export const DEFAULT_SIGNALRGB_FAVORITES = [
  "Neon Shift",
  "Rainbow Rise",
  "Solid Color",
  "Canvas",
];

/** Builds a documented `signalrgb://view/<view>` Application URL. */
export function buildSignalRgbViewUrl(view: SignalRgbView): string {
  return `signalrgb://view/${view}`;
}

/** Builds a documented `signalrgb://effect/apply/<encoded_name>` Application URL. */
export function buildSignalRgbEffectUrl(effectName: string): string | null {
  const trimmed = effectName.trim();
  if (!trimmed || trimmed.length > 100) return null;
  return `signalrgb://effect/apply/${encodeURIComponent(trimmed).replace(/'/g, "%27")}`;
}

export function parseSignalRgbFavorites(raw: string | null | undefined): string[] {
  if (!raw) return [...DEFAULT_SIGNALRGB_FAVORITES];
  try {
    const parsed = JSON.parse(raw);
    if (!Array.isArray(parsed)) return [...DEFAULT_SIGNALRGB_FAVORITES];
    const clean = Array.from(
      new Set(
        parsed
          .filter((s): s is string => typeof s === "string")
          .map((s) => s.trim())
          .filter((s) => s.length > 0 && s.length <= 100)
      )
    ).slice(0, 12);
    return clean.length > 0 ? clean : [...DEFAULT_SIGNALRGB_FAVORITES];
  } catch {
    return [...DEFAULT_SIGNALRGB_FAVORITES];
  }
}
