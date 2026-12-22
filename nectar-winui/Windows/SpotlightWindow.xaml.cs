using System.Diagnostics;
using System.Numerics;
using Microsoft.UI;
using Microsoft.UI.Composition;
using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Text;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Nectar.WinUI.Interop;
using Nectar.WinUI.Services;
using Windows.ApplicationModel.DataTransfer;
using Windows.System;
using Windows.UI;
using WinRT;
using WinRT.Interop;

namespace Nectar.WinUI.Windows;

/// <summary>
/// Zero-idle-overhead native Spotlight / Raycast-style Command Palette (Alt+Space default).
/// Stays SW_HIDE with zero background timers until invoked. Indexes Start Menu apps lazily once on first open.
/// </summary>
public sealed partial class SpotlightWindow : Window
{
    private const double PaletteWidthDip = 640.0;
    private const double BaseHeightDip = 112.0;
    private const double RowHeightDip = 48.0;
    private const int MaxResults = 7;
    private static readonly SolidColorBrush RowSelectedBgBrush = new(Color.FromArgb(28, 255, 255, 255));
    private static readonly SolidColorBrush RowSelectedBorderBrush = new(Color.FromArgb(38, 255, 255, 255));
    private static readonly SolidColorBrush TransparentBrush = new(Color.FromArgb(0, 0, 0, 0));

    private readonly IntPtr _hwnd;
    private DesktopAcrylicController? _acrylicController;
    private SystemBackdropConfiguration? _backdropConfig;

    private List<PaletteItem>? _cachedStartApps;
    private List<PaletteItem>? _cachedCatalog;
    private IReadOnlyList<PaletteItem> _currentResults = Array.Empty<PaletteItem>();
    private readonly List<Border> _rowContainers = [];
    private int _selectedIndex;
    private bool _isVisible;
    private bool _isInitialized;
    private bool _suppressTextChanged;
    private long _lastOpenedTick;
    private IntPtr _lastExternalHwnd;

    public SpotlightWindow()
    {
        InitializeComponent();
        _hwnd = WindowNative.GetWindowHandle(this);

        ConfigureWindowChrome();
        ConfigureAcrylicBackdrop();
        ApplyGlassPreset(App.Settings.CurrentPreset);
        App.Settings.PresetChanged += OnPresetChanged;

        Win32InteropHelper.ShowWindow(_hwnd, Win32InteropHelper.SW_HIDE);
        _isInitialized = true;

        Activated += (_, e) =>
        {
            if (!_isInitialized) return;
            if (_backdropConfig is not null) _backdropConfig.IsInputActive = e.WindowActivationState != WindowActivationState.Deactivated;

            if (e.WindowActivationState == WindowActivationState.Deactivated && _isVisible)
            {
                // Ignore spurious deactivation within 220ms of opening
                double elapsedMs = (Stopwatch.GetTimestamp() - _lastOpenedTick) * 1000.0 / Stopwatch.Frequency;
                if (elapsedMs > 220.0)
                {
                    HidePalette();
                }
            }
        };

        Closed += (_, _) =>
        {
            App.Settings.PresetChanged -= OnPresetChanged;
            _acrylicController?.Dispose();
            _acrylicController = null;
        };
    }

    private void ConfigureWindowChrome()
    {
        if (AppWindow.Presenter is OverlappedPresenter presenter)
        {
            presenter.SetBorderAndTitleBar(false, false);
            presenter.IsResizable = false;
            presenter.IsMaximizable = false;
            presenter.IsMinimizable = false;
            presenter.IsAlwaysOnTop = true;
        }

        AppWindow.IsShownInSwitchers = false;
        Win32InteropHelper.ApplyBorderlessOverlayStyles(_hwnd, Win32InteropHelper.DWMWCP_DONOTROUND, nonActivating: false);
        Win32InteropHelper.ExtendFrameForAcrylic(_hwnd);
    }

    private void ConfigureAcrylicBackdrop()
    {
        if (!DesktopAcrylicController.IsSupported()) return;
        try
        {
            _backdropConfig = new SystemBackdropConfiguration
            {
                IsInputActive = true,
                Theme = SystemBackdropTheme.Dark
            };
            _acrylicController = new DesktopAcrylicController
            {
                Kind = DesktopAcrylicKind.Thin
            };
            _acrylicController.AddSystemBackdropTarget(this.As<ICompositionSupportsSystemBackdrop>());
            _acrylicController.SetSystemBackdropConfiguration(_backdropConfig);
        }
        catch (Exception ex)
        {
            Win32InteropHelper.Log($"SpotlightWindow.ConfigureAcrylicBackdrop failed: {ex.Message}");
        }
    }

    private void OnPresetChanged(object? sender, GlassPresetSpec spec)
    {
        DispatcherQueue.TryEnqueue(() => ApplyGlassPreset(spec));
    }

    private void ApplyGlassPreset(GlassPresetSpec spec)
    {
        if (_acrylicController is not null)
        {
            _acrylicController.TintColor = spec.TintColor;
            _acrylicController.TintOpacity = spec.NotchTintOpacity;
            _acrylicController.LuminosityOpacity = spec.NotchLuminosityOpacity;
            _acrylicController.FallbackColor = spec.FallbackColor;
        }

        if (PaletteSurface is not null)
        {
            PaletteSurface.Background = new SolidColorBrush(spec.NotchSurfaceFill);
            PaletteSurface.BorderBrush = new SolidColorBrush(spec.SpecularBorder);
        }
    }

