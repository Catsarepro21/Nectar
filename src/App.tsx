import { motion, AnimatePresence, MotionConfig, useAnimation } from "framer-motion";
import { useEffect, useState, useCallback, useRef, useMemo, memo } from "react";
import { listen } from "@tauri-apps/api/event";
import { invoke } from "@tauri-apps/api/core";
import { getVersion } from "@tauri-apps/api/app";
import { getCurrentWebviewWindow } from "@tauri-apps/api/webviewWindow";
import type { UpdateCheckResult } from "./updater";
import "./App.css";
import "./surfaces.css";
import { initTheme } from "./theme";
import { isLinux } from "./platform";
import { loadNativeGlassConfig, removeNativeGlassSurface, updateNativeGlassSurface } from "./nativeGlass";
import { PlayIcon, PauseIcon, SkipBackIcon, SkipForwardIcon, VolumeLowIcon, VolumeHighIcon, VolumeLevelIcon, MusicNoteIcon } from "./icons";
import { CompactMediaPlayer } from "./CompactMediaPlayer";
import { artTheme, FALLBACK_THEME, type ArtTheme } from "./music/palette";
import { HashedLruCache } from "./utils/boundedCache";
import { preblurAlbumArt } from "./music/ambientGlow";
import {
  closeTimerChimeCtx,
  getTimerChimeCtx,
  playTimerChime,
  suspendTimerChimeCtx,
} from "./utils/timerChime";
import { useWeather } from "./hooks/useWeather";
import { loadSettings, useSettingsSync } from "./hooks/useSettingsSync";
import { useTrailingThrottle } from "./hooks/useTrailingThrottle";
import { useCaldav } from "./hooks/useCaldav";
import { NotchCalendar } from "./components/NotchCalendar";
import { NotchClock, StopwatchReadout } from "./components/NotchClock";
import { MediaSourceButton, type MediaSession } from "./components/MediaSourceButton";
import { ConnectionsView } from "./components/ConnectionsView";
import { NotchTour, TOUR_STEPS } from "./components/NotchTour";
import { useStopwatch } from "./hooks/useStopwatch";
import { t as translate, useT } from "./i18n";
import { NotchShelf, useShelf } from "./components/NotchShelf";
import { NotchClipboard } from "./components/NotchClipboard";
import { NotchSearch } from "./components/NotchSearch";
import { CompanionPanel } from "./nectar-drop/CompanionPanel";
import { WidgetErrorBoundary } from "./components/WidgetErrorBoundary";
import {
  NotchIntegrations,
  type BlueBubblesNotification,
  type NativeNotificationItem,
} from "./components/NotchIntegrations";
import { NotificationCenter } from "./components/NotificationCenter";
import { useGmailInbox, gmailPollIntervalMs, gmailNotificationItems } from "./hooks/useGmailInbox";
import { AdaptiveSuggestionBanner } from "./components/AdaptiveSuggestionBanner";
import { HardwareMonitor } from "./components/HardwareMonitor";
import { ControlCenterQuickActions } from "./components/ControlCenterQuickActions";
import type { UnifiedNotification } from "./notifications/verificationCode";
import { useClipboardHistory } from "./hooks/useClipboardHistory";
import { parseCcLayout, parsePanelOrder, resolveCcLayout, type CcKind } from "./panelOrder";
import { NotchProgressBorder } from "./components/NotchProgressBorder";
import { SurfaceShape } from "./components/SurfaceShape";
import { playAgentSound } from "./agentSounds";
import { AgentLeft, AgentDot, AgentPanel, type AgentActivity } from "./components/AgentStatus";
import type { WidgetConfig } from "./components/StatusWidgetConfig";
import {
  DEFAULT_DUAL_CLOCK_ZONE,
  dayShiftLabel,
  formatZoneTime,
  measureDualClock,
  measureNotchDate,
  zoneDayShift,
  zoneDifferenceLabel,
  zoneOffsetLabel,
} from "./dualClock";
import {
  formatNotchDate,
  parseNotchDateFormat,
  parseNotchDatePosition,
  type NotchDateFormat,
  type NotchDatePosition,
} from "./notchDate";
import {
  ChevronRight,
  Cpu,
  MemoryStick,
  Activity,
  HardDrive,
  ArrowUpDown,
  Wifi,
  WifiOff,
  EthernetPort,
  LayoutGrid,
  Bluetooth as BluetoothLucide,
  Settings as SettingsLucide,
  MoreHorizontal,
  Moon,
  PanelBottom,
  PanelTop,
  Bell,
  RotateCw,
  BatteryCharging,
  CalendarDays,
  Music2,
  Search,
  ClipboardList,
  FolderOpen,
  Radio,
  Send,
  SlidersHorizontal,
  Clock3,
} from "lucide-react";
import {
  createStartupVisibilityPoller,
  setGuardedInterval,
  scheduleMinuteAligned,
  isSurfacePaused,
  setSurfacePaused,
} from "./hooks/visibleInterval";
import {
  SHELL_SPRING,
  SHELL_Y_SPRING,
  PANEL_SPRING,
  PANEL_EXIT,
  CONTROL_SPRING,
  FADE_FAST,
} from "./motion";

import "./studio.css";
import "./tahoe.css";

const STUDIO_TAB_ICONS = {
  status: Clock3,
  "command-center": SlidersHorizontal,
  notifications: Bell,
  music: Music2,
  calendar: CalendarDays,
  hardware: Cpu,
  search: Search,
  clipboard: ClipboardList,
  shelf: FolderOpen,
  integrations: Radio,
  drop: Send,
} as const;

// Simple SVG icons
function WifiIcon({ enabled, connected }: { enabled: boolean; connected: boolean }) {
  return <Wifi size={16} strokeWidth={2} opacity={!enabled ? 0.4 : connected ? 1 : 0.7} />;
}

function formatDuration(seconds: number): string {
  const minutes = Math.max(1, Math.round(seconds / 60));
  const h = Math.floor(minutes / 60);
  const m = minutes % 60;
  return h > 0 ? `${h}h ${m}m` : `${m}m`;
}

function batteryTooltip(charging: boolean, level: number, secondsLeft: number | null): string {
  if (charging && level >= 100) return translate("battery.full");
  const state = translate(charging ? "battery.charging" : "battery.onBattery");
  if (secondsLeft === null || secondsLeft <= 0) return translate("battery.status", { state, level });
  return translate(charging ? "battery.untilFull" : "battery.left", { state, level, duration: formatDuration(secondsLeft) });
}

function EthernetIcon() {
  return <EthernetPort size={16} strokeWidth={2} />;
}

function TrayIcon() {
  return <LayoutGrid size={16} strokeWidth={2} />;
}

function BatteryIcon({ charging, level, threshold = 20 }: { charging: boolean; level: number; threshold?: number }) {
  const percentage = Math.min(Math.max(level, 0), 100);

  return (
    <div style={{
      display: 'flex',
      alignItems: 'center',
      position: 'relative',
      height: '14px',
      justifyContent: 'center'
    }}>
      <svg width="20" height="10" viewBox="0 0 20 10" fill="none">
        {/* Battery Shell - Centered at 9px within 20px width, ignoring the tip's offset */}
        <rect
          x="2" y="0.75" width="14" height="8.5" rx="2.4"
          stroke="currentColor" strokeOpacity={0.35} strokeWidth="1.1"
        />
        {/* Battery Tip */}
        <path
          d="M17.5 3.5V6.5"
          stroke="currentColor" strokeOpacity={0.35} strokeWidth="1.2" strokeLinecap="round"
        />
        {/* Fill */}
        <rect
          x="3.8" y="2.5"
          width={Math.max(0.5, (percentage / 100) * 10.4)}
          height="5" rx="1"
          fill={charging ? "#32D74B" : (percentage <= threshold ? "#FF453A" : "white")}
        />
      </svg>
      {/* Charging Bolt - Centered on the battery body */}
      {charging && (
        <div style={{
          position: 'absolute',
          top: '50%',
          left: '9px',
          transform: 'translate(-50%, -50%)',
          color: 'white',
          filter: 'drop-shadow(0px 0px 1.5px rgba(0,0,0,0.8))'
        }}>
          <svg width="7" height="10" viewBox="0 0 8 12" fill="currentColor">
            <path d="M4.5 0L0 7H3.5L2.5 12L8 5H4.5L5.5 0H4.5Z" />
          </svg>
        </div>
      )}
    </div>
  );
}

function GreenDownArrowIcon() {
  return (
    <div style={{
      display: 'inline-flex',
      alignItems: 'center',
      justifyContent: 'center',
      width: '18px',
      height: '18px',
      borderRadius: '50%',
      background: 'rgba(50, 215, 75, 0.15)',
      border: '1px solid rgba(50, 215, 75, 0.35)',
      boxShadow: '0 0 8px rgba(50, 215, 75, 0.25)',
      flexShrink: 0,
      verticalAlign: 'middle'
    }}>
      <svg width="10" height="10" viewBox="0 0 24 24" fill="none" stroke="#32D74B" strokeWidth="3" strokeLinecap="round" strokeLinejoin="round">
        <line x1="12" y1="4" x2="12" y2="16"></line>
        <polyline points="18 10 12 16 6 10"></polyline>
        <line x1="6" y1="20" x2="18" y2="20"></line>
      </svg>
    </div>
  );
}

export const Visualizer = memo(function Visualizer({ isPlaying, bars = 5, height = 20 }: { isPlaying: boolean; bars?: number; height?: number }) {
  const [audioData, setAudioData] = useState<number[]>(new Array(bars).fill(0.18));

  useEffect(() => {
    if (!isPlaying) {
      setAudioData(new Array(bars).fill(0.18));
      return;
    }

    // Frames arrive in bursts faster than the screen refreshes; keep the newest and render it
    // once per frame instead of re-rendering (and restarting the bar springs) for every event.
    let latest: number[] | null = null;
    let frame = 0;
    const unlisten = listen<{ frequencies: number[] }>("audio-visualization", (event) => {
      if (document.hidden || isSurfacePaused()) return;
      // If we receive fewer frequencies than bars, repeat or interpolate
      // If more, slice
      let data = event.payload.frequencies;
      if (data.length > bars) data = data.slice(0, bars);
      while (data.length < bars) data.push(0.18);
      latest = data;
      if (!frame) {
        frame = requestAnimationFrame(() => {
          frame = 0;
          if (latest) setAudioData(latest);
        });
      }
    });

    return () => {
      unlisten.then(fn => fn());
      cancelAnimationFrame(frame);
    };
  }, [isPlaying, bars]);

  return (
    <div className={`visualizer-horizontal${isPlaying ? " is-playing" : ""}`} style={{ height: `${height}px`, width: `${bars * 6}px` }}>
      {audioData.map((value, i) => (
        <div
          key={i}
          className="bar-horizontal"
          style={{
            transform: `scaleY(${isPlaying ? Math.max(0.2, value) : 0.1})`,
            opacity: isPlaying ? 0.95 : 0.5,
          }}
        />
      ))}
    </div>
  );
});

function UpdateActivity() {
  return (
    <div className="update-activity">
      <motion.div
        className="update-activity-glow"
        animate={{ opacity: [1, 0.5, 1], scale: [1, 0.9, 1] }}
        transition={{ duration: 1.6, repeat: 2, ease: "easeInOut" }}
      >
        <svg width="12" height="12" viewBox="0 0 24 24" fill="none" stroke="#32D74B" strokeWidth="3" strokeLinecap="round" strokeLinejoin="round">
          <path d="M12 5v11" />
          <path d="M6 12l6 6 6-6" />
        </svg>
      </motion.div>
    </div>
  );
}

interface WifiStatus {
  enabled: boolean;
  connected: boolean;
}

interface MediaInfo {
  title: string;
  artist: string;
  is_playing: boolean;
  has_media: boolean;
  artwork?: string[];
  position_ms?: number;
  duration_ms?: number;
  seek_enabled?: boolean;
  position_updated_at?: number;
}

const MARQUEE_SPEED = 30; // px/s — constant for all titles
const MARQUEE_MIN_DURATION = 5; // floor so short titles don't flicker

const TitleMarquee = ({ title }: { title: string }) => {
  const textRef = useRef<HTMLSpanElement>(null);
  const containerRef = useRef<HTMLDivElement>(null);
  const [isOverflowing, setIsOverflowing] = useState(false);
  const [scrollDistance, setScrollDistance] = useState(0);
  const [scrollDuration, setScrollDuration] = useState(8);

  useEffect(() => {
    const check = () => {
      if (textRef.current && containerRef.current) {
        const textWidth = textRef.current.scrollWidth;
        const containerWidth = containerRef.current.clientWidth;
        const overflow = textWidth > containerWidth;
        setIsOverflowing(overflow);
        if (overflow) {
          const distance = textWidth - containerWidth;
          setScrollDistance(distance);
          setScrollDuration(Math.max(distance / MARQUEE_SPEED, MARQUEE_MIN_DURATION));
        }
      }
    };
    check();
    const observer = new ResizeObserver(check);
    if (containerRef.current) observer.observe(containerRef.current);
    return () => observer.disconnect();
  }, [title]);

  return (
    <div ref={containerRef} className="premium-title-wrap" style={{ width: '100%', overflow: 'hidden' }}>
      <span
        ref={textRef}
        className={`premium-title ${isOverflowing ? 'marquee' : ''}`}
        style={{
          '--scroll-distance': isOverflowing ? `-${scrollDistance}px` : undefined,
          '--scroll-duration': `${scrollDuration}s`,
        } as React.CSSProperties}
      >
        {title}
      </span>
    </div>
  );
};




function TimeDisplay({ hour12 }: { hour12: boolean }) {
  const format = () => new Date().toLocaleTimeString([], {
    hour: "2-digit",
    minute: "2-digit",
    hour12,
  });
  const [text, setText] = useState(format);

  useEffect(() => {
    let timer: number;
    const tick = () => {
      setText(format());
      timer = window.setTimeout(tick, 1000 - (Date.now() % 1000));
    };
    timer = window.setTimeout(tick, 1000 - (Date.now() % 1000));
    return () => clearTimeout(timer);
  }, [hour12]);

  return <>{text}</>;
}

