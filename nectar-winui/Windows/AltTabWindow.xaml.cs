using Microsoft.UI;
using Microsoft.UI.Composition;
using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Nectar.WinUI.Interop;
using Nectar.WinUI.Services;
using Windows.UI;
using WinRT;
using WinRT.Interop;

namespace Nectar.WinUI.Windows;

public sealed partial class AltTabWindow : Window
{
    private const double CardWidthDip = 216.0;
    private const double CardHeightDip = 152.0;
    private const double CardGapDip = 12.0;
    private const double PreviewHeightDip = 104.0;
    private const int MaxCols = 5;
    private const int MaxCards = 10;

    private readonly IntPtr _hwnd;
    private DesktopAcrylicController? _acrylicController;
    private SystemBackdropConfiguration? _backdropConfig;
    private readonly List<IntPtr> _thumbnails = [];
    private readonly List<Border> _cardBorders = [];
    private IReadOnlyList<AltTabEntry> _entries = [];
    private int _selectedIndex;
    private bool _isVisible;
    private bool _isInitialized;

    public AltTabWindow()
    {
        InitializeComponent();
        _hwnd = WindowNative.GetWindowHandle(this);

        ConfigureWindowChrome();
        ConfigureDarkObsidianAcrylic();

        // Keep hidden at startup until Alt+Tab is pressed
        Win32InteropHelper.ShowWindow(_hwnd, Win32InteropHelper.SW_HIDE);
        _isInitialized = true;

        Closed += (_, _) =>
        {
            UnregisterAllThumbnails();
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
            OverlaySurface.Background = new SolidColorBrush(Color.FromArgb(240, 16, 18, 22));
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
            TintOpacity = 0.78f,
            LuminosityOpacity = 0.85f,
            FallbackColor = Color.FromArgb(238, 16, 18, 22)
        };

        _acrylicController.AddSystemBackdropTarget(this.As<ICompositionSupportsSystemBackdrop>());
        _acrylicController.SetSystemBackdropConfiguration(_backdropConfig);
    }

