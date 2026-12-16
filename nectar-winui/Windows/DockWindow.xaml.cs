using System.Numerics;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Geometry;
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
using Windows.Foundation;
using Windows.Graphics;
using Windows.UI;
using WinRT;
using WinRT.Interop;

namespace Nectar.WinUI.Windows;

public sealed partial class DockWindow : Window
{
    private const int DockHeightDip = 58;
    private const float EarWidthDip = 28f;
    private const float TopRadiusDip = 18f;

    private readonly IntPtr _hwnd;
    private readonly AppWindow _appWindow;
    private readonly DispatcherTimer _clockTimer;
    private readonly DispatcherTimer _windowPollTimer;
    private readonly List<(DockItem Item, Border Indicator)> _renderedItems = [];

    private DesktopAcrylicController? _acrylicController;
    private SystemBackdropConfiguration? _backdropConfig;
    private string _lastWindowSignature = string.Empty;
    private int _currentWidthDip = 440;

    public DockWindow()
    {
        InitializeComponent();

        _hwnd = WindowNative.GetWindowHandle(this);
        var windowId = Win32Interop.GetWindowIdFromWindow(_hwnd);
        _appWindow = AppWindow.GetFromWindowId(windowId);

        ConfigureWindowChrome();
        ConfigureAcrylicBackdrop();

        _clockTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _clockTimer.Tick += (_, _) => UpdateClock();
        _clockTimer.Start();

        _windowPollTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        _windowPollTimer.Tick += (_, _) => RefreshDockItems();
        _windowPollTimer.Start();

        App.Accent.AccentChanged += OnAccentChanged;
        Activated += (_, _) =>
        {
            Win32InteropHelper.ApplyBorderlessOverlayStyles(_hwnd, Win32InteropHelper.DWMWCP_DONOTROUND);
            PositionBottomCenter(_currentWidthDip);
        };

        UpdateClock();
        RefreshDockItems();

        Closed += OnWindowClosed;
    }

    private void ConfigureWindowChrome()
    {
        try
        {
            if (_appWindow.Presenter is OverlappedPresenter presenter)
            {
                presenter.SetBorderAndTitleBar(false, false);
                presenter.IsAlwaysOnTop = true;
                presenter.IsResizable = false;
                presenter.IsMaximizable = false;
                presenter.IsMinimizable = false;
            }

            _appWindow.IsShownInSwitchers = false;
            Win32InteropHelper.ApplyBorderlessOverlayStyles(_hwnd, Win32InteropHelper.DWMWCP_DONOTROUND);
        }
        catch (Exception ex)
        {
            Win32InteropHelper.Log($"DockWindow.ConfigureWindowChrome failed: {ex}");
        }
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
                Kind = DesktopAcrylicKind.Thin,
                TintColor = Color.FromArgb(255, 12, 13, 18),
                TintOpacity = 0.80f,
                LuminosityOpacity = 0.88f,
                FallbackColor = Color.FromArgb(242, 12, 13, 18)
            };

