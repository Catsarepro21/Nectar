/**
 * Optical Liquid Glass SVG displacement filter utilities.
 * Adapted from nikdelvin/liquid-glass (MIT) for Chromium/WebView2 backdrop-filter refraction
 * with lightweight caching and clean fallback when url() backdrop filters are unsupported.
 */

export interface LiquidGlassOptions {
  width: number;
  height: number;
  radius: number;
  depth?: number;
  strength?: number;
  chromaticAberration?: number;
}

let cachedSupport: boolean | null = null;

export function supportsBackdropFilterUrl(): boolean {
  if (cachedSupport !== null) return cachedSupport;
  if (typeof document === "undefined") {
    cachedSupport = false;
    return false;
  }
  const el = document.createElement("div");
  el.style.cssText = "backdrop-filter: url(#nectar-lg-probe)";
  cachedSupport = el.style.backdropFilter.includes("url(");
  return cachedSupport;
}

export function getDisplacementMap({
  width,
  height,
  radius,
  depth = 6,
}: Pick<LiquidGlassOptions, "width" | "height" | "radius" | "depth">): string {
  const yStart = Math.min(45, Math.max(5, Math.ceil((radius / Math.max(height, 1)) * 15)));
  const yEnd = Math.max(55, Math.min(95, Math.floor(100 - (radius / Math.max(height, 1)) * 15)));
  const xStart = Math.min(45, Math.max(5, Math.ceil((radius / Math.max(width, 1)) * 15)));
  const xEnd = Math.max(55, Math.min(95, Math.floor(100 - (radius / Math.max(width, 1)) * 15)));
  const innerW = Math.max(2, width - 2 * depth);
  const innerH = Math.max(2, height - 2 * depth);

  return (
    "data:image/svg+xml;utf8," +
    encodeURIComponent(
      `<svg height="${height}" width="${width}" viewBox="0 0 ${width} ${height}" xmlns="http://www.w3.org/2000/svg">` +
        `<style>.mix{mix-blend-mode:screen;}</style>` +
        `<defs>` +
        `<linearGradient id="Y" x1="0" x2="0" y1="${yStart}%" y2="${yEnd}%">` +
        `<stop offset="0%" stop-color="#0F0"/><stop offset="100%" stop-color="#000"/>` +
        `</linearGradient>` +
        `<linearGradient id="X" x1="${xStart}%" x2="${xEnd}%" y1="0" y2="0">` +
        `<stop offset="0%" stop-color="#F00"/><stop offset="100%" stop-color="#000"/>` +
        `</linearGradient>` +
        `</defs>` +
        `<rect x="0" y="0" height="${height}" width="${width}" fill="#808080"/>` +
        `<g filter="blur(2px)">` +
        `<rect x="0" y="0" height="${height}" width="${width}" fill="#000080"/>` +
        `<rect x="0" y="0" height="${height}" width="${width}" fill="url(#Y)" class="mix"/>` +
        `<rect x="0" y="0" height="${height}" width="${width}" fill="url(#X)" class="mix"/>` +
        `<rect x="${depth}" y="${depth}" height="${innerH}" width="${innerW}" fill="#808080" rx="${radius}" ry="${radius}" filter="blur(${depth}px)"/>` +
        `</g></svg>`
    )
  );
}

const filterCache = new Map<string, string>();

export function getLiquidGlassBackdrop({
  width,
  height,
  radius,
  depth = 5,
  strength = 18,
  chromaticAberration = 1.5,
  blur = 8,
  saturate = 1.35,
}: LiquidGlassOptions & { blur?: number; saturate?: number }): string {
  if (!supportsBackdropFilterUrl()) {
    return `blur(${blur}px) saturate(${saturate})`;
  }
  const key = `${width}x${height}r${radius}d${depth}s${strength}c${chromaticAberration}b${blur}`;
  const hit = filterCache.get(key);
  if (hit) return hit;

  const mapHref = getDisplacementMap({ width, height, radius, depth });
  const filterUrl =
    "data:image/svg+xml;utf8," +
    encodeURIComponent(
      `<svg height="${height}" width="${width}" viewBox="0 0 ${width} ${height}" xmlns="http://www.w3.org/2000/svg">` +
        `<defs><filter id="displace" color-interpolation-filters="sRGB">` +
        `<feImage x="0" y="0" height="${height}" width="${width}" href="${mapHref}" result="displacementMap"/>` +
        `<feDisplacementMap in="SourceGraphic" in2="displacementMap" scale="${strength + chromaticAberration * 2}" xChannelSelector="R" yChannelSelector="G"/>` +
        `<feColorMatrix type="matrix" values="1 0 0 0 0 0 0 0 0 0 0 0 0 0 0 0 0 0 1 0" result="displacedR"/>` +
        `<feDisplacementMap in="SourceGraphic" in2="displacementMap" scale="${strength + chromaticAberration}" xChannelSelector="R" yChannelSelector="G"/>` +
        `<feColorMatrix type="matrix" values="0 0 0 0 0 0 1 0 0 0 0 0 0 0 0 0 0 0 1 0" result="displacedG"/>` +
        `<feDisplacementMap in="SourceGraphic" in2="displacementMap" scale="${strength}" xChannelSelector="R" yChannelSelector="G"/>` +
        `<feColorMatrix type="matrix" values="0 0 0 0 0 0 0 0 0 0 0 0 1 0 0 0 0 0 1 0" result="displacedB"/>` +
        `<feBlend in="displacedR" in2="displacedG" mode="screen"/>` +
        `<feBlend in2="displacedB" mode="screen"/>` +
        `</filter></defs></svg>`
    ) +
    "#displace";

  const value = `blur(${Math.max(1, Math.round(blur * 0.45))}px) url("${filterUrl}") blur(${blur}px) saturate(${saturate})`;
  if (filterCache.size > 24) filterCache.clear();
  filterCache.set(key, value);
  return value;
}
