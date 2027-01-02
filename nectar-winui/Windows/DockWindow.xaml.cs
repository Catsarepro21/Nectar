using System.Diagnostics;
using System.Numerics;
using Microsoft.UI;
using Microsoft.UI.Composition;
using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Nectar.WinUI.Interop;
using Nectar.WinUI.Services;
using Windows.Foundation;
using Windows.UI;
using WinRT;
using WinRT.Interop;

namespace Nectar.WinUI.Windows;

public sealed partial class DockWindow : Window
{
    private const double DockHeightDip = 66.0;
    private const double EarWidthDip = 26.0;
    private const double TopCornerRadiusDip = 16.0;
    private const double MinDockWidthDip = 420.0;
    private const double AutoHideShowMs = 220.0;
    private const double AutoHideHideMs = 180.0;

    private readonly IntPtr _hwnd;
    private DesktopAcrylicController? _acrylicController;
    private SystemBackdropConfiguration? _backdropConfig;
    private readonly DispatcherTimer _reconcileTimer;
    private readonly DispatcherTimer _winEventDebounceTimer;
    private readonly DispatcherTimer _clockTimer;
    private readonly DispatcherTimer _autoHideTimer;
    private readonly DispatcherTimer _previewHoverTimer;
    private DockPreviewWindow? _previewWindow;
    private DockDownloadsPopoverWindow? _downloadsPopover;
    private readonly DispatcherTimer _downloadsHoverTimer = new() { Interval = TimeSpan.FromMilliseconds(160) };
    private GlassChromeAttachment? _glassChrome;
    private double _lastHoverPointerX = double.NaN;
    private DockItem? _pendingPreviewItem;
    private Button? _pendingPreviewBtn;
    private readonly List<Button> _dockButtons = [];
    private Button? _dragButton;
    private string? _dragItemKey;
    private double _dragStartX;
    private int _dragCurrentIndex = -1;
    private int _pinnedButtonCount;
    private bool _dragActive;
    private bool _suppressNextClick;

    private string _lastSignature = string.Empty;
    private string _lastClockText = string.Empty;
    private IReadOnlyList<DockItem> _currentItems = [];
    private double _currentWidthDip = 580.0;
    private bool _isInitialized;
    private bool _isPointerInside;
    private int _openFlyoutCount;
    private bool _startRevealPinned;
    private bool _isAutoHidden;
    private bool _hiddenForGaming;
    private DateTimeOffset _lastPointerInsideTime = DateTimeOffset.UtcNow;
    private DateTimeOffset _lastRecycleBinCheck = DateTimeOffset.MinValue;
    private DateTimeOffset _lastStatusPoll = DateTimeOffset.MinValue;

    // Last applied HWND geometry (physical pixels)
    private int _dockLeftPx;
    private int _dockTopPx;
    private int _dockRightPx;
    private int _dockWidthPx;
    private int _dockHeightPx;
    private int _monitorLeftPx;
    private int _monitorRightPx;
    private int _monitorBottomPx;
    private int _physicalBottomPx;
    private long _bottomEdgeEnterTick;

    // GPU slide animation state
    private int _dockSlideGen;
    private bool _slideInProgress;
    private bool _regionDirtyWhileHidden;
    private readonly DispatcherTimer _hideGuardTimer;
    private Win32InteropHelper.DisplayChangeWatcher? _displayWatcher;

    public DockWindow()
    {
        InitializeComponent();
        _hwnd = WindowNative.GetWindowHandle(this);

        _previewHoverTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(260) };
        _previewHoverTimer.Tick += (_, _) =>
        {
            _previewHoverTimer.Stop();
            ShowPendingDockPreview();
        };
        _downloadsHoverTimer.Tick += (_, _) =>
        {
            _downloadsHoverTimer.Stop();
            OpenDownloadsPopover(pinned: false);
        };

        try
        {
            ConfigureWindowChrome();
            ConfigureObsidianAcrylic();

            // Attach tracked flyouts to ^ chevron and clock cluster
            TrayOverflowButton.ContextFlyout = BuildNectarUtilityMenu();
            ClockClusterButton.ContextFlyout = BuildClockPowerMenu();
            _glassChrome = GlassChromeHelper.Attach(
            null,
            RootGrid,
            DockSheenOverlay,
            null,
            isLightTheme: DisplayMotionHelper.ResolveEffectiveTheme(App.Settings.CurrentPreset) == ElementTheme.Light,
            lightweightMode: App.GamingMode.IsActive || App.StreamingMode.IsActive);
        Closed += (_, _) => _glassChrome?.Dispose();
        ApplyGlassPreset(App.Settings.CurrentPreset);

            // Render pinned apps synchronously on frame 1 before EnumWindows runs
            _currentItems = App.Dock.GetPinnedFallbackSnapshot();
            RebuildDockButtons(_currentItems);
            RefreshRecycleBin(force: true);
            UpdateStatusCluster(forceSystemPoll: true);
            PositionAndClipDock(force: true);
            _isInitialized = true;
        }
        catch (Exception ex)
        {
            Win32InteropHelper.Log($"DockWindow ctor error: {ex}");
        }

        App.Accent.AccentChanged += OnAccentChanged;
        App.Dock.VisibilityModeChanged += OnVisibilityModeChanged;
        App.Dock.WindowsChanged += OnWindowsChanged;
        App.Settings.PresetChanged += OnPresetChanged;
        App.Settings.DisplayPreferencesChanged += OnDisplayPreferencesChanged;
        App.GamingMode.GamingModeChanged += OnGamingModeChanged;
        App.Taskbar.HideTaskbarChanged += OnTaskbarVisibilityChanged;
        App.GamingMode.StartOrSearchForegroundChanged += OnStartOrSearchChanged;
        App.AltTabHook.BareWinKeyTapped += OnBareWinKeyTapped;

