using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Nectar.WinUI.Interop;
using Nectar.WinUI.Services;
using WinRT.Interop;
using Windows.Graphics;
using Windows.UI;

namespace Nectar.WinUI.Windows;

public sealed partial class SettingsWindow : Window
{
    private bool _initializing = true;
    private bool _buildRunning;

    public SettingsWindow()
    {
        InitializeComponent();
        AppWindow.Resize(new SizeInt32(760, 740));

        BuildWatermarkText.Text = App.LocalBuilder.GetBuildWatermark();
        RepoPathBox.Text = App.LocalBuilder.DetectRepoPath();

        MatchAccentToggle.IsOn = App.Accent.MatchWindowsAccent;
        HideTaskbarToggle.IsOn = App.Taskbar.HideTaskbar;
        AltTabToggle.IsOn = App.AltTabHook.IsEnabled;
        StartupToggle.IsOn = App.SystemControl.GetLaunchOnStartup();
        DockVisibilityCombo.SelectedIndex = (int)App.Dock.VisibilityMode;

        BuildAccentSwatches();
        ApplyNekoStatus(App.NekoDrop.Current);
        ApplyWeatherStatus(App.Weather.Current);

        App.Accent.AccentChanged += OnAccentChanged;
        App.Taskbar.HideTaskbarChanged += OnHideTaskbarChanged;
        App.NekoDrop.SnapshotChanged += OnNekoDropChanged;
        App.Weather.WeatherChanged += OnWeatherChanged;

        Closed += (_, _) =>
        {
            App.Accent.AccentChanged -= OnAccentChanged;
            App.Taskbar.HideTaskbarChanged -= OnHideTaskbarChanged;
            App.NekoDrop.SnapshotChanged -= OnNekoDropChanged;
            App.Weather.WeatherChanged -= OnWeatherChanged;
        };

        _initializing = false;
    }

    public void BringToFront()
    {
        Activate();
        IntPtr hwnd = WindowNative.GetWindowHandle(this);
        if (hwnd != IntPtr.Zero)
        {
            Win32InteropHelper.ShowWindow(hwnd, Win32InteropHelper.SW_RESTORE);
            Win32InteropHelper.SetForegroundWindow(hwnd);
        }
    }

    private void BuildAccentSwatches()
    {
        AccentSwatchesPanel.Children.Clear();
        var current = App.Accent.CurrentAccent;

        foreach (var preset in App.Accent.Presets)
        {
            bool selected = !App.Accent.MatchWindowsAccent && preset.Color == current;
            var btn = new Button
            {
                Width = 36,
                Height = 36,
                CornerRadius = new CornerRadius(18),
                Background = new SolidColorBrush(preset.Color),
                BorderBrush = new SolidColorBrush(selected ? Colors.White : Color.FromArgb(64, 255, 255, 255)),
                BorderThickness = new Thickness(selected ? 2.5 : 1),
                Padding = new Thickness(0)
            };
            ToolTipService.SetToolTip(btn, $"{preset.Name} ({preset.Hex})");

            var captured = preset;
            btn.Click += (_, _) =>
            {
                _initializing = true;
                MatchAccentToggle.IsOn = false;
                _initializing = false;
                App.Accent.SelectPreset(captured);
                BuildAccentSwatches();
            };

            AccentSwatchesPanel.Children.Add(btn);
        }
    }

    private void OnAccentChanged(object? sender, Color color)
    {
        DispatcherQueue.TryEnqueue(BuildAccentSwatches);
    }

