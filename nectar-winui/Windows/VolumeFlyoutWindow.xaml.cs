using System.Diagnostics;
using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI;
using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Nectar.WinUI.Interop;
using Nectar.WinUI.Services;
using WinRT;
using WinRT.Interop;
using Windows.UI;

namespace Nectar.WinUI.Windows;

public sealed partial class VolumeFlyoutWindow : Window
{
    private const double CompactWidthDip = 72.0;
    private const double ExpandedWidthDip = 304.0;
    private const double FlyoutHeightDip = 286.0;
    private const double RightMarginDip = 14.0;

    private readonly IntPtr _hwnd;
    private readonly DispatcherTimer _autoHideTimer;
    private DesktopAcrylicController? _acrylicController;
    private SystemBackdropConfiguration? _backdropConfig;
    private IReadOnlyList<AudioOutputDevice> _outputDevices = [];

    private bool _isInitialized;
    private bool _suppressEvents = true;
    private bool _isVisible;
    private bool _isPinned;
    private bool _isExpanded;
    private bool _isPointerInside;

    // CompositionTarget.Rendering smooth horizontal spring
    private bool _isAnimating;
    private bool _targetShow;
    private double _slideProgress; // 0 = off-screen right, 1 = on-screen
    private double _slideStart;
    private double _slideDurationMs = 190.0;
    private long _slideStartTick;

    public VolumeFlyoutWindow()
    {
        InitializeComponent();
        _hwnd = WindowNative.GetWindowHandle(this);

        ConfigureWindowChrome();
        ConfigureAcrylic();
        ApplyGlassPreset(App.Settings.CurrentPreset);

        _autoHideTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(2200) };
        _autoHideTimer.Tick += (_, _) =>
        {
            _autoHideTimer.Stop();
            if (!_isPinned && !_isPointerInside)
            {
                HideFlyout();
            }
        };

        App.Settings.PresetChanged += OnPresetChanged;
        App.AltTabHook.HardwareVolumeKeyPressed += OnHardwareVolumeKeyPressed;

        Activated += (_, _) =>
        {
            if (!_isInitialized) return;
            if (_backdropConfig is not null) _backdropConfig.IsInputActive = true;
        };

        Closed += (_, _) =>
        {
            StopSlideAnimation();
            _autoHideTimer.Stop();
            App.Settings.PresetChanged -= OnPresetChanged;
            App.AltTabHook.HardwareVolumeKeyPressed -= OnHardwareVolumeKeyPressed;
            _acrylicController?.Dispose();
            _acrylicController = null;
        };

