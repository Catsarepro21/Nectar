import { useEffect, useState } from "react";
import { invoke } from "@tauri-apps/api/core";
import { isLinux } from "../platform";
import { Palette, Droplet, Contrast, Droplets, Sun, Square, Maximize2, Layers, SwatchBook, Highlighter, Sparkles, Shield, Activity } from "lucide-react";
import { SettingRow } from "./SettingRow";
import { SettingSection } from "./SettingSection";
import { Dropdown } from "./Dropdown";
import { useT } from "../i18n";
import { WindowsAccentSync } from "./WindowsAccentSync";
import { GlassWallpaper } from "./GlassWallpaper";
import { AppearancePreview } from "./AppearancePreview";
import { THEME_PRESETS, hexToHsl, hslToHex, type ThemePreset } from "../theme";
import {
  applyNativeGlassConfig,
  getNativeGlassStatus,
  loadNativeGlassConfig,
  toggleNativeGlassDiagnostic,
  type NativeGlassConfig,
  type NativeGlassMetrics,
} from "../nativeGlass";

const STYLES = ["solid", "frosted", "liquid", "material"];

function presetBackground(preset: ThemePreset): string {
  return hslToHex(hexToHsl(preset.color).h, preset.saturation * 100, preset.brightness * 100);
}

interface AppearanceTabProps {
  themeMode: string;
  handleThemeModeChange: (mode: string) => void;
  themeColor: string;
  handleThemeColorChange: (color: string) => void;
  themeOpacity: number;
  handleOpacityChange: (val: number) => void;
  themeSaturation: number;
  handleSaturationChange: (val: number) => void;
  themeBrightness: number;
  handleBrightnessChange: (val: number) => void;
  cornersEnabled: boolean;
  toggleCorners: () => void;
  scale: number;
  handleScaleChange: (val: number) => void;
  themeStyle: string;
  handleThemeStyleChange: (style: string) => void;
  themeAccent: string;
  handleAccentChange: (accent: string) => void;
  themeAccentColor: string;
  handleAccentColorChange: (color: string) => void;
  applyThemePreset: (preset: ThemePreset) => void;
  legacyMode: boolean;
}

