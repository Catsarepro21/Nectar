import { isLinux } from "../platform";
import { Palette, Droplet, Contrast, Droplets, Sun, Square, Maximize2, Layers, SwatchBook, Highlighter } from "lucide-react";
import { SettingRow } from "./SettingRow";
import { SettingSection } from "./SettingSection";
import { Dropdown } from "./Dropdown";
import { useT } from "../i18n";
import { WindowsAccentSync } from "./WindowsAccentSync";
import { GlassWallpaper } from "./GlassWallpaper";
import { AppearancePreview } from "./AppearancePreview";
import { ACCENT_SWATCHES, THEME_PRESETS, hexToHsl, hslToHex, type ThemePreset } from "../theme";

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
  accentSyncWindows: boolean;
  handleAccentSyncWindowsChange: (enabled: boolean) => void;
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
  accentSyncWindows,
  handleAccentSyncWindowsChange,
  themeAccent: _themeAccent,
  handleAccentChange: _handleAccentChange,
  themeAccentColor,
  handleAccentColorChange,
  applyThemePreset,
  legacyMode,
}: AppearanceTabProps) {
  const t = useT();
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
              const name = t(`appearance.preset.${preset.name.toLowerCase()}`);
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
          <>
            <SettingRow
              icon={Highlighter}
              label="Match Windows Accent"
              desc="Sync highlights with your Windows 11 system accent color (falls back to Cobalt Blue)"
            >
              <label className="toggle-switch">
                <input
                  type="checkbox"
                  checked={accentSyncWindows}
                  onChange={(e) => handleAccentSyncWindowsChange(e.target.checked)}
                  aria-label="Match Windows Accent"
                />
                <span className="slider" />
              </label>
            </SettingRow>

            <SettingRow
              icon={Droplet}
              label={t("appearance.accentColor")}
              desc={t("appearance.accentColor.desc")}
            >
              <div className="accent-swatches-wrap">
                <div className="accent-swatches-row" role="radiogroup" aria-label="Accent color swatches">
                  {ACCENT_SWATCHES.map((swatch) => {
                    const selected = !accentSyncWindows && themeAccentColor.toLowerCase() === swatch.hex.toLowerCase();
                    return (
                      <button
                        key={swatch.id}
                        type="button"
                        role="radio"
                        aria-checked={selected}
                        aria-label={swatch.name}
                        title={`${swatch.name} (${swatch.hex})`}
                        className={`accent-swatch${selected ? " active" : ""}`}
                        style={{ "--swatch-color": swatch.hex } as React.CSSProperties}
                        onClick={() => handleAccentColorChange(swatch.hex)}
                      />
                    );
                  })}
                </div>
                <div className="color-picker-row">
                  <input
                    type="color"
                    value={themeAccentColor}
                    onChange={(e) => handleAccentColorChange(e.target.value)}
                    className="color-picker-input"
                    aria-label={t("appearance.accentColor")}
                  />
                  <span className="color-picker-label">
                    {accentSyncWindows ? "WINDOWS" : themeAccentColor.toUpperCase()}
                  </span>
                </div>
              </div>
            </SettingRow>
            {!isLinux && !accentSyncWindows && <WindowsAccentSync color={themeAccentColor} />}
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
    </>
  );
}
