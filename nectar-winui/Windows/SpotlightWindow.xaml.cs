using Nectar.WinUI.Services.Integrations;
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
    private List<PaletteItem>? _cachedPackagedApps;
    private bool _packagedAppsIndexing;
    private List<LocalFileEntry> _cachedLocalFiles = [];
    private bool _localFilesIndexing;
    private DateTimeOffset _lastLocalFileIndexUtc = DateTimeOffset.MinValue;
    private readonly WindowsSearchFrecency _frecency = new();
    private bool _frecencyLoaded;
    private static readonly string FrecencyCachePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Nectar", "search_frecency.json");
    private List<PaletteItem>? _cachedCatalog;
    private readonly Dictionary<string, DockItem> _windowIconItems = new(StringComparer.Ordinal);
    private Dictionary<string, global::Windows.Storage.Streams.RandomAccessStreamReference> _packagedLogos = new(StringComparer.Ordinal);
    private readonly WeightedLruCache<string, Microsoft.UI.Xaml.Media.Imaging.BitmapImage> _packagedIconCache = new(64, 4 * 1024 * 1024, StringComparer.Ordinal);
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
        _glassChrome = GlassChromeHelper.Attach(
            PaletteSurface,
            RootGrid,
            PaletteSheenOverlay,
            null,
            isLightTheme: DisplayMotionHelper.ResolveEffectiveTheme(App.Settings.CurrentPreset) == ElementTheme.Light,
            lightweightMode: App.GamingMode.IsActive || App.StreamingMode.IsActive);
        Closed += (_, _) => _glassChrome?.Dispose();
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
            _acrylicController = new DesktopAcrylicController();
            DisplayMotionHelper.ApplyLiquidGlassMaterial(
                _acrylicController,
                _backdropConfig,
                App.Settings.CurrentPreset,
                useDockSurface: false,
                lightweightMode: App.GamingMode.IsActive || App.StreamingMode.IsActive);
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
            DisplayMotionHelper.ApplyLiquidGlassMaterial(
                _acrylicController,
                _backdropConfig,
                spec,
                useDockSurface: false,
                lightweightMode: App.GamingMode.IsActive || App.StreamingMode.IsActive);
        }

        if (PaletteSurface is not null)
        {
            bool isLight = DisplayMotionHelper.ResolveEffectiveTheme(spec) == ElementTheme.Light;
            PaletteSurface.Background = new SolidColorBrush(spec.NotchSurfaceFill);
            _glassChrome?.UpdateState(isLight, App.GamingMode.IsActive || App.StreamingMode.IsActive);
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
            (Application.Current as App)?.RevealDockForSearch();
            EnsureFrecencyLoaded();
            EnsureStartMenuIndexed();
            EnsurePackagedAppsIndexedAsync();
            EnsureLocalFilesIndexedAsync();
            _cachedCatalog = BuildCatalog();
            _isVisible = true;
            _beforeGuide="";
            _guidePage = 0;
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

            bool initializeShow = !Win32InteropHelper.IsWindowVisible(_hwnd);
            Win32InteropHelper.ShowWindow(_hwnd, Win32InteropHelper.SW_SHOW);
            Win32InteropHelper.SetForegroundWindow(_hwnd);
            _paletteAnimGen++;
            PlayOpenAnimation(initializeShow);

            SearchBox.Focus(FocusState.Programmatic);
            SearchBox.Select(SearchBox.Text.Length, 0);
            DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
            {
                if (_isVisible) SearchBox.Focus(FocusState.Programmatic);
            });
        });
    }

    private int _paletteAnimGen;
    private GlassChromeAttachment? _glassChrome;
    private int _lastRgnX = int.MinValue;
    private int _lastRgnY = int.MinValue;
    private int _lastRgnW;
    private int _lastRgnH;
    private int _lastRgnRad;

    public void HidePalette()
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            if (!_isVisible) return;
            _isVisible = false;
            int gen = ++_paletteAnimGen;
            var timing = DisplayMotionHelper.QueryPrimaryDisplayTiming();
            if (timing.ReducedMotionEnabled || App.GamingMode.IsActive)
            {
                FinishHidingPalette();
                return;
            }
            try
            {
                var visual = ElementCompositionPreview.GetElementVisual(PaletteSurface);
                var compositor = visual.Compositor;
                var dur = DisplayMotionHelper.ComputeTransitionDuration(TimeSpan.FromMilliseconds(130), timing);
                var ease = compositor.CreateCubicBezierEasingFunction(new Vector2(0.4f, 0f), new Vector2(1f, 1f));
                var batch = compositor.CreateScopedBatch(CompositionBatchTypes.Animation);

                var scaleAnim = compositor.CreateVector3KeyFrameAnimation();
                scaleAnim.InsertKeyFrame(1f, new Vector3(0.96f, 0.96f, 1f), ease);
                scaleAnim.Duration = dur;

                var offsetAnim = compositor.CreateVector3KeyFrameAnimation();
                offsetAnim.InsertKeyFrame(1f, new Vector3(0f, 12f, 0f), ease);
                offsetAnim.Duration = dur;

                var opacityAnim = compositor.CreateScalarKeyFrameAnimation();
                opacityAnim.InsertKeyFrame(1f, 0f, ease);
                opacityAnim.Duration = dur;

                visual.StartAnimation("Scale", scaleAnim);
                visual.StartAnimation("Translation", offsetAnim);
                visual.StartAnimation("Opacity", opacityAnim);
                batch.Completed += (_, _) =>
                {
                    if (gen == _paletteAnimGen && !_isVisible)
                    {
                        FinishHidingPalette();
                    }
                };
                batch.End();
            }
            catch
            {
                FinishHidingPalette();
            }
        });
    }

    private void FinishHidingPalette()
    {
        Win32InteropHelper.ShowWindow(_hwnd, Win32InteropHelper.SW_HIDE);
        ResultsPanel.Children.Clear();
        _rowContainers.Clear();
        _currentResults = Array.Empty<PaletteItem>();
        _cachedCatalog = null;
        _windowIconItems.Clear();
        _beforeGuide = "";
        _suppressTextChanged = true;
        try { SearchBox.Text = ""; }
        finally { _suppressTextChanged = false; }
    }

#if CI_SMOKE || DEBUG
    internal bool SmokeQueryVisible(string query, string payload) =>
        _isVisible && SearchBox.Text == query && _currentResults.Any(item => item.Payload == payload);
    internal bool SmokeResultsReleased => !_isVisible && _currentResults.Count == 0 &&
        _rowContainers.Count == 0 && _cachedCatalog is null;