            _acrylicController.AddSystemBackdropTarget(this.As<ICompositionSupportsSystemBackdrop>());
            _acrylicController.SetSystemBackdropConfiguration(_backdropConfig);
        }
        catch (Exception ex)
        {
            Win32InteropHelper.Log($"DockWindow.ConfigureAcrylicBackdrop failed: {ex}");
        }
    }

    private void PositionBottomCenter(int widthDip)
    {
        try
        {
            _currentWidthDip = Math.Max(320, widthDip);
            double scale = Win32InteropHelper.GetScaleFactor(_hwnd);
            var monitor = Win32InteropHelper.GetPrimaryMonitorInfo(_hwnd);

            int widthPx = Math.Max(1, (int)Math.Round(_currentWidthDip * scale));
            int heightPx = Math.Max(1, (int)Math.Round(DockHeightDip * scale));
            int screenWidth = monitor.rcMonitor.Right - monitor.rcMonitor.Left;
            int leftPx = monitor.rcMonitor.Left + (screenWidth - widthPx) / 2;
            int topPx = monitor.rcMonitor.Bottom - heightPx;

            _appWindow.MoveAndResize(new RectInt32(leftPx, topPx, widthPx, heightPx));
            _ = Win32InteropHelper.SetWindowPos(
                _hwnd,
                Win32InteropHelper.HWND_TOPMOST,
                leftPx,
                topPx,
                widthPx,
                heightPx,
                Win32InteropHelper.SWP_NOACTIVATE | Win32InteropHelper.SWP_SHOWWINDOW);
        }
        catch (Exception ex)
        {
            Win32InteropHelper.Log($"DockWindow.PositionBottomCenter failed: {ex}");
        }
    }

    private void RefreshDockItems()
    {
        try
        {
            IReadOnlyList<DockItem> snapshot = App.Dock.GetSnapshot();
            string signature = string.Join("|", snapshot.Select(i => $"{i.Key}:{i.Hwnd.ToInt64()}:{i.IsRunning}"));

            if (signature != _lastWindowSignature)
            {
                _lastWindowSignature = signature;
                RebuildDockButtons(snapshot);
            }
            else
            {
                UpdateFocusStates(snapshot);
            }
        }
        catch (Exception ex)
        {
            Win32InteropHelper.Log($"DockWindow.RefreshDockItems failed: {ex}");
        }
    }

    private void RebuildDockButtons(IReadOnlyList<DockItem> snapshot)
    {
        DockItemsPanel.Children.Clear();
        _renderedItems.Clear();

        foreach (DockItem item in snapshot)
        {
            var iconHost = new Border
            {
                Width = 34,
                Height = 34,
                CornerRadius = new CornerRadius(9),
                Background = new SolidColorBrush(item.IsRunning
                    ? Color.FromArgb(36, 255, 255, 255)
                    : Color.FromArgb(24, 255, 255, 255)),
                BorderBrush = new SolidColorBrush(Color.FromArgb(28, 255, 255, 255)),
                BorderThickness = new Thickness(1)
            };

            var bitmap = App.Dock.GetOrExtractIcon(item);
            if (bitmap is not null)
            {
                iconHost.Child = new Image
                {
                    Source = bitmap,
                    Width = 22,
                    Height = 22,
                    Stretch = Stretch.Uniform,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                };
            }
            else
            {
                iconHost.Child = new FontIcon
                {
                    Glyph = item.FallbackGlyph,
                    FontSize = 16,
                    Foreground = new SolidColorBrush(Colors.White),
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                };
            }

            var indicator = new Border
            {
                Width = item.IsFocused ? 16 : 12,
                Height = 3,
                CornerRadius = new CornerRadius(2),
                HorizontalAlignment = HorizontalAlignment.Center,
                Opacity = item.IsRunning ? 1.0 : 0.0
            };

            var stack = new StackPanel
            {
                Spacing = 4,
                HorizontalAlignment = HorizontalAlignment.Center
            };
            stack.Children.Add(iconHost);
            stack.Children.Add(indicator);

            var button = new Button
            {
                Content = stack,
                Background = new SolidColorBrush(Colors.Transparent),
                BorderThickness = new Thickness(0),
                Padding = new Thickness(5, 4, 5, 4),
                CornerRadius = new CornerRadius(10)
            };
            ToolTipService.SetToolTip(button, item.Title);

            DockItem captured = item;
            button.Click += (_, _) => App.Dock.ActivateOrLaunch(captured);

            _renderedItems.Add((item, indicator));
            DockItemsPanel.Children.Add(button);
        }

        ApplyAccentIndicators();

        int desiredWidthDip = Math.Clamp((snapshot.Count * 48) + 216, 360, 960);
        PositionBottomCenter(desiredWidthDip);
    }

    private void UpdateFocusStates(IReadOnlyList<DockItem> snapshot)
    {
        for (int i = 0; i < Math.Min(_renderedItems.Count, snapshot.Count); i++)
        {
            _renderedItems[i] = (snapshot[i], _renderedItems[i].Indicator);
        }
        ApplyAccentIndicators();
    }

    private void OnRootSizeChanged(object sender, SizeChangedEventArgs e)
    {
        float w = (float)e.NewSize.Width;
        float h = (float)e.NewSize.Height;
        if (w <= EarWidthDip * 2 + TopRadiusDip * 2 || h <= TopRadiusDip) return;
        ApplyCurvedEarClipAndRegion(w, h);
    }

    private void ApplyCurvedEarClipAndRegion(float w, float h)
    {
        try
        {
            Visual visual = ElementCompositionPreview.GetElementVisual(DockClipHost);
            Compositor compositor = visual.Compositor;

            using var pathBuilder = new CanvasPathBuilder(CanvasDevice.GetSharedDevice());
            pathBuilder.BeginFigure(0f, h);
            pathBuilder.AddCubicBezier(
                new Vector2(EarWidthDip * 0.65f, h),
                new Vector2(EarWidthDip * 0.55f, 0f),
                new Vector2(EarWidthDip + TopRadiusDip, 0f));
            pathBuilder.AddLine(w - EarWidthDip - TopRadiusDip, 0f);
            pathBuilder.AddCubicBezier(
                new Vector2(w - EarWidthDip * 0.55f, 0f),
                new Vector2(w - EarWidthDip * 0.65f, h),
                new Vector2(w, h));
            pathBuilder.EndFigure(CanvasFigureLoop.Closed);

            using var geometry = CanvasGeometry.CreatePath(pathBuilder);
            var compositionPath = new CompositionPath(geometry);
            CompositionPathGeometry pathGeometry = compositor.CreatePathGeometry(compositionPath);
            visual.Clip = compositor.CreateGeometricClip(pathGeometry);

            var figure = new PathFigure
            {
                StartPoint = new Point(0, h),
                IsClosed = false,
                IsFilled = false
            };
            figure.Segments.Add(new BezierSegment
            {
                Point1 = new Point(EarWidthDip * 0.65, h),
                Point2 = new Point(EarWidthDip * 0.55, 0.5),
                Point3 = new Point(EarWidthDip + TopRadiusDip, 0.5)
            });
            figure.Segments.Add(new LineSegment
            {
                Point = new Point(w - EarWidthDip - TopRadiusDip, 0.5)
            });
            figure.Segments.Add(new BezierSegment
            {
                Point1 = new Point(w - EarWidthDip * 0.55, 0.5),
                Point2 = new Point(w - EarWidthDip * 0.65, h),
                Point3 = new Point(w, h)
            });

            var xamlGeo = new PathGeometry();
            xamlGeo.Figures.Add(figure);
            TopSpecularPath.Data = xamlGeo;

            ApplyWindowRegion(w, h);
        }
        catch (Exception ex)
        {
            Win32InteropHelper.Log($"DockWindow.ApplyCurvedEarClipAndRegion failed: {ex}");
        }
    }

    private void ApplyWindowRegion(float w, float h)
    {
        double scale = Win32InteropHelper.GetScaleFactor(_hwnd);
        var points = new List<Win32InteropHelper.POINT>(64);
        const int steps = 20;

        Vector2 p0 = new(0f, h);
        Vector2 p1 = new(EarWidthDip * 0.65f, h);
        Vector2 p2 = new(EarWidthDip * 0.55f, 0f);
        Vector2 p3 = new(EarWidthDip + TopRadiusDip, 0f);

        for (int i = 0; i <= steps; i++)
        {
            float t = i / (float)steps;
            points.Add(ToPixelPoint(EvalCubic(p0, p1, p2, p3, t), scale));
        }

        Vector2 q0 = new(w - EarWidthDip - TopRadiusDip, 0f);
        Vector2 q1 = new(w - EarWidthDip * 0.55f, 0f);
        Vector2 q2 = new(w - EarWidthDip * 0.65f, h);
        Vector2 q3 = new(w, h);

        for (int i = 0; i <= steps; i++)
        {
            float t = i / (float)steps;
            points.Add(ToPixelPoint(EvalCubic(q0, q1, q2, q3, t), scale));
        }

        if (points.Count < 3) return;
        IntPtr hrgn = Win32InteropHelper.CreatePolygonRgn(points.ToArray(), points.Count, 1);
        if (hrgn != IntPtr.Zero)
        {
            _ = Win32InteropHelper.SetWindowRgn(_hwnd, hrgn, true);
        }
    }

    private static Vector2 EvalCubic(Vector2 p0, Vector2 p1, Vector2 p2, Vector2 p3, float t)
    {
        float u = 1f - t;
        return (u * u * u * p0) + (3f * u * u * t * p1) + (3f * u * t * t * p2) + (t * t * t * p3);
    }

    private static Win32InteropHelper.POINT ToPixelPoint(Vector2 pt, double scale) =>
        new()
        {
            X = (int)Math.Round(pt.X * scale),
            Y = (int)Math.Round(pt.Y * scale)
        };

    private void UpdateClock() => DockClockText.Text = DateTime.Now.ToString("h:mm");

    private void ApplyAccentIndicators()
    {
        var accent = App.Accent.CreateSolidBrush();
        var running = App.Accent.CreateSolidBrush(165);

        foreach ((DockItem item, Border bar) in _renderedItems)
        {
            bar.Width = item.IsFocused ? 16 : 12;
            bar.Height = 3;
            bar.CornerRadius = new CornerRadius(2);
            bar.Opacity = item.IsRunning ? 1.0 : 0.0;
            bar.Background = item.IsFocused ? accent : running;
        }
    }

    private void OnAccentChanged(object? sender, Color e) => DispatcherQueue.TryEnqueue(ApplyAccentIndicators);

    private void OnSettingsClick(object sender, RoutedEventArgs e)
    {
        if (Application.Current is App app)
        {
            app.OpenSettings();
        }
    }

    private void OnWindowClosed(object sender, WindowEventArgs args)
    {
        _clockTimer.Stop();
        _windowPollTimer.Stop();
        App.Accent.AccentChanged -= OnAccentChanged;
        App.Taskbar.Restore();
        _acrylicController?.Dispose();
        _acrylicController = null;
        _backdropConfig = null;
    }
}
