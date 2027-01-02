using System.Numerics;
using Microsoft.UI;
using Microsoft.UI.Composition;
using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media;
using Nectar.WinUI.Interop;
using Nectar.WinUI.Services;
using Windows.UI;
using WinRT;
using WinRT.Interop;

namespace Nectar.WinUI.Windows;

public sealed partial class AltTabWindow : Window
{
    private const double OrbitSizeDip = 460.0;
    private const double OrbitRadiusDip = 168.0;
    private const double CenterDip = OrbitSizeDip / 2.0;
    private const double NodeSlotDip = 60.0;
    private const int MaxVisibleSlots = 12;

    private readonly IntPtr _hwnd;
    private DesktopAcrylicController? _acrylicController;
    private SystemBackdropConfiguration? _backdropConfig;

    private readonly List<Border> _nodeContainers = [];
    private readonly DispatcherTimer _releaseWatchdog = new() { Interval = TimeSpan.FromMilliseconds(75) };
    private IReadOnlyList<AltTabEntry> _entries = [];
    private IntPtr _activeThumb = IntPtr.Zero;
    private int _selectedIndex;
    private int _orbitAnchorIndex;
    private bool _isVisible;
    private long _sessionId;
    private int _wheelAccum;
    private int _lastRgnSizePx;
#if CI_SMOKE || DEBUG
    private double _smokeThumbnailBottom;
    internal bool SmokePreviewFits()
    {
        var title = SelectedTitleText.TransformToVisual(OrbitCircleSurface).TransformPoint(new global::Windows.Foundation.Point(0, 0));
        return _activeThumb != IntPtr.Zero && _smokeThumbnailBottom > 0 &&
            title.Y > _smokeThumbnailBottom;
    }
#endif
    private bool _isInitialized;
    private static readonly SolidColorBrush MonochromeActiveBorder = new(Color.FromArgb(242, 255, 255, 255));
    private static readonly SolidColorBrush MonochromeActiveBg = new(Color.FromArgb(245, 28, 32, 44));
    private static readonly SolidColorBrush MonochromeIdleBorder = new(Color.FromArgb(32, 255, 255, 255));
    private static readonly SolidColorBrush MonochromeIdleBg = new(Color.FromArgb(228, 21, 24, 33));
    private static readonly SolidColorBrush OverflowIdleBorder = new(Color.FromArgb(40, 255, 255, 255));