#endif

    private void PlayOpenAnimation(bool initializeShow)
    {
        MotionKit.AnimateSurfaceEnter(PaletteSurface, new Vector3(0f, 10f, 0f), fromScale: 0.96f, initialize: initializeShow, originY: 1f);
    }

    private void PositionCentered()
    {
        IntPtr targetHwnd = _lastExternalHwnd != IntPtr.Zero ? _lastExternalHwnd : _hwnd;
        double scale = (Win32InteropHelper.GetDpiForWindow(targetHwnd) is > 0 and var d ? d / 96.0 : 1.0);
        var mon = Win32InteropHelper.GetPrimaryMonitorInfo(targetHwnd);

        int rows = Math.Max(1, _currentResults.Count);
        double heightDip = BaseHeightDip + (rows * RowHeightDip);
        int wPx = (int)Math.Round(PaletteWidthDip * scale);
        int hPx = (int)Math.Round(heightDip * scale);

        const double DockHeightDip = 66.0;
        const double DockGapDip = 10.0;
        int dockTopPx = (Application.Current as App)?.GetDockTopPx() ?? 0;
        int anchorBottomPx = (dockTopPx > mon.rcMonitor.Top && dockTopPx < mon.rcMonitor.Bottom)
            ? dockTopPx - (int)Math.Round(DockGapDip * scale)
            : mon.rcMonitor.Bottom - (int)Math.Round((DockHeightDip + DockGapDip) * scale);
        var fit = PalettePlacement.Fit(mon.rcWork.Left, mon.rcWork.Top, mon.rcWork.Right, mon.rcWork.Bottom,
            wPx, hPx, anchorBottomPx, (int)Math.Round(8 * scale));
        int xPx = fit.X, yPx = fit.Y;
        wPx = fit.Width;
        hPx = fit.Height;

        int rPx = Math.Min((int)Math.Round(36.0 * scale), Math.Min(wPx, hPx));
        if (xPx != _lastRgnX || yPx != _lastRgnY || wPx != _lastRgnW || hPx != _lastRgnH)
        {
            Win32InteropHelper.SetWindowPos(
                _hwnd,
                Win32InteropHelper.HWND_TOPMOST,
                xPx, yPx, wPx, hPx,
                Win32InteropHelper.SWP_NOACTIVATE);
            _lastRgnX = xPx;
            _lastRgnY = yPx;
        }
        if (wPx != _lastRgnW || hPx != _lastRgnH || rPx != _lastRgnRad)
        {
            IntPtr rgn = Win32InteropHelper.CreateRoundRectRgn(0, 0, wPx + 1, hPx + 1, rPx, rPx);
            Win32InteropHelper.ApplyWindowRegion(_hwnd, rgn, true);
            _lastRgnW = wPx;
            _lastRgnH = hPx;
            _lastRgnRad = rPx;
        }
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

    private void EnsureFrecencyLoaded()
    {
        if (_frecencyLoaded) return;
        _frecencyLoaded = true;
        try
        {
            if (File.Exists(FrecencyCachePath))
            {
                _frecency.LoadFromJson(File.ReadAllText(FrecencyCachePath));
            }
        }
        catch { }
    }

    private void SaveFrecencyAsync()
    {
        string json = _frecency.SerializeJson();
        _ = Task.Run(() =>
        {
            try
            {
                string? dir = Path.GetDirectoryName(FrecencyCachePath);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                File.WriteAllText(FrecencyCachePath, json);
            }
            catch { }
        });
    }

    private void EnsurePackagedAppsIndexedAsync()
    {
        if (_cachedPackagedApps is not null || _packagedAppsIndexing) return;
        _packagedAppsIndexing = true;
        _ = Task.Run(async () =>
        {
            var found = new List<PaletteItem>();
            var logos = new Dictionary<string, global::Windows.Storage.Streams.RandomAccessStreamReference>(StringComparer.Ordinal);
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                var pm = new global::Windows.Management.Deployment.PackageManager();
                foreach (var pkg in pm.FindPackagesForUser(string.Empty))
                {
                    if (pkg.IsFramework || pkg.IsResourcePackage) continue;
                    IReadOnlyList<global::Windows.ApplicationModel.Core.AppListEntry> entries;
                    try
                    {
                        entries = await pkg.GetAppListEntriesAsync();
                    }
                    catch
                    {
                        continue;
                    }

                    foreach (var entry in entries)
                    {
                        string displayName = entry.DisplayInfo?.DisplayName?.Trim() ?? string.Empty;
                        string aumid = entry.AppUserModelId ?? string.Empty;
                        if (string.IsNullOrWhiteSpace(displayName) || string.IsNullOrWhiteSpace(aumid)) continue;
                        if (!seen.Add(displayName)) continue;

                        found.Add(new PaletteItem(
                            Id: $"uwp:{aumid}",
                            Title: displayName,
                            Subtitle: "Windows App",
                            Glyph: "",
                            Kind: PaletteItemKind.App,
                            Badge: "App",
                            Payload: $@"shell:AppsFolder\{aumid}"));
                        try
                        {
                            if (entry.DisplayInfo?.GetLogo(new global::Windows.Foundation.Size(32, 32)) is { } logo)
                                logos[$"uwp:{aumid}"] = logo;
                        }
                        catch { }
                        if (found.Count >= 180) break;
                    }
                    if (found.Count >= 180) break;
                }
            }
            catch (Exception ex)
            {
                Win32InteropHelper.Log($"SpotlightWindow.EnsurePackagedAppsIndexedAsync skipped: {ex.Message}");
            }

            DispatcherQueue.TryEnqueue(() =>
            {
                _cachedPackagedApps = found;
                _packagedLogos = logos;
                _packagedAppsIndexing = false;
                if (_isVisible)
                {
                    _cachedCatalog = BuildCatalog();
                    RefreshResults(SearchBox.Text);
                }
            });
        });
    }

    private void EnsureLocalFilesIndexedAsync()
    {
        var now = DateTimeOffset.UtcNow;
        if (_localFilesIndexing || (now - _lastLocalFileIndexUtc) < TimeSpan.FromSeconds(60))
        {
            return;
        }
        _localFilesIndexing = true;
        _lastLocalFileIndexUtc = now;

        _ = Task.Run(() =>
        {
            var roots = new List<string>(6);
            void AddIfExists(string? p)
            {
                if (!string.IsNullOrWhiteSpace(p) && Directory.Exists(p)) roots.Add(p);
            }

            string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            AddIfExists(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory));
            AddIfExists(Path.Combine(userProfile, "Downloads"));
            AddIfExists(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments));
            AddIfExists(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures));
            AddIfExists(Environment.GetFolderPath(Environment.SpecialFolder.MyVideos));
            AddIfExists(Environment.GetEnvironmentVariable("OneDrive"));

            List<LocalFileEntry> indexed;
            try { indexed = WindowsSearchEngine.IndexLocalFiles(roots, maxDepth: 2, maxFiles: 600); }
            catch (Exception ex)
            {
                Win32InteropHelper.Log($"Local file indexing unavailable: {ex.GetType().Name}");
                indexed = [];
            }
            DispatcherQueue.TryEnqueue(() =>
            {
                _localFilesIndexing = false;
                _cachedLocalFiles = indexed;
                if (_isVisible && !string.IsNullOrWhiteSpace(SearchBox.Text))
                {
                    RefreshResults(SearchBox.Text);
                }
            });
        });
    }

    private List<PaletteItem> BuildCatalog()
    {
        var catalog = new List<PaletteItem>(96);
        _windowIconItems.Clear();

        // 1. Live running windows
        try
        {
            foreach (var win in App.Dock.GetAltTabWindows())
            {
                string exeName = string.IsNullOrEmpty(win.ExecutablePath)
                    ? "Running window"
                    : Path.GetFileNameWithoutExtension(win.ExecutablePath);
                string id = $"win:{win.Hwnd}";
                _windowIconItems[id] = new DockItem(id, win.Title, win.Hwnd, win.ExecutablePath, "\uE737", false, true, false, win.ExecutablePath);
                catalog.Add(new PaletteItem(
                    Id: id,
                    Title: win.Title,
                    Subtitle: $"Switch to {exeName}",
                    Glyph: "\uE737",
                    Kind: PaletteItemKind.Window,
                    Badge: "Window",
                    Payload: win.Hwnd.ToInt64().ToString()));
            }
        }
        catch { }

        catalog.Add(new PaletteItem("act:share", "Share files…", "Choose files and open Windows Share", "\uE72D", PaletteItemKind.Action, "Files", "share_files"));
        catalog.Add(new PaletteItem("act:notch_alerts", "Notifications & alerts", "See recent messages and notifications", "\uEA8F", PaletteItemKind.Action, "Notch", "tab:6"));
        catalog.Add(new PaletteItem("act:notch_calendar", "Calendar & agenda", "View upcoming events", "\uE787", PaletteItemKind.Action, "Notch", "tab:7"));
        foreach (var (prefix, title) in new[] {
            ("f","Search files with Everything"), ("bm","Browser bookmarks"), ("code","VS Code projects"),
            ("snip","Text snippets"), ("ql","Quick links"), ("game","Playnite games"),
            ("dc","Discord channels"), ("ts","Tailscale devices"), ("wt","Windows Terminal profiles"),
            ("ssh","SSH hosts"), ("port","Listening ports"), ("kill","Find a running process"),
            ("sunshine","Sunshine streaming"), ("adguard","AdGuard Home"),
            ("meet","Google Meet controls"), ("obs","Obsidian daily note"), ("todo","Todoist"),
            ("gtask","Google Tasks"), ("cal","Create a Google Calendar event"), ("fig","Figma"), ("unity","Unity projects") })
            catalog.Add(new PaletteItem("act:search:"+prefix, title, $"Open search · shortcut: {prefix} ",
                "\uE721", PaletteItemKind.Action, "Search", "search:"+prefix));

        foreach (var (key,title,tip) in new[] {
            ("peek","Quick Look file previews","Preview text and images with Space in Explorer"),
            ("locate","Find my pointer","Shake the mouse to highlight the cursor"),
            ("movebehind","Move background windows","Hold Ctrl+Alt+F10 to move a window without focusing it"),
            ("levels","Remember app volume","Restore Nectar mixer levels when apps return"),
            ("spring","Drag through the Dock","Hover over an app to reveal its windows"),
            ("draw","Draw on the screen","Enable Ctrl+Alt+F8 to zoom and draw arrows"),
            ("magnet","Magnetic window edges","Enable alignment as you drag windows"),
            ("repeat","Repeat the last screenshot","Enable Ctrl+Alt+F9 to snip the same area again"),
            ("save","Jump to a Save As folder","Enable folder drops beside supported Save As dialogs"),
            ("explorer","Explorer right-click menu","Set up Nectar actions on files and folders") })
            catalog.Add(new PaletteItem("act:setup:"+key,title,tip,"\uE713",PaletteItemKind.Action,"Set up","gesture:"+key));

        catalog.Add(new PaletteItem("act:undo","Undo last Nectar change","Restore a file move, rename, snap or glass style","\uE7A7",PaletteItemKind.Action,"Undo","undo_change"));
        catalog.Add(new PaletteItem("act:desktop","Show or restore desktop","Run again to bring your windows back","\uE7F4",PaletteItemKind.Action,"Windows","show_desktop"));
        catalog.Add(new PaletteItem("act:reopen","Reopen closed Explorer folder",ExplorerTools.History?"Restore the last closed folder this session":"Enable folder history in Shortcuts","\uE8B7",PaletteItemKind.Action,"Files","reopen_folder"));
        catalog.Add(new PaletteItem("act:tour","Get started with Nectar","Welcome, setup and interactive gesture practice","\uE897",PaletteItemKind.Action,"Help","tools:Welcome"));
        catalog.Add(new PaletteItem("act:setup_checklist","Integration setup","Connect BlueBubbles, Find My, NekoDrop, FanControl and SignalRGB","\uE713",PaletteItemKind.Action,"Settings","integration_checklist"));
        catalog.Add(new PaletteItem("act:checks","Run performance checks","Open diagnostics for CPU, memory and window recovery","\uE9D9",PaletteItemKind.Action,"Settings","session_dashboard"));
        // 2. Built-in Nectar & Windows shell actions
        catalog.Add(new PaletteItem("act:notch_status", "Notch: Status & Weather", "Open expanded Status overview", "\uE706", PaletteItemKind.Action, "Notch", "tab:0"));
        catalog.Add(new PaletteItem("act:notch_media", "Notch: Media & Audio Output", "Play, pause or switch speakers", "\uE8D6", PaletteItemKind.Action, "Notch", "tab:1"));
        catalog.Add(new PaletteItem("act:notch_controls", "Notch: Controls & Hardware", "Wi-Fi, Bluetooth, FanControl, SignalRGB", "\uE713", PaletteItemKind.Action, "Notch", "tab:2"));
        catalog.Add(new PaletteItem("act:notch_clips", "Notch: Clipboard History", "Browse recent text, links & files", "\uE8C8", PaletteItemKind.Action, "Notch", "tab:3"));
        catalog.Add(new PaletteItem("act:notch_focus", "Notch: Focus Timer", "Open Pomodoro ring & DND session", "\uE916", PaletteItemKind.Action, "Notch", "tab:4"));
        catalog.Add(new PaletteItem("act:notch_drop", "AirDrop & nearby devices", "Drag files to the notch to send with NekoDrop", "\uE898", PaletteItemKind.Action, "Notch", "tab:5"));
        catalog.Add(new PaletteItem("act:notch_phone", "Notch: Phone Mirroring", "Open iPhone Link tab", "\uE8EA", PaletteItemKind.Action, "Notch", $"tab:{(int)IslandTab.Phone}"));

        catalog.Add(new PaletteItem("act:settings", "Nectar Settings", "Configure hotkeys, glass, integrations & dock", "\uE713", PaletteItemKind.Action, "Action", "settings"));
        catalog.Add(new PaletteItem("act:findmy", "Find My", "Locate Apple devices & AirTags via Mac BlueBubbles server", "\uE707", PaletteItemKind.Action, "Action", "findmy"));
        catalog.Add(new PaletteItem("act:volume", "Volume Flyout & App Mixer", "Toggle left-edge audio capsule", "\uE767", PaletteItemKind.Action, "Action", "volume"));
        catalog.Add(new PaletteItem("act:mute", "Toggle System Mute", "Mute or unmute default audio output", "\uE74F", PaletteItemKind.Action, "System", "mute"));
        catalog.Add(new PaletteItem("act:mic_mute", "Toggle Microphone Mute", "Hardware mute/unmute default capture mic", "\uE720", PaletteItemKind.Action, "Audio", "mic_mute"));
        catalog.Add(new PaletteItem("act:power_plan", $"Power Plan: Cycle ({App.SystemControl.GetActivePowerPlanName()})", "Switch Windows Power Saver / Balanced / High Performance", "\uE945", PaletteItemKind.Action, "Power", "power_plan"));
        foreach (var (tab, title, description) in new[]
        {
            ("Files","Nectar Files","Browse smart folders, paste screenshots or move copied files"),
            ("Basket","File Basket","Attach files from several folders together"),
            ("Sort","Sort Downloads","Review suggestions and undo moves"),
            ("Park","Park Window","Minimize until a completion phrase appears"),
            ("Keys","Shortcut Conflicts","Import keys, enable zoom arrows and Explorer right-click actions")
        })
            catalog.Add(new PaletteItem("act:tools"+tab,title,description,"\uE8B7",PaletteItemKind.Action,"Desktop","tools:"+tab));
        catalog.Add(new PaletteItem("act:radial_ring", "Radial file ring", "Choose an action, then pick a file to share, convert or zip", "\uE9D9", PaletteItemKind.Action, "Drop", "radial_ring"));
        catalog.Add(new PaletteItem("act:brightness_flyout", "Brightness & extra dimming", "Adjust brightness, refresh rate or monitor input", "\uE706", PaletteItemKind.Action, "Display", "brightness_flyout"));
        catalog.Add(new PaletteItem("act:reset_veil", "Turn off extra dimming", "Restore normal screen brightness", "\uE708", PaletteItemKind.Action, "Display", "reset_veil"));
        catalog.Add(new PaletteItem("act:capture_snip", "Snip to Drop (Screenshot)", "Drag to select an area. Hold Space to move it before releasing.", "\uE722", PaletteItemKind.Action, "Capture", "capture_snip"));
        catalog.Add(new PaletteItem("act:google_lens_app", "Google Lens & AI Mode (Google App)", "Open Google App for Windows (built-in Lens & AI Mode) or Snip-to-Lens", "\uE721", PaletteItemKind.Action, "Capture", "google_lens_app"));
        catalog.Add(new PaletteItem("act:capture_lens", "Snip to Google Lens", "Drag over any region to copy & search on Google Lens", "\uE722", PaletteItemKind.Action, "Capture", "capture_lens"));
        catalog.Add(new PaletteItem("act:pet_izzy", "Pet Izzy (Notch Cat)", "Say hi to Izzy perched on the Notch", "\uEB51", PaletteItemKind.Action, "Companion", "pet_izzy"));
        catalog.Add(new PaletteItem("act:focus_dimmer", "Toggle focus dimming", "Dim background windows behind the active app", "\uE708", PaletteItemKind.Action, "Focus", "focus_dimmer"));
        catalog.Add(new PaletteItem("act:usb_eject", "Safe-Eject Latest USB Drive", "Lock, dismount, and safely eject connected removable media", "\uE836", PaletteItemKind.Action, "Hardware", "usb_eject"));
        catalog.Add(new PaletteItem("act:dictate", "Toggle Island Dictation (Local Whisper)", "Start/stop 16kHz local speech-to-text dictation", "\uE720", PaletteItemKind.Action, "AI", "dictate"));
        catalog.Add(new PaletteItem("act:shake_shelf", "Toggle shake to open the file ring", "Shake while dragging a file to see actions", "\uE7C2", PaletteItemKind.Action, "Spatial", "shake_shelf"));
        catalog.Add(new PaletteItem("act:vector_left", "Cycle left window size", "Snap left at 50%, 66% or 33% with each press", "\uE76B", PaletteItemKind.Action, "Window", "vector_left"));
        catalog.Add(new PaletteItem("act:vector_right", "Cycle right window size", "Snap right at 50%, 66% or 33% with each press", "\uE76C", PaletteItemKind.Action, "Window", "vector_right"));
        catalog.Add(new PaletteItem("act:paste_stack_toggle", "Toggle paste queue", "Keep copied items in order for pasting", "\uE77F", PaletteItemKind.Action, "Clipboard", "paste_stack_toggle"));
        catalog.Add(new PaletteItem("act:paste_stack_pop", "Copy next queued item", "Load the next queued Paste Stack item into the clipboard", "\uE74A", PaletteItemKind.Action, "Clipboard", "paste_stack_pop"));
        catalog.Add(new PaletteItem("act:clipboard_pause", "Pause / Resume Clipboard Recording", "Temporarily pause clipboard history capture", "\uE769", PaletteItemKind.Action, "Clipboard", "clipboard_pause"));
        catalog.Add(new PaletteItem("act:capture_ocr", "OCR Text from Screen", "Drag over any region to extract & copy text offline", "\uE8D2", PaletteItemKind.Action, "Capture", "capture_ocr"));
        catalog.Add(new PaletteItem("act:smart_lens", "Smart Lens (OCR + Currency, Units, Time, Color, Clean URL)", "Drag over any screen region for offline OCR & instant smart conversions", "\uE721", PaletteItemKind.Action, "Capture", "smart_lens"));
        catalog.Add(new PaletteItem("act:smart_lens_redact", "Smart Lens Redact (Pixelate & Copy Region)", "Drag over sensitive info to mosaic-blur, copy, and stage to Drop", "\uE72E", PaletteItemKind.Action, "Capture", "smart_lens_redact"));
        catalog.Add(new PaletteItem("act:delete_last_screenshot", "Quick-Delete Last Used Screenshot", "Move the most recent caught screenshot or snip to Recycle Bin", "\uE74D", PaletteItemKind.Action, "Capture", "delete_last_screenshot"));
        catalog.Add(new PaletteItem("act:toggle_download_catcher", "Toggle new downloads and screenshots on the shelf", "Auto-stage new Downloads and Screenshots into the Island Drop shelf", "\uE896", PaletteItemKind.Action, "Drop", "toggle_download_catcher"));
        catalog.Add(new PaletteItem("act:toggle_auto_delete_screenshots", "Toggle recycling screenshots after dragging them out", "Automatically recycle screenshots right after dragging them out of Drop", "\uE74D", PaletteItemKind.Action, "Capture", "toggle_auto_delete_screenshots"));
        catalog.Add(new PaletteItem("act:wake_anchor_restore", "Restore Window Positions (Wake Anchor)", "Restore multi-monitor window positions from the latest Wake Anchor snapshot", "\uE7F4", PaletteItemKind.Action, "Window", "wake_anchor_restore"));
        catalog.Add(new PaletteItem("act:toggle_wake_anchor", "Toggle Wake Anchor (Auto-Restore on Wake)", "Enable or pause automatic window restoration after display sleep/wake", "\uE7F4", PaletteItemKind.Action, "Window", "toggle_wake_anchor"));
        catalog.Add(new PaletteItem("act:toggle_auto_mute_unplug", "Toggle Auto-Mute on Headphone Unplug", "Automatically mute fallback speakers when headphones or headset disconnect", "\uE74F", PaletteItemKind.Action, "Audio", "toggle_auto_mute_unplug"));
        catalog.Add(new PaletteItem("act:toggle_clean_copy", "Toggle Clean Copy (Strip Tracking URLs)", "Automatically remove utm_*, fbclid, gclid, and si params when copying links", "\uE71B", PaletteItemKind.Action, "Clipboard", "toggle_clean_copy"));
        catalog.Add(new PaletteItem("act:paste_plain_text", "Strip Clipboard Formatting (Plain Text)", "Convert rich text on the clipboard to clean unformatted plain text", "\uE8C8", PaletteItemKind.Action, "Clipboard", "paste_plain_text"));
        catalog.Add(new PaletteItem("act:file_locksmith", "Unlock Drop — Check What's Locking File", "Identify processes holding an open lock on the most recently copied file", "\uE785", PaletteItemKind.Action, "System", "file_locksmith"));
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

        // 5. Curated Windows 11 Settings (ms-settings:), System Admin tools & Power actions
        catalog.AddRange(WindowsSearchEngine.BuildWindowsSettingsCatalog());

        // 6. Lazily indexed Start Menu (.lnk) + Windows Store / MSIX / UWP apps (deduplicated by title)
        var seenAppTitles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (_cachedStartApps is not null)
        {
            foreach (var appItem in _cachedStartApps)
            {
                if (seenAppTitles.Add(appItem.Title)) catalog.Add(appItem);
            }
        }
        if (_cachedPackagedApps is not null)
        {
            foreach (var uwpItem in _cachedPackagedApps)
            {
                if (seenAppTitles.Add(uwpItem.Title)) catalog.Add(uwpItem);
            }
        }

        return catalog;
    }

    private static List<PaletteItem>? TryBuildPrefixResults(string query)
    {
        if (string.IsNullOrWhiteSpace(query)) return null;
        string trimmed = query.Trim();

        if (trimmed.Equals("f", StringComparison.OrdinalIgnoreCase) && query.EndsWith(' '))
            return [new PaletteItem("hint:files", "Type a file name after f", "Search with Everything or press Enter to browse folders",
                "\uE8B7", PaletteItemKind.Action, "Files", "tools:Files")];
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

        // Opt-in Wave 25 Spotlight Integrations (meet, obs, todo, gtask, cal, fig, unity)
        if (trimmed.Equals("meet", StringComparison.OrdinalIgnoreCase) || trimmed.StartsWith("meet ", StringComparison.OrdinalIgnoreCase))
        {
            if (!App.Integrations.IsEnabled("google_meet"))
                return [new PaletteItem("int:meet:off", "Google Meet (Disabled)", "Enable in Settings → App catalog", "\uE717", PaletteItemKind.Action, "Set up", "setup:google_meet")];
            return
            [
                new PaletteItem("int:meet:jump", "Google Meet · Jump to Active Tab", "Switch straight to your active meeting tab", "\uE717", PaletteItemKind.Action, "Meet", "int:meet:jump_active_tab"),
                new PaletteItem("int:meet:hand", "Google Meet · Raise / Lower Hand", "Toggle hand via browser extension bridge", "\uE815", PaletteItemKind.Action, "Meet", "int:meet:raise_hand")
            ];
        }

        if (trimmed.Equals("obs", StringComparison.OrdinalIgnoreCase) || trimmed.StartsWith("obs ", StringComparison.OrdinalIgnoreCase))
        {
            if (!App.Integrations.IsEnabled("obsidian"))
                return [new PaletteItem("int:obs:off", "Obsidian Daily Note (Disabled)", "Enable and set Vault Path in Settings → App catalog", "\uE70F", PaletteItemKind.Action, "Set up", "setup:obsidian")];
            string thought = trimmed.Length > 3 ? trimmed[3..].Trim() : string.Empty;
            string preview = string.IsNullOrEmpty(thought) ? "Type: obs <timestamped thought>" : ObsidianDailyNoteEngine.FormatTimestampedThought(thought, DateTimeOffset.Now);
            return [new PaletteItem("int:obs:append", "Obsidian · Append to Today's Daily Note", preview, "\uE70F", PaletteItemKind.Action, "Obsidian", $"int:obs:{thought}")];
        }

        if (trimmed.Equals("todo", StringComparison.OrdinalIgnoreCase) || trimmed.StartsWith("todo ", StringComparison.OrdinalIgnoreCase))
        {
            if (!App.Integrations.IsEnabled("todoist"))
                return [new PaletteItem("int:todo:off", "Todoist Quick Capture (Disabled)", "Enable in Settings → App catalog", "\uE73E", PaletteItemKind.Action, "Set up", "setup:todoist")];
            string raw = trimmed.Length > 4 ? trimmed[4..].Trim() : string.Empty;
            var parsed = TodoistQuickCaptureEngine.ParseOneLine(raw);
            string sub = string.IsNullOrEmpty(parsed.Content)
                ? "Example: todo Buy resistors #Robotics tomorrow p1"
                : $"{parsed.Content}{(parsed.ProjectName is not null ? $" · #{parsed.ProjectName}" : "")}{(parsed.DueString is not null ? $" · {parsed.DueString}" : "")} · P{5 - parsed.ApiPriority}";
            return [new PaletteItem("int:todo:add", "Todoist · Capture Task", sub, "\uE73E", PaletteItemKind.Action, "Todoist", $"int:todo:{raw}")];
        }

        if (trimmed.Equals("gtask", StringComparison.OrdinalIgnoreCase) || trimmed.StartsWith("gtask ", StringComparison.OrdinalIgnoreCase))
        {
            if (!App.Integrations.IsEnabled("google_tasks"))
                return [new PaletteItem("int:gtask:off", "Google Tasks (Disabled)", "Enable in Settings → App catalog", "\uE762", PaletteItemKind.Action, "Set up", "setup:google_tasks")];
            string raw = trimmed.Length > 5 ? trimmed[5..].Trim() : string.Empty;
            string? clip = App.ClipboardHistory.Entries.FirstOrDefault()?.FullContent;
            var parsed = GoogleTasksSpotlightEngine.ParseCapture(raw, clip, App.Integrations.GetConfig("google_tasks").TargetPathOrId);
            string sub = string.IsNullOrEmpty(parsed.Title)
                ? "Type: gtask [@List] Follow-up (or uses latest clipboard text)"
                : $"List: {parsed.ListNameOrId} · {parsed.Title}";
            return [new PaletteItem("int:gtask:add", "Google Tasks · Add Follow-Up", sub, "\uE762", PaletteItemKind.Action, "Tasks", $"int:gtask:{raw}")];
        }

        if (trimmed.Equals("cal", StringComparison.OrdinalIgnoreCase) || trimmed.StartsWith("cal ", StringComparison.OrdinalIgnoreCase))
        {
            if (!App.Integrations.IsEnabled("google_calendar"))
                return [new PaletteItem("int:cal:off", "Google Calendar Create (Disabled)", "Enable in Settings → App catalog", "\uE787", PaletteItemKind.Action, "Set up", "setup:google_calendar")];
            string raw = trimmed.Length > 3 ? trimmed[3..].Trim() : string.Empty;
            var parsed = GoogleCalendarSpotlightEngine.ParseEventCommand(raw, DateTimeOffset.Now);
            string guestPart = parsed.Guests.Count > 0 ? $" · {parsed.Guests.Count} guest(s)" : string.Empty;
            string sub = string.IsNullOrEmpty(raw)
                ? "Example: cal Design Review tomorrow 3pm with alex@example.com"
                : $"{parsed.Title} · {parsed.Start:ddd h:mm tt}{guestPart}";
            return [new PaletteItem("int:cal:create", "Google Calendar · Create Event", sub, "\uE787", PaletteItemKind.Action, "Calendar", $"int:cal:{raw}")];
        }

        if (trimmed.Equals("fig", StringComparison.OrdinalIgnoreCase) || trimmed.StartsWith("fig ", StringComparison.OrdinalIgnoreCase))
        {
            if (!App.Integrations.IsEnabled("figma"))
                return [new PaletteItem("int:fig:off", "Figma Frames (Disabled)", "Enable & pin frames in Settings → App catalog", "\uE790", PaletteItemKind.Action, "Set up", "setup:figma")];
            string filter = trimmed.Length > 3 ? trimmed[3..].Trim() : string.Empty;
            var pins = FigmaSpotlightEngine.SearchFrames(FigmaSpotlightEngine.ParsePinnedFrames(App.Integrations.GetConfig("figma").TargetPathOrId), filter);
            if (pins.Count == 0)
                return [new PaletteItem("int:fig:empty", "Figma · No matching pinned frames", "Add pinned frames in Settings → Integrations (Name | URL)", "\uE790", PaletteItemKind.Action, "Figma", "settings")];
            return pins.Take(MaxResults).Select(p => new PaletteItem(
                $"int:fig:{p.FileKey}:{p.NodeId}",
                $"Figma · {p.Name}",
                p.NodeId is not null ? $"Pinned frame ({p.NodeId})" : "Figma file",
                "\uE790",
                PaletteItemKind.Action,
                "Figma",
                $"url:{p.Url}")).ToList();
        }

        if (trimmed.Equals("unity", StringComparison.OrdinalIgnoreCase) || trimmed.StartsWith("unity ", StringComparison.OrdinalIgnoreCase))
        {
            if (!App.Integrations.IsEnabled("unity_hub"))
                return [new PaletteItem("int:unity:off", "Unity Hub Projects (Disabled)", "Enable in Settings → App catalog", "\uE7FC", PaletteItemKind.Action, "Set up", "setup:unity_hub")];
            string filter = trimmed.Length > 5 ? trimmed[5..].Trim() : string.Empty;
            var projects = App.Integrations.LoadUnityProjects()
                .Where(p => string.IsNullOrEmpty(filter) || p.Name.Contains(filter, StringComparison.OrdinalIgnoreCase))
                .Take(MaxResults)
                .ToList();
            if (projects.Count == 0)
                return [new PaletteItem("int:unity:none", "Unity Hub · No projects found", "Check Unity Hub projects-v1.json in Settings", "\uE7FC", PaletteItemKind.Action, "Unity", "settings")];
            return projects.Select(p => new PaletteItem(
                $"int:unity:{p.Name}",
                p.Name,
                p.IsEditorInstalled
                    ? $"Unity {p.EditorVersion} · Installed · Launch directly"
                    : $"Missing Unity {p.EditorVersion} · Click to install in Unity Hub",
                "\uE7FC",
                PaletteItemKind.Action,
                p.IsEditorInstalled ? p.EditorVersion : "Missing Editor",
                p.IsEditorInstalled ? $"int:unity_run:{p.EditorExecutablePath}|{p.ProjectPath}" : $"int:uri:{p.InstallDeepLink}")).ToList();
        }

        return null;
    }

