using System.Diagnostics;
using System.Numerics;
using System.Runtime.InteropServices;
using Microsoft.UI.Composition;
using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Input;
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
using Windows.UI;
using WinRT;
using WinRT.Interop;

namespace Nectar.WinUI.Windows;

/// <summary>
/// Draggable Liquid Glass popover for the Dock Downloads Stack.
/// Displays recent Downloads + caught screenshots with FileBadgeService icons/thumbnails,
/// click-to-open, right-click reveal/Quick Look/recycle, and native CF_HDROP drag-out.
/// </summary>
public sealed partial class DockDownloadsPopoverWindow : Window
{
    public const double PopoverWidthDip = 320.0;
    private const double MinHeightDip = 136.0;
    private const double MaxHeightDip = 372.0;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct SHFILEOPSTRUCT
    {
        public IntPtr hwnd;
        public uint wFunc;
        public string pFrom;
        public string? pTo;
        public ushort fFlags;
        [MarshalAs(UnmanagedType.Bool)] public bool fAnyOperationsAborted;
        public IntPtr hNameMappings;
        public string? lpszProgressTitle;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHFileOperation(ref SHFILEOPSTRUCT fileOp);

    private readonly IntPtr _hwnd;
    private readonly FileBadgeService _fileBadges = new();
    private readonly DispatcherTimer _hideDelayTimer;
    private readonly OverlayDismissWatcher _dismissWatcher;
    private DesktopAcrylicController? _acrylicController;
    private SystemBackdropConfiguration? _backdropConfig;
    private GlassChromeAttachment? _glassChrome;

    private bool _isVisible;
    private bool _isPinned;
    private bool _isPointerInside;
    private bool _isDragActive;
    private int _openMenuCount;
    private int _anchorCenterScreenX;
    private int _dockTopScreenY;
    private IntPtr _anchorHwnd;
    private Func<DateTime>? _getClearedUtc;
    private Action<DateTime>? _setClearedUtc;

    public bool IsVisible => _isVisible;
    public bool IsPinned => _isPinned;
    public bool IsPointerInsideOrDragging => _isVisible && (_isPointerInside || _isDragActive || _openMenuCount > 0);

    public DockDownloadsPopoverWindow()
    {
        InitializeComponent();
        _hwnd = WindowNative.GetWindowHandle(this);

        ConfigureWindowChrome();
        ConfigureAcrylicBackdrop();
        _glassChrome = GlassChromeHelper.Attach(
            PopoverSurface,
            RootGrid,
            PopoverSheenOverlay,
            null,
            isLightTheme: DisplayMotionHelper.ResolveEffectiveTheme(App.Settings.CurrentPreset) == ElementTheme.Light,
            lightweightMode: App.GamingMode.IsActive);
        ApplyGlassPreset(App.Settings.CurrentPreset);
        App.Settings.PresetChanged += OnPresetChanged;

        _hideDelayTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(ShellIntuitionEngine.DockPreviewHideGraceMs) };
        _hideDelayTimer.Tick += (_, _) =>
        {
            _hideDelayTimer.Stop();
            if (_isPinned || _isPointerInside || _isDragActive || _openMenuCount > 0) return;
            if (IsCursorInSafeCorridor())
            {
                _hideDelayTimer.Start();
                return;
            }
            HideAnimated();
        };

        _dismissWatcher = new OverlayDismissWatcher(
            _hwnd,
            isVisible: () => _isVisible,
            isPinned: () => _isPinned,
            onDismiss: HideAnimated,
            isSuspended: () => _isDragActive || _openMenuCount > 0);

        Win32InteropHelper.ShowWindow(_hwnd, Win32InteropHelper.SW_HIDE);

        Closed += (_, _) =>
        {
            _hideDelayTimer.Stop();
            _dismissWatcher.Dispose();
            App.Settings.PresetChanged -= OnPresetChanged;
            _glassChrome?.Dispose();
            _glassChrome = null;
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
            _acrylicController = new DesktopAcrylicController { Kind = DesktopAcrylicKind.Thin };
            _acrylicController.AddSystemBackdropTarget(this.As<ICompositionSupportsSystemBackdrop>());
            _acrylicController.SetSystemBackdropConfiguration(_backdropConfig);
        }
        catch { }
    }

