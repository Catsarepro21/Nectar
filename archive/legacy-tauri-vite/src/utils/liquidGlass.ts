/**
 * Optical Liquid Glass backdrop-filter utilities.
 * Uses GPU-friendly CSS backdrop filters (blur + saturation) paired with
 * specular rim layers in src/surfaces.css. Avoids multi-pass SVG
 * displacement/chromatic-aberration filters that cause WebView2 magenta artifacts.
 */

export interface LiquidGlassOptions {
  width: number;
  height: number;
  radius: number;
  depth?: number;
  strength?: number;
  chromaticAberration?: number;
}

export function supportsBackdropFilterUrl(): boolean {
  return false;
}

export function getDisplacementMap({
  width,
  height,
  radius,
}: Pick<LiquidGlassOptions, "width" | "height" | "radius" | "depth">): string {
  const safeW = Math.max(1, Math.round(width));
  const safeH = Math.max(1, Math.round(height));
  const safeR = Math.max(0, Math.round(radius));
  return (
    "data:image/svg+xml;utf8," +
    encodeURIComponent(
      `<svg height="${safeH}" width="${safeW}" viewBox="0 0 ${safeW} ${safeH}" xmlns="http://www.w3.org/2000/svg">` +
        `<rect x="0" y="0" height="${safeH}" width="${safeW}" rx="${safeR}" ry="${safeR}" fill="rgba(255,255,255,0.08)"/>` +
        `</svg>`
    )
  );
}

export function getLiquidGlassBackdrop({
  blur = 20,
  saturate = 1.5,
}: LiquidGlassOptions & { blur?: number; saturate?: number }): string {
  const safeBlur = Math.max(0, Math.round(blur));
  const safeSaturate = Math.max(1, Number(saturate.toFixed(2)));
  return `blur(${safeBlur}px) saturate(${safeSaturate})`;
}
