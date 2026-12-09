import { invoke } from "@tauri-apps/api/core";
import {
  Activity,
  BellDot,
  CalendarDays,
  ChevronUp,
  Clock,
  Eraser,
  Eye,
  EyeOff,
  Folder,
  FolderPlus,
  HardDrive,
  Keyboard,
  LayoutGrid,
  Maximize2,
  Monitor,
  MonitorCheck,
  PanelBottom,
  Power,
  RotateCcw,
  Search,
  Settings as SettingsIcon,
  Shuffle,
  Sparkles,
  Square,
  SquareTerminal,
  TextSearch,
  Trash2,
} from "lucide-react";
import type { ChangeEvent, CSSProperties } from "react";
import { useEffect, useState } from "react";
import {
  type DockFolder,
  parseDockFolders,
  saveDockFolders,
} from "../dockFolders";
import { useT } from "../i18n";
import { DockReserveSpace } from "./DockReserveSpace";
import { Dropdown } from "./Dropdown";
import { EdgeArea } from "./EdgeArea";
import { HideDelay } from "./HideDelay";
import { PreviewDelay } from "./PreviewDelay";
import { SettingRow } from "./SettingRow";
import { SettingSection } from "./SettingSection";
import { ShortcutField } from "./ShortcutField";
import type { MonitorInfo, MonitorMode } from "./types";
import { usePerMonitor } from "./usePerMonitor";

const SEARCH_PROVIDERS = ["windows", "cmdpal", "ptrun", "raycast", "shortcut"];

const START_ICON_PRESETS = [
  { key: "default", src: "/nectar.png", label: "Nectar" },
  { key: "windows", src: "/windows.svg", label: "Windows" },
];

const startIconTileStyle = (active: boolean): CSSProperties => ({
  width: "48px",
  height: "48px",
  borderRadius: "12px",
  border: active
    ? "2px solid var(--nectar-accent, #007aff)"
    : "2px solid rgba(255,255,255,0.1)",
  background: active
    ? "color-mix(in srgb, var(--nectar-accent, #007aff) 16%, transparent)"
    : "rgba(255,255,255,0.05)",
  display: "flex",
  alignItems: "center",
  justifyContent: "center",
  cursor: "pointer",
  transition: "all 0.15s ease",
  padding: "6px",
  color: "rgba(255,255,255,0.5)",
});

interface DriveInfo {
  letter: string;
  label: string;
  removable: boolean;
}

interface DockTabProps {
  dockEnabled: boolean;
  toggleDock: () => void;
  dockMode: string;
  setDockModeValue: (mode: string) => void;
  dockPreviewEnabled: boolean;
  toggleDockPreview: () => void;
  dockAttentionEnabled: boolean;
  toggleDockAttention: () => void;
  dockConsoleWindows: boolean;
  toggleDockConsoleWindows: () => void;
  dockSearchEnabled: boolean;
  toggleDockSearch: () => void;
  dockSearchProvider: string;
  handleDockSearchProviderChange: (provider: string) => void;
  dockSearchShortcut: string;
  handleDockSearchShortcutChange: (shortcut: string) => void;
  dockCalendarEnabled: boolean;
  toggleDockCalendar: () => void;
  legacyMode: boolean;
  dockTray: boolean;
  toggleDockTray: () => void;
  dockTaskView: boolean;
  toggleDockTaskView: () => void;
  dockShowDesktop: boolean;
  toggleDockShowDesktop: () => void;
  dockRecycle: boolean;
  toggleDockRecycle: () => void;
  dockDrives: string[];
  toggleDockDrive: (letter: string) => void;
  hiddenDockApps: { id: string; name: string }[];
  restoreHiddenDockApp: (id: string) => void;
  dockIndicator: string;
  changeDockIndicator: (value: string) => void;
  dockMenuItems: string[];
  toggleDockMenuItem: (id: string) => void;
  dockIconOnly: boolean;
  toggleDockIconOnly: () => void;
  dockIconSize: number;
  changeDockIconSize: (size: number) => void;
  dockMagnification: boolean;
  toggleDockMagnification: () => void;
  dockMagnificationScale: number;
  changeDockMagnificationScale: (scale: number) => void;
  dockAdaptive: boolean;
  toggleDockAdaptive: () => void;
  dockFloatGap: string;
  changeDockFloatGap: (value: string) => void;
  startIcon: string;
  handleStartIconChange: (icon: string) => void;
  dockWinNumberEnabled: boolean;
  toggleDockWinNumber: () => void;
  dockMixedReorder: boolean;
  toggleDockMixedReorder: () => void;
  monitors: MonitorInfo[];
  dockMonitorMode: MonitorMode;
  setDockMonitorModeValue: (mode: MonitorMode) => void;
  dockMonitorId: string;
  setDockMonitorIdValue: (id: string) => void;
  dockModeByMonitor: Record<string, string>;
  setDockModeForMonitor: (monitorId: string, mode: string | null) => void;
  replaceDockModes: (next: Record<string, string>) => void;
}