    private void OnPresetChanged(object? sender, GlassPresetSpec spec)
        => DispatcherQueue.TryEnqueue(() => ApplyGlassPreset(spec));

    private void ApplyGlassPreset(GlassPresetSpec spec)
    {
        if (_acrylicController is not null)
        {
            DisplayMotionHelper.ApplyLiquidGlassMaterial(_acrylicController, _backdropConfig, spec, GlassSurfaceKind.Dock, App.GamingMode.IsActive);
        }
        if (PopoverSurface is not null)
        {
            bool isLight = DisplayMotionHelper.ResolveEffectiveTheme(spec) == ElementTheme.Light;
            PopoverSurface.Background = new SolidColorBrush(spec.DockSurfaceFill);
            _glassChrome?.UpdateState(isLight, App.GamingMode.IsActive);
        }
    }

    public void ShowAtDock(
        int anchorCenterScreenX,
        int dockTopScreenY,
        IntPtr anchorHwnd,
        bool pinned,
        Func<DateTime> getClearedUtc,
        Action<DateTime> setClearedUtc)
    {
        _anchorCenterScreenX = anchorCenterScreenX;
        _dockTopScreenY = dockTopScreenY;
        _anchorHwnd = anchorHwnd;
        _getClearedUtc = getClearedUtc;
        _setClearedUtc = setClearedUtc;

        if (_isVisible && pinned && _isPinned)
        {
            HideAnimated();
            return;
        }

        _isPinned = pinned || _isPinned;
        _hideDelayTimer.Stop();

        int rowCount = PopulateItems();
        double desiredH = Math.Clamp(92.0 + Math.Max(1, rowCount) * 44.0, MinHeightDip, MaxHeightDip);

        IntPtr refHwnd = anchorHwnd != IntPtr.Zero ? anchorHwnd : _hwnd;
        uint dpi = Win32InteropHelper.GetDpiForWindow(refHwnd);
        double scale = dpi > 0 ? dpi / 96.0 : 1.0;

        int wPx = (int)Math.Round(PopoverWidthDip * scale);
        int hPx = (int)Math.Round(desiredH * scale);
        int gapPx = (int)Math.Round(10.0 * scale);

        var mon = Win32InteropHelper.GetPrimaryMonitorInfo(refHwnd);
        int xPx = Math.Clamp(anchorCenterScreenX - (wPx / 2), mon.rcMonitor.Left + 8, mon.rcMonitor.Right - wPx - 8);
        int yPx = Math.Max(mon.rcMonitor.Top + 8, dockTopScreenY - hPx - gapPx);

        Win32InteropHelper.SetWindowPos(
            _hwnd,
            Win32InteropHelper.HWND_TOPMOST,
            xPx, yPx, wPx, hPx,
            Win32InteropHelper.SWP_NOACTIVATE);

        bool wasVisible = _isVisible;
        _isVisible = true;
        Win32InteropHelper.ShowWindow(_hwnd, Win32InteropHelper.SW_SHOWNOACTIVATE);
        _dismissWatcher.Arm();

        if (!wasVisible)
        {
            MotionKit.AnimateSurfaceEnter(PopoverSurface, new Vector3(0f, 10f, 0f), fromScale: 0.94f, originY: 1f);
        }
    }

    public void ScheduleHide()
    {
        if (!_isVisible || _isPinned || _isDragActive || _openMenuCount > 0) return;
        _hideDelayTimer.Stop();
        _hideDelayTimer.Start();
    }

    public void CancelPendingHide() => _hideDelayTimer.Stop();

    public void HideAnimated()
    {
        _hideDelayTimer.Stop();
        _dismissWatcher.Disarm();
        if (!_isVisible) return;
        _isPinned = false;
        MotionKit.AnimateSurfaceExit(PopoverSurface, new Vector3(0f, 8f, 0f), toScale: 0.94f, onCompleted: HideImmediate);
    }

    public void HideImmediate()
    {
        _hideDelayTimer.Stop();
        _dismissWatcher.Disarm();
        _isPinned = false;
        _isPointerInside = false;
        if (!_isVisible) return;
        _isVisible = false;
        var visual = ElementCompositionPreview.GetElementVisual(PopoverSurface);
        visual.StopAnimation("Opacity");
        visual.StopAnimation("Translation");
        visual.Opacity = 1;
        visual.Properties.InsertVector3("Translation", Vector3.Zero);
        Win32InteropHelper.ShowWindow(_hwnd, Win32InteropHelper.SW_HIDE);
    }

