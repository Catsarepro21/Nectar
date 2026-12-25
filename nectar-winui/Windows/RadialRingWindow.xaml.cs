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
using Microsoft.UI.Xaml.Shapes;
using Nectar.WinUI.Interop;
using Nectar.WinUI.Services;
using WinRT;
using WinRT.Interop;
using Windows.ApplicationModel.DataTransfer;
using Windows.Foundation;
using Windows.Graphics.Imaging;
using Windows.Storage;
using Windows.Storage.Streams;
using Windows.UI;

namespace Nectar.WinUI.Windows;

/// <summary>
/// Monochrome obsidian Liquid Glass 6-wedge Radial Quick-Action Ring with in-place Convert sub-ring.
/// Summoned mid-drag via a quick horizontal cursor shake (no focus steal, no WH_MOUSE_LL timeout risk)
/// or on-demand via Spotlight. Auto-dismisses reliably on drop, Escape, or mouse release.
/// </summary>
public sealed partial class RadialRingWindow : Window
{
    private const double RingDiameterDip = 340.0;
    private const double CenterDip = RingDiameterDip * 0.5;
    private const double InnerRadiusDip = 62.0;
    private const double OuterRadiusDip = 158.0;
    private const double SliceGapDegrees = 4.6;
    private const int VkLButton = 0x01;
    private const int VkEscape = 0x1B;

    private readonly IntPtr _hwnd;
    private readonly DragShakeDetector _shakeDetector = new();
    private readonly DispatcherTimer _pollTimer;
    private DesktopAcrylicController? _acrylicController;
    private SystemBackdropConfiguration? _backdropConfig;

    private readonly List<SliceVisual> _sliceVisuals = [];
    private IReadOnlyList<RadialSliceSpec> _activeSlices = RadialRingEngine.BuildSlicesForFile(null);

    private bool _isVisible;
    private bool _openedForDrag;
    private bool _inConvertSubRing;
    private bool _wasLeftDown;
    private int _hoveredIndex = -1;
    private int _lastRgnSizePx;
    private string? _stagedFilePath;
    private long _shownAtTickMs;

    private static readonly Color IdleTextColor = Color.FromArgb(228, 228, 235, 245);
    private static readonly Color HoverTextColor = Color.FromArgb(255, 255, 255, 255);
    private static readonly SolidColorBrush ActiveNodeBgBrush = new(Color.FromArgb(248, 36, 42, 58));
    private static readonly SolidColorBrush IdleNodeBgBrush = new(Color.FromArgb(234, 21, 24, 33));
    private static readonly SolidColorBrush ActiveNodeBorderBrush = new(Color.FromArgb(235, 245, 248, 255));
    private static readonly SolidColorBrush IdleNodeBorderBrush = new(Color.FromArgb(42, 255, 255, 255));
    private static readonly SolidColorBrush HoverTextBrush = new(HoverTextColor);
    private static readonly SolidColorBrush IdleTextBrush = new(IdleTextColor);
    private static readonly SolidColorBrush IdleLabelBrush = new(Color.FromArgb(196, 203, 213, 225));
    private bool _isBloomAnimating;
    private long _bloomStartTick;
    private const double BloomDurationMs = 220.0;

    private static Brush CreateIdleSliceFill()
    {
        var g = new LinearGradientBrush { StartPoint = new Point(0.5, 0), EndPoint = new Point(0.5, 1) };
        g.GradientStops.Add(new GradientStop { Color = Color.FromArgb(212, 34, 40, 54), Offset = 0.0 });
        g.GradientStops.Add(new GradientStop { Color = Color.FromArgb(224, 21, 25, 36), Offset = 0.55 });
        g.GradientStops.Add(new GradientStop { Color = Color.FromArgb(232, 16, 20, 29), Offset = 1.0 });
        return g;
    }

    private static Brush CreateHoverSliceFill()
    {
        var g = new LinearGradientBrush { StartPoint = new Point(0.5, 0), EndPoint = new Point(0.5, 1) };
        g.GradientStops.Add(new GradientStop { Color = Color.FromArgb(238, 92, 104, 126), Offset = 0.0 });
        g.GradientStops.Add(new GradientStop { Color = Color.FromArgb(236, 62, 72, 90), Offset = 0.55 });
        g.GradientStops.Add(new GradientStop { Color = Color.FromArgb(238, 48, 56, 72), Offset = 1.0 });
        return g;
    }

    private static Brush CreateIdleSliceBorder()
    {
        var g = new LinearGradientBrush { StartPoint = new Point(0.5, 0), EndPoint = new Point(0.5, 1) };
        g.GradientStops.Add(new GradientStop { Color = Color.FromArgb(128, 255, 255, 255), Offset = 0.0 });
        g.GradientStops.Add(new GradientStop { Color = Color.FromArgb(48, 255, 255, 255), Offset = 0.6 });
        g.GradientStops.Add(new GradientStop { Color = Color.FromArgb(72, 255, 255, 255), Offset = 1.0 });
        return g;
    }

