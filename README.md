# Nectar

**Nectar** is a native **WinUI 3 / Windows App SDK** monochrome obsidian Liquid Glass desktop shell for Windows 11.

> **Legacy note:** The original Tauri v2 + React/Vite prototype is archived under [`archive/legacy-tauri-vite/`](archive/legacy-tauri-vite/). All active development lives in [`nectar-winui/`](nectar-winui/).

## Highlights

- **Dynamic Island (`IslandWindow`):** Top-edge obsidian notch with live clock, media controls & equalizer, focus timer, calendar agenda, clipboard history, phone/SideStore refresh pill, NekoDrop staging, alerts hub, and **Izzy** (interactive notch companion cat).
- **Floating Glass Dock (`DockWindow` & `DockPreviewWindow`):** Smart auto-hide dock with GPU-composited parabolic hover, live DWM window previews, drag-to-reorder pinning, and Xbox install progress badges.
- **Orbit Alt+Tab (`AltTabWindow`):** Circular frosted orbital window switcher with spring cycling and live DWM thumbnails.
- **Radial Quick-Action Ring (`RadialRingWindow`):** Orbit-styled circular file/action ring summoned mid-drag via a quick horizontal shake or via Spotlight, with an in-place format-conversion sub-ring.
- **Edge Flyouts (`VolumeFlyoutWindow` & `BrightnessFlyoutWindow`):** Compact left-edge volume rail (expanding into a per-app mixer & output switcher) and right-edge display brightness rail (expanding into DDC/CI monitor controls, Sub-Zero veil, input source pills, and live Win32 refresh-rate switcher).
- **Spotlight Command Palette (`SpotlightWindow`):** Fast app, file, settings, bookmark, workspace, and command launcher with GPU-staggered results.
- **Integrations:** NekoDrop, BlueBubbles, iPhone Link (one-click mirror launch + SideStore 7-day refresh countdown), SignalRGB, Sunshine streaming mode, Gaming Mode, AdGuard Home, Playnite, Steam/Xbox downloads, and local AI Agent Hook (`Nectar.AgentHook.v1` named pipe).

## Prerequisites & Build

- **OS:** Windows 11 (22H2+ recommended; 60–240 Hz displays supported)
- **SDK:** [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0) + Windows App SDK 1.6 (restored via NuGet)

```powershell
# Run unit tests
dotnet test nectar-winui/Tests/Nectar.WinUI.Tests.csproj

# Build unpackaged Release (x64)
dotnet build nectar-winui/Nectar.WinUI.csproj -c Release -r win-x64 -p:Platform=x64 -p:WindowsPackageType=None
```

## Settings & Recovery

- **Config file:** `%LOCALAPPDATA%\Nectar\settings.json` (see [`SETTINGS.md`](SETTINGS.md) for keys and defaults).
- **Emergency recovery:** Press **`Ctrl + Alt + Shift + T`** to immediately unhook all global keyboard hooks, disable overrides, and restore the native Windows taskbar (or run `Restore-Taskbar.exe` if bundled).
- **Conflict-free hotkeys:** `Ctrl + Shift + Space` is intentionally left unbound (reserved for 1Password).