    public void TogglePalette()
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            if (_isVisible) HidePalette();
            else ShowPalette();
        });
    }

    public void ShowPalette(string? initialQuery = null)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            IntPtr fg = Win32InteropHelper.GetForegroundWindow();
            if (fg != IntPtr.Zero && fg != _hwnd) _lastExternalHwnd = fg;
            EnsureStartMenuIndexed();
            _cachedCatalog = BuildCatalog();
            _isVisible = true;
            _lastOpenedTick = Stopwatch.GetTimestamp();
            _selectedIndex = 0;

            _suppressTextChanged = true;
            try
            {
                SearchBox.Text = initialQuery ?? string.Empty;
            }
            finally
            {
                _suppressTextChanged = false;
            }
            RefreshResults(SearchBox.Text);
            PositionCentered();

            Win32InteropHelper.ShowWindow(_hwnd, Win32InteropHelper.SW_SHOW);
            Win32InteropHelper.SetForegroundWindow(_hwnd);
            PlayOpenAnimation();

            SearchBox.Focus(FocusState.Programmatic);
            SearchBox.Select(SearchBox.Text.Length, 0);
            DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
            {
                if (_isVisible) SearchBox.Focus(FocusState.Programmatic);
            });
        });
    }

    public void HidePalette()
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            if (!_isVisible) return;
            _isVisible = false;
            Win32InteropHelper.ShowWindow(_hwnd, Win32InteropHelper.SW_HIDE);
        });
    }

    private void PlayOpenAnimation()
    {
        try
        {
            var visual = ElementCompositionPreview.GetElementVisual(PaletteSurface);
            var compositor = visual.Compositor;
            visual.CenterPoint = new Vector3((float)(PaletteWidthDip * 0.5), 0f, 0f);
            visual.Scale = new Vector3(0.965f, 0.965f, 1f);
            visual.Offset = new Vector3(0f, -10f, 0f);
            visual.Opacity = 0f;

            var ease = compositor.CreateCubicBezierEasingFunction(new Vector2(0.22f, 1f), new Vector2(0.36f, 1f));

            var scaleAnim = compositor.CreateVector3KeyFrameAnimation();
            scaleAnim.InsertKeyFrame(0f, new Vector3(0.965f, 0.965f, 1f));
            scaleAnim.InsertKeyFrame(1f, Vector3.One, ease);
            scaleAnim.Duration = TimeSpan.FromMilliseconds(170);

            var offsetAnim = compositor.CreateVector3KeyFrameAnimation();
            offsetAnim.InsertKeyFrame(0f, new Vector3(0f, -10f, 0f));
            offsetAnim.InsertKeyFrame(1f, Vector3.Zero, ease);
            offsetAnim.Duration = TimeSpan.FromMilliseconds(170);

            var opacityAnim = compositor.CreateScalarKeyFrameAnimation();
            opacityAnim.InsertKeyFrame(0f, 0f);
            opacityAnim.InsertKeyFrame(1f, 1f, ease);
            opacityAnim.Duration = TimeSpan.FromMilliseconds(140);

            visual.StartAnimation("Scale", scaleAnim);
            visual.StartAnimation("Offset", offsetAnim);
            visual.StartAnimation("Opacity", opacityAnim);
        }
        catch { }
    }

    private void PositionCentered()
    {
        IntPtr targetHwnd = _lastExternalHwnd != IntPtr.Zero ? _lastExternalHwnd : _hwnd;
        double scale = (Win32InteropHelper.GetDpiForWindow(targetHwnd) is > 0 and var d ? d / 96.0 : 1.0);
        var mon = Win32InteropHelper.GetPrimaryMonitorInfo(targetHwnd);
        int workW = mon.rcWork.Right - mon.rcWork.Left;
        int workH = mon.rcWork.Bottom - mon.rcWork.Top;

        int rows = Math.Max(1, _currentResults.Count);
        double heightDip = BaseHeightDip + (rows * RowHeightDip);
        int wPx = (int)Math.Round(PaletteWidthDip * scale);
        int hPx = (int)Math.Round(heightDip * scale);

        int xPx = mon.rcWork.Left + (workW - wPx) / 2;
        int yPx = mon.rcWork.Top + Math.Max(64, (int)(workH * 0.18));

        Win32InteropHelper.SetWindowPos(
            _hwnd,
            Win32InteropHelper.HWND_TOPMOST,
            xPx, yPx, wPx, hPx,
            Win32InteropHelper.SWP_NOACTIVATE);

        int rPx = (int)Math.Round(36.0 * scale);
        IntPtr rgn = Win32InteropHelper.CreateRoundRectRgn(0, 0, wPx + 1, hPx + 1, rPx, rPx);
        Win32InteropHelper.ApplyWindowRegion(_hwnd, rgn, true);
    }

    private void EnsureStartMenuIndexed()
    {
        if (_cachedStartApps is not null) return;
        var apps = new List<PaletteItem>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        string[] dirs =
        [
            Environment.GetFolderPath(Environment.SpecialFolder.CommonStartMenu),
            Environment.GetFolderPath(Environment.SpecialFolder.StartMenu)
        ];

        foreach (string dir in dirs)
        {
            if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) continue;
            try
            {
                foreach (string lnk in Directory.EnumerateFiles(dir, "*.lnk", SearchOption.AllDirectories))
                {
                    string name = Path.GetFileNameWithoutExtension(lnk);
                    if (string.IsNullOrWhiteSpace(name)) continue;
                    if (name.Contains("Uninstall", StringComparison.OrdinalIgnoreCase) ||
                        name.Contains("Help", StringComparison.OrdinalIgnoreCase) ||
                        name.Contains("Readme", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }
                    if (!seen.Add(name)) continue;

                    apps.Add(new PaletteItem(
                        Id: $"app:{name}",
                        Title: name,
                        Subtitle: "Application",
                        Glyph: "\uE71D",
                        Kind: PaletteItemKind.App,
                        Badge: "App",
                        Payload: lnk));
                    if (apps.Count >= 220) break;
                }
                if (apps.Count >= 220) break;
            }
            catch { }
        }

        _cachedStartApps = apps;
    }

    private List<PaletteItem> BuildCatalog()
    {
        var catalog = new List<PaletteItem>(96);

        // 1. Live running windows
        try
        {
            foreach (var win in App.Dock.GetAltTabWindows())
            {
                string exeName = string.IsNullOrEmpty(win.ExecutablePath)
                    ? "Running window"
                    : Path.GetFileNameWithoutExtension(win.ExecutablePath);
                catalog.Add(new PaletteItem(
                    Id: $"win:{win.Hwnd}",
                    Title: win.Title,
                    Subtitle: $"Switch to {exeName}",
                    Glyph: "\uE737",
                    Kind: PaletteItemKind.Window,
                    Badge: "Window",
                    Payload: win.Hwnd.ToInt64().ToString()));
            }
        }
        catch { }

        // 2. Built-in Nectar & Windows shell actions
        catalog.Add(new PaletteItem("act:notch_status", "Notch: Status & Weather", "Open expanded Status overview", "\uE706", PaletteItemKind.Action, "Notch", "tab:0"));
        catalog.Add(new PaletteItem("act:notch_media", "Notch: Media & Audio Output", "Open SMTC player & audio switcher", "\uE8D6", PaletteItemKind.Action, "Notch", "tab:1"));
        catalog.Add(new PaletteItem("act:notch_controls", "Notch: Controls & Hardware", "Wi-Fi, Bluetooth, FanControl, SignalRGB", "\uE713", PaletteItemKind.Action, "Notch", "tab:2"));
        catalog.Add(new PaletteItem("act:notch_clips", "Notch: Clipboard History", "Browse recent text, links & files", "\uE8C8", PaletteItemKind.Action, "Notch", "tab:3"));
        catalog.Add(new PaletteItem("act:notch_focus", "Notch: Focus Timer", "Open Pomodoro ring & DND session", "\uE916", PaletteItemKind.Action, "Notch", "tab:4"));
        catalog.Add(new PaletteItem("act:notch_drop", "Notch: Drop & NekoDrop Radar", "Stage files or send via NekoDrop", "\uE898", PaletteItemKind.Action, "Notch", "tab:5"));
        catalog.Add(new PaletteItem("act:notch_phone", "Notch: Phone Mirroring", "Open iPhone Link tab", "\uE8EA", PaletteItemKind.Action, "Notch", "tab:6"));

        catalog.Add(new PaletteItem("act:settings", "Nectar Settings", "Configure hotkeys, glass, integrations & dock", "\uE713", PaletteItemKind.Action, "Action", "settings"));
        catalog.Add(new PaletteItem("act:volume", "Volume Flyout & App Mixer", "Toggle left-edge audio capsule", "\uE767", PaletteItemKind.Action, "Action", "volume"));
        catalog.Add(new PaletteItem("act:mute", "Toggle System Mute", "Mute or unmute default audio output", "\uE74F", PaletteItemKind.Action, "System", "mute"));
        catalog.Add(new PaletteItem("act:mic_mute", "Toggle Microphone Mute", "Hardware mute/unmute default capture mic", "\uE720", PaletteItemKind.Action, "Audio", "mic_mute"));
        catalog.Add(new PaletteItem("act:power_plan", $"Power Plan: Cycle ({App.SystemControl.GetActivePowerPlanName()})", "Switch Windows Power Saver / Balanced / High Performance", "\uE945", PaletteItemKind.Action, "Power", "power_plan"));
        catalog.Add(new PaletteItem("act:capture_snip", "Snip to Drop (Screenshot)", "Capture region straight into AirDrop / NekoDrop tray", "\uE722", PaletteItemKind.Action, "Capture", "capture_snip"));
        catalog.Add(new PaletteItem("act:capture_ocr", "OCR Text from Screen", "Drag over any region to extract & copy text offline", "\uE8D2", PaletteItemKind.Action, "Capture", "capture_ocr"));
        catalog.Add(new PaletteItem("act:capture_color", "Pick Screen Color (#HEX)", "Sample any pixel color and copy hex code", "\uEF3C", PaletteItemKind.Action, "Capture", "capture_color"));
        catalog.Add(new PaletteItem("act:snap_left", "Snap Window: Left Half", "Tile active window to left half of work area", "\uE737", PaletteItemKind.Action, "Snap", "snap:left"));
        catalog.Add(new PaletteItem("act:snap_right", "Snap Window: Right Half", "Tile active window to right half of work area", "\uE737", PaletteItemKind.Action, "Snap", "snap:right"));
        catalog.Add(new PaletteItem("act:snap_center", "Snap Window: Center Large", "Center active window at 76% × 84% of screen", "\uE737", PaletteItemKind.Action, "Snap", "snap:center"));
        catalog.Add(new PaletteItem("act:snap_center70", "Snap Window: Center 70%", "Center active window at 70% × 80% of screen", "\uE737", PaletteItemKind.Action, "Snap", "snap:center70"));
        catalog.Add(new PaletteItem("act:snap_third_l", "Snap Window: Left Third", "Tile active window to left third of work area", "\uE737", PaletteItemKind.Action, "Snap", "snap:third_l"));
        catalog.Add(new PaletteItem("act:snap_third_c", "Snap Window: Center Third", "Tile active window to center third of work area", "\uE737", PaletteItemKind.Action, "Snap", "snap:third_c"));
        catalog.Add(new PaletteItem("act:snap_third_r", "Snap Window: Right Third", "Tile active window to right third of work area", "\uE737", PaletteItemKind.Action, "Snap", "snap:third_r"));
        catalog.Add(new PaletteItem("act:snap_max", "Snap Window: Maximize", "Maximize active window cleanly", "\uE740", PaletteItemKind.Action, "Snap", "snap:max"));
        catalog.Add(new PaletteItem("act:snap_tl", "Snap Window: Top-Left Quarter", "Tile active window to top-left quadrant", "\uE737", PaletteItemKind.Action, "Snap", "snap:tl"));
        catalog.Add(new PaletteItem("act:snap_tr", "Snap Window: Top-Right Quarter", "Tile active window to top-right quadrant", "\uE737", PaletteItemKind.Action, "Snap", "snap:tr"));
        catalog.Add(new PaletteItem("act:snap_bl", "Snap Window: Bottom-Left Quarter", "Tile active window to bottom-left quadrant", "\uE737", PaletteItemKind.Action, "Snap", "snap:bl"));
        catalog.Add(new PaletteItem("act:snap_br", "Snap Window: Bottom-Right Quarter", "Tile active window to bottom-right quadrant", "\uE737", PaletteItemKind.Action, "Snap", "snap:br"));
        catalog.Add(new PaletteItem("act:snap_nextmon", "Move Window: Next Monitor", "Move active window to next display", "\uE7F4", PaletteItemKind.Action, "Snap", "snap:nextmon"));
        catalog.Add(new PaletteItem("act:gaming", "Toggle Gaming Mode", "Suppress overlays & notifications during games", "\uE7FC", PaletteItemKind.Action, "System", "gaming"));
        catalog.Add(new PaletteItem("act:taskbar", "Toggle Windows Taskbar", "Hide or restore native Windows taskbar", "\uE75B", PaletteItemKind.Action, "System", "taskbar"));
        catalog.Add(new PaletteItem("act:caffeine", $"Keep Awake: {(App.KeepAwake.IsActive ? "Turn Off" : "Turn On (Caffeine)")}", "Prevent Windows display and system sleep via SetThreadExecutionState", "\uEC32", PaletteItemKind.Action, App.KeepAwake.IsActive ? "Active" : "Power", "caffeine"));
        catalog.Add(new PaletteItem("act:caffeine_1h", "Keep Awake: 1 Hour", "Keep display and system awake for 1 hour", "\uEC32", PaletteItemKind.Action, "Power", "caffeine:60"));
        catalog.Add(new PaletteItem("act:copy_ip", "Copy Local IP Address", "Copy active LAN IPv4 address to clipboard", "\uE968", PaletteItemKind.Action, "Network", "copy_ip"));
        catalog.Add(new PaletteItem("act:capture_privacy", $"Notch Capture Privacy: {(App.Settings.ExcludeNotchFromCapture ? "On" : "Off")}", "Hide or show Nectar Notch in screen recordings and screenshots", "\uE72E", PaletteItemKind.Action, "Privacy", "capture_privacy"));
        catalog.Add(new PaletteItem("act:win_theme", "Toggle Windows Dark / Light Theme", "Switch Windows system and app color mode", "\uE793", PaletteItemKind.Action, "System", "win_theme"));
        catalog.Add(new PaletteItem("act:task_manager", "Open Task Manager", "Launch Windows Task Manager", "\uE9D9", PaletteItemKind.Action, "System", "task_manager"));
        catalog.Add(new PaletteItem("act:sound_settings", "Open Sound Settings", "Open Windows Sound & Output settings", "\uE767", PaletteItemKind.Action, "Audio", "sound_settings"));
        catalog.Add(new PaletteItem("act:restart_explorer", "Restart Windows Explorer", "Restart explorer.exe shell cleanly", "\uE72C", PaletteItemKind.Action, "System", "restart_explorer"));
        catalog.Add(new PaletteItem("act:lock", "Lock PC", "Lock Windows workstation immediately", "\uE72E", PaletteItemKind.Action, "Power", "lock"));
        catalog.Add(new PaletteItem("act:empty_bin", "Empty Recycle Bin", "Permanently clear Windows Recycle Bin", "\uE74D", PaletteItemKind.Action, "System", "empty_bin"));
        catalog.Add(new PaletteItem("act:power_balanced", "Power Plan: Balanced", "Switch Windows power scheme to Balanced", "", PaletteItemKind.Action, "Power", "power:balanced"));
        catalog.Add(new PaletteItem("act:power_high", "Power Plan: High Performance", "Switch Windows power scheme to High Performance", "", PaletteItemKind.Action, "Power", "power:high"));
        catalog.Add(new PaletteItem("act:power_saver", "Power Plan: Power Saver", "Switch Windows power scheme to Power Saver", "", PaletteItemKind.Action, "Power", "power:saver"));
        catalog.Add(new PaletteItem("act:open_scripts", "Open Nectar Scripts Folder", "Drop .ps1, .py, or .bat files with @name headers", "", PaletteItemKind.Action, "Scripts", "open_scripts"));
        catalog.Add(new PaletteItem("act:media_block", "Media: Ignore Current App", "Stop the active media app from hijacking Dynamic Island", "", PaletteItemKind.Action, "Media", "media_block_current"));
        catalog.Add(new PaletteItem("act:media_unblock", "Media: Clear Ignored Apps", "Restore all blocked SMTC media sources", "", PaletteItemKind.Action, "Media", "media_clear_blocked"));
        catalog.Add(new PaletteItem("act:pick_color", "Pick Color Under Cursor", "Sample screen pixel under mouse and copy HEX", "\uEF3C", PaletteItemKind.Action, "Color", "pick_color"));

        foreach (var sc in App.ScriptsAndSnippets.GetScripts())
        {
            catalog.Add(new PaletteItem($"script:{sc.FilePath}", sc.Name, sc.Description, "", PaletteItemKind.Action, "Script", $"script:{sc.FilePath}"));
        }

        catalog.Add(new PaletteItem("act:glass_obsidian", "Glass: Deep Obsidian", "Switch Nectar theme to Deep Obsidian", "\uE790", PaletteItemKind.Action, "Theme", "glass:0"));
        catalog.Add(new PaletteItem("act:glass_frosted", "Glass: Frosted Glass", "Switch Nectar theme to Frosted Glass", "\uE790", PaletteItemKind.Action, "Theme", "glass:1"));
        catalog.Add(new PaletteItem("act:glass_daylight", "Glass: Daylight Slate", "Switch Nectar theme to Daylight Slate glass", "\uE706", PaletteItemKind.Action, "Theme", "glass:2"));

        // 2b. Live WASAPI Audio Output Devices (instant hot-switch)
        try
        {
            foreach (var dev in App.SystemControl.GetAudioOutputDevices())
            {
                catalog.Add(new PaletteItem(
                    Id: $"audio:{dev.Id}",
                    Title: $"Audio Output: {dev.Name}",
                    Subtitle: dev.IsDefault ? "Currently active default output" : "Switch default Windows audio output",
                    Glyph: "\uE767",
                    Kind: PaletteItemKind.Action,
                    Badge: dev.IsDefault ? "Active" : "Audio",
                    Payload: $"audio:{dev.Id}|{dev.Name}"));
            }
        }
        catch { }

        // 3. Discovered FanControl profiles
        foreach (string profile in App.Telemetry.FanProfiles)
        {
            catalog.Add(new PaletteItem(
                Id: $"fan:{profile}",
                Title: $"FanControl: {profile}",
                Subtitle: "Apply discovered FanControl curve profile",
                Glyph: "\uE9CA",
                Kind: PaletteItemKind.Action,
                Badge: "Fan",
                Payload: $"fan:{profile}"));
        }

        // 4. Recent Clipboard entries
        foreach (var entry in App.ClipboardHistory.Entries.Take(10))
        {
            string preview = entry.PreviewText.Replace('\r', ' ').Replace('\n', ' ').Trim();
            if (preview.Length > 68) preview = preview[..68] + "…";
            catalog.Add(new PaletteItem(
                Id: $"clip:{entry.Id}",
                Title: preview,
                Subtitle: $"{entry.Kind} · {App.Settings.FormatTime(entry.CapturedAt)} · Enter to copy",
                Glyph: "\uE8C8",
                Kind: PaletteItemKind.Clipboard,
                Badge: "Clip",
                Payload: entry.FullContent));
        }

        // 5. Lazily indexed Start Menu apps
        if (_cachedStartApps is not null)
        {
            catalog.AddRange(_cachedStartApps);
        }

        return catalog;
    }

    private static List<PaletteItem>? TryBuildPrefixResults(string query)
    {
        if (string.IsNullOrWhiteSpace(query)) return null;
        string trimmed = query.Trim();

        if (trimmed.StartsWith("f ", StringComparison.OrdinalIgnoreCase))
        {
            string term = trimmed[2..].Trim();
            var files = WorkspaceJumpService.SearchEverythingFiles(term, MaxResults);
            return files.Select((p, idx) => new PaletteItem(
                $"file:{idx}",
                Path.GetFileName(p),
                p,
                "",
                PaletteItemKind.Action,
                "File",
                $"openpath:{p}")).ToList();
        }

        if (trimmed.Equals("ssh", StringComparison.OrdinalIgnoreCase) || trimmed.StartsWith("ssh ", StringComparison.OrdinalIgnoreCase))
        {
            string filter = trimmed.Length > 3 ? trimmed[3..].Trim() : string.Empty;
            var hosts = WorkspaceJumpService.LoadLocalSshHosts()
                .Where(h => string.IsNullOrEmpty(filter) ||
                            h.Alias.Contains(filter, StringComparison.OrdinalIgnoreCase) ||
                            (h.HostName?.Contains(filter, StringComparison.OrdinalIgnoreCase) ?? false))
                .Take(MaxResults)
                .ToList();
            return hosts.Select(h => new PaletteItem(
                $"ssh:{h.Alias}",
                $"SSH · {h.Alias}",
                string.IsNullOrWhiteSpace(h.HostName) ? "Open SSH session" : $"{(string.IsNullOrWhiteSpace(h.User) ? "" : h.User + "@")}{h.HostName}",
                "",
                PaletteItemKind.Action,
                "SSH",
                $"ssh:{h.Alias}")).ToList();
        }

        if (trimmed.Equals("code", StringComparison.OrdinalIgnoreCase) || trimmed.StartsWith("code ", StringComparison.OrdinalIgnoreCase))
        {
            string filter = trimmed.Length > 4 ? trimmed[4..].Trim() : string.Empty;
            var spaces = WorkspaceJumpService.LoadVsCodeWorkspaces()
                .Where(w => string.IsNullOrEmpty(filter) ||
                            w.Name.Contains(filter, StringComparison.OrdinalIgnoreCase) ||
                            w.FullPath.Contains(filter, StringComparison.OrdinalIgnoreCase))
                .Take(MaxResults)
                .ToList();
            return spaces.Select(w => new PaletteItem(
                $"code:{w.FullPath}",
                w.Name,
                w.FullPath,
                "",
                PaletteItemKind.Action,
                "VS Code",
                $"vscode:{w.FullPath}")).ToList();
        }

        if (trimmed.Equals("snip", StringComparison.OrdinalIgnoreCase) || trimmed.StartsWith("snip ", StringComparison.OrdinalIgnoreCase))
        {
            string filter = trimmed.Length > 4 ? trimmed[4..].Trim() : string.Empty;
            var (snips, _) = App.ScriptsAndSnippets.GetSnippetsAndQuicklinks();
            return snips
                .Where(s => string.IsNullOrEmpty(filter) ||
                            s.Keyword.Contains(filter, StringComparison.OrdinalIgnoreCase) ||
                            s.Title.Contains(filter, StringComparison.OrdinalIgnoreCase))
                .Take(MaxResults)
                .Select(s => new PaletteItem(
                    $"snip:{s.Keyword}",
                    $"{s.Title} ({s.Keyword})",
                    s.Template.Replace("\n", " "),
                    "",
                    PaletteItemKind.Action,
                    "Snippet",
                    $"snippet:{s.Template}"))
                .ToList();
        }

        if (trimmed.Equals("ql", StringComparison.OrdinalIgnoreCase) || trimmed.StartsWith("ql ", StringComparison.OrdinalIgnoreCase))
        {
            string rest = trimmed.Length > 2 ? trimmed[2..].Trim() : string.Empty;
            string[] parts = rest.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);
            string keyFilter = parts.Length > 0 ? parts[0] : string.Empty;
            string arg = parts.Length > 1 ? parts[1] : string.Empty;
            var (_, links) = App.ScriptsAndSnippets.GetSnippetsAndQuicklinks();
            return links
                .Where(q => string.IsNullOrEmpty(keyFilter) ||
                            q.Keyword.Contains(keyFilter, StringComparison.OrdinalIgnoreCase) ||
                            q.Title.Contains(keyFilter, StringComparison.OrdinalIgnoreCase))
                .Take(MaxResults)
                .Select(q =>
                {
                    string resolved = ScriptAndSnippetService.BuildQuicklinkUrl(q.UrlTemplate, arg);
                    return new PaletteItem(
                        $"ql:{q.Keyword}",
                        $"{q.Title} ({q.Keyword})",
                        resolved,
                        "",
                        PaletteItemKind.Action,
                        "Quicklink",
                        $"url:{resolved}");
                })
                .ToList();
        }

        if (trimmed.Equals("bm", StringComparison.OrdinalIgnoreCase) || trimmed.StartsWith("bm ", StringComparison.OrdinalIgnoreCase))
        {
            string filter = trimmed.Length > 2 ? trimmed[2..].Trim() : string.Empty;
            return BrowserBookmarkService.Search(filter, MaxResults)
                .Select(b => new PaletteItem(
                    $"bm:{b.Url}",
                    b.Title,
                    string.IsNullOrWhiteSpace(b.Folder) ? b.Url : $"{b.Folder} · {b.Url}",
                    "\uE728",
                    PaletteItemKind.Action,
                    b.Browser,
                    $"url:{b.Url}"))
                .ToList();
        }

        if (trimmed.Equals("repo", StringComparison.OrdinalIgnoreCase) || trimmed.StartsWith("repo ", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Equals("pr", StringComparison.OrdinalIgnoreCase) || trimmed.StartsWith("pr ", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Equals("actions", StringComparison.OrdinalIgnoreCase) || trimmed.StartsWith("actions ", StringComparison.OrdinalIgnoreCase))
        {
            string[] split = trimmed.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);
            string cmd = split[0].ToLowerInvariant();
            string filter = split.Length > 1 ? split[1].Trim() : string.Empty;
            return GitHubIntegrationService.DiscoverLocalRepos(filter, MaxResults)
                .Select(r =>
                {
                    string targetUrl = cmd switch
                    {
                        "pr" => r.PullsUrl,
                        "actions" => r.ActionsUrl,
                        _ => r.WebUrl
                    };
                    string badge = cmd switch
                    {
                        "pr" => "GitHub PRs",
                        "actions" => "GH Actions",
                        _ => "GitHub"
                    };
                    return new PaletteItem(
                        $"gh:{cmd}:{r.FullName}",
                        r.FullName,
                        targetUrl,
                        "\uE774",
                        PaletteItemKind.Action,
                        badge,
                        $"url:{targetUrl}");
                })
                .ToList();
        }

        if (trimmed.Equals("ts", StringComparison.OrdinalIgnoreCase) || trimmed.StartsWith("ts ", StringComparison.OrdinalIgnoreCase))
        {
            string filter = trimmed.Length > 2 ? trimmed[2..].Trim() : string.Empty;
            return TailscaleService.GetPeers(filter, MaxResults)
                .Select(p => new PaletteItem(
                    $"ts:{p.HostName}",
                    $"{(p.Online ? "● " : "○ ")}{p.HostName}{(p.IsSelf ? " (This PC)" : "")}",
                    $"{p.IpAddress} · {p.Os} · Enter copies IP",
                    "\uE968",
                    PaletteItemKind.Action,
                    p.Online ? "Tailscale" : "Offline",
                    $"copy:{p.IpAddress}"))
                .ToList();
        }

        if (trimmed.Equals("wt", StringComparison.OrdinalIgnoreCase) || trimmed.StartsWith("wt ", StringComparison.OrdinalIgnoreCase))
        {
            string filter = trimmed.Length > 2 ? trimmed[2..].Trim() : string.Empty;
            return TerminalProfileService.LoadLocalProfiles(filter, MaxResults)
                .Select(p => new PaletteItem(
                    $"wt:{p.Name}",
                    p.Name,
                    string.IsNullOrWhiteSpace(p.CommandLine) ? (string.IsNullOrWhiteSpace(p.Source) ? "Windows Terminal profile" : p.Source) : p.CommandLine,
                    "\uE756",
                    PaletteItemKind.Action,
                    "Terminal",
                    $"wt_profile:{p.Name}"))
                .ToList();
        }

        if (trimmed.Equals("port", StringComparison.OrdinalIgnoreCase) || trimmed.StartsWith("port ", StringComparison.OrdinalIgnoreCase))
        {
            string filter = trimmed.Length > 4 ? trimmed[4..].Trim() : string.Empty;
            return PortProcessService.GetListeningPorts(filter, MaxResults)
                .Select(e => new PaletteItem(
                    $"port:{e.Port}:{e.Pid}",
                    $":{e.Port} · {e.ProcessName}",
                    $"{e.LocalAddress} · PID {e.Pid} · Enter terminates process",
                    "\uE703",
                    PaletteItemKind.Action,
                    "TCP Port",
                    $"kill_pid:{e.Pid}"))
                .ToList();
        }

        if (trimmed.Equals("kill", StringComparison.OrdinalIgnoreCase) || trimmed.StartsWith("kill ", StringComparison.OrdinalIgnoreCase))
        {
            string filter = trimmed.Length > 4 ? trimmed[4..].Trim() : string.Empty;
            return PortProcessService.SearchProcesses(filter, MaxResults)
                .Select(p => new PaletteItem(
                    $"kill:{p.Pid}",
                    $"{p.ProcessName} (PID {p.Pid})",
                    $"{p.WorkingSetMb:0.0} MB RAM · Press Enter to terminate",
                    "\uE711",
                    PaletteItemKind.Action,
                    "Kill",
                    $"kill_pid:{p.Pid}"))
                .ToList();
        }

        if (trimmed.Equals("game", StringComparison.OrdinalIgnoreCase) || trimmed.StartsWith("game ", StringComparison.OrdinalIgnoreCase))
        {
            string filter = trimmed.Length > 4 ? trimmed[4..].Trim() : string.Empty;
            return PlayniteService.SearchGames(App.Settings.PlayniteLibraryPath, filter, MaxResults)
                .Select(g => new PaletteItem(
                    $"game:{g.Id}",
                    g.Name,
                    g.IsInstalled ? "Installed · Launch via Playnite" : "Not installed · Open in Playnite",
                    "\uE7FC",
                    PaletteItemKind.Action,
                    g.IsInstalled ? "Playnite" : "Library",
                    $"url:{g.LaunchUri}"))
                .ToList();
        }

        if (trimmed.Equals("adguard", StringComparison.OrdinalIgnoreCase) || trimmed.StartsWith("adguard ", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Equals("dns", StringComparison.OrdinalIgnoreCase) || trimmed.StartsWith("dns ", StringComparison.OrdinalIgnoreCase))
        {
            string baseUrl = AdGuardHomeService.NormalizeBaseUrl(App.Settings.AdGuardHomeUrl);
            var list = new List<PaletteItem>
            {
                new("ag:pause5", "AdGuard Home · Pause 5 Minutes", string.IsNullOrEmpty(baseUrl) ? "Configure URL in Settings first" : baseUrl, "\uE769", PaletteItemKind.Action, "AdGuard", "adguard:pause:5"),
                new("ag:pause30", "AdGuard Home · Pause 30 Minutes", string.IsNullOrEmpty(baseUrl) ? "Configure URL in Settings first" : baseUrl, "\uE769", PaletteItemKind.Action, "AdGuard", "adguard:pause:30"),
                new("ag:resume", "AdGuard Home · Enable Protection", string.IsNullOrEmpty(baseUrl) ? "Configure URL in Settings first" : baseUrl, "\uE768", PaletteItemKind.Action, "AdGuard", "adguard:resume"),
            };
            if (!string.IsNullOrEmpty(baseUrl))
            {
                list.Add(new("ag:open", "AdGuard Home · Open Web UI", baseUrl, "\uE774", PaletteItemKind.Action, "AdGuard", $"url:{baseUrl}"));
            }
            return list;
        }

        if (trimmed.Equals("sunshine", StringComparison.OrdinalIgnoreCase) || trimmed.StartsWith("sunshine ", StringComparison.OrdinalIgnoreCase))
        {
            string url = AppIntegrationService.NormalizeSunshineUrl(App.Settings.SunshineUrl);
            return
            [
                new PaletteItem("sun:ui", "Open Sunshine Web UI", url, "\uE7F4", PaletteItemKind.Action, "Sunshine", $"url:{url}")
            ];
        }

        if (trimmed.Equals("dc", StringComparison.OrdinalIgnoreCase) || trimmed.StartsWith("dc ", StringComparison.OrdinalIgnoreCase))
        {
            string filter = trimmed.Length > 2 ? trimmed[2..].Trim() : string.Empty;
            var list = AppIntegrationService.ParseDiscordQuickLinks(App.Settings.DiscordQuickLinks)
                .Where(d => string.IsNullOrEmpty(filter) || d.Name.Contains(filter, StringComparison.OrdinalIgnoreCase))
                .Take(MaxResults - 1)
                .Select(d => new PaletteItem(
                    $"dc:{d.Name}",
                    $"Discord · {d.Name}",
                    d.Uri,
                    "\uE8BD",
                    PaletteItemKind.Action,
                    "Discord",
                    $"url:{d.Uri}"))
                .ToList();
            list.Add(new PaletteItem(
                "dc:dms",
                "Discord · Direct Messages",
                "discord://-/channels/@me",
                "\uE8BD",
                PaletteItemKind.Action,
                "Discord",
                "url:discord://-/channels/@me"));
            return list;
        }

        return null;
    }

    private void RefreshResults(string query)
    {
        var catalog = _cachedCatalog ??= BuildCatalog();
        var dynamicResults = TryBuildPrefixResults(query);
        _currentResults = dynamicResults ?? CommandPaletteEngine.Search(query, catalog, MaxResults);
        _selectedIndex = Math.Clamp(_selectedIndex, 0, Math.Max(0, _currentResults.Count - 1));
        RenderResults();
        PositionCentered();
    }

    private void RenderResults()
    {
        ResultsPanel.Children.Clear();
        _rowContainers.Clear();

        if (_currentResults.Count == 0)
        {
            string qPreview = (SearchBox.Text ?? string.Empty).Trim();
            if (qPreview.Length > 36) qPreview = qPreview[..35] + "…";
            var emptyStack = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Spacing = 2 };
            emptyStack.Children.Add(new TextBlock
            {
                Text = string.IsNullOrEmpty(qPreview) ? "No matching apps, windows, or actions." : $"No matches for \"{qPreview}\"",
                FontFamily = new FontFamily("Segoe UI Variable"),
                FontSize = 12.5,
                FontWeight = FontWeights.SemiBold,
                Foreground = new SolidColorBrush(Color.FromArgb(220, 203, 213, 225)),
                TextTrimming = TextTrimming.CharacterEllipsis,
                MaxLines = 1
            });
            emptyStack.Children.Add(new TextBlock
            {
                Text = "Try: sqrt(144) · 0xFF to bin · pw 24 · json {…} · clip · g <query>",
                FontFamily = new FontFamily("Segoe UI Variable"),
                FontSize = 11,
                Foreground = new SolidColorBrush(Color.FromArgb(180, 148, 163, 184)),
                TextTrimming = TextTrimming.CharacterEllipsis,
                MaxLines = 1
            });
            ResultsPanel.Children.Add(new Border
            {
                Height = RowHeightDip + 12,
                Padding = new Thickness(12, 0, 12, 0),
                Child = emptyStack
            });
            ResultCountText.Text = "0 results";
            return;
        }

        for (int i = 0; i < _currentResults.Count; i++)
        {
            int idx = i;
            var item = _currentResults[i];
            bool selected = i == _selectedIndex;

            var grid = new Grid { ColumnSpacing = 10 };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            UIElement leadingVisual;
            bool isColorSwatch = CommandPaletteEngine.TryExtractSwatchColors(item, out var primaryColor, out var secondaryColor);
            if (isColorSwatch)
            {
                if (secondaryColor is { } bgColor)
                {
                    leadingVisual = new Border
                    {
                        Width = 28,
                        Height = 28,
                        CornerRadius = new CornerRadius(8),
                        Background = new SolidColorBrush(Color.FromArgb(255, bgColor.R, bgColor.G, bgColor.B)),
                        BorderBrush = new SolidColorBrush(Color.FromArgb(64, 255, 255, 255)),
                        BorderThickness = new Thickness(1),
                        HorizontalAlignment = HorizontalAlignment.Center,
                        VerticalAlignment = VerticalAlignment.Center,
                        Child = new TextBlock
                        {
                            Text = "Aa",
                            FontFamily = new FontFamily("Segoe UI Variable"),
                            FontSize = 11.5,
                            FontWeight = FontWeights.SemiBold,
                            Foreground = new SolidColorBrush(Color.FromArgb(255, primaryColor.R, primaryColor.G, primaryColor.B)),
                            HorizontalAlignment = HorizontalAlignment.Center,
                            VerticalAlignment = VerticalAlignment.Center
                        }
                    };
                }
                else
                {
                    leadingVisual = new Border
                    {
                        Width = 24,
                        Height = 24,
                        CornerRadius = new CornerRadius(12),
                        Background = new SolidColorBrush(Color.FromArgb(255, primaryColor.R, primaryColor.G, primaryColor.B)),
                        BorderBrush = new SolidColorBrush(Color.FromArgb(56, 255, 255, 255)),
                        BorderThickness = new Thickness(1),
                        HorizontalAlignment = HorizontalAlignment.Center,
                        VerticalAlignment = VerticalAlignment.Center
                    };
                }
            }
            else
            {
                leadingVisual = new FontIcon
                {
                    Glyph = item.Glyph,
                    FontSize = 13,
                    Foreground = new SolidColorBrush(item.Kind == PaletteItemKind.Calculator
                        ? Color.FromArgb(255, 245, 247, 250)
                        : Color.FromArgb(235, 226, 232, 240))
                };
            }

            var iconBox = new Border
            {
                Width = 28,
                Height = 28,
                CornerRadius = new CornerRadius(8),
                Background = isColorSwatch ? TransparentBrush : new SolidColorBrush(Color.FromArgb(20, 255, 255, 255)),
                VerticalAlignment = VerticalAlignment.Center,
                Child = leadingVisual
            };
            Grid.SetColumn(iconBox, 0);
            grid.Children.Add(iconBox);

            var textStack = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Spacing = 1 };
            textStack.Children.Add(new TextBlock
            {
                Text = item.Title,
                FontFamily = new FontFamily(item.Badge is "SHA256" or "SHA1" or "SHA512" or "MD5" or "Token" or "PW" ? "Cascadia Mono, Consolas" : "Segoe UI Variable"),
                FontSize = item.Badge is "SHA256" or "SHA1" or "SHA512" or "MD5" or "Token" ? 11.5 : (item.Kind == PaletteItemKind.Calculator ? 14.5 : 13),
                FontWeight = FontWeights.SemiBold,
                Foreground = new SolidColorBrush(Color.FromArgb(250, 245, 247, 250)),
                TextTrimming = TextTrimming.CharacterEllipsis,
                MaxLines = 1
            });
            textStack.Children.Add(new TextBlock
            {
                Text = item.Subtitle,
                FontFamily = new FontFamily("Segoe UI Variable"),
                FontSize = 11,
                Foreground = new SolidColorBrush(Color.FromArgb(215, 148, 163, 184)),
                TextTrimming = TextTrimming.CharacterEllipsis,
                MaxLines = 1
            });
            Grid.SetColumn(textStack, 1);
            grid.Children.Add(textStack);

            var badge = new Border
            {
                CornerRadius = new CornerRadius(7),
                Background = new SolidColorBrush(Color.FromArgb(18, 255, 255, 255)),
                Padding = new Thickness(7, 2, 7, 2),
                VerticalAlignment = VerticalAlignment.Center,
                Child = new TextBlock
                {
                    Text = item.Badge,
                    FontFamily = new FontFamily("Segoe UI Variable"),
                    FontSize = 10,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = new SolidColorBrush(Color.FromArgb(200, 186, 198, 218))
                }
            };
            Grid.SetColumn(badge, 2);
            grid.Children.Add(badge);

            var row = new Border
            {
                Height = RowHeightDip - 3,
                CornerRadius = new CornerRadius(10),
                Padding = new Thickness(8, 0, 10, 0),
                Background = selected ? RowSelectedBgBrush : TransparentBrush,
                BorderBrush = selected ? RowSelectedBorderBrush : TransparentBrush,
                BorderThickness = new Thickness(1),
                Child = grid
            };

            row.PointerEntered += (_, _) =>
            {
                if (_selectedIndex != idx)
                {
                    _selectedIndex = idx;
                    UpdateSelectionHighlight();
                }
            };
            row.PointerPressed += (_, pe) =>
            {
                if (pe.GetCurrentPoint(row).Properties.IsLeftButtonPressed)
                {
                    ExecuteItem(item);
                }
            };

            _rowContainers.Add(row);
            ResultsPanel.Children.Add(row);
        }

        ResultCountText.Text = $"{_currentResults.Count} result{(_currentResults.Count == 1 ? "" : "s")}";
    }

    private void UpdateSelectionHighlight()
    {
        for (int i = 0; i < _rowContainers.Count; i++)
        {
            bool sel = i == _selectedIndex;
            _rowContainers[i].Background = sel ? RowSelectedBgBrush : TransparentBrush;
            _rowContainers[i].BorderBrush = sel ? RowSelectedBorderBrush : TransparentBrush;
        }
    }

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (!_isInitialized || _suppressTextChanged) return;
        _selectedIndex = 0;
        RefreshResults(SearchBox.Text);
    }

    private void RootGrid_PreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Escape)
        {
            HidePalette();
            e.Handled = true;
            return;
        }

        bool shiftDown = (Win32InteropHelper.GetAsyncKeyState(Win32InteropHelper.VK_SHIFT) & 0x8000) != 0;
        bool ctrlDown = (Win32InteropHelper.GetAsyncKeyState(Win32InteropHelper.VK_CONTROL) & 0x8000) != 0;

        if ((e.Key == VirtualKey.Down || (e.Key == VirtualKey.Tab && !shiftDown)) && _currentResults.Count > 1)
        {
            _selectedIndex = (_selectedIndex + 1) % _currentResults.Count;
            UpdateSelectionHighlight();
            e.Handled = true;
            return;
        }

        if ((e.Key == VirtualKey.Up || (e.Key == VirtualKey.Tab && shiftDown)) && _currentResults.Count > 1)
        {
            _selectedIndex = (_selectedIndex - 1 + _currentResults.Count) % _currentResults.Count;
            UpdateSelectionHighlight();
            e.Handled = true;
            return;
        }

        if (e.Key == VirtualKey.PageDown && _currentResults.Count > 1)
        {
            _selectedIndex = _currentResults.Count - 1;
            UpdateSelectionHighlight();
            e.Handled = true;
            return;
        }

        if (e.Key == VirtualKey.PageUp && _currentResults.Count > 1)
        {
            _selectedIndex = 0;
            UpdateSelectionHighlight();
            e.Handled = true;
            return;
        }

        if (ctrlDown && e.Key == VirtualKey.C && SearchBox.SelectionLength == 0 && _currentResults.Count > 0)
        {
            int idx = Math.Clamp(_selectedIndex, 0, _currentResults.Count - 1);
            var selItem = _currentResults[idx];
            var pkg = new DataPackage();
            pkg.SetText(selItem.Payload);
            Clipboard.SetContent(pkg);
            (Application.Current as App)?.ShowNotchToast("Copied", selItem.Title);
            HidePalette();
            e.Handled = true;
            return;
        }

        if (e.Key == VirtualKey.Enter)
        {
            if (_currentResults.Count > 0)
            {
                int idx = Math.Clamp(_selectedIndex, 0, _currentResults.Count - 1);
                ExecuteItem(_currentResults[idx]);
            }
            e.Handled = true;
        }
    }

    private void ExecuteItem(PaletteItem item)
    {
        _isVisible = false;
        Win32InteropHelper.ShowWindow(_hwnd, Win32InteropHelper.SW_HIDE);
        var app = Application.Current as App;

        try
        {
            switch (item.Kind)
            {
                case PaletteItemKind.Calculator:
                case PaletteItemKind.Clipboard:
                {
                    var pkg = new DataPackage();
                    pkg.SetText(item.Payload);
                    Clipboard.SetContent(pkg);
                    app?.ShowNotchToast("Copied to Clipboard", item.Title);
                    break;
                }
                case PaletteItemKind.Window:
                {
                    if (long.TryParse(item.Payload, out long raw))
                    {
                        DockService.FocusWindow(new IntPtr(raw));
                    }
                    break;
                }
                case PaletteItemKind.App:
                {
                    Process.Start(new ProcessStartInfo(item.Payload) { UseShellExecute = true });
                    break;
                }
                case PaletteItemKind.Action:
                {
                    ExecuteActionPayload(item.Payload, app, _lastExternalHwnd);
                    break;
                }
            }
        }
        catch (Exception ex)
        {
            Win32InteropHelper.Log($"SpotlightWindow.ExecuteItem({item.Id}) failed: {ex.Message}");
        }
    }

    private static void ExecuteActionPayload(string payload, App? app, IntPtr targetHwnd)
    {
        if (payload.StartsWith("tab:", StringComparison.Ordinal) &&
            int.TryParse(payload[4..], out int tabIdx))
        {
            app?.OpenIslandTab(tabIdx);
            return;
        }

        if (payload.StartsWith("url:", StringComparison.Ordinal))
        {
            string url = payload[4..];
            if (url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                using var _ = Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
            }
            return;
        }

        if (payload.StartsWith("glass:", StringComparison.Ordinal) &&
            int.TryParse(payload[6..], out int presetIdx) &&
            Enum.IsDefined(typeof(GlassPresetId), presetIdx))
        {
            App.Settings.SelectPreset((GlassPresetId)presetIdx);
            return;
        }

        if (payload.StartsWith("audio:", StringComparison.Ordinal))
        {
            string rest = payload[6..];
            int sep = rest.IndexOf('|');
            string devId = sep > 0 ? rest[..sep] : rest;
            string devName = sep > 0 ? rest[(sep + 1)..] : "Audio Device";
            if (App.SystemControl.SetDefaultAudioOutputDevice(devId))
            {
                app?.ShowNotchToast("Audio Output", devName);
            }
            return;
        }

        if (payload.StartsWith("fan:", StringComparison.Ordinal))
        {
            string profile = payload[4..];
            _ = App.Telemetry.ApplyFanProfileAsync(profile);
            app?.ShowNotchToast("FanControl", $"Applied {profile}");
            return;
        }

        switch (payload)
        {
            case "settings": app?.OpenSettings(); break;
            case "volume": app?.ToggleVolumeFlyout(); break;
            case "capture_snip": app?.LaunchScreenCapture(ScreenCaptureMode.SnipToDrop); break;
            case "capture_ocr": app?.LaunchScreenCapture(ScreenCaptureMode.Ocr); break;
            case "capture_color": app?.LaunchScreenCapture(ScreenCaptureMode.Eyedropper); break;
            case "mic_mute":
            {
                bool micMuted = App.SystemControl.ToggleMicMuted();
                app?.ShowNotchToast("Microphone", micMuted ? "Mic Muted" : "Mic Live");
                break;
            }
            case "power_plan":
            {
                string plan = App.SystemControl.CyclePowerPlan();
                app?.ShowNotchToast("Power Plan", plan);
                break;
            }
            case "snap:left": WindowSnapService.SnapWindow(targetHwnd, SnapLayout.LeftHalf); break;
            case "snap:right": WindowSnapService.SnapWindow(targetHwnd, SnapLayout.RightHalf); break;
            case "snap:center": WindowSnapService.SnapWindow(targetHwnd, SnapLayout.CenterLarge); break;
            case "snap:center70": WindowSnapService.SnapWindow(targetHwnd, SnapLayout.Center70); break;
            case "snap:third_l": WindowSnapService.SnapWindow(targetHwnd, SnapLayout.LeftThird); break;
            case "snap:third_c": WindowSnapService.SnapWindow(targetHwnd, SnapLayout.CenterThird); break;
            case "snap:third_r": WindowSnapService.SnapWindow(targetHwnd, SnapLayout.RightThird); break;
            case "snap:max": WindowSnapService.SnapWindow(targetHwnd, SnapLayout.Maximize); break;
            case "snap:tl": WindowSnapService.SnapWindow(targetHwnd, SnapLayout.TopLeft); break;
            case "snap:tr": WindowSnapService.SnapWindow(targetHwnd, SnapLayout.TopRight); break;
            case "snap:bl": WindowSnapService.SnapWindow(targetHwnd, SnapLayout.BottomLeft); break;
            case "snap:br": WindowSnapService.SnapWindow(targetHwnd, SnapLayout.BottomRight); break;
            case "snap:nextmon":
            {
                if (!WindowSnapService.MoveWindowToNextMonitor(targetHwnd))
                    app?.ShowNotchToast("Displays", "Only one display detected");
                break;
            }
            case "mute":
            {
                bool next = !App.SystemControl.GetMuted();
                App.SystemControl.SetMuted(next);
                app?.ShowNotchToast("Audio", next ? "Muted" : "Unmuted");
                break;
            }
            case "gaming":
            {
                App.GamingMode.ManualOverride = !App.GamingMode.ManualOverride;
                App.Settings.SaveToDisk();
                app?.ShowNotchToast("Gaming Mode", App.GamingMode.ManualOverride ? "Enabled" : "Disabled");
                break;
            }
            case "taskbar":
            {
                App.Taskbar.HideTaskbar = !App.Taskbar.HideTaskbar;
                App.Settings.SaveToDisk();
                break;
            }
            case "caffeine":
            {
                bool active = App.KeepAwake.Toggle();
                app?.ShowNotchToast("Keep Awake", active ? "Active (Indefinite)" : "Off");
                break;
            }
            case "caffeine:60":
            {
                App.KeepAwake.Enable(KeepAwakeDuration.Hours1);
                app?.ShowNotchToast("Keep Awake", "Active for 1 hour");
                break;
            }
            case "copy_ip":
            {
                string? ip = App.SystemControl.GetPrimaryLocalIpAddress();
                if (!string.IsNullOrWhiteSpace(ip))
                {
                    var pkg = new DataPackage();
                    pkg.SetText(ip);
                    Clipboard.SetContent(pkg);
                    app?.ShowNotchToast("Copied Local IP", ip);
                }
                else
                {
                    app?.ShowNotchToast("Local IP", "No active IPv4 adapter found");
                }
                break;
            }
            case "capture_privacy":
            {
                App.Settings.ExcludeNotchFromCapture = !App.Settings.ExcludeNotchFromCapture;
                app?.ShowNotchToast("Notch Capture Privacy", App.Settings.ExcludeNotchFromCapture ? "Hidden from captures" : "Visible in captures");
                break;
            }
            case "win_theme":
            {
                bool isLight = App.SystemControl.ToggleWindowsAppTheme();
                app?.ShowNotchToast("Windows Theme", isLight ? "Switched to Light Mode" : "Switched to Dark Mode");
                break;
            }
            case "task_manager":
            {
                using var _ = Process.Start(new ProcessStartInfo("taskmgr.exe") { UseShellExecute = true });
                break;
            }
            case "sound_settings":
            {
                using var _ = Process.Start(new ProcessStartInfo("ms-settings:sound") { UseShellExecute = true });
                break;
            }
            case "restart_explorer":
            {
                app?.ShowNotchToast("Explorer", "Restarting Windows Explorer...");
                _ = Task.Run(() => App.SystemControl.RestartExplorer());
                break;
            }
            case "lock":
                App.SystemControl.LockWorkstation();
                break;
            case "empty_bin":
                _ = App.RecycleBin.EmptyAsync();
                app?.ShowNotchToast("Recycle Bin", "Emptied");
                break;
            case "power:balanced":
            case "power:high":
            case "power:saver":
            {
                string plan = payload["power:".Length..];
                var (_, msg) = App.SystemControl.SetPowerPlan(plan);
                app?.ShowNotchToast("Power Plan", msg);
                break;
            }
            case "open_scripts":
            {
                Directory.CreateDirectory(ScriptAndSnippetService.ScriptsDirectory);
                using var _ = Process.Start(new ProcessStartInfo(ScriptAndSnippetService.ScriptsDirectory) { UseShellExecute = true });
                break;
            }
            case "pick_color":
            {
                var (ok, hex, msg) = App.SystemControl.SampleCursorColorHex();
                if (ok && !string.IsNullOrEmpty(hex))
                {
                    var pkg = new DataPackage();
                    pkg.SetText(hex);
                    Clipboard.SetContent(pkg);
                }
                app?.ShowNotchToast(ok ? $"Color {hex}" : "Color Picker", msg);
                break;
            }
            case "media_block_current":
            {
                string srcApp = App.Media.Current.SourceAppId;
                if (!string.IsNullOrWhiteSpace(srcApp))
                {
                    var next = App.Media.BlockedApps.ToList();
                    if (!next.Contains(srcApp, StringComparer.OrdinalIgnoreCase)) next.Add(srcApp);
                    App.Media.SetBlockedApps(next);
                    app?.ShowNotchToast("Media Filter", $"Ignored {srcApp}");
                }
                else
                {
                    app?.ShowNotchToast("Media Filter", "No active media app to ignore");
                }
                break;
            }
            case "media_clear_blocked":
            {
                App.Media.SetBlockedApps([]);
                app?.ShowNotchToast("Media Filter", "Cleared ignored media apps");
                break;
            }
            default:
            {
                if (payload.StartsWith("openpath:", StringComparison.Ordinal))
                {
                    string p = payload["openpath:".Length..];
                    using var _ = Process.Start(new ProcessStartInfo(p) { UseShellExecute = true });
                }
                else if (payload.StartsWith("ssh:", StringComparison.Ordinal))
                {
                    string alias = payload["ssh:".Length..];
                    try
                    {
                        using var _ = Process.Start(new ProcessStartInfo("wt.exe") { UseShellExecute = true, ArgumentList = { "ssh", alias } });
                    }
                    catch
                    {
                        using var _ = Process.Start(new ProcessStartInfo("ssh.exe") { UseShellExecute = true, ArgumentList = { alias } });
                    }
                }
                else if (payload.StartsWith("vscode:", StringComparison.Ordinal))
                {
                    string folder = payload["vscode:".Length..];
                    using var _ = Process.Start(new ProcessStartInfo("code") { UseShellExecute = true, ArgumentList = { folder } });
                }
                else if (payload.StartsWith("snippet:", StringComparison.Ordinal))
                {
                    string tpl = payload["snippet:".Length..];
                    string clip = App.ClipboardHistory.Entries.FirstOrDefault()?.FullContent ?? string.Empty;
                    string expanded = ScriptAndSnippetService.ExpandSnippetTemplate(tpl, clip);
                    var pkg = new DataPackage();
                    pkg.SetText(expanded);
                    Clipboard.SetContent(pkg);
                    app?.ShowNotchToast("Snippet Copied", expanded.Length > 48 ? expanded[..47] + "…" : expanded);
                }
                else if (payload.StartsWith("copy:", StringComparison.Ordinal))
                {
                    string val = payload["copy:".Length..];
                    var pkg = new DataPackage();
                    pkg.SetText(val);
                    Clipboard.SetContent(pkg);
                    app?.ShowNotchToast("Copied", val);
                }
                else if (payload.StartsWith("wt_profile:", StringComparison.Ordinal))
                {
                    string profileName = payload["wt_profile:".Length..];
                    using var _ = Process.Start(new ProcessStartInfo("wt.exe")
                    {
                        UseShellExecute = true,
                        ArgumentList = { "-p", profileName }
                    });
                }
                else if (payload.StartsWith("adguard:", StringComparison.Ordinal))
                {
                    string action = payload["adguard:".Length..];
                    _ = Task.Run(async () =>
                    {
                        string pwd = SettingsService.LoadAdGuardPassword();
                        var (_, msg) = action switch
                        {
                            "pause:5" => await AdGuardHomeService.SetProtectionAsync(App.Settings.AdGuardHomeUrl, App.Settings.AdGuardHomeUsername, pwd, enabled: false, pauseMinutes: 5),
                            "pause:30" => await AdGuardHomeService.SetProtectionAsync(App.Settings.AdGuardHomeUrl, App.Settings.AdGuardHomeUsername, pwd, enabled: false, pauseMinutes: 30),
                            _ => await AdGuardHomeService.SetProtectionAsync(App.Settings.AdGuardHomeUrl, App.Settings.AdGuardHomeUsername, pwd, enabled: true)
                        };
                        DispatcherQueue.TryEnqueue(() => app?.ShowNotchToast("AdGuard Home", msg));
                    });
                }
                else if (payload.StartsWith("kill_pid:", StringComparison.Ordinal))
                {
                    if (int.TryParse(payload["kill_pid:".Length..], out int pid))
                    {
                        var (_, msg) = PortProcessService.TerminateProcess(pid);
                        app?.ShowNotchToast("Process", msg);
                    }
                }
                else if (payload.StartsWith("script:", StringComparison.Ordinal))
                {
                    string scriptPath = payload["script:".Length..];
                    var script = App.ScriptsAndSnippets.GetScripts().FirstOrDefault(s => s.FilePath.Equals(scriptPath, StringComparison.OrdinalIgnoreCase));
                    if (script is not null)
                    {
                        var (_, msg) = ScriptAndSnippetService.ExecuteScript(script);
                        app?.ShowNotchToast("Script", msg);
                    }
                }
                break;
            }
        }
    }
}
