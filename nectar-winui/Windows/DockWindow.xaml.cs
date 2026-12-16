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
using Windows.UI;
using WinRT;
using WinRT.Interop;

namespace Nectar.WinUI.Windows;

public sealed partial class DockWindow : Window
{
    private const double DockHeightDip = 58.0;
    private const double EarWidthDip = 18.0;
    private const double TopCornerRadiusDip = 16.0;
    private const double MinDockWidthDip = 360.0;

    private readonly IntPtr _hwnd;
    private DesktopAcrylicController? _acrylicController;
    private SystemBackdropConfiguration? _backdropConfig;
    private readonly DispatcherTimer _refreshTimer;
    private readonly DispatcherTimer _clockTimer;
    private string _lastSignature = string.Empty;
    private IReadOnlyList<DockItem> _currentItems = [];
    private double _currentWidthDip = 520.0;
    private bool _isInitialized;

    public DockWindow()
    {
        InitializeComponent();
        _hwnd = WindowNative.GetWindowHandle(this);

        try
        {
            ConfigureWindowChrome();
            ConfigureDarkObsidianAcrylic();

            // Render pinned apps synchronously on frame 1 before EnumWindows runs
            _currentItems = App.Dock.GetPinnedFallbackSnapshot();
            RebuildDockButtons(_currentItems);
            UpdateStatusCluster();
            PositionAndClipDock();
            _isInitialized = true;
        }
        catch (Exception ex)
        {
            Win32InteropHelper.Log($"DockWindow ctor error: {ex}");
        }

        App.Accent.AccentChanged += OnAccentChanged;

        _refreshTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1200) };
        _refreshTimer.Tick += (_, _) => RefreshDockItems();
        _refreshTimer.Start();

        _clockTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _clockTimer.Tick += (_, _) => UpdateStatusCluster();
        _clockTimer.Start();

        Activated += (_, _) =>
        {
            if (!_isInitialized) return;
            Win32InteropHelper.ApplyBorderlessOverlayStyles(_hwnd, Win32InteropHelper.DWMWCP_DONOTROUND, nonActivating: true);
            PositionAndClipDock();
        };

        Closed += (_, _) =>
        {
            _refreshTimer.Stop();
            _clockTimer.Stop();
            App.Accent.AccentChanged -= OnAccentChanged;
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

    private void ConfigureDarkObsidianAcrylic()
    {
        if (!DesktopAcrylicController.IsSupported())
        {
            DockSurface.Background = new SolidColorBrush(Color.FromArgb(236, 16, 18, 22));
            return;
        }

        _backdropConfig = new SystemBackdropConfiguration
        {
            IsInputActive = true,
            Theme = SystemBackdropTheme.Dark
        };

        _acrylicController = new DesktopAcrylicController
        {
            Kind = DesktopAcrylicKind.Thin,
            TintColor = Color.FromArgb(255, 16, 18, 22),
            TintOpacity = 0.75f,
            LuminosityOpacity = 0.85f,
            FallbackColor = Color.FromArgb(230, 16, 18, 22)
        };

        _acrylicController.AddSystemBackdropTarget(this.As<ICompositionSupportsSystemBackdrop>());
        _acrylicController.SetSystemBackdropConfiguration(_backdropConfig);
    }

    private void OnAccentChanged(object? sender, Color color)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            _lastSignature = string.Empty;
            RebuildDockButtons(_currentItems);
        });
    }

    private void RefreshDockItems()
    {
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
            PositionAndClipDock();
        }
        catch (Exception ex)
        {
            Win32InteropHelper.Log($"DockWindow.RefreshDockItems error: {ex.Message}");
        }
    }

    private void RebuildDockButtons(IReadOnlyList<DockItem> items)
    {
        DockItemsPanel.Children.Clear();
        var accentBrush = App.Accent.CreateSolidBrush(255);
        var runningBrush = new SolidColorBrush(Color.FromArgb(165, 255, 255, 255));

        foreach (var item in items)
        {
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
                Width = item.IsFocused ? 16 : 12,
                Height = 3,
                CornerRadius = new CornerRadius(1.5),
                HorizontalAlignment = HorizontalAlignment.Center,
                Background = item.IsFocused ? accentBrush : runningBrush,
                Opacity = item.IsRunning ? 1.0 : 0.0
            };

            container.Children.Add(iconVisual);
            container.Children.Add(indicator);

            var btn = new Button
            {
                Content = container,
                Width = 44,
                Height = 44,
                Padding = new Thickness(0),
                CornerRadius = new CornerRadius(10),
                Background = item.IsFocused
                    ? new SolidColorBrush(Color.FromArgb(46, 255, 255, 255))
                    : new SolidColorBrush(Colors.Transparent),
                BorderThickness = new Thickness(0)
            };

            ToolTipService.SetToolTip(btn, item.Title);

            var captured = item;
            btn.Click += (_, _) => App.Dock.ActivateOrLaunch(captured);
            btn.ContextFlyout = BuildItemContextMenu(captured);

            DockItemsPanel.Children.Add(btn);
        }

        // Compute target width dynamically based on item count + right cluster
        double itemsWidth = Math.Max(1, items.Count) * 48.0;
        double clusterWidth = BatteryStatusButton.Visibility == Visibility.Visible ? 215.0 : 162.0;
        double desired = Math.Max(MinDockWidthDip, itemsWidth + clusterWidth + 64.0);
        _currentWidthDip = desired;
    }

    private MenuFlyout BuildItemContextMenu(DockItem item)
    {
        var flyout = new MenuFlyout();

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

        if (item.IsRunning && item.Hwnd != IntPtr.Zero)
        {
            flyout.Items.Add(new MenuFlyoutSeparator());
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

    private void UpdateStatusCluster()
    {
        try
        {
            var now = DateTime.Now;
            DockClockText.Text = now.ToString("h:mm tt");
            DockDateText.Text = now.ToString("MMM d");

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
                    PositionAndClipDock();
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

    private void PositionAndClipDock()
    {
        try
        {
            var monitor = Win32InteropHelper.GetPrimaryMonitorInfo(_hwnd);
            double scale = Win32InteropHelper.GetScaleFactor(_hwnd);
            int monitorWidthPx = monitor.rcMonitor.Width;
            int monitorHeightPx = monitor.rcMonitor.Height;
            if (monitorWidthPx <= 0 || monitorHeightPx <= 0)
            {
                return;
            }

            double maxDip = Math.Max(MinDockWidthDip, (monitorWidthPx / scale) - 48.0);
            double widthDip = Math.Clamp(_currentWidthDip, MinDockWidthDip, maxDip);
            int widthPx = Math.Max(200, (int)Math.Round(widthDip * scale));
            int heightPx = Math.Max(44, (int)Math.Round(DockHeightDip * scale));

            int x = monitor.rcMonitor.Left + (monitorWidthPx - widthPx) / 2;
            int y = monitor.rcMonitor.Bottom - heightPx;

            Win32InteropHelper.SetWindowPos(
                _hwnd,
                Win32InteropHelper.HWND_TOPMOST,
                x,
                y,
                widthPx,
                heightPx,
                Win32InteropHelper.SWP_NOACTIVATE | Win32InteropHelper.SWP_SHOWWINDOW | Win32InteropHelper.SWP_FRAMECHANGED);

            ApplyCurvedEarClip(widthDip, DockHeightDip, widthPx, heightPx, scale);
        }
        catch (Exception ex)
        {
            Win32InteropHelper.Log($"DockWindow.PositionAndClipDock error: {ex}");
        }
    }

    private void ApplyCurvedEarClip(double wDip, double hDip, int wPx, int hPx, double scale)
    {
        if (wPx <= 0 || hPx <= 0)
        {
            return;
        }

        // 1. Win2D CompositionGeometricClip on the XAML root visual
        try
        {
            var visual = ElementCompositionPreview.GetElementVisual(RootGrid);
            var compositor = visual.Compositor;

            float w = (float)wDip;
            float h = (float)hDip;
            float ear = (float)EarWidthDip;
            float r = (float)TopCornerRadiusDip;

            using var builder = new CanvasPathBuilder(CanvasDevice.GetSharedDevice());
            builder.BeginFigure(0, h);
            builder.AddCubicBezier(new Vector2(ear * 0.65f, h), new Vector2(ear, h - ear * 0.35f), new Vector2(ear, h - ear));
            builder.AddLine(ear, r);
            builder.AddCubicBezier(new Vector2(ear, 0), new Vector2(ear + r * 0.45f, 0), new Vector2(ear + r, 0));
            builder.AddLine(w - ear - r, 0);
            builder.AddCubicBezier(new Vector2(w - ear - r * 0.45f, 0), new Vector2(w - ear, 0), new Vector2(w - ear, r));
            builder.AddLine(w - ear, h - ear);
            builder.AddCubicBezier(new Vector2(w - ear, h - ear * 0.35f), new Vector2(w - ear * 0.65f, h), new Vector2(w, h));
            builder.EndFigure(CanvasFigureLoop.Closed);

            using var canvasGeo = CanvasGeometry.CreatePath(builder);
            var compPath = new CompositionPath(canvasGeo);
            var pathGeo = compositor.CreatePathGeometry(compPath);
            visual.Clip = compositor.CreateGeometricClip(pathGeo);
        }
        catch (Exception ex)
        {
            Win32InteropHelper.Log($"DockWindow composition clip warning: {ex.Message}");
        }

        // 2. Physical-pixel Win32 SetWindowRgn so Acrylic and hit-testing follow the curved-ear silhouette
        try
        {
            var pts = BuildCurvedEarPolygonPx(wPx, hPx, EarWidthDip * scale, TopCornerRadiusDip * scale);
            if (pts.Length >= 6)
            {
                IntPtr rgn = Win32InteropHelper.CreatePolygonRgn(pts, pts.Length, Win32InteropHelper.WINDING);
                if (rgn != IntPtr.Zero)
                {
                    Win32InteropHelper.SetWindowRgn(_hwnd, rgn, true);
                }
            }
        }
        catch (Exception ex)
        {
            Win32InteropHelper.Log($"DockWindow SetWindowRgn warning: {ex.Message}");
        }
    }

    private static Win32InteropHelper.POINT[] BuildCurvedEarPolygonPx(int w, int h, double ear, double r)
    {
        var pts = new List<Win32InteropHelper.POINT>(64);
        const int steps = 10;

        static Win32InteropHelper.POINT Cubic(double t, double x0, double y0, double x1, double y1, double x2, double y2, double x3, double y3)
        {
            double u = 1.0 - t;
            double x = u * u * u * x0 + 3 * u * u * t * x1 + 3 * u * t * t * x2 + t * t * t * x3;
            double y = u * u * u * y0 + 3 * u * u * t * y1 + 3 * u * t * t * y2 + t * t * t * y3;
            return new Win32InteropHelper.POINT { X = (int)Math.Round(x), Y = (int)Math.Round(y) };
        }

        // Left concave ear (0, h) -> (ear, h - ear)
        for (int i = 0; i <= steps; i++)
        {
            double t = (double)i / steps;
            pts.Add(Cubic(t, 0, h, ear * 0.65, h, ear, h - ear * 0.35, ear, h - ear));
        }

        // Top-left convex corner (ear, r) -> (ear + r, 0)
        for (int i = 0; i <= steps; i++)
        {
            double t = (double)i / steps;
            pts.Add(Cubic(t, ear, r, ear, 0, ear + r * 0.45, 0, ear + r, 0));
        }

        // Top-right convex corner (w - ear - r, 0) -> (w - ear, r)
        for (int i = 0; i <= steps; i++)
        {
            double t = (double)i / steps;
            pts.Add(Cubic(t, w - ear - r, 0, w - ear - r * 0.45, 0, w - ear, 0, w - ear, r));
        }

        // Right concave ear (w - ear, h - ear) -> (w, h)
        for (int i = 0; i <= steps; i++)
        {
            double t = (double)i / steps;
            pts.Add(Cubic(t, w - ear, h - ear, w - ear, h - ear * 0.35, w - ear * 0.65, h, w, h));
        }

        return pts.ToArray();
    }
}
