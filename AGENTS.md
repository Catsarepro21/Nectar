# AGENTS.md — Nectar WinUI 3 Contributor Guide

## Active Architecture

- **Primary codebase:** `nectar-winui/` (C# 12, `.NET 8`, WinUI 3 / Windows App SDK 1.6, unpackaged x64).
- **Unit tests:** `nectar-winui/Tests/Nectar.WinUI.Tests.csproj` (pure `net8.0` xUnit project linking pure-C# engine/service files from `nectar-winui/Services/`).
- **Legacy archive:** `archive/legacy-tauri-vite/` (read-only historical Tauri v2 + React/Vite prototype — do not modify).

## Design & Engineering Invariants

1. **Monochrome Obsidian Liquid Glass:** All translucent windows route through `DisplayMotionHelper.ApplyLiquidGlassMaterial(..., GlassSurfaceKind)` and `App.xaml` `ThemeDictionaries`. Never introduce default Windows blue accent controls.
2. **180 Hz GPU-First Motion:** Prefer WinUI `Composition` (`Visual.Translation`, `Opacity`, `Scale`, `SpringVector3NaturalMotionAnimation`, `CompositionScopedBatch`) over UI-thread `CompositionTarget.Rendering` loops that call `SetWindowPos` or `SetWindowRgn`. Always respect `DisplayMotionHelper.IsReducedMotionEnabled()`.
3. **Low Idle Overhead:** Use adaptive/demand-driven timer intervals when surfaces are hidden and dispose all Win32/OS handles (`Process`, GDI regions, DWM thumbnails, named pipes).
4. **Hotkey & Recovery Safety:** Never bind `Ctrl+Shift+Space` (reserved for 1Password). Preserve `Ctrl+Alt+Shift+T` emergency restore (`TaskbarService.EmergencyRestore` + `AltTabHookService.EmergencyDisableAllHooks`).
5. **CI Verification:** Every change to `nectar-winui/` must pass **WinUI 3 CI** (`dotnet test` + Release x64 build with 0 warnings / 0 errors + visual smoke capture `Failure Count: 0`).