    private static Brush CreateHoverSliceBorder()
    {
        var g = new LinearGradientBrush { StartPoint = new Point(0.5, 0), EndPoint = new Point(0.5, 1) };
        g.GradientStops.Add(new GradientStop { Color = Color.FromArgb(245, 255, 255, 255), Offset = 0.0 });
        g.GradientStops.Add(new GradientStop { Color = Color.FromArgb(160, 226, 236, 250), Offset = 1.0 });
        return g;
    }

    private sealed record SliceVisual(
        Border NodeCircle,
        FontIcon Icon,
        TextBlock Label,
        ScaleTransform Scale);

    public RadialRingWindow()
    {
        InitializeComponent();
        _hwnd = WindowNative.GetWindowHandle(this);

        ConfigureWindowChrome();
        ConfigureAcrylic();
        RebuildSliceVisuals(_activeSlices);

        _pollTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(28) };
        _pollTimer.Tick += PollTimer_Tick;
        if (App.Settings.RadialRingEnabled)
        {
            _pollTimer.Start();
        }

        App.Settings.PresetChanged += OnPresetChanged;
        App.GamingMode.GamingModeChanged += OnGamingModeChanged;

        Closed += (_, _) =>
        {
            StopBloomAnimation();
            _pollTimer.Stop();
            App.Settings.PresetChanged -= OnPresetChanged;
            App.GamingMode.GamingModeChanged -= OnGamingModeChanged;
            _acrylicController?.Dispose();
            _acrylicController = null;
        };

