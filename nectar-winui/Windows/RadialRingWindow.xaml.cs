using System.Numerics;
using System.Diagnostics;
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
    private const double InnerRadiusDip = 66.0;
    private const double OuterRadiusDip = 164.0;
    private const double SliceGapDegrees = 1.6;
    private const int VkLButton = 0x01;
    private const int VkMButton = 0x04;
    private const int VkEscape = 0x1B;

    private readonly IntPtr _hwnd;
    private readonly DispatcherTimer _pollTimer;
    private readonly OverlayDismissWatcher _dismissWatcher;
    private DesktopAcrylicController? _acrylicController;
    private SystemBackdropConfiguration? _backdropConfig;

    private readonly List<SliceVisual> _sliceVisuals = [];
    private IReadOnlyList<RadialSliceSpec> _renderedSlices = [];
    private IReadOnlyList<RadialSliceSpec> _activeSlices = RadialRingEngine.BuildSlicesForFile(null);

    private bool _isVisible;
    private bool _openedForDrag;
    private bool _openedForMiddleDrag;
    private int _windowLeftPx;
    private int _windowTopPx;
    private double _windowScale = 1.0;
    private bool _inConvertSubRing;
    private int _hoveredIndex = -1;
    private int _lastRgnSizePx;
    private string? _stagedFilePath;
    private List<string> _stagedPaths = [];
    private long _shownAtTickMs;
    private long _dragReleaseAtTickMs;

    private readonly SolidColorBrush _ink = new(Color.FromArgb(255, 248, 248, 250));
    private readonly SolidColorBrush _selectedInk = new(Color.FromArgb(255, 24, 24, 27));
    private readonly SolidColorBrush _frost = new(Color.FromArgb(18, 255, 255, 255));
    private readonly SolidColorBrush _pearl = new(Color.FromArgb(242, 249, 249, 251));

    private sealed record SliceVisual(Microsoft.UI.Xaml.Shapes.Path Face, FontIcon Icon, TextBlock Label);

    public RadialRingWindow()
    {
        InitializeComponent();
        _hwnd = WindowNative.GetWindowHandle(this);

        ConfigureWindowChrome();
        ConfigureAcrylic();
        RebuildSliceVisuals(_activeSlices);

        _pollTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(28) };
        _pollTimer.Tick += PollTimer_Tick;
        _dismissWatcher = new OverlayDismissWatcher(
            _hwnd,
            isVisible: () => _isVisible,
            isPinned: () => !_openedForDrag,
            onDismiss: HideRing,
            isSuspended: () => _openedForDrag);
        SyncEnabledState();

        App.Settings.PresetChanged += OnPresetChanged;
        App.GamingMode.GamingModeChanged += OnGamingModeChanged;

        Closed += (_, _) =>
        {
            StopBloomAnimation();
            _pollTimer.Stop();
            _dismissWatcher.Dispose();
            App.Settings.PresetChanged -= OnPresetChanged;
            App.GamingMode.GamingModeChanged -= OnGamingModeChanged;
            _acrylicController?.Dispose();
            _acrylicController = null;
        };

        Win32InteropHelper.ShowWindow(_hwnd, Win32InteropHelper.SW_HIDE);
    }

    public void SyncEnabledState()
    {
        App.ShakeShelf.IsEnabled = App.Settings.RadialRingEnabled;
        if (!App.Settings.RadialRingEnabled && _openedForDrag) HideRing();
    }

    public void ShowAtCursor(string? stagedFilePath = null, bool openedForDrag = false) =>
        ShowAtCursor(
            string.IsNullOrWhiteSpace(stagedFilePath) ? null : new[] { stagedFilePath },
            openedForDrag: openedForDrag,
            openedForMiddleDrag: false);

    public void ShowAtCursor(IReadOnlyList<string>? stagedPaths, bool openedForDrag = false, bool openedForMiddleDrag = false)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            if ((openedForDrag || openedForMiddleDrag) && (_isVisible || !App.Settings.RadialRingEnabled || App.GamingMode.IsActualGamingActive)) return;

            _stagedPaths = stagedPaths is { Count: > 0 } ? stagedPaths.Where(s => !string.IsNullOrWhiteSpace(s)).ToList() : [];
            _stagedFilePath = _stagedPaths.Count > 0 ? _stagedPaths[0] : null;
            _openedForDrag = openedForDrag;
            _openedForMiddleDrag = openedForMiddleDrag;
            _inConvertSubRing = false;
            _shownAtTickMs = Environment.TickCount64;
            _dragReleaseAtTickMs = 0;

            _activeSlices = RadialRingEngine.BuildSlicesForFile(_stagedFilePath);
            RebuildSliceVisuals(_activeSlices);
            UpdateCenterHub(_stagedFilePath, hoveredIndex: -1);

            bool initializeShow = !_isVisible;
            PositionAtCursor();

            Win32InteropHelper.ShowWindow(_hwnd, Win32InteropHelper.SW_SHOWNOACTIVATE);
            _isVisible = true;
            _pollTimer.Start();
            if (!_openedForDrag && !_openedForMiddleDrag) _dismissWatcher.Arm(); else _dismissWatcher.Disarm();
            SetHoveredSlice(-1);
            StartBloomAnimation(initializeShow);
        });
    }

    public void HideRing()
    {
        if (!_isVisible) return;
        _isVisible = false;
        _pollTimer.Stop();
        _dismissWatcher.Disarm();
        _openedForDrag = false;
        _openedForMiddleDrag = false;
        _dragReleaseAtTickMs = 0;
        _inConvertSubRing = false;
        PaintSlice(_hoveredIndex, false);
        _hoveredIndex = -1;
        _stagedFilePath = null;
        _stagedPaths.Clear();
        StopBloomAnimation();
        Win32InteropHelper.ShowWindow(_hwnd, Win32InteropHelper.SW_HIDE);
    }

    private void EnterConvertSubRing(string? filePath)
    {
        _stagedFilePath = filePath ?? _stagedFilePath;
        _openedForDrag = false; // Stay open so the user can click a target format cleanly
        _dragReleaseAtTickMs = 0;
        _inConvertSubRing = true;
        _dismissWatcher.Arm();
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
                if (_isVisible) HideRing();
            });
        }
    }

    private void PositionAtCursor()
    {
        try
        {
            var (monitor, scale) = Win32InteropHelper.GetMonitorAndScaleFromCursor();
            int sizePx = (int)Math.Round(RingDiameterDip * scale);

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

            _windowLeftPx = (int)Math.Round(left);
            _windowTopPx = (int)Math.Round(top);
            _windowScale = Math.Max(0.5, scale);

            Win32InteropHelper.SetWindowPos(
                _hwnd, Win32InteropHelper.HWND_TOPMOST,
                _windowLeftPx, _windowTopPx, sizePx, sizePx,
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
        if ((Win32InteropHelper.GetAsyncKeyState(VkEscape) & 0x8000) != 0)
        {
            HideRing();
            return;
        }

        if (_openedForMiddleDrag)
        {
            int idx = _hoveredIndex;
            if (Win32InteropHelper.GetCursorPos(out var pt))
            {
                double dx = (pt.X - _windowLeftPx) / _windowScale - CenterDip;
                double dy = (pt.Y - _windowTopPx) / _windowScale - CenterDip;
                idx = RadialRingEngine.HitTestSlice(dx, dy, InnerRadiusDip, OuterRadiusDip, _activeSlices.Count);
                SetHoveredSlice(idx);
            }

            bool middleDown = (Win32InteropHelper.GetAsyncKeyState(VkMButton) & 0x8000) != 0;
            if (!middleDown)
            {
                if (idx >= 0 && idx < _activeSlices.Count)
                {
                    var chosen = _activeSlices[idx];
                    var paths = _stagedPaths.Count > 0
                        ? new List<string>(_stagedPaths)
                        : (_stagedFilePath is not null ? new List<string> { _stagedFilePath } : new List<string>());
                    if (chosen.ActionId == "convert_menu" && paths.Count > 0)
                    {
                        _openedForMiddleDrag = false;
                        EnterConvertSubRing(paths[0]);
                        return;
                    }
                    HideRing();
                    if (paths.Count > 0)
                    {
                        _ = ExecuteSliceActionAsync(chosen, paths);
                    }
                }
                else
                {
                    HideRing();
                }
            }
            return;
        }

        if (!_openedForDrag) return;

        bool leftDown = (Win32InteropHelper.GetAsyncKeyState(VkLButton) & 0x8000) != 0;
        long now = Environment.TickCount64;
        if (leftDown)
        {
            _dragReleaseAtTickMs = 0;
            return;
        }
        if (now - _shownAtTickMs > RadialRingEngine.DragReleaseGraceMs)
        {
            if (_dragReleaseAtTickMs == 0)
            {
                _dragReleaseAtTickMs = now;
                return;
            }
            if (RadialRingEngine.ShouldHideAfterDragRelease(_openedForDrag, leftDown, _shownAtTickMs, _dragReleaseAtTickMs, now))
            {
                HideRing();
            }
        }
    }

    private void RebuildSliceVisuals(IReadOnlyList<RadialSliceSpec> slices)
    {
        if (_renderedSlices.SequenceEqual(slices))
        {
            PaintSlice(_hoveredIndex, false);
            _hoveredIndex = -1;
            return;
        }
        _renderedSlices = slices;
        SlicesCanvas.Children.Clear();
        _sliceVisuals.Clear();

        _hoveredIndex = -1;
        if (slices.Count == 0) return;
        double step = 360.0 / slices.Count;
        double half = (step - SliceGapDegrees) / 2;
        for (int i = 0; i < slices.Count; i++)
        {
            // Same clockwise sectors as HitTestSlice. Keep the narrow seams clickable.
            double angle = -90 + i * step;
            double radians = angle * Math.PI / 180;
            var face = new Microsoft.UI.Xaml.Shapes.Path
            {
                Data = BuildAnnularWedgeGeometry(CenterDip, CenterDip, InnerRadiusDip,
                    OuterRadiusDip, angle - half, angle + half),
                Fill = _frost,
                IsHitTestVisible = false
            };
            var icon = new FontIcon
            {
                Glyph = slices[i].IconGlyph, FontSize = 22, Foreground = _ink,
                HorizontalAlignment = HorizontalAlignment.Center
            };
            var label = new TextBlock
            {
                Text = slices[i].Label, FontFamily = new FontFamily("Segoe UI Variable"),
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                FontSize = 12, TextAlignment = TextAlignment.Center,
                Foreground = _ink, TextTrimming = TextTrimming.CharacterEllipsis
            };
            var content = new StackPanel { Width = 88, Spacing = 5, IsHitTestVisible = false };
            content.Children.Add(icon);
            content.Children.Add(label);
            Canvas.SetLeft(content, CenterDip + 114 * Math.Cos(radians) - 44);
            Canvas.SetTop(content, CenterDip + 114 * Math.Sin(radians) - 22);
            SlicesCanvas.Children.Add(face);
            SlicesCanvas.Children.Add(content);
            _sliceVisuals.Add(new SliceVisual(face, icon, label));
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
        PaintSlice(_hoveredIndex, false);
        _hoveredIndex = index;
        PaintSlice(index, true);
        UpdateCenterHub(_stagedFilePath, index);
        if (index >= 0 && CenterHub is not null && !DisplayMotionHelper.IsReducedMotionEnabled())
        {
            try
            {
                var hubVisual = ElementCompositionPreview.GetElementVisual(CenterHub);
                hubVisual.CenterPoint = new Vector3(64f, 64f, 0f);
                hubVisual.Scale = new Vector3(0.955f, 0.955f, 1f);
                hubVisual.StartAnimation(nameof(hubVisual.Scale), MotionKit.MicroPressSpring(hubVisual.Compositor, Vector3.One));
            }
            catch { }
        }
    }

    private void PaintSlice(int index, bool active)
    {
        if (index < 0 || index >= _sliceVisuals.Count) return;
        var v = _sliceVisuals[index];
        v.Face.Fill = active ? _pearl : _frost;
        v.Icon.Foreground = v.Label.Foreground = active ? _selectedInk : _ink;

        int count = Math.Max(1, _sliceVisuals.Count);
        double midDeg = -90.0 + index * (360.0 / count);
        double midRad = midDeg * Math.PI / 180.0;
        Vector3 pull = active
            ? new Vector3((float)(4.5 * Math.Cos(midRad)), (float)(4.5 * Math.Sin(midRad)), 0f)
            : Vector3.Zero;
        Vector3 scale = active ? new Vector3(1.035f, 1.035f, 1f) : Vector3.One;
        var center = new Vector3((float)CenterDip, (float)CenterDip, 0f);

        MotionKit.AnimateSpringTranslation(v.Face, pull, useSelectionGlide: true);
        MotionKit.AnimateSpringScale(v.Face, scale, center);
        MotionKit.AnimateSpringTranslation(v.Icon, pull, useSelectionGlide: true);
        MotionKit.AnimateSpringTranslation(v.Label, pull, useSelectionGlide: true);
    }

    private void StartBloomAnimation(bool initializeShow = false)
    {
        if (DisplayMotionHelper.IsReducedMotionEnabled() || App.GamingMode.IsActive) { StopBloomAnimation(); return; }
        // Keep the root and its hit targets stationary, even during drag entry.
        var visual = ElementCompositionPreview.GetElementVisual(SlicesCanvas);
        visual.CenterPoint = new Vector3((float)CenterDip, (float)CenterDip, 0f);
        if (initializeShow && !_openedForDrag)
        {
            visual.Scale = new Vector3(.88f, .88f, 1f);
            visual.Opacity = .65f;
        }

        DisplayMotionHelper.BeginCompositorClockBoost();
        var batch = visual.Compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
        batch.Completed += (_, _) => DisplayMotionHelper.EndCompositorClockBoost();

        var scaleSpring = MotionKit.IslandExpandSpring(visual.Compositor, Vector3.One);
        var fade = visual.Compositor.CreateScalarKeyFrameAnimation();
        if (initializeShow && !_openedForDrag) fade.InsertKeyFrame(0, .65f);
        fade.InsertKeyFrame(1, 1f);
        fade.Duration = DisplayMotionHelper.ComputeTransitionDuration(TimeSpan.FromMilliseconds(140));

        visual.StartAnimation(nameof(visual.Scale), scaleSpring);
        visual.StartAnimation(nameof(visual.Opacity), fade);
        batch.End();
    }

    private void StopBloomAnimation()
    {
        var visual = ElementCompositionPreview.GetElementVisual(SlicesCanvas);
        visual.StopAnimation(nameof(visual.Opacity));
        visual.StopAnimation(nameof(visual.Scale));
        visual.Opacity = 1f;
        visual.Scale = Vector3.One;
    }

    private void UpdateCenterHub(string? filePath, int hoveredIndex)
    {
        var choice = hoveredIndex >= 0 && hoveredIndex < _activeSlices.Count
            ? _activeSlices[hoveredIndex] : null;
        bool hasFile = !string.IsNullOrWhiteSpace(filePath);
        CenterFileIcon.Glyph = choice?.IconGlyph ?? (_inConvertSubRing ? "\uE72B" : "\uE8A5");
        CenterFileNameText.Text = choice?.Label ?? (_inConvertSubRing ? "Convert to" :
            !hasFile ? "File actions" : RadialRingEngine.TruncateDisplayFilename(filePath, 15));
        CenterHintText.Text = choice?.Subtitle ??
            (_inConvertSubRing ? "Click to go back" : hasFile ? "Esc to close" :
             _openedForDrag ? "Drop on an action" : "Click an action to pick a file");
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
        e.DragUIOverride.IsCaptionVisible = false;
        e.DragUIOverride.IsGlyphVisible = false;
        e.DragUIOverride.IsContentVisible = false;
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

            // The pointer chose a command, not an index in a future file-specific menu.
            var menu = _activeSlices;
            _openedForDrag = false;
            var items = await e.DataView.GetStorageItemsAsync();
            if (!_isVisible || !ReferenceEquals(menu, _activeSlices)) return;
            var paths = items.Select(i => i.Path).Where(p => !string.IsNullOrWhiteSpace(p)).ToList();
            bool hasFolder = items.Any(i => i is StorageFolder);
            bool hasUnsupported = items.Any(i => i is not StorageFile and not StorageFolder);
            if (paths.Count == 0 || paths.Count != items.Count || hasUnsupported)
            {
                (Application.Current as App)?.ShowNotchToast("Choose files", "Folders can be dropped on Create ZIP.");
                HideRing();
                return;
            }

            var chosen = RadialRingEngine.ResolveDrop(menu, idx, _inConvertSubRing, paths[0]);
            if (chosen is null)
            {
                EnterConvertSubRing(paths[0]);
                return;
            }

            var (allowed, errTitle, errDetail) = RadialRingEngine.ValidateDrop(chosen.ActionId, paths.Count, hasFolder);
            if (!allowed)
            {
                HideRing();
                (Application.Current as App)?.ShowNotchToast(errTitle, errDetail);
                return;
            }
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
            double dx = pt.X - CenterDip, dy = pt.Y - CenterDip;
            if (_inConvertSubRing && dx * dx + dy * dy < InnerRadiusDip * InnerRadiusDip)
                ReturnToMainRing();
            else
                HideRing();
            return;
        }

        var chosen = _activeSlices[idx];
        if (chosen.ActionId == "convert_back") { ReturnToMainRing(); return; }
        var path = _stagedFilePath;
        if (string.IsNullOrWhiteSpace(path))
        {
            HideRing();
            var app = (App)Application.Current;
            if (chosen.ActionId == "share") { app.ShareFiles(); return; }
            path = await app.ChooseRingFileAsync();
            if (string.IsNullOrWhiteSpace(path) || _isVisible) return;
            if (chosen.ActionId == "convert_menu")
            {
                ShowAtCursor(path);
                DispatcherQueue.TryEnqueue(() => { if (_isVisible && _stagedFilePath == path) EnterConvertSubRing(path); });
                return;
            }
        }
        if (chosen.ActionId == "convert_menu") { EnterConvertSubRing(path); return; }
        HideRing();
        await ExecuteSliceActionAsync(chosen, [path]);
    }

    private async Task ExecuteSliceActionAsync(RadialSliceSpec slice, List<string> paths)
    {
        string primary = paths[0];
        var app = Application.Current as App;

        switch (slice.ActionId)
        {
            case "share":
                app?.ShareFiles(paths);
                break;

            case "strip_exif":
                var exifOutcome = await Task.Run(() => RadialRingEngine.StripImageMetadata(primary));
                if (exifOutcome.Success && !string.IsNullOrWhiteSpace(exifOutcome.OutputPath))
                    app?.StageDropFileInNotch(exifOutcome.OutputPath);
                else
                    app?.ShowNotchToast(exifOutcome.Title, exifOutcome.Detail);
                break;

            case "photoshop":
                var (psOk, psMsg) = await Task.Run(() => App.Integrations.RunPhotoshopActionOnImage(primary));
                app?.ShowNotchToast(psOk ? "Photoshop" : "Photoshop Setup", psMsg);
                break;

            case "compress":
                var zipOutcome = await Task.Run(() => RadialRingEngine.CompressPathsToZip(paths));
                if (zipOutcome.Success && !string.IsNullOrWhiteSpace(zipOutcome.OutputPath))
                    app?.StageDropFileInNotch(zipOutcome.OutputPath);
                else
                    app?.ShowNotchToast(zipOutcome.Title, zipOutcome.Detail);
                break;

            case "shelf_1hr":
                app?.StageDropFilesInNotch(paths);
                break;

            case "copy_path":
                CopyTextToClipboard(string.Join(Environment.NewLine, paths));
                app?.ShowNotchToast("Copied", paths.Count == 1 ? System.IO.Path.GetFileName(primary) : $"{paths.Count} file paths");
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
                if (mdOut.Success && !string.IsNullOrWhiteSpace(mdOut.OutputPath)) app?.StageDropFileInNotch(mdOut.OutputPath);
                else app?.ShowNotchToast(mdOut.Title, mdOut.Detail);
                break;
            case "conv_csv_json":
                var dataOut = await Task.Run(() => RadialRingEngine.ConvertCsvOrJson(primary));
                if (dataOut.Success && !string.IsNullOrWhiteSpace(dataOut.OutputPath)) app?.StageDropFileInNotch(dataOut.OutputPath);
                else app?.ShowNotchToast(dataOut.Title, dataOut.Detail);
                break;
            case "conv_pretty_json":
                var jsonOut = await Task.Run(() => RadialRingEngine.PrettyPrintJson(primary));
                if (jsonOut.Success && !string.IsNullOrWhiteSpace(jsonOut.OutputPath)) app?.StageDropFileInNotch(jsonOut.OutputPath);
                else app?.ShowNotchToast(jsonOut.Title, jsonOut.Detail);
                break;
            case "conv_base64":
                var b64Out = await Task.Run(() => RadialRingEngine.EncodeFileToBase64(primary));
                if (b64Out.Success && !string.IsNullOrWhiteSpace(b64Out.OutputPath)) app?.StageDropFileInNotch(b64Out.OutputPath);
                else app?.ShowNotchToast(b64Out.Title, b64Out.Detail);
                break;
            case "conv_sha256":
                var shaOut = await Task.Run(() => RadialRingEngine.ComputeSha256Hex(primary));
                if (shaOut.Success) CopyTextToClipboard(shaOut.Detail);
                app?.ShowNotchToast(shaOut.Title, shaOut.Success ? shaOut.Detail[..Math.Min(20, shaOut.Detail.Length)] + "…" : shaOut.Detail);
                break;
            case "conv_stl_bin":
                var binOut = await Task.Run(() => RadialRingEngine.ConvertStlFormat(primary, toBinary: true));
                if (binOut.Success && !string.IsNullOrWhiteSpace(binOut.OutputPath)) app?.StageDropFileInNotch(binOut.OutputPath);
                else app?.ShowNotchToast(binOut.Title, binOut.Detail);
                break;
            case "conv_stl_ascii":
                var ascOut = await Task.Run(() => RadialRingEngine.ConvertStlFormat(primary, toBinary: false));
                if (ascOut.Success && !string.IsNullOrWhiteSpace(ascOut.OutputPath)) app?.StageDropFileInNotch(ascOut.OutputPath);
                else app?.ShowNotchToast(ascOut.Title, ascOut.Detail);
                break;

            case "media_encoder":
                try
                {
                    Process.Start(new ProcessStartInfo(primary) { UseShellExecute = true });
                    app?.ShowNotchToast("Default app", $"Opened {System.IO.Path.GetFileName(primary)}");
                }
                catch (Exception ex) { app?.ShowNotchToast("Couldn’t open video", ex.Message); }
                break;

            case "stage_drop":
            default:
                app?.StageDropFilesInNotch(paths);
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

            app?.StageDropFileInNotch(targetPath);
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
            app?.StageDropFileInNotch(targetPath);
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

        if (ok && File.Exists(targetPath))
            app?.StageDropFileInNotch(targetPath);
        else
            app?.ShowNotchToast("Convert Failed", err);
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
