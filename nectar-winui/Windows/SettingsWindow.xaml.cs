using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Nectar.WinUI.Interop;
using Nectar.WinUI.Services;
using WinRT.Interop;
using Windows.Graphics;
using Windows.Storage.Pickers;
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
        NotchVisibilityCombo.SelectedIndex = (int)App.Settings.NotchVisibilityMode;
        GlassPresetCombo.SelectedIndex = (int)App.Settings.ActivePresetId;
        SuppressToastsToggle.IsOn = App.Notifications.SuppressNativeToasts;
        GamingModeToggle.IsOn = App.GamingMode.ManualOverride;
        CalendarIcsUrlsBox.Text = string.Join(Environment.NewLine, App.Calendar.FeedUrls);
        FanControlPathBox.Text = App.Telemetry.FanControlPath;
        FanControlApiUrlBox.Text = App.Telemetry.FanControlApiUrl;
        FanProfilesBox.Text = string.Join(", ", App.Telemetry.FanProfiles);
        FanControlStatusText.Text = App.Telemetry.IsFanControlDetected ? "Detected" : "Not detected";
        BlueBubblesUrlBox.Text = App.BlueBubbles.ServerUrl;
        BlueBubblesPollBox.Text = App.BlueBubbles.PollSeconds.ToString();
        BlueBubblesStatusText.Text = App.BlueBubbles.StatusMessage;
        SignalRgbPresetsBox.Text = string.Join(Environment.NewLine, App.SignalRgb.Presets.Select(p => $"{p.Name} | {p.Url}"));
        IPhoneLinkPathBox.Text = App.IPhoneLink.CustomPath;
        IPhoneLinkAutoMirrorToggle.IsOn = App.IPhoneLink.AutoClickStartMirroring;
        IPhoneLinkStatusText.Text = App.IPhoneLink.FindExecutable() is not null ? "Detected" : "Not found";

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

    private void NotchVisibilityCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_initializing || NotchVisibilityCombo is null) return;
        int idx = Math.Clamp(NotchVisibilityCombo.SelectedIndex, 0, 1);
        App.Settings.NotchVisibilityMode = (NotchVisibilityMode)idx;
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

    private void GlassPresetCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_initializing || GlassPresetCombo is null) return;
        int idx = GlassPresetCombo.SelectedIndex;
        if (idx is >= 0 and <= 2)
        {
            App.Settings.SelectPreset((GlassPresetId)idx);
        }
    }

    private void SuppressToastsToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (_initializing || SuppressToastsToggle is null) return;
        App.Notifications.SetSuppressNativeToasts(SuppressToastsToggle.IsOn);
    }

    private void GamingModeToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (_initializing || GamingModeToggle is null) return;
        App.GamingMode.ManualOverride = GamingModeToggle.IsOn;
    }

    private void ApplyCalendarFeeds_Click(object sender, RoutedEventArgs e)
    {
        string raw = CalendarIcsUrlsBox.Text ?? string.Empty;
        var urls = raw.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        App.Calendar.SetFeedUrls(urls);
        CalendarSettingsStatusText.Text = App.Calendar.HasFeeds
            ? $"Active ({App.Calendar.FeedUrls.Count} feed{(App.Calendar.FeedUrls.Count == 1 ? "" : "s")})"
            : "Dormant (no feeds)";
    }

    private async void ExportSettings_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var picker = new FileSavePicker
            {
                SuggestedStartLocation = PickerLocationId.DocumentsLibrary,
                SuggestedFileName = "nectar-settings"
            };
            picker.FileTypeChoices.Add("JSON File", [".json"]);
            InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(this));
            var file = await picker.PickSaveFileAsync();
            if (file is null) return;

            string json = App.Settings.ExportToJson();
            await File.WriteAllTextAsync(file.Path, json);
            BackupStatusText.Text = $"Exported to {file.Name}";
        }
        catch (Exception ex)
        {
            BackupStatusText.Text = $"Export failed: {ex.Message}";
        }
    }

    private async void ImportSettings_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var picker = new FileOpenPicker { SuggestedStartLocation = PickerLocationId.DocumentsLibrary };
            picker.FileTypeFilter.Add(".json");
            InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(this));
            var file = await picker.PickSingleFileAsync();
            if (file is null) return;

            string json = await File.ReadAllTextAsync(file.Path);
            bool ok = App.Settings.TryImportFromJson(json, out string msg);
            BackupStatusText.Text = msg;

            if (ok)
            {
                _initializing = true;
                GlassPresetCombo.SelectedIndex = (int)App.Settings.ActivePresetId;
                MatchAccentToggle.IsOn = App.Accent.MatchWindowsAccent;
                HideTaskbarToggle.IsOn = App.Taskbar.HideTaskbar;
                AltTabToggle.IsOn = App.AltTabHook.IsEnabled;
                DockVisibilityCombo.SelectedIndex = (int)App.Dock.VisibilityMode;
                NotchVisibilityCombo.SelectedIndex = (int)App.Settings.NotchVisibilityMode;
        NotchVisibilityCombo.SelectedIndex = (int)App.Settings.NotchVisibilityMode;
                SuppressToastsToggle.IsOn = App.Notifications.SuppressNativeToasts;
                GamingModeToggle.IsOn = App.GamingMode.ManualOverride;
                CalendarIcsUrlsBox.Text = string.Join(Environment.NewLine, App.Calendar.FeedUrls);
        FanControlPathBox.Text = App.Telemetry.FanControlPath;
        FanControlApiUrlBox.Text = App.Telemetry.FanControlApiUrl;
        FanProfilesBox.Text = string.Join(", ", App.Telemetry.FanProfiles);
        FanControlStatusText.Text = App.Telemetry.IsFanControlDetected ? "Detected" : "Not detected";
        BlueBubblesUrlBox.Text = App.BlueBubbles.ServerUrl;
        BlueBubblesPollBox.Text = App.BlueBubbles.PollSeconds.ToString();
        BlueBubblesStatusText.Text = App.BlueBubbles.StatusMessage;
        SignalRgbPresetsBox.Text = string.Join(Environment.NewLine, App.SignalRgb.Presets.Select(p => $"{p.Name} | {p.Url}"));
        IPhoneLinkPathBox.Text = App.IPhoneLink.CustomPath;
        IPhoneLinkAutoMirrorToggle.IsOn = App.IPhoneLink.AutoClickStartMirroring;
        IPhoneLinkStatusText.Text = App.IPhoneLink.FindExecutable() is not null ? "Detected" : "Not found";
                _initializing = false;
            }
        }
        catch (Exception ex)
        {
            BackupStatusText.Text = $"Import failed: {ex.Message}";
        }
    }

    private void SaveFanControl_Click(object sender, RoutedEventArgs e)
    {
        App.Telemetry.FanControlPath = FanControlPathBox.Text ?? string.Empty;
        App.Telemetry.FanControlApiUrl = FanControlApiUrlBox.Text ?? string.Empty;
        var profiles = (FanProfilesBox.Text ?? string.Empty)
            .Split([',', ';'], StringSplitOptions.RemoveEmptyEntries);
        App.Telemetry.SetFanProfiles(profiles);
        FanControlStatusText.Text = App.Telemetry.IsFanControlDetected
            ? $"Saved ({App.Telemetry.FanProfiles.Count} profiles)"
            : "Saved (FanControl exe/API not detected)";
    }

    private void ApplyBlueBubbles_Click(object sender, RoutedEventArgs e)
    {
        string url = BlueBubblesUrlBox.Text ?? string.Empty;
        string pwd = BlueBubblesPasswordBox.Password ?? string.Empty;
        int pollSec = int.TryParse((BlueBubblesPollBox.Text ?? "0").Trim(), out int p) ? p : 0;
        App.BlueBubbles.Configure(url, pwd, pollSec);
        BlueBubblesStatusText.Text = App.BlueBubbles.StatusMessage;
    }

    private void SaveSignalRgb_Click(object sender, RoutedEventArgs e)
    {
        var lines = (SignalRgbPresetsBox.Text ?? string.Empty)
            .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        var list = new List<SignalRgbPreset>();
        foreach (var line in lines)
        {
            var parts = line.Split('|', 2);
            if (parts.Length == 2)
            {
                list.Add(new SignalRgbPreset(parts[0].Trim(), parts[1].Trim()));
            }
        }
        App.SignalRgb.SetPresets(list);
        SignalRgbStatusText.Text = $"Saved {App.SignalRgb.Presets.Count} preset(s)";
    }

    private void SaveIPhoneLink_Click(object sender, RoutedEventArgs e)
    {
        App.IPhoneLink.CustomPath = (IPhoneLinkPathBox.Text ?? string.Empty).Trim();
        App.IPhoneLink.AutoClickStartMirroring = IPhoneLinkAutoMirrorToggle.IsOn;
        string? exe = App.IPhoneLink.FindExecutable();
        IPhoneLinkStatusText.Text = exe is not null
            ? "Saved (detected)"
            : "Saved (iPhone Link.exe not found)";
    }
}