        Win32InteropHelper.ShowWindow(_hwnd, Win32InteropHelper.SW_HIDE);
    }

    public void SyncEnabledState()
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            if (App.Settings.RadialRingEnabled)
            {
                if (!_pollTimer.IsEnabled) _pollTimer.Start();
            }
            else
            {
                _pollTimer.Stop();
                _shakeDetector.Reset();
                if (_isVisible) HideRing();
            }
        });
    }

    public void ShowAtCursor(string? stagedFilePath = null, bool openedForDrag = false)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            if (App.GamingMode.IsActualGamingActive && openedForDrag) return;

            _stagedFilePath = stagedFilePath;
            _openedForDrag = openedForDrag;
            _inConvertSubRing = false;
            _shownAtTickMs = Environment.TickCount64;

            _activeSlices = RadialRingEngine.BuildSlicesForFile(stagedFilePath);
            RebuildSliceVisuals(_activeSlices);
            UpdateCenterHub(stagedFilePath, hoveredIndex: -1);

            PositionAtCursor();

            Win32InteropHelper.ShowWindow(_hwnd, Win32InteropHelper.SW_SHOWNOACTIVATE);
            _isVisible = true;
            SetHoveredSlice(-1);
            if (Environment.GetEnvironmentVariable("GITHUB_ACTIONS") != "true")
            {
                StartBloomAnimation();
            }
            else
            {
                StopBloomAnimation();
            }
        });
    }

    public void HideRing()
    {
        if (!_isVisible) return;
        _isVisible = false;
        _openedForDrag = false;
        _inConvertSubRing = false;
        _hoveredIndex = -1;
        StopBloomAnimation();
        Win32InteropHelper.ShowWindow(_hwnd, Win32InteropHelper.SW_HIDE);
    }

    private void EnterConvertSubRing(string? filePath)
    {
        _stagedFilePath = filePath ?? _stagedFilePath;
        _openedForDrag = false; // Stay open so the user can click a target format cleanly
        _inConvertSubRing = true;
        _activeSlices = RadialRingEngine.BuildConvertSubSlices(_stagedFilePath);
        RebuildSliceVisuals(_activeSlices);
        SetHoveredSlice(-1);
        UpdateCenterHub(_stagedFilePath, hoveredIndex: -1);
        StartBloomAnimation();
    }

    private void ReturnToMainRing()
    {
        _inConvertSubRing = false;
        _activeSlices = RadialRingEngine.BuildSlicesForFile(_stagedFilePath);
        RebuildSliceVisuals(_activeSlices);
        SetHoveredSlice(-1);
        UpdateCenterHub(_stagedFilePath, hoveredIndex: -1);
        StartBloomAnimation();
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

    private void ConfigureAcrylic()
    {
        if (!DesktopAcrylicController.IsSupported()) return;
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
            GlassSurfaceKind.Flyout,
            lightweightMode: App.GamingMode.IsActive || App.StreamingMode.IsActive);
        _acrylicController.AddSystemBackdropTarget(this.As<ICompositionSupportsSystemBackdrop>());
        _acrylicController.SetSystemBackdropConfiguration(_backdropConfig);
    }

    private void OnPresetChanged(object? sender, GlassPresetSpec spec)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            if (_acrylicController is null) return;
            DisplayMotionHelper.ApplyLiquidGlassMaterial(
                _acrylicController,
                _backdropConfig,
                spec,
                GlassSurfaceKind.Flyout,
                lightweightMode: App.GamingMode.IsActive || App.StreamingMode.IsActive);
        });
    }

    private void OnGamingModeChanged(object? sender, bool isGaming)
    {
        if (isGaming)
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                _shakeDetector.Reset();
                if (_isVisible) HideRing();
            });
        }
    }

    private void PositionAtCursor()
    {
        try
        {
            double scale = Win32InteropHelper.GetScaleFactor(_hwnd);
            int sizePx = (int)Math.Round(RingDiameterDip * scale);
            var monitor = Win32InteropHelper.GetPrimaryMonitorInfo(_hwnd);

            double cursorX = (monitor.rcWork.Left + monitor.rcWork.Right) * 0.5;
            double cursorY = (monitor.rcWork.Top + monitor.rcWork.Bottom) * 0.5;
            if (Win32InteropHelper.GetCursorPos(out var pt))
            {
                cursorX = pt.X;
                cursorY = pt.Y;
            }

            var (left, top) = RadialRingEngine.ClampRingOrigin(
                cursorX, cursorY, sizePx,
                monitor.rcWork.Left, monitor.rcWork.Top,
                monitor.rcWork.Right, monitor.rcWork.Bottom,
                margin: 14.0 * scale);

            Win32InteropHelper.SetWindowPos(
                _hwnd, Win32InteropHelper.HWND_TOPMOST,
                (int)Math.Round(left), (int)Math.Round(top), sizePx, sizePx,
                Win32InteropHelper.SWP_NOACTIVATE);

            if (sizePx != _lastRgnSizePx)
            {
                _lastRgnSizePx = sizePx;
                IntPtr rgn = Win32InteropHelper.CreateEllipticRgn(0, 0, sizePx + 1, sizePx + 1);
                Win32InteropHelper.ApplyWindowRegion(_hwnd, rgn, redraw: true);
            }
        }
        catch { }
    }

    private void PollTimer_Tick(object? sender, object e)
    {
        if (!App.Settings.RadialRingEnabled || App.GamingMode.IsActualGamingActive)
        {
            _shakeDetector.Reset();
            if (_isVisible) HideRing();
            return;
        }

        bool escapeDown = (Win32InteropHelper.GetAsyncKeyState(VkEscape) & 0x8000) != 0;
        if (_isVisible && escapeDown)
        {
            HideRing();
            return;
        }

        bool leftDown = (Win32InteropHelper.GetAsyncKeyState(VkLButton) & 0x8000) != 0;
        var desiredInterval = (_isVisible || leftDown)
            ? TimeSpan.FromMilliseconds(28)
            : TimeSpan.FromMilliseconds(200);
        if (_pollTimer.Interval != desiredInterval) _pollTimer.Interval = desiredInterval;
        long nowMs = Environment.TickCount64;

        if (_isVisible && _openedForDrag && !leftDown && (nowMs - _shownAtTickMs) > 180)
        {
            HideRing();
            _wasLeftDown = false;
            _shakeDetector.Reset();
            return;
        }

        if (!leftDown)
        {
            if (_wasLeftDown)
            {
                _wasLeftDown = false;
                _shakeDetector.Reset();
            }
            return;
        }

        _wasLeftDown = true;

        if (!_isVisible && Win32InteropHelper.GetCursorPos(out var pt))
        {
            double scale = Win32InteropHelper.GetScaleFactor(_hwnd);
            if (_shakeDetector.AddSample(pt.X, pt.Y, nowMs, scale))
            {
                ShowAtCursor(stagedFilePath: null, openedForDrag: true);
            }
        }
    }

    private void RebuildSliceVisuals(IReadOnlyList<RadialSliceSpec> slices)
    {
        SlicesCanvas.Children.Clear();
        _sliceVisuals.Clear();

        int count = slices.Count;
        if (count == 0) return;

        const double orbitRadiusDip = 114.0;
        const double nodeSizeDip = 58.0;
        double stepDeg = 360.0 / count;

        for (int i = 0; i < count; i++)
        {
            var spec = slices[i];
            double centerAngleDeg = -90.0 + (i * stepDeg);
            double midRad = centerAngleDeg * Math.PI / 180.0;
            double cx = CenterDip + orbitRadiusDip * Math.Cos(midRad);
            double cy = CenterDip + orbitRadiusDip * Math.Sin(midRad);

            var scaleTransform = new ScaleTransform
            {
                CenterX = nodeSizeDip * 0.5,
                CenterY = nodeSizeDip * 0.5,
                ScaleX = 1.0,
                ScaleY = 1.0
            };

            var icon = new FontIcon
            {
                Glyph = spec.IconGlyph,
                FontSize = 18,
                Foreground = new SolidColorBrush(IdleTextColor),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };

            var nodeCircle = new Border
            {
                Width = nodeSizeDip,
                Height = nodeSizeDip,
                CornerRadius = new CornerRadius(nodeSizeDip * 0.5),
                Background = new SolidColorBrush(Color.FromArgb(234, 21, 24, 33)),
                BorderBrush = new SolidColorBrush(Color.FromArgb(42, 255, 255, 255)),
                BorderThickness = new Thickness(1.25),
                RenderTransform = scaleTransform,
                Child = icon,
                IsHitTestVisible = false
            };

            var label = new TextBlock
            {
                Text = spec.Label,
                FontFamily = new FontFamily("Segoe UI Variable"),
                FontSize = 10,
                FontWeight = Microsoft.UI.Text.FontWeights.Medium,
                Foreground = new SolidColorBrush(Color.FromArgb(196, 203, 213, 225)),
                TextAlignment = TextAlignment.Center,
                Width = 76,
                IsHitTestVisible = false
            };

            Canvas.SetLeft(nodeCircle, cx - nodeSizeDip * 0.5);
            Canvas.SetTop(nodeCircle, cy - nodeSizeDip * 0.5);
            SlicesCanvas.Children.Add(nodeCircle);

            // Tuck concise caption directly under each orbital node
            Canvas.SetLeft(label, cx - 38.0);
            Canvas.SetTop(label, cy + nodeSizeDip * 0.5 + 3.0);
            SlicesCanvas.Children.Add(label);

            _sliceVisuals.Add(new SliceVisual(nodeCircle, icon, label, scaleTransform));
        }
    }

    private static PathGeometry BuildAnnularWedgeGeometry(
        double cx, double cy, double innerR, double outerR, double startDeg, double endDeg)
    {
        double sRad = startDeg * Math.PI / 180.0;
        double eRad = endDeg * Math.PI / 180.0;
        bool isLargeArc = (endDeg - startDeg) > 180.0;

        var outerStart = new Point(cx + outerR * Math.Cos(sRad), cy + outerR * Math.Sin(sRad));
        var outerEnd = new Point(cx + outerR * Math.Cos(eRad), cy + outerR * Math.Sin(eRad));
        var innerEnd = new Point(cx + innerR * Math.Cos(eRad), cy + innerR * Math.Sin(eRad));
        var innerStart = new Point(cx + innerR * Math.Cos(sRad), cy + innerR * Math.Sin(sRad));

        var figure = new PathFigure { StartPoint = outerStart, IsClosed = true, IsFilled = true };
        figure.Segments.Add(new ArcSegment
        {
            Point = outerEnd,
            Size = new Size(outerR, outerR),
            SweepDirection = SweepDirection.Clockwise,
            IsLargeArc = isLargeArc
        });
        figure.Segments.Add(new LineSegment { Point = innerEnd });
        figure.Segments.Add(new ArcSegment
        {
            Point = innerStart,
            Size = new Size(innerR, innerR),
            SweepDirection = SweepDirection.Counterclockwise,
            IsLargeArc = isLargeArc
        });

        var geo = new PathGeometry();
        geo.Figures.Add(figure);
        return geo;
    }

    private void SetHoveredSlice(int index)
    {
        if (_hoveredIndex == index) return;
        _hoveredIndex = index;

        bool reduced = DisplayMotionHelper.IsReducedMotionEnabled();
        for (int i = 0; i < _sliceVisuals.Count; i++)
        {
            bool active = i == index;
            var v = _sliceVisuals[i];
            v.NodeCircle.Background = active ? ActiveNodeBgBrush : IdleNodeBgBrush;
            v.NodeCircle.BorderBrush = active ? ActiveNodeBorderBrush : IdleNodeBorderBrush;
            v.NodeCircle.BorderThickness = new Thickness(active ? 2.0 : 1.25);
            v.Icon.Foreground = active ? HoverTextBrush : IdleTextBrush;
            v.Label.Foreground = active ? HoverTextBrush : IdleLabelBrush;

            float targetScale = active ? 1.14f : 1.0f;
            if (reduced)
            {
                v.Scale.ScaleX = targetScale;
                v.Scale.ScaleY = targetScale;
            }
            else
            {
                try
                {
                    var visual = ElementCompositionPreview.GetElementVisual(v.NodeCircle);
                    visual.CenterPoint = new Vector3(29f, 29f, 0f);
                    var spring = visual.Compositor.CreateSpringVector3Animation();
                    spring.DampingRatio = 0.74f;
                    spring.Period = TimeSpan.FromMilliseconds(36);
                    spring.FinalValue = new Vector3(targetScale, targetScale, 1f);
                    visual.StartAnimation(nameof(visual.Scale), spring);
                }
                catch
                {
                    v.Scale.ScaleX = targetScale;
                    v.Scale.ScaleY = targetScale;
                }
            }
        }

        UpdateCenterHub(_stagedFilePath, index);
    }

    private void StartBloomAnimation()
    {
        StopBloomAnimation();
        if (RootBloomScale is null || RootGrid is null || DisplayMotionHelper.IsReducedMotionEnabled()) return;
        _bloomStartTick = Stopwatch.GetTimestamp();
        RootBloomScale.ScaleX = 0.90;
        RootBloomScale.ScaleY = 0.90;
        RootGrid.Opacity = 0.85;
        _isBloomAnimating = true;
        CompositionTarget.Rendering += OnBloomRendering;
    }

    private void StopBloomAnimation()
    {
        if (_isBloomAnimating)
        {
            CompositionTarget.Rendering -= OnBloomRendering;
            _isBloomAnimating = false;
        }
        if (RootBloomScale is not null)
        {
            RootBloomScale.ScaleX = 1.0;
            RootBloomScale.ScaleY = 1.0;
        }
        if (RootGrid is not null)
        {
            RootGrid.Opacity = 1.0;
        }
    }

    private void OnBloomRendering(object? sender, object e)
    {
        double elapsedMs = (Stopwatch.GetTimestamp() - _bloomStartTick) * 1000.0 / Stopwatch.Frequency;
        double t = Math.Clamp(elapsedMs / BloomDurationMs, 0.0, 1.0);
        // Subtle OutBack spring overshoot (c1 = 1.25 for crisp Apple-tier snap)
        const double c1 = 1.25;
        const double c3 = c1 + 1.0;
        double eased = 1.0 + c3 * Math.Pow(t - 1.0, 3.0) + c1 * Math.Pow(t - 1.0, 2.0);
        double scale = 0.90 + 0.10 * eased;
        RootBloomScale.ScaleX = scale;
        RootBloomScale.ScaleY = scale;
        RootGrid.Opacity = Math.Min(1.0, 0.85 + t * 0.25);
        if (t >= 1.0)
        {
            StopBloomAnimation();
        }
    }

    private void UpdateCenterHub(string? filePath, int hoveredIndex)
    {
        CenterFileNameText.Text = RadialRingEngine.TruncateDisplayFilename(filePath);
        if (hoveredIndex >= 0 && hoveredIndex < _activeSlices.Count)
        {
            CenterHintText.Text = _activeSlices[hoveredIndex].Label;
            CenterHub.BorderBrush = new SolidColorBrush(Color.FromArgb(130, 255, 255, 255));
        }
        else
        {
            CenterHintText.Text = _inConvertSubRing
                ? "Convert format"
                : (string.IsNullOrWhiteSpace(filePath) ? "Drop to act" : "Cancel");
            CenterHub.BorderBrush = new SolidColorBrush(Color.FromArgb(72, 255, 255, 255));
        }
    }

    private void RootGrid_DragOver(object sender, DragEventArgs e)
    {
        if (!e.DataView.Contains(StandardDataFormats.StorageItems))
        {
            e.AcceptedOperation = DataPackageOperation.None;
            return;
        }

        var pt = e.GetPosition(RootGrid);
        int idx = RadialRingEngine.HitTestSlice(pt.X - CenterDip, pt.Y - CenterDip, InnerRadiusDip, OuterRadiusDip, _activeSlices.Count);
        SetHoveredSlice(idx);

        e.AcceptedOperation = idx >= 0 ? DataPackageOperation.Copy : DataPackageOperation.None;
        e.DragUIOverride.IsCaptionVisible = true;
        e.DragUIOverride.IsGlyphVisible = false;
        e.DragUIOverride.Caption = idx >= 0 ? _activeSlices[idx].Label : "Cancel";
    }

    private void RootGrid_DragLeave(object sender, DragEventArgs e)
    {
        SetHoveredSlice(-1);
    }

    private async void RootGrid_Drop(object sender, DragEventArgs e)
    {
        var deferral = e.GetDeferral();
        try
        {
            var pt = e.GetPosition(RootGrid);
            int idx = RadialRingEngine.HitTestSlice(pt.X - CenterDip, pt.Y - CenterDip, InnerRadiusDip, OuterRadiusDip, _activeSlices.Count);
            if (idx < 0 || idx >= _activeSlices.Count || !e.DataView.Contains(StandardDataFormats.StorageItems))
            {
                HideRing();
                return;
            }

            var items = await e.DataView.GetStorageItemsAsync();
            var paths = items.Select(i => i.Path).Where(p => !string.IsNullOrWhiteSpace(p)).ToList();
            if (paths.Count == 0)
            {
                HideRing();
                return;
            }

            var resolvedSlices = _inConvertSubRing
                ? RadialRingEngine.BuildConvertSubSlices(paths[0])
                : RadialRingEngine.BuildSlicesForFile(paths[0]);
            var chosen = idx < resolvedSlices.Count ? resolvedSlices[idx] : _activeSlices[idx];

            if (chosen.ActionId == "convert_menu")
            {
                EnterConvertSubRing(paths[0]);
                return;
            }
            if (chosen.ActionId == "convert_back")
            {
                ReturnToMainRing();
                return;
            }

            HideRing();
            await ExecuteSliceActionAsync(chosen, paths);
        }
        catch (Exception ex)
        {
            HideRing();
            (Application.Current as App)?.ShowNotchToast("Radial Ring", ex.Message);
        }
        finally
        {
            deferral.Complete();
        }
    }

    private void RootGrid_PointerMoved(object sender, PointerRoutedEventArgs e)
    {
        var pt = e.GetCurrentPoint(RootGrid).Position;
        int idx = RadialRingEngine.HitTestSlice(pt.X - CenterDip, pt.Y - CenterDip, InnerRadiusDip, OuterRadiusDip, _activeSlices.Count);
        SetHoveredSlice(idx);
    }

    private void RootGrid_PointerExited(object sender, PointerRoutedEventArgs e)
    {
        SetHoveredSlice(-1);
    }

    private async void RootGrid_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        var pt = e.GetCurrentPoint(RootGrid).Position;
        int idx = RadialRingEngine.HitTestSlice(pt.X - CenterDip, pt.Y - CenterDip, InnerRadiusDip, OuterRadiusDip, _activeSlices.Count);
        if (idx < 0 || idx >= _activeSlices.Count)
        {
            HideRing();
            return;
        }

        var chosen = _activeSlices[idx];
        if (chosen.ActionId == "convert_menu")
        {
            EnterConvertSubRing(_stagedFilePath);
            return;
        }
        if (chosen.ActionId == "convert_back")
        {
            ReturnToMainRing();
            return;
        }

        if (string.IsNullOrWhiteSpace(_stagedFilePath))
        {
            HideRing();
            (Application.Current as App)?.ShowNotchToast("Radial Ring", "Drag a file over the ring to run " + chosen.Label);
            return;
        }

        string path = _stagedFilePath;
        HideRing();
        await ExecuteSliceActionAsync(chosen, [path]);
    }

    private async Task ExecuteSliceActionAsync(RadialSliceSpec slice, List<string> paths)
    {
        string primary = paths[0];
        var app = Application.Current as App;

        switch (slice.ActionId)
        {
            case "nekodrop":
                var (ok, status) = await App.NekoDrop.SendStagedFilesAsync(paths);
                app?.ShowNotchToast(ok ? "NekoDrop" : "NekoDrop Ready", status);
                break;

            case "strip_exif":
                var exifOutcome = await Task.Run(() => RadialRingEngine.StripImageMetadata(primary));
                app?.ShowNotchToast(exifOutcome.Title, exifOutcome.Detail);
                break;

            case "photoshop":
                var (psOk, psMsg) = await Task.Run(() => App.Integrations.RunPhotoshopActionOnImage(primary));
                app?.ShowNotchToast(psOk ? "Photoshop" : "Photoshop Setup", psMsg);
                break;

            case "compress":
                var zipOutcome = await Task.Run(() => RadialRingEngine.CompressToZip(primary));
                app?.ShowNotchToast(zipOutcome.Title, zipOutcome.Detail);
                break;

            case "shelf_1hr":
                string shelfRoot = System.IO.Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "Nectar", "ephemeral-shelf");
                var shelfOutcome = await Task.Run(() => RadialRingEngine.StageToEphemeralShelf(primary, shelfRoot));
                app?.ShowNotchToast(shelfOutcome.Title, shelfOutcome.Detail);
                break;

            case "copy_path":
                CopyTextToClipboard(string.Join(Environment.NewLine, paths));
                app?.ShowNotchToast("Copied Path", System.IO.Path.GetFileName(primary));
                break;

            case "open_folder":
                try { Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{primary}\"") { UseShellExecute = true }); }
                catch (Exception ex) { app?.ShowNotchToast("Open Folder", ex.Message); }
                break;

            case "notion_drop":
                var (nOk, nMsg) = await App.Integrations.SendToNotionDatabaseAsync(
                    System.IO.Path.GetFileName(primary), primary);
                app?.ShowNotchToast(nOk ? "Notion" : "Notion Setup", nMsg);
                break;

            case "inspect_3d":
                var stlFound = await Task.Run(() =>
                {
                    bool parsed = RadialRingEngine.TryParseStlBoundingBox(primary, out var box);
                    return (parsed, box);
                });
                if (stlFound.parsed && stlFound.box is not null)
                {
                    app?.ShowNotchToast(
                        "3D Bounds (STL)",
                        $"{stlFound.box.WidthMm:F1} × {stlFound.box.DepthMm:F1} × {stlFound.box.HeightMm:F1} mm ({stlFound.box.TriangleCount:N0} tris)");
                }
                else
                {
                    app?.ShowNotchToast("Inspect 3D Size", "Could not parse STL mesh dimensions.");
                }
                break;

            // === Convert Sub-Ring Actions ===
            case "conv_png":
                await RunImageConversionAsync(primary, ".png", BitmapEncoder.PngEncoderId, scaleFactor: 1.0);
                break;
            case "conv_jpg":
                await RunImageConversionAsync(primary, ".jpg", BitmapEncoder.JpegEncoderId, scaleFactor: 1.0);
                break;
            case "conv_webp":
                await RunImageConversionAsync(primary, ".webp", BitmapEncoder.PngEncoderId, scaleFactor: 1.0, preferFfmpegWebp: true);
                break;
            case "conv_ico":
                await RunImageToIcoAsync(primary);
                break;
            case "conv_resize50":
                await RunImageConversionAsync(primary, System.IO.Path.GetExtension(primary).Equals(".jpg", StringComparison.OrdinalIgnoreCase) ? ".jpg" : ".png",
                    System.IO.Path.GetExtension(primary).Equals(".jpg", StringComparison.OrdinalIgnoreCase) ? BitmapEncoder.JpegEncoderId : BitmapEncoder.PngEncoderId,
                    scaleFactor: 0.5, suffix: "_50pct");
                break;
            case "conv_mp4":
                await RunFfmpegConversionAsync(primary, ".mp4", "-c:v libx264 -preset fast -crf 22 -c:a aac -b:a 128k");
                break;
            case "conv_fit10mb":
                await RunFfmpegConversionAsync(primary, ".mp4", "-c:v libx264 -preset fast -b:v 1400k -maxrate 1600k -bufsize 3200k -c:a aac -b:a 96k", suffix: "_10mb");
                break;
            case "conv_gif":
                await RunFfmpegConversionAsync(primary, ".gif", "-vf \"fps=12,scale=640:-1:flags=lanczos\"");
                break;
            case "conv_mp3":
                await RunFfmpegConversionAsync(primary, ".mp3", "-vn -c:a libmp3lame -q:a 2");
                break;
            case "conv_md_html":
                var mdOut = await Task.Run(() => RadialRingEngine.ConvertMarkdownToHtml(primary));
                app?.ShowNotchToast(mdOut.Title, mdOut.Detail);
                break;
            case "conv_csv_json":
                var dataOut = await Task.Run(() => RadialRingEngine.ConvertCsvOrJson(primary));
                app?.ShowNotchToast(dataOut.Title, dataOut.Detail);
                break;
            case "conv_pretty_json":
                var jsonOut = await Task.Run(() => RadialRingEngine.PrettyPrintJson(primary));
                app?.ShowNotchToast(jsonOut.Title, jsonOut.Detail);
                break;
            case "conv_base64":
                var b64Out = await Task.Run(() => RadialRingEngine.EncodeFileToBase64(primary));
                app?.ShowNotchToast(b64Out.Title, b64Out.Detail);
                break;
            case "conv_sha256":
                var shaOut = await Task.Run(() => RadialRingEngine.ComputeSha256Hex(primary));
                if (shaOut.Success) CopyTextToClipboard(shaOut.Detail);
                app?.ShowNotchToast(shaOut.Title, shaOut.Success ? shaOut.Detail[..Math.Min(20, shaOut.Detail.Length)] + "…" : shaOut.Detail);
                break;
            case "conv_stl_bin":
                var binOut = await Task.Run(() => RadialRingEngine.ConvertStlFormat(primary, toBinary: true));
                app?.ShowNotchToast(binOut.Title, binOut.Detail);
                break;
            case "conv_stl_ascii":
                var ascOut = await Task.Run(() => RadialRingEngine.ConvertStlFormat(primary, toBinary: false));
                app?.ShowNotchToast(ascOut.Title, ascOut.Detail);
                break;

            case "media_encoder":
                try
                {
                    Process.Start(new ProcessStartInfo(primary) { UseShellExecute = true });
                    app?.ShowNotchToast("Media Queue", $"Opened {System.IO.Path.GetFileName(primary)}");
                }
                catch (Exception ex) { app?.ShowNotchToast("Media Queue", ex.Message); }
                break;

            case "stage_drop":
            default:
                app?.StageDropFileInNotch(primary);
                break;
        }
    }

    private static void CopyTextToClipboard(string text)
    {
        try
        {
            var pkg = new DataPackage();
            pkg.SetText(text);
            Clipboard.SetContent(pkg);
        }
        catch { }
    }

    private async Task RunImageConversionAsync(
        string sourcePath,
        string targetExt,
        Guid encoderId,
        double scaleFactor = 1.0,
        string suffix = "",
        bool preferFfmpegWebp = false)
    {
        var app = Application.Current as App;
        if (preferFfmpegWebp && TryFindFfmpeg(out string ffmpegExe))
        {
            await RunFfmpegConversionAsync(sourcePath, ".webp", "-quality 85", ffmpegExeOverride: ffmpegExe);
            return;
        }

        try
        {
            string actualExt = preferFfmpegWebp ? ".png" : targetExt;
            string targetPath = RadialRingEngine.BuildNonDestructivePath(sourcePath, suffix, actualExt);

            var file = await StorageFile.GetFileFromPathAsync(sourcePath);
            using var inStream = await file.OpenAsync(FileAccessMode.Read);
            var decoder = await BitmapDecoder.CreateAsync(inStream);
            var softwareBitmap = await decoder.GetSoftwareBitmapAsync();

            using var outMem = new InMemoryRandomAccessStream();
            var encoder = await BitmapEncoder.CreateAsync(encoderId, outMem);
            encoder.SetSoftwareBitmap(softwareBitmap);
            if (scaleFactor > 0.05 && scaleFactor < 0.99)
            {
                encoder.BitmapTransform.ScaledWidth = Math.Max(1u, (uint)Math.Round(decoder.PixelWidth * scaleFactor));
                encoder.BitmapTransform.ScaledHeight = Math.Max(1u, (uint)Math.Round(decoder.PixelHeight * scaleFactor));
                encoder.BitmapTransform.InterpolationMode = BitmapInterpolationMode.Fant;
            }
            await encoder.FlushAsync();

            outMem.Seek(0);
            using var reader = new DataReader(outMem);
            byte[] bytes = new byte[outMem.Size];
            await reader.LoadAsync((uint)bytes.Length);
            reader.ReadBytes(bytes);
            await File.WriteAllBytesAsync(targetPath, bytes);

            app?.ShowNotchToast("Converted", $"Saved {System.IO.Path.GetFileName(targetPath)}");
        }
        catch (Exception ex)
        {
            app?.ShowNotchToast("Convert Failed", ex.Message);
        }
    }

    private async Task RunImageToIcoAsync(string sourcePath)
    {
        var app = Application.Current as App;
        try
        {
            string targetPath = RadialRingEngine.BuildNonDestructivePath(sourcePath, string.Empty, ".ico");
            var file = await StorageFile.GetFileFromPathAsync(sourcePath);
            using var inStream = await file.OpenAsync(FileAccessMode.Read);
            var decoder = await BitmapDecoder.CreateAsync(inStream);
            var softwareBitmap = await decoder.GetSoftwareBitmapAsync();

            uint dim = Math.Min(256u, Math.Max(16u, Math.Max(decoder.PixelWidth, decoder.PixelHeight)));
            using var outMem = new InMemoryRandomAccessStream();
            var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, outMem);
            encoder.SetSoftwareBitmap(softwareBitmap);
            encoder.BitmapTransform.ScaledWidth = dim;
            encoder.BitmapTransform.ScaledHeight = dim;
            encoder.BitmapTransform.InterpolationMode = BitmapInterpolationMode.Fant;
            await encoder.FlushAsync();

            outMem.Seek(0);
            using var reader = new DataReader(outMem);
            byte[] pngBytes = new byte[outMem.Size];
            await reader.LoadAsync((uint)pngBytes.Length);
            reader.ReadBytes(pngBytes);

            byte[] icoBytes = RadialRingEngine.PackPngAsIco(pngBytes, (int)dim, (int)dim);
            await File.WriteAllBytesAsync(targetPath, icoBytes);
            app?.ShowNotchToast("ICO Saved", $"Saved {System.IO.Path.GetFileName(targetPath)} ({dim}px)");
        }
        catch (Exception ex)
        {
            app?.ShowNotchToast("ICO Failed", ex.Message);
        }
    }

    private async Task RunFfmpegConversionAsync(
        string sourcePath,
        string targetExt,
        string ffmpegArgs,
        string suffix = "",
        string? ffmpegExeOverride = null)
    {
        var app = Application.Current as App;
        string ffmpegExe = ffmpegExeOverride ?? string.Empty;
        if (string.IsNullOrEmpty(ffmpegExe) && !TryFindFfmpeg(out ffmpegExe))
        {
            app?.ShowNotchToast("FFmpeg Required", "Install ffmpeg on PATH for video/audio conversion.");
            return;
        }

        string targetPath = RadialRingEngine.BuildNonDestructivePath(sourcePath, suffix, targetExt);
        app?.ShowNotchToast("Converting…", System.IO.Path.GetFileName(targetPath));

        var (ok, err) = await Task.Run(() =>
        {
            try
            {
                var psi = new ProcessStartInfo(ffmpegExe, $"-y -i \"{sourcePath}\" {ffmpegArgs} \"{targetPath}\"")
                {
                    CreateNoWindow = true,
                    UseShellExecute = false,
                    RedirectStandardError = true
                };
                using var proc = Process.Start(psi);
                if (proc is null) return (false, "Could not launch ffmpeg.");
                proc.WaitForExit(120_000);
                return proc.ExitCode == 0 ? (true, string.Empty) : (false, $"ffmpeg exited {proc.ExitCode}");
            }
            catch (Exception ex)
            {
                return (false, ex.Message);
            }
        });

        app?.ShowNotchToast(ok ? "Converted" : "Convert Failed", ok ? System.IO.Path.GetFileName(targetPath) : err);
    }

    private static bool TryFindFfmpeg(out string path)
    {
        string? envPath = Environment.GetEnvironmentVariable("PATH");
        if (!string.IsNullOrEmpty(envPath))
        {
            foreach (string dir in envPath.Split(System.IO.Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            {
                string candidate = System.IO.Path.Combine(dir.Trim(), "ffmpeg.exe");
                if (File.Exists(candidate))
                {
                    path = candidate;
                    return true;
                }
            }
        }
        path = string.Empty;
        return false;
    }
}