export function AppearanceTab({
  themeMode,
  handleThemeModeChange,
  themeColor,
  handleThemeColorChange,
  themeOpacity,
  handleOpacityChange,
  themeSaturation,
  handleSaturationChange,
  themeBrightness,
  handleBrightnessChange,
  cornersEnabled,
  toggleCorners,
  scale,
  handleScaleChange,
  themeStyle,
  handleThemeStyleChange,
  themeAccent,
  handleAccentChange,
  themeAccentColor,
  handleAccentColorChange,
  applyThemePreset,
  legacyMode,
}: AppearanceTabProps) {
  const t = useT();
  const [nativeConfig, setNativeConfig] = useState<NativeGlassConfig>(() => loadNativeGlassConfig());
  const [nativeMetrics, setNativeMetrics] = useState<NativeGlassMetrics | null>(null);

  useEffect(() => {
    if (isLinux) return;
    let alive = true;
    const poll = async () => {
      const m = await getNativeGlassStatus();
      if (alive && m) setNativeMetrics(m);
    };
    poll();
    const id = setInterval(poll, 1500);
    return () => { alive = false; clearInterval(id); };
  }, []);

  const updateNativeConfig = (patch: Partial<NativeGlassConfig>) => {
    const next = { ...nativeConfig, ...patch, lightMode: themeMode === "light" };
    setNativeConfig(next);
    applyNativeGlassConfig(next).then((m) => { if (m) setNativeMetrics(m); });
  };
  const [lightweightMaterial, setLightweightMaterial] = useState(
    () => localStorage.getItem("nectar-lightweight-material") === "true"
  );
  const toggleLightweightMaterial = () => {
    const next = !lightweightMaterial;
    setLightweightMaterial(next);
    localStorage.setItem("nectar-lightweight-material", String(next));
    document.documentElement.classList.toggle("lightweight-material", next);
    void invoke("save_setting", { key: "nectar-lightweight-material", value: String(next) }).catch(() => {});
  };
  const isMaterial = !legacyMode && themeStyle === "material";
  const showCustomColor = themeMode === "custom";
  // Material You builds the whole palette from the accent, so these don't apply there.
  const showAdvancedSliders = !isMaterial && (themeMode === "custom" || themeMode === "adaptive");
  const isActivePreset = (preset: ThemePreset) =>
    themeMode === "custom" &&
    themeColor.toLowerCase() === preset.color.toLowerCase() &&
    Math.abs(themeSaturation - preset.saturation) < 0.01 &&
    Math.abs(themeBrightness - preset.brightness) < 0.01;

  return (
    <>
      <SettingSection id="appearance-theme" title={t("appearance.theme.group")} defaultOpen>
        <AppearancePreview
          themeMode={themeMode}
          themeColor={themeColor}
          themeOpacity={themeOpacity}
          themeSaturation={themeSaturation}
          themeBrightness={themeBrightness}
          themeStyle={themeStyle}
          themeAccentColor={themeAccentColor}
          legacyMode={legacyMode}
        />
        <div className="dfr-theme-cards" role="radiogroup" aria-label="Dynamic Fluid Ribbon Themes">
          <button
            type="button"
            role="radio"
            aria-checked={themeMode === "light"}
            className={`dfr-theme-card dfr-theme-card--light${themeMode === "light" ? " active" : ""}`}
            onClick={() => {
              handleThemeStyleChange("liquid");
              handleThemeModeChange("light");
            }}
          >
            <span className="dfr-theme-swatch dfr-theme-swatch--light" />
            <span className="dfr-theme-name">Daylight Sea Glass</span>
          </button>
          <button
            type="button"
            role="radio"
            aria-checked={themeMode === "dark"}
            className={`dfr-theme-card dfr-theme-card--dark${themeMode === "dark" ? " active" : ""}`}
            onClick={() => {
              handleThemeStyleChange("liquid");
              handleThemeModeChange("dark");
            }}
          >
            <span className="dfr-theme-swatch dfr-theme-swatch--dark" />
            <span className="dfr-theme-name">Deep Abyssal Glass</span>
          </button>
          <button
            type="button"
            role="radio"
            aria-checked={themeMode === "auto" || themeMode === "adaptive"}
            className={`dfr-theme-card dfr-theme-card--auto${themeMode === "auto" || themeMode === "adaptive" ? " active" : ""}`}
            onClick={() => {
              handleThemeStyleChange("liquid");
              handleThemeModeChange("auto");
            }}
          >
            <span className="dfr-theme-swatch dfr-theme-swatch--auto" />
            <span className="dfr-theme-name">Adaptive Auto</span>
          </button>
        </div>
        {!legacyMode && (
          <>
            <SettingRow icon={Layers} label={t("appearance.style")} desc={t("appearance.style.desc")} divider={false} />
            <div className="style-tiles" role="radiogroup" aria-label={t("appearance.style")}>
              {STYLES.map((style) => (
                <button
                  key={style}
                  type="button"
                  role="radio"
                  aria-checked={themeStyle === style}
                  className={`style-tile${themeStyle === style ? " active" : ""}`}
                  onClick={() => handleThemeStyleChange(style)}
                >
                  <span className={`style-tile-preview style-preview-${style}`}>
                    <span className="style-tile-pill">
                      <i />
                      <i />
                    </span>
                    <span className="style-tile-dock">
                      <i />
                      <i />
                      <i />
                      <i />
                      <i />
                    </span>
                  </span>
                  <span className="style-tile-label">{t(`appearance.style.${style}`)}</span>
                </button>
              ))}
            </div>
            <SettingRow
              icon={Contrast}
              label="Lightweight Material"
              desc="Disable backdrop blur compositing for minimal GPU and CPU overhead while keeping Deep Abyssal / Daylight Sea colors"
            >
              <button
                type="button"
                role="switch"
                aria-checked={lightweightMaterial}
                className={`toggle-switch${lightweightMaterial ? " active" : ""}`}
                onClick={toggleLightweightMaterial}
              >
                <span className="toggle-knob" />
              </button>
            </SettingRow>
            <div className="setting-divider" />
            {(themeStyle === "frosted" || themeStyle === "liquid") && <GlassWallpaper />}
          </>
        )}

        <SettingRow icon={Palette} label={t("appearance.mode")} desc={t("appearance.mode.desc")}>
          <Dropdown
            value={themeMode}
            onChange={handleThemeModeChange}
            options={[
              { value: "auto", label: t("appearance.mode.auto") },
              { value: "dark", label: t("appearance.mode.dark") },
              { value: "light", label: t("appearance.mode.light") },
              { value: "custom", label: t("appearance.mode.custom") },
              { value: "adaptive", label: t("appearance.mode.adaptive") },
            ]}
          />
        </SettingRow>

        <SettingRow icon={SwatchBook} label={t("appearance.presets")} desc={t("appearance.presets.desc")}>
          <div className="preset-swatches">
            {THEME_PRESETS.map((preset) => {
              const presetKey = `appearance.preset.${preset.name.toLowerCase()}`; const translated = t(presetKey); const name = translated === presetKey ? preset.name.replace(/([a-z])([A-Z])/g, "$1 $2") : translated;
              return (
                <button
                  key={preset.name}
                  type="button"
                  className={`preset-swatch${preset.style === "liquid" || preset.style === "frosted" ? " preset-glass" : ""}${isActivePreset(preset) ? " active" : ""}`}
                  style={{ background: presetBackground(preset) }}
                  onClick={() => applyThemePreset(preset)}
                  title={name}
                  aria-label={name}
                >
                  <span style={{ background: preset.accent }} />
                </button>
              );
            })}
          </div>
        </SettingRow>

        {!legacyMode && (
          <SettingRow
            icon={Highlighter}
            label={t("appearance.accent")}
            desc={isMaterial ? t("appearance.accent.descMaterial") : t("appearance.accent.desc")}
          >
            <Dropdown
              value={isMaterial && themeAccent === "mono" ? "system" : themeAccent}
              onChange={handleAccentChange}
              options={[
                ...(isMaterial ? [] : [{ value: "mono", label: t("appearance.accent.mono") }]),
                { value: "system", label: t("appearance.accent.system") },
                { value: "custom", label: t("appearance.accent.custom") },
              ]}
            />
          </SettingRow>
        )}

        {!legacyMode && themeAccent === "custom" && (
          <>
          <SettingRow icon={Droplet} label={t("appearance.accentColor")} desc={t("appearance.accentColor.desc")}>
            <div className="color-picker-row">
              <input
                type="color"
                value={themeAccentColor}
                onChange={(e) => handleAccentColorChange(e.target.value)}
                className="color-picker-input"
              />
              <span className="color-picker-label">{themeAccentColor.toUpperCase()}</span>
            </div>
          </SettingRow>
          {!isLinux && <WindowsAccentSync color={themeAccentColor} />}
          </>
        )}

        {showCustomColor && (
          <SettingRow icon={Droplet} label={t("appearance.color")} desc={t("appearance.color.desc")}>
            <div className="color-picker-row">
              <input
                type="color"
                value={themeColor}
                onChange={(e) => handleThemeColorChange(e.target.value)}
                className="color-picker-input"
              />
              <span className="color-picker-label">{themeColor.toUpperCase()}</span>
            </div>
          </SettingRow>
        )}

        <SettingRow
          icon={Contrast}
          label={t("appearance.opacity")}
          desc={t("appearance.opacity.desc", { percent: Math.round(themeOpacity * 100) })}
          divider={showAdvancedSliders}
        >
          <input
            type="range"
            min="0.1"
            max="1.0"
            step="0.05"
            value={themeOpacity}
            onChange={(e) => handleOpacityChange(parseFloat(e.target.value))}
            className="settings-slider"
          />
        </SettingRow>

        {showAdvancedSliders && (
          <>
            <SettingRow
              icon={Droplets}
              label={t("appearance.saturation")}
              desc={t("appearance.saturation.desc", { percent: Math.round(themeSaturation * 100) })}
            >
              <input
                type="range"
                min="0.0"
                max="1.0"
                step="0.02"
                value={themeSaturation}
                onChange={(e) => handleSaturationChange(parseFloat(e.target.value))}
                className="settings-slider"
              />
            </SettingRow>

            <SettingRow
              icon={Sun}
              label={t("appearance.brightness")}
              desc={t("appearance.brightness.desc", { percent: Math.round(themeBrightness * 100) })}
              divider={false}
            >
              <input
                type="range"
                min="0.0"
                max="1.0"
                step="0.02"
                value={themeBrightness}
                onChange={(e) => handleBrightnessChange(parseFloat(e.target.value))}
                className="settings-slider"
              />
            </SettingRow>
          </>
        )}
      </SettingSection>

      <SettingSection id="appearance-display" title={t("appearance.display.group")}>
        <SettingRow icon={Square} label={t("appearance.corners")} desc={t("appearance.corners.desc")}>
          <label className="toggle-switch">
            <input type="checkbox" checked={cornersEnabled} onChange={toggleCorners} />
            <span className="slider"></span>
          </label>
        </SettingRow>

        <SettingRow
          icon={Maximize2}
          label={t("appearance.scale")}
          desc={t("appearance.scale.desc", { percent: Math.round(scale * 100) })}
          divider={false}
        >
          <div className="scale-button-container">
            <button
              onClick={() => handleScaleChange(Math.max(0.8, parseFloat((scale - 0.1).toFixed(1))))}
              disabled={scale <= 0.8}
              className="scale-adjust-btn"
              title={t("appearance.scale.decrease")}
            >
              —
            </button>
            <span className="scale-display-value">{Math.round(scale * 100)}%</span>
            <button
              onClick={() => handleScaleChange(Math.min(1.3, parseFloat((scale + 0.1).toFixed(1))))}
              disabled={scale >= 1.3}
              className="scale-adjust-btn"
              title={t("appearance.scale.increase")}
            >
              +
            </button>
          </div>
        </SettingRow>
      </SettingSection>

      {!isLinux && (
        <SettingSection id="appearance-native-glass" title="Native Liquid Glass Engine (D3D11 + DirectComposition)">
          <SettingRow
            icon={Sparkles}
            label="Enable Native Optical Refraction"
            desc="Uses Direct3D 11, DirectComposition, and Windows Graphics Capture to refract live desktop & app windows behind Dock and Dynamic Island."
          >
            <label className="toggle-switch">
              <input
                type="checkbox"
                checked={nativeConfig.enabled}
                onChange={(e) => updateNativeConfig({ enabled: e.target.checked })}
              />
              <span className="slider"></span>
            </label>
          </SettingRow>

          <SettingRow
            icon={Droplet}
            label="Refraction Depth"
            desc={`Edge optical bending (${Math.round(nativeConfig.refractionStrength * 100)}%)`}
          >
            <input
              type="range"
              min="0"
              max="1"
              step="0.02"
              value={nativeConfig.refractionStrength}
              onChange={(e) => updateNativeConfig({ refractionStrength: parseFloat(e.target.value) })}
              className="settings-slider"
            />
          </SettingRow>

          <SettingRow
            icon={Droplets}
            label="Chromatic Dispersion"
            desc={`Subtle spectral edge separation (${Math.round(nativeConfig.chromaticDispersion * 100)}%)`}
          >
            <input
              type="range"
              min="0"
              max="1"
              step="0.02"
              value={nativeConfig.chromaticDispersion}
              onChange={(e) => updateNativeConfig({ chromaticDispersion: parseFloat(e.target.value) })}
              className="settings-slider"
            />
          </SettingRow>

          <SettingRow
            icon={Contrast}
            label="Kawase Blur Radius"
            desc={`GPU-resident Dual-Kawase blur (${Math.round(nativeConfig.blurRadius)}px)`}
          >
            <input
              type="range"
              min="8"
              max="56"
              step="2"
              value={nativeConfig.blurRadius}
              onChange={(e) => updateNativeConfig({ blurRadius: parseFloat(e.target.value) })}
              className="settings-slider"
            />
          </SettingRow>

          <SettingRow
            icon={Shield}
            label="Exclude Glass Backdrop from Capture"
            desc="Applies WDA_EXCLUDEFROMCAPTURE to the backdrop host window to prevent WGC self-capture loops. When enabled, screen shares/screenshots omit the native refraction layer while keeping Nectar UI visible."
          >
            <label className="toggle-switch">
              <input
                type="checkbox"
                checked={nativeConfig.excludeFromCapture}
                onChange={(e) => updateNativeConfig({ excludeFromCapture: e.target.checked })}
              />
              <span className="slider"></span>
            </label>
          </SettingRow>

          <SettingRow
            icon={Activity}
            label="Diagnostic & Prototype Telemetry"
            desc={
              nativeMetrics
                ? `${nativeMetrics.backend} · ${nativeMetrics.gpuAdapter || "Initializing"} · ${nativeMetrics.active ? `${nativeMetrics.renderFps.toFixed(0)} FPS (${nativeMetrics.frameTimeMs.toFixed(2)} ms)` : (nativeMetrics.ecoPaused ? "Paused (Eco)" : nativeMetrics.fullscreenPaused ? "Paused (Fullscreen)" : "Idle / Stopped")} · Surfaces: ${nativeMetrics.surfaceCount}`
                : "Querying native glass worker..."
            }
            divider={false}
          >
            <button
              type="button"
              className="btn-subtle"
              onClick={() => {
                const next = !(nativeMetrics?.diagnosticVisible ?? false);
                toggleNativeGlassDiagnostic(next).then((m) => { if (m) setNativeMetrics(m); });
              }}
            >
              {nativeMetrics?.diagnosticVisible ? "Hide Sample" : "Test Sample"}
            </button>
          </SettingRow>
        </SettingSection>
      )}
    </>
  );
}