#if CI_SMOKE || DEBUG
    internal void ExerciseGuide()
    {
        SearchBox.Text="sample";
        ToggleGuide();
        ToggleGuide();
        if(SearchBox.Text!="sample")throw new InvalidOperationException("Prior search lost");
        SearchBox.Text="? share";
        RefreshResults(SearchBox.Text);
        if(!_currentResults.Any(item=>item.Payload=="share_files"))throw new InvalidOperationException("Windows Share missing");
        foreach (var (query, payload) in new[] {
            ("spacebar preview", "gesture:peek"), ("move here", "tools:Files"),
            ("hotkey conflicts", "tools:Keys"), ("connect services", "integration_checklist"),
            ("notification center", "tab:6"), ("monitor reconnect", "wake_anchor_restore") })
        {
            SearchBox.Text = "? " + query;
            RefreshResults(SearchBox.Text);
            if (!_currentResults.Any(item => item.Payload == payload))
                throw new InvalidOperationException("Missing action for " + query);
        }
        SearchBox.Text="? ";
        RefreshResults(SearchBox.Text);
        TurnPage(1);
        if(_guidePage!=1 || _currentResults.Count==0)throw new InvalidOperationException("Next page missing");
        ToggleGuide();
        if(Browsing)throw new InvalidOperationException("Cannot return to search");
    }
