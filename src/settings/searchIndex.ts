import type { PrimarySettingsTab, SettingsTab } from "./types";

export interface SettingControlDef {
  id: string;
  labelKey: string;
  descKey?: string;
  keywords?: string;
}

export interface SettingSectionDef {
  id: string;
  titleKey: string;
  controls: SettingControlDef[];
}

export interface SettingsTabDef {
  id: PrimarySettingsTab;
  group: "core" | "advanced";
  labelKey: string;
  headingKey?: string;
  keywords?: string;
  sections: SettingSectionDef[];
}

export interface SearchEntry {
  id: string;
  key: string;
  descKey?: string;
  tab: PrimarySettingsTab;
  tabHeadingKey?: string;
  sectionId?: string;
  sectionTitleKey?: string;
  keywords?: string;
  isTab?: boolean;
  page?: SettingsTab;
}

export const SETTINGS_REGISTRY: SettingsTabDef[] = [
  {
    id: "general",
    group: "core",
    labelKey: "tabs.general",
    sections: [
      {
        id: "general-system",
        titleKey: "general.system",
        controls: [
          { id: "general.launchAtLogin", labelKey: "general.launchAtLogin", descKey: "fork.autostart.disabled", keywords: "startup boot autostart start with windows run on startup login" },
          { id: "general.forkBuilds", labelKey: "fork.builds", descKey: "fork.builds.desc", keywords: "upgrade update version github download" },
          { id: "general.language", labelKey: "general.language", keywords: "locale i18n translate" },
          { id: "general.weekStart", labelKey: "general.weekStart", keywords: "calendar monday sunday" },
          { id: "general.time24h", labelKey: "general.time24h", keywords: "clock hour am pm" },
          { id: "general.legacyMode", labelKey: "general.legacyMode", keywords: "classic old simple" },
          { id: "general.lowBattery", labelKey: "general.lowBattery", keywords: "power charge percent warning" },
        ],
      },
      {
        id: "general-orbit",
        titleKey: "general.orbit.section",
        controls: [
          { id: "general.orbit.shortcut", labelKey: "general.orbit.shortcut", keywords: "orbit radial switcher alt tab ctrl alt space hotkey" },
          { id: "general.orbit.open", labelKey: "general.orbit.open", keywords: "orbit radial switcher preview window" },
        ],
      },
      {
        id: "general-app",
        titleKey: "general.app",
        controls: [
          { id: "general.restart", labelKey: "general.restart", keywords: "reload relaunch" },
          { id: "general.quit", labelKey: "general.quit", keywords: "exit close stop" },
        ],
      },
    ],
  },
  {
    id: "appearance",
    group: "core",
    labelKey: "tabs.appearance",
    keywords: "overlays hud theme",
    sections: [
      {
        id: "appearance-theme",
        titleKey: "appearance.theme.group",
        controls: [
          { id: "appearance.style", labelKey: "appearance.style", keywords: "glass blur frosted liquid material theme" },
          { id: "appearance.glassWallpaper", labelKey: "appearance.glassWallpaper", keywords: "wallpaper blur glass" },
          { id: "appearance.mode", labelKey: "appearance.mode", keywords: "dark light theme night" },
          { id: "appearance.presets", labelKey: "appearance.presets", keywords: "palette colors swatches theme" },
          { id: "appearance.accent", labelKey: "appearance.accent", keywords: "highlight color theme" },
          { id: "appearance.accentColor", labelKey: "appearance.accentColor", keywords: "highlight hex custom color" },
          { id: "appearance.syncWindowsAccent", labelKey: "appearance.syncWindowsAccent", keywords: "color colour theme explorer system" },
          { id: "appearance.color", labelKey: "appearance.color", keywords: "background tint hex" },
          { id: "appearance.opacity", labelKey: "appearance.opacity", keywords: "transparency alpha" },
          { id: "appearance.saturation", labelKey: "appearance.saturation", keywords: "vibrance color" },
          { id: "appearance.brightness", labelKey: "appearance.brightness", keywords: "luminance light dark" },
        ],
      },
      {
        id: "appearance-display",
        titleKey: "appearance.display.group",
        controls: [
          { id: "appearance.corners", labelKey: "appearance.corners", keywords: "rounded screen border" },
          { id: "appearance.scale", labelKey: "appearance.scale", keywords: "size zoom bigger smaller font text" },
        ],
      },
      {
        id: "appearance-overlays",
        titleKey: "overlays.group",
        controls: [
          { id: "overlays.volume", labelKey: "overlays.volume", keywords: "sound audio slider hud overlay" },
          { id: "overlays.volumeEdge", labelKey: "overlays.edgeHover", descKey: "overlays.edgeHover.left", keywords: "volume edge hover trigger left overlay" },
          { id: "overlays.brightness", labelKey: "overlays.brightness", keywords: "screen light slider hud overlay" },
          { id: "overlays.brightnessEdge", labelKey: "overlays.edgeHover", descKey: "overlays.edgeHover.right", keywords: "brightness edge hover trigger right overlay" },
          { id: "overlays.volumeSide", labelKey: "overlays.volumeSide", descKey: "overlays.side.desc", keywords: "volume left right side overlay" },
          { id: "overlays.brightnessSide", labelKey: "overlays.brightnessSide", descKey: "overlays.side.desc", keywords: "brightness left right side overlay" },
          { id: "overlays.edgeDelay", labelKey: "overlays.edgeDelay", keywords: "hover delay edge overlay" },
        ],
      },
    ],
  },
  {
    id: "notch",
    group: "core",
    labelKey: "tabs.notch",
    sections: [
      {
        id: "notch-display",
        titleKey: "notch.section.display",
        controls: [
          { id: "notch.enabled", labelKey: "notch.enabled", keywords: "dynamic island pill show hide enable" },
          { id: "notch.behavior", labelKey: "notch.behavior", keywords: "fixed smart peek auto hide" },
          { id: "notch.edgeDelay", labelKey: "notch.edgeDelay", keywords: "hover delay peek" },
          { id: "notch.edgeArea", labelKey: "edgeArea.label", descKey: "edgeArea.notch.desc", keywords: "trigger edge area narrow full" },
          { id: "notch.showOn", labelKey: "common.showOn", descKey: "notch.showOn.desc", keywords: "monitor display screen multi" },
          { id: "notch.monitor", labelKey: "common.monitor", descKey: "notch.monitor.desc", keywords: "display screen specific" },
          { id: "notch.perMonitor", labelKey: "common.perMonitor", descKey: "common.perMonitor.desc", keywords: "multi monitor display behavior" },
          { id: "notch.monitorBehavior", labelKey: "common.monitorBehavior", descKey: "common.primaryMonitor", keywords: "monitor display behavior" },
        ],
      },
      {
        id: "notch-calendar",
        titleKey: "notch.section.calendar",
        controls: [
          { id: "notch.calendar", labelKey: "notch.calendar", keywords: "events agenda schedule" },
          { id: "notch.calendarSync", labelKey: "notch.calendarSync", keywords: "caldav ics google icloud outlook" },
          { id: "notch.timer", labelKey: "notch.timer", keywords: "countdown pomodoro alarm" },
          { id: "notch.timerSound", labelKey: "notch.timerSound", keywords: "alarm chime sound" },
          { id: "notch.timerProgress", labelKey: "notch.timerProgress", keywords: "countdown ring bar" },
          { id: "notch.stopwatch", labelKey: "notch.stopwatch", keywords: "lap chronometer time" },
          { id: "notch.dualClock", labelKey: "notch.dualClock", keywords: "timezone world clock" },
          { id: "notch.date", labelKey: "notch.date", keywords: "weekday day month" },
          { id: "notch.dateFormat", labelKey: "notch.dateFormat", keywords: "date weekday format" },
          { id: "notch.datePosition", labelKey: "notch.datePosition", keywords: "left right position" },
        ],
      },
      {
        id: "notch-music",
        titleKey: "notch.section.music",
        controls: [
          { id: "notch.musicMode", labelKey: "notch.musicMode", keywords: "spotify media player song cover" },
          { id: "notch.compactMode", labelKey: "notch.compactMode", keywords: "mini pill compact music" },
          { id: "notch.mediaLayout", labelKey: "notch.mediaLayout", keywords: "classic compact player" },
          { id: "notch.artworkTheme", labelKey: "notch.artworkTheme", keywords: "album art color theme" },
          { id: "notch.ambientGlow", labelKey: "notch.ambientGlow", keywords: "ambience backlight glow" },
          { id: "notch.compactGlow", labelKey: "notch.compactGlow", keywords: "glow compact pill" },
        ],
      },
      {
        id: "notch-panels",
        titleKey: "notch.section.panels",
        controls: [
          { id: "notch.rememberMode", labelKey: "notch.rememberMode", keywords: "last panel reopen" },
          { id: "notch.scrollDirection", labelKey: "notch.scrollDirection", keywords: "mouse wheel reverse invert natural scroll switch panels up down" },
          { id: "notch.panelOrder", labelKey: "notch.panelOrder", keywords: "reorder tabs panels" },
        ],
      },
      {
        id: "notch-clipboard",
        titleKey: "clipboard.section",
        controls: [
          { id: "clipboard.enable", labelKey: "clipboard.enable", keywords: "clipboard history copy paste manager" },
          { id: "clipboard.filter", labelKey: "clipboard.filter", keywords: "clipboard secret password token security privacy" },
          { id: "clipboard.persist", labelKey: "clipboard.persist", keywords: "clipboard save disk restart history" },
        ],
      },
      {
        id: "notch-cc",
        titleKey: "notch.section.cc",
        controls: [
          { id: "notch.ccTiles", labelKey: "notch.ccTiles", keywords: "control center quick toggles" },
          { id: "notch.ccButtons", labelKey: "notch.ccButtons", keywords: "control center action buttons" },
          { id: "notch.ccSliders", labelKey: "notch.ccSliders", keywords: "control center volume brightness sliders" },
        ],
      },
      {
        id: "notch-agents",
        titleKey: "notch.section.agents",
        controls: [
          { id: "notch.agentApi", labelKey: "notch.agentApi", keywords: "ai claude codex agent status" },
          { id: "agent.intro.title", labelKey: "agent.intro.title", descKey: "agent.intro.desc", keywords: "agent colors legend" },
          { id: "notch.agentSounds", labelKey: "notch.agentSounds", keywords: "agent audio alert chime" },
          { id: "agent.needs_input", labelKey: "agent.needs_input", keywords: "agent sound waiting input" },
          { id: "agent.done", labelKey: "agent.done", keywords: "agent sound completed finished" },
          { id: "agent.error", labelKey: "agent.error", keywords: "agent sound failed error" },
        ],
      },
      {
        id: "notch-controls",
        titleKey: "notch.section.controls",
        controls: [
          { id: "notch.scrollVolume", labelKey: "notch.scrollVolume", keywords: "wheel audio sound" },
          { id: "notch.shelfPersist", labelKey: "notch.shelfPersist", keywords: "tray files drop shelf" },
        ],
      },
      {
        id: "notch-weather",
        titleKey: "notch.weather.group",
        controls: [
          { id: "notch.weather", labelKey: "notch.weather", keywords: "temperature forecast city location celsius fahrenheit" },
        ],
      },
      {
        id: "notch-hotkey",
        titleKey: "notch.hotkey.group",
        controls: [
          { id: "notch.hotkey", labelKey: "notch.hotkey", keywords: "shortcut keyboard hide show toggle" },
        ],
      },
      {
        id: "notch-widgets",
        titleKey: "notch.widgets.group",
        controls: [
          { id: "notch.widgets.group", labelKey: "notch.widgets.group", keywords: "status bar cpu ram battery clock widgets" },
          { id: "notch.netWidget", labelKey: "notch.netWidget", keywords: "network wifi speed upload download" },
        ],
      },
    ],
  },
  {
    id: "dock",
    group: "core",
    labelKey: "tabs.dock",
    sections: [
      {
        id: "dock-main",
        titleKey: "dock.group",
        controls: [
          { id: "dock.enable", labelKey: "dock.enable", keywords: "taskbar bar windows" },
          { id: "dock.behavior", labelKey: "dock.behavior", keywords: "fixed smart peek auto hide" },
          { id: "dock.reserveSpace", labelKey: "dock.reserveSpace", keywords: "appbar maximize work area" },
          { id: "dock.hideDelay", labelKey: "dock.hideDelay", keywords: "auto hide delay" },
          { id: "dock.edgeArea", labelKey: "edgeArea.label", descKey: "edgeArea.dock.desc", keywords: "trigger edge area narrow full" },
          { id: "dock.showOn", labelKey: "common.showOn", descKey: "dock.showOn.desc", keywords: "monitor display screen multi" },
          { id: "dock.monitor", labelKey: "common.monitor", descKey: "dock.monitor.desc", keywords: "display screen specific" },
          { id: "dock.perMonitor", labelKey: "common.perMonitor", descKey: "common.perMonitor.desc", keywords: "multi monitor display behavior" },
          { id: "dock.monitorBehavior", labelKey: "common.monitorBehavior", descKey: "common.primaryMonitor", keywords: "monitor display behavior" },
        ],
      },
      {
        id: "dock-shortcuts",
        titleKey: "dock.section.shortcuts",
        controls: [
          { id: "dock.previews", labelKey: "dock.previews", keywords: "thumbnail hover preview window peek" },
          { id: "dock.previewDelay", labelKey: "dock.previewDelay", keywords: "thumbnail hover delay" },
          { id: "dock.attention", labelKey: "dock.attention", keywords: "badge unread notification flash" },
          { id: "dock.console", labelKey: "dock.console", keywords: "terminal cmd powershell" },
          { id: "dock.search", labelKey: "dock.search", keywords: "spotlight launcher find" },
          { id: "dock.searchWith", labelKey: "dock.searchWith", keywords: "raycast powertoys windows search" },
          { id: "dock.searchShortcut", labelKey: "dock.searchShortcut", keywords: "launcher hotkey" },
          { id: "dock.calendar", labelKey: "dock.calendar", keywords: "date events" },
          { id: "dock.clockAgenda", labelKey: "dock.clockAgenda", descKey: "dock.clockAgendaDesc", keywords: "clock time agenda" },
          { id: "dock.winKeySearch", labelKey: "dock.winKeySearch", descKey: "dock.winKeySearchDesc", keywords: "windows key launcher start" },
          { id: "dock.tray", labelKey: "dock.tray", keywords: "system tray icons" },
          { id: "dock.taskView", labelKey: "dock.taskView", keywords: "virtual desktops switcher" },
          { id: "dock.showDesktop", labelKey: "dock.showDesktop", keywords: "minimize all peek desktop" },
          { id: "dock.recycleBin", labelKey: "dock.recycleBin", keywords: "trash delete" },
          { id: "dock.drive", labelKey: "dock.drive", keywords: "disk usb volume storage" },
        ],
      },
      {
        id: "dock-hidden",
        titleKey: "dock.hidden.title",
        controls: [
          { id: "dock.hidden.title", labelKey: "dock.hidden.title", descKey: "dock.hidden.desc", keywords: "restore hidden apps" },
        ],
      },
      {
        id: "dock-folders",
        titleKey: "dock.folders.title",
        controls: [
          { id: "dock.folders.create", labelKey: "dock.folders.create", descKey: "dock.folders.desc", keywords: "dock folder stack group apps" },
        ],
      },
      {
        id: "dock-menu",
        titleKey: "dock.menu.title",
        controls: [
          { id: "dock.menu.calendar", labelKey: "dockmenu.openCalendar", keywords: "context menu right click calendar" },
          { id: "dock.menu.settings", labelKey: "dockmenu.openSettings", keywords: "context menu right click settings" },
          { id: "dock.menu.taskmgr", labelKey: "dockmenu.taskManager", keywords: "context menu right click task manager" },
          { id: "dock.menu.restart", labelKey: "general.restart", keywords: "context menu right click restart" },
          { id: "dock.menu.clearicons", labelKey: "dockmenu.clearIconCache", keywords: "context menu right click clear icon cache" },
          { id: "dock.menu.quit", labelKey: "general.quit", keywords: "context menu right click quit" },
        ],
      },
      {
        id: "dock-style",
        titleKey: "dock.section.style",
        controls: [
          { id: "dock.iconSize", labelKey: "dock.iconSize", keywords: "icon size scale px dock" },
          { id: "dock.magnification", labelKey: "dock.magnification", keywords: "hover zoom magnify enlarge macos dock" },
          { id: "dock.magnificationScale", labelKey: "dock.magnificationScale", keywords: "hover zoom scale factor magnify" },
          { id: "dock.iconOnly", labelKey: "dock.iconOnly", keywords: "background padding tiles" },
          { id: "dock.indicator", labelKey: "dock.indicator", keywords: "dots bar line tab running underline marker" },
          { id: "dock.float", labelKey: "dock.float", keywords: "gap floating margin bottom" },
          { id: "dock.winNumber", labelKey: "dock.winNumber", keywords: "keyboard shortcut hotkey" },
          { id: "dock.adaptive", labelKey: "dock.adaptive", keywords: "auto resize dynamic width" },
          { id: "dock.mixed", labelKey: "dock.mixed", keywords: "reorder pinned running drag" },
          { id: "dock.startIcon", labelKey: "dock.startIcon", keywords: "start menu button logo custom icon" },
        ],
      },
    ],
  },
  {
    id: "integrations",
    group: "advanced",
    labelKey: "tabs.integrations",
    sections: [
      {
        id: "int-bluebubbles",
        titleKey: "integrations.bluebubbles.title",
        controls: [
          { id: "integrations.bluebubbles.enable", labelKey: "integrations.bluebubbles.enable", descKey: "integrations.bluebubbles.desc", keywords: "imessage sms mac messages bluebubbles" },
          { id: "integrations.bluebubbles.serverUrl", labelKey: "integrations.bluebubbles.serverUrl", keywords: "bluebubbles host url" },
          { id: "integrations.bluebubbles.password", labelKey: "integrations.bluebubbles.password", descKey: "integrations.keyringHint", keywords: "bluebubbles secret token keyring" },
          { id: "integrations.bluebubbles.test", labelKey: "integrations.testConnection", descKey: "integrations.bluebubbles.apiNote", keywords: "bluebubbles ping test" },
        ],
      },
      {
        id: "int-signalrgb",
        titleKey: "integrations.signalrgb.title",
        controls: [
          { id: "integrations.signalrgb.enable", labelKey: "integrations.signalrgb.enable", descKey: "integrations.signalrgb.desc", keywords: "rgb lighting led leds signalrgb" },
          { id: "integrations.signalrgb.apiUrl", labelKey: "integrations.signalrgb.apiUrl", keywords: "signalrgb port url" },
          { id: "integrations.signalrgb.status", labelKey: "integrations.signalrgb.status", descKey: "integrations.signalrgb.statusDesc", keywords: "signalrgb check connected" },
          { id: "integrations.signalrgb.quickApply", labelKey: "integrations.signalrgb.quickApply", keywords: "signalrgb effect favorite" },
        ],
      },
      {
        id: "int-win-notif",
        titleKey: "integrations.winNotif.title",
        controls: [
          { id: "integrations.winNotif.enable", labelKey: "integrations.winNotif.enable", descKey: "integrations.winNotif.desc", keywords: "windows notifications toast otp code" },
          { id: "integrations.winNotif.permission", labelKey: "integrations.winNotif.permission", keywords: "windows notifications grant access" },
        ],
      },
      {
        id: "int-fancontrol",
        titleKey: "integrations.fancontrol.enable",
        controls: [
          { id: "integrations.fancontrol.enable", labelKey: "integrations.fancontrol.enable", descKey: "integrations.fancontrol.desc", keywords: "fancontrol fans cooling rpm temperature" },
          { id: "integrations.fancontrol.exePath", labelKey: "integrations.fancontrol.exePath", descKey: "integrations.fancontrol.exeDesc", keywords: "fancontrol executable path" },
        ],
      },
      {
        id: "int-hardware",
        titleKey: "hw.title",
        controls: [
          { id: "hw.enable", labelKey: "hw.enable", descKey: "hw.desc", keywords: "cpu gpu temperature sensors nvml hardware monitor" },
        ],
      },
      {
        id: "int-search",
        titleKey: "integrations.search.title",
        controls: [
          { id: "integrations.search.enable", labelKey: "integrations.search.enable", descKey: "integrations.search.desc", keywords: "desktop search apps files web" },
        ],
      },
      {
        id: "int-gmail",
        titleKey: "integrations.gmail.title",
        controls: [
          { id: "integrations.gmail.enable", labelKey: "integrations.gmail.enable", descKey: "integrations.gmail.desc", keywords: "gmail email inbox oauth otp verification" },
          { id: "integrations.gmail.clientId", labelKey: "integrations.gmail.clientId", keywords: "gmail google oauth client secret" },
          { id: "integrations.gmail.syncInterval", labelKey: "integrations.gmail.syncInterval", keywords: "gmail poll refresh interval" },
        ],
      },
    ],
  },
  {
    id: "adaptive",
    group: "advanced",
    labelKey: "tabs.adaptive",
    sections: [
      {
        id: "adaptive-intelligence",
        titleKey: "adaptive.title",
        controls: [
          { id: "adaptive.title", labelKey: "adaptive.title", descKey: "adaptive.subtitle", keywords: "ai activity detection classifier smart suggestions" },
          { id: "adaptive.mode.suggestionOnly", labelKey: "adaptive.mode.suggestionOnly", descKey: "adaptive.mode.suggestionOnlyDesc", keywords: "adaptive mode lighting suggestion" },
          { id: "adaptive.mappingsTitle", labelKey: "adaptive.mappingsTitle", keywords: "activity mapping cooldown signalrgb dashboard" },
          { id: "adaptive.persistLabel", labelKey: "adaptive.persistLabel", keywords: "local model weights privacy export reset" },
        ],
      },
      {
        id: "int-gaming",
        titleKey: "integrations.gaming.title",
        controls: [
          { id: "integrations.gaming.enable", labelKey: "integrations.gaming.enable", descKey: "integrations.gaming.desc", keywords: "gaming fullscreen game mode fps animations adaptive" },
        ],
      },
    ],
  },
  {
    id: "system",
    group: "advanced",
    labelKey: "tabs.system",
    headingKey: "system.title",
    keywords: "performance diagnostics about memory updates",
    sections: [
      {
        id: "system-memory",
        titleKey: "system.memory.group",
        controls: [
          { id: "general.ramSaver", labelKey: "general.ramSaver", keywords: "memory ram performance lag cpu slow" },
          { id: "general.ramUltra", labelKey: "general.ramUltra", keywords: "memory ram gpu performance lag" },
          { id: "fork.memory.measure", labelKey: "fork.memory.measure", descKey: "fork.memory.desc", keywords: "memory ram snapshot performance resource usage process working set private commit" },
        ],
      },
      {
        id: "system-profile",
        titleKey: "system.profile.group",
        controls: [
          { id: "perf.profilesTitle", labelKey: "perf.profilesTitle", descKey: "perf.subtitle", keywords: "performance profile eco balanced smooth adaptive gpu cpu fps" },
        ],
      },
      {
        id: "system-telemetry",
        titleKey: "system.telemetry.group",
        controls: [
          { id: "perf.title", labelKey: "perf.title", descKey: "perf.subtitle", keywords: "performance inspector gpu cpu telemetry charts benchmark process tree" },
        ],
      },
      {
        id: "system-diagnostics",
        titleKey: "system.diagnostics.group",
        controls: [
          { id: "about.diagnostics.copy", labelKey: "about.diagnostics.copy", descKey: "about.diagnostics.desc", keywords: "diagnostics report clipboard debug" },
          { id: "about.logs", labelKey: "about.logs", keywords: "debug folder logs" },
          { id: "about.hitbox", labelKey: "about.hitbox", keywords: "hitbox hover debug logging" },
          { id: "about.icons", labelKey: "about.icons", keywords: "icon cache refresh clear" },
        ],
      },
      {
        id: "system-about",
        titleKey: "system.about.group",
        controls: [
          { id: "about.update.check", labelKey: "about.update.check", descKey: "fork.update.desc", keywords: "check updates release version" },
          { id: "fork.builds", labelKey: "fork.builds", keywords: "upgrade update version github download" },
          { id: "about.tour", labelKey: "about.tour", keywords: "onboarding walkthrough guide" },
          { id: "about.export", labelKey: "about.export", keywords: "backup save file" },
          { id: "about.import", labelKey: "about.import", keywords: "restore load file backup" },
          { id: "about.reset", labelKey: "about.reset", keywords: "factory default restore erase" },
          { id: "fork.portable", labelKey: "fork.portable", keywords: "portable quit replace executable" },
        ],
      },
    ],
  },
];

export const TAB_KEYS: Record<PrimarySettingsTab, string> = Object.fromEntries(
  SETTINGS_REGISTRY.map((tab) => [tab.id, tab.labelKey])
) as Record<PrimarySettingsTab, string>;

export const TAB_ENTRIES: SearchEntry[] = SETTINGS_REGISTRY.map((tab) => ({
  id: tab.labelKey,
  key: tab.labelKey,
  tab: tab.id,
  tabHeadingKey: tab.headingKey,
  keywords: tab.keywords,
  isTab: true,
}));

export const SEARCH_ENTRIES: SearchEntry[] = SETTINGS_REGISTRY.flatMap((tab) =>
  tab.sections.flatMap((section) =>
    section.controls.map((control) => ({
      id: control.id,
      key: control.labelKey,
      descKey: control.descKey,
      tab: tab.id,
      tabHeadingKey: tab.headingKey,
      sectionId: section.id,
      sectionTitleKey: section.titleKey,
      keywords: control.keywords,
    }))
  )
);

export const REGISTRY_BY_ID: Record<string, SearchEntry> = Object.fromEntries(
  SEARCH_ENTRIES.map((entry) => [entry.id, entry])
);
