using System.Numerics;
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
using Windows.Foundation;
using Windows.Graphics;
using Windows.UI;
using WinRT;
using WinRT.Interop;

namespace Nectar.WinUI.Windows;

public sealed partial class DockWindow : Window
{
    private const int DockWidthDip = 440;
    private const int DockHeightDip = 58;
    private const float EarWidthDip = 28f;
    private const float TopRadiusDip = 18f;

    private readonly IntPtr _hwnd;
    private readonly AppWindow _appWindow;
    private readonly DispatcherTimer _clockTimer;
    private DesktopAcrylicController? _acrylicController;
    private SystemBackdropConfiguration? _backdropConfig;
    private int _focusedIndex;

    public DockWindow()
    {
        InitializeComponent();

        _hwnd = WindowNative.GetWindowHandle(this);
        var windowId = Win32Interop.GetWindowIdFromWindow(_hwnd);
        _appWindow = AppWindow.GetFromWindowId(windowId);

        ConfigureWindowChrome();
        ConfigureAcrylicBackdrop();
        PositionBottomCenter();

        _clockTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _clockTimer.Tick += (_, _) => UpdateClock();
        _clockTimer.Start();

        App.Accent.AccentChanged += OnAccentChanged;

        UpdateClock();
        ApplyAccentIndicators();

        Closed += OnWindowClosed;
    }

    private void ConfigureWindowChrome()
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
        Win32InteropHelper.ApplyNonActivatingOverlayStyles(_hwnd);
        Win32InteropHelper.SetCornerPreference(_hwnd, Win32InteropHelper.DWMWCP_DONOTROUND);
        Win32InteropHelper.ExtendFrameForAcrylic(_hwnd);
    }

    private void ConfigureAcrylicBackdrop()
    {
        if (!DesktopAcrylicController.IsSupported()) return;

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

    private void PositionBottomCenter()
    {
        double scale = Win32InteropHelper.GetScaleFactor(_hwnd);
        var monitor = Win32InteropHelper.GetPrimaryMonitorInfo(_hwnd);

        int widthPx = (int)Math.Round(DockWidthDip * scale);
        int heightPx = (int)Math.Round(DockHeightDip * scale);
        int screenWidth = monitor.rcMonitor.Right - monitor.rcMonitor.Left;
        int leftPx = monitor.rcMonitor.Left + (screenWidth - widthPx) / 2;
        int topPx = monitor.rcMonitor.Bottom - heightPx;

        _appWindow.MoveAndResize(new RectInt32(leftPx, topPx, widthPx, heightPx));
    }

    private void OnRootSizeChanged(object sender, SizeChangedEventArgs e)
    {
        float w = (float)e.NewSize.Width;
        float h = (float)e.NewSize.Height;
        if (w <= EarWidthDip * 2 || h <= TopRadiusDip) return;
        ApplyCurvedEarClipAndRegion(w, h);
    }

    private void ApplyCurvedEarClipAndRegion(float w, float h)
    {
        Visual visual = ElementCompositionPreview.GetElementVisual(DockClipHost);
        Compositor compositor = visual.Compositor;

        using var pathBuilder = new CanvasPathBuilder(null);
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

    private void UpdateClock()
    {
        DockClockText.Text = DateTime.Now.ToString("h:mm");
    }

    private void ApplyAccentIndicators()
    {
        var accent = App.Accent.CreateSolidBrush();
        var running = App.Accent.CreateSolidBrush(165);
        Border[] bars = [Indicator0, Indicator1, Indicator2, Indicator3];

        for (int i = 0; i < bars.Length; i++)
        {
            bool focused = i == _focusedIndex;
            bool isRunning = i <= 2 || focused;
            bars[i].Width = focused ? 16 : 12;
            bars[i].Height = 3;
            bars[i].CornerRadius = new CornerRadius(2);
            bars[i].Opacity = isRunning ? 1.0 : 0.0;
            bars[i].Background = focused ? accent : running;
        }
    }

    private void OnAccentChanged(object? sender, Color e)
    {
        DispatcherQueue.TryEnqueue(ApplyAccentIndicators);
    }

    private void OnDockAppClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string tag && int.TryParse(tag, out int idx))
        {
            _focusedIndex = idx;
            ApplyAccentIndicators();
        }
    }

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
        App.Accent.AccentChanged -= OnAccentChanged;
        _acrylicController?.Dispose();
        _acrylicController = null;
        _backdropConfig = null;
    }
}