    public void ShowAndCycle(int delta)
    {
        if (!_isInitialized) return;
        DispatcherQueue.TryEnqueue(() =>
        {
            try
            {
                UnregisterAllThumbnails();

                var list = App.Dock.GetAltTabWindows().Take(MaxCards).ToList();
                if (list.Count == 0)
                {
                    App.AltTabHook.NotifyHidden();
                    return;
                }

                _entries = list;
                _selectedIndex = list.Count > 1
                    ? (delta >= 0 ? 1 : list.Count - 1)
                    : 0;

                int cols = Math.Min(MaxCols, list.Count);
                int rows = (int)Math.Ceiling(list.Count / (double)cols);

                BuildCardsGrid(list, cols, rows);

                double contentW = cols * CardWidthDip + Math.Max(0, cols - 1) * CardGapDip + 40.0;
                double contentH = rows * CardHeightDip + Math.Max(0, rows - 1) * CardGapDip + 62.0;

                var monitor = Win32InteropHelper.GetPrimaryMonitorInfo(_hwnd);
                double scale = Win32InteropHelper.GetScaleFactor(_hwnd);
                int wPx = (int)Math.Round(contentW * scale);
                int hPx = (int)Math.Round(contentH * scale);
                int x = monitor.rcMonitor.Left + (monitor.rcMonitor.Width - wPx) / 2;
                int y = monitor.rcMonitor.Top + (monitor.rcMonitor.Height - hPx) / 2;

                Win32InteropHelper.SetWindowPos(
                    _hwnd,
                    Win32InteropHelper.HWND_TOPMOST,
                    x,
                    y,
                    wPx,
                    hPx,
                    Win32InteropHelper.SWP_NOACTIVATE | Win32InteropHelper.SWP_SHOWWINDOW | Win32InteropHelper.SWP_FRAMECHANGED);

                int radiusPx = (int)Math.Round(22.0 * scale);
                IntPtr rgn = Win32InteropHelper.CreateRoundRectRgn(0, 0, wPx + 1, hPx + 1, radiusPx * 2, radiusPx * 2);
                if (rgn != IntPtr.Zero)
                {
                    Win32InteropHelper.SetWindowRgn(_hwnd, rgn, true);
                }

                _isVisible = true;
                UpdateSelectionHighlight();
                RegisterThumbnails(list, cols, scale);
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
            if (!_isVisible || _entries.Count == 0)
            {
                return;
            }

            _selectedIndex = (_selectedIndex + delta) % _entries.Count;
            if (_selectedIndex < 0)
            {
                _selectedIndex += _entries.Count;
            }

            UpdateSelectionHighlight();
        });
    }

    public void CommitAndHide()
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            IntPtr target = IntPtr.Zero;
            if (_isVisible && _selectedIndex >= 0 && _selectedIndex < _entries.Count)
            {
                target = _entries[_selectedIndex].Hwnd;
            }

            HideOverlayCore();

            if (target != IntPtr.Zero)
            {
                DockService.FocusWindow(target);
            }
        });
    }

    public void CancelAndHide()
    {
        DispatcherQueue.TryEnqueue(HideOverlayCore);
    }

    private void BuildCardsGrid(IReadOnlyList<AltTabEntry> entries, int cols, int rows)
    {
        CardsHost.Children.Clear();
        CardsHost.RowDefinitions.Clear();
        CardsHost.ColumnDefinitions.Clear();
        _cardBorders.Clear();

        for (int r = 0; r < rows; r++)
        {
            CardsHost.RowDefinitions.Add(new RowDefinition { Height = new GridLength(CardHeightDip) });
        }

        for (int c = 0; c < cols; c++)
        {
            CardsHost.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(CardWidthDip) });
        }

        CardsHost.RowSpacing = CardGapDip;
        CardsHost.ColumnSpacing = CardGapDip;

        for (int i = 0; i < entries.Count; i++)
        {
            var entry = entries[i];
            int r = i / cols;
            int c = i % cols;

            var header = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 6,
                VerticalAlignment = VerticalAlignment.Center
            };

            if (entry.Icon is not null)
            {
                header.Children.Add(new Image
                {
                    Source = entry.Icon,
                    Width = 16,
                    Height = 16,
                    Stretch = Stretch.Uniform
                });
            }
            else
            {
                header.Children.Add(new FontIcon
                {
                    Glyph = "\uE737",
                    FontSize = 13,
                    Foreground = new SolidColorBrush(Colors.White)
                });
            }

            header.Children.Add(new TextBlock
            {
                Text = entry.Title,
                FontSize = 11.5,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                Foreground = new SolidColorBrush(Color.FromArgb(240, 255, 255, 255)),
                TextTrimming = TextTrimming.CharacterEllipsis,
                MaxWidth = CardWidthDip - 46
            });

            var previewPlaceholder = new Border
            {
                Height = PreviewHeightDip,
                CornerRadius = new CornerRadius(8),
                Background = new SolidColorBrush(Color.FromArgb(40, 0, 0, 0)),
                BorderBrush = new SolidColorBrush(Color.FromArgb(24, 255, 255, 255)),
                BorderThickness = new Thickness(1)
            };

            var stack = new StackPanel { Spacing = 8 };
            stack.Children.Add(header);
            stack.Children.Add(previewPlaceholder);

            var card = new Border
            {
                Width = CardWidthDip,
                Height = CardHeightDip,
                CornerRadius = new CornerRadius(12),
                Padding = new Thickness(10, 8, 10, 8),
                Background = new SolidColorBrush(Color.FromArgb(40, 255, 255, 255)),
                BorderBrush = new SolidColorBrush(Color.FromArgb(28, 255, 255, 255)),
                BorderThickness = new Thickness(1.5),
                Child = stack
            };

            int capturedIdx = i;
            card.PointerPressed += (_, _) =>
            {
                _selectedIndex = capturedIdx;
                CommitAndHide();
            };
            card.PointerEntered += (_, _) =>
            {
                _selectedIndex = capturedIdx;
                UpdateSelectionHighlight();
            };

            Grid.SetRow(card, r);
            Grid.SetColumn(card, c);
            CardsHost.Children.Add(card);
            _cardBorders.Add(card);
        }
    }

    private void RegisterThumbnails(IReadOnlyList<AltTabEntry> entries, int cols, double scale)
    {
        // Card area origin inside OverlaySurface: padding (20, 16) + header (~30 DIP)
        const double originXDip = 20.0;
        const double originYDip = 46.0;

        for (int i = 0; i < entries.Count; i++)
        {
            var srcHwnd = entries[i].Hwnd;
            if (srcHwnd == IntPtr.Zero || srcHwnd == _hwnd)
            {
                continue;
            }

            if (Win32InteropHelper.DwmRegisterThumbnail(_hwnd, srcHwnd, out IntPtr thumb) != 0 || thumb == IntPtr.Zero)
            {
                continue;
            }

            _thumbnails.Add(thumb);

            int r = i / cols;
            int c = i % cols;

            double cardX = originXDip + c * (CardWidthDip + CardGapDip);
            double cardY = originYDip + r * (CardHeightDip + CardGapDip);

            // Preview slot inside each card: x + 10, y + 34, width = CardWidthDip - 20, height = PreviewHeightDip - 4
            double slotX = cardX + 10.0;
            double slotY = cardY + 34.0;
            double slotW = CardWidthDip - 20.0;
            double slotH = PreviewHeightDip - 4.0;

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
        }
    }

    private void UpdateSelectionHighlight()
    {
        var accent = App.Accent.CurrentAccent;
        var selectedBorder = new SolidColorBrush(accent);
        var selectedBg = new SolidColorBrush(Color.FromArgb(62, accent.R, accent.G, accent.B));
        var idleBorder = new SolidColorBrush(Color.FromArgb(28, 255, 255, 255));
        var idleBg = new SolidColorBrush(Color.FromArgb(36, 255, 255, 255));

        for (int i = 0; i < _cardBorders.Count; i++)
        {
            bool sel = i == _selectedIndex;
            _cardBorders[i].BorderBrush = sel ? selectedBorder : idleBorder;
            _cardBorders[i].Background = sel ? selectedBg : idleBg;
        }
    }

    private void HideOverlayCore()
    {
        UnregisterAllThumbnails();
        _isVisible = false;
        Win32InteropHelper.ShowWindow(_hwnd, Win32InteropHelper.SW_HIDE);
        App.AltTabHook.NotifyHidden();
    }

    private void UnregisterAllThumbnails()
    {
        foreach (var thumb in _thumbnails)
        {
            try
            {
                Win32InteropHelper.DwmUnregisterThumbnail(thumb);
            }
            catch
            {
            }
        }
        _thumbnails.Clear();
    }
}