#endif
    private int _guidePage;
    private int _guidePages;
    private bool Browsing => SearchBox.Text.StartsWith('?');
    private void Browse_Click(object sender, RoutedEventArgs e) => ToggleGuide();
    private string _beforeGuide="";
    private void ToggleGuide()
    {
        if(!Browsing)_beforeGuide=SearchBox.Text;
        SearchBox.Text = Browsing ? _beforeGuide : "? ";
        FocusSearch();
    }
    private void FocusSearch()
    {
        SearchBox.Focus(FocusState.Programmatic);
        SearchBox.Select(SearchBox.Text.Length, 0);
    }
    private void PreviousPage_Click(object sender, RoutedEventArgs e) => TurnPage(-1);
    private void NextPage_Click(object sender, RoutedEventArgs e) => TurnPage(1);
    private void TurnPage(int delta)
    {
        _guidePage = Math.Clamp(_guidePage + delta, 0, Math.Max(0, _guidePages - 1));
        _selectedIndex = 0;
        RefreshResults(SearchBox.Text);
        FocusSearch();
    }

    private void RefreshResults(string query)
    {
        var catalog = _cachedCatalog ??= BuildCatalog();
        _guidePages = 0;
        if (Browsing)
        {
            var actions = ActionGuide.Find(catalog, query);
            _guidePages = (actions.Length + MaxResults - 1) / MaxResults;
            _guidePage = Math.Clamp(_guidePage, 0, Math.Max(0, _guidePages - 1));
            _currentResults = actions.Skip(_guidePage * MaxResults).Take(MaxResults).ToArray();
        }
        else
        {
            _currentResults = TryBuildPrefixResults(query) ?? WindowsSearchEngine.SearchUnified(
                query, catalog, _cachedLocalFiles, _frecency, DateTimeOffset.UtcNow, MaxResults);
        }
        BrowseButton.Content = Browsing ? "Done" : "Browse";
        PreviousPage.Visibility = NextPage.Visibility = _guidePages > 1 ? Visibility.Visible : Visibility.Collapsed;
        PreviousPage.IsEnabled = _guidePage > 0;
        NextPage.IsEnabled = _guidePage + 1 < _guidePages;
        _selectedIndex = Math.Clamp(_selectedIndex, 0, Math.Max(0, _currentResults.Count - 1));
        RenderResults();
        UpdateSelectionHighlight();
        if (_guidePages > 1) ResultCountText.Text = $"{_guidePage + 1} / {_guidePages}";
        PositionCentered();
    }

    private ImageSource? TryGetAppIcon(PaletteItem item)
    {
        try
        {
            if (_windowIconItems.TryGetValue(item.Id, out var window))
                return App.Dock.GetOrExtractIcon(window);
            if (_packagedIconCache.TryGetValue(item.Id, out var packaged))
                return packaged;
            if (item.Kind == PaletteItemKind.App && !item.Payload.StartsWith("shell:", StringComparison.OrdinalIgnoreCase)
                && File.Exists(item.Payload))
                return App.Dock.GetOrExtractIcon(new DockItem(item.Id, item.Title, IntPtr.Zero, item.Payload, item.Glyph, false, false, false, null));
        }
        catch { }
        return null;
    }

    private async Task LoadPackagedIconAsync(string id, global::Windows.Storage.Streams.RandomAccessStreamReference logo, Border target)
    {
        try
        {
            using var stream = await logo.OpenReadAsync();
            if (!_isVisible) return;
            var bitmap = new Microsoft.UI.Xaml.Media.Imaging.BitmapImage { DecodePixelWidth = 32 };
            await bitmap.SetSourceAsync(stream);
            _packagedIconCache.Put(id, bitmap, 32 * 32 * 4);
            if (_isVisible && target.IsLoaded)
            {
                target.Background = TransparentBrush;
                target.Child = new Image { Source = bitmap, Width = 26, Height = 26, Stretch = Stretch.Uniform };
            }
        }
        catch { }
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
                Text = Browsing ? "Try a shorter word like share, sound or file. Esc returns to search." : "Try: sqrt(144) · 0xFF to bin · pw 24 · json {…} · clip · g <query>",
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
            bool realIcon = false;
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
            else if (TryGetAppIcon(item) is { } icon)
            {
                leadingVisual = new Image { Source = icon, Width = 26, Height = 26, Stretch = Stretch.Uniform };
                realIcon = true;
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
                Background = (isColorSwatch || realIcon) ? TransparentBrush : new SolidColorBrush(Color.FromArgb(20, 255, 255, 255)),
                VerticalAlignment = VerticalAlignment.Center,
                Child = leadingVisual
            };
            if (!realIcon && _packagedLogos.TryGetValue(item.Id, out var logo))
                _ = LoadPackagedIconAsync(item.Id, logo, iconBox);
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
            if (item.Payload.StartsWith("openpath:", StringComparison.Ordinal))
            {
                string path = item.Payload["openpath:".Length..];
                uint? dragPointer = null;
                global::Windows.Foundation.Point dragStart = default;
                bool didDrag = false;

                row.PointerPressed += (_, pe) =>
                {
                    var pt = pe.GetCurrentPoint(row);
                    if (!pt.Properties.IsLeftButtonPressed) return;
                    if (pt.PointerDeviceType == Microsoft.UI.Input.PointerDeviceType.Mouse
                        && (File.Exists(path) || Directory.Exists(path))
                        && row.CapturePointer(pe.Pointer))
                    {
                        dragPointer = pe.Pointer.PointerId;
                        dragStart = pt.Position;
                        didDrag = false;
                        pe.Handled = true;
                        return;
                    }
                    ExecuteItem(item);
                };
                row.PointerMoved += (_, pe) =>
                {
                    if (dragPointer != pe.Pointer.PointerId) return;
                    var pt = pe.GetCurrentPoint(row);
                    if (!pt.Properties.IsLeftButtonPressed)
                    {
                        dragPointer = null;
                        row.ReleasePointerCapture(pe.Pointer);
                        return;
                    }
                    if (Math.Abs(pt.Position.X - dragStart.X) < 5 && Math.Abs(pt.Position.Y - dragStart.Y) < 5)
                        return;

                    dragPointer = null;
                    didDrag = true;
                    row.ReleasePointerCapture(pe.Pointer);
                    DispatcherQueue.TryEnqueue(() =>
                    {
                        try
                        {
                            if ((Win32InteropHelper.GetAsyncKeyState(0x01) & 0x8000) == 0) return;
                            if (!File.Exists(path) && !Directory.Exists(path)) return;
                            var op = ShellFileDrag.Start(path, allowMove: false);
                            if (op != DataPackageOperation.None) HidePalette();
                        }
                        catch (Exception ex)
                        {
                            Win32InteropHelper.Log($"Spotlight native drag failed: {ex.Message}");
                        }
                    });
                };
                row.PointerReleased += (_, pe) =>
                {
                    if (dragPointer != pe.Pointer.PointerId) return;
                    dragPointer = null;
                    row.ReleasePointerCapture(pe.Pointer);
                    if (!didDrag) ExecuteItem(item);
                    pe.Handled = true;
                };
                row.PointerCanceled += (_, _) => dragPointer = null;
                row.PointerCaptureLost += (_, _) => dragPointer = null;
                var menu = new MenuFlyout();
                void Entry(string title, Action action)
                {
                    var entry = new MenuFlyoutItem { Text=title };
                    entry.Click += (_,_)=>{ HidePalette(); action(); };
                    menu.Items.Add(entry);
                }
                if (File.Exists(path)) Entry("Quick Look",()=>FilePeek.ShowFile(path));
                if (File.Exists(path)) Entry("Share…",()=>((App)Application.Current).ShareFiles([path]));
                Entry("Nectar file actions",()=>DesktopTools.Open("Files",file:path));
                Entry("Add to basket",()=>DesktopTools.AddFile(path));
                Entry("Open file ring",()=>((App)Application.Current).ShowRadialRingAtCursor(path));
                row.ContextFlyout = menu;
            }
            else
            {
                row.PointerPressed += (_, pe) =>
                {
                    if (pe.GetCurrentPoint(row).Properties.IsLeftButtonPressed)
                    {
                        ExecuteItem(item);
                    }
                };
            }
            _rowContainers.Add(row);
            ResultsPanel.Children.Add(row);

            if (i < 8 && !DisplayMotionHelper.IsReducedMotionEnabled())
            {
                try
                {
                    ElementCompositionPreview.SetIsTranslationEnabled(row, true);
                    var rv = ElementCompositionPreview.GetElementVisual(row);
                    var comp = rv.Compositor;
                    var ease = comp.CreateCubicBezierEasingFunction(new Vector2(0.18f, 0.9f), new Vector2(0.26f, 1f));
                    var delay = TimeSpan.FromMilliseconds(i * 15);

                    var fade = comp.CreateScalarKeyFrameAnimation();
                    fade.DelayTime = delay;
                    fade.Duration = DisplayMotionHelper.ComputeTransitionDuration(TimeSpan.FromMilliseconds(140));
                    fade.InsertKeyFrame(0f, 0f);
                    fade.InsertKeyFrame(1f, 1f, ease);
                    rv.Opacity = 0f;
                    rv.StartAnimation("Opacity", fade);

                    var slide = comp.CreateVector3KeyFrameAnimation();
                    slide.DelayTime = delay;
                    slide.Duration = DisplayMotionHelper.ComputeTransitionDuration(TimeSpan.FromMilliseconds(150));
                    slide.InsertKeyFrame(0f, new Vector3(0f, 7f, 0f));
                    slide.InsertKeyFrame(1f, Vector3.Zero, ease);
                    rv.StartAnimation("Translation", slide);
                }
                catch { }
            }
        }

        ResultCountText.Text = $"{_currentResults.Count} result{(_currentResults.Count == 1 ? "" : "s")}";
    }

    private void UpdateSelectionHighlight()
    {
        var current = _currentResults.ElementAtOrDefault(_selectedIndex);
        FooterStatusText.Text = Browsing ? "Type to filter · PgUp/PgDn to browse · Esc to return" :
            current is null ? "F1 Browse actions · Esc Close" :
            current.Payload.StartsWith("openpath:", StringComparison.Ordinal) && current.Kind == PaletteItemKind.Action ?
                "Ctrl+Space / → Quick Look · Drag out · Shift+Enter Folder · Ctrl+C Copy path" :
            current.Kind == PaletteItemKind.App ? "Enter Open · Ctrl+Enter Admin · Shift+Enter Folder · Ctrl+C Copy path" :
            current.Kind is PaletteItemKind.Clipboard or PaletteItemKind.Calculator ? "Enter Copy · Esc Close" :
            "↑↓ Select · Enter Run · F1 Browse actions · Esc Close";
        for (int i = 0; i < _rowContainers.Count; i++)
        {
            bool sel = i == _selectedIndex;
            _rowContainers[i].Background = sel && SelectionPill is null ? RowSelectedBgBrush : TransparentBrush;
            _rowContainers[i].BorderBrush = sel && SelectionPill is null ? RowSelectedBorderBrush : TransparentBrush;
        }

        if (SelectionPill is not null)
        {
            if (_selectedIndex >= 0 && _selectedIndex < _rowContainers.Count)
            {
                var row = _rowContainers[_selectedIndex];
                SelectionPill.Visibility = Visibility.Visible;
                double targetY = _selectedIndex * 47.0;
                double targetH = row.ActualHeight > 20.0 ? row.ActualHeight : 44.0;
                try
                {
                    if (row.IsLoaded && ResultsPanel.IsLoaded)
                    {
                        var pt = row.TransformToVisual(ResultsPanel).TransformPoint(new global::Windows.Foundation.Point(0, 0));
                        if (pt.Y >= 0 && !double.IsNaN(pt.Y)) targetY = pt.Y;
                    }
                }
                catch { }
                SelectionPill.Height = targetH;
                MotionKit.AnimateSpringTranslation(SelectionPill, new Vector3(0f, (float)targetY, 0f), useSelectionGlide: true);
            }
            else
            {
                SelectionPill.Visibility = Visibility.Collapsed;
            }
        }
    }

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (!_isInitialized || _suppressTextChanged || !_isVisible) return;
        _guidePage = 0;
        _selectedIndex = 0;
        RefreshResults(SearchBox.Text);
    }

    private void RootGrid_PreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.F1 || (Browsing && e.Key == VirtualKey.Escape))
        {
            ToggleGuide();
            e.Handled = true;
            return;
        }
        if (Browsing && e.Key is VirtualKey.PageDown or VirtualKey.PageUp)
        {
            TurnPage(e.Key == VirtualKey.PageDown ? 1 : -1);
            e.Handled = true;
            return;
        }
        if (e.Key == VirtualKey.Escape)
        {
            HidePalette();
            e.Handled = true;
            return;
        }

        bool shiftDown = (Win32InteropHelper.GetAsyncKeyState(Win32InteropHelper.VK_SHIFT) & 0x8000) != 0;
        bool ctrlDown = (Win32InteropHelper.GetAsyncKeyState(Win32InteropHelper.VK_CONTROL) & 0x8000) != 0;
        bool altDown = (Win32InteropHelper.GetAsyncKeyState(Win32InteropHelper.VK_MENU) & 0x8000) != 0;

        if (!Browsing && _currentResults.Count > 0)
        {
            var sel = _currentResults[Math.Clamp(_selectedIndex, 0, _currentResults.Count - 1)];
            if (sel.Payload.StartsWith("openpath:", StringComparison.Ordinal))
            {
                string peekPath = sel.Payload["openpath:".Length..];
                bool isCaretAtEnd = SearchBox is null || (SearchBox.SelectionLength == 0 && SearchBox.SelectionStart >= SearchBox.Text.Length);
                bool triggerPeek = (e.Key == VirtualKey.Space && (ctrlDown || altDown || SearchBox?.FocusState == FocusState.Unfocused || string.IsNullOrEmpty(SearchBox?.Text)))
                    || (e.Key == VirtualKey.Right && isCaretAtEnd);
                if (triggerPeek && File.Exists(peekPath))
                {
                    FilePeek.ShowFile(peekPath);
                    e.Handled = true;
                    return;
                }
            }
        }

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
            pkg.SetText(ActionGuide.CopyText(selItem));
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
                ExecuteItem(_currentResults[idx], runAsAdmin: ctrlDown, openContainingFolder: shiftDown);
            }
            e.Handled = true;
        }
    }

    private void ExecuteItem(PaletteItem item, bool runAsAdmin = false, bool openContainingFolder = false)
    {
        _isVisible = false;
        Win32InteropHelper.ShowWindow(_hwnd, Win32InteropHelper.SW_HIDE);
        var app = Application.Current as App;

        if (item.Kind is PaletteItemKind.App or PaletteItemKind.Action)
        {
            _frecency.RecordLaunch(item.Id, DateTimeOffset.UtcNow);
            SaveFrecencyAsync();
        }

        try
        {
            if (openContainingFolder)
            {
                string? targetPath = null;
                if (item.Kind == PaletteItemKind.App && !item.Payload.StartsWith("shell:", StringComparison.OrdinalIgnoreCase))
                {
                    targetPath = item.Payload;
                }
                else if (item.Payload.StartsWith("openpath:", StringComparison.Ordinal))
                {
                    targetPath = item.Payload["openpath:".Length..];
                }

                if (!string.IsNullOrWhiteSpace(targetPath) && (File.Exists(targetPath) || Directory.Exists(targetPath)))
                {
                    using var _ = Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{targetPath}\"") { UseShellExecute = true });
                    return;
                }
            }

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
                    var psi = new ProcessStartInfo(item.Payload) { UseShellExecute = true };
                    if (runAsAdmin && !item.Payload.StartsWith("shell:", StringComparison.OrdinalIgnoreCase))
                    {
                        psi.Verb = "runas";
                    }
                    using var launched = Process.Start(psi);
                    break;
                }
                case PaletteItemKind.Action:
                {
                    ExecuteActionPayload(item.Payload, app, _lastExternalHwnd, runAsAdmin);
                    break;
                }
            }
        }
        catch (Exception ex)
        {
            Win32InteropHelper.Log($"SpotlightWindow.ExecuteItem({item.Id}) failed: {ex.Message}");
        }
    }

    private static void ExecuteActionPayload(string payload, App? app, IntPtr targetHwnd, bool runAsAdmin = false)
    {
        if (payload.StartsWith("setup:", StringComparison.Ordinal))
        {
            app?.OpenIntegrationSettings(payload[6..]);
            return;
        }
        if (payload.StartsWith("search:", StringComparison.Ordinal))
        {
            app?.ShowSpotlight(payload[7..] + " ");
            return;
        }
        if (payload.StartsWith("tab:", StringComparison.Ordinal) &&
            int.TryParse(payload[4..], out int tabIdx))
        {
            app?.OpenIslandTab(tabIdx);
            return;
        }

        if (payload.StartsWith("url:", StringComparison.Ordinal))
        {
            string url = payload[4..];
            if (ReliabilityHelpers.IsAllowedSpotlightUrl(url))
            {
                try { using var launched = Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); }
                catch (System.ComponentModel.Win32Exception) { (Microsoft.UI.Xaml.Application.Current as App)?.ShowNotchToast("Nectar", "No app could open this link."); }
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

        if (payload.StartsWith("int:", StringComparison.Ordinal))
        {
            if (payload.StartsWith("int:meet:", StringComparison.Ordinal))
            {
                string action = payload["int:meet:".Length..];
                _ = Task.Run(async () =>
                {
                    var (_, msg) = await App.Integrations.TriggerGoogleMeetActionAsync(action);
                    app?.ShowNotchToast("Google Meet", msg);
                });
                return;
            }
            if (payload.StartsWith("int:obs:", StringComparison.Ordinal))
            {
                string thought = payload["int:obs:".Length..];
                var res = App.Integrations.AppendObsidianDailyNote(thought);
                app?.ShowNotchToast("Obsidian", res.Message);
                return;
            }
            if (payload.StartsWith("int:todo:", StringComparison.Ordinal))
            {
                string input = payload["int:todo:".Length..];
                _ = Task.Run(async () =>
                {
                    var (_, msg) = await App.Integrations.CaptureTodoistTaskAsync(input);
                    app?.ShowNotchToast("Todoist", msg);
                });
                return;
            }
            if (payload.StartsWith("int:gtask:", StringComparison.Ordinal))
            {
                string input = payload["int:gtask:".Length..];
                string? clip = App.ClipboardHistory.Entries.FirstOrDefault()?.FullContent;
                _ = Task.Run(async () =>
                {
                    var (_, msg) = await App.Integrations.CaptureGoogleTaskAsync(input, clip);
                    app?.ShowNotchToast("Google Tasks", msg);
                });
                return;
            }
            if (payload.StartsWith("int:cal:", StringComparison.Ordinal))
            {
                string input = payload["int:cal:".Length..];
                _ = Task.Run(async () =>
                {
                    var (_, msg) = await App.Integrations.CreateGoogleCalendarEventAsync(input);
                    app?.ShowNotchToast("Google Calendar", msg);
                });
                return;
            }
            if (payload.StartsWith("int:unity_run:", StringComparison.Ordinal))
            {
                string rest = payload["int:unity_run:".Length..];
                int sep = rest.IndexOf('|');
                if (sep > 0)
                {
                    string exe = rest[..sep];
                    string proj = rest[(sep + 1)..];
                    using var _ = Process.Start(new ProcessStartInfo(exe, $"-projectPath \"{proj}\"") { UseShellExecute = true });
                    app?.ShowNotchToast("Unity Hub", $"Opening {Path.GetFileName(proj)}");
                }
                return;
            }
            if (payload.StartsWith("int:uri:", StringComparison.Ordinal))
            {
                string uri = payload["int:uri:".Length..];
                using var _ = Process.Start(new ProcessStartInfo(uri) { UseShellExecute = true });
                return;
            }
        }

        switch (payload)
        {
            case "show_desktop": ExplorerTools.Desktop(); break;
            case string setting when setting.StartsWith("gesture:",StringComparison.Ordinal):
                DesktopTools.Open("Keys",gesture:setting[8..]);break;
            case "reopen_folder":
                if(ExplorerTools.History)ExplorerTools.Reopen();else DesktopTools.Open("Keys",gesture:"folders");
                break;
            case "integration_checklist": app?.OpenSetup(); break;
            case "session_dashboard": app?.OpenChecks();break;
            case "undo_change": DesktopTools.Undo(); break;
            case "share_files": app?.ShareFiles(); break;
            case "settings": app?.OpenSettings(); break;
            case "findmy": app?.OpenFindMy(); break;
            case "volume": app?.ToggleVolumeFlyout(); break;
            case string command when command.StartsWith("tools:",StringComparison.Ordinal):
                DesktopTools.Open(command[6..],targetHwnd);
                break;
            case "radial_ring": app?.ShowRadialRingAtCursor(); break;
            case "brightness_flyout": app?.ToggleBrightnessFlyout(); break;
            case "reset_veil":
                App.DisplayBrightness.ResetSubZeroVeil();
                app?.ShowNotchToast("Sub-Zero Veil", "Cleared software dimmer");
                break;
            case "capture_snip": app?.LaunchScreenCapture(ScreenCaptureMode.SnipToDrop); break;
            case "google_lens_app": app?.LaunchGoogleLensOrDesktopApp(); break;
            case "capture_lens": app?.LaunchScreenCapture(ScreenCaptureMode.GoogleLens); break;
            case "smart_lens": app?.LaunchScreenCapture(ScreenCaptureMode.SmartLens); break;
            case "smart_lens_redact": app?.LaunchScreenCapture(ScreenCaptureMode.SmartLensRedact); break;
            case "delete_last_screenshot": app?.QuickDeleteLastScreenshot(); break;
            case "toggle_download_catcher": app?.ToggleDownloadCatcher(); break;
            case "toggle_auto_delete_screenshots": app?.ToggleAutoDeleteUsedScreenshots(); break;
            case "wake_anchor_restore": app?.RestoreWakeAnchor(); break;
            case "toggle_wake_anchor": app?.ToggleWakeAnchor(); break;
            case "toggle_auto_mute_unplug": app?.ToggleAutoMuteOnUnplug(); break;
            case "toggle_clean_copy": app?.ToggleCleanCopy(); break;
            case "paste_plain_text": app?.StripClipboardToPlainText(); break;
            case "file_locksmith": app?.InspectLockedFileFromClipboardOrDrop(); break;
            case "pet_izzy": app?.PetIzzy(); break;
            case "focus_dimmer": app?.ToggleFocusDimmer(); break;
            case "usb_eject": app?.EjectLatestUsbDrive(); break;
            case "dictate": app?.ToggleDictation(); break;
            case "shake_shelf": app?.ToggleShakeShelf(); break;
            case "vector_left": app?.SnapForegroundVector(VectorSnapDirection.Left); break;
            case "vector_right": app?.SnapForegroundVector(VectorSnapDirection.Right); break;
            case "paste_stack_toggle":
                if (App.ClipboardHistory.IsPasteStackActive)
                {
                    App.ClipboardHistory.StopPasteStack();
                    app?.ShowNotchToast("Paste Stack", "Sequential Paste Stack stopped");
                }
                else
                {
                    App.ClipboardHistory.StartPasteStack();
                    app?.ShowNotchToast("Paste Stack", "Active — copy items to queue them");
                }
                break;
            case "paste_stack_pop":
                var nextClip = App.ClipboardHistory.PopNextPasteStackItem();
                if (nextClip is not null)
                {
                    _ = App.ClipboardHistory.CopyBackAsync(nextClip);
                    app?.ShowNotchToast("Paste Stack Popped", nextClip.PreviewText);
                }
                else
                {
                    app?.ShowNotchToast("Paste Stack", "Queue is empty");
                }
                break;
            case "clipboard_pause":
                bool nextPaused = !App.ClipboardHistory.IsRecordingPaused;
                App.ClipboardHistory.SetRecordingPaused(nextPaused);
                app?.ShowNotchToast("Clipboard History", nextPaused ? "Recording paused" : "Recording resumed");
                break;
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
                    var psi = new ProcessStartInfo(p) { UseShellExecute = true };
                    if (runAsAdmin) psi.Verb = "runas";
                    using var _ = Process.Start(psi);
                }
                else if (payload.StartsWith("uri:", StringComparison.Ordinal))
                {
                    string uri = payload["uri:".Length..];
                    using var _ = Process.Start(new ProcessStartInfo(uri) { UseShellExecute = true });
                }
                else if (payload.StartsWith("web:", StringComparison.Ordinal))
                {
                    string url = payload["web:".Length..];
                    if (ReliabilityHelpers.IsAllowedSpotlightUrl(url))
                    {
                        using var _ = Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
                    }
                }
                else if (payload.StartsWith("launch:", StringComparison.Ordinal))
                {
                    string spec = payload["launch:".Length..];
                    int pipe = spec.IndexOf('|');
                    string file = pipe > 0 ? spec[..pipe] : spec;
                    string args = pipe > 0 ? spec[(pipe + 1)..] : string.Empty;
                    var psi = new ProcessStartInfo(file, args) { UseShellExecute = true };
                    if (runAsAdmin) psi.Verb = "runas";
                    using var _ = Process.Start(psi);
                }
                else if (payload.StartsWith("power_action:", StringComparison.Ordinal))
                {
                    string pwr = payload["power_action:".Length..];
                    switch (pwr)
                    {
                        case "sleep":
                            using (var _ = Process.Start(new ProcessStartInfo("rundll32.exe", "powrprof.dll,SetSuspendState 0,1,0") { UseShellExecute = true })) { }
                            break;
                        case "restart":
                            using (var _ = Process.Start(new ProcessStartInfo("shutdown.exe", "/r /t 0") { UseShellExecute = false, CreateNoWindow = true })) { }
                            break;
                        case "shutdown":
                            using (var _ = Process.Start(new ProcessStartInfo("shutdown.exe", "/s /t 0") { UseShellExecute = false, CreateNoWindow = true })) { }
                            break;
                        case "signout":
                            using (var _ = Process.Start(new ProcessStartInfo("shutdown.exe", "/l") { UseShellExecute = false, CreateNoWindow = true })) { }
                            break;
                        case "startmenu":
                            using (var _ = Process.Start(new ProcessStartInfo("explorer.exe", "shell:::{2559a1f3-21d7-11d4-bdaf-00c04f60b9f0}") { UseShellExecute = true })) { }
                            break;
                    }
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
                        app?.ShowNotchToast("AdGuard Home", msg);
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
