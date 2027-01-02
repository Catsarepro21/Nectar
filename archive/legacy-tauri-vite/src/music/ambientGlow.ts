import { HashedLruCache } from "../utils/boundedCache";

// Pre-blurs album artwork once onto a small offscreen canvas so the Notch
// ambient glow animates only compositor-friendly opacity without a live CSS
// blur(52px) filter or per-frame scale repaint.

const GLOW_WIDTH = 120;
const GLOW_HEIGHT = 74;
// 52px blur on a 360px wide box scales proportionally to ~17px on a 120px canvas.
const GLOW_FILTER = "blur(17px) saturate(2.6) contrast(1.05) brightness(0.9)";
const GLOW_OVERSCAN = 1.8;
const MAX_CACHE_ENTRIES = 8;

const glowCache = new HashedLruCache<string>(MAX_CACHE_ENTRIES);
const inFlight = new Map<string, Promise<string | null>>();

function rememberGlow(key: string, dataUrl: string): string {
  glowCache.set(key, dataUrl);
  return dataUrl;
}

export function getCachedAlbumGlow(albumArtUrl: string | null | undefined): string | null {
  if (!albumArtUrl) return null;
  return glowCache.get(albumArtUrl) ?? null;
}

export function preblurAlbumArt(albumArtUrl: string): Promise<string | null> {
  if (!albumArtUrl) return Promise.resolve(null);
  const cached = glowCache.get(albumArtUrl);
  if (cached) return Promise.resolve(cached);

  const pending = inFlight.get(albumArtUrl);
  if (pending) return pending;
  if (inFlight.size >= 2) return Promise.resolve(null);

  const task = new Promise<string | null>((resolve) => {
    const img = new Image();
    if (!albumArtUrl.startsWith("data:") && !albumArtUrl.startsWith("blob:")) {
      img.crossOrigin = "anonymous";
    }
    img.decoding = "async";
    const timeout = setTimeout(() => { img.onload = null; img.onerror = null; img.removeAttribute("src"); resolve(null); }, 3000);
    img.onload = () => {
      clearTimeout(timeout);
      try {
        const canvas = document.createElement("canvas");
        canvas.width = GLOW_WIDTH;
        canvas.height = GLOW_HEIGHT;
        const ctx = canvas.getContext("2d");
        if (!ctx) {
          resolve(null);
          return;
        }
        const iw = img.naturalWidth || img.width || GLOW_WIDTH;
        const ih = img.naturalHeight || img.height || GLOW_HEIGHT;
        const coverScale = Math.max(GLOW_WIDTH / iw, GLOW_HEIGHT / ih) * GLOW_OVERSCAN;
        const drawW = iw * coverScale;
        const drawH = ih * coverScale;
        const dx = (GLOW_WIDTH - drawW) / 2;
        const dy = (GLOW_HEIGHT - drawH) / 2;

        ctx.filter = GLOW_FILTER;
        ctx.drawImage(img, dx, dy, drawW, drawH);
        const dataUrl = canvas.toDataURL("image/png");
        resolve(rememberGlow(albumArtUrl, dataUrl));
      } catch {
        resolve(null);
      }
    };
    img.onerror = () => { clearTimeout(timeout); resolve(null); };
    img.src = albumArtUrl;
  }).finally(() => {
    inFlight.delete(albumArtUrl);
  });

  inFlight.set(albumArtUrl, task);
  return task;
}