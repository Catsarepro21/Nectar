using System.Diagnostics;
using System.Numerics;
using Microsoft.UI;
using Microsoft.UI.Composition;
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
using WinRT.Interop;

namespace Nectar.WinUI.Windows;

public sealed partial class DockWindow : Window
{
    private const double HeadroomDip = 28.0;
    private const double DockBarHeightDip = 60.0;
    private const double DockHostHeightDip = HeadroomDip + DockBarHeightDip; // 88.0
    private const double EarWidthDip = 28.0;
    private const double TopCornerRadiusDip = 16.0;
    private const double MinDockWidthDip = 420.0;

    private readonly IntPtr _hwnd;
    private readonly DispatcherTimer _refreshTimer;
    private readonly DispatcherTimer _clockTimer;
    private readonly DispatcherTimer _autoHideTimer;
    private readonly List<Button> _dockButtons = [];

    private string _lastSignature = string.Empty;
    private IReadOnlyList<DockItem> _currentItems = [];
    private double _currentWidthDip = 580.0;
    private bool _isInitialized;
    private bool _isPointerInside;
    private bool _isAutoHidden;
    private DateTimeOffset _lastPointerInsideTime = DateTimeOffset.UtcNow;
    private int _dockLeftPx;
    private int _dockTopPx;
    private int _dockRightPx;