    private bool IsCursorInSafeCorridor()
    {
        if (!Win32InteropHelper.GetCursorPos(out var pt) || !Win32InteropHelper.GetWindowRect(_hwnd, out var rect))
            return false;
        return ShellIntuitionEngine.IsInPreviewCorridor(
            pt.X, pt.Y,
            _anchorCenterScreenX, _dockTopScreenY,
            rect.Left, rect.Top, rect.Right, rect.Bottom);
    }

    private sealed record StackEntry(string FullPath, string Name, DateTime ActivityUtc, bool IsScreenshot);

    private int PopulateItems()
    {
        ItemsStack.Children.Clear();
        DateTime clearedUtc = _getClearedUtc?.Invoke() ?? DateTime.MinValue;
        ShowAllBtn.Visibility = clearedUtc != DateTime.MinValue ? Visibility.Visible : Visibility.Collapsed;

        var combined = new Dictionary<string, StackEntry>(StringComparer.OrdinalIgnoreCase);

        // 1. Recently caught screenshots/files from RecentFileCatcher
        foreach (var caught in App.RecentFileCatcher.RecentCaughtFiles)
        {
            if (string.IsNullOrWhiteSpace(caught.FullPath) || !File.Exists(caught.FullPath)) continue;
            DateTime utc = caught.CaughtAtUtc.UtcDateTime;
            if (!RecentDownloads.IsVisible(utc, utc, clearedUtc)) continue;
            combined[caught.FullPath] = new StackEntry(caught.FullPath, caught.FileName, utc, caught.Kind == CaughtFileKind.Screenshot);
        }

        // 2. Recent Downloads folder entries
        string downloadsDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
        if (Directory.Exists(downloadsDir))
        {
            try
            {
                foreach (var entry in new DirectoryInfo(downloadsDir).EnumerateFileSystemInfos())
                {
                    if (RecentFileCatcherEngine.IsIgnoredTempFile(entry.FullName)) continue;
                    if (!RecentDownloads.IsVisible(entry.CreationTimeUtc, entry.LastWriteTimeUtc, clearedUtc)) continue;
                    DateTime act = RecentDownloads.ActivityTime(entry.CreationTimeUtc, entry.LastWriteTimeUtc);
                    if (!combined.ContainsKey(entry.FullName))
                    {
                        bool isShot = RecentFileCatcherEngine.IsScreenshotPath(entry.FullName);
                        combined[entry.FullName] = new StackEntry(entry.FullName, entry.Name, act, isShot);
                    }
                }
            }
            catch { }
        }

        var items = combined.Values
            .OrderByDescending(x => x.ActivityUtc)
            .Take(10)
            .ToList();

        CountBadgeText.Text = items.Count > 0 ? $"({items.Count})" : "";

        if (items.Count == 0)
        {
            ItemsStack.Children.Add(new TextBlock
            {
                Text = clearedUtc == DateTime.MinValue ? "No recent downloads or screenshots yet." : "No new files since clearing list.",
                FontSize = 11.5,
                Foreground = new SolidColorBrush(Color.FromArgb(180, 154, 163, 178)),
                Margin = new Thickness(4, 10, 4, 10),
                HorizontalAlignment = HorizontalAlignment.Center
            });
            return 1;
        }

        foreach (var entry in items)
        {
            ItemsStack.Children.Add(BuildEntryRow(entry));
        }

        return items.Count;
    }

    private Border BuildEntryRow(StackEntry entry)
    {
        string capturedPath = entry.FullPath;
        bool isScreenshot = entry.IsScreenshot;
        Border badge = _fileBadges.Create(capturedPath, 30);

        var textStack = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Spacing = 1 };
        textStack.Children.Add(new TextBlock
        {
            Text = entry.Name,
            FontFamily = new FontFamily("Segoe UI Variable"),
            FontSize = 11.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = new SolidColorBrush(Color.FromArgb(245, 240, 244, 250)),
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxLines = 1
        });
        textStack.Children.Add(new TextBlock
        {
            Text = $"{(isScreenshot ? "Screenshot" : "Download")} · {FormatRelativeAge(entry.ActivityUtc)}",
            FontFamily = new FontFamily("Segoe UI Variable"),
            FontSize = 10,
            Foreground = new SolidColorBrush(Color.FromArgb(185, 154, 163, 178)),
            MaxLines = 1
        });

