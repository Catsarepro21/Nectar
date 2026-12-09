import { useState, useEffect } from "react";
import { invoke } from "@tauri-apps/api/core";
import { isLinux } from "../platform";
import { Power, Download, Clock, CalendarDays, History, BatteryWarning, RefreshCw, LogOut, Languages, MemoryStick, Zap, LayoutGrid } from "lucide-react";
import { SettingRow } from "./SettingRow";
import { SettingSection } from "./SettingSection";
import { Dropdown } from "./Dropdown";
import { LANGUAGES, getLanguagePreference, setLanguagePreference, useT } from "../i18n";

function OrbitSettings() {
  const t = useT();
  const [enabled,setEnabled] = useState(false);
  const [loaded,setLoaded] = useState(false);
  const [error,setError] = useState("");
  useEffect(() => {
    let alive = true;
    invoke<Record<string,unknown>>("load_settings").then(settings => {
      if (alive) { setEnabled(settings["nectar-orbit-hotkey-enabled"] === true || settings["nectar-orbit-hotkey-enabled"] === "true"); setLoaded(true); }
    }).catch(() => { if (alive) setError(t("general.orbit.loadError")); });
    return () => { alive = false; };
  }, [t]);
  return <SettingSection id="general-orbit" title={t("general.orbit.title")} defaultOpen>
    <SettingRow icon={LayoutGrid} label={t("general.orbit.shortcut")} desc={t("general.orbit.shortcutDesc")}>
      <label className="toggle-switch"><input aria-label={t("general.orbit.shortcutAria")} type="checkbox" checked={enabled} disabled={!loaded} onChange={async e => {
        const value = e.currentTarget.checked;
        setLoaded(false);
        try { await invoke("save_setting", { key:"nectar-orbit-hotkey-enabled",value:String(value) }); setEnabled(value); setError(""); }
        catch { setError(t("general.orbit.saveError")); }
        finally { setLoaded(true); }
      }}/><span className="slider"/></label>
    </SettingRow>
    <SettingRow icon={LayoutGrid} label={t("general.orbit.open")} desc={error || t("general.orbit.openDesc")} action onClick={() => { void invoke("orbit_open").catch(() => setError(t("general.orbit.openError"))); }} divider={false}/>
  </SettingSection>;
}

interface GeneralTabProps {
  autostart: boolean;
  weekStart: string;
  changeWeekStart: (value: string) => void;
  toggleAutostart: () => void;
  timeFormat24h: boolean;
  toggleTimeFormat24h: () => void;
  legacyMode: boolean;
  toggleLegacyMode: () => void;
  showUpdateIndicator: boolean;
  toggleUpdateIndicator: () => void;
  ramSaver: boolean;
  toggleRamSaver: () => void;
  ramUltra: boolean;
  toggleRamUltra: () => void;
  lowBatteryThreshold: number;
  hasBattery: boolean;
  handleThresholdChange: (val: number) => void;
  restartNectar: () => void;
  quitNectar: () => void;
}

export function GeneralTab({
  weekStart,
  changeWeekStart,
  timeFormat24h,
  toggleTimeFormat24h,
  legacyMode,
  toggleLegacyMode,
  ramSaver,
  toggleRamSaver,
  ramUltra,
  toggleRamUltra,
  lowBatteryThreshold,
  hasBattery,
  handleThresholdChange,
  restartNectar,
  quitNectar,
}: GeneralTabProps) {
  const t = useT();
  const languageOptions = [
    { value: "system", label: t("general.language.system") },
    ...Object.entries(LANGUAGES).map(([value, { name }]) => ({ value, label: name })),
  ];
  return (
    <>
      <SettingSection id="general-system" title={t("general.system")} defaultOpen>
        <SettingRow icon={Power} label={t("general.launchAtLogin")} desc={t("fork.autostart.disabled")} />
        <SettingRow icon={Download} label={t("fork.builds")} desc={t("fork.builds.desc")} />

        <SettingRow icon={Languages} label={t("general.language")} desc={t("general.language.desc")}>
          <Dropdown value={getLanguagePreference()} options={languageOptions} onChange={setLanguagePreference} />
        </SettingRow>

        <SettingRow icon={CalendarDays} label={t("general.weekStart")} desc={t("general.weekStart.desc")}>
          <Dropdown
            value={weekStart}
            options={[
              { value: "auto", label: t("general.weekStart.auto") },
              { value: "sunday", label: t("general.weekStart.sunday") },
              { value: "monday", label: t("general.weekStart.monday") },
            ]}
            onChange={changeWeekStart}
          />
        </SettingRow>

        <SettingRow icon={Clock} label={t("general.time24h")} desc={t("general.time24h.desc")}>
          <label className="toggle-switch">
            <input type="checkbox" checked={timeFormat24h} onChange={toggleTimeFormat24h} />
            <span className="slider"></span>
          </label>
        </SettingRow>

        <SettingRow
          icon={History}
          label={t("general.legacyMode")}
          desc={t("general.legacyMode.desc")}
        >
          <label className="toggle-switch">
            <input type="checkbox" checked={legacyMode} onChange={toggleLegacyMode} />
            <span className="slider"></span>
          </label>
        </SettingRow>

        {/* Memory Saver trims WebView2's working set, which only exists on Windows. */}
        {!isLinux && (<>
        <SettingRow
          icon={MemoryStick}
          label={t("general.ramSaver")}
          desc={t("general.ramSaver.desc")}
        >
          <label className="toggle-switch">
            <input type="checkbox" checked={ramSaver} onChange={toggleRamSaver} />
            <span className="slider"></span>
          </label>
        </SettingRow>

        <SettingRow
          icon={Zap}
          label={t("general.ramUltra")}
          desc={t("general.ramUltra.desc")}
          divider={hasBattery}
        >
          <label className="toggle-switch">
            <input type="checkbox" checked={ramUltra} onChange={toggleRamUltra} />
            <span className="slider"></span>
          </label>
        </SettingRow>
        </>)}

        {hasBattery && (
          <SettingRow
            icon={BatteryWarning}
            label={t("general.lowBattery")}
            desc={t("general.lowBattery.desc", { percent: lowBatteryThreshold })}
            divider={false}
          >
            <input
              type="range"
              min="5"
              max="50"
              step="5"
              value={lowBatteryThreshold}
              onChange={(e) => handleThresholdChange(parseInt(e.target.value))}
              className="settings-slider"
            />
          </SettingRow>
        )}
      </SettingSection>

      {!isLinux && <OrbitSettings />}
      <SettingSection id="general-app" title={t("general.app")}>
        <SettingRow icon={RefreshCw} label={t("general.restart")} desc={t("general.restart.desc")} action onClick={restartNectar} />
        <SettingRow icon={LogOut} label={t("general.quit")} desc={t("general.quit.desc")} action danger onClick={quitNectar} divider={false} />
      </SettingSection>
    </>
  );
}
