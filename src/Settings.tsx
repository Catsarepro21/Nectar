import './platform';
import { Fragment, StrictMode, useState, useEffect } from "react";
import { createRoot } from "react-dom/client";
import { MotionConfig } from "framer-motion";
import { getCurrentWebviewWindow } from "@tauri-apps/api/webviewWindow";
import { Effect, EffectState } from "@tauri-apps/api/window";
import { invoke } from "@tauri-apps/api/core";
import { listen } from "@tauri-apps/api/event";
import { Settings, Palette, PanelTop, Monitor, Plug, Gauge, Sparkles } from "lucide-react";
import { WindowControls } from "./components/WindowControls";
import {
  useSettings,
  GeneralTab,
  AppearanceTab,
  NotchTab,
  CalendarSyncPage,
  DockTab,
  IntegrationsTab,
  AdaptiveTab,
  SystemTab,
} from "./settings/index";
import type { PrimarySettingsTab, SettingsTab } from "./settings/index";
import { initTheme } from "./theme";
import { useT } from "./i18n";
import { SettingsSearchBox, SearchResults, useSearchHits } from "./settings/SettingsSearch";
import { SETTINGS_REGISTRY, type SearchEntry } from "./settings/searchIndex";
import "./Settings.css";
import "./studio.css";

const appWindow = getCurrentWebviewWindow();

const TAB_ICONS: Record<PrimarySettingsTab, typeof Settings> = {
  general: Settings,
  appearance: Palette,
  notch: PanelTop,
  dock: Monitor,
  integrations: Plug,
  adaptive: Sparkles,
  system: Gauge,
};