        // Event-driven debounce for SetWinEventHook notifications
        _winEventDebounceTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(120) };
        _winEventDebounceTimer.Tick += (_, _) =>
        {
            _winEventDebounceTimer.Stop();
            RefreshDockItems();
        };

        // Slow 10s reconciliation fallback (zero 1Hz EnumWindows churn)
        _reconcileTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(10) };
        _reconcileTimer.Tick += (_, _) =>
        {
            RefreshDockItems();
            RefreshRecycleBin(force: false);
        };
        _reconcileTimer.Start();

        // Low-overhead clock check (updates text only when minute changes; polls status every 5s)
        _clockTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        _clockTimer.Tick += (_, _) => UpdateStatusCluster(forceSystemPoll: false);
        _clockTimer.Start();

        // Auto-hide polling timer (disabled completely when AlwaysVisible; adaptive 60ms/180ms cadence)
        _autoHideTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(60) };
        _autoHideTimer.Tick += (_, _) => EvaluateAutoHide();

        // Guaranteed one-shot hide-completion guard (AutoHideHideMs + 40ms) so an interrupted
        // Composition batch can never leave an empty dark curved-ear acrylic HWND visible.
        _hideGuardTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(AutoHideHideMs + 40) };
        _hideGuardTimer.Tick += (_, _) =>
        {
            _hideGuardTimer.Stop();
            _slideInProgress = false;
            if (_isAutoHidden && Win32InteropHelper.IsWindowVisible(_hwnd))
            {
                _ = Win32InteropHelper.ShowWindow(_hwnd, Win32InteropHelper.SW_HIDE);
            }
        };

        UpdateAutoHideTimerState();
        _displayWatcher = new Win32InteropHelper.DisplayChangeWatcher(_hwnd, 102, () =>
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                if (!_isInitialized) return;
                PositionAndClipDock(force: true);
            });
        });

        Activated += (_, _) =>
        {
            if (_backdropConfig is not null) _backdropConfig.IsInputActive = true;
            if (!_isInitialized) return;
            Win32InteropHelper.ApplyBorderlessOverlayStyles(_hwnd, Win32InteropHelper.DWMWCP_DONOTROUND, nonActivating: true);
        };

        Closed += (_, _) =>
        {
            _reconcileTimer.Stop();
            _winEventDebounceTimer.Stop();
            _clockTimer.Stop();
            _autoHideTimer.Stop();
        _hideGuardTimer.Stop();
            _previewHoverTimer.Stop();
            _displayWatcher?.Dispose();
            _displayWatcher = null;
            _previewWindow?.Close();
            _downloadsHoverTimer.Stop();
            _downloadsPopover?.Close();
            StopHwndSlideRendering();
            App.Accent.AccentChanged -= OnAccentChanged;
            App.Dock.VisibilityModeChanged -= OnVisibilityModeChanged;
            App.Dock.WindowsChanged -= OnWindowsChanged;
            App.Settings.PresetChanged -= OnPresetChanged;
            App.Settings.DisplayPreferencesChanged -= OnDisplayPreferencesChanged;
            App.GamingMode.GamingModeChanged -= OnGamingModeChanged;
            App.Taskbar.HideTaskbarChanged -= OnTaskbarVisibilityChanged;
            App.GamingMode.StartOrSearchForegroundChanged -= OnStartOrSearchChanged;
            App.AltTabHook.BareWinKeyTapped -= OnBareWinKeyTapped;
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
        Win32InteropHelper.ApplyBorderlessOverlayStyles(_hwnd, Win32InteropHelper.DWMWCP_DONOTROUND, nonActivating: true);
        Win32InteropHelper.ExtendFrameForAcrylic(_hwnd);
    }

    private void ConfigureObsidianAcrylic()
    {
        if (!DesktopAcrylicController.IsSupported())
        {
            DockOutlinePath.Fill = new SolidColorBrush(Color.FromArgb(240, 9, 11, 16));
            return;
        }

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
            useDockSurface: true,
            lightweightMode: App.GamingMode.IsActive || App.StreamingMode.IsActive);

        _acrylicController.AddSystemBackdropTarget(this.As<ICompositionSupportsSystemBackdrop>());
        _acrylicController.SetSystemBackdropConfiguration(_backdropConfig);
    }

    private int _refreshPending;
    private void OnWindowsChanged(object? sender, EventArgs e)
    {
        if (App.GamingMode.IsActive && App.Dock.VisibilityMode!=DockVisibilityMode.AlwaysVisible)return;
        if (Interlocked.Exchange(ref _refreshPending,1)!=0)return;
        DispatcherQueue.TryEnqueue(() =>
        {
            Interlocked.Exchange(ref _refreshPending,0);
            if (!_winEventDebounceTimer.IsEnabled)
            {
                _winEventDebounceTimer.Start();
            }
        });
    }

    private void OnAccentChanged(object? sender, Color color)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            _lastSignature = string.Empty;
            RebuildDockButtons(_currentItems);
        });
    }

    private void OnVisibilityModeChanged(object? sender, DockVisibilityMode mode)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            if (App.GamingMode.IsActualGamingActive)
            {
                HideDockForGamingIsolation();
                return;
            }
            UpdateAutoHideTimerState();
            if (mode == DockVisibilityMode.AlwaysVisible)
            {
                if (_isAutoHidden) StartHwndSlide(hide: false);
            }
            else
            {
                EvaluateAutoHide();
            }
        });
    }

    private void OnTaskbarVisibilityChanged(object? sender, bool hidden) =>
        DispatcherQueue.TryEnqueue(() => PositionAndClipDock(force: true));

    private void HideDockForGamingIsolation()
    {
        _hiddenForGaming = true;
        _reconcileTimer.Stop();
        _winEventDebounceTimer.Stop();
        _autoHideTimer.Stop();
        _previewHoverTimer.Stop();
        _previewWindow?.HideImmediate();
        Win32InteropHelper.ShowWindow(_hwnd, Win32InteropHelper.SW_HIDE);
    }

    private void OnGamingModeChanged(object? sender, bool active)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            if (!_isInitialized) return;
            ApplyGlassPreset(App.Settings.CurrentPreset);
            if (App.GamingMode.IsActualGamingActive)
            {
                // True DWM Independent-Flip isolation: force SW_HIDE even when AlwaysVisible.
                HideDockForGamingIsolation();
            }
            else if (active)
            {
                if (App.Dock.VisibilityMode != DockVisibilityMode.AlwaysVisible)
                {
                    _reconcileTimer.Stop();
                    _winEventDebounceTimer.Stop();
                }
                if (App.Dock.VisibilityMode != DockVisibilityMode.AlwaysVisible && !_isAutoHidden && !_isPointerInside)
                {
                    StartHwndSlide(hide: true);
                }
                _autoHideTimer.Stop();
            }
            else
            {
                if (_hiddenForGaming)
                {
                    _hiddenForGaming = false;
                    Win32InteropHelper.ShowWindow(_hwnd, Win32InteropHelper.SW_SHOWNOACTIVATE);
                    if (App.Dock.VisibilityMode == DockVisibilityMode.AlwaysVisible)
                    {
                        _isAutoHidden = false;
                        PositionAndClipDock(force: true);
                    }
                }
                _reconcileTimer.Start();
                RefreshDockItems();
                UpdateAutoHideTimerState();
            }
        });
    }

    private void UpdateAutoHideTimerState()
    {
        if (App.Dock.VisibilityMode == DockVisibilityMode.AlwaysVisible || App.GamingMode.IsActive)
        {
            _autoHideTimer.Stop();
        }
        else if (!_autoHideTimer.IsEnabled)
        {
            _autoHideTimer.Start();
        }
    }

    private void RootGrid_PointerEntered(object sender, PointerRoutedEventArgs e)
    {
        _isPointerInside = true;
        _lastPointerInsideTime = DateTimeOffset.UtcNow;
        if (_isAutoHidden)
        {
            StartHwndSlide(hide: false);
        }
        // Lazy Recycle Bin check on dock hover (throttled to >= 3s)
        if ((DateTimeOffset.UtcNow - _lastRecycleBinCheck).TotalSeconds >= 3.0)
        {
            RefreshRecycleBin(force: true);
        }
    }

    private void RootGrid_PointerExited(object sender, PointerRoutedEventArgs e)
    {
        _isPointerInside = false;
        _lastPointerInsideTime = DateTimeOffset.UtcNow;
        ApplyParabolicHover(-1);
        _previewHoverTimer.Stop();
        _previewWindow?.ScheduleHide();
    }

    private void DockItemsPanel_PointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (_dragActive || _openFlyoutCount > 0 || _dockButtons.Count == 0) return;
        var pt = e.GetCurrentPoint(DockItemsPanel).Position;
        if (double.IsNaN(_lastHoverPointerX) || Math.Abs(pt.X - _lastHoverPointerX) >= 1.5)
        {
            _lastHoverPointerX = pt.X;
            ApplyGaussianHover(pt.X);
        }
    }

    private void DockItemsPanel_PointerExited(object sender, PointerRoutedEventArgs e)
    {
        ApplyParabolicHover(-1);
        _previewHoverTimer.Stop();
        _previewWindow?.ScheduleHide();
    }

    private void EvaluateAutoHide()
    {
        if (!_isInitialized) return;

        try
        {
            if (App.GamingMode.IsActualGamingActive)
            {
                HideDockForGamingIsolation();
                return;
            }

            if (App.Dock.VisibilityMode == DockVisibilityMode.AlwaysVisible)
            {
                if (_isAutoHidden) StartHwndSlide(hide: false);
                _autoHideTimer.Stop();
                return;
            }

            // Never auto-hide while a right-click context menu, Windows tray overflow, or Start/Search is open
            if (_openFlyoutCount > 0 || _startRevealPinned || _previewWindow?.IsPointerInsideOrVisible == true || App.GamingMode.IsStartOrSearchOpen || App.Taskbar.IsTrayOverflowVisible())
            {
                _lastPointerInsideTime = DateTimeOffset.UtcNow;
                if (_isAutoHidden) StartHwndSlide(hide: false);
                return;
            }

            // Invariant guard: if auto-hidden and no slide is in flight, HWND must never remain visible.
            if (_isAutoHidden && !_slideInProgress && Win32InteropHelper.IsWindowVisible(_hwnd))
            {
                _ = Win32InteropHelper.ShowWindow(_hwnd, Win32InteropHelper.SW_HIDE);
            }

            // Suppress bottom-edge auto-hide trigger during Gaming Mode
            if (App.GamingMode.IsActive)
            {
                if (!_isAutoHidden && !_isPointerInside) StartHwndSlide(hide: true);
                return;
            }

            if (Win32InteropHelper.GetCursorPos(out var pt))
            {
                // Adaptive idle cadence: 180ms when hidden & cursor is far from bottom edge (~66% fewer wakeups)
                bool fastPoll = !_isAutoHidden || _isPointerInside || (_monitorBottomPx > 0 && pt.Y >= _monitorBottomPx - 96);
                var desiredInterval = fastPoll ? TimeSpan.FromMilliseconds(60) : TimeSpan.FromMilliseconds(180);
                if (_autoHideTimer.Interval != desiredInterval) _autoHideTimer.Interval = desiredInterval;

                int edgeLeft = _monitorRightPx > _monitorLeftPx ? _monitorLeftPx + 24 : _dockLeftPx;
                int edgeRight = _monitorRightPx > _monitorLeftPx ? _monitorRightPx - 24 : _dockRightPx;
                bool atBottomEdge = _monitorBottomPx > 0
                    && pt.Y >= _monitorBottomPx - 4 && pt.Y < _monitorBottomPx
                    && pt.X >= edgeLeft
                    && pt.X <= edgeRight;

                if (_isPointerInside)
                {
                    _bottomEdgeEnterTick = 0;
                    _lastPointerInsideTime = DateTimeOffset.UtcNow;
                    if (_isAutoHidden) StartHwndSlide(hide: false);
                    return;
                }

                if (atBottomEdge)
                {
                    long nowTick = Stopwatch.GetTimestamp();
                    if (_bottomEdgeEnterTick == 0)
                    {
                        _bottomEdgeEnterTick = nowTick;
                    }
                    double dwellMs = (nowTick - _bottomEdgeEnterTick) * 1000.0 / Stopwatch.Frequency;
                    if (!_isAutoHidden || dwellMs >= 60.0)
                    {
                        _lastPointerInsideTime = DateTimeOffset.UtcNow;
                        if (_isAutoHidden) StartHwndSlide(hide: false);
                        return;
                    }
                }
                else
                {
                    _bottomEdgeEnterTick = 0;
                }
            }

            bool shouldHide = App.Dock.ShouldAutoHideDock(_hwnd, _dockTopPx, _dockLeftPx, _dockRightPx);
            if (!shouldHide)
            {
                if (_isAutoHidden) StartHwndSlide(hide: false);
                return;
            }

            if ((DateTimeOffset.UtcNow - _lastPointerInsideTime).TotalMilliseconds >= 600)
            {
                if (!_isAutoHidden) StartHwndSlide(hide: true);
            }
        }
        catch (Exception ex)
        {
            Win32InteropHelper.Log($"DockWindow.EvaluateAutoHide error: {ex.Message}");
        }
    }

    /// <summary>
    /// Parks the Win32 HWND at its visible bottom bounds and animates RootGrid purely on the GPU
    /// Compositor (180Hz native, zero per-frame SetWindowPos thrash), calling SW_HIDE on batch complete.
    /// </summary>
    private void StartHwndSlide(bool hide)
    {
        StopHwndSlideRendering();
        bool initializeShow = !hide && !Win32InteropHelper.IsWindowVisible(_hwnd);
        _isAutoHidden = hide;
        int gen = Interlocked.Increment(ref _dockSlideGen);

        int visibleY = _monitorBottomPx - _dockHeightPx;
        float offY = (float)(DockHeightDip + 16.0);

        try
        {
            ElementCompositionPreview.SetIsTranslationEnabled(RootGrid, true);
            var rootVisual = ElementCompositionPreview.GetElementVisual(RootGrid);
            rootVisual.CenterPoint = new Vector3((float)(_currentWidthDip * 0.5), (float)DockHeightDip, 0f);

            if (!hide)
            {
                if (_regionDirtyWhileHidden && _dockWidthPx > 0 && _dockHeightPx > 0)
                {
                    _regionDirtyWhileHidden = false;
                    ApplyCurvedEarRegion(_dockWidthPx, _dockHeightPx, Win32InteropHelper.GetScaleFactor(_hwnd), redraw: true);
                }
                _ = Win32InteropHelper.SetWindowPos(
                    _hwnd, Win32InteropHelper.HWND_TOPMOST, _dockLeftPx, visibleY, _dockWidthPx, _dockHeightPx,
                    Win32InteropHelper.SWP_NOACTIVATE | Win32InteropHelper.SWP_FRAMECHANGED);
                _ = Win32InteropHelper.ShowWindow(_hwnd, Win32InteropHelper.SW_SHOWNA);
            }

            var duration = App.GamingMode.IsActive ? TimeSpan.Zero : DisplayMotionHelper.ComputeTransitionDuration(TimeSpan.FromMilliseconds(hide ? AutoHideHideMs : AutoHideShowMs));
            if (duration <= TimeSpan.Zero)
            {
                _slideInProgress = false;
                rootVisual.StopAnimation("Translation");
                rootVisual.StopAnimation("Opacity");
                rootVisual.StopAnimation(nameof(rootVisual.Scale));
                rootVisual.Properties.InsertVector3("Translation", hide ? new Vector3(0f, offY, 0f) : Vector3.Zero);
                rootVisual.Opacity = hide ? 0f : 1f;
                rootVisual.Scale = hide ? new Vector3(1f, 0.94f, 1f) : Vector3.One;
                if (hide) _ = Win32InteropHelper.ShowWindow(_hwnd, Win32InteropHelper.SW_HIDE);
                return;
            }

            _slideInProgress = true;
            if (hide)
            {
                _hideGuardTimer.Interval = TimeSpan.FromMilliseconds(Math.Max(AutoHideHideMs, duration.TotalMilliseconds) + 40.0);
                _hideGuardTimer.Start();
            }

            var compositor = rootVisual.Compositor;
            var ease = compositor.CreateCubicBezierEasingFunction(new Vector2(0.22f, 1f), new Vector2(0.36f, 1f));
            var batch = compositor.CreateScopedBatch(CompositionBatchTypes.Animation);

            var trans = compositor.CreateVector3KeyFrameAnimation();
            trans.Duration = duration;
            if (!hide)
            {
                if (initializeShow) trans.InsertKeyFrame(0f, new Vector3(0f, offY, 0f));
                trans.InsertKeyFrame(1f, Vector3.Zero, ease);
            }
            else
            {
                trans.InsertKeyFrame(1f, new Vector3(0f, offY, 0f), ease);
            }

            var fade = compositor.CreateScalarKeyFrameAnimation();
            fade.Duration = duration;
            if (!hide)
            {
                if (initializeShow) fade.InsertKeyFrame(0f, 0f);
                fade.InsertKeyFrame(1f, 1f, ease);
            }
            else
            {
                fade.InsertKeyFrame(1f, 0f, ease);
            }

            var scale = compositor.CreateVector3KeyFrameAnimation();
            scale.Duration = duration;
            if (!hide)
            {
                if (initializeShow) scale.InsertKeyFrame(0f, new Vector3(1f, 0.94f, 1f));
                scale.InsertKeyFrame(1f, Vector3.One, ease);
            }
            else
            {
                scale.InsertKeyFrame(1f, new Vector3(1f, 0.94f, 1f), ease);
            }

            rootVisual.StartAnimation("Translation", trans);
            rootVisual.StartAnimation("Opacity", fade);
            rootVisual.StartAnimation(nameof(rootVisual.Scale), scale);

            batch.Completed += (_, _) =>
            {
                if (gen != _dockSlideGen) return;
                _slideInProgress = false;
                _hideGuardTimer.Stop();
                if (hide) _ = Win32InteropHelper.ShowWindow(_hwnd, Win32InteropHelper.SW_HIDE);
            };
            batch.End();
        }
        catch
        {
            _slideInProgress = false;
            _hideGuardTimer.Stop();
            if (hide) _ = Win32InteropHelper.ShowWindow(_hwnd, Win32InteropHelper.SW_HIDE);
        }
    }

    private void StopHwndSlideRendering()
    {
        Interlocked.Increment(ref _dockSlideGen);
        _slideInProgress = false;
        _hideGuardTimer.Stop();
    }

    private void RefreshDockItems()
    {
        if (_dragActive) return;
        try
        {
            var items = App.Dock.GetSnapshot();
            string sig = string.Join("|", items.Select(i => $"{i.Key}:{i.IsPinned}:{i.IsRunning}:{i.IsFocused}:{i.Hwnd}"));
            if (sig == _lastSignature)
            {
                return;
            }

            _lastSignature = sig;
            _currentItems = items;
            RebuildDockButtons(items);
            PositionAndClipDock(force: false);
        }
        catch (Exception ex)
        {
            Win32InteropHelper.Log($"DockWindow.RefreshDockItems error: {ex.Message}");
        }
    }

    private void RebuildDockButtons(IReadOnlyList<DockItem> items)
    {
        _pendingPreviewItem = null;
        _pendingPreviewBtn = null;
        _previewHoverTimer.Stop();
        DockItemsPanel.Children.Clear();
        _dockButtons.Clear();

        var runningBrush = new SolidColorBrush(Color.FromArgb(165, 255, 255, 255));

        for (int i = 0; i < items.Count; i++)
        {
            var item = items[i];
            var container = new StackPanel
            {
                Spacing = 3,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };

            FrameworkElement iconVisual;
            var bmp = App.Dock.GetOrExtractIcon(item);
            if (bmp is not null)
            {
                iconVisual = new Image
                {
                    Source = bmp,
                    Width = 28,
                    Height = 28,
                    Stretch = Stretch.Uniform
                };
            }
            else
            {
                iconVisual = new FontIcon
                {
                    Glyph = item.FallbackGlyph,
                    FontSize = 20,
                    Foreground = new SolidColorBrush(Colors.White),
                    Width = 28,
                    Height = 28
                };
            }

            var indicator = new Border
            {
                Width = item.IsFocused ? 14 : 4,
                Height = item.IsFocused ? 3.5 : 4,
                CornerRadius = new CornerRadius(item.IsFocused ? 1.75 : 2.0),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Background = item.IsFocused
                    ? new SolidColorBrush(Color.FromArgb(255, 248, 250, 252))
                    : new SolidColorBrush(Color.FromArgb(158, 226, 232, 240)),
                BorderBrush = item.IsFocused
                    ? new SolidColorBrush(Color.FromArgb(92, 255, 255, 255))
                    : new SolidColorBrush(Colors.Transparent),
                BorderThickness = new Thickness(item.IsFocused ? 0.5 : 0),
                Opacity = item.IsRunning ? 1.0 : 0.0
            };
            MotionKit.AttachImplicitOffsetAndScale(indicator, MotionKit.SelectionGlideDamping, MotionKit.SelectionGlidePeriodMs);
            var indicatorSlot = new Grid { Width = 18, Height = 5, HorizontalAlignment = HorizontalAlignment.Center };
            indicatorSlot.Children.Add(indicator);

            container.Children.Add(iconVisual);
            container.Children.Add(indicatorSlot);

            var btn = new Button
            {
                Content = container,
                Width = 44,
                Height = 44,
                Padding = new Thickness(0),
                CornerRadius = new CornerRadius(11),
                Background = item.IsFocused
                    ? new SolidColorBrush(Color.FromArgb(22, 255, 255, 255))
                    : new SolidColorBrush(Colors.Transparent),
                BorderBrush = item.IsFocused
                    ? new SolidColorBrush(Color.FromArgb(28, 255, 255, 255))
                    : new SolidColorBrush(Colors.Transparent),
                BorderThickness = new Thickness(item.IsFocused ? 1 : 0)
            };

            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(btn, item.Title);
            ToolTipService.SetToolTip(btn, item.IsRunning ? item.Title + " · Hold to see windows" : item.Title);

            var captured = item;
            AppGrid.EnableImageDrop(btn,captured);
            if(captured.IsRunning)AppGrid.DragThrough(btn,()=>{var entries=App.Dock.Group(captured);if(entries.Count>0)new AppGrid(entries).Activate();});
            bool exposed=false;
            var hold=new DispatcherTimer{Interval=TimeSpan.FromMilliseconds(440)};
            hold.Tick+=(_,_)=>{
                hold.Stop();
                if(_dragActive || !btn.IsLoaded || App.GamingMode.IsActive || (Win32InteropHelper.GetAsyncKeyState(1)&0x8000)==0)return;
                var group=App.Dock.Group(captured);
                if(group.Count==0)return;
                exposed=true;
                _previewHoverTimer.Stop();
                _previewWindow?.HideImmediate();
                new AppGrid(group).Activate();
            };
            btn.AddHandler(UIElement.PointerReleasedEvent,new PointerEventHandler((_,_)=>{ hold.Stop(); MotionKit.AnimateMicroPress(btn, pressed: false); }),true);
            btn.PointerExited+=(_,_)=>hold.Stop();
            btn.PointerCanceled+=(_,_)=>hold.Stop();
            btn.Unloaded+=(_,_)=>hold.Stop();
            btn.Tag = item.Key;
            btn.Click += (_, _) =>
            {
                if(exposed){exposed=false;return;}
                if (_suppressNextClick)
                {
                    _suppressNextClick = false;
                    return;
                }
                _previewHoverTimer.Stop();
                _previewWindow?.HideImmediate();
                PlayDockLaunchBounce(btn);
                bool shiftDown = (Win32InteropHelper.GetAsyncKeyState(Win32InteropHelper.VK_SHIFT) & 0x8000) != 0;
                if (shiftDown)
                {
                    App.Dock.LaunchNewWindow(captured);
                }
                else
                {
                    App.Dock.ActivateOrLaunch(captured);
                }
            };
            btn.ContextFlyout = BuildItemContextMenu(captured);
            btn.PointerEntered += (_, _) =>
            {
                if (!_dragActive && _openFlyoutCount == 0)
                {
                    int idx = _dockButtons.IndexOf(btn);
                    if (idx >= 0) ApplyParabolicHover(idx);

                    if (App.Settings.ShowDockWindowPreviews && captured.IsRunning && captured.Hwnd != IntPtr.Zero && _openFlyoutCount == 0)
                    {
                        _pendingPreviewItem = captured;
                        _pendingPreviewBtn = btn;
                        _previewWindow?.CancelPendingHide();
                        _previewHoverTimer.Stop();
                        _previewHoverTimer.Start();
                    }
                    else
                    {
                        _previewHoverTimer.Stop();
                        _previewWindow?.ScheduleHide();
                    }
                }
            };

            btn.PointerWheelChanged += (_, we) =>
            {
                if (!captured.IsRunning || captured.Hwnd == IntPtr.Zero) return;
                int delta = we.GetCurrentPoint(btn).Properties.MouseWheelDelta;
                if (delta == 0) return;
                HandleRunningDockIconWheel(captured, delta);
                we.Handled = true;
            };

            btn.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler((s, e) =>
            {
                var props = e.GetCurrentPoint(btn).Properties;
                exposed=false;
                if (props.IsLeftButtonPressed)
                {
                    MotionKit.AnimateMicroPress(btn, pressed: true, pressedScale: 0.90f);
                    if (captured.IsRunning) hold.Start();
                }
                if (props.IsMiddleButtonPressed)
                {
                    _previewHoverTimer.Stop();
                    _previewWindow?.HideImmediate();
                    PlayDockLaunchBounce(btn);
                    App.Dock.LaunchNewWindow(captured);
                    e.Handled = true;
                    return;
                }
                if (captured.IsPinned)
                {
                    OnDockItemPointerPressed(btn, captured.Key, e);
                }
            }), true);

            if (item.IsPinned)
            {
                btn.AddHandler(UIElement.PointerMovedEvent, new PointerEventHandler((s, e) => OnDockItemPointerMoved(btn, e)), true);
                btn.AddHandler(UIElement.PointerReleasedEvent, new PointerEventHandler((s, e) => FinishDockDrag(btn, e, commit: true)), true);
                btn.AddHandler(UIElement.PointerCanceledEvent, new PointerEventHandler((s, e) => FinishDockDrag(btn, e, commit: false)), true);
                btn.AddHandler(UIElement.PointerCaptureLostEvent, new PointerEventHandler((s, e) => FinishDockDrag(btn, e, commit: false)), true);
            }

            // Enable Translation property so hover animation NEVER overwrites StackPanel's layout Offset.X
            ElementCompositionPreview.SetIsTranslationEnabled(btn, true);
            var visual = ElementCompositionPreview.GetElementVisual(btn);
            visual.CenterPoint = new Vector3(22f, 40f, 0f);

            _dockButtons.Add(btn);
            DockItemsPanel.Children.Add(btn);
        }

        int extraDockItems = 0;
        var quizlet = App.Integrations.GetPinnedQuizletSet();
        if (quizlet is not null)
        {
            var qBtn = new Button
            {
                Width = 44,
                Height = 44,
                Padding = new Thickness(0),
                CornerRadius = new CornerRadius(12),
                Background = new SolidColorBrush(Color.FromArgb(26, 255, 255, 255)),
                BorderBrush = new SolidColorBrush(Color.FromArgb(32, 255, 255, 255)),
                BorderThickness = new Thickness(1),
                Content = new FontIcon { Glyph = "\uE736", FontSize = 16, Foreground = new SolidColorBrush(Color.FromArgb(255, 236, 242, 250)) }
            };
            ToolTipService.SetToolTip(qBtn, $"Quizlet · {quizlet.Title} (Resume {quizlet.LastMode})");
            qBtn.Click += (_, _) =>
            {
                try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(quizlet.ResumeUrl) { UseShellExecute = true }); } catch { }
            };
            DockItemsPanel.Children.Add(qBtn);
            extraDockItems++;
        }

        var xboxActive = App.Integrations.XboxInstalls.FirstOrDefault(x => x.IsInstalling);
        if (App.Integrations.IsEnabled("xbox") && xboxActive is not null)
        {
            var xBtn = new Button
            {
                Width = 44,
                Height = 44,
                Padding = new Thickness(0),
                CornerRadius = new CornerRadius(12),
                Background = new SolidColorBrush(Color.FromArgb(26, 255, 255, 255)),
                BorderBrush = new SolidColorBrush(Color.FromArgb(32, 255, 255, 255)),
                BorderThickness = new Thickness(1),
                Content = new StackPanel
                {
                    Spacing = 1,
                    VerticalAlignment = VerticalAlignment.Center,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    Children =
                    {
                        new FontIcon { Glyph = "\uE7FC", FontSize = 13, Foreground = new SolidColorBrush(Color.FromArgb(255, 236, 242, 250)) },
                        new TextBlock { Text = $"{xboxActive.ProgressPercent:F0}%", FontSize = 10.5, Foreground = new SolidColorBrush(Color.FromArgb(255, 196, 208, 224)), HorizontalAlignment = HorizontalAlignment.Center }
                    }
                }
            };
            ToolTipService.SetToolTip(xBtn, $"Xbox · Installing {xboxActive.GameTitle} ({xboxActive.ProgressPercent:F0}%)");
            xBtn.Click += (_, _) =>
            {
                try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("xbox://") { UseShellExecute = true }); } catch { }
            };
            DockItemsPanel.Children.Add(xBtn);
            extraDockItems++;
        }

        _pinnedButtonCount = items.Count(x => x.IsPinned);
        _currentWidthDip = ComputeTargetWidthDip(items.Count + extraDockItems);
    }

    private void ShowPendingDockPreview()
    {
        if (!_isInitialized || _dragActive || _openFlyoutCount > 0 || !App.Settings.ShowDockWindowPreviews) return;
        var item = _pendingPreviewItem;
        var btn = _pendingPreviewBtn;
        if (item is null || btn is null || !item.IsRunning || item.Hwnd == IntPtr.Zero) return;

        try
        {
            if (!Win32InteropHelper.GetWindowRect(_hwnd, out var dockRect)) return;
            uint dpi = Win32InteropHelper.GetDpiForWindow(_hwnd);
            double scale = dpi > 0 ? dpi / 96.0 : 1.0;

            var ptDip = btn.TransformToVisual(RootGrid).TransformPoint(new global::Windows.Foundation.Point(btn.ActualWidth * 0.5, 0));
            int anchorX = dockRect.Left + (int)Math.Round(ptDip.X * scale);
            (_previewWindow ??= new DockPreviewWindow()).ShowForItem(item, anchorX, dockRect.Top, _hwnd);
        }
        catch { }
    }

    private void OnDockItemPointerPressed(Button btn, string itemKey, PointerRoutedEventArgs e)
    {
        var props = e.GetCurrentPoint(btn).Properties;
        if (!props.IsLeftButtonPressed || _openFlyoutCount > 0) return;

        _dragButton = btn;
        _dragItemKey = itemKey;
        _dragStartX = e.GetCurrentPoint(DockItemsPanel).Position.X;
        _dragCurrentIndex = _dockButtons.IndexOf(btn);
        _dragActive = false;
        _suppressNextClick = false;
        btn.CapturePointer(e.Pointer);
    }

    private void OnDockItemPointerMoved(Button btn, PointerRoutedEventArgs e)
    {
        if (_dragButton != btn || string.IsNullOrEmpty(_dragItemKey) || _pinnedButtonCount <= 1) return;

        double x = e.GetCurrentPoint(DockItemsPanel).Position.X;
        double dx = x - _dragStartX;
        if (!_dragActive && Math.Abs(dx) <= 6.0) return;

        if (!_dragActive)
        {
            _dragActive = true;
            _suppressNextClick = true;
            ApplyParabolicHover(-1);
            var visual = ElementCompositionPreview.GetElementVisual(btn);
            visual.Scale = new Vector3(1.12f, 1.12f, 1.0f);
            visual.Opacity = 0.88f;
            visual.Properties.InsertVector3("Translation", new Vector3(0f, -6f, 0f));
        }

        // Retain pointer capture until release. Detaching the button here ends the gesture.
        double pitch = btn.ActualWidth + btn.Margin.Left + btn.Margin.Right + DockItemsPanel.Spacing;
        int target = ReliabilityHelpers.DockDropIndex(x, pitch, _pinnedButtonCount);
        if (target < 0) return;
        _dragCurrentIndex = target;
        int start = _dockButtons.IndexOf(btn);
        if (start < 0) return;
        float offset = (float)Math.Clamp(dx, -start * pitch, (_pinnedButtonCount - 1 - start) * pitch);
        ElementCompositionPreview.GetElementVisual(btn).Properties.InsertVector3("Translation", new Vector3(offset, -6f, 0f));
    }

    private void FinishDockDrag(Button btn, PointerRoutedEventArgs e, bool commit)
    {
        if (_dragButton != btn) return;

        bool wasDragging = _dragActive;
        bool changed = commit && wasDragging && _dragItemKey is not null && _dragCurrentIndex >= 0
            && App.Dock.ReorderPinnedItem(_dragItemKey, _dragCurrentIndex);
        _dragButton = null;
        _dragItemKey = null;
        _dragActive = false;
        _dragCurrentIndex = -1;

        try { btn.ReleasePointerCapture(e.Pointer); } catch { }

        var visual = ElementCompositionPreview.GetElementVisual(btn);
        visual.Scale = Vector3.One;
        visual.Opacity = 1.0f;
        visual.Properties.InsertVector3("Translation", Vector3.Zero);

        if (wasDragging)
        {
            if (changed) App.Settings.SavePinnedDockOrder(App.Dock.GetPinnedOrder());
            _lastSignature = string.Empty;
            RefreshDockItems();
        }
    }

    private static void PlayDockLaunchBounce(Button btn)
    {
        if (DisplayMotionHelper.IsReducedMotionEnabled()) return;
        try
        {
            var visual = ElementCompositionPreview.GetElementVisual(btn);
            var compositor = visual.Compositor;

            var easeOut = compositor.CreateCubicBezierEasingFunction(new Vector2(0.22f, 1f), new Vector2(0.36f, 1f));
            var easeIn = compositor.CreateCubicBezierEasingFunction(new Vector2(0.64f, 0f), new Vector2(0.78f, 0f));

            DisplayMotionHelper.BeginCompositorClockBoost();
            var batch = compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
            batch.Completed += (_, _) => DisplayMotionHelper.EndCompositorClockBoost();

            var bounce = compositor.CreateVector3KeyFrameAnimation();
            bounce.Duration = DisplayMotionHelper.ComputeTransitionDuration(TimeSpan.FromMilliseconds(440));
            bounce.InsertKeyFrame(0.00f, new Vector3(0f, 0f, 0f));
            bounce.InsertKeyFrame(0.30f, new Vector3(0f, -13f, 0f), easeOut);
            bounce.InsertKeyFrame(0.56f, new Vector3(0f, 0f, 0f), easeIn);
            bounce.InsertKeyFrame(0.78f, new Vector3(0f, -5f, 0f), easeOut);
            bounce.InsertKeyFrame(1.00f, new Vector3(0f, 0f, 0f), easeIn);
            visual.StartAnimation("Translation", bounce);

            var scaleRecover = MotionKit.IslandExpandSpring(compositor, Vector3.One);
            visual.StartAnimation(nameof(visual.Scale), scaleRecover);

            batch.End();
        }
        catch { }
    }

    private void ApplyParabolicHover(int hoveredIdx)
    {
        if (hoveredIdx < 0 || hoveredIdx >= _dockButtons.Count)
        {
            _lastHoverPointerX = double.NaN;
            ApplyGaussianHover(double.NaN);
            return;
        }
        double centerX = hoveredIdx * 48.0 + 22.0;
        _lastHoverPointerX = centerX;
        ApplyGaussianHover(centerX);
    }

    private void ApplyGaussianHover(double pointerX)
    {
        try
        {
            bool active = !double.IsNaN(pointerX);
            bool reduced = DisplayMotionHelper.IsReducedMotionEnabled();
            const double peakBoost = 0.20;
            const double maxLiftDip = 5.0;
            const double sigma = 68.0;
            const double pushSigma = 82.0;
            const double maxPushDip = 4.2;

            for (int i = 0; i < _dockButtons.Count; i++)
            {
                var btn = _dockButtons[i];
                var visual = ElementCompositionPreview.GetElementVisual(btn);
                var compositor = visual.Compositor;

                float targetScale = 1.0f;
                float targetLiftY = 0.0f;
                float targetPushX = 0.0f;

                if (active)
                {
                    double btnCenterX = i * 48.0 + 22.0;
                    double dx = btnCenterX - pointerX;
                    targetScale = (float)MotionMath.GaussianMagnification(dx, peakBoost, sigma);
                    targetLiftY = -(float)MotionMath.GaussianLiftDip(dx, maxLiftDip, sigma);

                    double absDx = Math.Abs(dx);
                    if (absDx > 1.0)
                    {
                        double spread = MotionMath.GaussianLiftDip(dx, maxPushDip, pushSigma) * (1.0 - Math.Exp(-absDx / 34.0));
                        targetPushX = (float)(Math.Sign(dx) * spread);
                    }
                }

                if (reduced)
                {
                    visual.StopAnimation(nameof(visual.Scale));
                    visual.StopAnimation("Translation");
                    visual.Scale = new Vector3(targetScale, targetScale, 1.0f);
                    visual.Properties.InsertVector3("Translation", new Vector3(targetPushX, targetLiftY, 0.0f));
                }
                else
                {
                    float damping = active ? 0.78f : 0.86f;
                    var scaleAnim = compositor.CreateSpringVector3Animation();
                    scaleAnim.DampingRatio = damping;
                    scaleAnim.Period = TimeSpan.FromMilliseconds(36);
                    scaleAnim.FinalValue = new Vector3(targetScale, targetScale, 1.0f);

                    var transAnim = compositor.CreateSpringVector3Animation();
                    transAnim.DampingRatio = damping;
                    transAnim.Period = TimeSpan.FromMilliseconds(36);
                    transAnim.FinalValue = new Vector3(targetPushX, targetLiftY, 0.0f);

                    visual.StartAnimation(nameof(visual.Scale), scaleAnim);
                    visual.StartAnimation("Translation", transAnim);
                }
            }
        }
        catch (Exception ex)
        {
            Win32InteropHelper.Log($"DockWindow.ApplyGaussianHover error: {ex.Message}");
        }
    }

    private void RefreshRecycleBin(bool force)
    {
        if (!force && (DateTimeOffset.UtcNow - _lastRecycleBinCheck).TotalSeconds < 15.0)
        {
            return;
        }
        _lastRecycleBinCheck = DateTimeOffset.UtcNow;

        try
        {
            var snap = App.RecycleBin.Query();
            if (snap.Icon is not null)
            {
                RecycleBinImage.Source = snap.Icon;
                RecycleBinImage.Visibility = Visibility.Visible;
                RecycleBinFallbackIcon.Visibility = Visibility.Collapsed;
            }
            else
            {
                RecycleBinImage.Visibility = Visibility.Collapsed;
                RecycleBinFallbackIcon.Visibility = Visibility.Visible;
            }

            string sizeSuffix = snap.SizeBytes > 0 ? $" · {FormatBytes(snap.SizeBytes)}" : string.Empty;
            string tip = snap.ItemCount == 0
                ? "Recycle Bin (Empty)"
                : snap.ItemCount == 1
                    ? $"Recycle Bin (1 item{sizeSuffix})"
                    : $"Recycle Bin ({snap.ItemCount} items{sizeSuffix})";
            ToolTipService.SetToolTip(RecycleBinButton, tip);
            if (RecycleBinEmptySubItem is not null)
            {
                RecycleBinEmptySubItem.IsEnabled = snap.ItemCount > 0;
            }
        }
        catch (Exception ex)
        {
            Win32InteropHelper.Log($"DockWindow.RefreshRecycleBin error: {ex.Message}");
        }
    }

    private static string FormatBytes(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        double kb = bytes / 1024.0;
        if (kb < 1024.0) return $"{kb:0.#} KB";
        double mb = kb / 1024.0;
        if (mb < 1024.0) return $"{mb:0.#} MB";
        return $"{mb / 1024.0:0.##} GB";
    }

    private DateTime _downloadsClearedUtc = ReadDownloadsClearTime();
    private static DateTime ReadDownloadsClearTime()
    {
        try
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Nectar\Hints");
            if (key?.GetValue("DownloadsClearedUtc") is long ticks && ticks >= 0 && ticks <= DateTime.MaxValue.Ticks)
                return new DateTime(ticks, DateTimeKind.Utc);
        }
        catch { }
        return DateTime.MinValue;
    }

    private void SetDownloadsClearTime(DateTime cutoff)
    {
        _downloadsClearedUtc = cutoff;
        try
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(@"Software\Nectar\Hints");
            key.SetValue("DownloadsClearedUtc", cutoff.Ticks, Microsoft.Win32.RegistryValueKind.QWord);
        }
        catch { }
    }

    private void HandleRunningDockIconWheel(DockItem item, int wheelDelta)
    {
        try
        {
            // Check if this app has multiple windows in Alt-Tab list for smooth cycling
            var appWindows = !string.IsNullOrWhiteSpace(item.ExecutablePath)
                ? App.Dock.GetAltTabWindows(24)
                    .Where(w => string.Equals(w.ExecutablePath, item.ExecutablePath, StringComparison.OrdinalIgnoreCase))
                    .ToList()
                : [];

            if (appWindows.Count > 1)
            {
                IntPtr fg = Win32InteropHelper.GetForegroundWindow();
                int idx = appWindows.FindIndex(w => w.Hwnd == fg);
                int nextIdx = idx < 0
                    ? 0
                    : (idx + (wheelDelta > 0 ? 1 : -1) + appWindows.Count) % appWindows.Count;
                DockService.FocusWindow(appWindows[nextIdx].Hwnd);
                return;
            }

            if (wheelDelta > 0)
            {
                DockService.FocusWindow(item.Hwnd);
            }
            else if (!Win32InteropHelper.IsIconic(item.Hwnd))
            {
                _ = Win32InteropHelper.ShowWindow(item.Hwnd, Win32InteropHelper.SW_MINIMIZE);
            }
        }
        catch { }
    }

    private void OpenDownloadsPopover(bool pinned)
    {
        try
        {
            if (!Win32InteropHelper.GetWindowRect(_hwnd, out var dockRect)) return;
            uint dpi = Win32InteropHelper.GetDpiForWindow(_hwnd);
            double scale = dpi > 0 ? dpi / 96.0 : 1.0;
            var ptDip = DownloadsStackButton.TransformToVisual(RootGrid)
                .TransformPoint(new global::Windows.Foundation.Point(DownloadsStackButton.ActualWidth * 0.5, 0));
            int anchorX = dockRect.Left + (int)Math.Round(ptDip.X * scale);
            _previewHoverTimer.Stop();
            _previewWindow?.HideImmediate();
            (_downloadsPopover ??= new DockDownloadsPopoverWindow()).ShowAtDock(
                anchorX,
                dockRect.Top,
                _hwnd,
                pinned,
                getClearedUtc: () => _downloadsClearedUtc,
                setClearedUtc: SetDownloadsClearTime);
        }
        catch (Exception ex)
        {
            Win32InteropHelper.Log($"DockWindow.OpenDownloadsPopover error: {ex.Message}");
        }
    }

    private void DownloadsStackButton_Click(object sender, RoutedEventArgs e)
    {
        _downloadsHoverTimer.Stop();
        OpenDownloadsPopover(pinned: true);
    }

    private void DownloadsStackButton_PointerEntered(object sender, PointerRoutedEventArgs e)
    {
        if (_dragActive || _openFlyoutCount > 0 || App.GamingMode.IsActive) return;
        _downloadsPopover?.CancelPendingHide();
        if (_downloadsPopover?.IsVisible == true) return;
        _downloadsHoverTimer.Stop();
        _downloadsHoverTimer.Start();
    }

    private void DownloadsStackButton_PointerExited(object sender, PointerRoutedEventArgs e)
    {
        _downloadsHoverTimer.Stop();
        _downloadsPopover?.ScheduleHide();
    }

    private void RecycleBinButton_Click(object sender, RoutedEventArgs e)
    {
        App.RecycleBin.OpenRecycleBin();
    }

    private void RecycleBinOpen_Click(object sender, RoutedEventArgs e)
    {
        App.RecycleBin.OpenRecycleBin();
    }

    private async void RecycleBinEmpty_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            await App.RecycleBin.EmptyAsync();
            RefreshRecycleBin(force: true);
        }
        catch (Exception ex)
        {
            Win32InteropHelper.Log($"DockWindow.RecycleBinEmpty_Click error: {ex.Message}");
        }
    }

    private async void TrayOverflowButton_Click(object sender, RoutedEventArgs e)
    {
        // Left-click opens Windows' real background system tray overflow popup right above ^
        double scale = Win32InteropHelper.GetScaleFactor(_hwnd);
        int chevronScreenX = _dockRightPx - (int)Math.Round(170.0 * scale);
        try
        {
            var transform = TrayOverflowButton.TransformToVisual(RootGrid);
            var pt = transform.TransformPoint(new Point(TrayOverflowButton.ActualWidth / 2.0, 0));
            chevronScreenX = _dockLeftPx + (int)Math.Round(pt.X * scale);
        }
        catch { }

        try
        {
            bool opened = await App.Taskbar.ToggleWindowsTrayOverflowAsync(chevronScreenX, _dockTopPx);
            if (!opened)
            {
                // Reuse existing ContextFlyout if available so flyout tracking stays accurate
                (TrayOverflowButton.ContextFlyout as MenuFlyout ?? BuildNectarUtilityMenu()).ShowAt(TrayOverflowButton);
            }
        }
        catch (Exception ex)
        {
            Win32InteropHelper.Log($"DockWindow.TrayOverflowButton_Click error: {ex.Message}");
        }
    }

    private MenuFlyout TrackFlyout(MenuFlyout flyout)
    {
        flyout.Opening += TrackedFlyout_Opening;
        flyout.Closed += TrackedFlyout_Closed;
        return flyout;
    }

    private void TrackedFlyout_Opening(object? sender, object e)
    {
        _openFlyoutCount++;
        _lastPointerInsideTime = DateTimeOffset.UtcNow;
        if (_isAutoHidden) StartHwndSlide(hide: false);
    }

    private void TrackedFlyout_Closed(object? sender, object e)
    {
        _openFlyoutCount = Math.Max(0, _openFlyoutCount - 1);
        _lastPointerInsideTime = DateTimeOffset.UtcNow;
    }

    private void OnDisplayPreferencesChanged(object? sender, EventArgs e)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            _lastClockText = string.Empty;
            UpdateStatusCluster(forceSystemPoll: false);
        });
    }

    private void OnPresetChanged(object? sender, GlassPresetSpec spec)
    {
        DispatcherQueue.TryEnqueue(() => ApplyGlassPreset(spec));
    }

    private void ApplyGlassPreset(GlassPresetSpec spec)
    {
        bool isLight = DisplayMotionHelper.ResolveEffectiveTheme(spec) == ElementTheme.Light;
        bool lightweight = App.GamingMode.IsActive || App.StreamingMode.IsActive;
        DockOutlinePath.Fill = new SolidColorBrush(spec.DockSurfaceFill);
        DockOutlinePath.Stroke = GlassChromeHelper.CreateSpecularRimBrush(isLight);
        if (DockInnerTopSheen is not null)
        {
            DockInnerTopSheen.Background = GlassChromeHelper.CreateInnerTopSheenBrush(isLight);
            DockInnerTopSheen.Opacity = lightweight ? 0.0 : 1.0;
        }
        _glassChrome?.UpdateState(isLight, lightweight);
        if (_acrylicController is not null)
        {
            DisplayMotionHelper.ApplyLiquidGlassMaterial(
                _acrylicController,
                _backdropConfig,
                spec,
                useDockSurface: true,
                lightweightMode: lightweight);
        }
    }

    private void OnStartOrSearchChanged(object? sender, bool isOpen)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            _startRevealPinned = isOpen;
            if (isOpen)
            {
                _lastPointerInsideTime = DateTimeOffset.UtcNow;
                if (_isAutoHidden) StartHwndSlide(hide: false);
            }
            else
            {
                _lastPointerInsideTime = DateTimeOffset.UtcNow;
            }
        });
    }

    public void RevealForSearch()
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            _lastPointerInsideTime = DateTimeOffset.UtcNow;
            if (_isAutoHidden) StartHwndSlide(hide: false);
        });
    }

    public int GetDockTopPx() => _dockTopPx;

    private void OnBareWinKeyTapped(object? sender, EventArgs e) => RevealForSearch();

    private void VolumeFlyout_Click(object sender, RoutedEventArgs e)
    {
        if (Application.Current is App app) app.ToggleVolumeFlyout();
    }

    private void VolumeFlyout_PointerWheelChanged(object sender, PointerRoutedEventArgs e)
    {
        int delta = e.GetCurrentPoint(RootGrid).Properties.MouseWheelDelta;
        if (delta == 0) return;
        if (Application.Current is App app)
        {
            app.StepVolumeFromWheel(delta > 0 ? 2 : -2);
        }
        e.Handled = true;
    }

    private void ClockCluster_Click(object sender, RoutedEventArgs e)
    {
        if (Application.Current is App app) app.OpenCalendarAgenda();
    }

    private MenuFlyout BuildClockPowerMenu()
    {
        var flyout = TrackFlyout(new MenuFlyout());

        var calItem = new MenuFlyoutItem { Text = "Open Calendar Agenda", Icon = new FontIcon { Glyph = "" } };
        calItem.Click += (_, _) => { if (Application.Current is App app) app.OpenCalendarAgenda(); };
        flyout.Items.Add(calItem);

        flyout.Items.Add(new MenuFlyoutSeparator());

        var lockItem = new MenuFlyoutItem { Text = "Lock PC", Icon = new FontIcon { Glyph = "" } };
        lockItem.Click += (_, _) => _ = Win32InteropHelper.LockWorkStation();
        flyout.Items.Add(lockItem);

        var sleepItem = new MenuFlyoutItem { Text = "Sleep", Icon = new FontIcon { Glyph = "" } };
        sleepItem.Click += (_, _) => _ = Win32InteropHelper.SetSuspendState(false, false, false);
        flyout.Items.Add(sleepItem);

        var restartSub = new MenuFlyoutSubItem { Text = "Restart", Icon = new FontIcon { Glyph = "" } };
        var restartConfirm = new MenuFlyoutItem { Text = "Confirm Restart Now", Icon = new FontIcon { Glyph = "" } };
        restartConfirm.Click += (_, _) =>
        {
            try { Process.Start(new ProcessStartInfo("shutdown.exe", "/r /t 0") { CreateNoWindow = true, UseShellExecute = false }); } catch { }
        };
        restartSub.Items.Add(restartConfirm);
        flyout.Items.Add(restartSub);

        var shutdownSub = new MenuFlyoutSubItem { Text = "Shut Down", Icon = new FontIcon { Glyph = "" } };
        var shutdownConfirm = new MenuFlyoutItem { Text = "Confirm Shut Down Now", Icon = new FontIcon { Glyph = "" } };
        shutdownConfirm.Click += (_, _) =>
        {
            try { Process.Start(new ProcessStartInfo("shutdown.exe", "/s /t 0") { CreateNoWindow = true, UseShellExecute = false }); } catch { }
        };
        shutdownSub.Items.Add(shutdownConfirm);
        flyout.Items.Add(shutdownSub);

        flyout.Items.Add(new MenuFlyoutSeparator());

        var settingsItem = new MenuFlyoutItem { Text = "Nectar Settings", Icon = new FontIcon { Glyph = "" } };
        settingsItem.Click += (_, _) => { if (Application.Current is App app) app.OpenSettings(); };
        flyout.Items.Add(settingsItem);

        return flyout;
    }

    private MenuFlyout BuildNectarUtilityMenu()
    {
        var flyout = TrackFlyout(new MenuFlyout());

        var welcome = new MenuFlyoutItem { Text = "Get started with Nectar" };
        welcome.Click += (_, _) => DesktopTools.Open("Welcome");
        flyout.Items.Add(welcome);
        var browse = new MenuFlyoutItem { Text="Browse Nectar actions" };
        browse.Click += (_,_) => ((App)Application.Current).ShowSpotlight("? ");
        flyout.Items.Add(browse);
        var desktop=new MenuFlyoutItem{Text="Show or restore desktop"};
        desktop.Click+=(_,_)=>ExplorerTools.Desktop();
        flyout.Items.Add(desktop);
        var tools = new MenuFlyoutSubItem { Text="Desktop tools", Icon=new FontIcon { Glyph="\uE8B7" } };
        foreach (var (tab,label) in new[]{("Files","Browse files"),("Basket","File basket"),
            ("Sort","Sort downloads"),("Park","Park a window"),("Keys","Shortcuts & Explorer menu")})
        {
            var cmd = new MenuFlyoutItem { Text=label };
            cmd.Click += (_,_)=>DesktopTools.Open(tab);
            tools.Items.Add(cmd);
        }
        flyout.Items.Add(tools);
        var findMyItem = new MenuFlyoutItem
        {
            Text = "Find My (Devices & AirTags)",
            Icon = new FontIcon { Glyph = "\uE707" }
        };
        findMyItem.Click += (_, _) => (Application.Current as App)?.OpenFindMy();
        flyout.Items.Add(findMyItem);

        var trayItem = new MenuFlyoutItem
        {
            Text = "Windows Taskbar Settings",
            Icon = new FontIcon { Glyph = "\uE713" }
        };
        trayItem.Click += (_, _) =>
        {
            try
            {
                Process.Start(new ProcessStartInfo("ms-settings:taskbar") { UseShellExecute = true });
            }
            catch { }
        };
        flyout.Items.Add(trayItem);

        var settingsItem = new MenuFlyoutItem
        {
            Text = "Nectar Settings",
            Icon = new FontIcon { Glyph = "\uE713" }
        };
        settingsItem.Click += (_, _) =>
        {
            if (Application.Current is App app) app.OpenSettings();
        };
        flyout.Items.Add(settingsItem);

        var restoreItem = new MenuFlyoutItem
        {
            Text = "Restore Native Taskbar",
            Icon = new FontIcon { Glyph = "\uE73F" }
        };
        restoreItem.Click += (_, _) =>
        {
            App.Taskbar.HideTaskbar = false;
            App.Taskbar.Restore();
            App.Settings.SaveToDisk();
        };
        flyout.Items.Add(restoreItem);

        flyout.Items.Add(new MenuFlyoutSeparator());

        var exitItem = new MenuFlyoutItem
        {
            Text = "Exit Nectar",
            Icon = new FontIcon { Glyph = "\uE7E8" }
        };
        exitItem.Click += (_, _) =>
        {
            (Application.Current as App)?.RequestGracefulExit();
        };
        flyout.Items.Add(exitItem);

        return flyout;
    }

    private MenuFlyout BuildItemContextMenu(DockItem item)
    {
        var flyout = TrackFlyout(new MenuFlyout());

        var pinItem = new MenuFlyoutItem
        {
            Text = item.IsPinned ? "Unpin from Dock" : "Pin to Dock",
            Icon = new FontIcon { Glyph = item.IsPinned ? "\uE77A" : "\uE718" }
        };
        pinItem.Click += (_, _) =>
        {
            if (item.IsPinned) App.Dock.UnpinItem(item);
            else App.Dock.PinItem(item);
            _lastSignature = string.Empty;
            RefreshDockItems();
        };
        flyout.Items.Add(pinItem);

        var newWinItem = new MenuFlyoutItem
        {
            Text = "New Window",
            Icon = new FontIcon { Glyph = "\uE8A7" }
        };
        newWinItem.Click += (_, _) => App.Dock.LaunchNewWindow(item);
        flyout.Items.Add(newWinItem);

        string? fileTarget = !string.IsNullOrWhiteSpace(item.ExecutablePath) ? item.ExecutablePath : item.LaunchTarget;
        if (!string.IsNullOrWhiteSpace(fileTarget) && System.IO.File.Exists(fileTarget))
        {
            string capturedPath = fileTarget;
            var openLocItem = new MenuFlyoutItem
            {
                Text = "Open File Location",
                Icon = new FontIcon { Glyph = "\uE838" }
            };
            openLocItem.Click += (_, _) =>
            {
                try
                {
                    using var _ = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                    {
                        FileName = "explorer.exe",
                        Arguments = $"/select,\"{capturedPath}\"",
                        UseShellExecute = true
                    });
                }
                catch { }
            };
            flyout.Items.Add(openLocItem);
        }

        if (item.IsRunning && item.Hwnd != IntPtr.Zero)
        {
            flyout.Items.Add(new MenuFlyoutSeparator());

            var snapSub = new MenuFlyoutSubItem
            {
                Text = "Snap Window",
                Icon = new FontIcon { Glyph = "\uE740" }
            };
            (string Label, SnapLayout? Zone)[] snapEntries =
            [
                ("Left Half", SnapLayout.LeftHalf),
                ("Right Half", SnapLayout.RightHalf),
                ("Center 70%", SnapLayout.Center70),
                ("Left Third", SnapLayout.LeftThird),
                ("Center Third", SnapLayout.CenterThird),
                ("Right Third", SnapLayout.RightThird),
                ("Maximize", SnapLayout.Maximize),
                ("Move to Next Monitor", null)
            ];
            foreach (var (label, zone) in snapEntries)
            {
                var capturedZone = zone;
                var snapItem = new MenuFlyoutItem { Text = label };
                snapItem.Click += (_, _) =>
                {
                    if (capturedZone.HasValue) WindowSnapService.SnapWindow(item.Hwnd, capturedZone.Value);
                    else WindowSnapService.MoveWindowToNextMonitor(item.Hwnd);
                };
                snapSub.Items.Add(snapItem);
            }
            flyout.Items.Add(snapSub);

            var minimizeItem = new MenuFlyoutItem
            {
                Text = "Minimize",
                Icon = new FontIcon { Glyph = "\uE921" }
            };
            minimizeItem.Click += (_, _) => _ = Win32InteropHelper.ShowWindow(item.Hwnd, Win32InteropHelper.SW_MINIMIZE);
            flyout.Items.Add(minimizeItem);

            var closeItem = new MenuFlyoutItem
            {
                Text = "Close Window",
                Icon = new FontIcon { Glyph = "\uE8BB" }
            };
            closeItem.Click += (_, _) =>
            {
                App.Dock.CloseWindow(item);
                _lastSignature = string.Empty;
            };
            flyout.Items.Add(closeItem);
        }

        return flyout;
    }

    private void UpdateStatusCluster(bool forceSystemPoll)
    {
        try
        {
            var now = DateTime.Now;
            string clockStr = App.Settings.FormatTime(now);
            if (clockStr != _lastClockText)
            {
                _lastClockText = clockStr;
                DockClockText.Text = clockStr;
                DockDateText.Text = now.ToString("MMM d");
                PositionAndClipDock(force: false);
            }

            if (!forceSystemPoll && (DateTimeOffset.UtcNow - _lastStatusPoll).TotalSeconds < 5.0)
            {
                return;
            }
            _lastStatusPoll = DateTimeOffset.UtcNow;

            bool online = App.SystemControl.IsNetworkAvailable();
            NetworkIcon.Glyph = online ? "\uE701" : "\uEB55";

            bool muted = App.SystemControl.GetMuted();
            int vol = App.SystemControl.GetVolumePercent();
            VolumeIcon.Glyph = muted || vol == 0 ? "\uE74F"
                : vol < 35 ? "\uE993"
                : vol < 70 ? "\uE994"
                : "\uE767";

            var battery = App.SystemControl.GetBatteryInfo();
            if (battery.HasBattery)
            {
                bool wasCollapsed = BatteryStatusButton.Visibility != Visibility.Visible;
                BatteryStatusButton.Visibility = Visibility.Visible;
                BatteryPercentText.Text = $"{battery.Percent}%";
                BatteryIcon.Glyph = battery.IsCharging ? "\uE83E" : "\uE83F";
                if (wasCollapsed)
                {
                    PositionAndClipDock(force: false);
                }
            }
            else
            {
                BatteryStatusButton.Visibility = Visibility.Collapsed;
            }
        }
        catch (Exception ex)
        {
            Win32InteropHelper.Log($"DockWindow.UpdateStatusCluster error: {ex.Message}");
        }
    }

    private void ControlsCluster_Click(object sender, RoutedEventArgs e)
    {
        if (Application.Current is App app)
        {
            app.OpenIslandTab(2);
        }
    }

    private void StatusCluster_Click(object sender, RoutedEventArgs e)
    {
        if (Application.Current is App app)
        {
            app.OpenIslandTab(0);
        }
    }

    private double ComputeTargetWidthDip(int itemCount)
    {
        double measured = 0;
        try
        {
            if (DockContentPanel is not null)
            {
                DockContentPanel.InvalidateMeasure();
                DockContentPanel.Measure(new Size(double.PositiveInfinity, DockHeightDip));
                measured = DockContentPanel.DesiredSize.Width;
            }
        }
        catch { }

        double fallbackItems = Math.Max(1, itemCount) * 48.0;
        double fallbackRecycle = 56.0;
        double fallbackCluster = BatteryStatusButton?.Visibility == Visibility.Visible ? 250.0 : 196.0;
        double contentWidth = measured > 10.0 ? measured : (fallbackItems + fallbackRecycle + fallbackCluster);
        double padX = DockSurface is not null ? (DockSurface.Padding.Left + DockSurface.Padding.Right) : 22.0;
        return Math.Max(MinDockWidthDip, Math.Ceiling(contentWidth + padX + (EarWidthDip * 2.0) + 6.0));
    }

    private void PositionAndClipDock(bool force)
    {
        try
        {
            var monitor = Win32InteropHelper.GetPrimaryMonitorInfo(_hwnd);
            double scale = Win32InteropHelper.GetScaleFactor(_hwnd);
            _physicalBottomPx = monitor.rcMonitor.Bottom;
            var bounds = App.Taskbar.HideTaskbar || monitor.rcWork.Height <= 0 || monitor.rcWork.Width <= 0
                ? monitor.rcMonitor : monitor.rcWork;
            int monitorWidthPx = bounds.Width;
            int monitorHeightPx = bounds.Height;
            if (monitorWidthPx <= 0 || monitorHeightPx <= 0)
            {
                return;
            }

            _currentWidthDip = ComputeTargetWidthDip(_currentItems.Count);
            double maxDip = Math.Max(MinDockWidthDip, (monitorWidthPx / scale) - 48.0);
            double widthDip = Math.Clamp(_currentWidthDip, MinDockWidthDip, maxDip);
            int widthPx = Math.Max(240, (int)Math.Round(widthDip * scale));
            int heightPx = Math.Max(50, (int)Math.Round(DockHeightDip * scale));

            int x = bounds.Left + (monitorWidthPx - widthPx) / 2;
            int y = bounds.Bottom - heightPx;

            bool sizeChanged = widthPx != _dockWidthPx || heightPx != _dockHeightPx || x != _dockLeftPx || y != _dockTopPx || bounds.Bottom != _monitorBottomPx;
            if (!force && !sizeChanged)
            {
                return;
            }

            _dockLeftPx = x;
            _dockRightPx = x + widthPx;
            _dockTopPx = y;
            _dockWidthPx = widthPx;
            _dockHeightPx = heightPx;
            _monitorLeftPx = bounds.Left;
            _monitorRightPx = bounds.Right;
            _monitorBottomPx = bounds.Bottom;

            if (!_isAutoHidden)
            {
                Win32InteropHelper.SetWindowPos(
                    _hwnd,
                    Win32InteropHelper.HWND_TOPMOST,
                    x,
                    y,
                    widthPx,
                    heightPx,
                    Win32InteropHelper.SWP_NOACTIVATE | Win32InteropHelper.SWP_SHOWWINDOW | Win32InteropHelper.SWP_FRAMECHANGED);
            }
            else
            {
                // Keep hidden HWND width/height synchronized with DockOutlinePath and curved clip region
                Win32InteropHelper.SetWindowPos(
                    _hwnd,
                    IntPtr.Zero,
                    x,
                    y,
                    widthPx,
                    heightPx,
                    Win32InteropHelper.SWP_NOZORDER | Win32InteropHelper.SWP_NOACTIVATE);
            }

            UpdateDockOutlinePath(widthDip);
            if (_isAutoHidden)
            {
                _regionDirtyWhileHidden = true;
            }
            else
            {
                _regionDirtyWhileHidden = false;
                ApplyCurvedEarRegion(widthPx, heightPx, scale, redraw: true);
            }
        }
        catch (Exception ex)
        {
            Win32InteropHelper.Log($"DockWindow.PositionAndClipDock error: {ex}");
        }
    }

    private void UpdateDockOutlinePath(double w)
    {
        double h = DockHeightDip;
        double ear = EarWidthDip;
        double r = TopCornerRadiusDip;

        var figure = new PathFigure
        {
            StartPoint = new Point(0, h),
            IsClosed = true,
            IsFilled = true
        };

        // Left concave ear: (0, h) -> (ear, h - ear)
        figure.Segments.Add(new BezierSegment
        {
            Point1 = new Point(ear * 0.65, h),
            Point2 = new Point(ear, h - ear * 0.35),
            Point3 = new Point(ear, h - ear)
        });
        figure.Segments.Add(new LineSegment { Point = new Point(ear, r) });

        // Top-left convex corner
        figure.Segments.Add(new BezierSegment
        {
            Point1 = new Point(ear, 0),
            Point2 = new Point(ear + r * 0.45, 0),
            Point3 = new Point(ear + r, 0)
        });
        figure.Segments.Add(new LineSegment { Point = new Point(w - ear - r, 0) });

        // Top-right convex corner
        figure.Segments.Add(new BezierSegment
        {
            Point1 = new Point(w - ear - r * 0.45, 0),
            Point2 = new Point(w - ear, 0),
            Point3 = new Point(w - ear, r)
        });
        figure.Segments.Add(new LineSegment { Point = new Point(w - ear, h - ear) });

        // Right concave ear
        figure.Segments.Add(new BezierSegment
        {
            Point1 = new Point(w - ear, h - ear * 0.35),
            Point2 = new Point(w - ear * 0.65, h),
            Point3 = new Point(w, h)
        });

        var geo = new PathGeometry();
        geo.Figures.Add(figure);
        DockOutlinePath.Data = geo;
    }

    private void ApplyCurvedEarRegion(int wPx, int hPx, double scale, bool redraw = true)
    {
        if (wPx <= 0 || hPx <= 0)
        {
            return;
        }

        try
        {
            double ear = EarWidthDip * scale;
            double r = TopCornerRadiusDip * scale;

            var pts = BuildExactCurvedEarPolygonPx(wPx, hPx, ear, r);
            if (pts.Length >= 6)
            {
                IntPtr rgn = Win32InteropHelper.CreatePolygonRgn(pts, pts.Length, Win32InteropHelper.WINDING);
                Win32InteropHelper.ApplyWindowRegion(_hwnd, rgn, redraw && !_isAutoHidden);
            }
        }
        catch (Exception ex)
        {
            Win32InteropHelper.Log($"DockWindow SetWindowRgn warning: {ex.Message}");
        }
    }

    private static Win32InteropHelper.POINT[] BuildExactCurvedEarPolygonPx(int w, int h, double ear, double r)
    {
        var pts = new List<Win32InteropHelper.POINT>(160);
        const int steps = 32;

        static Win32InteropHelper.POINT Cubic(double t, double x0, double y0, double x1, double y1, double x2, double y2, double x3, double y3)
        {
            double u = 1.0 - t;
            double x = u * u * u * x0 + 3 * u * u * t * x1 + 3 * u * t * t * x2 + t * t * t * x3;
            double y = u * u * u * y0 + 3 * u * u * t * y1 + 3 * u * t * t * y2 + t * t * t * y3;
            return new Win32InteropHelper.POINT { X = (int)Math.Round(x), Y = (int)Math.Round(y) };
        }

        // Left concave ear: (0, h) -> (ear, h - ear)
        for (int i = 0; i <= steps; i++)
        {
            double t = (double)i / steps;
            pts.Add(Cubic(t, 0, h, ear * 0.65, h, ear, h - ear * 0.35, ear, h - ear));
        }

        // Top-left convex corner: (ear, r) -> (ear + r, 0)
        for (int i = 0; i <= steps; i++)
        {
            double t = (double)i / steps;
            pts.Add(Cubic(t, ear, r, ear, 0, ear + r * 0.45, 0, ear + r, 0));
        }

        // Top-right convex corner: (w - ear - r, 0) -> (w - ear, r)
        for (int i = 0; i <= steps; i++)
        {
            double t = (double)i / steps;
            pts.Add(Cubic(t, w - ear - r, 0, w - ear - r * 0.45, 0, w - ear, 0, w - ear, r));
        }

        // Right concave ear: (w - ear, h - ear) -> (w, h)
        for (int i = 0; i <= steps; i++)
        {
            double t = (double)i / steps;
            pts.Add(Cubic(t, w - ear, h - ear, w - ear, h - ear * 0.35, w - ear * 0.65, h, w, h));
        }

        return pts.ToArray();
    }
}