function App() {
  const t = useT();
  useEffect(() => {
    return initTheme({ backdrop: true });
  }, []);

  const [time, setTime] = useState("");
  const [dualTime, setDualTime] = useState("");
  const [dualDayShift, setDualDayShift] = useState(0);
  const [isHovered, setIsHovered] = useState(false);
  const [notchMoreOpen, setNotchMoreOpen] = useState(false);
  const [isReady, setIsReady] = useState(false);
  const [scale, setScale] = useState(() => parseFloat(localStorage.getItem("nectar-scale") || "1.0"));
  const [timeFormat24h, setTimeFormat24h] = useState(() => localStorage.getItem("nectar-time-format-24h") === "true");


  const [batteryLevel, setBatteryLevel] = useState(100);
  const [isCharging, setIsCharging] = useState(false);
  const [batterySecondsLeft, setBatterySecondsLeft] = useState<number | null>(null);
  const [widgetTip, setWidgetTip] = useState<string | null>(null);
  const [hasBattery, setHasBattery] = useState(() => localStorage.getItem("nectar-has-battery") !== "false");
  const [showPowerPulse, setShowPowerPulse] = useState(false);
  const [showLowBatteryPulse, setShowLowBatteryPulse] = useState(false);
  const [lowBatteryThreshold, setLowBatteryThreshold] = useState(() => parseInt(localStorage.getItem("nectar-low-battery-threshold") || "20"));
  const prevChargingRef = useRef<boolean | null>(null);
  const powerPulseTimeoutRef = useRef<any>(null);
  const lowBatteryPulseShownRef = useRef<boolean>(false);
  const batteryLow = hasBattery && !isCharging && batteryLevel <= lowBatteryThreshold;

  const [eventPeek, setEventPeek] = useState(false);
  const eventPeekTimeoutRef = useRef<any>(null);
  const updatePulseTimerRef = useRef<any>(null);
  const triggerEventPeek = useCallback((duration = 3000) => {
    setEventPeek(true);
    if (eventPeekTimeoutRef.current) clearTimeout(eventPeekTimeoutRef.current);
    eventPeekTimeoutRef.current = setTimeout(() => setEventPeek(false), duration);
  }, []);

  const [notchMode, setNotchMode] = useState(() => {
    const raw = localStorage.getItem("nectar-notch-mode") || "fixed";
    if (raw === "auto-hide") return "smart";
    return raw;
  });


  useEffect(() => {
    if (hasBattery && isReady && prevChargingRef.current !== null && prevChargingRef.current !== isCharging) {
      setShowPowerPulse(true);
      if (notchMode === 'peek') triggerEventPeek(4000);
      if (powerPulseTimeoutRef.current) clearTimeout(powerPulseTimeoutRef.current);
      powerPulseTimeoutRef.current = setTimeout(() => {
        setShowPowerPulse(false);
      }, 4000);
    }
    prevChargingRef.current = isCharging;
  }, [isCharging, isReady, notchMode, triggerEventPeek, hasBattery]);

  useEffect(() => {
    // Trigger pulse when dropping below threshold while discharging
    if (hasBattery && isReady && batteryLevel <= lowBatteryThreshold && !isCharging && !lowBatteryPulseShownRef.current) {
      setShowLowBatteryPulse(true);
      if (notchMode === 'peek') triggerEventPeek(5000);
      lowBatteryPulseShownRef.current = true;
      setTimeout(() => setShowLowBatteryPulse(false), 5000);
    }

    // Reset the "shown" state if battery is charged or threshold is lowered
    if (isCharging || batteryLevel > lowBatteryThreshold) {
      lowBatteryPulseShownRef.current = false;
    }
  }, [batteryLevel, isCharging, lowBatteryThreshold, isReady, notchMode, triggerEventPeek, hasBattery]);

  // Weather state (managed by useWeather hook)

  // Media state
  const [isPlaying, setIsPlaying] = useState(false);
  const [mediaInfo, setMediaInfo] = useState<MediaInfo>({
    title: "",
    artist: "",
    is_playing: false,
    has_media: false
  });
  const [albumArtUrl, setAlbumArtUrl] = useState<string | null>(null);
  const [albumArtKey, setAlbumArtKey] = useState(0);
  const [musicTheme, setMusicTheme] = useState<ArtTheme>(FALLBACK_THEME);
  const musicThemeCache = useRef(new HashedLruCache<ArtTheme>(64));
  const [volume, setVolume] = useState(0.5);
  const [isMuted, setIsMuted] = useState(false);
  // Sliders show 0 while muted, like the overlay.
  const displayVolume = isMuted ? 0 : volume;
  // null until the first fetch so the pill doesn't flash a wrong default.
  const [wifiStatus, setWifiStatus] = useState<WifiStatus | null>(null);
  const wifiEnabled = wifiStatus?.enabled ?? false;
  const wifiConnected = wifiStatus?.connected ?? false;
  const [bluetoothEnabled, setBluetoothEnabled] = useState(true);
  const [settingsLegacyMode, setSettingsLegacyMode] = useState(() => localStorage.getItem("nectar-legacy-mode") === "true");
  const [ccView, setCcView] = useState<'main' | 'wifi' | 'bluetooth' | 'audio'>('main');
  const showConnections = !settingsLegacyMode && ccView !== 'main';
  const [lanStatus, setLanStatus] = useState<{ present: boolean; connected: boolean; name: string } | null>(null);
  const showLan = !settingsLegacyMode && !!lanStatus?.connected && !(wifiStatus?.enabled && wifiStatus.connected);
  const [batterySaverEnabled, setBatterySaverEnabled] = useState(false);
  const [currentBrightness, setCurrentBrightness] = useState(50);

  // System metrics for status widgets
  const [cpuUsage, setCpuUsage] = useState(0);
  const [ramUsage, setRamUsage] = useState(0);
  const [diskSpace, setDiskSpace] = useState(0);
  const [netWidgetMode, setNetWidgetMode] = useState(() => localStorage.getItem("nectar-net-widget-mode") === "status" ? "status" : "speed");
  const [netUpSpeed, setNetUpSpeed] = useState(0);
  const [netDownSpeed, setNetDownSpeed] = useState(0);
  const [pingMs, setPingMs] = useState<number | null>(null);
  const [notchEnabled, setNotchEnabled] = useState(() => localStorage.getItem("nectar-notch-enabled") !== "false");
  const [statusWidgets, setStatusWidgets] = useState<WidgetConfig>({ left: ["weather"], right: ["battery"] });

  const [windowLabel, setWindowLabel] = useState<string>("");
  useEffect(() => {
    setWindowLabel(getCurrentWebviewWindow().label);
  }, []);
  const isNotchWindow = windowLabel === 'main' || windowLabel.startsWith('main-');

  // Update state
  const [updateAvailable, setUpdateAvailable] = useState(false);
  const [showUpdateIndicator, setShowUpdateIndicator] = useState(() => localStorage.getItem("nectar-show-update-indicator") !== "false");
  const [showUpdatePulse, setShowUpdatePulse] = useState(false);

  useEffect(() => {
    if (windowLabel !== 'main') return;

    let unlisten: (() => void) | undefined;
    let disposed = false;

    listen<UpdateCheckResult>("update-available", (event) => {
      setUpdateAvailable(event.payload.available);
      if (!event.payload.available) {
        setShowUpdatePulse(false);
        if (updatePulseTimerRef.current) clearTimeout(updatePulseTimerRef.current);
        return;
      }
      setShowUpdatePulse(true);
      if (notchMode === 'peek') triggerEventPeek(6000);
      if (updatePulseTimerRef.current) clearTimeout(updatePulseTimerRef.current);
      updatePulseTimerRef.current = setTimeout(() => {
        setShowUpdatePulse(false);
      }, 6000);
    }).then((fn) => {
      if (disposed) fn();
      else unlisten = fn;
    });

    invoke<UpdateCheckResult>("get_update_state")
      .then((state) => setUpdateAvailable(state.available))
      .catch((e) => console.error("Failed to read update state:", e));

    return () => {
      disposed = true;
      unlisten?.();
      if (updatePulseTimerRef.current) clearTimeout(updatePulseTimerRef.current);
    };
  }, [windowLabel, notchMode, triggerEventPeek]);

  const [isVisible, setIsVisible] = useState(true);
  const [isImpacted, setIsImpacted] = useState(false);
  const [isExpanded, setIsExpanded] = useState(false);
  const [startupAnimating, setStartupAnimating] = useState(false);

  const [dockMode, setDockMode] = useState(() => {
    const raw = localStorage.getItem("nectar-dock-mode") || "smart";
    if (raw === "auto-hide") return "smart";
    return raw;
  });
  const [dndActive, setDndActive] = useState(false);
  const [dockEnabled, setDockEnabled] = useState(() => localStorage.getItem("nectar-dock-enabled") !== "false");
  const [isNotchHovered, setIsNotchHovered] = useState(false);
  const [agentActivity, setAgentActivity] = useState<AgentActivity | null>(null);
  const [agentPicks, setAgentPicks] = useState<{ id: number; choices: number[] }>({ id: 0, choices: [] });
  const lastAgentKey = useRef("");
  const windowLabelRef = useRef("");
  windowLabelRef.current = windowLabel;

  const [isEdgeHovered, setIsEdgeHovered] = useState(false);
  const [isOverlapped, setIsOverlapped] = useState(false);
  const [isFullscreen, setIsFullscreen] = useState(false);
  const [hotkeyHidden, setHotkeyHidden] = useState(false);
  const [adaptiveGaming, setAdaptiveGaming] = useState(() => localStorage.getItem("nectar-adaptive-gaming-enabled") !== "false");
  const [perfProfile, setPerfProfile] = useState<"eco" | "balanced" | "turbo">(() => {
    const saved = localStorage.getItem("nectar-perf-profile");
    return saved === "eco" || saved === "turbo" ? saved : "balanced";
  });
  const gamingPaused = isFullscreen && adaptiveGaming;
  const [interactionState, setInteractionState] = useState<'active' | 'grace' | 'none'>('none');
  const nectarRef = useRef<HTMLDivElement>(null);
  const dockEnabledInitial = useRef(true);
  const dockModeInitial = useRef(true);
  const notchModeInitial = useRef(true);

  const [nectarMode, setNectarMode] = useState<'music' | 'calendar' | 'command-center' | 'status' | 'shelf' | 'clipboard' | 'search' | 'notifications' | 'hardware' | 'integrations' | 'drop' | 'agent'>('status');
  const [tourActive, setTourActive] = useState(false);

  const isAnyInteraction = isHovered || isNotchHovered || isEdgeHovered;
  const isHidden = hotkeyHidden || ((notchMode === 'smart' || notchMode === 'peek') && isFullscreen) ||
    (!startupAnimating && !tourActive && !(agentActivity && isNotchWindow) && (
      (notchMode === 'smart' && isOverlapped && interactionState === 'none') ||
      (notchMode === 'peek' && interactionState === 'none' && !eventPeek)
    ));

  useEffect(() => {
    if (isAnyInteraction) {
      setInteractionState('active');
    } else if (interactionState !== 'none') {
      setInteractionState('grace');
      const timer = setTimeout(() => setInteractionState('none'), 800);
      return () => clearTimeout(timer);
    }
  }, [isAnyInteraction]);

  useEffect(() => {
    if (isNotchWindow) {
      invoke('set_notch_hovered', { hovered: isNotchHovered }).catch(() => { });
    }
  }, [isNotchHovered, isNotchWindow]);

  // Tell the backend when the notch is hidden (smart/peek) so it stays click-through.
  useEffect(() => {
    if (isNotchWindow) {
      invoke('set_notch_hidden', { hidden: !isVisible || isHidden }).catch(() => { });
    }
  }, [isVisible, isHidden, isNotchWindow]);

  // Sync hidden and fullscreen gaming states to the shared guarded polling gate.
  useEffect(() => {
    setSurfacePaused(!isVisible || isHidden || gamingPaused);
    return () => setSurfacePaused(false);
  }, [isVisible, isHidden, gamingPaused]);

  const updateNotchBounds = useRef<(() => void) | null>(null);
  useEffect(() => {
    if (isHidden || gamingPaused) return;
    let lastSent = "";
    const updateRect = () => {
      if (nectarRef.current && isNotchWindow) {
        const rect = nectarRef.current.getBoundingClientRect();
        const card = tourActive ? document.querySelector('.tour-bar')?.getBoundingClientRect() : undefined;
        const left = card ? Math.min(rect.left, card.left) : rect.left;
        const right = card ? Math.max(rect.right, card.right) : rect.right;
        const bottom = card ? Math.max(rect.bottom, card.bottom) : rect.bottom;
        const next = {
          x: Math.round(left),
          y: Math.round(rect.y),
          width: Math.round(right - left),
          height: Math.round(bottom - rect.y)
        };
        const key = `${next.x},${next.y},${next.width},${next.height}`;
        if (key === lastSent) return;
        lastSent = key;
        invoke('update_notch_rect', { rect: next }).catch(() => { lastSent = ""; });
        if (!isLinux) {
          const nativeCfg = loadNativeGlassConfig();
          const ecoPaused = localStorage.getItem("nectar-lightweight-material") === "true";
          const useNative = nativeCfg.enabled && !ecoPaused && !gamingPaused && isVisible && !isHidden;
          document.documentElement.classList.toggle("native-glass-active", useNative);
          void updateNativeGlassSurface({
            id: `notch:${windowLabel}`,
            windowLabel,
            x: rect.x,
            y: rect.y,
            width: rect.width,
            height: rect.height,
            cornerRadius: isExpanded ? 24 : Math.max(12, rect.height * 0.5),
            visible: useNative,
            isPill: !isExpanded,
          });
        }
      }
    };

    updateRect();
    updateNotchBounds.current = updateRect;
    window.addEventListener('resize', updateRect);
    const observer = new ResizeObserver(updateRect);
    if (nectarRef.current) observer.observe(nectarRef.current);
    const tourCard = tourActive ? document.querySelector('.tour-bar') : null;
    if (tourCard) observer.observe(tourCard);

    return () => {
      updateNotchBounds.current = null;
      window.removeEventListener('resize', updateRect);
      observer.disconnect();
      if (!isLinux && windowLabel) void removeNativeGlassSurface(`notch:${windowLabel}`);
    };
  }, [isExpanded, isHidden, isVisible, gamingPaused, windowLabel, scale, tourActive]);

  useEffect(() => {
    if (!windowLabel) return;

    // Only animate the main top-bar
    if (windowLabel !== 'main') {
      setIsReady(true);
      setIsImpacted(true);
      setIsExpanded(true);
      return;
    }

    const proceedWithStartup = () =>
      createStartupVisibilityPoller(
        () => getCurrentWebviewWindow().isVisible(),
        () => {
          setStartupAnimating(true);
          setIsReady(true);
          setTimeout(() => {
            setIsImpacted(true);
            setIsExpanded(true);
          }, 240);
          setTimeout(() => setStartupAnimating(false), 1500);
        },
        100,
      );

    const DOCK_SYNC_DELAY_MS = 400;
    const waitForSplash = () => {
      let started = false;
      let disposed = false;
      void getVersion().then(v => localStorage.setItem("nectar-app-version", v)).catch(() => {});
      let stopStartup: (() => void) | undefined;
      let syncTimer: any;
      const begin = () => {
        if (started || disposed) return;
        started = true;
        syncTimer = setTimeout(() => { stopStartup = proceedWithStartup(); }, DOCK_SYNC_DELAY_MS);
      };
      const unlistenSplash = listen("splash-done", () => {
        begin();
        unlistenSplash.then(fn => fn());
      });
      void invoke<boolean>("is_splash_finished").then(finished => { if (finished) begin(); }).catch(() => {});
      const safetyTimer = setTimeout(() => {
        begin();
        unlistenSplash.then(fn => fn());
      }, 6000);
      return () => {
        disposed = true;
        clearTimeout(safetyTimer);
        clearTimeout(syncTimer);
        stopStartup?.();
        unlistenSplash.then(fn => fn());
      };
    };

    return waitForSplash();
  }, [windowLabel]);

  // Settings state
  const [settingsWeatherEnabled, setSettingsWeatherEnabled] = useState(() => localStorage.getItem("nectar-weather-enabled") !== "false");
  const [settingsCalendarEnabled, setSettingsCalendarEnabled] = useState(() => localStorage.getItem("nectar-calendar-enabled") !== "false");
  const [settingsTimerEnabled, setSettingsTimerEnabled] = useState(
    () => (localStorage.getItem("nectar-timer-enabled") ?? localStorage.getItem("nectar-calendar-enabled")) !== "false",
  );
  const [settingsTimerSoundEnabled, setSettingsTimerSoundEnabled] = useState(
    () => localStorage.getItem("nectar-timer-sound-enabled") !== "false",
  );
  const [settingsTimerProgressEnabled, setSettingsTimerProgressEnabled] = useState(
    () => localStorage.getItem("nectar-notch-timer-progress") !== "false",
  );
  const [settingsStopwatchEnabled, setSettingsStopwatchEnabled] = useState(
    () => (localStorage.getItem("nectar-stopwatch-enabled") ?? localStorage.getItem("nectar-calendar-enabled")) !== "false",
  );
  const showClockColumn = settingsTimerEnabled || settingsStopwatchEnabled;
  const [settingsDualClockEnabled, setSettingsDualClockEnabled] = useState(() => localStorage.getItem("nectar-dual-clock-enabled") === "true");
  const [dualClockZone, setDualClockZone] = useState(() => localStorage.getItem("nectar-dual-clock-zone") || DEFAULT_DUAL_CLOCK_ZONE);
  const [dualClockLabel, setDualClockLabel] = useState(() => localStorage.getItem("nectar-dual-clock-label") || DEFAULT_DUAL_CLOCK_ZONE);
  const [settingsDateEnabled, setSettingsDateEnabled] = useState(() => localStorage.getItem("nectar-notch-date-enabled") === "true");
  const [dateFormat, setDateFormat] = useState<NotchDateFormat>(() => parseNotchDateFormat(localStorage.getItem("nectar-notch-date-format")));
  const [datePosition, setDatePosition] = useState<NotchDatePosition>(() => parseNotchDatePosition(localStorage.getItem("nectar-notch-date-position")));
  const [dateText, setDateText] = useState("");
  const productivityEnabled = settingsCalendarEnabled || showClockColumn;
  const [settingsMusicModeEnabled, setSettingsMusicModeEnabled] = useState(() => localStorage.getItem("nectar-music-mode-enabled") !== "false");
  const [settingsMusicCompactNotch, setSettingsMusicCompactNotch] = useState(() => localStorage.getItem("nectar-music-compact-notch") !== "false");
  const [settingsScrollVolume, setSettingsScrollVolume] = useState(() => localStorage.getItem("nectar-notch-scroll-volume") === "true");
  const [reversePanelScroll, setReversePanelScroll] = useState(() => localStorage.getItem("nectar-notch-scroll-direction") === "up");
  const [settingsShelfPersist, setSettingsShelfPersist] = useState(() => localStorage.getItem("nectar-shelf-persist") === "true");
  const [settingsRememberMode, setSettingsRememberMode] = useState(() => localStorage.getItem("nectar-notch-remember-mode") === "true");
  const [panelControlCenter, setPanelControlCenter] = useState(() => localStorage.getItem("nectar-panel-control-center-enabled") !== "false");
  const [panelShelf, setPanelShelf] = useState(() => localStorage.getItem("nectar-panel-shelf-enabled") !== "false");
  const [panelClipboard, setPanelClipboard] = useState(() => localStorage.getItem("nectar-clipboard-enabled") === "true");
  const [clipboardPersist, setClipboardPersist] = useState(() => localStorage.getItem("nectar-clipboard-persist") === "true");
  const [intBlueBubbles, setIntBlueBubbles] = useState(() => localStorage.getItem("nectar-int-bluebubbles-enabled") === "true");
  const [intBlueBubblesUrl, setIntBlueBubblesUrl] = useState(() => localStorage.getItem("nectar-int-bluebubbles-url") || "");
  const [intSignalRgb, setIntSignalRgb] = useState(() => localStorage.getItem("nectar-int-signalrgb-enabled") === "true");
  const [intSignalRgbUrl, setIntSignalRgbUrl] = useState(() => localStorage.getItem("nectar-int-signalrgb-url") || "http://127.0.0.1:16038");
  const [intSearch, setIntSearch] = useState(() => localStorage.getItem("nectar-int-search-enabled") === "true");
  const [intWinNotif, setIntWinNotif] = useState(() => localStorage.getItem("nectar-int-win-notif-enabled") === "true");
  const [intGmail, setIntGmail] = useState(() => localStorage.getItem("nectar-int-gmail-enabled") === "true");
  const [gmailInterval, setGmailInterval] = useState(() => gmailPollIntervalMs(localStorage.getItem("nectar-int-gmail-interval")));
  const [bbStreamStatus, setBbStreamStatus] = useState("disconnected");
  const [bbLiveMessages, setBbLiveMessages] = useState<BlueBubblesNotification[]>([]);
  const [winNotifications, setWinNotifications] = useState<NativeNotificationItem[]>([]);
  const [winNotifAccess, setWinNotifAccess] = useState<string>("unspecified");
  const [intFanControl, setIntFanControl] = useState(() => localStorage.getItem("nectar-int-fancontrol-enabled") === "true");
  const [fanControlExe, setFanControlExe] = useState(() => localStorage.getItem("nectar-fc-exe-path") || "");
  const [intHardware, setIntHardware] = useState(() => localStorage.getItem("nectar-int-hardware-enabled") === "true");
  const [panelStatus, setPanelStatus] = useState(() => localStorage.getItem("nectar-panel-status-enabled") !== "false");
  const [panelOrder, setPanelOrder] = useState(() => parsePanelOrder(localStorage.getItem("nectar-panel-order")));
  const [ccLayout, setCcLayout] = useState(() => parseCcLayout(localStorage.getItem("nectar-cc-layout")));
  const ccResolved = resolveCcLayout(ccLayout);
  const ccStyle = (kind: CcKind, id: string) => {
    const index = ccResolved[kind].indexOf(id);
    return index < 0 ? { display: 'none' as const } : { order: index };
  };
  const rememberedModeRef = useRef<"command-center" | "calendar" | null>(null);
  const [settingsVisualizerEnabled, setSettingsVisualizerEnabled] = useState(() => localStorage.getItem("nectar-visualizer-enabled") !== "false");
  const [settingsAlbumArtEnabled, setSettingsAlbumArtEnabled] = useState(() => localStorage.getItem("nectar-media-album-art-enabled") !== "false");
  const [settingsAmbienceEnabled, setSettingsAmbienceEnabled] = useState(() => localStorage.getItem("nectar-media-ambience-enabled") !== "false");
  const [settingsCompactGlowEnabled, setSettingsCompactGlowEnabled] = useState(() => localStorage.getItem("nectar-media-compact-glow-enabled") !== "false");
  const [settingsArtworkTheme, setSettingsArtworkTheme] = useState(() => localStorage.getItem("nectar-media-artwork-theme") === "true");
  const [settingsCornersEnabled, setSettingsCornersEnabled] = useState(() => localStorage.getItem("nectar-corners-enabled") === "true");
  const [metricsIntervalMs, setMetricsIntervalMs] = useState<number>(() => {
    const n = Number(localStorage.getItem("nectar-metrics-interval"));
    return Number.isFinite(n) && n >= 1500 && n <= 10000 ? n : 3000;
  });
  const [metricsWarnThreshold, setMetricsWarnThreshold] = useState<number>(() => {
    const n = Number(localStorage.getItem("nectar-metrics-warn-threshold"));
    return Number.isFinite(n) && n >= 50 && n <= 95 ? n : 80;
  });
  const [metricsShowBars, setMetricsShowBars] = useState<boolean>(
    () => localStorage.getItem("nectar-metrics-bars") !== "false"
  );
  const [mediaLayout, setMediaLayout] = useState<'classic' | 'compact'>(() => (localStorage.getItem("nectar-media-layout") as 'classic' | 'compact') || 'classic');
  const [compactVolumeExpanded, setCompactVolumeExpanded] = useState(false);

  // Album-art color grading: extract the palette once per artwork URL and cache
  // it (Rust re-emits the same data URL for the same track, see services.rs).
  useEffect(() => {
    if (!settingsArtworkTheme || !albumArtUrl) {
      setMusicTheme(FALLBACK_THEME);
      return;
    }
    const cached = musicThemeCache.current.get(albumArtUrl);
    if (cached) {
      setMusicTheme(cached);
      return;
    }
    let cancelled = false;
    artTheme(albumArtUrl).then((theme) => {
      musicThemeCache.current.set(albumArtUrl, theme);
      if (!cancelled) setMusicTheme(theme);
    });
    return () => {
      cancelled = true;
    };
  }, [albumArtUrl, settingsArtworkTheme]);

  // Weather hook
  const { temperature, weatherCondition, weatherIcon: WeatherIcon, cityName, tempUnit } = useWeather(settingsWeatherEnabled);

  const refreshNotchMode = () => {
    invoke<string>('get_notch_mode_for_window').then(setNotchMode).catch(() => {});
  };

  const refreshDockMode = () => {
    invoke<string>('get_dock_mode_for_window').then(setDockMode).catch(() => {});
  };

  useEffect(() => {
    const unlisten = listen("monitors-changed", () => { refreshNotchMode(); refreshDockMode(); });
    return () => { unlisten.then(f => f()); };
  }, []);

  useEffect(() => {
    if (!windowLabel) return;

    loadSettings().then((settings: any) => {
      const getVal = (key: string, fallback: string | null = null) => {
        const val = settings[key];
        if (val !== undefined && val !== null) return String(val);
        const local = localStorage.getItem(key);
        if (local !== null) return local;
        return fallback;
      };

      setSettingsWeatherEnabled(getVal("nectar-weather-enabled", "true") !== "false");
      setSettingsCalendarEnabled(getVal("nectar-calendar-enabled", "true") !== "false");
      setSettingsTimerEnabled((getVal("nectar-timer-enabled") ?? getVal("nectar-calendar-enabled", "true")) !== "false");
      setSettingsTimerSoundEnabled(getVal("nectar-timer-sound-enabled", "true") !== "false");
      setSettingsStopwatchEnabled((getVal("nectar-stopwatch-enabled") ?? getVal("nectar-calendar-enabled", "true")) !== "false");
      setSettingsDualClockEnabled(getVal("nectar-dual-clock-enabled", "false") === "true");
      setDualClockZone(getVal("nectar-dual-clock-zone") || DEFAULT_DUAL_CLOCK_ZONE);
      setDualClockLabel(getVal("nectar-dual-clock-label") || DEFAULT_DUAL_CLOCK_ZONE);
      setSettingsDateEnabled(getVal("nectar-notch-date-enabled", "false") === "true");
      setDateFormat(parseNotchDateFormat(getVal("nectar-notch-date-format")));
      setDatePosition(parseNotchDatePosition(getVal("nectar-notch-date-position")));
      setSettingsMusicModeEnabled(getVal("nectar-music-mode-enabled", "true") !== "false");
      setSettingsMusicCompactNotch(getVal("nectar-music-compact-notch", "true") !== "false");
      const viz = getVal("nectar-media-visualizer-enabled") ?? getVal("nectar-visualizer-enabled", "true");
      setSettingsVisualizerEnabled(viz !== "false");
      setSettingsAlbumArtEnabled(getVal("nectar-media-album-art-enabled", "true") !== "false");
      setSettingsAmbienceEnabled(getVal("nectar-media-ambience-enabled", "true") !== "false");
      setSettingsCompactGlowEnabled(getVal("nectar-media-compact-glow-enabled", "true") !== "false");
      setSettingsArtworkTheme(getVal("nectar-media-artwork-theme", "false") === "true");
      setSettingsCornersEnabled(getVal("nectar-corners-enabled", "false") === "true");
      setTimeFormat24h(getVal("nectar-time-format-24h") === "true");
      setSettingsLegacyMode(getVal("nectar-legacy-mode") === "true");
      setReversePanelScroll(getVal("nectar-notch-scroll-direction") === "up");
      const scrollVolume = getVal("nectar-notch-scroll-volume") === "true";
      localStorage.setItem("nectar-notch-scroll-volume", String(scrollVolume));
      setSettingsScrollVolume(scrollVolume);

      const thresholdStr = getVal("nectar-low-battery-threshold", "20");
      if (thresholdStr) setLowBatteryThreshold(parseInt(thresholdStr as string));

      refreshNotchMode();
      refreshDockMode();

      if (windowLabel === 'main') {
        const firstRun = localStorage.getItem("nectar-first-run") === null;
        if (firstRun) {
          invoke<boolean>("get_autostart").then(enabled => {
            if (!enabled) invoke("set_autostart", { enabled: true }).catch(() => { });
          }).catch(() => { });
          localStorage.setItem("nectar-first-run", "done");
        }
        const rawDockMode = getVal("nectar-dock-mode", "smart") as string;
        const dockMode = rawDockMode === "auto-hide" ? "smart" : rawDockMode;
        const syncWindows = async () => {
          const dockEnabled = getVal("nectar-dock-enabled", "true") === "true";
          const resolvedNotchMode = await invoke<string>('get_notch_mode_for_window').catch(() => "fixed");
          await Promise.all([
            dockEnabled ? invoke("init_dock", { mode: dockMode }) : Promise.resolve(),
            invoke("change_notch_mode", { mode: resolvedNotchMode }),
          ]);
          await invoke("sync_appbar");
        };

        const dockEnabled = getVal("nectar-dock-enabled", "true") === "true";
        const runDockInit = () => {
          // 1. Snappy initial sync
          setTimeout(syncWindows, 400);
          // 2. Safety-net dock retry
          if (dockEnabled) {
            setTimeout(() => invoke("init_dock", { mode: dockMode }).catch(() => {}), 1500);
          }
          // 3. Layout corrections
          setTimeout(() => invoke("sync_appbar"), 1000);
          setTimeout(() => invoke("sync_appbar"), 2500);
          setTimeout(() => invoke("sync_appbar"), 5000);
        };

        const runDockInitAfterSplash = () => {
          let dockStarted = false;
          const unlistenDock = listen("splash-done", () => {
            if (dockStarted) return;
            dockStarted = true;
            runDockInit();
            unlistenDock.then(fn => fn());
          });
          void invoke<boolean>("is_splash_finished").then(finished => {
            if (!finished || dockStarted) return;
            dockStarted = true;
            runDockInit();
            unlistenDock.then(fn => fn());
          }).catch(() => {});
          setTimeout(() => {
            if (dockStarted) return;
            dockStarted = true;
            runDockInit();
            unlistenDock.then(fn => fn());
          }, 6000);
        };

        runDockInitAfterSplash();
      }

      const scaleVal = getVal("nectar-scale");
      if (scaleVal !== null) setScale(parseFloat(scaleVal));

      setNetWidgetMode(getVal("nectar-net-widget-mode") === "status" ? "status" : "speed");

      const widgetsVal = getVal("nectar-status-widgets");
      if (widgetsVal) {
        try {
          const parsed = JSON.parse(widgetsVal);
          if (parsed && Array.isArray(parsed.left) && Array.isArray(parsed.right)) {
            setStatusWidgets({ ...parsed, left: parsed.left.slice(0, 2), right: parsed.right.slice(0, 2) });
          }
        } catch {}
      }
    }).catch(console.error);
  }, [windowLabel]); // eslint-disable-line react-hooks/exhaustive-deps

  useEffect(() => {
    // Disable context menu globally
    const preventContext = (e: MouseEvent) => e.preventDefault();
    document.addEventListener('contextmenu', preventContext);

    const unlistenVisibility = listen<boolean>("visibility-change", (event) => {
      setIsVisible(event.payload);
    });

    // Only this notch's events, the other monitor's notch shouldn't react.
    const thisWindow = getCurrentWebviewWindow();

    const unlistenNotchOverlap = thisWindow.listen<boolean>("notch-overlap", (event) => {
      setIsOverlapped(event.payload);
    });

    const unlistenNotchEdgeHover = thisWindow.listen<boolean>("notch-edge-hover", (event) => {
      setIsEdgeHovered(event.payload);
    });

    const unlistenHotkey = listen("notch-hotkey-toggle", () => {
      setHotkeyHidden(prev => !prev);
      setIsEdgeHovered(false);
      setIsNotchHovered(false);
    });

    const unlistenWinSearch = listen("win-key-search-toggle", () => {
      setHotkeyHidden(false);
      setIsHovered(true);
      setNectarMode((cur) => {
        const next = cur === "search" ? "status" : "search";
        if (next === "search") {
          invoke("set_window_keyboard_focus", { focused: true }).catch(() => {});
        }
        return next;
      });
    });

    const unlistenOpenNotifs = listen("open-notification-center", () => {
      setHotkeyHidden(false);
      setIsHovered(true);
      setNectarMode((cur) => (cur === "notifications" ? "status" : "notifications"));
    });

    const unlistenOpenHardware = listen("open-hardware-monitor", () => {
      setHotkeyHidden(false);
      setIsHovered(true);
      setNectarMode((cur) => (cur === "hardware" ? "status" : "hardware"));
    });

    const unlistenNotchFullscreen = thisWindow.listen<boolean>("notch-fullscreen", (event) => {
      setIsFullscreen(event.payload);
      if (event.payload) {
        setIsEdgeHovered(false);
        setIsNotchHovered(false);
      }
    });

    const unlistenSettingsReset = listen("settings-reset", () => {
      localStorage.clear();
      window.location.reload();
    });

    let cancelled = false;
    Promise.all([
      unlistenVisibility,
      unlistenNotchOverlap,
      unlistenNotchFullscreen,
    ]).then(() => {
      if (!cancelled) {
        invoke("sync_visibility_state").catch(() => {});
      }
    });

    return () => {
      cancelled = true;
      unlistenVisibility.then(f => f());
      unlistenNotchOverlap.then(f => f());
      unlistenNotchEdgeHover.then(f => f());
      unlistenNotchFullscreen.then(f => f());
      unlistenHotkey.then(f => f());
      unlistenWinSearch.then(f => f());
      unlistenOpenNotifs.then(f => f());
      unlistenOpenHardware.then(f => f());
      unlistenSettingsReset.then(f => f());
      document.removeEventListener('contextmenu', preventContext);
    };
  }, [windowLabel]);

  // Settings sync — consolidated dispatch for all settings events
  useSettingsSync(
    {
      "nectar-weather-enabled": setSettingsWeatherEnabled,
      "nectar-calendar-enabled": setSettingsCalendarEnabled,
      "nectar-timer-enabled": setSettingsTimerEnabled,
      "nectar-timer-sound-enabled": setSettingsTimerSoundEnabled,
      "nectar-notch-timer-progress": setSettingsTimerProgressEnabled,
      "nectar-stopwatch-enabled": setSettingsStopwatchEnabled,
      "nectar-dual-clock-enabled": setSettingsDualClockEnabled,
      "nectar-dual-clock-zone": (value) => setDualClockZone(String(value)),
      "nectar-dual-clock-label": (value) => setDualClockLabel(String(value)),
      "nectar-notch-date-enabled": (value) => setSettingsDateEnabled(value === true || value === "true"),
      "nectar-notch-date-format": (value) => setDateFormat(parseNotchDateFormat(value)),
      "nectar-notch-date-position": (value) => setDatePosition(parseNotchDatePosition(value)),
      "nectar-music-mode-enabled": setSettingsMusicModeEnabled,
      "nectar-music-compact-notch": setSettingsMusicCompactNotch,
      "nectar-notch-scroll-volume": setSettingsScrollVolume,
      "nectar-notch-scroll-direction": (v) => setReversePanelScroll(v === "up"),
      "nectar-shelf-persist": setSettingsShelfPersist,
      "nectar-notch-remember-mode": setSettingsRememberMode,
      "nectar-panel-control-center-enabled": (v) => setPanelControlCenter(v !== false && v !== "false"),
      "nectar-panel-shelf-enabled": (v) => setPanelShelf(v !== false && v !== "false"),
      "nectar-clipboard-enabled": (v) => setPanelClipboard(v === true || v === "true"),
      "nectar-clipboard-persist": (v) => setClipboardPersist(v === true || v === "true"),
      "nectar-int-bluebubbles-enabled": (v) => setIntBlueBubbles(v === true || v === "true"),
      "nectar-int-bluebubbles-url": (v) => setIntBlueBubblesUrl(String(v ?? "")),
      "nectar-int-signalrgb-enabled": (v) => setIntSignalRgb(v === true || v === "true"),
      "nectar-int-signalrgb-url": (v) => setIntSignalRgbUrl(String(v ?? "http://127.0.0.1:16038")),
      "nectar-int-search-enabled": (v) => setIntSearch(v === true || v === "true"),
      "nectar-adaptive-gaming-enabled": (v) => setAdaptiveGaming(v !== false && v !== "false"),
      "nectar-perf-profile": (v) => {
        const next = v === "eco" || v === "turbo" ? v : "balanced";
        setPerfProfile(next);
        document.documentElement.setAttribute("data-perf-profile", next);
      },
      "nectar-int-win-notif-enabled": (v) => setIntWinNotif(v === true || v === "true"),
      "nectar-int-gmail-enabled": (v) => setIntGmail(v === true || v === "true"),
      "nectar-int-gmail-interval": (v) => setGmailInterval(gmailPollIntervalMs(v)),
      "nectar-int-fancontrol-enabled": (v) => setIntFanControl(v === true || v === "true"),
      "nectar-fc-exe-path": (v) => setFanControlExe(String(v ?? "")),
      "nectar-int-hardware-enabled": (v) => setIntHardware(v === true || v === "true"),
      "nectar-panel-status-enabled": (v) => setPanelStatus(v !== false && v !== "false"),
      "nectar-panel-order": (v) => setPanelOrder(parsePanelOrder(v === null ? null : String(v))),
      "nectar-cc-layout": (v) => setCcLayout(parseCcLayout(v === null ? null : String(v))),
      "nectar-media-visualizer-enabled": setSettingsVisualizerEnabled,
      "nectar-visualizer-enabled": setSettingsVisualizerEnabled,
      "nectar-media-album-art-enabled": setSettingsAlbumArtEnabled,
      "nectar-media-ambience-enabled": setSettingsAmbienceEnabled,
      "nectar-media-compact-glow-enabled": setSettingsCompactGlowEnabled,
      "nectar-media-artwork-theme": setSettingsArtworkTheme,
      "nectar-media-layout": setMediaLayout,
      "nectar-corners-enabled": setSettingsCornersEnabled,
      "nectar-scale": setScale,
      "nectar-low-battery-threshold": setLowBatteryThreshold,
      "nectar-dock-enabled": setDockEnabled,
      "nectar-notch-enabled": (v) => setNotchEnabled(String(v) !== "false"),
      "nectar-dock-mode": refreshDockMode,
      "nectar-dock-mode-by-monitor": refreshDockMode,
      "nectar-dock-monitor-mode": refreshDockMode,
      "nectar-dock-monitor-id": refreshDockMode,
      "nectar-notch-mode": refreshNotchMode,
      "nectar-notch-mode-by-monitor": refreshNotchMode,
      "nectar-notch-monitor-mode": refreshNotchMode,
      "nectar-notch-monitor-id": refreshNotchMode,
      "nectar-net-widget-mode": (value) => setNetWidgetMode(value === "status" ? "status" : "speed"),
      "nectar-metrics-interval": (value) => {
        const n = Number(value);
        if (Number.isFinite(n) && n >= 1500 && n <= 10000) setMetricsIntervalMs(n);
      },
      "nectar-metrics-warn-threshold": (value) => {
        const n = Number(value);
        if (Number.isFinite(n) && n >= 50 && n <= 95) setMetricsWarnThreshold(n);
      },
      "nectar-metrics-bars": (value) => setMetricsShowBars(String(value) !== "false"),
      "nectar-status-widgets": (value) => {
        try {
          const parsed = JSON.parse(value);
          if (parsed && Array.isArray(parsed.left) && Array.isArray(parsed.right)) {
            setStatusWidgets({ ...parsed, left: parsed.left.slice(0, 2), right: parsed.right.slice(0, 2) });
          }
        } catch {}
      },
      "nectar-show-update-indicator": (value) => setShowUpdateIndicator(String(value) === "true"),
      "nectar-time-format-24h": setTimeFormat24h,
      "nectar-legacy-mode": setSettingsLegacyMode,
    },
    [windowLabel]
  );

  // Side effects: dock-enabled (skip first render — startup code handles initial state)
  useEffect(() => {
    if (windowLabel !== 'main') return;
    if (dockEnabledInitial.current) { dockEnabledInitial.current = false; return; }
    if (dockEnabled) {
      invoke("init_dock", { mode: localStorage.getItem("nectar-dock-mode") || "smart" });
    } else {
      invoke("toggle_dock", { enable: false });
    }
    setTimeout(() => invoke("sync_appbar"), 200);
  }, [dockEnabled, windowLabel]);

  // Side effects: dock-mode (skip first render)
  useEffect(() => {
    if (windowLabel !== 'main') return;
    if (dockModeInitial.current) { dockModeInitial.current = false; return; }
    invoke("change_dock_mode", { mode: dockMode });
    setTimeout(() => invoke("sync_appbar"), 200);
  }, [dockMode, windowLabel]);

  // Side effects: notch-mode (skip first render)
  useEffect(() => {
    if (windowLabel !== 'main') return;
    if (notchModeInitial.current) { notchModeInitial.current = false; return; }
    invoke("change_notch_mode", { mode: notchMode });
  }, [notchMode, windowLabel]);

  const [tourStep, setTourStep] = useState(0);
  const tourAutoStartedRef = useRef(false);

  const nectarModeRef = useRef(nectarMode);
  nectarModeRef.current = nectarMode;
  const tourLiveRef = useRef({ volume: 0.5, brightness: 50, wifi: false, bluetooth: true, notchMode: 'smart', dockMode: 'smart' });
  tourLiveRef.current = { volume, brightness: currentBrightness, wifi: wifiEnabled, bluetooth: bluetoothEnabled, notchMode, dockMode };
  const tourSnapshotRef = useRef<{ mode: 'music' | 'calendar' | 'command-center' | 'status'; volume: number; brightness: number; wifi: boolean; bluetooth: boolean; notchMode: string; dockMode: string } | null>(null);
  const [tourDone, setTourDone] = useState<Set<string>>(() => new Set());
  const tourCountsRef = useRef<Record<string, number>>({});
  const tourStepRef = useRef(0);
  tourStepRef.current = tourStep;
  const tourActiveRef = useRef(false);
  tourActiveRef.current = tourActive;

  const tourSignal = useCallback((kind: string) => {
    if (!tourActiveRef.current) return;
    const def = TOUR_STEPS[tourStepRef.current];
    if (!def || def.signal !== kind) return;
    tourCountsRef.current[kind] = (tourCountsRef.current[kind] ?? 0) + 1;
    if (tourCountsRef.current[kind] >= (def.need ?? 1)) {
      setTourDone((prev) => (prev.has(def.key) ? prev : new Set(prev).add(def.key)));
    }
  }, []);
  const tourSignalRef = useRef(tourSignal);
  tourSignalRef.current = tourSignal;

  const startTour = useCallback(() => {
    const current = nectarModeRef.current;
    const live = tourLiveRef.current;
    tourSnapshotRef.current = {
      mode: current === 'music' || current === 'calendar' || current === 'command-center' ? current : 'status',
      ...live,
    };
    tourCountsRef.current = {};
    setTourDone(new Set());
    setTourStep(0);
    setIsHovered(true);
    setNectarMode('status');
    setTourActive(true);
  }, []);

  const closeTour = useCallback(() => {
    const snap = tourSnapshotRef.current;
    tourSnapshotRef.current = null;
    if (snap) {
      const live = tourLiveRef.current;
      if (Math.abs(live.volume - snap.volume) > 0.001) {
        setVolume(snap.volume);
        invoke("set_volume", { volume: snap.volume }).catch(() => {});
      }
      if (Math.abs(live.brightness - snap.brightness) > 0.5) {
        setCurrentBrightness(snap.brightness);
        invoke("set_brightness", { brightness: snap.brightness }).catch(() => {});
      }
      if (live.wifi !== snap.wifi) invoke("set_wifi_state", { enabled: snap.wifi }).catch(() => {});
      if (live.bluetooth !== snap.bluetooth) {
        setBluetoothEnabled(snap.bluetooth);
        invoke("set_bluetooth_state", { enabled: snap.bluetooth }).catch(() => {});
      }
      if (live.notchMode !== snap.notchMode) {
        setNotchMode(snap.notchMode);
        invoke("set_notch_mode_for_window", { mode: snap.notchMode })
          .then(() => invoke("change_notch_mode", { mode: snap.notchMode }))
          .catch(() => {});
      }
      if (live.dockMode !== snap.dockMode) {
        setDockMode(snap.dockMode);
        localStorage.setItem("nectar-dock-mode", snap.dockMode);
        invoke("save_setting", { key: "nectar-dock-mode", value: snap.dockMode }).catch(() => {});
        invoke("change_dock_mode", { mode: snap.dockMode }).catch(() => {});
      }
    }
    setNectarMode(snap?.mode ?? 'status');
    setCcView('main');
    setTourActive(false);
    localStorage.setItem("nectar-tour-seen", "1");
    invoke("save_setting", { key: "nectar-tour-seen", value: "1" }).catch(console.error);
  }, []);

  useEffect(() => {
    if (windowLabel !== 'main' || settingsLegacyMode || !isReady || !isExpanded || tourAutoStartedRef.current) return;
    tourAutoStartedRef.current = true;
    if (localStorage.getItem("nectar-tour-seen") === "1") return;
    const timer = setTimeout(startTour, 1500);
    return () => clearTimeout(timer);
  }, [windowLabel, settingsLegacyMode, isReady, isExpanded, startTour]);

  useEffect(() => {
    if (ccView !== 'main') tourSignalRef.current('cc');
  }, [ccView]);

  useEffect(() => {
    if (tourActive && windowLabel === 'main' && TOUR_STEPS[tourStep].key === 'controlCenter') setNectarMode('command-center');
  }, [tourActive, tourStep, windowLabel]);

  useEffect(() => {
    if (!tourActive || windowLabel !== 'main') return;
    const win = getCurrentWebviewWindow();
    let original: number | null = null;
    let cancelled = false;
    (async () => {
      const [size, factor] = await Promise.all([win.innerSize(), win.scaleFactor()]);
      if (cancelled) return;
      original = size.height / factor;
      await invoke("set_window_height", { height: Math.max(original, 720) });
    })().catch(() => {});
    return () => {
      cancelled = true;
      if (original !== null) invoke("set_window_height", { height: original }).catch(() => {});
    };
  }, [tourActive, windowLabel]);

  useEffect(() => {
    if (windowLabel !== 'main') return;
    const unlisten = listen("shelf-drag-enter", () => tourSignalRef.current('shelf'));
    const unlistenDock = listen("tour-dock-action", () => tourSignalRef.current('dock'));
    return () => { unlisten.then(f => f()); unlistenDock.then(f => f()); };
  }, [windowLabel]);

  useEffect(() => {
    if (windowLabel !== 'main') return;
    const unlisten = listen("start-tour", startTour);
    return () => { unlisten.then(f => f()); };
  }, [windowLabel, startTour]);

  useEffect(() => {
    if (ccView !== 'main' && (!isHovered || nectarMode !== 'command-center')) setCcView('main');
  }, [ccView, isHovered, nectarMode]);
  const caldav = useCaldav();

  // Window height is now kept constant to prevent rendering layout lag and sharp corners

  const wheelAccumRef = useRef(0);
  const wheelIdleTimeoutRef = useRef<ReturnType<typeof setTimeout> | null>(null);
  const WHEEL_STEP_THRESHOLD = 60;
  const WHEEL_IDLE_RESET_MS = 180;

  // Music shifts position based on playing state:
  // Playing: command-center → music → status → calendar (active, near command-center)
  // Paused:  command-center → status → music → calendar (secondary, after status)
  const availableNotchModes = () => {
    const musicBeforeStatus = isPlaying && mediaInfo.has_media && settingsMusicModeEnabled;
    const modes: ('command-center' | 'status' | 'music' | 'calendar' | 'shelf' | 'clipboard' | 'search' | 'notifications' | 'hardware' | 'integrations' | 'drop')[] = panelOrder
      ? [...panelOrder]
      : musicBeforeStatus
        ? ['command-center', 'music', 'status', 'calendar', 'shelf', 'clipboard', 'search', 'notifications', 'hardware', 'integrations', 'drop']
        : ['command-center', 'status', 'music', 'calendar', 'shelf', 'clipboard', 'search', 'notifications', 'hardware', 'integrations', 'drop'];
    const noStatusWidgets = !panelStatus || statusWidgets.left.length + statusWidgets.right.length === 0;
    const anyIntegration = intBlueBubbles || intSignalRgb || intWinNotif || intGmail;
    const notifPanelActive = intWinNotif || intBlueBubbles || intGmail;
    return modes.filter(m => {
      if (m === 'status' && noStatusWidgets && nectarMode !== 'status') return false;
      if (m === 'music' && (!settingsMusicModeEnabled || !mediaInfo.has_media)) return false;
      if (m === 'calendar' && !productivityEnabled) return false;
      if (m === 'shelf' && (!isNotchWindow || settingsLegacyMode || !panelShelf)) return false;
      if (m === 'clipboard' && (!isNotchWindow || settingsLegacyMode || !panelClipboard)) return false;
      if (m === 'search' && (!isNotchWindow || settingsLegacyMode || !intSearch)) return false;
      if (m === 'notifications' && (!isNotchWindow || settingsLegacyMode || !notifPanelActive)) return false;
      if (m === 'hardware' && (!isNotchWindow || settingsLegacyMode || !intHardware)) return false;
      if (m === 'integrations' && (!isNotchWindow || settingsLegacyMode || !anyIntegration)) return false;
      if (m === 'drop' && (!isNotchWindow || settingsLegacyMode)) return false;
      if (m === 'command-center' && !panelControlCenter) return false;
      return true;
    });
  };

  const handleWheel = (e: React.WheelEvent) => {
    // Visible tabs are the primary navigation; retain wheel cycling only in legacy mode.
    if (isNotchWindow && !settingsLegacyMode && !tourActive) return;
    const target = e.target as HTMLElement;
    const scroller = target.closest('.cal-scroll, .cv-list, .clip-list, .ni-chat-list, .nc-groups') as HTMLElement | null;
    if (scroller && scroller.scrollHeight > scroller.clientHeight + 1) return;

    if (!isHovered) return;

    // Use absolute values to detect horizontal swipe gestures on trackpad
    const delta = Math.abs(e.deltaX) > Math.abs(e.deltaY) ? e.deltaX : e.deltaY;
    if (Math.abs(delta) < 2) return; // Ignore near-zero noise

    wheelAccumRef.current += delta;
    if (wheelIdleTimeoutRef.current) clearTimeout(wheelIdleTimeoutRef.current);
    wheelIdleTimeoutRef.current = setTimeout(() => { wheelAccumRef.current = 0; }, WHEEL_IDLE_RESET_MS);

    if (Math.abs(wheelAccumRef.current) < WHEEL_STEP_THRESHOLD) return;
    const direction = (wheelAccumRef.current > 0 ? 1 : -1) * (reversePanelScroll ? -1 : 1);
    wheelAccumRef.current = 0;

    const availableModes = availableNotchModes();

    if (nectarMode === 'agent') { if (availableModes[0]) setNectarMode(availableModes[0]); return; }
    const currentIndex = availableModes.indexOf(nectarMode);
    if (currentIndex === -1) return;

    const nextIndex = (currentIndex + direction + availableModes.length) % availableModes.length;
    const nextMode = availableModes[nextIndex];
    manualMusicRef.current = nextMode === 'music';
    setNectarMode(nextMode);
    tourSignal('panel');
  };



  // Timer state
  const [timerSeconds, setTimerSeconds] = useState(0);
  const [timerTotalSeconds, setTimerTotalSeconds] = useState(0);
  const [isTimerRunning, setIsTimerRunning] = useState(false);
  const [isCompactTimerVisible, setIsCompactTimerVisible] = useState(false);
  const [isTimerFinished, setIsTimerFinished] = useState(false);
  const timerIntervalRef = useRef<any>(null);

  const formatTimerTime = (totalSeconds: number) => {
    const mins = Math.floor(Math.abs(totalSeconds) / 60);
    const secs = Math.abs(totalSeconds) % 60;
    return `${mins}:${secs.toString().padStart(2, '0')}`;
  };

  const startTimerSeconds = (seconds: number) => {
    // Unlock audio on this click so the chime can play later.
    getTimerChimeCtx();
    setTimerTotalSeconds(seconds);
    setTimerSeconds(seconds);
    setIsTimerRunning(true);
    setIsTimerFinished(false);
  };

  const toggleTimer = () => {
    if (!isTimerRunning) {
      getTimerChimeCtx();
      if (timerTotalSeconds === 0 && timerSeconds > 0) {
        setTimerTotalSeconds(timerSeconds);
      }
    } else {
      suspendTimerChimeCtx();
    }
    setIsTimerRunning(!isTimerRunning);
  };
  const resetTimer = () => {
    suspendTimerChimeCtx();
    setIsTimerRunning(false);
    setTimerSeconds(0);
    setTimerTotalSeconds(0);
    setIsTimerFinished(false);
  };

  useEffect(() => () => {
    closeTimerChimeCtx();
  }, []);

  const timerProgressRatio = timerTotalSeconds > 0
    ? Math.min(1, Math.max(0, (timerTotalSeconds - timerSeconds) / timerTotalSeconds))
    : (isTimerFinished ? 1 : 0);
  const timerProgressPercent = Math.round(timerProgressRatio * 1000) / 10;
  const showTimerProgressBar = settingsTimerProgressEnabled && settingsTimerEnabled && (
    (timerTotalSeconds > 0 && (isTimerRunning || timerSeconds > 0)) || isTimerFinished
  );

  const stopwatch = useStopwatch();

  useEffect(() => {
    if (!settingsTimerEnabled) resetTimer();
  }, [settingsTimerEnabled]);

  useEffect(() => {
    if (!settingsStopwatchEnabled) stopwatch.reset();
  }, [settingsStopwatchEnabled]);

  useEffect(() => {
    if (isTimerRunning && timerSeconds > 0) {
      timerIntervalRef.current = setInterval(() => {
        setTimerSeconds(s => s - 1);
      }, 1000);
    } else if (isTimerRunning && timerSeconds === 0) {
      setIsTimerRunning(false);
      setIsTimerFinished(true);
    }
    return () => {
      if (timerIntervalRef.current) clearInterval(timerIntervalRef.current);
    };
  }, [isTimerRunning, timerSeconds === 0]);

  // On finish: chime, and peek the notch.
  const prevTimerFinishedRef = useRef(false);
  useEffect(() => {
    if (isTimerFinished && !prevTimerFinishedRef.current) {
      if (settingsTimerSoundEnabled) playTimerChime();
      if (notchMode === 'peek') triggerEventPeek(6000);
    }
    prevTimerFinishedRef.current = isTimerFinished;
  }, [isTimerFinished, settingsTimerSoundEnabled, notchMode, triggerEventPeek]);

  useEffect(() => {
    if (!isTimerFinished) return;
    const dismiss = setTimeout(resetTimer, 6000);
    return () => clearTimeout(dismiss);
  }, [isTimerFinished]);

  const lastTrackRef = useRef<string | null>(null);
  const lastPlayingRef = useRef<boolean>(false);
  const manualMusicRef = useRef<boolean>(false);

  // Auto-switch to music mode only when a *new* track starts while playing,
  // or when playback transitions from paused to playing.
  useEffect(() => {
    const isNewTrackWhilePlaying = mediaInfo.title !== lastTrackRef.current && isPlaying;
    const justStartedPlaying = isPlaying && !lastPlayingRef.current;

    // Peek notch on media events (play start or track change)
    if (notchMode === 'peek' && (isNewTrackWhilePlaying || justStartedPlaying)) {
      triggerEventPeek(3000);
    }

    if (settingsMusicModeEnabled && settingsMusicCompactNotch && mediaInfo.has_media && isPlaying
        && nectarMode === 'status' && !isHovered && (isNewTrackWhilePlaying || justStartedPlaying)) {
      manualMusicRef.current = false;
      setNectarMode('music');
    }

    lastTrackRef.current = mediaInfo.title;
    lastPlayingRef.current = isPlaying;
  }, [mediaInfo.has_media, isPlaying, mediaInfo.title, settingsMusicModeEnabled, settingsMusicCompactNotch, isHovered, nectarMode, notchMode, triggerEventPeek]);

  // Auto-switch back from music if music stops for 5 seconds
  // Skip if user manually scrolled to music mode
  useEffect(() => {
    let timer: any;
    if (!isPlaying && nectarMode === 'music' && !manualMusicRef.current) {
      timer = setTimeout(() => {
        setNectarMode('status');
      }, 5000);
    }
    return () => clearTimeout(timer);
  }, [isPlaying, nectarMode]);

  useEffect(() => {
    if (!productivityEnabled && nectarMode === 'calendar') {
      setNectarMode('status');
    }
  }, [productivityEnabled, nectarMode]);

  useEffect(() => {
    if (!settingsMusicModeEnabled && nectarMode === 'music') {
      setNectarMode('status');
    }
  }, [settingsMusicModeEnabled, nectarMode]);

  useEffect(() => {
    if (!settingsMusicCompactNotch && nectarMode === 'music' && !isHovered) {
      setNectarMode('status');
    }
  }, [settingsMusicCompactNotch, nectarMode, isHovered]);

  useEffect(() => {
    if (settingsMusicModeEnabled && settingsMusicCompactNotch && mediaInfo.has_media && isPlaying && nectarMode === 'status' && !isHovered) {
      setNectarMode('music');
    }
  }, [settingsMusicModeEnabled, settingsMusicCompactNotch, mediaInfo.has_media, isPlaying, nectarMode, isHovered]);

  // Date beside the time: minute aligned, refreshed immediately on visibility resume.
  useEffect(() => {
    if (!settingsDateEnabled) { setDateText(""); return; }
    return scheduleMinuteAligned(() => setDateText(formatNotchDate(new Date(), dateFormat)));
  }, [settingsDateEnabled, dateFormat]);

  // Update time
  useEffect(() => {
    const updateTime = () => {
      const now = new Date();
      if (settingsDualClockEnabled) {
        setTime(
          now.toLocaleTimeString([], {
            hour: "2-digit",
            minute: "2-digit",
            hour12: !timeFormat24h,
          })
        );
        setDualTime(formatZoneTime(now, dualClockZone, !timeFormat24h));
        setDualDayShift(zoneDayShift(now, dualClockZone));
      }
    };

    const stopClock = settingsDualClockEnabled ? scheduleMinuteAligned(updateTime) : () => {};

    // Toggle compact timer view every 5 seconds if running
    let stopTimerToggle: (() => void) | undefined;
    if ((isTimerRunning || stopwatch.running) && nectarMode !== 'calendar') {
      stopTimerToggle = setGuardedInterval(() => {
        setIsCompactTimerVisible(prev => !prev);
      }, 5000);
    } else {
      setIsCompactTimerVisible(false);
    }

    return () => {
      stopClock();
      stopTimerToggle?.();
    };
  }, [isTimerRunning, stopwatch.running, nectarMode, timeFormat24h, settingsDualClockEnabled, dualClockZone]);

  // Battery API
  useEffect(() => {
    let cancelled = false;
    let battery: any = null;
    let updateBattery: (() => void) | null = null;

    const initBattery = async () => {
      try {
        if (import.meta.env.DEV) {
          const saved = (await loadSettings().catch(() => ({}))) as Record<string, unknown>;
          if (cancelled) return;
          const fake = String(saved["nectar-debug-battery"] ?? "");
          if (fake) {
            const [level, charging] = fake.split(",");
            (window as any).__nectarFakeBattery = true;
            setBatteryLevel(Number(level) || 0);
            setIsCharging(charging === "true");
            setHasBattery(true);
            return;
          }
        }
        const resolvedBattery = await (navigator as any).getBattery();
        if (cancelled) return;

        battery = resolvedBattery;
        updateBattery = () => {
          if (cancelled || !battery) return;
          setBatteryLevel(Math.round(battery.level * 100));
          setIsCharging(battery.charging);
          const seconds = battery.charging ? battery.chargingTime : battery.dischargingTime;
          setBatterySecondsLeft(Number.isFinite(seconds) ? seconds : null);
        };

        updateBattery();

        battery.addEventListener("levelchange", updateBattery);
        battery.addEventListener("chargingchange", updateBattery);
        battery.addEventListener("chargingtimechange", updateBattery);
        battery.addEventListener("dischargingtimechange", updateBattery);
      } catch (e) {
        // Battery API not supported
      }
    };

    initBattery();

    return () => {
      cancelled = true;
      if (battery && updateBattery) {
        battery.removeEventListener("levelchange", updateBattery);
        battery.removeEventListener("chargingchange", updateBattery);
        battery.removeEventListener("chargingtimechange", updateBattery);
        battery.removeEventListener("dischargingtimechange", updateBattery);
      }
    };
  }, []);

  // Listen for Volume Changes
  useEffect(() => {
    const unlisten = listen<{ volume: number; is_muted: boolean }>("volume-change", (event) => {
      setVolume(event.payload.volume);
      setIsMuted(event.payload.is_muted);
    });
    return () => { unlisten.then(fn => fn()); };
  }, []);

  // Wi-Fi has three states (off, on, connected) and the radio state can't tell them apart.
  // Returns false so startup can retry.
  const refreshWifiStatus = useCallback(async (): Promise<boolean> => {
    invoke<{ present: boolean; connected: boolean; name: string }>("get_lan_status").then(setLanStatus).catch(() => {});
    try {
      setWifiStatus(await invoke<WifiStatus>("get_wifi_status"));
      return true;
    } catch {
      return false;
    }
  }, []);

  // Seed the Wi-Fi pill. The first call can fail while the WLAN service is starting, so retry.
  useEffect(() => {
    let cancelled = false;
    let retryTimer: ReturnType<typeof setTimeout> | undefined;
    const initializeWifiStatus = async (attempt: number) => {
      const loaded = await refreshWifiStatus();
      if (!loaded && !cancelled && attempt < 3) {
        retryTimer = setTimeout(() => void initializeWifiStatus(attempt + 1), (attempt + 1) * 1000);
      }
    };
    void initializeWifiStatus(0);
    return () => {
      cancelled = true;
      if (retryTimer) clearTimeout(retryTimer);
    };
  }, [refreshWifiStatus]);

  // Keep Wi-Fi fresh while the command center is open (keyboard toggle, Windows quick settings).
  useEffect(() => {
    if (nectarMode !== 'command-center') return;
    return setGuardedInterval(refreshWifiStatus, 5000, { immediate: true });
  }, [nectarMode, refreshWifiStatus]);

  // Load bluetooth/volume/brightness state on mount
  useEffect(() => {
    invoke<boolean>("get_bluetooth_state").then(setBluetoothEnabled).catch(() => { });
    invoke<boolean>("get_battery_saver_state").then(setBatterySaverEnabled).catch(() => { });
    invoke<boolean>("has_battery").then((present) => {
      if ((window as any).__nectarFakeBattery) return;
      setHasBattery(present);
      localStorage.setItem("nectar-has-battery", String(present));
    }).catch(() => { });
    invoke<{ volume: number; is_muted: boolean }>("get_volume_state")
      .then((state) => { setVolume(state.volume); setIsMuted(state.is_muted); })
      .catch(() => { });
    invoke<number>("get_brightness").then(setCurrentBrightness).catch(() => { });
  }, []);

  // Poll battery saver state every 15s, paused during fullscreen gaming or when hidden.
  useEffect(() => {
    if (gamingPaused) return;
    return setGuardedInterval(
      () => invoke<boolean>("get_battery_saver_state").then(setBatterySaverEnabled).catch(() => { }),
      15000,
    );
  }, [gamingPaused]);

  const gmail = useGmailInbox(isNotchWindow && intGmail, gamingPaused, gmailInterval);
  const gmailItems = intGmail ? gmailNotificationItems(gmail.messages, gmail.dismissed) : [];

  // Toggle .gaming-mode class on <html> during fullscreen gaming to cut compositor overhead.
  useEffect(() => {
    document.documentElement.classList.toggle("gaming-mode", gamingPaused);
    return () => document.documentElement.classList.remove("gaming-mode");
  }, [gamingPaused]);

  // Real-time BlueBubbles Socket.IO stream (opt-in, paused during fullscreen gaming, zero auto-read).
  useEffect(() => {
    const ownsStream = windowLabel === "main";
    if (!isNotchWindow || !intBlueBubbles || !intBlueBubblesUrl.trim()) {
      setBbStreamStatus("disconnected");
      setBbLiveMessages([]);
      return;
    }
    let active = true;
    const unlistenMsg = listen<BlueBubblesNotification>("bluebubbles-new-message", (ev) => {
      if (!active || !ev.payload?.guid) return;
      setBbLiveMessages((prev) => [ev.payload, ...prev.filter((m) => m.guid !== ev.payload.guid)].slice(0, 8));
    });
    const unlistenSt = listen<string>("bluebubbles-stream-status", (ev) => {
      if (active && typeof ev.payload === "string") setBbStreamStatus(ev.payload);
    });
    if (ownsStream && !gamingPaused) {
      setBbStreamStatus("connecting");
      void Promise.all([unlistenMsg, unlistenSt])
        .then(() => active && invoke("bluebubbles_stream_start", { serverUrl: intBlueBubblesUrl }))
        .catch(() => { if (active) setBbStreamStatus("disconnected"); });
    } else if (ownsStream) {
      setBbStreamStatus("disconnected");
    }
    return () => {
      active = false;
      void unlistenMsg.then((u) => u()).catch(() => {});
      void unlistenSt.then((u) => u()).catch(() => {});
      if (ownsStream && !gamingPaused) void invoke("bluebubbles_stream_stop").catch(() => {});
    };
  }, [windowLabel, isNotchWindow, intBlueBubbles, intBlueBubblesUrl, gamingPaused]);

  // Opt-in permission-based Windows UserNotificationListener sync (paused in fullscreen gaming).
  useEffect(() => {
    const shouldRun = isNotchWindow && intWinNotif && !gamingPaused;
    if (!shouldRun) {
      invoke("set_native_notifications_enabled", { enabled: false }).catch(() => {});
      return;
    }
    let active = true;
    invoke<{ status: string }>("get_notification_access_status")
      .then((st) => {
        if (!active) return;
        setWinNotifAccess(st.status);
        if (st.status === "allowed") {
          invoke("set_native_notifications_enabled", { enabled: true }).catch(() => {});
        }
      })
      .catch(() => {});

    const unlistenSync = listen<{ id: string; native_id: number; app_name: string; app_id: string; title: string; body: string; timestamp_ms: number }[]>(
      "native-notifications-sync",
      (ev) => {
        if (!active || !Array.isArray(ev.payload)) return;
        setWinNotifications(
          ev.payload.slice(0, 20).map((n) => ({
            id: n.id,
            app_name: n.app_name,
            title: n.body ? `${n.title}: ${n.body}` : n.title,
            hwnd: n.native_id,
            timestamp_ms: n.timestamp_ms,
          }))
        );
      }
    );
    return () => {
      active = false;
      void unlistenSync.then((u) => u());
      invoke("set_native_notifications_enabled", { enabled: false }).catch(() => {});
    };
  }, [isNotchWindow, intWinNotif, gamingPaused]);

  // Keyboard shortcut (Ctrl+K or /) to open the Google Search panel when Notch is active.
  useEffect(() => {
    if (!intSearch || !isHovered) return;
    const onKey = (e: KeyboardEvent) => {
      const tag = (e.target as HTMLElement | null)?.tagName;
      if (tag === "INPUT" || tag === "TEXTAREA") return;
      if ((e.ctrlKey && e.key.toLowerCase() === "k") || (!e.ctrlKey && !e.altKey && !e.metaKey && e.key === "/")) {
        e.preventDefault();
        setNectarMode("search");
        invoke("set_window_keyboard_focus", { focused: true }).catch(() => {});
      }
    };
    window.addEventListener("keydown", onKey);
    return () => window.removeEventListener("keydown", onKey);
  }, [intSearch, isHovered]);

  const metricsActive = !gamingPaused && ["cpu", "ram", "disk", "net"].some(
    (id) => statusWidgets.left.includes(id) || statusWidgets.right.includes(id)
  );
  useEffect(() => {
    if (!metricsActive) return;
    interface SystemMetrics {
      cpu: number;
      ram: number;
      disk_free_gb: number;
      net_up: number;
      net_down: number;
    }

    const fetchMetrics = () =>
      invoke<SystemMetrics>("get_system_metrics").then((m) => {
        setCpuUsage(m.cpu);
        setRamUsage(m.ram);
        setDiskSpace(m.disk_free_gb);
        setNetUpSpeed(m.net_up);
        setNetDownSpeed(m.net_down);
      }).catch((e) => console.warn("metrics:", e));
    return setGuardedInterval(fetchMetrics, metricsIntervalMs, { immediate: true });
  }, [metricsActive, metricsIntervalMs]);

  const pingActive = !gamingPaused && (statusWidgets.left.includes("ping") || statusWidgets.right.includes("ping"));
  useEffect(() => {
    if (!pingActive) return;
    const measure = () => invoke<number | null>("get_ping_ms").then(setPingMs).catch(() => setPingMs(null));
    return setGuardedInterval(measure, 5000, { immediate: true });
  }, [pingActive]);

  // Listen for brightness changes
  useEffect(() => {
    const unlisten = listen<{ brightness: number }>("brightness-change", (event) => {
      setCurrentBrightness(event.payload.brightness);
    });
    return () => { unlisten.then(fn => fn()); };
  }, []);

  const [mediaSessions, setMediaSessions] = useState<MediaSession[]>([]);
  useEffect(() => {
    const unlisten = listen<typeof mediaSessions>("media-sessions", (event) => setMediaSessions(event.payload ?? []));
    return () => { unlisten.then(fn => fn()); };
  }, []);

  useEffect(() => {
    let clear: ReturnType<typeof setTimeout> | undefined;
    const unlisten = listen<AgentActivity | null>("agent-activity", (event) => {
      clearTimeout(clear);
      const next = event.payload;
      const key = next ? `${next.state}:${next.ask?.id ?? ""}` : "";
      if (windowLabelRef.current === 'main' && next && key !== lastAgentKey.current && (next.state === 'needs_input' || next.state === 'done' || next.state === 'error')) {
        playAgentSound(next.state);
      }
      lastAgentKey.current = key;
      setAgentActivity((prev) => (next && prev?.ask && !next.ask && next.cancelled !== prev.ask.id && (next.state === 'working' || next.state === 'tool') ? prev : next));
      if (next && next.state === "done") clear = setTimeout(() => setAgentActivity(null), 8000);
    });
    return () => {
      clearTimeout(clear);
      unlisten.then((fn) => fn());
    };
  }, []);

  // Native Windows Media Controls - Listen for updates from background worker
  useEffect(() => {
    const applyMedia = (info: MediaInfo | null | undefined) => {
      if (!info) return;

      setMediaInfo(prev => {
        // Find if artwork changed by checking the first element
        const prevArt = prev.artwork?.[0];
        const nextArt = info.artwork?.[0];
        const artChanged = prevArt !== nextArt;

        if (prev.title === info.title &&
          prev.artist === info.artist &&
          prev.is_playing === info.is_playing &&
          prev.has_media === info.has_media &&
          !artChanged &&
          prev.position_ms === info.position_ms &&
          prev.duration_ms === info.duration_ms) {
          return prev;
        }

        // Update playing state separately for the hook triggers
        setIsPlaying(info.is_playing);

        if (info.artwork && info.artwork.length > 0) {
          const newArt = info.artwork[0];
          setAlbumArtUrl(prev => {
            if (prev !== newArt) {
              setAlbumArtKey(k => k + 1);
              return newArt;
            }
            return prev;
          });
        } else if (prev.title !== info.title || prev.artist !== info.artist) {
          setAlbumArtUrl(null);
        }

        return info.artwork && info.artwork.length > 0 ? info : { ...info, artwork: prev.artwork };
      });
    };
    const unlisten = listen<MediaInfo>("media-update", (event) => applyMedia(event.payload));
    invoke<MediaInfo | null>("get_media_info").then(applyMedia).catch(() => { });

    return () => {
      unlisten.then(fn => fn());
    };
  }, []);

  // Media controls via Tauri commands
  /* Unused saveAndBroadcast removed to fix TS build error */
  const togglePlayPause = useCallback(async () => {
    try {
      await invoke("media_play_pause");
      setIsPlaying(!isPlaying);
    } catch (e) {
      console.error("Failed to toggle play/pause:", e);
    }
  }, [isPlaying]);


  const skipNext = useCallback(async () => {
    try {
      await invoke("media_next");
    } catch (e) {
      console.error("Failed to skip next:", e);
    }
  }, []);

  const skipPrevious = useCallback(async () => {
    try {
      await invoke("media_previous");
    } catch (e) {
      console.error("Failed to skip previous:", e);
    }
  }, []);

  // Slide-push animation for prev/next buttons
  const prevFront = useAnimation();
  const prevBack = useAnimation();
  const nextFront = useAnimation();
  const nextBack = useAnimation();

  const animatePrev = useCallback(async () => {
    prevFront.set({ x: 0 });
    prevBack.set({ x: 30 });
    prevFront.start({ x: -30, transition: { duration: 0.18, ease: [0.4, 0, 0.2, 1] } });
    await prevBack.start({ x: 0, transition: { duration: 0.18, ease: [0.4, 0, 0.2, 1] } });
    skipPrevious();
  }, [skipPrevious, prevFront, prevBack]);

  const animateNext = useCallback(async () => {
    nextFront.set({ x: 0 });
    nextBack.set({ x: -30 });
    nextFront.start({ x: 30, transition: { duration: 0.18, ease: [0.4, 0, 0.2, 1] } });
    await nextBack.start({ x: 0, transition: { duration: 0.18, ease: [0.4, 0, 0.2, 1] } });
    skipNext();
  }, [skipNext, nextFront, nextBack]);

  const sendVolume = useTrailingThrottle((newVol: number) => {
    invoke("set_volume", { volume: newVol }).catch(() => {});
  }, 50);

  const handleVolumeChange = useCallback((newVol: number) => {
    setVolume(newVol);
    // set_volume unmutes for any non-zero level.
    setIsMuted(newVol === 0);
    sendVolume(newVol);
    tourSignalRef.current('slider');
  }, [sendVolume]);


  // Open WiFi settings
  const openWifiSettings = useCallback(async () => {
    try {
      await invoke("open_wifi_settings");
    } catch (e) {
      console.error("Failed to open WiFi settings:", e);
    }
  }, []);

  // WiFi toggle
  const toggleWifi = useCallback(async () => {
    const previous = wifiStatus;
    const newState = !(previous?.enabled ?? false);
    setWifiStatus({ enabled: newState, connected: newState ? (previous?.connected ?? false) : false });
    try {
      await invoke("set_wifi_state", { enabled: newState });
      // The radio and association take a moment to settle.
      setTimeout(() => void refreshWifiStatus(), 800);
    } catch (e) {
      setWifiStatus(previous);
      console.error("Failed to toggle WiFi:", e);
    }
  }, [wifiStatus, refreshWifiStatus]);

  // Bluetooth toggle
  const toggleBluetooth = useCallback(async () => {
    const newState = !bluetoothEnabled;
    setBluetoothEnabled(newState);
    try {
      await invoke("set_bluetooth_state", { enabled: newState });
    } catch (e) {
      setBluetoothEnabled(!newState);
      console.error("Failed to toggle Bluetooth:", e);
    }
  }, [bluetoothEnabled]);

  // Battery Saver - opens settings (no public API to toggle without admin)
  const openBatterySaverSettings = useCallback(async () => {
    try {
      await invoke("open_battery_saver_settings");
    } catch (e) {
      console.error("Failed to open Battery Saver settings:", e);
    }
  }, []);


  // Brightness change with throttling
  const sendBrightness = useTrailingThrottle((newVal: number) => {
    invoke("set_brightness", { brightness: newVal }).catch(() => {});
  }, 50);

  const handleBrightnessChange = useCallback((newVal: number) => {
    setCurrentBrightness(newVal);
    sendBrightness(newVal);
    tourSignalRef.current('slider');
  }, [sendBrightness]);

  const openSettingsWindow = useCallback(async () => {
    try {
      await invoke("open_settings_window");
    } catch (e) {
      console.error("Failed to open settings window:", e);
    }
  }, []);

  const handleWifiRightClick = useCallback((e: React.MouseEvent) => {
    e.preventDefault();
    e.stopPropagation();
    if (settingsLegacyMode) openWifiSettings();
    else setCcView('wifi');
  }, [openWifiSettings, settingsLegacyMode]);

  const toggleDockModeSetting = useCallback(async (e: React.MouseEvent) => {
    e.stopPropagation();
    const nextMode = dockMode === "fixed" ? "smart" : dockMode === "smart" ? "peek" : "fixed";
    setDockMode(nextMode);
    tourSignalRef.current('mode');
    localStorage.setItem("nectar-dock-mode", nextMode);
    invoke("save_setting", { key: "nectar-dock-mode", value: nextMode }).catch(console.error);
    try {
      await invoke("change_dock_mode", { mode: nextMode });
    } catch (err) {
      console.error("Failed to change dock mode:", err);
    }
  }, [dockMode]);

  const toggleNotchModeSetting = useCallback(async (e: React.MouseEvent) => {
    e.stopPropagation();
    const nextMode = notchMode === "fixed" ? "smart" : notchMode === "smart" ? "peek" : "fixed";
    setNotchMode(nextMode);
    tourSignalRef.current('mode');
    try {
      await invoke("set_notch_mode_for_window", { mode: nextMode });
      await invoke("change_notch_mode", { mode: nextMode });
    } catch (err) {
      console.error("Failed to change notch mode:", err);
    }
  }, [notchMode]);

  const handleBluetoothRightClick = useCallback((e: React.MouseEvent) => {
    e.preventDefault();
    e.stopPropagation();
    if (settingsLegacyMode) invoke("open_bluetooth_settings");
    else setCcView('bluetooth');
  }, [settingsLegacyMode]);



  const toggleCalendarMode = (e: React.MouseEvent) => {
    e.stopPropagation();
    if (isTimerFinished) {
      resetTimer();
      return;
    }
    if (!productivityEnabled) return;

    setNectarMode(prev => {
      if (prev === 'calendar') {
        // Return to music mode if media is present and playing and music mode is enabled, otherwise status
        return (settingsMusicModeEnabled && mediaInfo.has_media && isPlaying) ? 'music' : 'status';
      }
      return 'calendar';
    });
  };

  const cycleNotchMode = (e: React.MouseEvent) => {
    e.stopPropagation();
    if (isTimerFinished) {
      resetTimer();
      return;
    }
    if (nectarMode === 'agent') { const first = availableNotchModes()[0]; if (first) setNectarMode(first); return; }
    const modes = availableNotchModes();
    const index = modes.indexOf(nectarMode);
    if (index === -1 || modes.length < 2) return;
    const next = modes[(index + 1) % modes.length];
    manualMusicRef.current = next === 'music';
    setNectarMode(next);
  };

  const conditionLabel = (condition: string) => {
    const key = `weather.condition.${condition.toLowerCase().replace(/ /g, "")}`;
    const label = t(key);
    return label === key ? condition : label;
  };

  const handleVolumeWheel = (e: React.WheelEvent) => {
    if (!settingsScrollVolume) return;
    e.stopPropagation();
    const change = e.deltaY < 0 ? 0.02 : -0.02;
    handleVolumeChange(Math.min(1, Math.max(0, Math.round((displayVolume + change) * 100) / 100)));
  };

  const handleBrightnessWheel = (e: React.WheelEvent) => {
    if (!settingsScrollVolume) return;
    e.stopPropagation();
    handleBrightnessChange(Math.min(100, Math.max(0, Math.round(currentBrightness + (e.deltaY < 0 ? 2 : -2)))));
  };

  const tip = (text: string | undefined) =>
    settingsLegacyMode
      ? { "data-tooltip": text }
      : { onMouseEnter: () => setWidgetTip(text ?? null), onMouseLeave: () => setWidgetTip(null) };

  // Render a status widget by ID
  const renderStatusWidget = (id: string) => {
    switch (id) {
      case "weather":
        if (!settingsWeatherEnabled || temperature === null) return null;
        return (
          <div className="passive-feature" key="weather" {...tip(cityName ? `${conditionLabel(weatherCondition)} — ${cityName}` : conditionLabel(weatherCondition))}>
            <WeatherIcon size={12} strokeWidth={2.2} />
            <span className="label">{temperature}°{tempUnit === "fahrenheit" ? "F" : "C"}</span>
          </div>
        );
      case "battery":
        if (!hasBattery) return null;
        return (
          <div className="passive-feature" key="battery" {...tip(batteryTooltip(isCharging, batteryLevel, batterySecondsLeft))}>
            <BatteryIcon charging={isCharging} level={batteryLevel} threshold={lowBatteryThreshold} />
            <span className="label">{batteryLevel}%</span>
          </div>
        );
      case "cpu": {
        const cpuPct = Math.max(0, Math.min(100, Math.round(cpuUsage)));
        const cpuLevel = cpuPct >= 92 ? " metric-crit" : cpuPct >= metricsWarnThreshold ? " metric-warn" : "";
        return (
          <div className={`passive-feature passive-metric${cpuLevel}`} key="cpu" {...tip(`${t("widgets.cpu.tip")} (${cpuPct}%)`)}>
            <Cpu size={12} strokeWidth={2} />
            <span className="label">{cpuPct}%</span>
            {metricsShowBars && (
              <span className="metric-bar" aria-hidden="true">
                <span className="metric-bar-fill" style={{ width: `${cpuPct}%` }} />
              </span>
            )}
          </div>
        );
      }
      case "ram": {
        const ramPct = Math.max(0, Math.min(100, Math.round(ramUsage)));
        const ramLevel = ramPct >= 92 ? " metric-crit" : ramPct >= metricsWarnThreshold ? " metric-warn" : "";
        return (
          <div className={`passive-feature passive-metric${ramLevel}`} key="ram" {...tip(`${t("widgets.ram.tip")} (${ramPct}%)`)}>
            <MemoryStick size={12} strokeWidth={2} />
            <span className="label">{ramPct}%</span>
            {metricsShowBars && (
              <span className="metric-bar" aria-hidden="true">
                <span className="metric-bar-fill" style={{ width: `${ramPct}%` }} />
              </span>
            )}
          </div>
        );
      }
      case "ping":
        return (
          <div className="passive-feature" key="ping" {...tip(t("widgets.ping.tip"))}>
            <Activity size={12} strokeWidth={2} />
            <span className="label">{pingMs === null ? "—" : `${pingMs}ms`}</span>
          </div>
        );
      case "disk":
        return (
          <div className="passive-feature" key="disk" {...tip(t("widgets.disk.tip"))}>
            <HardDrive size={12} strokeWidth={2} />
            <span className="label">{diskSpace}GB</span>
          </div>
        );
      case "net": {
        if (netWidgetMode === "status") {
          const online = wifiConnected || !!lanStatus?.connected;
          const Icon = showLan ? EthernetPort : online ? Wifi : WifiOff;
          const tipKey = showLan ? "widgets.net.ethernet" : online ? "widgets.net.wifi" : "widgets.net.offline";
          return (
            <div className="passive-feature" key="net" {...tip(t(tipKey))}>
              <Icon size={12} strokeWidth={2} />
            </div>
          );
        }
        return (
          <div className="passive-feature" key="net" {...tip(t("widgets.net.tip"))}>
            <ArrowUpDown size={12} strokeWidth={2} />
            <span className="label">↑{formatBytes(netUpSpeed)} ↓{formatBytes(netDownSpeed)}</span>
          </div>
        );
      }
      default:
        return null;
    }
  };

  const formatBytes = (bytes: number) => {
    if (bytes < 1024) return `${bytes}B`;
    if (bytes < 1024 * 1024) return `${(bytes / 1024).toFixed(1)}K`;
    return `${(bytes / (1024 * 1024)).toFixed(1)}M`;
  };

  const collapseAfterShelfDrag = () => {
    setIsHovered(false);
          setNotchMoreOpen(false);
    setIsNotchHovered(false);
    setNectarMode(mediaInfo.has_media && isPlaying && settingsMusicCompactNotch ? 'music' : 'status');
  };
  const shelfDrag = useRef({ active: false, until: 0 });
  const shelfCollapseTimer = useRef<ReturnType<typeof setTimeout> | undefined>(undefined);
  const shelfHoldsOpen = () => shelfDrag.current.active || Date.now() < shelfDrag.current.until;
  const deferShelfCollapse = () => {
    clearTimeout(shelfCollapseTimer.current);
    const wait = Math.max(0, shelfDrag.current.until - Date.now());
    shelfCollapseTimer.current = setTimeout(async () => {
      if (shelfHoldsOpen()) return;
      const over = await invoke<boolean>('pointer_over_notch').catch(() => false);
      if (!over) collapseAfterShelfDrag();
    }, wait);
  };
  const [dropStagedPaths, setDropStagedPaths] = useState<string[]>([]);
    const shelf = useShelf(windowLabel, isNotchWindow && !settingsLegacyMode && panelShelf, settingsShelfPersist, {
    onDragEnter: () => {
      setIsHovered(true);
      setIsNotchHovered(true);
      if (nectarModeRef.current !== 'drop') setNectarMode('shelf');
    },
    onDragLeave: collapseAfterShelfDrag,
    onDrop: () => setNectarMode('shelf'),
    onDropIntercept: (paths) => {
      if (nectarModeRef.current === 'drop' && paths && paths.length > 0) {
        setDropStagedPaths(paths);
        return true;
      }
      return false;
      },
    });

  const clipboard = useClipboardHistory({
    enabled: isNotchWindow && !settingsLegacyMode && panelClipboard,
    persist: clipboardPersist,
    isOpen: isHovered && nectarMode === 'clipboard',
  });

  useEffect(() => {
    if (
      (nectarMode === 'command-center' && !panelControlCenter) ||
      (nectarMode === 'shelf' && !panelShelf) ||
      (nectarMode === 'clipboard' && !panelClipboard)
    ) {
      setNectarMode('status');
    }
  }, [nectarMode, panelControlCenter, panelShelf, panelClipboard]);

  useEffect(() => {
    if (nectarMode === 'agent' && (!agentActivity || agentActivity.state === 'working' || agentActivity.state === 'tool' || agentActivity.state === 'done')) setNectarMode('status');
  }, [nectarMode, agentActivity]);

  // Music mode shows any time we have media info (playing or paused) and music mode setting is enabled
  const isMusicMode = mediaInfo.has_media && nectarMode === 'music' && settingsMusicModeEnabled;
  const [blurredArtUrl, setBlurredArtUrl] = useState<string | null>(null);
  useEffect(() => {
    let cancelled = false;
    setBlurredArtUrl(null);
    if (isMusicMode && settingsAmbienceEnabled && !settingsArtworkTheme && albumArtUrl && isHovered && !gamingPaused) {
      void preblurAlbumArt(albumArtUrl).then(url => { if (!cancelled) setBlurredArtUrl(url); });
    }
    return () => { cancelled = true; };
  }, [isMusicMode, settingsAmbienceEnabled, settingsArtworkTheme, albumArtUrl, isHovered, gamingPaused]);

  // Second clock beside the time
  const showDualClock = settingsDualClockEnabled && !settingsLegacyMode && dualTime !== "";
  const dualClockSize = useMemo(
    () => (showDualClock ? measureDualClock(time, dualClockLabel, dualTime, dualDayShift) : null),
    [showDualClock, time, dualClockLabel, dualTime, dualDayShift]
  );
  const showDate = settingsDateEnabled && !settingsLegacyMode && dateText !== "";
  const dateExtra = useMemo(() => (showDate ? measureNotchDate(dateText) : 0), [showDate, dateText]);
  // Room the dual clock and the date take beside the time.
  const dualClockExtra = (dualClockSize?.extra ?? 0) + dateExtra;
  const dualClockTooltip = useMemo(
    () => (showDualClock ? [dualClockLabel, zoneOffsetLabel(dualClockZone), zoneDifferenceLabel(dualClockZone)].filter(Boolean).join(" · ") : ""),
    // dualTime changes every minute, which picks up DST changes in either zone.
    [showDualClock, dualClockLabel, dualClockZone, dualTime]
  );

  // Calculate width dynamically based on enabled features
  const agentNeedsYou = !!agentActivity && isNotchWindow && (agentActivity.state === 'needs_input' || agentActivity.state === 'error');
  const agentWings = !!agentActivity && isNotchWindow && !isHovered && (nectarMode === 'status' || isMusicMode);

  const tabsVisible = isHovered && isExpanded && !isHidden && isNotchWindow && !settingsLegacyMode && !tourActive && nectarMode !== 'agent';
  const tabHeaderHeight = 76;
  const tabOrder = panelOrder ?? (['status', 'command-center', 'notifications', 'music', 'calendar', 'hardware', 'search', 'clipboard', 'shelf', 'integrations', 'drop'] as const);
  const availableTabs = availableNotchModes();

  const getDynamicWidth = () => {
    const widgetsRowWidth = isHovered && statusWidgets.left.length + statusWidgets.right.length > 0
      ? Math.min(200 + Math.max(statusWidgets.left.length, statusWidgets.right.length) * 2 * 65, 530) + dualClockExtra
      : 0;
    if (nectarMode === 'agent') return 340;
    if (nectarMode === 'shelf') return Math.max(300, Math.min(120 + shelf.items.length * 70, 460), widgetsRowWidth);
    if (nectarMode === 'clipboard') return Math.max(360, widgetsRowWidth);
    if (nectarMode === 'search') return Math.max(620, widgetsRowWidth);
    if (nectarMode === 'notifications') return Math.max(400, widgetsRowWidth);
    if (nectarMode === 'hardware') return Math.max(400, widgetsRowWidth);
    if (nectarMode === 'integrations') return Math.max(380, widgetsRowWidth);
    if (nectarMode === 'drop') return 570;
    if (isCalendarMode) return Math.max(settingsCalendarEnabled && showClockColumn ? 480 : settingsCalendarEnabled ? 310 : 270, 140 + dualClockExtra, widgetsRowWidth);
    if (nectarMode === 'command-center' && isHovered) {
      const totalWidgets = Math.max(statusWidgets.left.length, statusWidgets.right.length) * 2;
      return Math.max(460, Math.min(200 + totalWidgets * 65, 540)) + dualClockExtra;
    }
    if (nectarMode === 'status' && isHovered) {
      const totalWidgets = Math.max(statusWidgets.left.length, statusWidgets.right.length) * 2;
      return Math.min(200 + totalWidgets * 65, 530) + dualClockExtra;
    }
    if (isMusicMode && isHovered) return mediaLayout === 'compact' ? 300 : 340;
    if ((showPowerPulse || showLowBatteryPulse || showUpdatePulse) && !isHovered) return 200;

    let w = 140 + dualClockExtra + (agentWings ? (isMusicMode ? 24 : 56) : 0);
    if (isMusicMode) {
      if (settingsVisualizerEnabled && isPlaying) w += 30;
      if (settingsAlbumArtEnabled) w += 30;

      if (isHovered) {
        w += 60;
      }
    }

    return w;
  };

  const getDynamicHeight = () => {
    if (!isExpanded || isHidden) {
      return isImpacted ? 28.9 : 44.2;
    }
    if (nectarMode === 'agent') {
      const ask = agentActivity?.ask;
      const qs = ask?.questions;
      const text = qs ? qs.reduce((a, q) => (q.question.length > a.length ? q.question : a), '') : ask?.detail ?? agentActivity?.detail ?? '';
      const lines = Math.min(8, Math.ceil(text.length / 44));
      const chipRows = qs ? Math.max(...qs.map(q => Math.ceil(q.options.reduce((n, o) => n + o.length * 6.5 + 36, 0) / 300))) : 0;
      if (qs) return Math.min(380, 100 + lines * 16 + chipRows * 30);
      const base = ask ? 184 : text ? 160 : 130;
      return Math.min(300, base + Math.max(0, lines - 2) * 16);
    }
    if (nectarMode === 'shelf') return shelf.items.length === 0 ? 96 : 176;
    if (nectarMode === 'clipboard') return clipboard.items.length === 0 ? 112 : 204;
    if (nectarMode === 'search') return 458;
    if (nectarMode === 'notifications') return 340;
    if (nectarMode === 'hardware') return 340;
    if (nectarMode === 'drop') return 376;
    if (nectarMode === 'integrations') {
      const count = Number(intBlueBubbles) + Number(intSignalRgb) + Number(intWinNotif) + Number(intGmail);
      return count >= 2 ? 252 : 176;
    }
    if (nectarMode === 'calendar') return settingsCalendarEnabled ? (caldav.connected ? 350 : 310) : 262;
    if (nectarMode === 'command-center') {
      if (!isHovered) return 36;
      if (showConnections) return 300;
      return 408;
    }
    if (nectarMode === 'status') return 36;
    if (isMusicMode && isHovered) {
      const hasProgressBar = (mediaInfo.duration_ms ?? 0) > 0;
      let h = mediaLayout === 'compact' ? (hasProgressBar ? 176 : 156) : 154;
      if (mediaLayout === 'compact') {
        if (compactVolumeExpanded) h += 36;
      }
      return h;
    }
    return 36;
  };

  const isCalendarMode = nectarMode === 'calendar';
  // Calendar, command center and shelf are big, dense panels; glass styles thicken the fill for them
  const isPanelOpen = isHovered && (isCalendarMode || nectarMode === 'command-center' || nectarMode === 'shelf' || nectarMode === 'clipboard' || nectarMode === 'search' || nectarMode === 'notifications' || nectarMode === 'hardware' || nectarMode === 'integrations' || nectarMode === 'drop');
  const desiredNotchHeight = getDynamicHeight() + (tabsVisible ? tabHeaderHeight + (nectarMode === 'status' ? 40 : 0) : 0);
  const lastWindowHeightRef = useRef<number>(420);

  useEffect(() => {
    if (!isNotchWindow || tourActive) return;
    const screenCap = window.screen?.availHeight ? Math.max(420, window.screen.availHeight - 24) : 900;
    const needed = isExpanded && !isHidden
      ? Math.min(screenCap, Math.max(420, Math.ceil((desiredNotchHeight + 16) * scale)))
      : 420;
    if (needed !== lastWindowHeightRef.current) {
      lastWindowHeightRef.current = needed;
      invoke("set_window_height", { height: needed }).catch(() => {});
    }
  }, [isNotchWindow, tourActive, isExpanded, isHidden, desiredNotchHeight, scale]);

  // Album tints the whole notch, collapsed pill included. The expanded state
  // reads --nectar-bg-expanded and the muted/border vars live on :root, so all
  // of them have to be overridden or the panel loses the tint when hovered.
  const withAlpha = (color: string, alpha: number | string) => {
    const m = /^rgb\((.+)\)$/.exec(color.trim());
    return m ? `rgb(${m[1]} / ${alpha})` : color;
  };
  const musicTint =
    isMusicMode && settingsArtworkTheme && musicTheme.background
      ? ({
          "--nectar-bg": withAlpha(musicTheme.background, "var(--nectar-opacity, 0.8)"),
          "--nectar-bg-expanded": withAlpha(musicTheme.background, "var(--nectar-opacity-expanded, 0.92)"),
          "--nectar-text": musicTheme.text,
          "--nectar-text-muted": withAlpha(musicTheme.text, 0.65),
          "--nectar-border": withAlpha(musicTheme.text, 0.12),
          "--music-accent": musicTheme.accent,
        } as React.CSSProperties)
      : undefined;

  // Close compact media player expansions when notch is unhovered or mode changes
  useEffect(() => {
    if (mediaLayout === 'compact') {
      setCompactVolumeExpanded(false);
    }
  }, [isHovered, mediaLayout, nectarMode]);




  return (
    <MotionConfig reducedMotion={gamingPaused ? "always" : "user"}>
    <div className="screen" style={{ overflow: 'hidden' }}>
      {/* Screen Corners (Top) */}
      <AnimatePresence>
        {isVisible && settingsCornersEnabled && notchEnabled && (
          <>
            <motion.div
              className="screen-corner top-left"
              initial={{ opacity: 0 }}
              animate={{ opacity: 1 }}
              exit={{ opacity: 0 }}
              transition={FADE_FAST}
            />
            <motion.div
              className="screen-corner top-right"
              initial={{ opacity: 0 }}
              animate={{ opacity: 1 }}
              exit={{ opacity: 0 }}
              transition={FADE_FAST}
            />
          </>
        )}
      </AnimatePresence>

      <div style={{ zoom: scale, width: '100%', display: notchEnabled ? 'flex' : 'none', justifyContent: 'center' }}>
        <motion.div
          ref={nectarRef}
          onAnimationComplete={() => updateNotchBounds.current?.()}
          className={`nectar ${isHovered ? 'expanded' : ''} ${isImpacted ? 'is-impacted' : ''} ${isPanelOpen ? 'panel-open' : ''} ${tabsVisible ? 'nectar-tabbed' : ''} ${nectarMode !== 'status' && nectarMode !== 'music' ? 'nectar-contained-panel' : ''}`}
          onMouseEnter={() => setIsNotchHovered(true)}
        onMouseLeave={() => setIsNotchHovered(false)}
        onWheel={handleWheel}
        initial={{ y: 250, width: 30.6, height: 44.2, borderTopLeftRadius: 18, borderTopRightRadius: 18, borderBottomLeftRadius: 18, borderBottomRightRadius: 18, scaleX: 1, scaleY: 1, opacity: 0 }}
        animate={{
          y: !isReady ? 250 : (isHidden ? -100 : 0),
          width: !isReady ? 34 : (isExpanded && !isHidden ? (tabsVisible ? Math.min(Math.max(getDynamicWidth(), 570), Math.max(300, window.innerWidth / scale - 32)) : getDynamicWidth()) : (isImpacted ? 39.1 : 30.6)),
          height: !isReady ? 34 : Math.min(desiredNotchHeight, Math.max(44, window.innerHeight / Math.max(scale, 0.1) - 4)),
          opacity: isReady ? 1 : 0,
          scaleX: 1,
          scaleY: 1,
          borderTopLeftRadius: isImpacted ? 0 : 18,
          borderTopRightRadius: isImpacted ? 0 : 18,
          borderBottomLeftRadius: isCalendarMode ? 28 : 18,
          borderBottomRightRadius: isCalendarMode ? 28 : 18,
        }}
        onClick={(e) => {
          e.stopPropagation();
        }}
        onHoverStart={() => {
          clearTimeout(shelfCollapseTimer.current);
          setIsHovered(true);
          if (nectarMode !== 'shelf') {
            const remembered = settingsRememberMode ? rememberedModeRef.current : null;
            if (agentNeedsYou) setNectarMode('agent');
            else if (nectarMode !== 'status' && nectarMode !== 'music') { /* Preserve a panel opened by a shortcut. */ }
            else if (remembered && availableNotchModes().includes(remembered)) setNectarMode(remembered);
            else setNectarMode(mediaInfo.has_media && isPlaying ? 'music' : 'status');
          }
        }}
        onHoverEnd={() => {
          if (tourActive) return;
          if (nectarMode === 'shelf' && shelfHoldsOpen()) {
            deferShelfCollapse();
            return;
          }
          setIsHovered(false);
          if (nectarMode === 'command-center' || nectarMode === 'calendar') rememberedModeRef.current = nectarMode;
          const targetMode = mediaInfo.has_media && isPlaying && settingsMusicCompactNotch ? 'music' : 'status';
          if (nectarMode === 'music') {
            setNectarMode(targetMode);
          } else if (nectarMode === 'command-center' || nectarMode === 'calendar' || nectarMode === 'status' || nectarMode === 'shelf' || nectarMode === 'clipboard' || nectarMode === 'search' || nectarMode === 'notifications' || nectarMode === 'hardware' || nectarMode === 'integrations' || nectarMode === 'drop' || nectarMode === 'agent') {
            setNectarMode(targetMode);
          }
        }}
        style={{ originY: 0, ...musicTint }}
        transition={{
          width: SHELL_SPRING,
          height: SHELL_SPRING,
          y: SHELL_Y_SPRING,
          opacity: { duration: 0.2 },
          borderTopLeftRadius: SHELL_SPRING,
          borderTopRightRadius: SHELL_SPRING,
          borderBottomLeftRadius: SHELL_SPRING,
          borderBottomRightRadius: SHELL_SPRING,
          default: { type: "spring", stiffness: 500, damping: 30, mass: 1 }
        }}
      >
        {widgetTip && isHovered && <div className="widget-tip">{widgetTip}</div>}

        <AnimatePresence mode="wait">
          {isExpanded && (
            <motion.div
              key="nectar-content"
              className="nectar-content-frame"
              initial={{ opacity: 0 }}
              animate={{ opacity: 1 }}
              exit={{ opacity: 0 }}
              transition={{ duration: 0.1 }}
              style={{ width: '100%', height: '100%', display: 'flex', flexDirection: 'column', alignItems: 'center', position: 'relative', borderRadius: 'inherit' }}
            >
              {tabsVisible && (() => {
                const shortLabel = (mode: (typeof tabOrder)[number]) => {
                  if (mode === 'command-center') return 'Controls';
                  if (mode === 'notifications') return 'Alerts';
                  if (mode === 'hardware') return 'System';
                  if (mode === 'integrations') return 'Apps';
                  return t(`panel.${mode}`);
                };
                const primaryTabs = tabOrder.slice(0, 5);
                const overflowTabs = tabOrder.slice(5);
                const activeOverflow = overflowTabs.find((m) => m === nectarMode) ?? null;
                const ActiveOverflowIcon = activeOverflow ? STUDIO_TAB_ICONS[activeOverflow] : MoreHorizontal;
                const selectMode = (mode: (typeof tabOrder)[number], available: boolean) => {
                  setNotchMoreOpen(false);
                  if (!available) { void openSettingsWindow(); return; }
                  manualMusicRef.current = mode === 'music';
                  setNectarMode(mode);
                  tourSignal('panel');
                };
                return (
                  <>
                  <div className="dfr-island-header" onClick={e => e.stopPropagation()}>
                    <div className="dfr-context-badge">
                      <span className="dfr-context-label">
                        {isPlaying && mediaInfo.has_media
                          ? `Active Media · ${mediaInfo.title || "Playing"}`
                          : winNotifications.length > 0
                            ? `Priority Alert · ${winNotifications[0].app_name}`
                            : shelf.items.length > 0
                              ? `File Shelf · ${shelf.items.length} staged`
                              : "System Telemetry · Normal"}
                      </span>
                    </div>
                    <button
                      type="button"
                      className="dfr-context-action"
                      onClick={() => {
                        if (isPlaying && mediaInfo.has_media && nectarMode !== "music") setNectarMode("music");
                        else if (winNotifications.length > 0 && nectarMode !== "notifications") setNectarMode("notifications");
                        else setNectarMode(nectarMode === "command-center" ? "hardware" : "command-center");
                      }}
                    >
                      {isPlaying && mediaInfo.has_media && nectarMode !== "music"
                        ? "Now Playing"
                        : winNotifications.length > 0 && nectarMode !== "notifications"
                          ? "View Alerts"
                          : nectarMode === "command-center"
                            ? "Telemetry"
                            : "Controls"}
                    </button>
                  </div>
                  <nav className="nectar-tab-bar tahoe-nav" aria-label={t("notch.panelOrder")} onClick={e => e.stopPropagation()}>
                    <div className="tahoe-nav-pills">
                      {primaryTabs.map(mode => {
                        const available = mode === 'status' || availableTabs.includes(mode);
                        const TabIcon = STUDIO_TAB_ICONS[mode];
                        return (
                          <button key={mode} type="button"
                            className={nectarMode === mode ? "nectar-tab active" : "nectar-tab"}
                            aria-pressed={nectarMode === mode}
                            aria-label={t(`panel.${mode}`)}
                            data-available={available}
                            title={available ? t(`panel.${mode}`) : `${t(`panel.${mode}`)} · ${t("settings.title")}`}
                            onClick={() => selectMode(mode, available)}>
                            <TabIcon className="studio-tab-icon" aria-hidden="true" />
                            <span className="studio-tab-label">{shortLabel(mode)}</span>
                          </button>
                        );
                      })}
                    </div>
                    <div className="tahoe-nav-actions">
                      <button
                        type="button"
                        className={`tahoe-more-btn notch-more-btn${activeOverflow ? " active" : ""}${notchMoreOpen ? " open" : ""}`}
                        aria-label="More panels"
                        aria-expanded={notchMoreOpen}
                        title={activeOverflow ? t(`panel.${activeOverflow}`) : "More panels"}
                        onClick={() => setNotchMoreOpen((v) => !v)}
                      >
                        <ActiveOverflowIcon className="studio-tab-icon" aria-hidden="true" />
                        <span>{activeOverflow ? shortLabel(activeOverflow) : "More"}</span>
                      </button>
                      {notchMoreOpen && (
                        <div className="tahoe-more-menu notch-more-menu" role="menu" aria-label="More panels">
                          {overflowTabs.map(mode => {
                            const available = mode === 'status' || availableTabs.includes(mode);
                            const TabIcon = STUDIO_TAB_ICONS[mode];
                            return (
                              <button
                                key={mode}
                                type="button"
                                role="menuitem"
                                className={`tahoe-more-item${nectarMode === mode ? " active" : ""}`}
                                data-available={available}
                                title={available ? t(`panel.${mode}`) : `${t(`panel.${mode}`)} · ${t("settings.title")}`}
                                onClick={() => selectMode(mode, available)}
                              >
                                <TabIcon size={14} aria-hidden="true" />
                                <span>{t(`panel.${mode}`)}</span>
                              </button>
                            );
                          })}
                        </div>
                      )}
                      <button
                        className="tahoe-settings-btn nectar-tab-settings"
                        type="button"
                        aria-label={t("settings.title")}
                        title={t("settings.title")}
                        onClick={() => { setNotchMoreOpen(false); void openSettingsWindow(); }}
                      >
                        <SettingsLucide className="studio-tab-icon" aria-hidden="true" />
                      </button>
                    </div>
                  </nav>
                  </>
                );
              })()}
              <div className="nectar-tab-content" style={{ flex: 1, minHeight: 0, width: '100%', position: 'relative', display: 'flex', flexDirection: 'column', alignItems: 'center' }}>
              {/* Faster Waiting Transition Area */}
              <AnimatePresence mode="wait">
                {isHovered && isMusicMode && !isCalendarMode ? (
                  <motion.div
                    key="expanded-music"
                    className="expanded-music-container"
                    initial={{ opacity: 0, scale: 0.98 }}
                    animate={{ opacity: 1, scale: 1 }}
                    exit={{ opacity: 0, scale: 0.98, transition: { duration: 0.1 } }}
                    transition={PANEL_SPRING}
                  >
                    {mediaLayout === 'compact' ? (
                      <CompactMediaPlayer
                        mediaInfo={mediaInfo}
                        albumArtUrl={albumArtUrl}
                        albumArtKey={albumArtKey}
                        isPlaying={isPlaying}
                        volume={displayVolume}
                        volumeExpanded={compactVolumeExpanded}
                        onVolumeExpandedChange={setCompactVolumeExpanded}
                        onTogglePlayPause={togglePlayPause}
                        onVolumeChange={handleVolumeChange}
                        prevFront={prevFront}
                        prevBack={prevBack}
                        nextFront={nextFront}
                        nextBack={nextBack}
                        onAnimatePrev={animatePrev}
                        onAnimateNext={animateNext}
                        sessions={mediaSessions}
                        onNextPanel={cycleNotchMode}
                        onLayoutChange={(layout) => {
                          setMediaLayout(layout);
                          localStorage.setItem("nectar-media-layout", layout);
                          window.dispatchEvent(new CustomEvent("settings-changed", { detail: { key: "media-layout", value: layout } }));
                        }}
                      />
                    ) : (
                    <div className="compact-premium-layout">
                      <div className="album-art-section">
                        <motion.button
                          type="button"
                          aria-label={t("media.switchLayout")}
                          title={t("media.switchLayout")}
                          className="premium-album-art"
                          whileHover={{ scale: 1.05 }}
                          whileTap={{ scale: 0.95 }}
                          onClick={(e) => {
                            e.stopPropagation();
                            setMediaLayout('compact');
                            localStorage.setItem("nectar-media-layout", "compact");
                            window.dispatchEvent(new CustomEvent("settings-changed", { detail: { key: "media-layout", value: "compact" } }));
                          }}
                          style={{ cursor: 'pointer' }}
                        >
                          <AnimatePresence mode="wait" initial={false}>
                            {albumArtUrl ? (
                              <motion.img
                                key={`art-${albumArtKey}`}
                                src={albumArtUrl}
                                alt={t("media.art")}
                                initial={{ scale: 0.94, opacity: 0 }}
                                animate={{ scale: 1, opacity: 1 }}
                                exit={{ scale: 0.97, opacity: 0 }}
                                transition={FADE_FAST}
                                style={{ width: '100%', height: '100%', objectFit: 'cover' }}
                              />
                            ) : (
                              <motion.div
                                key="placeholder"
                                className="art-placeholder-mini"
                                initial={{ scale: 0.94, opacity: 0 }}
                                animate={{ scale: 1, opacity: 1 }}
                                exit={{ scale: 0.97, opacity: 0 }}
                                transition={FADE_FAST}
                              >
                                <MusicNoteIcon size={32} className="music-placeholder-svg" />
                              </motion.div>
                            )}
                          </AnimatePresence>
                        </motion.button>
                      </div>

                      <div className="metadata-controls-section-middle">
                        <div className="track-header-row">
                          <div className="track-info-middle">
                            <TitleMarquee title={mediaInfo.title} />
                            <span className="premium-artist">{mediaInfo.artist}</span>
                          </div>
                          <div className="header-visualizer-wrap">
                            <MediaSourceButton sessions={mediaSessions} />
                            <button className="music-calendar-btn" onClick={cycleNotchMode} {...tip(t("music.nextPanel"))} aria-label={t("music.nextPanel")}>
                              <ChevronRight size={16} strokeWidth={1.75} />
                            </button>
                            <div className="header-visualizer">
                              <Visualizer isPlaying={isPlaying} bars={5} height={18} />
                            </div>
                          </div>
                        </div>

                        <div className="controls-row-sleek">
                          <motion.button
                            className="sleek-btn previous-btn"
                            aria-label={t("media.previous")}
                            onClick={(e) => { e.stopPropagation(); animatePrev(); }}
                            whileHover={{ scale: 1.16 }}
                            whileTap={{ scale: 0.9 }}
                            transition={CONTROL_SPRING}
                          >
                            <div style={{ position: 'relative', width: 32, height: 16, overflow: 'hidden' }}>
                              <motion.div animate={prevBack} style={{ position: 'absolute', inset: 0, display: 'flex', alignItems: 'center', justifyContent: 'center' }}>
                                <SkipBackIcon size={32} />
                              </motion.div>
                              <motion.div animate={prevFront} style={{ position: 'absolute', inset: 0, display: 'flex', alignItems: 'center', justifyContent: 'center' }}>
                                <SkipBackIcon size={32} />
                              </motion.div>
                            </div>
                          </motion.button>

                          <motion.button
                            className="sleek-btn play-pause-btn-floating"
                            aria-label={t(isPlaying ? "media.pause" : "media.play")}
                            onClick={(e) => { e.stopPropagation(); togglePlayPause(); }}
                            whileHover={{ scale: 1.16 }}
                            whileTap={{ scale: 0.92 }}
                            transition={CONTROL_SPRING}
                          >
                            <AnimatePresence mode="wait" initial={false}>
                              <motion.div
                                key={isPlaying ? "pause" : "play"}
                                initial={{ opacity: 0, scale: 0.82 }}
                                animate={{ opacity: 1, scale: 1 }}
                                exit={{ opacity: 0, scale: 0.82 }}
                                transition={FADE_FAST}
                                style={{ display: 'flex', alignItems: 'center', justifyContent: 'center' }}
                              >
                                {isPlaying ? <PauseIcon size={26} /> : <PlayIcon size={26} />}
                              </motion.div>
                            </AnimatePresence>
                          </motion.button>

                          <motion.button
                            className="sleek-btn next-btn"
                            aria-label={t("media.next")}
                            onClick={(e) => { e.stopPropagation(); animateNext(); }}
                            whileHover={{ scale: 1.16 }}
                            whileTap={{ scale: 0.9 }}
                            transition={CONTROL_SPRING}
                          >
                            <div style={{ position: 'relative', width: 32, height: 16, overflow: 'hidden' }}>
                              <motion.div animate={nextBack} style={{ position: 'absolute', inset: 0, display: 'flex', alignItems: 'center', justifyContent: 'center' }}>
                                <SkipForwardIcon size={32} />
                              </motion.div>
                              <motion.div animate={nextFront} style={{ position: 'absolute', inset: 0, display: 'flex', alignItems: 'center', justifyContent: 'center' }}>
                                <SkipForwardIcon size={32} />
                              </motion.div>
                            </div>
                          </motion.button>
                        </div>

                        <div className="volume-slider-container" onWheel={handleVolumeWheel}>
                          <button className="volume-end-btn" onClick={(e) => { e.stopPropagation(); handleVolumeChange(0); }} onPointerDown={(e) => e.stopPropagation()} aria-label={t("cc.volume")}>
                            <VolumeLowIcon size={14} style={{ opacity: 0.65 }} />
                          </button>
                          <div className="slider-track-premium">
                            <input
                              type="range"
                              min="0"
                              max="1"
                              step="0.01"
                              value={displayVolume}
                              onChange={(e) => handleVolumeChange(parseFloat(e.target.value))}
                              onPointerDown={(e) => e.stopPropagation()}
                              onClick={(e) => e.stopPropagation()}
                              className="premium-slider"
                            />
                            <div className="slider-progress-fill" style={{ width: `${displayVolume * 100}%` }} />
                          </div>
                          <button className="volume-end-btn" onClick={(e) => { e.stopPropagation(); handleVolumeChange(1); }} onPointerDown={(e) => e.stopPropagation()} aria-label={t("cc.volume")}>
                            <VolumeHighIcon size={16} style={{ opacity: 0.65 }} />
                          </button>
                        </div>
                      </div>

                    </div>
                    )}
                  </motion.div>
                ) : (
                  <motion.div
                    key="standard-view-group"
                    className="nectar-standard-header"
                    initial={{ opacity: 0, y: -5 }}
                    animate={{ opacity: 1, y: 0 }}
                    exit={{ opacity: 0, y: 5, transition: { duration: 0.1 } }}
                    transition={{ duration: 0.2 }}
                    style={{ width: '100%' }}
                  >
                    <div className="main-row">
                      <AnimatePresence mode="wait">
                        {(showPowerPulse || showLowBatteryPulse || showUpdatePulse) && !isHovered ? (
                          showUpdatePulse ? (
                            <motion.div
                              key="update-pulse-view"
                              initial={{ opacity: 0, scale: 0.96, y: 3 }}
                              animate={{ opacity: 1, scale: 1, y: 0 }}
                              exit={{ opacity: 0, scale: 0.98, y: -3, transition: PANEL_EXIT }}
                              transition={PANEL_SPRING}
                              className="power-pulse-content"
                            >
                              <GreenDownArrowIcon />
                              <span className="label" style={{ color: "#32D74B" }}>
                                {t("battery.updateAvailable")}
                              </span>
                            </motion.div>
                          ) : (
                            <motion.div
                              key="pulse-view"
                              initial={{ opacity: 0, scale: 0.96, y: 3 }}
                              animate={{ opacity: 1, scale: 1, y: 0 }}
                              exit={{ opacity: 0, scale: 0.98, y: -3, transition: PANEL_EXIT }}
                              transition={PANEL_SPRING}
                              className="power-pulse-content"
                            >
                              {updateAvailable && <GreenDownArrowIcon />}
                              <BatteryIcon charging={isCharging} level={batteryLevel} threshold={lowBatteryThreshold} />
                              <span className="label" style={{ color: showLowBatteryPulse ? "#FF453A" : "inherit" }}>
                                {showLowBatteryPulse ? t("battery.low") : (isCharging ? t("battery.charging") : t("battery.onBatteryTitle"))} • {batteryLevel}%
                              </span>
                            </motion.div>
                          )
                        ) : (
                          <motion.div
                            key="standard-view"
                            className="main-row-inner"
                            initial={{ opacity: 0 }}
                            animate={{ opacity: 1 }}
                            exit={{ opacity: 0 }}
                          >
                            {/* Left: update activity (takes priority), visualizer (music), or weather (command-center, calendar) */}
                            <div className="side-content left">
                              {agentWings && agentActivity ? (
                                <AgentLeft activity={agentActivity} dot={isMusicMode} />
                              ) : updateAvailable && showUpdateIndicator ? (
                                <AnimatePresence>
                                  <motion.div
                                    key="update-activity"
                                    initial={{ scale: 0.8, opacity: 0 }}
                                    animate={{ scale: 1, opacity: 1 }}
                                    exit={{ scale: 0.8, opacity: 0 }}
                                  >
                                    <UpdateActivity />
                                  </motion.div>
                                </AnimatePresence>
                              ) : isMusicMode && settingsVisualizerEnabled ? (
                                <AnimatePresence>
                                  {settingsVisualizerEnabled && (
                                    <motion.div
                                      key="visualizer"
                                      initial={{ scale: 0.8, opacity: 0 }}
                                      animate={{ scale: 1, opacity: 1 }}
                                      exit={{ scale: 0.8, opacity: 0 }}
                                    >
                                      <Visualizer isPlaying={isPlaying} />
                                    </motion.div>
                                  )}
                                </AnimatePresence>
                              ) : (!isMusicMode && isHovered && statusWidgets.left.length > 0) ? (
                                <motion.div
                                  key="left-widgets"
                                  className="passive-features-group"
                                  initial={{ opacity: 0 }}
                                  animate={{ opacity: 1 }}
                                  exit={{ opacity: 0 }}
                                  transition={{ duration: 0.2, delay: 0.18 }}
                                >
                                  {statusWidgets.left.map(renderStatusWidget)}
                                </motion.div>
                              ) : null}
                            </div>

                            {/* Center - Time (always visible) */}
                            <div className="time-center">
                              {showDate && datePosition === "left" && (
                                <span className="time-date left" onClick={toggleCalendarMode}>{dateText}</span>
                              )}
                              <div
                                className="time-flip-container"
                                onClick={cycleNotchMode}
                                style={batteryLow ? { minWidth: Math.max(96, Math.ceil(t("battery.low").length * 10), dualClockSize?.main ?? 0) } : dualClockSize ? { minWidth: dualClockSize.main } : undefined}
                              >
                                <AnimatePresence initial={false}>
                                  {isCompactTimerVisible || isTimerFinished ? (
                                    <motion.span
                                      key="timer"
                                      className={`time compact-timer ${isTimerFinished ? 'timer-finished' : ''}`}
                                      initial={{ rotateX: -90, opacity: 0 }}
                                      animate={{ rotateX: 0, opacity: 1 }}
                                      exit={{ rotateX: 90, opacity: 0 }}
                                      transition={{ type: "spring", stiffness: 600, damping: 30 }}
                                    >
                                      {isTimerRunning || isTimerFinished
                                        ? formatTimerTime(timerSeconds)
                                        : <StopwatchReadout base={stopwatch.base} startedAt={stopwatch.startedAt} precise={false} />}
                                    </motion.span>
                                  ) : batteryLow ? (
                                    <motion.span
                                      key="low-battery"
                                      className="time low-battery-text"
                                      initial={{ rotateX: -90, opacity: 0 }}
                                      animate={{ rotateX: 0, opacity: 1 }}
                                      exit={{ rotateX: 90, opacity: 0 }}
                                      transition={{ type: "spring", stiffness: 600, damping: 30 }}
                                    >
                                      {t("battery.low")}
                                    </motion.span>
                                  ) : (
                                    <motion.span
                                      key="clock"
                                      className="time"
                                      initial={{ rotateX: -90, opacity: 0 }}
                                      animate={{ rotateX: 0, opacity: 1 }}
                                      exit={{ rotateX: 90, opacity: 0 }}
                                      transition={{ type: "spring", stiffness: 600, damping: 30 }}
                                    >
                                      <TimeDisplay hour12={!timeFormat24h} />
                                    </motion.span>
                                  )}
                                </AnimatePresence>
                              </div>
                              {showDualClock && (
                                <div className="time-secondary" onClick={toggleCalendarMode} data-tooltip={dualClockTooltip}>
                                  <span className="time-secondary-label">{dualClockLabel}</span>
                                  <span className="time-secondary-value">{dualTime}</span>
                                  {dualDayShift !== 0 && <span className="time-secondary-shift">{dayShiftLabel(dualDayShift)}</span>}
                                </div>
                              )}
                              {showDate && datePosition === "right" && (
                                <span className="time-date right" onClick={toggleCalendarMode}>{dateText}</span>
                              )}
                            </div>

                            {/* Right: album art (music) or battery (command-center, calendar) */}
                            <div className="side-content right">
                              {agentWings && !isMusicMode && agentActivity ? (
                                <AgentDot activity={agentActivity} />
                              ) : isMusicMode && settingsAlbumArtEnabled ? (
                                <AnimatePresence mode="wait">
                                  <motion.div
                                    key="album-art"
                                    className="album-art-glow-wrapper"
                                    initial={{ opacity: 0, scale: 0.86 }}
                                    animate={{ opacity: 1, scale: 1 }}
                                    exit={{ opacity: 0, y: -10, scale: 0.86 }}
                                    transition={FADE_FAST}
                                  >
                                    {albumArtUrl && settingsCompactGlowEnabled && (isPlaying || isHovered) && (
                                      <img
                                        src={albumArtUrl}
                                        alt=""
                                        className="album-art-glow-bg"
                                        draggable={false}
                                      />
                                    )}
                                    <button
                                      className={`album-art${isHovered ? ' album-art-large' : ''}${!isPlaying ? ' paused' : ''}`}
                                      onClick={(e) => {
                                        e.stopPropagation();
                                        togglePlayPause();
                                      }}
                                      onDoubleClick={(e) => {
                                        e.stopPropagation();
                                        skipNext();
                                      }}
                                      onContextMenu={(e) => {
                                        e.preventDefault();
                                        e.stopPropagation();
                                        skipPrevious();
                                      }}
                                    >
                                      <div className="album-art-inner">
                                        <AnimatePresence mode="wait" initial={false}>
                                          {albumArtUrl ? (
                                            <motion.img
                                              key={`compact-art-${albumArtKey}`}
                                              src={albumArtUrl}
                                              alt={t("media.art")}
                                              draggable={false}
                                              initial={{ rotateY: 90, opacity: 0 }}
                                              animate={{ rotateY: 0, opacity: 1 }}
                                              exit={{ rotateY: -90, opacity: 0 }}
                                              transition={{ duration: 0.25, ease: "easeInOut" }}
                                              style={{ width: '100%', height: '100%', objectFit: 'cover' }}
                                            />
                                          ) : (
                                            <motion.div
                                              key="compact-placeholder"
                                              className="album-art-placeholder"
                                              initial={{ rotateY: 90, opacity: 0 }}
                                              animate={{ rotateY: 0, opacity: 1 }}
                                              exit={{ rotateY: -90, opacity: 0 }}
                                              transition={{ duration: 0.25, ease: "easeInOut" }}
                                            >
                                              <MusicNoteIcon className="music-placeholder-svg-small" />
                                          </motion.div>
                                        )}
                                      </AnimatePresence>
                                      <div className="album-art-overlay">
                                        <div className="control-icon-small">
                                          {isPlaying ? <PauseIcon /> : <PlayIcon />}
                                        </div>
                                      </div>
                                    </div>
                                  </button>
                                  </motion.div>
                                </AnimatePresence>
                              ) : (!isMusicMode && isHovered && statusWidgets.right.length > 0) ? (
                                <motion.div
                                  key="right-widgets"
                                  className="passive-features-group"
                                  initial={{ opacity: 0 }}
                                  animate={{ opacity: 1 }}
                                  exit={{ opacity: 0 }}
                                  transition={{ duration: 0.2, delay: 0.18 }}
                                >
                                  {statusWidgets.right.map(renderStatusWidget)}
                                </motion.div>
                              ) : null}
                            </div>
                          </motion.div>
                        )}
                      </AnimatePresence>
                    </div>
                  </motion.div>
                )}
              </AnimatePresence>

              {/* Command Center Panel */}
              <AnimatePresence>
                {nectarMode === 'command-center' && (
                  <motion.div
                    className="command-center-content-minimal"
                    onClick={e => e.stopPropagation()}
                    initial={{ opacity: 0, y: 6, scale: 0.985 }}
                    animate={{ opacity: 1, y: 0, scale: 1 }}
                    exit={{ opacity: 0, y: -4, scale: 0.985, transition: PANEL_EXIT }}
                    transition={{ ...PANEL_SPRING, delay: 0.08 }}
                  >
                    {showConnections && (
                      <ConnectionsView
                        kind={ccView}
                        onBack={() => setCcView('main')}
                        onOpenWindowsSettings={() => { invoke(ccView === 'wifi' ? 'open_wifi_settings' : ccView === 'audio' ? 'open_sound_settings' : 'open_bluetooth_settings'); }}
                        tip={tip}
                      />
                    )}

                    <div style={{ display: showConnections ? 'none' : 'contents' }}>
                    {/* Pills Grid */}
                    <div className="cc-pills-grid" style={ccResolved.tiles.length ? undefined : { display: 'none' }}>
                      {/* Wi-Fi Pill */}
                      <div
                        className={`cc-pill-tile ${showLan || wifiEnabled ? 'active' : ''}`}
                        style={ccStyle("tiles", "network")}
                        {...tip(t(showLan ? "cc.tip.ethernet" : "cc.tip.wifi"))}
                        onClick={(e) => { e.stopPropagation(); if (showLan) invoke('open_ethernet_settings'); else toggleWifi(); }}
                        onContextMenu={handleWifiRightClick}
                      >
                        <div className="cc-pill-icon-wrapper">
                          {showLan ? <EthernetIcon /> : <WifiIcon enabled={wifiEnabled} connected={wifiConnected} />}
                        </div>
                        <div className="cc-pill-info">
                          <span className="cc-pill-title">{showLan ? t('cc.ethernet') : t('cc.wifi')}</span>
                          <span className="cc-pill-status">{showLan ? t('connections.connected') : wifiStatus === null ? '…' : !wifiEnabled ? t('common.off') : wifiConnected ? t('connections.connected') : t('cc.notConnected')}</span>
                        </div>
                        {!settingsLegacyMode && !showLan && (
                          <span className="cc-pill-more" {...tip(t("cc.networks"))} onClick={(e) => { e.stopPropagation(); setCcView('wifi'); }}>›</span>
                        )}
                      </div>

                      {/* Dock Mode Pill */}
                      <div
                        className={`cc-pill-tile ${dockMode === 'fixed' ? 'active' : ''}`}
                        style={ccStyle("tiles", "dock-mode")}
                        {...tip(t("cc.tip.dockMode"))}
                        onClick={toggleDockModeSetting}
                      >
                        <div className="cc-pill-icon-wrapper">
                          <DockIcon />
                        </div>
                        <div className="cc-pill-info">
                          <span className="cc-pill-title">{t("cc.dockMode")}</span>
                          <span className="cc-pill-status">{dockMode === 'fixed' ? t('common.fixed') : dockMode === 'smart' ? t('common.smart') : t('common.peek')}</span>
                        </div>
                      </div>

                      {/* Bluetooth Pill */}
                      <div
                        className={`cc-pill-tile ${bluetoothEnabled ? 'active' : ''}`}
                        style={ccStyle("tiles", "bluetooth")}
                        {...tip(t("cc.tip.bluetooth"))}
                        onClick={(e) => { e.stopPropagation(); toggleBluetooth(); }}
                        onContextMenu={handleBluetoothRightClick}
                      >
                        <div className="cc-pill-icon-wrapper">
                          <BluetoothIcon />
                        </div>
                        <div className="cc-pill-info">
                          <span className="cc-pill-title">{t("cc.bluetooth")}</span>
                          <span className="cc-pill-status">{bluetoothEnabled ? t('common.on') : t('common.off')}</span>
                        </div>
                        {!settingsLegacyMode && (
                          <span className="cc-pill-more" {...tip(t("cc.devices"))} onClick={(e) => { e.stopPropagation(); setCcView('bluetooth'); }}>›</span>
                        )}
                      </div>

                      {/* Notch Mode Pill */}
                      <div
                        className={`cc-pill-tile ${notchMode === 'fixed' ? 'active' : ''}`}
                        style={ccStyle("tiles", "notch-mode")}
                        {...tip(t("cc.tip.notchMode"))}
                        onClick={toggleNotchModeSetting}
                      >
                        <div className="cc-pill-icon-wrapper">
                          <NotchIcon />
                        </div>
                        <div className="cc-pill-info">
                          <span className="cc-pill-title">{t("cc.notchMode")}</span>
                          <span className="cc-pill-status">{notchMode === 'fixed' ? t('common.fixed') : notchMode === 'smart' ? t('common.smart') : t('common.peek')}</span>
                        </div>
                      </div>
                    </div>

                    {/* Circular Actions Row */}
                    <div className="cc-circular-actions-row" style={ccResolved.buttons.length ? undefined : { display: 'none' }}>
                      <button
                        className={`cc-circular-btn ${dndActive ? 'active' : ''}`}
                        style={ccStyle("buttons", "dnd")}
                        {...tip(t("cc.dnd"))}
                        onClick={(e) => { e.stopPropagation(); setDndActive(prev => !prev); }}
                      >
                        <MoonIcon />
                      </button>
                      <button
                        className={`cc-circular-btn ${batterySaverEnabled ? 'active' : ''}`}
                        style={ccStyle("buttons", "battery-saver")}
                        {...tip(t("cc.batterySaver"))}
                        onClick={(e) => { e.stopPropagation(); openBatterySaverSettings(); }}
                      >
                        <BatterySaverIcon />
                      </button>
                      <button
                        className="cc-circular-btn"
                        style={ccStyle("buttons", "tray")}
                        {...tip(t("cc.tray"))}
                        onClick={(e) => { e.stopPropagation(); invoke("open_tray_window"); }}
                      >
                        <TrayIcon />
                      </button>
                      <button
                        className="cc-circular-btn"
                        style={ccStyle("buttons", "notifications")}
                        {...tip(t("cc.notifications"))}
                        onClick={(e) => { e.stopPropagation(); invoke("open_notification_center"); }}
                      >
                        <BellIcon />
                      </button>
                      <button
                        className="cc-circular-btn"
                        style={ccStyle("buttons", "settings")}
                        {...tip(t("cc.settings"))}
                        onClick={(e) => { e.stopPropagation(); openSettingsWindow(); }}
                      >
                        <SettingsIcon />
                      </button>
                      <button
                        className="cc-circular-btn"
                        style={ccStyle("buttons", "restart")}
                        {...tip(t("general.restart"))}
                        onClick={(e) => { e.stopPropagation(); invoke("restart_nectar"); }}
                      >
                        <ReloadIcon />
                      </button>
                    </div>

                    {/* Classic Sliders Area */}
                    <div className="cc-classic-sliders-area" style={ccResolved.sliders.length ? undefined : { display: 'none' }}>
                      {/* Volume Slider */}
                      <div className="cc-classic-slider-row" style={ccStyle("sliders", "volume")} onWheel={handleVolumeWheel}>
                        <div
                          className={`cc-classic-slider-label${settingsLegacyMode ? '' : ' clickable'}`}
                          {...(settingsLegacyMode ? {} : tip(t('cc.outputDevice')))}
                          onClick={settingsLegacyMode ? undefined : (e) => { e.stopPropagation(); setCcView('audio'); }}
                        >
                          <VolumeLevelIcon level={displayVolume} style={{ opacity: 0.5 }} />
                          <span>{t("cc.volume")}</span>
                          {!settingsLegacyMode && <span className="cc-label-more">›</span>}
                        </div>
                        <div className="cc-classic-slider-track">
                          <input
                            type="range"
                            min="0"
                            max="1"
                            step="0.01"
                            value={displayVolume}
                            onChange={(e) => handleVolumeChange(parseFloat(e.target.value))}
                            onPointerDown={(e) => e.stopPropagation()}
                            onClick={(e) => e.stopPropagation()}
                            className="cc-classic-input"
                          />
                          <div className="cc-classic-fill" style={{ width: `${displayVolume * 100}%` }} />
                        </div>
                        <span className="cc-classic-percentage">{Math.round(displayVolume * 100)}%</span>
                      </div>

                      {/* Brightness Slider */}
                      <div className="cc-classic-slider-row" style={ccStyle("sliders", "brightness")} onWheel={handleBrightnessWheel}>
                        <div className="cc-classic-slider-label" {...tip(t("cc.tip.brightness"))}>
                          <BrightnessIcon level={currentBrightness} />
                          <span>{t("cc.brightness")}</span>
                        </div>
                        <div className="cc-classic-slider-track">
                          <input
                            type="range"
                            min="0"
                            max="100"
                            step="1"
                            value={currentBrightness}
                            onChange={(e) => handleBrightnessChange(parseInt(e.target.value))}
                            onPointerDown={(e) => e.stopPropagation()}
                            onClick={(e) => e.stopPropagation()}
                            className="cc-classic-input"
                          />
                          <div className="cc-classic-fill" style={{ width: `${currentBrightness}%` }} />
                        </div>
                        <span className="cc-classic-percentage">{currentBrightness}%</span>
                      </div>
                    </div>

                    {/* Continuous Sculpted Fluid Ribbon: Embedded Media & Performance Pockets */}
                    <div className="dfr-cc-bottom-row">
                      {mediaInfo.has_media && (
                        <div className="dfr-cc-media-pocket">
                          {mediaInfo.artwork?.[0] ? (
                            <img src={mediaInfo.artwork?.[0]} alt="" className="dfr-cc-art" />
                          ) : (
                            <div className="dfr-cc-art dfr-cc-art--fallback">♪</div>
                          )}
                          <div className="dfr-cc-media-meta">
                            <strong>{mediaInfo.title || "Media"}</strong>
                            <span>{mediaInfo.artist || "Playing"}</span>
                          </div>
                          <div className="dfr-cc-media-controls">
                            <button type="button" aria-label="Previous track" onClick={(e) => { e.stopPropagation(); void invoke("media_previous"); }}>‹</button>
                            <button type="button" className="dfr-cc-play" aria-label={isPlaying ? "Pause" : "Play"} onClick={(e) => { e.stopPropagation(); void invoke("media_play_pause"); }}>{isPlaying ? "❚❚" : "▶"}</button>
                            <button type="button" aria-label="Next track" onClick={(e) => { e.stopPropagation(); void invoke("media_next"); }}>›</button>
                          </div>
                        </div>
                      )}

                      <div className="dfr-cc-perf-pocket">
                        <div className="dfr-cc-profiles" role="group" aria-label="Performance Profile">
                          {(["eco", "balanced", "turbo"] as const).map((prof) => {
                            const active = perfProfile === prof;
                            return (
                              <button
                                key={prof}
                                type="button"
                                aria-pressed={active}
                                className={`dfr-cc-prof-btn${active ? " active" : ""}`}
                                onClick={(e) => {
                                  e.stopPropagation();
                                  setPerfProfile(prof);
                                  localStorage.setItem("nectar-perf-profile", prof);
                                  document.documentElement.setAttribute("data-perf-profile", prof);
                                  void invoke("save_setting", { key: "nectar-perf-profile", value: prof }).catch(() => {});
                                }}
                              >
                                {prof.charAt(0).toUpperCase() + prof.slice(1)}
                              </button>
                            );
                          })}
                        </div>
                        <div className="dfr-cc-footer-actions">
                          <button type="button" className="dfr-cc-footer-btn" onClick={(e) => { e.stopPropagation(); setNectarMode("hardware"); }}>
                            Telemetry
                          </button>
                          <button type="button" className="dfr-cc-footer-btn" onClick={(e) => { e.stopPropagation(); setNectarMode("drop"); }}>
                            NekoDrop
                          </button>
                          <button type="button" className="dfr-cc-footer-btn dfr-cc-footer-btn--accent" onClick={(e) => { e.stopPropagation(); openSettingsWindow(); }}>
                            Settings
                          </button>
                        </div>
                      </div>
                    </div>
                    </div>
                  </motion.div>
                )}
              </AnimatePresence>

              <AdaptiveSuggestionBanner
                visible={tabsVisible && nectarMode === 'status'}
                currentMode={nectarMode}
                isFullscreen={isFullscreen}
                mediaPlaying={Boolean(mediaInfo?.is_playing)}
                onSelectDashboard={(target) => {
                  if (target === "status") setNectarMode("status");
                  else if (target === "media") setNectarMode("music");
                  else if (target === "calendar") setNectarMode("calendar");
                  else if (target === "hardware") setNectarMode("hardware");
                  else if (target === "notifications") setNectarMode("notifications");
                  else if (target === "quick-actions") setNectarMode("command-center");
                  else if (target === "search") setNectarMode("search");
                }}
              />

              <AnimatePresence>
                {nectarMode === 'shelf' && (
                  <motion.div
                    key="shelf"
                    className="nectar-panel-frame nectar-panel-shelf"
                    initial={{ opacity: 0, y: 6, scale: 0.985 }}
                    animate={{ opacity: 1, y: 0, scale: 1 }}
                    exit={{ opacity: 0, y: -4, scale: 0.985, transition: PANEL_EXIT }}
                    transition={PANEL_SPRING}
                  >
                    <NotchShelf
                      items={shelf.items}
                      dropActive={shelf.dropActive}
                      onReorder={shelf.reorder}
                      onRemove={shelf.remove}
                      onClear={shelf.clear}
                      onDragOutStart={() => {
                        clearTimeout(shelfCollapseTimer.current);
                        shelfDrag.current.active = true;
                      }}
                      onDragOutEnd={() => {
                        shelfDrag.current = { active: false, until: Date.now() + 2500 };
                        deferShelfCollapse();
                      }}
                    />
                  </motion.div>
                )}
              </AnimatePresence>

              <AnimatePresence>
                {nectarMode === 'clipboard' && panelClipboard && (
                  <motion.div
                    key="clipboard"
                    className="nectar-panel-frame nectar-panel-clipboard"
                    initial={{ opacity: 0, y: 6, scale: 0.985 }}
                    animate={{ opacity: 1, y: 0, scale: 1 }}
                    exit={{ opacity: 0, y: -4, scale: 0.985, transition: PANEL_EXIT }}
                    transition={PANEL_SPRING}
                  >
                    <NotchClipboard
                      items={clipboard.items}
                      filterSensitive={true}
                      skippedSensitiveCount={clipboard.skippedSensitiveCount}
                      onCapture={() => void clipboard.captureNow()}
                      onCopy={clipboard.copyItem}
                      onTogglePin={clipboard.togglePin}
                      onRemove={clipboard.removeItem}
                      onClear={clipboard.clearAll}
                    />
                  </motion.div>
                )}
              </AnimatePresence>

              <AnimatePresence>
                {nectarMode === 'search' && intSearch && (
                  <motion.div
                    key="search"
                    className="nectar-panel-frame nectar-panel-search"
                    initial={{ opacity: 0, y: 6, scale: 0.985 }}
                    animate={{ opacity: 1, y: 0, scale: 1 }}
                    exit={{ opacity: 0, y: -4, scale: 0.985, transition: PANEL_EXIT }}
                    transition={PANEL_SPRING}
                  >
                    <NotchSearch
                      onClose={() => setNectarMode('status')}
                      clipboardItems={clipboard.items.map((c) => ({ id: c.id, text: c.text, timestamp: c.createdAt }))}
                      onCopyClipboard={(c) => {
                        const full = clipboard.items.find((x) => x.id === c.id);
                        if (full) clipboard.copyItem(full.text);
                      }}
                      agendaEvents={(caldav.events ?? []).slice(0, 3).map((ev) => ({
                        id: ev.uid || ev.title,
                        title: ev.title,
                        timeLabel: ev.allDay ? "All day" : new Date(ev.start).toLocaleTimeString([], { hour: "numeric", minute: "2-digit" }),
                        location: ev.location || undefined,
                      }))}
                      shelfItems={shelf.items.map((s) => ({ id: s.id, name: s.name }))}
                      onOpenDrop={() => setNectarMode('drop')}
                      timerState={{
                        seconds: timerTotalSeconds > 0 ? timerSeconds : 1500,
                        totalSeconds: timerTotalSeconds > 0 ? timerTotalSeconds : 1500,
                        running: isTimerRunning,
                        onToggle: () => {
                          if (timerTotalSeconds === 0) { setTimerTotalSeconds(1500); setTimerSeconds(1500); setIsTimerRunning(true); } else toggleTimer();
                        },
                        onReset: resetTimer,
                      }}
                    />
                  </motion.div>
                )}
              </AnimatePresence>

              <AnimatePresence>
                {nectarMode === 'notifications' && (intWinNotif || intBlueBubbles || intGmail) && (
                  <motion.div
                    key="notifications"
                    className="nectar-panel-frame nectar-panel-notifications"
                    initial={{ opacity: 0, y: 6, scale: 0.985 }}
                    animate={{ opacity: 1, y: 0, scale: 1 }}
                    exit={{ opacity: 0, y: -4, scale: 0.985, transition: PANEL_EXIT }}
                    transition={PANEL_SPRING}
                  >
                    <NotificationCenter
                      items={[
                        ...gmailItems,
                        ...bbLiveMessages.map<UnifiedNotification>((m) => ({
                          id: `bb-${m.guid}`,
                          source: "bluebubbles",
                          chatGuid: m.chat_guid,
                          appName: m.sender || "BlueBubbles",
                          title: m.sender || "BlueBubbles",
                          body: m.text,
                          timestampMs: m.date_ms,
                        })),
                        ...winNotifications.map<UnifiedNotification>((n) => ({
                          id: n.id,
                          source: "windows",
                          nativeId: n.hwnd,
                          appName: n.app_name,
                          title: n.title,
                          body: "",
                          timestampMs: n.timestamp_ms,
                        })),
                      ]}
                      winAccessStatus={intWinNotif ? winNotifAccess : "unsupported"}
                      bbUrl={intBlueBubblesUrl}
                      onRequestWinAccess={() => {
                        invoke<{ status: string }>("request_notification_access")
                          .then((st) => setWinNotifAccess(st.status))
                          .catch(() => {});
                      }}
                      onDismiss={(item) => {
                        if (item.source === "gmail") {
                          gmail.dismiss([item.id.slice("gmail-".length)]);
                        } else if (item.source === "bluebubbles") {
                          setBbLiveMessages((prev) => prev.filter((m) => `bb-${m.guid}` !== item.id));
                        } else {
                          if (item.nativeId) {
                            invoke("dismiss_native_notification", { nativeId: item.nativeId }).catch(() => {});
                          }
                          setWinNotifications((prev) => prev.filter((n) => n.id !== item.id));
                        }
                      }}
                      onDismissGroup={(appName, source) => {
                        if (source === "gmail") {
                          gmail.dismiss(gmailItems.map((item) => item.id.slice("gmail-".length)));
                        } else if (source === "bluebubbles") {
                          setBbLiveMessages((prev) => prev.filter((m) => (m.sender || "BlueBubbles") !== appName));
                        } else {
                          setWinNotifications((prev) => prev.filter((n) => n.app_name !== appName));
                        }
                      }}
                      onClearAll={() => {
                        gmail.dismiss(gmailItems.map((item) => item.id.slice("gmail-".length)));
                        setBbLiveMessages([]);
                        setWinNotifications([]);
                      }}
                    />
                  </motion.div>
                )}
              </AnimatePresence>

              <AnimatePresence>
                {nectarMode === 'hardware' && isHovered && intHardware && (
                  <motion.div
                    key="hardware"
                    className="nectar-panel-frame nectar-panel-hardware"
                    initial={{ opacity: 0, y: 6, scale: 0.985 }}
                    animate={{ opacity: 1, y: 0, scale: 1 }}
                    exit={{ opacity: 0, y: -4, scale: 0.985, transition: PANEL_EXIT }}
                    transition={PANEL_SPRING}
                  >
                    <HardwareMonitor paused={gamingPaused} intervalMs={metricsIntervalMs} />
                    <ControlCenterQuickActions
                      fanControlEnabled={intFanControl}
                      fanControlExe={fanControlExe}
                      srgbEnabled={intSignalRgb}
                    />
                  </motion.div>
                )}
              </AnimatePresence>

              <AnimatePresence>
                {nectarMode === 'integrations' && (intBlueBubbles || intSignalRgb || intWinNotif || intGmail) && (
                  <motion.div
                    key="integrations"
                    className="nectar-panel-frame nectar-panel-integrations"
                    initial={{ opacity: 0, y: 6, scale: 0.985 }}
                    animate={{ opacity: 1, y: 0, scale: 1 }}
                    exit={{ opacity: 0, y: -4, scale: 0.985, transition: PANEL_EXIT }}
                    transition={PANEL_SPRING}
                  >
                    <NotchIntegrations
                      bbEnabled={intBlueBubbles}
                      bbUrl={intBlueBubblesUrl}
                      bbStreamStatus={bbStreamStatus}
                      bbLiveMessages={bbLiveMessages}
                      srgbEnabled={intSignalRgb}
                      srgbUrl={intSignalRgbUrl}
                      winNotifEnabled={intWinNotif}
                      winNotifications={winNotifications}
                      onDismissWinNotif={(id) => setWinNotifications((prev) => prev.filter((n) => n.id !== id))}
                      paused={gamingPaused}
                      gmailEnabled={intGmail}
                      gmailMessages={gmail.messages}
                      gmailError={gmail.error}
                      onRefreshGmail={gmail.refresh}
                    />
                  </motion.div>
                )}
              </AnimatePresence>

              {nectarMode === 'drop' && isHovered && <div className="nectar-panel-frame nectar-panel-drop"><WidgetErrorBoundary widgetName="NekoDrop" resetKey={nectarMode}><CompanionPanel stagedPaths={dropStagedPaths} onClearStagedPaths={() => setDropStagedPaths([])} paused={gamingPaused} /></WidgetErrorBoundary></div>}

              <AnimatePresence>
                {tourActive && (
                  <motion.div
                    key="tour"
                    initial={{ opacity: 0, y: 6, scale: 0.985 }}
                    animate={{ opacity: 1, y: 0, scale: 1 }}
                    exit={{ opacity: 0, y: -4, scale: 0.985, transition: PANEL_EXIT }}
                    transition={PANEL_SPRING}
                  >
                    <NotchTour
                      step={tourStep}
                      done={tourDone.has(TOUR_STEPS[tourStep].key)}
                      dockEnabled={dockEnabled}
                      onStep={setTourStep}
                      onClose={closeTour}
                      onAction={(id) => {
                        closeTour();
                        if (id === 'control-center') setNectarMode('command-center');
                        else openSettingsWindow();
                      }}
                    />
                  </motion.div>
                )}
              </AnimatePresence>

              <AnimatePresence>
                {nectarMode === 'agent' && agentActivity && (
                  <motion.div
                    key="agent-panel"
                    className="agent-panel"
                    onClick={e => e.stopPropagation()}
                    initial={{ opacity: 0, y: 6, scale: 0.985 }}
                    animate={{ opacity: 1, y: 0, scale: 1 }}
                    exit={{ opacity: 0, y: -4, scale: 0.985, transition: PANEL_EXIT }}
                    transition={{ ...PANEL_SPRING, delay: 0.1 }}
                  >
                    <AgentPanel
                      activity={agentActivity}
                      picks={agentPicks.id === agentActivity.ask?.id ? agentPicks.choices : []}
                      onPick={(choices) => setAgentPicks({ id: agentActivity.ask?.id ?? 0, choices })}
                      onOpen={() => { if (agentActivity.window) invoke('focus_agent_window', { window: agentActivity.window }).catch(() => { }); }}
                      onDismiss={() => { setAgentActivity(null); setNectarMode('status'); }}
                      onAnswer={(allow, choices) => {
                        if (agentActivity.ask) invoke('agent_answer', { id: agentActivity.ask.id, allow, choices }).catch(() => { });
                        setAgentActivity({ ...agentActivity, state: 'working', ask: undefined });
                        setNectarMode('status');
                      }}
                    />
                  </motion.div>
                )}
              </AnimatePresence>

              {/* Calendar & Timer Split View */}
              <AnimatePresence>
                {productivityEnabled && isCalendarMode && (
                  <motion.div
                    className="calendar-timer-content split-view"
                    onClick={e => e.stopPropagation()} /* Block mode switches when clicking inside */
                    initial={{ opacity: 0, y: 6, scale: 0.985 }}
                    animate={{ opacity: 1, y: 0, scale: 1 }}
                    exit={{ opacity: 0, y: -4, scale: 0.985, transition: PANEL_EXIT }}
                    transition={PANEL_SPRING}
                  >
                    {settingsCalendarEnabled && (
                      <div className="calendar-column">
                        <NotchCalendar caldav={caldav} hour12={!timeFormat24h} />
                      </div>
                    )}

                    {showClockColumn && (
                      <NotchClock
                        timerEnabled={settingsTimerEnabled}
                        stopwatchEnabled={settingsStopwatchEnabled}
                        solo={!settingsCalendarEnabled}
                        timerSeconds={timerSeconds}
                        isTimerRunning={isTimerRunning}
                        formatTimerTime={formatTimerTime}
                        onStartTimer={startTimerSeconds}
                        onToggleTimer={toggleTimer}
                        onResetTimer={resetTimer}
                        stopwatch={stopwatch}
                      />
                    )}
                  </motion.div>
                )}
              </AnimatePresence>
              </div>
            </motion.div>
          )}
        </AnimatePresence>

        <SurfaceShape edge="top" flare={isImpacted ? 13 : 0} radius={isCalendarMode ? 28 : 18} edgeRadius={18}>
            <AnimatePresence>
              {isMusicMode && settingsAmbienceEnabled && !settingsArtworkTheme && blurredArtUrl && isHovered && !isCalendarMode && (
                <motion.div
                  className="notch-ambient-glow"
                  initial={{ opacity: 0 }}
                  animate={{ opacity: 1 }}
                  exit={{ opacity: 0 }}
                  transition={{ duration: 0.15 }}
                >
                  <AnimatePresence mode="wait">
                    <motion.img
                      key={blurredArtUrl}
                      src={blurredArtUrl}
                      alt=""
                      draggable={false}
                      initial={{ opacity: 0 }}
                      animate={{ opacity: 1 }}
                      exit={{ opacity: 0 }}
                      transition={{ duration: 0.3 }}
                    />
                  </AnimatePresence>
                </motion.div>
              )}
            </AnimatePresence>
        </SurfaceShape>

        {showTimerProgressBar && (
          <NotchProgressBorder
            progress={timerProgressPercent}
            topRadius={isImpacted ? 0 : 18}
            flare={isImpacted ? 13 : 0}
            bottomRadius={isCalendarMode ? 28 : 18}
            paused={!isTimerRunning}
            finished={isTimerFinished}
            title={`${formatTimerTime(timerSeconds)} (${Math.round(timerProgressRatio * 100)}%)`}
          />
        )}

      </motion.div>
    </div>

    </div>
    </MotionConfig>
  );
}