        PositionAtCurrentSlide();
        Win32InteropHelper.ShowWindow(_hwnd, Win32InteropHelper.SW_HIDE);
        _suppressEvents = false;
        _isInitialized = true;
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
        _acrylicController = new DesktopAcrylicController
        {
            Kind = DesktopAcrylicKind.Thin
        };
        _acrylicController.AddSystemBackdropTarget(this.As<ICompositionSupportsSystemBackdrop>());
        _acrylicController.SetSystemBackdropConfiguration(_backdropConfig);
    }

    private void OnPresetChanged(object? sender, GlassPresetSpec spec)
    {
        DispatcherQueue.TryEnqueue(() => ApplyGlassPreset(spec));
    }

    private void ApplyGlassPreset(GlassPresetSpec spec)
    {
        FlyoutCard.Background = new SolidColorBrush(spec.NotchSurfaceFill);
        FlyoutCard.BorderBrush = new SolidColorBrush(spec.SpecularBorder);
        if (_acrylicController is not null)
        {
            _acrylicController.TintColor = spec.TintColor;
            _acrylicController.TintOpacity = spec.NotchTintOpacity;
            _acrylicController.LuminosityOpacity = spec.NotchLuminosityOpacity;
            _acrylicController.FallbackColor = spec.FallbackColor;
        }
    }

    private void OnHardwareVolumeKeyPressed(object? sender, int vk)
    {
        _ = Task.Run(() =>
        {
            int vol = App.SystemControl.GetVolumePercent();
            bool muted = App.SystemControl.GetMuted();

            if (vk == Win32InteropHelper.VK_VOLUME_MUTE)
            {
                muted = !muted;
                App.SystemControl.SetMuted(muted);
            }
            else if (vk == Win32InteropHelper.VK_VOLUME_UP)
            {
                if (muted) App.SystemControl.SetMuted(false);
                vol = Math.Clamp(vol + 2, 0, 100);
                App.SystemControl.SetVolumePercent(vol);
                muted = false;
            }
            else if (vk == Win32InteropHelper.VK_VOLUME_DOWN)
            {
                vol = Math.Clamp(vol - 2, 0, 100);
                App.SystemControl.SetVolumePercent(vol);
            }

            DispatcherQueue.TryEnqueue(() => ShowTransient(vol, muted));
        });
    }

    public void TogglePinned()
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            if (_isVisible && _isPinned)
            {
                HideFlyout();
                return;
            }

            _isPinned = true;
            _isExpanded = true;
            AppMixerPanel.Visibility = Visibility.Visible;
            _autoHideTimer.Stop();
            RefreshMasterAndMixerAsync();
            ShowFlyout();
        });
    }

    private void ShowTransient(int vol, bool muted)
    {
        ApplyMasterUi(vol, muted);
        if (!_isPinned)
        {
            _autoHideTimer.Stop();
            _autoHideTimer.Start();
        }
        if (!_isVisible)
        {
            _isExpanded = false;
            AppMixerPanel.Visibility = Visibility.Collapsed;
            ShowFlyout();
        }
    }

    private void ShowFlyout()
    {
        _isVisible = true;
        Win32InteropHelper.ShowWindow(_hwnd, Win32InteropHelper.SW_SHOWNOACTIVATE);
        StartSlideAnimation(show: true);
    }

    public void HideFlyout()
    {
        _isPinned = false;
        _isVisible = false;
        _autoHideTimer.Stop();
        StartSlideAnimation(show: false);
    }

    private void StartSlideAnimation(bool show)
    {
        _targetShow = show;
        _slideStart = _slideProgress;
        _slideDurationMs = show ? 200.0 : 160.0;
        _slideStartTick = Stopwatch.GetTimestamp();

        if (!_isAnimating)
        {
            _isAnimating = true;
            CompositionTarget.Rendering += OnSlideRendering;
        }
    }

    private void StopSlideAnimation()
    {
        if (_isAnimating)
        {
            CompositionTarget.Rendering -= OnSlideRendering;
            _isAnimating = false;
        }
    }

    private void OnSlideRendering(object? sender, object e)
    {
        double elapsedMs = (Stopwatch.GetTimestamp() - _slideStartTick) * 1000.0 / Stopwatch.Frequency;
        double t = Math.Clamp(elapsedMs / _slideDurationMs, 0.0, 1.0);
        double eased = 1.0 - Math.Pow(1.0 - t, 3.0);
        double target = _targetShow ? 1.0 : 0.0;

        _slideProgress = _slideStart + (target - _slideStart) * eased;
        PositionAtCurrentSlide();

        if (t >= 1.0)
        {
            _slideProgress = target;
            PositionAtCurrentSlide();
            StopSlideAnimation();
            if (!_targetShow)
            {
                Win32InteropHelper.ShowWindow(_hwnd, Win32InteropHelper.SW_HIDE);
            }
        }
    }

    private void PositionAtCurrentSlide()
    {
        try
        {
            var monitor = Win32InteropHelper.GetPrimaryMonitorInfo(_hwnd);
            double scale = Win32InteropHelper.GetScaleFactor(_hwnd);
            double widthDip = _isExpanded ? ExpandedWidthDip : CompactWidthDip;

            int wPx = Math.Max(56, (int)Math.Round(widthDip * scale));
            int hPx = Math.Max(200, (int)Math.Round(FlyoutHeightDip * scale));
            int marginPx = (int)Math.Round(RightMarginDip * scale);
            int radPx = Math.Max(14, (int)Math.Round(20.0 * scale));

            int onScreenX = monitor.rcMonitor.Right - wPx - marginPx;
            int offScreenX = monitor.rcMonitor.Right + 8;
            int x = (int)Math.Round(offScreenX + (onScreenX - offScreenX) * _slideProgress);
            int y = monitor.rcMonitor.Top + ((monitor.rcMonitor.Bottom - monitor.rcMonitor.Top) - hPx) / 2;

            Win32InteropHelper.SetWindowPos(
                _hwnd, Win32InteropHelper.HWND_TOPMOST, x, y, wPx, hPx,
                Win32InteropHelper.SWP_NOACTIVATE | Win32InteropHelper.SWP_NOOWNERZORDER);

            IntPtr rgn = Win32InteropHelper.CreateRoundRectRgn(0, 0, wPx + 1, hPx + 1, radPx * 2, radPx * 2);
            Win32InteropHelper.ApplyWindowRegion(_hwnd, rgn, redraw: true);
        }
        catch { }
    }

    private void RefreshMasterAndMixerAsync()
    {
        _ = Task.Run(() =>
        {
            int vol = App.SystemControl.GetVolumePercent();
            bool muted = App.SystemControl.GetMuted();
            IReadOnlyList<AudioOutputDevice> devices = _isExpanded ? App.SystemControl.GetAudioOutputDevices() : [];
            var sessions = _isExpanded ? App.AudioMixer.GetActiveSessions() : [];

            DispatcherQueue.TryEnqueue(() =>
            {
                ApplyMasterUi(vol, muted);
                if (_isExpanded)
                {
                    PopulateOutputDevices(devices);
                    PopulateAppSessions(sessions);
                }
            });
        });
    }

    private void ApplyMasterUi(int vol, bool muted)
    {
        _suppressEvents = true;
        try
        {
            MasterVolumeSlider.Value = vol;
            MasterVolumeText.Text = vol.ToString();
            MasterMuteIcon.Glyph = muted || vol == 0 ? "\uE74F" : (vol < 45 ? "\uE993" : "\uE767");
        }
        finally
        {
            _suppressEvents = false;
        }
    }

    private void PopulateOutputDevices(IReadOnlyList<AudioOutputDevice> devices)
    {
        _suppressEvents = true;
        try
        {
            _outputDevices = devices;
            OutputDeviceCombo.Items.Clear();
            int defaultIdx = -1;
            for (int i = 0; i < devices.Count; i++)
            {
                OutputDeviceCombo.Items.Add(devices[i].Name);
                if (devices[i].IsDefault) defaultIdx = i;
            }
            if (defaultIdx >= 0) OutputDeviceCombo.SelectedIndex = defaultIdx;
        }
        finally
        {
            _suppressEvents = false;
        }
    }

    private void PopulateAppSessions(List<AudioSessionItem> sessions)
    {
        AppSessionsList.Children.Clear();
        if (sessions.Count == 0)
        {
            AppSessionsList.Children.Add(new TextBlock
            {
                Text = "No active app audio streams",
                FontFamily = new FontFamily("Segoe UI Variable"),
                FontSize = 11,
                Foreground = new SolidColorBrush(Color.FromArgb(255, 138, 148, 166)),
                Margin = new Thickness(2, 10, 2, 0)
            });
            return;
        }

        foreach (var s in sessions)
        {
            var captured = s;
            var row = new StackPanel { Spacing = 3 };

            var header = new Grid { ColumnSpacing = 6 };
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            if (captured.IconBgra is not null && captured.IconWidth > 0 && captured.IconHeight > 0)
            {
                var bmp = new WriteableBitmap(captured.IconWidth, captured.IconHeight);
                using (var stream = bmp.PixelBuffer.AsStream())
                {
                    stream.Write(captured.IconBgra, 0, captured.IconBgra.Length);
                }
                var img = new Image { Source = bmp, Width = 16, Height = 16, VerticalAlignment = VerticalAlignment.Center };
                Grid.SetColumn(img, 0);
                header.Children.Add(img);
            }
            else
            {
                var icon = new FontIcon { Glyph = "\uE8D6", FontSize = 12, Foreground = new SolidColorBrush(Color.FromArgb(255, 168, 178, 194)) };
                Grid.SetColumn(icon, 0);
                header.Children.Add(icon);
            }

            var nameTb = new TextBlock
            {
                Text = captured.DisplayName,
                FontFamily = new FontFamily("Segoe UI Variable"),
                FontSize = 11.5,
                Foreground = new SolidColorBrush(Color.FromArgb(255, 245, 247, 250)),
                TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center
            };
            Grid.SetColumn(nameTb, 1);
            header.Children.Add(nameTb);

            var muteIcon = new FontIcon
            {
                Glyph = captured.IsMuted ? "\uE74F" : "\uE767",
                FontSize = 10,
                Foreground = new SolidColorBrush(captured.IsMuted ? Color.FromArgb(255, 248, 113, 113) : Color.FromArgb(255, 190, 200, 214))
            };
            bool isMutedState = captured.IsMuted;
            var muteBtn = new Button
            {
                Width = 22,
                Height = 22,
                Padding = new Thickness(0),
                CornerRadius = new CornerRadius(6),
                Background = new SolidColorBrush(Color.FromArgb(18, 255, 255, 255)),
                BorderThickness = new Thickness(0),
                Content = muteIcon
            };
            muteBtn.Click += (_, _) =>
            {
                isMutedState = !isMutedState;
                muteIcon.Glyph = isMutedState ? "\uE74F" : "\uE767";
                muteIcon.Foreground = new SolidColorBrush(isMutedState ? Color.FromArgb(255, 248, 113, 113) : Color.FromArgb(255, 190, 200, 214));
                _ = Task.Run(() => App.AudioMixer.SetSessionMute(captured.ProcessId, isMutedState));
            };
            Grid.SetColumn(muteBtn, 2);
            header.Children.Add(muteBtn);

            var slider = new Slider
            {
                Minimum = 0,
                Maximum = 100,
                Value = Math.Round(captured.Volume * 100.0),
                Height = 26
            };
            slider.ValueChanged += (_, args) =>
            {
                float v = (float)(args.NewValue / 100.0);
                _ = Task.Run(() => App.AudioMixer.SetSessionVolume(captured.ProcessId, v));
            };

            row.Children.Add(header);
            row.Children.Add(slider);

            AppSessionsList.Children.Add(new Border
            {
                Background = new SolidColorBrush(Color.FromArgb(14, 255, 255, 255)),
                CornerRadius = new CornerRadius(10),
                Padding = new Thickness(8, 6, 8, 2),
                Child = row
            });
        }
    }

    private void MasterVolumeSlider_ValueChanged(object sender, Microsoft.UI.Xaml.Controls.Primitives.RangeBaseValueChangedEventArgs e)
    {
        if (!_isInitialized || _suppressEvents) return;
        int val = (int)Math.Round(e.NewValue);
        MasterVolumeText.Text = val.ToString();
        _ = Task.Run(() => App.SystemControl.SetVolumePercent(val));
    }

    private void MasterMute_Click(object sender, RoutedEventArgs e)
    {
        _ = Task.Run(() =>
        {
            bool next = !App.SystemControl.GetMuted();
            App.SystemControl.SetMuted(next);
            int vol = App.SystemControl.GetVolumePercent();
            DispatcherQueue.TryEnqueue(() => ApplyMasterUi(vol, next));
        });
    }

    private void ExpandMixer_Click(object sender, RoutedEventArgs e)
    {
        _isExpanded = !_isExpanded;
        _isPinned = _isExpanded;
        AppMixerPanel.Visibility = _isExpanded ? Visibility.Visible : Visibility.Collapsed;
        PositionAtCurrentSlide();
        if (_isExpanded)
        {
            _autoHideTimer.Stop();
            RefreshMasterAndMixerAsync();
        }
    }

    private void OutputDeviceCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_isInitialized || _suppressEvents) return;
        int idx = OutputDeviceCombo.SelectedIndex;
        if (idx >= 0 && idx < _outputDevices.Count)
        {
            string id = _outputDevices[idx].Id;
            _ = Task.Run(() => App.SystemControl.SetDefaultAudioOutputDevice(id));
        }
    }

    private void CloseFlyout_Click(object sender, RoutedEventArgs e) => HideFlyout();

    private void RootGrid_PointerEntered(object sender, PointerRoutedEventArgs e)
    {
        _isPointerInside = true;
        _autoHideTimer.Stop();
    }

    private void RootGrid_PointerExited(object sender, PointerRoutedEventArgs e)
    {
        _isPointerInside = false;
        if (!_isPinned && _isVisible)
        {
            _autoHideTimer.Start();
        }
    }
}