    public AltTabWindow()
    {
        InitializeComponent();
        _hwnd = WindowNative.GetWindowHandle(this);

        ConfigureWindowChrome();
        ConfigureObsidianAcrylic();
        _glassChrome = GlassChromeHelper.Attach(
            OrbitCircleSurface,
            OrbitCircleSurface,
            OrbitSheenOverlay,
            null,
            isLightTheme: DisplayMotionHelper.ResolveEffectiveTheme(App.Settings.CurrentPreset) == ElementTheme.Light,
            lightweightMode: App.GamingMode.IsActive || App.StreamingMode.IsActive);
        Closed += (_, _) => _glassChrome?.Dispose();
        ApplyGlassPreset(App.Settings.CurrentPreset);
        App.Settings.PresetChanged += OnPresetChanged;

        Win32InteropHelper.ShowWindow(_hwnd, Win32InteropHelper.SW_HIDE);
        PreviewFrame.PointerPressed += (_, pe) =>
        {
            if (!_isVisible || _entries.Count == 0) return;
            var props = pe.GetCurrentPoint(PreviewFrame).Properties;
            if (props.IsMiddleButtonPressed)
            {
                CloseEntryAndRebalance(_selectedIndex);
                pe.Handled = true;
            }
            else if (props.IsLeftButtonPressed)
            {
                CommitAndHide();
                pe.Handled = true;
            }
        };
        OrbitCircleSurface.PointerWheelChanged += (_, we) =>
        {
            if (!_isVisible || _entries.Count <= 1) return;
            _wheelAccum += we.GetCurrentPoint(OrbitCircleSurface).Properties.MouseWheelDelta;
            if (Math.Abs(_wheelAccum) >= 120)
            {
                int step = _wheelAccum > 0 ? -1 : 1;
                _wheelAccum %= 120;
                CycleSelection(step);
                we.Handled = true;
            }
        };
        _releaseWatchdog.Tick += (_, _) =>
        {
            if (!_isVisible || _sessionId == 0) { _releaseWatchdog.Stop(); return; }
            DismissStockWindowsSwitcher();
            if ((Win32InteropHelper.GetAsyncKeyState(Win32InteropHelper.VK_MENU) & 0x8000) == 0)
            {
                _releaseWatchdog.Stop();
                CommitAndHide(_sessionId);
            }
        };
        _isInitialized = true;

        Activated += (_, _) => { if (_backdropConfig is not null) _backdropConfig.IsInputActive = true; };

        Closed += (_, _) =>
        {
            _releaseWatchdog.Stop();
            UnregisterActiveThumbnail();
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
        Win32InteropHelper.ApplyBorderlessOverlayStyles(_hwnd, Win32InteropHelper.DWMWCP_DONOTROUND, nonActivating: true);
        Win32InteropHelper.ExtendFrameForAcrylic(_hwnd);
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
                GlassSurfaceKind.AltTab,
                lightweightMode: App.GamingMode.IsActive || App.StreamingMode.IsActive);
        }
        _glassChrome?.UpdateState(DisplayMotionHelper.ResolveEffectiveTheme(spec) == ElementTheme.Light, App.GamingMode.IsActive || App.StreamingMode.IsActive);
    }

    private void ConfigureObsidianAcrylic()
    {
        try
        {
            if (!DesktopAcrylicController.IsSupported())
            {
                OrbitCircleSurface.Background = new SolidColorBrush(Color.FromArgb(242, 9, 11, 16));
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
                GlassSurfaceKind.AltTab,
                lightweightMode: App.GamingMode.IsActive || App.StreamingMode.IsActive);

            _acrylicController.AddSystemBackdropTarget(this.As<ICompositionSupportsSystemBackdrop>());
            _acrylicController.SetSystemBackdropConfiguration(_backdropConfig);
        }
        catch
        {
            OrbitCircleSurface.Background = new SolidColorBrush(Color.FromArgb(242, 9, 11, 16));
        }
    }

    public void ShowAndCycle(int delta, long sessionId = 0)
    {
        if (!_isInitialized) return;
        DispatcherQueue.TryEnqueue(() =>
        {
            try
            {
                if (sessionId != 0 && (App.AltTabHook.InterceptionStopped || !App.AltTabHook.IsEnabled || App.GamingMode.IsActive)) { App.AltTabHook.NotifyHidden(sessionId); return; }
                _sessionId = sessionId;
                _wheelAccum = 0;
                UnregisterActiveThumbnail();

                var list = App.Dock.GetAltTabWindows(MaxVisibleSlots).ToList();
                if (list.Count == 0)
                {
                    App.AltTabHook.NotifyHidden(sessionId);
                    return;
                }

                foreach(var handle in tucked.Keys.Where(h=>!Tucked(h)).ToList()) tucked.Remove(handle);
                _entries = list;
                _selectedIndex = list.Count > 1
                    ? (delta >= 0 ? 1 : list.Count - 1)
                    : 0;

                var monitor = Win32InteropHelper.GetPrimaryMonitorInfo(_hwnd);
                double scale = Win32InteropHelper.GetScaleFactor(_hwnd);
                int sizePx = (int)Math.Round(OrbitSizeDip * scale);
                int x = monitor.rcMonitor.Left + (monitor.rcMonitor.Width - sizePx) / 2;
                int y = monitor.rcMonitor.Top + (monitor.rcMonitor.Height - sizePx) / 2;

                DismissStockWindowsSwitcher();
                Win32InteropHelper.SetWindowPos(
                    _hwnd,
                    Win32InteropHelper.HWND_TOPMOST,
                    x,
                    y,
                    sizePx,
                    sizePx,
                    Win32InteropHelper.SWP_NOACTIVATE | Win32InteropHelper.SWP_SHOWWINDOW | Win32InteropHelper.SWP_FRAMECHANGED);

                if (_lastRgnSizePx != sizePx)
                {
                    _lastRgnSizePx = sizePx;
                    IntPtr rgn = Win32InteropHelper.CreateEllipticRgn(0, 0, sizePx + 1, sizePx + 1);
                    Win32InteropHelper.ApplyWindowRegion(_hwnd, rgn, true);
                }

                BuildOrbitalNodes(list);
                _isVisible = true;
                if (sessionId != 0) _releaseWatchdog.Start();
                UpdateOrbitLayoutAndPreview(animate: false, scale);
            }
            catch (Exception ex)
            {
                Win32InteropHelper.Log($"AltTabWindow.ShowAndCycle error: {ex}");
                HideOverlayCore();
            }
        });
    }

    public void CycleSelection(int delta)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            if (!_isVisible || _entries.Count == 0) return;

            _selectedIndex = (_selectedIndex + delta) % _entries.Count;
            if (_selectedIndex < 0) _selectedIndex += _entries.Count;

            double scale = Win32InteropHelper.GetScaleFactor(_hwnd);
            UpdateOrbitLayoutAndPreview(animate: true, scale);
        });
    }

    private readonly Dictionary<nint,uint> tucked=[];
    private double[] _nodeAnglesRad = Array.Empty<double>();
    private GlassChromeAttachment? _glassChrome;
    private bool Tucked(nint handle)
    {
        Win32InteropHelper.GetWindowThreadProcessId(handle,out uint pid);
        return tucked.TryGetValue(handle,out uint owner) && owner==pid && Win32InteropHelper.IsIconic(handle);
    }

    public void ToggleSelectedApp()
    {
        DispatcherQueue.TryEnqueue(()=>{
            if(!_isVisible || _entries.Count==0)return;
            var selected=_entries[_selectedIndex];
            var group=_entries.Where(w=>w.Hwnd==selected.Hwnd ||
                !string.IsNullOrEmpty(selected.ExecutablePath) && string.Equals(w.ExecutablePath,selected.ExecutablePath,StringComparison.OrdinalIgnoreCase)).ToList();
            bool restore=group.Any(w=>Tucked(w.Hwnd));
            foreach(var w in group)
            {
                if(restore)
                {
                    if(Tucked(w.Hwnd))Win32InteropHelper.ShowWindow(w.Hwnd,4);
                    tucked.Remove(w.Hwnd);
                }
                else if(!Win32InteropHelper.IsIconic(w.Hwnd))
                {
                    Win32InteropHelper.GetWindowThreadProcessId(w.Hwnd,out uint pid);
                    tucked[w.Hwnd]=pid;
                    Win32InteropHelper.ShowWindow(w.Hwnd,7);
                }
            }
            SelectedTitleText.Text=restore?selected.Title:"Hidden · H to restore";
        });
    }

    public void CommitAndHide(long expectedSessionId = 0)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            if (expectedSessionId != 0 && expectedSessionId != _sessionId) return;
            if (!_isVisible) return;
            IntPtr target = IntPtr.Zero;
            if (_isVisible && _selectedIndex >= 0 && _selectedIndex < _entries.Count)
            {
                target = _entries[_selectedIndex].Hwnd;
            }

            if(Tucked(target))target=0;
            HideOverlayCore();

            if (target != IntPtr.Zero)
            {
                DockService.FocusWindow(target);
            }
        });
    }

    private const uint WmCancelMode = 0x001F;

    /// <summary>
    /// Anti-overlap guard: if Windows' stock switcher (MultitaskingViewFrame / TaskSwitcherWnd)
    /// appears concurrently with Orbit, dismiss/hide it immediately so the two never overlap.
    /// </summary>
    private static void DismissStockWindowsSwitcher()
    {
        try
        {
            ReadOnlySpan<string> stockClasses = ["MultitaskingViewFrame", "TaskSwitcherWnd"];
            foreach (string cls in stockClasses)
            {
                IntPtr hwnd = IntPtr.Zero;
                while ((hwnd = Win32InteropHelper.FindWindowExW(IntPtr.Zero, hwnd, cls, null)) != IntPtr.Zero)
                {
                    if (!Win32InteropHelper.IsWindowVisible(hwnd)) continue;
                    _ = Win32InteropHelper.PostMessageW(hwnd, WmCancelMode, IntPtr.Zero, IntPtr.Zero);
                    _ = Win32InteropHelper.ShowWindow(hwnd, Win32InteropHelper.SW_HIDE);
                }
            }
        }
        catch { }
    }

    public void CancelAndHide()
    {
        DispatcherQueue.TryEnqueue(HideOverlayCore);
    }

    private void CloseEntryAndRebalance(int index)
    {
        if (!_isVisible || index < 0 || index >= _entries.Count) return;
        var target = _entries[index];
        if (target.Hwnd != IntPtr.Zero)
        {
            _ = Win32InteropHelper.PostMessageW(target.Hwnd, Win32InteropHelper.WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
        }

        var remaining = _entries.Where((_, i) => i != index).ToList();
        if (remaining.Count == 0)
        {
            HideOverlayCore();
            return;
        }

        _entries = remaining;
        _selectedIndex = Math.Clamp(_selectedIndex >= index ? Math.Max(0, _selectedIndex - 1) : _selectedIndex, 0, remaining.Count - 1);
        _orbitAnchorIndex = Math.Clamp(_orbitAnchorIndex, 0, Math.Min(remaining.Count, MaxVisibleSlots) - 1);
        _nodeAnglesRad = Array.Empty<double>();
        BuildOrbitalNodes(remaining);
        UpdateOrbitLayoutAndPreview(animate: true, Win32InteropHelper.GetScaleFactor(_hwnd), rotate: false);
    }

    private void UpdateCenterMetadataOnly(int index)
    {
        if (index < 0 || index >= _entries.Count) return;
        var sel = _entries[index];
        SelectedTitleText.Text = sel.Title;
        SelectedAppText.Text = !string.IsNullOrWhiteSpace(sel.ExecutablePath)
            ? System.IO.Path.GetFileNameWithoutExtension(sel.ExecutablePath)
            : "Window";
        CounterText.Text = $"{index + 1}/{_entries.Count}";
    }

    private void BuildOrbitalNodes(IReadOnlyList<AltTabEntry> entries)
    {
        OrbitNodesCanvas.Children.Clear();
        _nodeContainers.Clear();

        int visibleCount = Math.Min(entries.Count, MaxVisibleSlots);
        if (entries.Count > MaxVisibleSlots)
        {
            OverflowBadge.Visibility = Visibility.Visible;
            OverflowBadgeText.Text = $"+{entries.Count - MaxVisibleSlots} more";
        }
        else
        {
            OverflowBadge.Visibility = Visibility.Collapsed;
        }

        double iconSize = visibleCount > 9 ? 26.0 : 30.0;

        for (int i = 0; i < visibleCount; i++)
        {
            var entry = entries[i];

            FrameworkElement iconEl = entry.Icon is not null
                ? new Image { Source = entry.Icon, Width = iconSize, Height = iconSize, Stretch = Stretch.Uniform }
                : new FontIcon { Glyph = "\uE737", FontSize = 20, Foreground = new SolidColorBrush(Colors.White) };

            var node = new Border
            {
                Width = NodeSlotDip,
                Height = NodeSlotDip,
                CornerRadius = new CornerRadius(NodeSlotDip / 2.0),
                Background = new SolidColorBrush(Color.FromArgb(230, 21, 24, 33)),
                BorderBrush = new SolidColorBrush(Color.FromArgb(32, 255, 255, 255)),
                BorderThickness = new Thickness(1.25),
                Child = iconEl
            };

            ToolTipService.SetToolTip(node, entry.Title);

            int capturedIdx = i;
            node.PointerEntered += (_, _) =>
            {
                if (!_isVisible || capturedIdx < 0 || capturedIdx >= _entries.Count) return;
                if (_selectedIndex != capturedIdx)
                {
                    _selectedIndex = capturedIdx;
                    // Do not rotate icons away from a stationary mouse pointer.
                    UpdateOrbitLayoutAndPreview(animate: true, Win32InteropHelper.GetScaleFactor(_hwnd), rotate: false);
                }
                else
                {
                    UpdateCenterMetadataOnly(capturedIdx);
                }
            };
            node.PointerPressed += (_, pe) =>
            {
                var props = pe.GetCurrentPoint(node).Properties;
                if (props.IsMiddleButtonPressed)
                {
                    CloseEntryAndRebalance(capturedIdx);
                    pe.Handled = true;
                }
                else if (props.IsLeftButtonPressed)
                {
                    _selectedIndex = capturedIdx;
                    CommitAndHide();
                    pe.Handled = true;
                }
            };

            // Position via Composition Visual Offset from (0,0)
            Canvas.SetLeft(node, 0);
            Canvas.SetTop(node, 0);
            OrbitNodesCanvas.Children.Add(node);
            _nodeContainers.Add(node);
        }
    }

    private void UpdateOrbitLayoutAndPreview(bool animate, double scale, bool rotate = true)
    {
        int count = _nodeContainers.Count;
        if (count == 0) return;

        bool inOverflow = _entries.Count > count && _selectedIndex >= count;
        int activeVisibleIdx = inOverflow ? -1 : (_selectedIndex % count);
        if (rotate) _orbitAnchorIndex = Math.Max(0, activeVisibleIdx);
        var activeBorder = App.Accent.MatchWindowsAccent
            ? App.Accent.CreateSolidBrush(255)
            : MonochromeActiveBorder;
        if (OverflowBadge is not null)
        {
            OverflowBadge.BorderBrush = inOverflow ? activeBorder : OverflowIdleBorder;
        }
        var activeBg = MonochromeActiveBg;
        var idleBorder = MonochromeIdleBorder;
        var idleBg = MonochromeIdleBg;
        bool shouldAnimate = animate && !App.GamingMode.IsActive && !DisplayMotionHelper.IsReducedMotionEnabled();

        bool hadPrevAngles = _nodeAnglesRad.Length == count;
        double[] nextAngles = new double[count];

        if (!animate && !DisplayMotionHelper.IsReducedMotionEnabled())
        {
            MotionKit.AnimateSurfaceEnter(OrbitCircleSurface, Vector3.Zero, fromScale: 0.88f, useIslandExpand: true);
        }

        for (int i = 0; i < count; i++)
        {
            var node = _nodeContainers[i];
            bool isApex = i == activeVisibleIdx;

            double angleDeg = -90.0 + (i - _orbitAnchorIndex) * (360.0 / count);
            double targetRad = angleDeg * Math.PI / 180.0;
            nextAngles[i] = targetRad;

            double angNorm = Math.Abs(MotionMath.ShortestArcDeltaRadians(targetRad, -Math.PI / 2.0)) / Math.PI;
            float x = (float)(CenterDip + OrbitRadiusDip * Math.Cos(targetRad) - NodeSlotDip / 2.0);
            float y = (float)(CenterDip + OrbitRadiusDip * Math.Sin(targetRad) - NodeSlotDip / 2.0);
            float baseScale = count > 9 ? 0.94f : 0.98f;
            float nodeScale = isApex ? 1.0f : (float)Math.Max(.90, baseScale - .04 * angNorm);
            float nodeOpacity = isApex ? 1.0f : (float)(0.92 - 0.28 * angNorm);

            node.BorderBrush = isApex ? activeBorder : idleBorder;
            node.BorderThickness = new Thickness(isApex ? 2.0 : 1.25);
            node.Background = isApex ? activeBg : idleBg;

            var visual = ElementCompositionPreview.GetElementVisual(node);
            visual.CenterPoint = new Vector3((float)(NodeSlotDip / 2.0), (float)(NodeSlotDip / 2.0), 0f);

            if (!shouldAnimate)
            {
                visual.StopAnimation(nameof(visual.Offset));
                visual.StopAnimation(nameof(visual.Scale));
                visual.StopAnimation(nameof(visual.Opacity));
                visual.Offset = new Vector3(x, y, 0f);
                visual.Scale = new Vector3(nodeScale, nodeScale, 1f);
                visual.Opacity = nodeOpacity;
            }
            else
            {
                var compositor = visual.Compositor;
                if (hadPrevAngles && Math.Abs(MotionMath.ShortestArcDeltaRadians(_nodeAnglesRad[i], targetRad)) > 0.01)
                {
                    double fromRad = _nodeAnglesRad[i];
                    var arcAnim = compositor.CreateVector3KeyFrameAnimation();
                    arcAnim.Duration = DisplayMotionHelper.ComputeTransitionDuration(TimeSpan.FromMilliseconds(185));
                    var ease = compositor.CreateCubicBezierEasingFunction(new Vector2(0.22f, 1f), new Vector2(0.36f, 1f));
                    for (int step = 1; step <= 5; step++)
                    {
                        float t = step / 5f;
                        double stepRad = MotionMath.InterpolateAngleRadians(fromRad, targetRad, t);
                        float sx = (float)(CenterDip + OrbitRadiusDip * Math.Cos(stepRad) - NodeSlotDip / 2.0);
                        float sy = (float)(CenterDip + OrbitRadiusDip * Math.Sin(stepRad) - NodeSlotDip / 2.0);
                        arcAnim.InsertKeyFrame(t, new Vector3(sx, sy, 0f), step == 5 ? ease : null);
                    }
                    visual.StartAnimation(nameof(visual.Offset), arcAnim);
                }
                else
                {
                    var offsetSpring = MotionKit.IslandExpandSpring(compositor, new Vector3(x, y, 0f));
                    visual.StartAnimation(nameof(visual.Offset), offsetSpring);
                }

                var scaleSpring = compositor.CreateSpringVector3Animation();
                scaleSpring.FinalValue = new Vector3(nodeScale, nodeScale, 1f);
                scaleSpring.DampingRatio = 0.98f;
                scaleSpring.Period = TimeSpan.FromMilliseconds(36);
                visual.StartAnimation(nameof(visual.Scale), scaleSpring);

                var opAnim = compositor.CreateScalarKeyFrameAnimation();
                opAnim.Duration = DisplayMotionHelper.ComputeTransitionDuration(TimeSpan.FromMilliseconds(150));
                opAnim.InsertKeyFrame(1f, nodeOpacity);
                visual.StartAnimation(nameof(visual.Opacity), opAnim);
            }
        }
        _nodeAnglesRad = nextAngles;

        // Update Central Metadata & DWM Thumbnail
        var sel = _entries[Math.Clamp(_selectedIndex, 0, _entries.Count - 1)];
        SelectedTitleText.Text = sel.Title;
        SelectedAppText.Text = !string.IsNullOrWhiteSpace(sel.ExecutablePath)
            ? System.IO.Path.GetFileNameWithoutExtension(sel.ExecutablePath)
            : "Window";
        CounterText.Text = $"{_selectedIndex + 1}/{_entries.Count}";

        UpdateCentralThumbnail(sel.Hwnd, scale);
    }

    private void UpdateCentralThumbnail(IntPtr srcHwnd, double scale)
    {
        UnregisterActiveThumbnail();
        if (srcHwnd == IntPtr.Zero || srcHwnd == _hwnd) return;

        if (Win32InteropHelper.DwmRegisterThumbnail(_hwnd, srcHwnd, out IntPtr thumb) != 0 || thumb == IntPtr.Zero)
        {
            return;
        }

        _activeThumb = thumb;

        // The central slot is fixed in XAML, so the fallback is valid even on
        // the first show before the layout pass has populated ActualWidth.
        const double inset = 2.0;
        double slotW = 210.0 - 2 * inset;
        double slotH = 132.0 - 2 * inset;
        double slotX = (OrbitSizeDip - slotW) / 2.0;
        double slotY = 149.0 + inset;
        OrbitCircleSurface.UpdateLayout();
        try
        {
            var t = PreviewFrame.TransformToVisual(OrbitCircleSurface).TransformPoint(new global::Windows.Foundation.Point(0, 0));
            if (t.X > 0 && t.Y > 0 && PreviewFrame.ActualWidth > 40 && PreviewFrame.ActualHeight > 40)
            {
                slotX = t.X + inset; slotY = t.Y + inset;
                slotW = PreviewFrame.ActualWidth - 2 * inset;
                slotH = PreviewFrame.ActualHeight - 2 * inset;
            }
        }
        catch { }

        double drawX = slotX;
        double drawY = slotY;
        double drawW = slotW;
        double drawH = slotH;

        if (Win32InteropHelper.DwmQueryThumbnailSourceSize(thumb, out var srcSize) == 0 && srcSize.x > 0 && srcSize.y > 0)
        {
            double aspect = (double)srcSize.x / srcSize.y;
            double slotAspect = slotW / slotH;
            if (aspect > slotAspect)
            {
                drawH = slotW / aspect;
                drawY = slotY + (slotH - drawH) / 2.0;
            }
            else
            {
                drawW = slotH * aspect;
                drawX = slotX + (slotW - drawW) / 2.0;
            }
        }

        var props = new Win32InteropHelper.DWM_THUMBNAIL_PROPERTIES
        {
            dwFlags = Win32InteropHelper.DWM_TNP_RECTDESTINATION
                    | Win32InteropHelper.DWM_TNP_VISIBLE
                    | Win32InteropHelper.DWM_TNP_OPACITY
                    | Win32InteropHelper.DWM_TNP_SOURCECLIENTAREAONLY,
            rcDestination = new Win32InteropHelper.RECT
            {
                Left = (int)Math.Round(drawX * scale),
                Top = (int)Math.Round(drawY * scale),
                Right = (int)Math.Round((drawX + drawW) * scale),
                Bottom = (int)Math.Round((drawY + drawH) * scale)
            },
            opacity = 255,
            fVisible = true,
            fSourceClientAreaOnly = false
        };

        Win32InteropHelper.DwmUpdateThumbnailProperties(thumb, ref props);
#if CI_SMOKE || DEBUG
        _smokeThumbnailBottom = drawY + drawH;
#endif
    }

    private void HideOverlayCore()
    {
        _releaseWatchdog.Stop();
        UnregisterActiveThumbnail();
        _isVisible = false;
        OrbitNodesCanvas.Children.Clear();
        _nodeContainers.Clear();
        _entries = [];
        Win32InteropHelper.ShowWindow(_hwnd, Win32InteropHelper.SW_HIDE);
        App.AltTabHook.NotifyHidden(_sessionId);
    }

    private void UnregisterActiveThumbnail()
    {
        if (_activeThumb != IntPtr.Zero)
        {
            try
            {
                Win32InteropHelper.DwmUnregisterThumbnail(_activeThumb);
            }
            catch { }
            _activeThumb = IntPtr.Zero;
        }
    }
}