function BluetoothIcon() {
  return <BluetoothLucide size={16} strokeWidth={2} />;
}

function SettingsIcon() {
  return <SettingsLucide size={16} strokeWidth={2} />;
}

function BrightnessIcon({ level }: { level: number }) {
  const rays = [[12, 2.5, 12, 5], [12, 19, 12, 21.5], [2.5, 12, 5, 12], [19, 12, 21.5, 12], [5.3, 5.3, 7, 7], [17, 17, 18.7, 18.7], [5.3, 18.7, 7, 17], [17, 7, 18.7, 5.3]];
  return (
    <svg width="14" height="14" viewBox="0 0 24 24" fill="none" stroke="currentColor" strokeWidth="2" strokeLinecap="round" strokeLinejoin="round" style={{ opacity: 0.5 }}>
      <circle cx="12" cy="12" r="4.2" fill="currentColor" />
      <g opacity={0.35 + (Math.min(100, Math.max(0, level)) / 100) * 0.65}>
        {rays.map(([x1, y1, x2, y2], i) => <line key={i} x1={x1} y1={y1} x2={x2} y2={y2} />)}
      </g>
    </svg>
  );
}

function MoonIcon() {
  return <Moon size={16} strokeWidth={2} />;
}

function DockIcon() {
  return <PanelBottom size={16} strokeWidth={2} />;
}

function NotchIcon() {
  return <PanelTop size={16} strokeWidth={2} />;
}

function BellIcon() {
  return <Bell size={16} strokeWidth={2} />;
}

function ReloadIcon() {
  return <RotateCw size={16} strokeWidth={2} />;
}

function BatterySaverIcon() {
  return <BatteryCharging size={16} strokeWidth={2} />;
}

export default App;