    private void OnHideTaskbarChanged(object? sender, bool hidden)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            _initializing = true;
            HideTaskbarToggle.IsOn = hidden;
            _initializing = false;
        });
    }

    private void OnNekoDropChanged(object? sender, NekoSnapshot snapshot)
    {
        DispatcherQueue.TryEnqueue(() => ApplyNekoStatus(snapshot));
    }

    private void OnWeatherChanged(object? sender, WeatherSnapshot snapshot)
    {
        DispatcherQueue.TryEnqueue(() => ApplyWeatherStatus(snapshot));
    }

    private void ApplyNekoStatus(NekoSnapshot snapshot)
    {
        SettingsNekoStatusText.Text = snapshot.Connected
            ? $"Connected • {snapshot.Devices.Count} nearby device(s) ({snapshot.State})"
            : snapshot.StatusText;
    }

    private void ApplyWeatherStatus(WeatherSnapshot snapshot)
    {
        SettingsWeatherStatusText.Text = snapshot.IsLoaded
            ? $"{snapshot.TempFahrenheit}°F • {snapshot.Condition} • {snapshot.Location}"
            : $"{snapshot.Condition} ({snapshot.Location})";
    }

    private void MatchAccentToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (_initializing || MatchAccentToggle is null) return;
        App.Accent.MatchWindowsAccent = MatchAccentToggle.IsOn;
        BuildAccentSwatches();
    }

    private void HideTaskbarToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (_initializing || HideTaskbarToggle is null) return;
        App.Taskbar.HideTaskbar = HideTaskbarToggle.IsOn;
    }

    private void AltTabToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (_initializing || AltTabToggle is null) return;
        App.AltTabHook.IsEnabled = AltTabToggle.IsOn;
    }

    private void DockVisibilityCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_initializing || DockVisibilityCombo is null) return;
        int idx = Math.Clamp(DockVisibilityCombo.SelectedIndex, 0, 2);
        App.Dock.VisibilityMode = (DockVisibilityMode)idx;
    }

    private void StartupToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (_initializing || StartupToggle is null) return;
        App.SystemControl.SetLaunchOnStartup(StartupToggle.IsOn);
    }

    private async void LaunchNekoDrop_Click(object sender, RoutedEventArgs e)
    {
        bool launched = App.NekoDrop.TryLaunchCompanionHeadless();
        SettingsNekoStatusText.Text = launched
            ? "Launching headless NekoDrop companion..."
            : "nekodrop.exe not found in standard companion directories.";
        await Task.Delay(700);
        await App.NekoDrop.RefreshSnapshotAsync();
    }

    private async void RefreshNekoDrop_Click(object sender, RoutedEventArgs e)
    {
        await App.NekoDrop.RefreshSnapshotAsync();
    }

    private async void RefreshWeather_Click(object sender, RoutedEventArgs e)
    {
        await App.Weather.RefreshAsync(force: true);
    }

    private async void CheckUpdates_Click(object sender, RoutedEventArgs e)
    {
        if (_buildRunning) return;
        string path = RepoPathBox.Text.Trim();
        BuilderStatusText.Text = "Checking remote branch...";

        var result = await App.LocalBuilder.CheckLatestAsync(path);
        BuilderStatusText.Text = result.Summary;
    }

    private async void PullBuildRestart_Click(object sender, RoutedEventArgs e)
    {
        if (_buildRunning) return;
        _buildRunning = true;
        CheckUpdatesBtn.IsEnabled = false;
        PullBuildRestartBtn.IsEnabled = false;
        BuilderLogBox.Text = string.Empty;
        BuilderStatusText.Text = "Pulling & building WinUI 3 shell...";

        try
        {
            string path = RepoPathBox.Text.Trim();
            void LogProgress(string line)
            {
                DispatcherQueue.TryEnqueue(() => BuilderLogBox.Text += line + Environment.NewLine);
            }

            var (success, message) = await App.LocalBuilder.PullAndBuildAsync(path, LogProgress);
            BuilderStatusText.Text = message;
            if (success)
            {
                Application.Current.Exit();
            }
        }
        finally
        {
            _buildRunning = false;
            CheckUpdatesBtn.IsEnabled = true;
            PullBuildRestartBtn.IsEnabled = true;
        }
    }
}