function escapeAttr(value: string): string {
  if (typeof CSS !== "undefined" && typeof CSS.escape === "function") {
    return CSS.escape(value);
  }
  return value.replace(/["\\]/g, "\\$&");
}

function SettingsApp() {
  const t = useT();
  const [activeTab, setActiveTab] = useState<SettingsTab>("general");
  const [query, setQuery] = useState("");
  const [pending, setPending] = useState<{ id: string; sectionId?: string } | null>(null);
  const settings = useSettings();
  const hits = useSearchHits(query);
  const activePrimary: PrimarySettingsTab = activeTab === "calendar-sync" ? "notch" : activeTab;
  const section = SETTINGS_REGISTRY.find(({ id }) => id === activePrimary);
  const SectionIcon = TAB_ICONS[activePrimary] ?? Settings;

  const pick = (entry: SearchEntry) => {
    setQuery("");
    setActiveTab(entry.tab);
    setPending(entry.isTab ? null : { id: entry.id, sectionId: entry.sectionId });
  };

  useEffect(() => {
    if (!pending) return;
    let tries = 0;
    const selector = `[data-setting-id="${escapeAttr(pending.id)}"]`;
    const timer = setInterval(() => {
      tries++;
      window.dispatchEvent(
        new CustomEvent("nectar-settings-reveal", { detail: { sectionId: pending.sectionId } })
      );
      const row = document.querySelector<HTMLElement>(selector);
      if (row) {
        clearInterval(timer);
        row.scrollIntoView({ block: "center", behavior: "smooth" });
        row.classList.add("setting-flash");
        setTimeout(() => row.classList.remove("setting-flash"), 1800);
        setPending(null);
      } else if (tries > 20) {
        clearInterval(timer);
        setPending(null);
      }
    }, 80);
    return () => clearInterval(timer);
  }, [pending, activeTab]);

  useEffect(() => {
    return initTheme();
  }, []);

  useEffect(() => {
    const unlisten = listen<string>("settings-navigate", (e) => {
      if (e.payload === "calendar-sync") setActiveTab("calendar-sync");
    });
    return () => {
      unlisten.then((fn) => fn());
    };
  }, []);

  useEffect(() => {
    const preventContext = (e: MouseEvent) => e.preventDefault();
    document.addEventListener("contextmenu", preventContext as any);

    appWindow.setEffects({ effects: [Effect.Acrylic], state: EffectState.Active, color: [10, 10, 15, 20] }).catch(() => {})
      .finally(() => {
        requestAnimationFrame(() => requestAnimationFrame(() => invoke("on_demand_window_ready").catch(() => {})));
      });

    return () => {
      document.removeEventListener("contextmenu", preventContext as any);
    };
  }, []);

  useEffect(() => {
    invoke("resize_settings_window", {
      width: 620 * settings.scale,
      height: 480 * settings.scale,
    }).catch(console.error);
  }, [settings.scale]);

  return (
    <div className="settings-container" style={{ zoom: settings.scale }}>
      <div className="title-bar" data-tauri-drag-region>
        <span className="title-text" data-tauri-drag-region>
          {t("settings.title")}
        </span>
        <WindowControls />
      </div>

      <div className="settings-body">
        <div className="settings-sidebar" role="navigation" aria-label={t("settings.title")}>
          <SettingsSearchBox query={query} setQuery={setQuery} onEnter={() => hits[0] && pick(hits[0])} />
          {SETTINGS_REGISTRY.map((tab, idx) => {
            const Icon = TAB_ICONS[tab.id];
            const prevGroup = idx > 0 ? SETTINGS_REGISTRY[idx - 1].group : tab.group;
            const isActive = activeTab === tab.id || (tab.id === "notch" && activeTab === "calendar-sync");
            const label = t(tab.labelKey);
            return (
              <Fragment key={tab.id}>
                {idx > 0 && prevGroup !== tab.group && <div className="sidebar-divider" role="separator" />}
                <button
                  className={`sidebar-tab ${isActive ? "active" : ""}`}
                  aria-current={isActive ? "page" : undefined}
                  title={label}
                  onClick={() => { setQuery(""); setActiveTab(tab.id); }}
                >
                  <div className="sidebar-tab-icon">
                    <Icon size={14} strokeWidth={1.5} />
                  </div>
                  <span>{label}</span>
                </button>
              </Fragment>
            );
          })}
        </div>

        <div className="settings-content">
          {!query.trim() && section && activeTab !== "calendar-sync" && (
            <header className="studio-settings-header">
              <span className="studio-settings-emblem"><SectionIcon size={19} strokeWidth={1.7} aria-hidden="true" /></span>
              <h1>{t(section.headingKey ?? section.labelKey)}</h1>
            </header>
          )}
          {query.trim() && <SearchResults hits={hits} query={query} onPick={pick} />}
          {!query.trim() && activeTab === "general" && (
            <GeneralTab
              autostart={settings.autostart}
              weekStart={settings.weekStart}
              changeWeekStart={settings.changeWeekStart}
              toggleAutostart={settings.toggleAutostart}
              timeFormat24h={settings.timeFormat24h}
              toggleTimeFormat24h={settings.toggleTimeFormat24h}
              legacyMode={settings.legacyMode}
              toggleLegacyMode={settings.toggleLegacyMode}
              showUpdateIndicator={settings.showUpdateIndicator}
              toggleUpdateIndicator={settings.toggleUpdateIndicator}
              lowBatteryThreshold={settings.lowBatteryThreshold}
              hasBattery={settings.hasBattery}
              handleThresholdChange={settings.handleThresholdChange}
              restartNectar={settings.restartNectar}
              quitNectar={settings.quitNectar}
            />
          )}
          {!query.trim() && activeTab === "appearance" && (
            <AppearanceTab
              themeMode={settings.themeMode}
              handleThemeModeChange={settings.handleThemeModeChange}
              themeColor={settings.themeColor}
              handleThemeColorChange={settings.handleThemeColorChange}
              themeOpacity={settings.themeOpacity}
              handleOpacityChange={settings.handleOpacityChange}
              themeSaturation={settings.themeSaturation}
              handleSaturationChange={settings.handleSaturationChange}
              themeBrightness={settings.themeBrightness}
              handleBrightnessChange={settings.handleBrightnessChange}
              themeStyle={settings.themeStyle}
              handleThemeStyleChange={settings.handleThemeStyleChange}
              themeAccent={settings.themeAccent}
              handleAccentChange={settings.handleAccentChange}
              themeAccentColor={settings.themeAccentColor}
              handleAccentColorChange={settings.handleAccentColorChange}
              applyThemePreset={settings.applyThemePreset}
              legacyMode={settings.legacyMode}
              cornersEnabled={settings.cornersEnabled}
              toggleCorners={settings.toggleCorners}
              scale={settings.scale}
              handleScaleChange={settings.handleScaleChange}
              volumeOverlayEnabled={settings.volumeOverlayEnabled}
              toggleVolumeOverlay={settings.toggleVolumeOverlay}
              volumeEdgeEnabled={settings.volumeEdgeEnabled}
              toggleVolumeEdge={settings.toggleVolumeEdge}
              brightnessOverlayEnabled={settings.brightnessOverlayEnabled}
              toggleBrightnessOverlay={settings.toggleBrightnessOverlay}
              brightnessEdgeEnabled={settings.brightnessEdgeEnabled}
              toggleBrightnessEdge={settings.toggleBrightnessEdge}
            />
          )}
          {!query.trim() && activeTab === "calendar-sync" && <CalendarSyncPage onBack={() => setActiveTab("notch")} />}
          {!query.trim() && activeTab === "notch" && (
            <NotchTab
              onOpenCalendarSync={() => setActiveTab("calendar-sync")}
              notchEnabled={settings.notchEnabled}
              toggleNotchEnabled={settings.toggleNotchEnabled}
              notchMode={settings.notchMode}
              setNotchModeValue={settings.setNotchModeValue}
              monitors={settings.monitors}
              notchMonitorMode={settings.notchMonitorMode}
              setNotchMonitorModeValue={settings.setNotchMonitorModeValue}
              notchMonitorId={settings.notchMonitorId}
              setNotchMonitorIdValue={settings.setNotchMonitorIdValue}
              notchModeByMonitor={settings.notchModeByMonitor}
              setNotchModeForMonitor={settings.setNotchModeForMonitor}
              replaceNotchModes={settings.replaceNotchModesByMonitor}
              calendarEnabled={settings.calendarEnabled}
              toggleCalendar={settings.toggleCalendar}
              timerEnabled={settings.timerEnabled}
              toggleTimerEnabled={settings.toggleTimerEnabled}
              timerSoundEnabled={settings.timerSoundEnabled}
              toggleTimerSound={settings.toggleTimerSound}
              notchTimerProgress={settings.notchTimerProgress}
              toggleNotchTimerProgress={settings.toggleNotchTimerProgress}
              stopwatchEnabled={settings.stopwatchEnabled}
              toggleStopwatchEnabled={settings.toggleStopwatchEnabled}
              legacyMode={settings.legacyMode}
              dualClockEnabled={settings.dualClockEnabled}
              toggleDualClock={settings.toggleDualClock}
              dualClockZone={settings.dualClockZone}
              dualClockLabel={settings.dualClockLabel}
              selectDualClockZone={settings.selectDualClockZone}
              dateEnabled={settings.dateEnabled}
              toggleDate={settings.toggleDate}
              dateFormat={settings.dateFormat}
              selectDateFormat={settings.selectDateFormat}
              datePosition={settings.datePosition}
              selectDatePosition={settings.selectDatePosition}
              musicModeEnabled={settings.musicModeEnabled}
              toggleMusicMode={settings.toggleMusicMode}
              musicCompactNotch={settings.musicCompactNotch}
              toggleMusicCompactNotch={settings.toggleMusicCompactNotch}
              mediaLayout={settings.mediaLayout}
              toggleMediaLayout={settings.toggleMediaLayout}
              mediaAmbienceEnabled={settings.mediaAmbienceEnabled}
              toggleAmbience={settings.toggleAmbience}
              mediaCompactGlowEnabled={settings.mediaCompactGlowEnabled}
              toggleCompactGlow={settings.toggleCompactGlow}
              artworkThemeEnabled={settings.mediaArtworkThemeEnabled}
              toggleArtworkTheme={settings.toggleArtworkTheme}
              agentApi={settings.agentApi}
              toggleAgentApi={settings.toggleAgentApi}
              panelScrollDirection={settings.panelScrollDirection}
              changePanelScrollDirection={settings.changePanelScrollDirection}
              notchScrollVolume={settings.notchScrollVolume}
              toggleNotchScrollVolume={settings.toggleNotchScrollVolume}
              shelfPersist={settings.shelfPersist}
              toggleShelfPersist={settings.toggleShelfPersist}
              rememberMode={settings.rememberMode}
              toggleRememberMode={settings.toggleRememberMode}
              panelControlCenter={settings.panelControlCenter}
              togglePanelControlCenter={settings.togglePanelControlCenter}
              panelShelf={settings.panelShelf}
              togglePanelShelf={settings.togglePanelShelf}
              panelStatus={settings.panelStatus}
              togglePanelStatus={settings.togglePanelStatus}
              panelOrder={settings.panelOrder}
              reorderPanels={settings.reorderPanels}
              resetPanelOrder={settings.resetPanelOrder}
              ccLayout={settings.ccLayout}
              changeCcLayout={settings.changeCcLayout}
              resetCcLayout={settings.resetCcLayout}
              weatherEnabled={settings.weatherEnabled}
              toggleWeather={settings.toggleWeather}
              tempUnitFahrenheit={settings.tempUnitFahrenheit}
              toggleTempUnit={settings.toggleTempUnit}
              cityName={settings.cityName}
              cityQuery={settings.cityQuery}
              setCityQuery={settings.setCityQuery}
              citySearchResults={settings.citySearchResults}
              showCityDropdown={settings.showCityDropdown}
              setShowCityDropdown={settings.setShowCityDropdown}
              selectCity={settings.selectCity}
              handleCityClear={settings.handleCityClear}
              statusWidgets={settings.statusWidgets}
              handleWidgetsChange={settings.handleWidgetsChange}
              hasBattery={settings.hasBattery}
            />
          )}
          {!query.trim() && activeTab === "dock" && (
            <DockTab
              dockEnabled={settings.dockEnabled}
              toggleDock={settings.toggleDock}
              dockMode={settings.dockMode}
              setDockModeValue={settings.setDockModeValue}
              dockPreviewEnabled={settings.dockPreviewEnabled}
              toggleDockPreview={settings.toggleDockPreview}
              dockAttentionEnabled={settings.dockAttentionEnabled}
              toggleDockAttention={settings.toggleDockAttention}
              dockConsoleWindows={settings.dockConsoleWindows}
              toggleDockConsoleWindows={settings.toggleDockConsoleWindows}
              dockSearchEnabled={settings.dockSearchEnabled}
              toggleDockSearch={settings.toggleDockSearch}
              dockSearchProvider={settings.dockSearchProvider}
              handleDockSearchProviderChange={settings.handleDockSearchProviderChange}
              dockSearchShortcut={settings.dockSearchShortcut}
              handleDockSearchShortcutChange={settings.handleDockSearchShortcutChange}
              dockCalendarEnabled={settings.dockCalendarEnabled}
              toggleDockCalendar={settings.toggleDockCalendar}
              legacyMode={settings.legacyMode}
              dockTray={settings.dockTray}
              toggleDockTray={settings.toggleDockTray}
              dockTaskView={settings.dockTaskView}
              toggleDockTaskView={settings.toggleDockTaskView}
              dockShowDesktop={settings.dockShowDesktop}
              toggleDockShowDesktop={settings.toggleDockShowDesktop}
              dockRecycle={settings.dockRecycle}
              toggleDockRecycle={settings.toggleDockRecycle}
              dockDrives={settings.dockDrives}
              toggleDockDrive={settings.toggleDockDrive}
              hiddenDockApps={settings.hiddenDockApps}
              restoreHiddenDockApp={settings.restoreHiddenDockApp}
              dockIndicator={settings.dockIndicator}
              changeDockIndicator={settings.changeDockIndicator}
              dockMenuItems={settings.dockMenuItems}
              toggleDockMenuItem={settings.toggleDockMenuItem}
              dockIconOnly={settings.dockIconOnly}
              toggleDockIconOnly={settings.toggleDockIconOnly}
              dockIconSize={settings.dockIconSize}
              changeDockIconSize={settings.changeDockIconSize}
              dockMagnification={settings.dockMagnification}
              toggleDockMagnification={settings.toggleDockMagnification}
              dockMagnificationScale={settings.dockMagnificationScale}
              changeDockMagnificationScale={settings.changeDockMagnificationScale}
              dockAdaptive={settings.dockAdaptive}
              toggleDockAdaptive={settings.toggleDockAdaptive}
              dockFloatGap={settings.dockFloatGap}
              changeDockFloatGap={settings.changeDockFloatGap}
              startIcon={settings.startIcon}
              handleStartIconChange={settings.handleStartIconChange}
              dockWinNumberEnabled={settings.dockWinNumberEnabled}
              toggleDockWinNumber={settings.toggleDockWinNumber}
              dockMixedReorder={settings.dockMixedReorder}
              toggleDockMixedReorder={settings.toggleDockMixedReorder}
              monitors={settings.monitors}
              dockMonitorMode={settings.dockMonitorMode}
              setDockMonitorModeValue={settings.setDockMonitorModeValue}
              dockMonitorId={settings.dockMonitorId}
              setDockMonitorIdValue={settings.setDockMonitorIdValue}
              dockModeByMonitor={settings.dockModeByMonitor}
              setDockModeForMonitor={settings.setDockModeForMonitor}
              replaceDockModes={settings.replaceDockModesByMonitor}
            />
          )}
          {!query.trim() && activeTab === "integrations" && <IntegrationsTab />}
          {!query.trim() && activeTab === "adaptive" && <AdaptiveTab />}
          {!query.trim() && activeTab === "system" && (
            <SystemTab
              ramSaver={settings.ramSaver}
              toggleRamSaver={settings.toggleRamSaver}
              ramUltra={settings.ramUltra}
              toggleRamUltra={settings.toggleRamUltra}
              appVersion={settings.appVersion}
              exportStatus={settings.exportStatus}
              importStatus={settings.importStatus}
              handleExportSettings={settings.handleExportSettings}
              handleImportSettings={settings.handleImportSettings}
              resetStatus={settings.resetStatus}
              handleResetSettings={settings.handleResetSettings}
            />
          )}
        </div>
      </div>
    </div>
  );
}

createRoot(document.getElementById("root") as HTMLElement).render(
  <StrictMode>
    <MotionConfig reducedMotion="user">
      <SettingsApp />
    </MotionConfig>
  </StrictMode>
);
