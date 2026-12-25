# Nectar Settings Reference

Nectar stores its configuration as JSON at:

```text
%LOCALAPPDATA%\Nectar\settings.json
```

All fields are persisted automatically when changed in **Settings** (`SettingsWindow`) and loaded on startup via `nectar-winui/Services/SettingsService.cs`.

## Core Appearance & Glass

| Key | Default | Description |
|---|---|---|
| `GlassPreset` | `"FrostedGlass"` | Active Liquid Glass preset: `DeepObsidian`, `FrostedGlass`, or `Daylight` (displayed as *Clear Slate*). |
| `MatchWindowsAccent` | `false` | When `false`, uses Nectar's monochrome Frosted Silver (`#E6EEF8`) accent; set `true` to follow Windows DWM accent color. |
| `ManualAccentHex` | `""` | Custom 6-digit hex accent when `MatchWindowsAccent` is `false`. |
| `Use24HourClock` | `false` | Switches Island clock between 12-hour and 24-hour format. |
| `UseCelsius` | `false` | Switches Island weather readout between °F and °C. |

## Shell Surfaces & Hotkeys

| Key | Default | Description |
|---|---|---|
| `HideTaskbar` | `false` | Hides the native Windows taskbar when Nectar's Dock is active (`Ctrl+Alt+Shift+T` always restores it). |
| `DockVisibilityMode` | `"SmartAutoHide"` | Dock auto-hide behavior (`AlwaysShow`, `SmartAutoHide`, `AlwaysHide`). |
| `NotchVisibilityMode` | `"SmartAutoHide"` | Dynamic Island visibility behavior. |
| `AltTabEnabled` | `true` | Enables the Orbit Alt+Tab circular window switcher. |
| `ReplaceWinKeyWithSpotlight` | `true` | Bare Windows-key tap opens Spotlight instead of the Start Menu (`Ctrl+Esc` still opens Start). |
| `NotchHotkeyPreset` | `"AltShiftN"` | Global hotkey to toggle the Dynamic Island (`Ctrl+Shift+Space` is never used). |
| `SpotlightHotkeyPreset` | `"Disabled"` | Optional additional global hotkey for Spotlight. |
| `RadialRingEnabled` | `true` | Enables the drag-shake Radial Quick-Action Ring. |
| `BrightnessEdgeSliderEnabled` | `true` | Enables the right-edge Display Brightness & Sub-Zero flyout. |
| `IzzyPetEnabled` | `true` | Displays Izzy on the Dynamic Island (automatically hidden in Gaming Mode). |
| `ExcludeNotchFromCapture` | `false` | Sets `WDA_EXCLUDEFROMCAPTURE` on the Island window for screen sharing. |

## Integrations

Optional third-party integrations are configured via `SettingsWindow` or directly in `settings.json`:

- **BlueBubbles:** `BlueBubblesServerUrl`, `BlueBubblesPollSeconds` (password stored via Windows DPAPI).
- **iPhone Link & SideStore:** `IPhoneLinkPath`, `IPhoneLinkAutoClickMirror`, `SideStoreLastRefreshUtc`.
- **SignalRGB / FanControl:** `SignalRgbPresets`, `SignalRgbUdp`, `FanControlPath`, `FanControlApiUrl`, `FanProfiles`.
- **Sunshine / Gaming Mode:** `SunshineUrl`, `SunshineRtspPort`, `SunshineLogPath`, `GamingModeManualOverride`.
- **Homelab & Launchers:** `AdGuardHomeUrl`, `AdGuardHomeUsername`, `PlayniteLibraryPath`, `CalendarIcsUrls`, `ClipboardSyncEnabled`, `ClipboardSyncPeerUrl`.