    public DockWindow()
    {
        InitializeComponent();
        _hwnd = WindowNative.GetWindowHandle(this);

        try
        {
            ConfigureWindowChrome();

            // Render pinned apps synchronously on frame 1 before EnumWindows runs
            _currentItems = App.Dock.GetPinnedFallbackSnapshot();
            RebuildDockButtons(_currentItems);
            RefreshRecycleBin();
            UpdateStatusCluster();
            PositionAndClipDock();
            _isInitialized = true;
        }
        catch (Exception ex)
        {
            Win32InteropHelper.Log($"DockWindow ctor error: {ex}");
        }

        App.Accent.AccentChanged += OnAccentChanged;
        App.Dock.VisibilityModeChanged += OnVisibilityModeChanged;

        _refreshTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1200) };
        _refreshTimer.Tick += (_, _) =>
        {
            RefreshDockItems();
            RefreshRecycleBin();
        };
        _refreshTimer.Start();

        _clockTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _clockTimer.Tick += (_, _) => UpdateStatusCluster();
        _clockTimer.Start();

        _autoHideTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(150) };
        _autoHideTimer.Tick += (_, _) => EvaluateAutoHide();
        _autoHideTimer.Start();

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
            _autoHideTimer.Stop();
            App.Accent.AccentChanged -= OnAccentChanged;
            App.Dock.VisibilityModeChanged -= OnVisibilityModeChanged;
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
            if (mode == DockVisibilityMode.AlwaysVisible)
            {
                SetAutoHidden(false);
            }
            else
            {
                EvaluateAutoHide();
            }
        });
    }

    private void RootGrid_PointerEntered(object sender, PointerRoutedEventArgs e)
    {
        _isPointerInside = true;
        _lastPointerInsideTime = DateTimeOffset.UtcNow;
        if (_isAutoHidden)
        {
            SetAutoHidden(false);
        }
    }

    private void RootGrid_PointerExited(object sender, PointerRoutedEventArgs e)
    {
        _isPointerInside = false;
        _lastPointerInsideTime = DateTimeOffset.UtcNow;
        ApplyParabolicHover(-1);
    }

    private void DockItemsPanel_PointerExited(object sender, PointerRoutedEventArgs e)
    {
        ApplyParabolicHover(-1);
    }

    private void EvaluateAutoHide()
    {
        if (!_isInitialized) return;

        try
        {
            if (App.Dock.VisibilityMode == DockVisibilityMode.AlwaysVisible)
            {
                if (_isAutoHidden) SetAutoHidden(false);
                return;
            }

            if (Win32InteropHelper.GetCursorPos(out var pt))
            {
                var monitor = Win32InteropHelper.GetPrimaryMonitorInfo(_hwnd);
                bool atBottomEdge = pt.Y >= monitor.rcMonitor.Bottom - 3
                    && pt.X >= _dockLeftPx
                    && pt.X <= _dockRightPx;

                if (atBottomEdge || _isPointerInside)
                {
                    _lastPointerInsideTime = DateTimeOffset.UtcNow;
                    if (_isAutoHidden) SetAutoHidden(false);
                    return;
                }
            }

            bool shouldHide = App.Dock.ShouldAutoHideDock(_hwnd, _dockTopPx, _dockLeftPx, _dockRightPx);
            if (!shouldHide)
            {
                if (_isAutoHidden) SetAutoHidden(false);
                return;
            }

            if ((DateTimeOffset.UtcNow - _lastPointerInsideTime).TotalMilliseconds >= 600)
            {
                if (!_isAutoHidden) SetAutoHidden(true);
            }
        }
        catch (Exception ex)
        {
            Win32InteropHelper.Log($"DockWindow.EvaluateAutoHide error: {ex.Message}");
        }
    }

    private void SetAutoHidden(bool hide)
    {
        _isAutoHidden = hide;
        try
        {
            var visual = ElementCompositionPreview.GetElementVisual(RootGrid);
            var compositor = visual.Compositor;
            var anim = compositor.CreateSpringVector3NaturalMotionAnimation();
            anim.DampingRatio = 0.80f;
            anim.Period = TimeSpan.FromMilliseconds(42);
            anim.FinalValue = new Vector3(0f, hide ? (float)(DockBarHeightDip + 12.0) : 0f, 0f);
            visual.StartAnimation(nameof(visual.Offset), anim);
        }
        catch (Exception ex)
        {
            Win32InteropHelper.Log($"DockWindow.SetAutoHidden spring error: {ex.Message}");
        }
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
        _dockButtons.Clear();

        var accentBrush = App.Accent.CreateSolidBrush(255);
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
                    ? new SolidColorBrush(Color.FromArgb(255, 26, 30, 41))
                    : new SolidColorBrush(Colors.Transparent),
                BorderThickness = new Thickness(0)
            };

            ToolTipService.SetToolTip(btn, item.Title);

            var captured = item;
            int capturedIdx = i;
            btn.Click += (_, _) => App.Dock.ActivateOrLaunch(captured);
            btn.ContextFlyout = BuildItemContextMenu(captured);
            btn.PointerEntered += (_, _) => ApplyParabolicHover(capturedIdx);

            var visual = ElementCompositionPreview.GetElementVisual(btn);
            visual.CenterPoint = new Vector3(22f, 40f, 0f);

            _dockButtons.Add(btn);
            DockItemsPanel.Children.Add(btn);
        }

        // Compute target width dynamically based on item count + recycle bin + right cluster + 28px ears
        double itemsWidth = Math.Max(1, items.Count) * 48.0;
        double recycleWidth = 58.0;
        double clusterWidth = BatteryStatusButton.Visibility == Visibility.Visible ? 245.0 : 192.0;
        double desired = Math.Max(MinDockWidthDip, itemsWidth + recycleWidth + clusterWidth + (EarWidthDip * 2.0) + 40.0);
        _currentWidthDip = desired;
    }

    private void ApplyParabolicHover(int hoveredIdx)
    {
        try
        {
            for (int i = 0; i < _dockButtons.Count; i++)
            {
                var btn = _dockButtons[i];
                var visual = ElementCompositionPreview.GetElementVisual(btn);
                var compositor = visual.Compositor;

                float targetScale = 1.0f;
                float targetLiftY = 0.0f;

                if (hoveredIdx >= 0)
                {
                    int dist = Math.Abs(i - hoveredIdx);
                    if (dist == 0)
                    {
                        targetScale = 1.36f;
                        targetLiftY = -8.0f;
                    }
                    else if (dist == 1)
                    {
                        targetScale = 1.16f;
                        targetLiftY = -3.5f;
                    }
                    else if (dist == 2)
                    {
                        targetScale = 1.05f;
                        targetLiftY = -1.0f;
                    }
                }

                var scaleAnim = compositor.CreateSpringVector3NaturalMotionAnimation();
                scaleAnim.DampingRatio = 0.72f;
                scaleAnim.Period = TimeSpan.FromMilliseconds(36);
                scaleAnim.FinalValue = new Vector3(targetScale, targetScale, 1.0f);

                var offsetAnim = compositor.CreateSpringVector3NaturalMotionAnimation();
                offsetAnim.DampingRatio = 0.72f;
                offsetAnim.Period = TimeSpan.FromMilliseconds(36);
                offsetAnim.FinalValue = new Vector3(0.0f, targetLiftY, 0.0f);

                visual.StartAnimation(nameof(visual.Scale), scaleAnim);
                visual.StartAnimation(nameof(visual.Offset), offsetAnim);
            }
        }
        catch (Exception ex)
        {
            Win32InteropHelper.Log($"DockWindow.ApplyParabolicHover error: {ex.Message}");
        }
    }

    private void RefreshRecycleBin()
    {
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

            string tip = snap.ItemCount == 0
                ? "Recycle Bin (Empty)"
                : snap.ItemCount == 1
                    ? "Recycle Bin (1 item)"
                    : $"Recycle Bin ({snap.ItemCount} items)";
            ToolTipService.SetToolTip(RecycleBinButton, tip);
        }
        catch (Exception ex)
        {
            Win32InteropHelper.Log($"DockWindow.RefreshRecycleBin error: {ex.Message}");
        }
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
        await App.RecycleBin.EmptyAsync();
        RefreshRecycleBin();
    }

    private void TrayOverflowButton_Click(object sender, RoutedEventArgs e)
    {
        var flyout = new MenuFlyout();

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
        restoreItem.Click += (_, _) => App.Taskbar.Restore();
        flyout.Items.Add(restoreItem);

        flyout.Items.Add(new MenuFlyoutSeparator());

        var exitItem = new MenuFlyoutItem
        {
            Text = "Exit Nectar",
            Icon = new FontIcon { Glyph = "\uE7E8" }
        };
        exitItem.Click += (_, _) =>
        {
            App.CleanupGlobalHooks();
            Application.Current.Exit();
        };
        flyout.Items.Add(exitItem);

        flyout.ShowAt(TrayOverflowButton);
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
            int widthPx = Math.Max(240, (int)Math.Round(widthDip * scale));
            int heightPx = Math.Max(64, (int)Math.Round(DockHostHeightDip * scale));

            int x = monitor.rcMonitor.Left + (monitorWidthPx - widthPx) / 2;
            int y = monitor.rcMonitor.Bottom - heightPx;

            _dockLeftPx = x;
            _dockRightPx = x + widthPx;
            _dockTopPx = monitor.rcMonitor.Bottom - (int)Math.Round(DockBarHeightDip * scale);

            Win32InteropHelper.SetWindowPos(
                _hwnd,
                Win32InteropHelper.HWND_TOPMOST,
                x,
                y,
                widthPx,
                heightPx,
                Win32InteropHelper.SWP_NOACTIVATE | Win32InteropHelper.SWP_SHOWWINDOW | Win32InteropHelper.SWP_FRAMECHANGED);

            UpdateDockOutlinePath(widthDip);
            ApplyCurvedEarRegion(widthPx, heightPx, scale);
        }
        catch (Exception ex)
        {
            Win32InteropHelper.Log($"DockWindow.PositionAndClipDock error: {ex}");
        }
    }

    private void UpdateDockOutlinePath(double w)
    {
        double h = DockHostHeightDip;
        double top = HeadroomDip;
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
        figure.Segments.Add(new LineSegment { Point = new Point(ear, top + r) });

        // Top-left convex corner
        figure.Segments.Add(new BezierSegment
        {
            Point1 = new Point(ear, top),
            Point2 = new Point(ear + r * 0.45, top),
            Point3 = new Point(ear + r, top)
        });
        figure.Segments.Add(new LineSegment { Point = new Point(w - ear - r, top) });

        // Top-right convex corner
        figure.Segments.Add(new BezierSegment
        {
            Point1 = new Point(w - ear - r * 0.45, top),
            Point2 = new Point(w - ear, top),
            Point3 = new Point(w - ear, top + r)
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

    private void ApplyCurvedEarRegion(int wPx, int hPx, double scale)
    {
        if (wPx <= 0 || hPx <= 0)
        {
            return;
        }

        try
        {
            double ear = EarWidthDip * scale;
            double r = TopCornerRadiusDip * scale;
            double headroom = HeadroomDip * scale;

            var pts = BuildCurvedEarPolygonWithHeadroomPx(wPx, hPx, headroom, ear, r);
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

    private static Win32InteropHelper.POINT[] BuildCurvedEarPolygonWithHeadroomPx(int w, int h, double headroom, double ear, double r)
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

        // Extend straight up through the 28px transparent headroom over the central bar so magnified icons never clip
        pts.Add(new Win32InteropHelper.POINT { X = (int)Math.Round(ear), Y = 0 });
        pts.Add(new Win32InteropHelper.POINT { X = (int)Math.Round(w - ear), Y = 0 });

        // Right concave ear: (w - ear, h - ear) -> (w, h)
        for (int i = 0; i <= steps; i++)
        {
            double t = (double)i / steps;
            pts.Add(Cubic(t, w - ear, h - ear, w - ear, h - ear * 0.35, w - ear * 0.65, h, w, h));
        }

        return pts.ToArray();
    }
}