export function DockTab({
  dockEnabled,
  toggleDock,
  dockMode,
  setDockModeValue,
  dockPreviewEnabled,
  toggleDockPreview,
  dockAttentionEnabled,
  toggleDockAttention,
  dockConsoleWindows,
  toggleDockConsoleWindows,
  dockSearchEnabled,
  toggleDockSearch,
  dockSearchProvider,
  handleDockSearchProviderChange,
  dockSearchShortcut,
  handleDockSearchShortcutChange,
  dockCalendarEnabled,
  toggleDockCalendar,
  legacyMode,
  dockTray,
  toggleDockTray,
  dockTaskView,
  toggleDockTaskView,
  dockShowDesktop,
  toggleDockShowDesktop,
  dockRecycle,
  toggleDockRecycle,
  dockDrives,
  toggleDockDrive,
  hiddenDockApps,
  restoreHiddenDockApp,
  dockIndicator,
  changeDockIndicator,
  dockMenuItems,
  toggleDockMenuItem,
  dockIconOnly,
  toggleDockIconOnly,
  dockIconSize,
  changeDockIconSize,
  dockMagnification,
  toggleDockMagnification,
  dockMagnificationScale,
  changeDockMagnificationScale,
  dockAdaptive,
  toggleDockAdaptive,
  dockFloatGap,
  changeDockFloatGap,
  startIcon,
  handleStartIconChange,
  dockWinNumberEnabled,
  toggleDockWinNumber,
  dockMixedReorder,
  toggleDockMixedReorder,
  monitors,
  dockMonitorMode,
  setDockMonitorModeValue,
  dockMonitorId,
  setDockMonitorIdValue,
  dockModeByMonitor,
  setDockModeForMonitor,
  replaceDockModes,
}: DockTabProps) {
  const t = useT();
  const [folders, setFolders] = useState<DockFolder[]>(() =>
    parseDockFolders(localStorage.getItem("nectar-dock-folders")),
  );
  const [newFolderName, setNewFolderName] = useState("");
  const [pinnedAppsList, setPinnedAppsList] = useState<
    { name: string; path: string }[]
  >([]);

  useEffect(() => {
    invoke<{ name: string; path: string }[]>("load_pinned_apps")
      .then((apps) => setPinnedAppsList(Array.isArray(apps) ? apps : []))
      .catch(() => setPinnedAppsList([]));
  }, []);

  const updateFolders = (next: DockFolder[]) => {
    setFolders(next);
    saveDockFolders(next);
  };

  const addFolder = () => {
    const trimmed = newFolderName.trim();
    if (!trimmed) return;
    updateFolders([
      ...folders,
      {
        id: `${Date.now()}-${Math.random().toString(36).slice(2, 6)}`,
        name: trimmed,
        appPaths: [],
      },
    ]);
    setNewFolderName("");
  };

  const removeFolder = (id: string) => {
    updateFolders(folders.filter((f) => f.id !== id));
  };

  const toggleAppInFolder = (folderId: string, appPath: string) => {
    updateFolders(
      folders.map((f) => {
        if (f.id === folderId) {
          const has = f.appPaths.includes(appPath);
          return {
            ...f,
            appPaths: has
              ? f.appPaths.filter((p) => p !== appPath)
              : [...f.appPaths, appPath],
          };
        }
        // Keep each pinned app in at most one folder.
        return { ...f, appPaths: f.appPaths.filter((p) => p !== appPath) };
      }),
    );
  };
  const perMonitor = usePerMonitor(
    dockMode,
    dockModeByMonitor,
    replaceDockModes,
    monitors,
  );
  const multiMonitor = dockMonitorMode === "all" && monitors.length > 1;
  const showPerMonitor = multiMonitor && perMonitor.enabled;
  const [drives, setDrives] = useState<DriveInfo[]>([]);
  const [dockClockEnabled, setDockClockEnabled] = useState(
    () => localStorage.getItem("nectar-dock-clock-enabled") !== "false",
  );
  const [winKeySearchEnabled, setWinKeySearchEnabled] = useState(
    () => localStorage.getItem("nectar-win-key-search-enabled") === "true",
  );

  const toggleDockClock = () => {
    const next = !dockClockEnabled;
    setDockClockEnabled(next);
    localStorage.setItem("nectar-dock-clock-enabled", String(next));
    invoke("save_setting", {
      key: "nectar-dock-clock-enabled",
      value: String(next),
    }).catch(() => {});
  };

  const toggleWinKeySearch = () => {
    const next = !winKeySearchEnabled;
    setWinKeySearchEnabled(next);
    localStorage.setItem("nectar-win-key-search-enabled", String(next));
    invoke("save_setting", {
      key: "nectar-win-key-search-enabled",
      value: String(next),
    }).catch(() => {});
    invoke("set_win_key_search_enabled", { enabled: next }).catch(() => {});
  };

  useEffect(() => {
    invoke<DriveInfo[]>("get_drives")
      .then(setDrives)
      .catch(() => {});
  }, []);

  const handleStartIconUpload = (e: ChangeEvent<HTMLInputElement>) => {
    const file = e.target.files?.[0];
    if (!file) return;
    const reader = new FileReader();
    reader.onload = () => {
      handleStartIconChange(`custom:${reader.result as string}`);
    };
    reader.readAsDataURL(file);
    e.target.value = "";
  };

  return (
    <>
      <SettingSection id="dock-main" title={t("dock.group")} defaultOpen>
        <SettingRow
          icon={Monitor}
          label={t("dock.enable")}
          desc={t("dock.enable.desc")}
        >
          <label className="toggle-switch">
            <input
              type="checkbox"
              checked={dockEnabled}
              onChange={toggleDock}
            />
            <span className="slider"></span>
          </label>
        </SettingRow>

        {dockEnabled && (
          <>
            {!showPerMonitor && (
              <SettingRow
                icon={dockMode === "fixed" ? EyeOff : Eye}
                label={t("dock.behavior")}
                desc={t(`dock.behavior.${dockMode}.desc`)}
              >
                <Dropdown
                  value={dockMode}
                  onChange={setDockModeValue}
                  options={[
                    { value: "fixed", label: t("common.fixed") },
                    { value: "smart", label: t("common.smart") },
                    { value: "peek", label: t("common.peek") },
                  ]}
                />
              </SettingRow>
            )}

            {(dockMode === "fixed" ||
              (showPerMonitor &&
                Object.values(dockModeByMonitor).includes("fixed"))) && (
              <DockReserveSpace />
            )}
            {dockMode !== "fixed" && <HideDelay />}
            {dockMode !== "fixed" && (
              <EdgeArea settingKey="nectar-dock-edge-area" />
            )}

            <SettingRow
              icon={MonitorCheck}
              label={t("common.showOn")}
              desc={t("dock.showOn.desc")}
            >
              <Dropdown
                value={dockMonitorMode}
                onChange={(v) => setDockMonitorModeValue(v as MonitorMode)}
                options={[
                  { value: "primary", label: t("common.monitors.primary") },
                  { value: "all", label: t("common.monitors.all") },
                  { value: "specific", label: t("common.monitors.specific") },
                ]}
              />
            </SettingRow>

            {dockMonitorMode === "specific" && (
              <SettingRow
                icon={Monitor}
                label={t("common.monitor")}
                desc={t("dock.monitor.desc")}
              >
                <Dropdown
                  value={dockMonitorId}
                  onChange={setDockMonitorIdValue}
                  placeholder={
                    monitors.length === 0 ? t("common.loading") : undefined
                  }
                  options={monitors.map((m) => ({
                    value: m.id,
                    label: `${m.label}${m.is_primary ? ` (${t("common.primary")})` : ""}`,
                  }))}
                />
              </SettingRow>
            )}

            {multiMonitor && (
              <SettingRow
                icon={Monitor}
                label={t("common.perMonitor")}
                desc={t("common.perMonitor.desc")}
              >
                <label className="toggle-switch">
                  <input
                    type="checkbox"
                    checked={perMonitor.enabled}
                    onChange={perMonitor.toggle}
                  />
                  <span className="slider"></span>
                </label>
              </SettingRow>
            )}

            {showPerMonitor &&
              monitors.map((m) => (
                <SettingRow
                  key={m.id}
                  icon={Monitor}
                  label={t("common.monitorBehavior", { name: m.label })}
                  desc={m.is_primary ? t("common.primaryMonitor") : undefined}
                >
                  <Dropdown
                    value={dockModeByMonitor[m.id] || dockMode}
                    onChange={(v) => setDockModeForMonitor(m.id, v)}
                    options={[
                      { value: "fixed", label: t("common.fixed") },
                      { value: "smart", label: t("common.smart") },
                      { value: "peek", label: t("common.peek") },
                    ]}
                  />
                </SettingRow>
              ))}
          </>
        )}
      </SettingSection>

      {dockEnabled && (
        <>
          <SettingSection
            id="dock-shortcuts"
            title={t("dock.section.shortcuts")}
          >
            <SettingRow
              icon={Eye}
              label={t("dock.previews")}
              desc={t("dock.previews.desc")}
            >
              <label className="toggle-switch">
                <input
                  type="checkbox"
                  checked={dockPreviewEnabled}
                  onChange={toggleDockPreview}
                />
                <span className="slider"></span>
              </label>
            </SettingRow>

            {dockPreviewEnabled && <PreviewDelay />}

            {!legacyMode && (
              <SettingRow
                icon={BellDot}
                label={t("dock.attention")}
                desc={t("dock.attention.desc")}
              >
                <label className="toggle-switch">
                  <input
                    type="checkbox"
                    checked={dockAttentionEnabled}
                    onChange={toggleDockAttention}
                  />
                  <span className="slider"></span>
                </label>
              </SettingRow>
            )}

            <SettingRow
              icon={SquareTerminal}
              label={t("dock.console")}
              desc={t("dock.console.desc")}
            >
              <label className="toggle-switch">
                <input
                  type="checkbox"
                  checked={dockConsoleWindows}
                  onChange={toggleDockConsoleWindows}
                />
                <span className="slider"></span>
              </label>
            </SettingRow>

            <SettingRow
              icon={Search}
              label={t("dock.search")}
              desc={t("dock.search.desc")}
            >
              <label className="toggle-switch">
                <input
                  type="checkbox"
                  checked={dockSearchEnabled}
                  onChange={toggleDockSearch}
                />
                <span className="slider"></span>
              </label>
            </SettingRow>

            {!legacyMode && dockSearchEnabled && (
              <SettingRow
                icon={TextSearch}
                label={t("dock.searchWith")}
                desc={t(
                  `dock.searchWith.${SEARCH_PROVIDERS.includes(dockSearchProvider) ? dockSearchProvider : "windows"}.desc`,
                )}
              >
                <Dropdown
                  value={dockSearchProvider}
                  onChange={handleDockSearchProviderChange}
                  options={SEARCH_PROVIDERS.map((value) => ({
                    value,
                    label: t(`dock.searchWith.${value}`),
                  }))}
                />
              </SettingRow>
            )}

            {!legacyMode &&
              dockSearchEnabled &&
              (dockSearchProvider === "raycast" ||
                dockSearchProvider === "shortcut") && (
                <SettingRow
                  icon={Keyboard}
                  label={t("dock.searchShortcut")}
                  desc={t(
                    dockSearchProvider === "raycast"
                      ? "dock.searchShortcut.descRaycast"
                      : "dock.searchShortcut.desc",
                  )}
                >
                  <ShortcutField
                    value={dockSearchShortcut}
                    placeholder={
                      dockSearchProvider === "raycast"
                        ? "Alt+Space"
                        : t("dock.searchShortcut.placeholder")
                    }
                    onCommit={handleDockSearchShortcutChange}
                  />
                </SettingRow>
              )}

            <SettingRow
              icon={CalendarDays}
              label={t("dock.calendar")}
              desc={t("dock.calendar.desc")}
            >
              <label className="toggle-switch">
                <input
                  type="checkbox"
                  checked={dockCalendarEnabled}
                  onChange={toggleDockCalendar}
                />
                <span className="slider"></span>
              </label>
            </SettingRow>
            {!legacyMode && (
              <SettingRow
                icon={Clock}
                label={t("dock.clockAgenda")}
                desc={t("dock.clockAgendaDesc")}
              >
                <label className="toggle-switch">
                  <input
                    type="checkbox"
                    checked={dockClockEnabled}
                    onChange={toggleDockClock}
                  />
                  <span className="slider" />
                </label>
              </SettingRow>
            )}
            {!legacyMode && (
              <SettingRow
                icon={Keyboard}
                label={t("dock.winKeySearch")}
                desc={t("dock.winKeySearchDesc")}
              >
                <label className="toggle-switch">
                  <input
                    type="checkbox"
                    checked={winKeySearchEnabled}
                    onChange={toggleWinKeySearch}
                  />
                  <span className="slider" />
                </label>
              </SettingRow>
            )}

            {!legacyMode && (
              <>
                <SettingRow
                  icon={ChevronUp}
                  label={t("dock.tray")}
                  desc={t("dock.tray.desc")}
                >
                  <label className="toggle-switch">
                    <input
                      type="checkbox"
                      checked={dockTray}
                      onChange={toggleDockTray}
                    />
                    <span className="slider"></span>
                  </label>
                </SettingRow>

                <SettingRow
                  icon={LayoutGrid}
                  label={t("dock.taskView")}
                  desc={t("dock.taskView.desc")}
                >
                  <label className="toggle-switch">
                    <input
                      type="checkbox"
                      checked={dockTaskView}
                      onChange={toggleDockTaskView}
                    />
                    <span className="slider"></span>
                  </label>
                </SettingRow>

                <SettingRow
                  icon={Monitor}
                  label={t("dock.showDesktop")}
                  desc={t("dock.showDesktop.desc")}
                >
                  <label className="toggle-switch">
                    <input
                      type="checkbox"
                      checked={dockShowDesktop}
                      onChange={toggleDockShowDesktop}
                    />
                    <span className="slider"></span>
                  </label>
                </SettingRow>

                <SettingRow
                  icon={Trash2}
                  label={t("dock.recycleBin")}
                  desc={t("dock.recycleBin.desc")}
                >
                  <label className="toggle-switch">
                    <input
                      type="checkbox"
                      checked={dockRecycle}
                      onChange={toggleDockRecycle}
                    />
                    <span className="slider"></span>
                  </label>
                </SettingRow>

                {drives.map((d) => (
                  <SettingRow
                    key={d.letter}
                    icon={HardDrive}
                    label={t("dock.drive", { letter: d.letter })}
                    desc={
                      d.label
                        ? `${d.label}${d.removable ? ` (${t("dock.drive.removableSuffix")})` : ""}`
                        : d.removable
                          ? t("dock.drive.removable")
                          : t("dock.drive.local")
                    }
                  >
                    <label className="toggle-switch">
                      <input
                        type="checkbox"
                        checked={dockDrives.includes(d.letter)}
                        onChange={() => toggleDockDrive(d.letter)}
                      />
                      <span className="slider"></span>
                    </label>
                  </SettingRow>
                ))}
              </>
            )}
          </SettingSection>

          {hiddenDockApps.length > 0 && (
            <SettingSection id="dock-hidden" title={t("dock.hidden.title")}>
              {hiddenDockApps.map((h) => (
                <SettingRow
                  key={h.id}
                  icon={EyeOff}
                  label={h.name}
                  desc={t("dock.hidden.desc")}
                >
                  <button
                    type="button"
                    className="agent-sound-btn"
                    onClick={() => restoreHiddenDockApp(h.id)}
                  >
                    {t("dock.hidden.restore")}
                  </button>
                </SettingRow>
              ))}
            </SettingSection>
          )}

          <SettingSection id="dock-folders" title={t("dock.folders.title")}>
            <SettingRow
              icon={FolderPlus}
              label={t("dock.folders.create")}
              desc={t("dock.folders.desc")}
            >
              <div className="dock-folder-create">
                <input
                  type="text"
                  className="dock-folder-input"
                  value={newFolderName}
                  onChange={(e) => setNewFolderName(e.target.value)}
                  onKeyDown={(e) => {
                    if (e.key === "Enter") addFolder();
                  }}
                  placeholder={t("dock.folders.placeholder")}
                  aria-label={t("dock.folders.placeholder")}
                />
                <button
                  type="button"
                  className="agent-sound-btn"
                  onClick={addFolder}
                >
                  {t("dock.folders.add")}
                </button>
              </div>
            </SettingRow>

            {folders.map((folder) => (
              <div key={folder.id} className="dock-folder-card">
                <div className="dock-folder-card-head">
                  <span className="dock-folder-card-name">
                    <Folder size={13} />
                    {folder.name}
                  </span>
                  <button
                    type="button"
                    className="agent-sound-btn"
                    onClick={() => removeFolder(folder.id)}
                  >
                    {t("dock.folders.delete")}
                  </button>
                </div>
                {pinnedAppsList.length === 0 ? (
                  <p className="dock-folder-empty">
                    {t("dock.folders.noPinned")}
                  </p>
                ) : (
                  <div className="dock-folder-chips">
                    {pinnedAppsList.map((app) => {
                      const active = folder.appPaths.includes(app.path);
                      return (
                        <button
                          key={app.path}
                          type="button"
                          className={`widget-preset-btn${active ? " active" : ""}`}
                          onClick={() => toggleAppInFolder(folder.id, app.path)}
                        >
                          {app.name}
                        </button>
                      );
                    })}
                  </div>
                )}
              </div>
            ))}
          </SettingSection>

          <SettingSection id="dock-menu" title={t("dock.menu.title")}>
            {(
              [
                ["calendar", CalendarDays, "dockmenu.openCalendar"],
                ["settings", SettingsIcon, "dockmenu.openSettings"],
                ["taskmgr", Activity, "dockmenu.taskManager"],
                ["restart", RotateCcw, "general.restart"],
                ["clearicons", Eraser, "dockmenu.clearIconCache"],
                ["quit", Power, "general.quit"],
              ] as const
            ).map(([id, Icon, labelKey]) => (
              <SettingRow key={id} icon={Icon} label={t(labelKey)}>
                <label className="toggle-switch">
                  <input
                    type="checkbox"
                    checked={dockMenuItems.includes(id)}
                    onChange={() => toggleDockMenuItem(id)}
                  />
                  <span className="slider"></span>
                </label>
              </SettingRow>
            ))}
          </SettingSection>

          <SettingSection id="dock-style" title={t("dock.section.style")}>
            <SettingRow
              icon={LayoutGrid}
              label="Icon Size"
              desc={`Base dock icon size (${dockIconSize}px)`}
            >
              <div
                style={{ display: "flex", alignItems: "center", gap: "10px" }}
              >
                <input
                  type="range"
                  min={32}
                  max={64}
                  step={2}
                  value={dockIconSize}
                  onChange={(e) => changeDockIconSize(Number(e.target.value))}
                  className="settings-slider"
                  aria-label="Dock Icon Size"
                />
                <span
                  style={{
                    fontSize: "12px",
                    fontWeight: 600,
                    fontVariantNumeric: "tabular-nums",
                    minWidth: "36px",
                    textAlign: "right",
                  }}
                >
                  {dockIconSize}px
                </span>
              </div>
            </SettingRow>

            <SettingRow
              icon={Sparkles}
              label="Hover Magnification"
              desc="Smoothly enlarge hovered and neighboring dock icons"
            >
              <label className="toggle-switch">
                <input
                  type="checkbox"
                  checked={dockMagnification}
                  onChange={toggleDockMagnification}
                />
                <span className="slider"></span>
              </label>
            </SettingRow>

            {dockMagnification && (
              <SettingRow
                icon={Maximize2}
                label="Magnification Scale"
                desc={`Peak hover scale (${Math.round(dockMagnificationScale * 100)}%)`}
              >
                <div
                  style={{ display: "flex", alignItems: "center", gap: "10px" }}
                >
                  <input
                    type="range"
                    min={1.1}
                    max={1.7}
                    step={0.05}
                    value={dockMagnificationScale}
                    onChange={(e) =>
                      changeDockMagnificationScale(Number(e.target.value))
                    }
                    className="settings-slider"
                    aria-label="Dock Magnification Scale"
                  />
                  <span
                    style={{
                      fontSize: "12px",
                      fontWeight: 600,
                      fontVariantNumeric: "tabular-nums",
                      minWidth: "38px",
                      textAlign: "right",
                    }}
                  >
                    {Math.round(dockMagnificationScale * 100)}%
                  </span>
                </div>
              </SettingRow>
            )}

            <SettingRow
              icon={Square}
              label={t("dock.iconOnly")}
              desc={t("dock.iconOnly.desc")}
            >
              <label className="toggle-switch">
                <input
                  type="checkbox"
                  checked={dockIconOnly}
                  onChange={toggleDockIconOnly}
                />
                <span className="slider"></span>
              </label>
            </SettingRow>

            <SettingRow
              icon={PanelBottom}
              label={t("dock.indicator")}
              desc={t("dock.indicator.desc")}
            >
              <Dropdown
                value={dockIndicator}
                options={[
                  { value: "bar", label: t("dock.indicator.bar") },
                  { value: "fixed", label: t("dock.indicator.fixed") },
                  { value: "dots", label: t("dock.indicator.dots") },
                ]}
                onChange={changeDockIndicator}
              />
            </SettingRow>

            <SettingRow
              icon={PanelBottom}
              label={t("dock.float")}
              desc={t("dock.float.desc")}
            >
              <Dropdown
                value={dockFloatGap}
                options={[
                  { value: "0", label: t("dock.float.off") },
                  { value: "8", label: t("dock.float.small") },
                  { value: "16", label: t("dock.float.medium") },
                  { value: "28", label: t("dock.float.large") },
                ]}
                onChange={changeDockFloatGap}
              />
            </SettingRow>

            <SettingRow
              icon={Keyboard}
              label={t("dock.winNumber")}
              desc={t("dock.winNumber.desc")}
            >
              <label className="toggle-switch">
                <input
                  type="checkbox"
                  checked={dockWinNumberEnabled}
                  onChange={toggleDockWinNumber}
                />
                <span className="slider"></span>
              </label>
            </SettingRow>

            {dockMode === "fixed" && (
              <SettingRow
                icon={Maximize2}
                label={t("dock.adaptive")}
                desc={t("dock.adaptive.desc")}
              >
                <label className="toggle-switch">
                  <input
                    type="checkbox"
                    checked={dockAdaptive}
                    onChange={toggleDockAdaptive}
                  />
                  <span className="slider"></span>
                </label>
              </SettingRow>
            )}

            <SettingRow
              icon={Shuffle}
              label={t("dock.mixed")}
              desc={dockMixedReorder ? t("dock.mixed.on") : t("dock.mixed.off")}
            >
              <label className="toggle-switch">
                <input
                  type="checkbox"
                  checked={dockMixedReorder}
                  onChange={toggleDockMixedReorder}
                />
                <span className="slider"></span>
              </label>
            </SettingRow>

            <div
              className="setting-item"
              style={{
                flexDirection: "column",
                alignItems: "flex-start",
                gap: "10px",
              }}
            >
              <div
                style={{
                  display: "flex",
                  alignItems: "center",
                  gap: "10px",
                  width: "100%",
                }}
              >
                <div className="setting-icon-bg">
                  <Sparkles size={14} strokeWidth={1.5} />
                </div>
                <div className="setting-info">
                  <span className="setting-label">{t("dock.startIcon")}</span>
                  <span className="setting-desc">
                    {t("dock.startIcon.desc")}
                  </span>
                </div>
              </div>
              <div
                style={{
                  display: "flex",
                  gap: "8px",
                  flexWrap: "wrap",
                  paddingLeft: "34px",
                }}
              >
                {START_ICON_PRESETS.map((icon) => (
                  <div
                    role="menuitem"
                    tabIndex={0}
                    onKeyDown={(e) => {
                      if (e.key === "Enter" || e.key === " ") {
                        e.preventDefault();
                        e.currentTarget.click();
                      }
                    }}
                    key={icon.key}
                    onClick={() => handleStartIconChange(icon.key)}
                    style={startIconTileStyle(startIcon === icon.key)}
                    title={icon.label}
                  >
                    <img
                      src={icon.src}
                      alt={icon.label}
                      style={{
                        width: "100%",
                        height: "100%",
                        objectFit: "contain",
                      }}
                      draggable={false}
                    />
                  </div>
                ))}
                <div
                  role="menuitem"
                  tabIndex={0}
                  onKeyDown={(e) => {
                    if (e.key === "Enter" || e.key === " ") {
                      e.preventDefault();
                      e.currentTarget.click();
                    }
                  }}
                  onClick={() =>
                    document.getElementById("start-icon-file-input")?.click()
                  }
                  style={startIconTileStyle(startIcon.startsWith("custom:"))}
                  title={t("dock.startIcon.custom")}
                >
                  {startIcon.startsWith("custom:") ? (
                    <img
                      src={startIcon.replace("custom:", "")}
                      alt={t("dock.startIcon.customAlt")}
                      style={{
                        width: "100%",
                        height: "100%",
                        objectFit: "contain",
                        borderRadius: "8px",
                      }}
                      draggable={false}
                    />
                  ) : (
                    <span style={{ fontSize: "20px" }}>+</span>
                  )}
                </div>
                {startIcon !== "default" && (
                  <div
                    role="menuitem"
                    tabIndex={0}
                    onKeyDown={(e) => {
                      if (e.key === "Enter" || e.key === " ") {
                        e.preventDefault();
                        e.currentTarget.click();
                      }
                    }}
                    onClick={() => handleStartIconChange("default")}
                    style={startIconTileStyle(false)}
                    title={t("dock.startIcon.reset")}
                  >
                    <RotateCcw size={18} strokeWidth={1.5} />
                  </div>
                )}
              </div>
              <input
                id="start-icon-file-input"
                type="file"
                accept=".png,.ico,.jpg,.jpeg,.svg,.bmp"
                style={{ display: "none" }}
                onChange={handleStartIconUpload}
              />
            </div>
          </SettingSection>
        </>
      )}
    </>
  );
}
