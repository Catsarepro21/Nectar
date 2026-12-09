import { useState, useEffect } from "react";
import { invoke } from "@tauri-apps/api/core";
import { listen } from "@tauri-apps/api/event";
import { isLinux } from "../platform";
import { Power, Download, Clock, CalendarDays, History, BatteryWarning, RefreshCw, LogOut, Languages, MemoryStick, Zap, LayoutGrid, Keyboard, Monitor } from "lucide-react";
import { SettingRow } from "./SettingRow";
import { SettingSection } from "./SettingSection";
import { Dropdown } from "./Dropdown";
import { ShortcutRecorder } from "./ShortcutRecorder";
import { LANGUAGES, getLanguagePreference, setLanguagePreference, useT } from "../i18n";

const DEFAULT_ORBIT_HOTKEY = "Ctrl+Alt+Space";

interface OrbitHotkeyStatus {
  enabled: boolean;
  shortcut: string;
  active_shortcut: string | null;
  registered: boolean;
  error: string | null;
}

function OrbitSettings() {
  const [enabled, setEnabled] = useState(false);
  const [hotkey, setHotkey] = useState(DEFAULT_ORBIT_HOTKEY);
  const [layout, setLayout] = useState<"radial" | "list">("radial");
  const [displayScope, setDisplayScope] = useState<"all" | "current">("all");
  const [hotkeyStatus, setHotkeyStatus] = useState<OrbitHotkeyStatus | null>(null);
  const [loaded, setLoaded] = useState(false);
  const [error, setError] = useState("");

  useEffect(() => {
    let alive = true;
    invoke<Record<string, unknown>>("load_settings")
      .then((settings) => {
        if (!alive) return;
        setEnabled(
          settings["nectar-orbit-hotkey-enabled"] === true ||
            settings["nectar-orbit-hotkey-enabled"] === "true"
        );
        const savedHotkey = settings["nectar-orbit-hotkey"];
        if (typeof savedHotkey === "string" && savedHotkey.trim()) {
          setHotkey(savedHotkey.trim());
        } else {
          setHotkey(DEFAULT_ORBIT_HOTKEY);
        }
        setLayout(settings["nectar-orbit-layout"] === "list" ? "list" : "radial");
        setDisplayScope(settings["nectar-orbit-display-scope"] === "current" ? "current" : "all");
        setLoaded(true);
      })
      .catch(() => {
        if (alive) setError("Could not load Orbit preferences.");
      });

    invoke<OrbitHotkeyStatus>("get_orbit_hotkey_status")
      .then((status) => {
        if (alive) setHotkeyStatus(status);
      })
      .catch(() => {});

    let unlisten: (() => void) | undefined;
    void listen<OrbitHotkeyStatus>("orbit-hotkey-status", (event) => {
      if (alive) setHotkeyStatus(event.payload);
    }).then((fn) => {
      if (alive) unlisten = fn;
      else fn();
    });

    return () => {
      alive = false;
      unlisten?.();
    };
  }, []);

  const commitHotkey = async (next: string) => {
    const resolved = next.trim() || DEFAULT_ORBIT_HOTKEY;
    setHotkey(resolved);
    try {
      await invoke("save_setting", { key: "nectar-orbit-hotkey", value: resolved });
      setError("");
    } catch {
      setError("Could not save Orbit shortcut.");
    }
  };

  const commitLayout = async (next: string) => {
    const value = next === "list" ? "list" : "radial";
    setLayout(value);
    try {
      await invoke("save_setting", { key: "nectar-orbit-layout", value });
      setError("");
    } catch {
      setError("Could not save Orbit layout preference.");
    }
  };

  const commitScope = async (next: string) => {
    const value = next === "current" ? "current" : "all";
    setDisplayScope(value);
    try {
      await invoke("save_setting", { key: "nectar-orbit-display-scope", value });
      setError("");
    } catch {
      setError("Could not save Orbit display preference.");
    }
  };

  const shortcutWarning = enabled && hotkeyStatus?.error ? hotkeyStatus.error : "";

  return (
    <SettingSection id="general-orbit" title="Nectar Orbit" defaultOpen>
      <SettingRow
        icon={LayoutGrid}
        label="Enable Orbit shortcut"
        desc="Opens the Liquid Glass window switcher globally. Windows Alt+Tab stays unchanged."
      >
        <label className="toggle-switch">
          <input
            aria-label="Enable Orbit shortcut"
            type="checkbox"
            checked={enabled}
            disabled={!loaded}
            onChange={async (e) => {
              const value = e.currentTarget.checked;
              setLoaded(false);
              try {
                await invoke("save_setting", {
                  key: "nectar-orbit-hotkey-enabled",
                  value: String(value),
                });
                setEnabled(value);
                setError("");
              } catch {
                setError("Could not save Orbit preference.");
              } finally {
                setLoaded(true);
              }
            }}
          />
          <span className="slider" />
        </label>
      </SettingRow>

      <SettingRow
        icon={Keyboard}
        label="Orbit shortcut"
        desc={
          shortcutWarning ? (
            <span className="orbit-hotkey-warning" role="alert">
              {shortcutWarning}
            </span>
          ) : (
            `Default is ${DEFAULT_ORBIT_HOTKEY}. Clear to reset to default.`
          )
        }
      >
        <ShortcutRecorder value={hotkey} onCommit={(s) => void commitHotkey(s)} />
      </SettingRow>

      <SettingRow
        icon={LayoutGrid}
        label="Default layout"
        desc="Choose whether Orbit opens in radial wheel or list view."
      >
        <Dropdown
          value={layout}
          options={[
            { value: "radial", label: "Radial" },
            { value: "list", label: "List" },
          ]}
          onChange={(v) => void commitLayout(v)}
        />
      </SettingRow>

      <SettingRow
        icon={Monitor}
        label="Default display scope"
        desc="Show windows from all monitors or only the active display."
      >
        <Dropdown
          value={displayScope}
          options={[
            { value: "all", label: "All displays" },
            { value: "current", label: "Current display" },
          ]}
          onChange={(v) => void commitScope(v)}
        />
      </SettingRow>

      <SettingRow
        icon={LayoutGrid}
        label="Open Orbit"
        desc={error || "Preview the integrated window switcher."}
        action
        onClick={() => {
          void invoke("orbit_open").catch(() => setError("Orbit could not open."));
        }}
        divider={false}
      />
    </SettingSection>
  );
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