        var dragGlyph = new FontIcon
        {
            Glyph = "\uE76F",
            FontSize = 11,
            Foreground = new SolidColorBrush(Color.FromArgb(110, 203, 213, 225)),
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Right
        };

        var grid = new Grid { ColumnSpacing = 9 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(badge, 0);
        Grid.SetColumn(textStack, 1);
        Grid.SetColumn(dragGlyph, 2);
        grid.Children.Add(badge);
        grid.Children.Add(textStack);
        grid.Children.Add(dragGlyph);

        var idleBg = new SolidColorBrush(Color.FromArgb(12, 255, 255, 255));
        var hoverBg = new SolidColorBrush(Color.FromArgb(30, 255, 255, 255));
        var row = new Border
        {
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(7, 5, 9, 5),
            Background = idleBg,
            BorderBrush = new SolidColorBrush(Color.FromArgb(20, 255, 255, 255)),
            BorderThickness = new Thickness(1),
            Child = grid
        };

        row.PointerEntered += (_, _) => row.Background = hoverBg;
        row.PointerExited += (_, _) => row.Background = idleBg;

        // Native CF_HDROP drag-out on >=5px drag; clean click-to-open if released without dragging
        uint? dragPointer = null;
        global::Windows.Foundation.Point dragStart = default;
        bool dragged = false;

        row.PointerPressed += (_, e) =>
        {
            var pt = e.GetCurrentPoint(row);
            if (_isDragActive || pt.PointerDeviceType != PointerDeviceType.Mouse || !pt.Properties.IsLeftButtonPressed)
                return;
            if (!File.Exists(capturedPath) && !Directory.Exists(capturedPath)) return;
            if (row.CapturePointer(e.Pointer))
            {
                dragPointer = e.Pointer.PointerId;
                dragStart = pt.Position;
                dragged = false;
                e.Handled = true;
            }
        };

        row.PointerMoved += (_, e) =>
        {
            if (dragPointer != e.Pointer.PointerId) return;
            var pt = e.GetCurrentPoint(row);
            if (!pt.Properties.IsLeftButtonPressed)
            {
                dragPointer = null;
                row.ReleasePointerCapture(e.Pointer);
                return;
            }
            if (Math.Abs(pt.Position.X - dragStart.X) < 5 && Math.Abs(pt.Position.Y - dragStart.Y) < 5)
                return;

            dragPointer = null;
            dragged = true;
            _isDragActive = true;
            _hideDelayTimer.Stop();
            row.ReleasePointerCapture(e.Pointer);

            DispatcherQueue.TryEnqueue(() =>
            {
                DataPackageOperation result = DataPackageOperation.None;
                try
                {
                    if ((Win32InteropHelper.GetAsyncKeyState(0x01) & 0x8000) == 0) return;
                    if (!File.Exists(capturedPath) && !Directory.Exists(capturedPath)) return;
                    bool allowMove = !isScreenshot && (Win32InteropHelper.GetAsyncKeyState(Win32InteropHelper.VK_SHIFT) & 0x8000) != 0;
                    result = ShellFileDrag.Start(capturedPath, allowMove);
                }
                catch (Exception ex)
                {
                    Win32InteropHelper.Log($"DockDownloadsPopover native drag failed: {ex.Message}");
                }
                finally
                {
                    _isDragActive = false;
                    if (result != DataPackageOperation.None)
                    {
                        HideAnimated();
                    }
                    else if (!_isPinned && !_isPointerInside)
                    {
                        ScheduleHide();
                    }
                }
            });
        };

        row.PointerReleased += (_, e) =>
        {
            if (dragPointer != e.Pointer.PointerId) return;
            dragPointer = null;
            row.ReleasePointerCapture(e.Pointer);
            if (!dragged)
            {
                HideImmediate();
                try { using var proc = Process.Start(new ProcessStartInfo(capturedPath) { UseShellExecute = true }); } catch { }
            }
            e.Handled = true;
        };

        row.PointerCanceled += (_, _) => dragPointer = null;
        row.PointerCaptureLost += (_, _) => dragPointer = null;

        // Right-click menu: Open, Quick Look, Reveal in Explorer, Move to Recycle Bin
        var menu = new MenuFlyout();
        menu.Opening += (_, _) => { _openMenuCount++; _hideDelayTimer.Stop(); };
        menu.Closed += (_, _) => { _openMenuCount = Math.Max(0, _openMenuCount - 1); };

        var openItem = new MenuFlyoutItem { Text = "Open", Icon = new FontIcon { Glyph = "\uE8A7" } };
        openItem.Click += (_, _) =>
        {
            HideImmediate();
            try { using var proc = Process.Start(new ProcessStartInfo(capturedPath) { UseShellExecute = true }); } catch { }
        };
        menu.Items.Add(openItem);

        if (File.Exists(capturedPath))
        {
            var peekItem = new MenuFlyoutItem { Text = "Quick Look", Icon = new FontIcon { Glyph = "\uE7B3" } };
            peekItem.Click += (_, _) =>
            {
                HideImmediate();
                FilePeek.ShowFile(capturedPath);
            };
            menu.Items.Add(peekItem);
        }

        var revealItem = new MenuFlyoutItem { Text = "Reveal in Explorer", Icon = new FontIcon { Glyph = "\uE838" } };
        revealItem.Click += (_, _) =>
        {
            HideImmediate();
            try { using var proc = Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{capturedPath}\"") { UseShellExecute = true }); } catch { }
        };
        menu.Items.Add(revealItem);

        menu.Items.Add(new MenuFlyoutSeparator());

        var trashItem = new MenuFlyoutItem { Text = "Move to Recycle Bin", Icon = new FontIcon { Glyph = "\uE74D" } };
        trashItem.Click += (_, _) =>
        {
            if (RecyclePath(capturedPath, isScreenshot))
            {
                PopulateItems();
            }
        };
        menu.Items.Add(trashItem);

        row.ContextFlyout = menu;
        return row;
    }

    private static bool RecyclePath(string path, bool isScreenshot)
    {
        if (isScreenshot && App.RecentFileCatcher.QuickDeleteScreenshot(path, out _))
            return true;
        try
        {
            var op = new SHFILEOPSTRUCT
            {
                wFunc = 0x0003, // FO_DELETE
                pFrom = path + "\0\0",
                fFlags = 0x0040 | 0x0010 | 0x0004 | 0x0400 // FOF_ALLOWUNDO | FOF_NOCONFIRMATION | FOF_SILENT | FOF_NOERRORUI
            };
            return SHFileOperation(ref op) == 0 && !op.fAnyOperationsAborted;
        }
        catch { return false; }
    }

    private static string FormatRelativeAge(DateTime utc)
    {
        var diff = DateTime.UtcNow - utc;
        if (diff.TotalSeconds < 60) return "just now";
        if (diff.TotalMinutes < 60) return $"{(int)diff.TotalMinutes}m ago";
        if (diff.TotalHours < 24) return $"{(int)diff.TotalHours}h ago";
        return $"{(int)diff.TotalDays}d ago";
    }

    private void RootGrid_PointerEntered(object sender, PointerRoutedEventArgs e)
    {
        _isPointerInside = true;
        _hideDelayTimer.Stop();
    }

    private void RootGrid_PointerExited(object sender, PointerRoutedEventArgs e)
    {
        _isPointerInside = false;
        ScheduleHide();
    }

    private void OpenFolderBtn_Click(object sender, RoutedEventArgs e)
    {
        string downloadsDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
        HideImmediate();
        try { using var proc = Process.Start(new ProcessStartInfo(downloadsDir) { UseShellExecute = true }); } catch { }
    }

    private void ClearRecentBtn_Click(object sender, RoutedEventArgs e)
    {
        _setClearedUtc?.Invoke(DateTime.UtcNow);
        PopulateItems();
        ((App)Application.Current).ShowNotchToast("Downloads", "Recent list cleared. Your files are unchanged.");
    }

    private void ShowAllBtn_Click(object sender, RoutedEventArgs e)
    {
        _setClearedUtc?.Invoke(DateTime.MinValue);
        PopulateItems();
    }
}
