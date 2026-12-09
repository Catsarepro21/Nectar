import {
  Moon,
  Music,
  Play,
  SkipForward,
  Sun,
  Volume2,
  Wifi,
} from "lucide-react";
import { type CSSProperties, useState } from "react";
import { useT } from "../i18n";
import { hexToHsl, hslToHex } from "../theme";

interface AppearancePreviewProps {
  themeMode: string;
  themeColor: string;
  themeOpacity: number;
  themeSaturation: number;
  themeBrightness: number;
  themeStyle: string;
  themeAccentColor: string;
  legacyMode: boolean;
}

function hexToRgbTuple(hex: string): [number, number, number] {
  const clean = hex.replace("#", "");
  const full =
    clean.length === 3
      ? clean
          .split("")
          .map((c) => c + c)
          .join("")
      : clean;
  return [
    parseInt(full.substring(0, 2), 16) || 0,
    parseInt(full.substring(2, 4), 16) || 0,
    parseInt(full.substring(4, 6), 16) || 0,
  ];
}

export function AppearancePreview({
  themeMode,
  themeColor,
  themeOpacity,
  themeSaturation,
  themeBrightness,
  themeStyle,
  themeAccentColor,
  legacyMode,
}: AppearancePreviewProps) {
  const t = useT();
  const [expanded, setExpanded] = useState(false);
  const [lightBackdrop, setLightBackdrop] = useState(false);

  const effectiveStyle = legacyMode ? "solid" : themeStyle;
  const isLightMode =
    themeMode === "light" || (themeMode === "custom" && themeBrightness > 0.65);

  let surfaceHex = "#0c0c10";
  if (isLightMode && themeMode !== "custom") {
    surfaceHex = "#f5f5f8";
  } else if (themeMode === "custom") {
    const hsl = hexToHsl(themeColor);
    surfaceHex = hslToHex(
      hsl.h,
      Math.round(themeSaturation * 100),
      Math.round(themeBrightness * 100),
    );
  } else if (themeMode === "adaptive") {
    surfaceHex = lightBackdrop ? "#eef2ff" : "#181426";
  }

  const [r, g, b] = hexToRgbTuple(surfaceHex);
  const alpha =
    effectiveStyle === "material"
      ? 0.94
      : Math.max(0.2, Math.min(1, themeOpacity));
  const bg = `rgba(${r}, ${g}, ${b}, ${alpha})`;
  const fg = isLightMode ? "#1c1c1e" : "#ffffff";
  const muted = isLightMode
    ? "rgba(28, 28, 30, 0.65)"
    : "rgba(255, 255, 255, 0.68)";
  const accent = themeAccentColor || "#a78bfa";

  const surfaceVars = {
    "--ap-bg": bg,
    "--ap-fg": fg,
    "--ap-muted": muted,
    "--ap-accent": accent,
  } as CSSProperties;

  return (
    <div
      className={`appearance-preview ap-style-${effectiveStyle}${isLightMode ? " ap-light" : ""}${lightBackdrop ? " ap-wall-light" : ""}`}
      style={surfaceVars}
    >
      <div className="ap-toolbar">
        <span className="ap-badge">{t("appearance.preview.title")}</span>
        <div className="ap-controls">
          <button
            type="button"
            className={`ap-chip${expanded ? " active" : ""}`}
            onClick={() => setExpanded((v) => !v)}
          >
            {expanded
              ? t("appearance.preview.expanded")
              : t("appearance.preview.compact")}
          </button>
          <button
            type="button"
            className="ap-chip ap-chip-icon"
            onClick={() => setLightBackdrop((v) => !v)}
            title={t("appearance.preview.wallpaper")}
            aria-label={t("appearance.preview.wallpaper")}
          >
            {lightBackdrop ? <Sun size={12} /> : <Moon size={12} />}
          </button>
        </div>
      </div>

      <div className="ap-stage">
        <button
          type="button"
          className={`ap-notch${expanded ? " ap-notch--expanded" : ""}`}
          onClick={() => setExpanded((v) => !v)}
          aria-pressed={expanded}
          title={t("appearance.preview.toggleHint")}
        >
          {expanded ? (
            <div className="ap-notch-expanded-inner">
              <div className="ap-art">
                <Music size={14} />
              </div>
              <div className="ap-meta">
                <span className="ap-track">Midnight Glass</span>
                <span className="ap-artist">Nectar Audio</span>
              </div>
              <div className="ap-actions">
                <span className="ap-action-dot">
                  <Play size={10} />
                </span>
                <span className="ap-action-dot">
                  <SkipForward size={10} />
                </span>
              </div>
            </div>
          ) : (
            <div className="ap-notch-compact-inner">
              <span className="ap-pill-dot" />
              <span className="ap-clock">18:42</span>
              <span className="ap-pill-icons">
                <Wifi size={10} />
                <Volume2 size={10} />
              </span>
            </div>
          )}
        </button>

        <div className="ap-dock" aria-hidden="true">
          <span className="ap-dock-icon ap-dock-icon--accent" />
          <span className="ap-dock-icon" />
          <span className="ap-dock-icon ap-dock-icon--active" />
          <span className="ap-dock-sep" />
          <span className="ap-dock-icon ap-dock-folder">
            <i />
            <i />
            <i />
            <i />
          </span>
        </div>
      </div>
    </div>
  );
}
