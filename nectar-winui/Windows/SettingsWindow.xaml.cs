using Nectar.WinUI.Services.Integrations;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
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
    private readonly Dictionary<AdaptiveActivity, (ComboBox FanCombo, ComboBox RgbCombo)> _adaptiveMappingControls = new();

    public SettingsWindow()
    {
        InitializeComponent();
        foreach (string key in EverydayRules.GestureKeys)
        {
            int id = EverydayRules.GestureId(key);
            string title = EverydayRules.GestureTitle(id);
            var link = new Button
            {
                Tag = id,
                Content = new TextBlock { Text = title + "  →", TextWrapping = TextWrapping.Wrap },
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Left
            };
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(link, "Show gesture setting: " + title);
            link.Click += (_, _) => DesktopTools.Open("Keys", gesture: key);
            GestureResults.Children.Add(link);
        }
        SectionPicker.Items.Add("All settings");
        foreach (var card in SettingsCardsPanel.Children.OfType<Border>())
        {
            var title=Labels(card).FirstOrDefault() ?? "Settings";
            int position=SectionPicker.Items.Count;
            SectionPicker.Items.Add(title);
            var menu=new MenuFlyout();
            void Entry(string label,Action action)
            {
                var cmd=new MenuFlyoutItem{Text=label};
                cmd.Click+=(_,_)=>action();
                menu.Items.Add(cmd);
            }
            Entry("Show only this section",()=>{SettingsSearchBox.Text="";SectionPicker.SelectedIndex=position;});
            Entry("Show all settings",()=>{SettingsSearchBox.Text="";SectionPicker.SelectedIndex=0;});
            Entry("Browse Nectar actions",()=>((App)Application.Current).ShowSpotlight("? "));
            card.ContextFlyout=menu;
        }
        SectionPicker.SelectedIndex = 0;
        ToolGlass.Attach(this, (FrameworkElement)Content);
        var work = Win32InteropHelper.GetMonitorInfoFromCursor().rcWork;
        double scale = Win32InteropHelper.GetDpiForWindow(WindowNative.GetWindowHandle(this)) / 96d;
        int width = Math.Min(work.Width, (int)(760 * Math.Max(1, scale)));
        int height = Math.Min(work.Height, (int)(740 * Math.Max(1, scale)));
        AppWindow.MoveAndResize(new RectInt32(work.Left + (work.Width - width) / 2, work.Top + (work.Height - height) / 2, width, height));
        if (Microsoft.UI.Windowing.AppWindowTitleBar.IsCustomizationSupported())
        {
            var tb = AppWindow.TitleBar;
            tb.BackgroundColor = Color.FromArgb(255, 11, 14, 20);
            tb.InactiveBackgroundColor = Color.FromArgb(255, 11, 14, 20);
            tb.ButtonBackgroundColor = Color.FromArgb(255, 11, 14, 20);
            tb.ButtonInactiveBackgroundColor = Color.FromArgb(255, 11, 14, 20);
            tb.ForegroundColor = Colors.White;
            tb.ButtonForegroundColor = Colors.White;
        }

        BuildWatermarkText.Text = App.LocalBuilder.GetBuildWatermark();
        RepoPathBox.Text = App.LocalBuilder.DetectRepoPath();
        UpdateChannelCombo.SelectedIndex = (int)App.Updater.Channel;
        RefreshConsumerUpdaterUi();
        RefreshDiagnosticsUi();

        MatchAccentToggle.IsOn = App.Accent.MatchWindowsAccent;
        HideTaskbarToggle.IsOn = App.Taskbar.HideTaskbar;
        AltTabToggle.IsOn = App.AltTabHook.IsEnabled;
        ReplaceWinKeyToggle.IsOn = App.AltTabHook.ReplaceWinKeyWithSpotlight;
        StartupToggle.IsOn = App.SystemControl.GetLaunchOnStartup();
        NotchHotkeyCombo.SelectedIndex = (int)App.AltTabHook.NotchHotkeyPreset;
        SpotlightHotkeyCombo.SelectedIndex = (int)App.AltTabHook.SpotlightHotkeyPreset;
        Use24HourClockToggle.IsOn = App.Settings.Use24HourClock;
        UseCelsiusToggle.IsOn = App.Settings.UseCelsius;
        DockVisibilityCombo.SelectedIndex = (int)App.Dock.VisibilityMode;
        DockPreviewsToggle.IsOn = App.Settings.ShowDockWindowPreviews;
        WindowSnapHotkeysToggle.IsOn = App.Settings.EnableWindowSnapHotkeys;
        NotchVisibilityCombo.SelectedIndex = (int)App.Settings.NotchVisibilityMode;
        GlassPresetCombo.SelectedIndex = (int)App.Settings.ActivePresetId;
        DropTabStyleCombo.SelectedIndex = (int)App.Settings.DropTabStyle;
        PhoneTabStyleCombo.SelectedIndex = (int)App.Settings.PhoneTabStyle;
        SuppressToastsToggle.IsOn = App.Notifications.SuppressNativeToasts;
        ExcludeNotchFromCaptureToggle.IsOn = App.Settings.ExcludeNotchFromCapture;
        RadialRingToggle.IsOn = App.Settings.RadialRingEnabled;
        BrightnessEdgeSliderToggle.IsOn = App.Settings.BrightnessEdgeSliderEnabled;
        IzzyPetToggle.IsOn = App.Settings.IzzyPetEnabled;
        int dimmerPct = (int)Math.Round(App.FocusDimmer.Intensity * 100.0);
        FocusDimmerIntensitySlider.Value = Math.Clamp(dimmerPct, 20, 90);
        FocusDimmerIntensityLabel.Text = $"{(int)FocusDimmerIntensitySlider.Value}%";

        DownloadCatcherToggle.IsOn = App.RecentFileCatcher.IsEnabled;
        AutoDeleteScreenshotsToggle.IsOn = App.RecentFileCatcher.AutoDeleteUsedScreenshots;
        WakeAnchorToggle.IsOn = App.WakeAnchor.IsEnabled;
        AutoMuteUnplugToggle.IsOn = App.HeadphoneAutoMute.IsEnabled;
        CleanCopyToggle.IsOn = App.ClipboardHistory.CleanCopyUrlScrubEnabled;
        DictationEndpointBox.Text = App.Dictation.EndpointUrl;
        SyncKeepAwakeCombo();
        GamingModeToggle.IsOn = App.GamingMode.ManualOverride;
        CalendarIcsUrlsBox.Text = string.Join(Environment.NewLine, App.Calendar.FeedUrls);
        FanControlPathBox.Text = App.Telemetry.FanControlPath;
        FanControlApiUrlBox.Text = App.Telemetry.FanControlApiUrl;
        FanProfilesBox.Text = string.Join(", ", App.Telemetry.FanProfiles);
        FanControlStatusText.Text = App.Telemetry.IsFanControlDetected ? "Detected" : "Not detected";
        BlueBubblesUrlBox.Text = App.BlueBubbles.ServerUrl;
        BlueBubblesPasswordBox.Password = App.BlueBubbles.Password;
        BlueBubblesPollBox.Text = App.BlueBubbles.PollSeconds.ToString();
        BlueBubblesStatusText.Text = App.BlueBubbles.StatusMessage;
        ClipSyncEnabledToggle.IsOn = App.ClipboardSync.Enabled;
        ClipSyncPeerUrlBox.Text = App.ClipboardSync.PeerUrl;
        ClipSyncPortBox.Text = App.ClipboardSync.ListenPort.ToString();
        ClipSyncSecretBox.Password = App.ClipboardSync.SharedSecret;
        ClipSyncStatusText.Text = App.ClipboardSync.StatusMessage;
        SignalRgbPresetsBox.Text = string.Join(Environment.NewLine, App.SignalRgb.Presets.Select(p => $"{p.Name} | {p.Url}"));
        HydrateSignalRgbUdpUi();
        StreamingManualOverrideToggle.IsOn = App.StreamingMode.ManualOverride;
        SunshineStatusText.Text = App.StreamingMode.LastEvaluation.Reason;
        IPhoneLinkPathBox.Text = App.IPhoneLink.CustomPath;
        IPhoneLinkAutoMirrorToggle.IsOn = App.IPhoneLink.AutoClickStartMirroring;
        IPhoneLinkStatusText.Text = App.IPhoneLink.FindExecutable() is not null ? "Detected" : "Not found";
        LoadAdaptiveSettingsUi();
        LoadWave13IntegrationsUi();

        WallpaperToggle.IsOn=App.Settings.WallpaperTint;
        UpdateWallpaperHint();
        BuildAccentSwatches();
        BuildSetupRows();
        ApplyNekoStatus(App.NekoDrop.Current);
        ApplyWeatherStatus(App.Weather.Current);

        App.Accent.AccentChanged += OnAccentChanged;
        App.Taskbar.HideTaskbarChanged += OnHideTaskbarChanged;
        App.NekoDrop.SnapshotChanged += OnNekoDropChanged;
        App.Weather.WeatherChanged += OnWeatherChanged;
        App.Adaptive.StateChanged += OnAdaptiveSettingsStateChanged;
        App.ClipboardSync.StatusChanged += OnClipboardSyncStatusChanged;
        App.Settings.PresetChanged += OnSettingsPresetChanged;
        App.Settings.DisplayPreferencesChanged += OnSettingsDisplayChanged;
        App.Settings.NotchVisibilityModeChanged += OnNotchVisibilityChanged;
        App.Settings.TabStyleChanged += OnSettingsTabStyleChanged;
        App.KeepAwake.StateChanged += OnKeepAwakeStateChanged;
        App.Updater.StateChanged += OnUpdaterStateChanged;

        Closed += (_, _) =>
        {
            _setupClosed = true;
            _setupCancellation.Cancel();
            _setupCancellation.Dispose();
            _session?.Cancel();
            App.Accent.AccentChanged -= OnAccentChanged;
            App.Taskbar.HideTaskbarChanged -= OnHideTaskbarChanged;
            App.NekoDrop.SnapshotChanged -= OnNekoDropChanged;
            App.Weather.WeatherChanged -= OnWeatherChanged;
            App.Adaptive.StateChanged -= OnAdaptiveSettingsStateChanged;
            App.ClipboardSync.StatusChanged -= OnClipboardSyncStatusChanged;
            App.Settings.PresetChanged -= OnSettingsPresetChanged;
            App.Settings.DisplayPreferencesChanged -= OnSettingsDisplayChanged;
            App.Settings.NotchVisibilityModeChanged -= OnNotchVisibilityChanged;
            App.Settings.TabStyleChanged -= OnSettingsTabStyleChanged;
            App.KeepAwake.StateChanged -= OnKeepAwakeStateChanged;
            App.Updater.StateChanged -= OnUpdaterStateChanged;
        };

        RefreshRecoveryStatus();
        _initializing = false;
        try
        {
            using var key=Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Nectar\Hints");
            if(key?.GetValue("Tour") is not 1)WelcomeStrip.Visibility=Visibility.Visible;
        }
        catch{}
    }

    internal void ShowChecks()
    {
        SettingsSearchBox.Text="Performance & diagnostics";
        DispatcherQueue.TryEnqueue(()=>SessionButton.StartBringIntoView());
    }

    internal void ShowIntegration(string id)
    {
        SettingsSearchBox.Text = "App catalog";
        IntegrationCategoryCombo.SelectedIndex = 0;
        IntegrationEnabledOnlyCheck.IsChecked = false;
        IntegrationCatalogSearchBox.Text = IntegrationCatalog.FindById(id)?.DisplayName ?? "";
        DispatcherQueue.TryEnqueue(() =>
        {
            IntegrationCatalogSearchBox.Focus(FocusState.Programmatic);
            IntegrationCatalogSearchBox.StartBringIntoView();
        });
    }

    internal void ShowBlueBubbles()
    {
        FocusSetting(BlueBubblesUrlBox);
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
                App.Settings.SaveToDisk();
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
            RefreshRecoveryStatus();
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
        if (_setupClosed) return;
        UpdateTransferRow(snapshot);
        SettingsNekoStatusText.Text = snapshot.Connected
            ? $"Connected • {snapshot.Devices.Count} nearby device(s) ({snapshot.State})"
            : snapshot.StatusText;
    }

    private void ApplyWeatherStatus(WeatherSnapshot snapshot)
    {
        SettingsWeatherStatusText.Text = snapshot.IsLoaded
            ? $"{WeatherService.FormatTemp(snapshot.TempFahrenheit, App.Settings.UseCelsius)} • {snapshot.Condition} • {snapshot.Location}"
            : $"{snapshot.Condition} ({snapshot.Location})";
    }

    private void MatchAccentToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (_initializing || MatchAccentToggle is null) return;
        App.Accent.MatchWindowsAccent = MatchAccentToggle.IsOn;
        App.Settings.SaveToDisk();
        BuildAccentSwatches();
    }

    private void RefreshRecoveryStatus()
    {
        bool stopped = App.AltTabHook.InterceptionStopped;
        HideTaskbarToggle.IsEnabled = !stopped && App.Taskbar.RecoveryAvailable;
        RecoveryStatus.Text = stopped ? "Windows controls restored. Restart Nectar to use global shortcuts again."
            : !App.Taskbar.RecoveryAvailable ? "Taskbar stays visible. Check Ctrl+Alt+Shift+T for conflicts and keep Restore-Taskbar.exe beside Nectar."
            : !App.AltTabHook.HookInstalled ? "Global shortcuts unavailable. Restart Nectar to try again."
            : "Emergency shortcut ready. You can also run Restore-Taskbar.exe after closing Nectar.";
        if (!stopped) return;
        AltTabToggle.IsOn = ReplaceWinKeyToggle.IsOn = false;
        NotchHotkeyCombo.SelectedIndex = SpotlightHotkeyCombo.SelectedIndex = 3;
        AltTabToggle.IsEnabled = ReplaceWinKeyToggle.IsEnabled = NotchHotkeyCombo.IsEnabled =
            SpotlightHotkeyCombo.IsEnabled = WindowSnapHotkeysToggle.IsEnabled = false;
    }

    private void HideTaskbarToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (_initializing || HideTaskbarToggle is null) return;
        bool requested = HideTaskbarToggle.IsOn;
        App.Taskbar.HideTaskbar = requested;
        HideTaskbarToggle.IsOn = App.Taskbar.HideTaskbar;
        if (requested && !App.Taskbar.HideTaskbar)
            RecoveryStatus.Text = "The recovery helper could not start. Windows taskbar stays visible.";
        App.Settings.SaveToDisk();
    }

    private void AltTabToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (_initializing || AltTabToggle is null) return;
        App.AltTabHook.IsEnabled = AltTabToggle.IsOn;
        App.Settings.SaveToDisk();
    }

    private void DockVisibilityCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_initializing || DockVisibilityCombo is null) return;
        int idx = Math.Clamp(DockVisibilityCombo.SelectedIndex, 0, 2);
        App.Dock.VisibilityMode = (DockVisibilityMode)idx;
        App.Settings.SaveToDisk();
    }

    private void DockPreviewsToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (_initializing) return;
        App.Settings.ShowDockWindowPreviews = DockPreviewsToggle.IsOn;
        App.Settings.SaveToDisk();
    }

    private void WindowSnapHotkeysToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (_initializing) return;
        App.Settings.EnableWindowSnapHotkeys = WindowSnapHotkeysToggle.IsOn;
        App.Settings.SaveToDisk();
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

    private void NotchHotkeyCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_initializing || NotchHotkeyCombo.SelectedIndex < 0) return;
        App.AltTabHook.NotchHotkeyPreset = (NotchHotkeyPreset)NotchHotkeyCombo.SelectedIndex;
        App.Settings.SaveToDisk();
    }

    private void SpotlightHotkeyCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_initializing || SpotlightHotkeyCombo.SelectedIndex < 0) return;
        App.AltTabHook.SpotlightHotkeyPreset = (SpotlightHotkeyPreset)SpotlightHotkeyCombo.SelectedIndex;
        App.Settings.SaveToDisk();
    }

    private void Use24HourClockToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (_initializing || Use24HourClockToggle is null) return;
        App.Settings.Use24HourClock = Use24HourClockToggle.IsOn;
    }

    private void UseCelsiusToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (_initializing || UseCelsiusToggle is null) return;
        App.Settings.UseCelsius = UseCelsiusToggle.IsOn;
        ApplyWeatherStatus(App.Weather.Current);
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
        catch (Exception ex)
        {
            BuilderStatusText.Text = $"Update failed: {ex.Message}";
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
        if (GlassPresetCombo is null || GlassSample is null) return;
        int idx = GlassPresetCombo.SelectedIndex;
        if (idx is >= 0 and <= 2)
        {
            var spec = App.Settings.Preview((GlassPresetId)idx);
            GlassSample.Background = new SolidColorBrush(spec.TintColor);
            GlassSample.BorderBrush = new SolidColorBrush(spec.SpecularBorder);
            SampleText.Foreground = new SolidColorBrush(DisplayMotionHelper.ResolveEffectiveTheme(spec)==ElementTheme.Light ? Colors.Black : Colors.White);
            SampleText.Text=spec.DisplayName;
            ApplyGlassButton.IsEnabled = idx!=(int)App.Settings.ActivePresetId;
        }
    }

    private void Undo_Click(object sender,RoutedEventArgs e) => DesktopTools.Undo();

    private void ApplyGlass_Click(object sender,RoutedEventArgs e)
    {
        int index=GlassPresetCombo.SelectedIndex;
        if(index is <0 or >2)return;
        var before=App.Settings.ActivePresetId;
        var after=(GlassPresetId)index;
        if(before==after)return;
        App.Settings.SelectPreset(after);
        ApplyGlassButton.IsEnabled=false;
        ChangeHistory.Session.Add("glass style",()=>{
            if(App.Settings.ActivePresetId!=after)return false;
            App.Settings.SelectPreset(before);
            return true;
        });
    }

    private void DropTabStyleCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_initializing || DropTabStyleCombo is null || DropTabStyleCombo.SelectedIndex < 0) return;
        App.Settings.SetDropTabStyle((DropTabStyle)DropTabStyleCombo.SelectedIndex);
    }

    private void PhoneTabStyleCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_initializing || PhoneTabStyleCombo is null || PhoneTabStyleCombo.SelectedIndex < 0) return;
        App.Settings.SetPhoneTabStyle((PhoneTabStyle)PhoneTabStyleCombo.SelectedIndex);
    }

    private void SuppressToastsToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (_initializing || SuppressToastsToggle is null) return;
        App.Notifications.SetSuppressNativeToasts(SuppressToastsToggle.IsOn);
        App.Settings.SaveToDisk();
    }

    private void GamingModeToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (_initializing || GamingModeToggle is null) return;
        App.GamingMode.ManualOverride = GamingModeToggle.IsOn;
        App.Settings.SaveToDisk();
    }

    private void ApplyCalendarFeeds_Click(object sender, RoutedEventArgs e)
    {
        string raw = CalendarIcsUrlsBox.Text ?? string.Empty;
        var urls = raw.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        App.Calendar.SetFeedUrls(urls);
        App.Settings.SaveToDisk();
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
                DropTabStyleCombo.SelectedIndex = (int)App.Settings.DropTabStyle;
                PhoneTabStyleCombo.SelectedIndex = (int)App.Settings.PhoneTabStyle;
                MatchAccentToggle.IsOn = App.Accent.MatchWindowsAccent;
                HideTaskbarToggle.IsOn = App.Taskbar.HideTaskbar;
                AltTabToggle.IsOn = App.AltTabHook.IsEnabled;
                NotchHotkeyCombo.SelectedIndex = (int)App.AltTabHook.NotchHotkeyPreset;
                SpotlightHotkeyCombo.SelectedIndex = (int)App.AltTabHook.SpotlightHotkeyPreset;
                Use24HourClockToggle.IsOn = App.Settings.Use24HourClock;
                UseCelsiusToggle.IsOn = App.Settings.UseCelsius;
                DockVisibilityCombo.SelectedIndex = (int)App.Dock.VisibilityMode;
                DockPreviewsToggle.IsOn = App.Settings.ShowDockWindowPreviews;
                WindowSnapHotkeysToggle.IsOn = App.Settings.EnableWindowSnapHotkeys;
                NotchVisibilityCombo.SelectedIndex = (int)App.Settings.NotchVisibilityMode;
                SuppressToastsToggle.IsOn = App.Notifications.SuppressNativeToasts;
                ExcludeNotchFromCaptureToggle.IsOn = App.Settings.ExcludeNotchFromCapture;
                RadialRingToggle.IsOn = App.Settings.RadialRingEnabled;
                BrightnessEdgeSliderToggle.IsOn = App.Settings.BrightnessEdgeSliderEnabled;
                IzzyPetToggle.IsOn = App.Settings.IzzyPetEnabled;
                GamingModeToggle.IsOn = App.GamingMode.ManualOverride;
                CalendarIcsUrlsBox.Text = string.Join(Environment.NewLine, App.Calendar.FeedUrls);
                FanControlPathBox.Text = App.Telemetry.FanControlPath;
                FanControlApiUrlBox.Text = App.Telemetry.FanControlApiUrl;
                FanProfilesBox.Text = string.Join(", ", App.Telemetry.FanProfiles);
                FanControlStatusText.Text = App.Telemetry.IsFanControlDetected ? "Detected" : "Not detected";
                BlueBubblesUrlBox.Text = App.BlueBubbles.ServerUrl;
                BlueBubblesPasswordBox.Password = App.BlueBubbles.Password;
                BlueBubblesPollBox.Text = App.BlueBubbles.PollSeconds.ToString();
                BlueBubblesStatusText.Text = App.BlueBubbles.StatusMessage;
                ClipSyncEnabledToggle.IsOn = App.ClipboardSync.Enabled;
                ClipSyncPeerUrlBox.Text = App.ClipboardSync.PeerUrl;
                ClipSyncPortBox.Text = App.ClipboardSync.ListenPort.ToString();
                ClipSyncSecretBox.Password = App.ClipboardSync.SharedSecret;
                ClipSyncStatusText.Text = App.ClipboardSync.StatusMessage;
                ApplyWeatherStatus(App.Weather.Current);
                SignalRgbPresetsBox.Text = string.Join(Environment.NewLine, App.SignalRgb.Presets.Select(p => $"{p.Name} | {p.Url}"));
                IPhoneLinkPathBox.Text = App.IPhoneLink.CustomPath;
                IPhoneLinkAutoMirrorToggle.IsOn = App.IPhoneLink.AutoClickStartMirroring;
                IPhoneLinkStatusText.Text = App.IPhoneLink.FindExecutable() is not null ? "Detected" : "Not found";
                LoadAdaptiveSettingsUi();
                BuildAccentSwatches();
                _initializing = false;
            }
        }
        catch (Exception ex)
        {
            BackupStatusText.Text = $"Import failed: {ex.Message}";
        }
    }

    private void RootGrid_PreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == global::Windows.System.VirtualKey.F &&
            (Win32InteropHelper.GetAsyncKeyState(Win32InteropHelper.VK_CONTROL) & 0x8000) != 0)
        {
            SettingsSearchBox.Focus(FocusState.Keyboard);
            SettingsSearchBox.SelectAll();
            e.Handled = true;
        }
        if (e.Key == global::Windows.System.VirtualKey.Escape)
        {
            if (SectionPicker.IsDropDownOpen) return;
            if (SettingsSearchBox.Text.Length > 0) SettingsSearchBox.Text = "";
            else if (SectionPicker.SelectedIndex > 0) SectionPicker.SelectedIndex = 0;
            else Close();
            e.Handled = true;
        }
    }

    private void SaveFanControl_Click(object sender, RoutedEventArgs e)
    {
        App.Telemetry.FanControlPath = FanControlPathBox.Text ?? string.Empty;
        App.Telemetry.FanControlApiUrl = FanControlApiUrlBox.Text ?? string.Empty;
        var profiles = (FanProfilesBox.Text ?? string.Empty)
            .Split([',', ';'], StringSplitOptions.RemoveEmptyEntries);
        App.Telemetry.SetFanProfiles(profiles);
        FanProfilesBox.Text = string.Join(", ", App.Telemetry.FanProfiles);
        App.Settings.SaveToDisk();
        LoadAdaptiveSettingsUi();
        FanControlStatusText.Text = App.Telemetry.IsFanControlDetected
            ? $"Saved ({App.Telemetry.FanProfiles.Count} profile(s))"
            : "Saved (FanControl exe/API not detected)";
        UpdateSetupRows();
    }

    private void SyncKeepAwakeCombo()
    {
        KeepAwakeCombo.SelectedIndex = App.KeepAwake.ActiveDuration switch
        {
            KeepAwakeDuration.Indefinite => 1,
            KeepAwakeDuration.Minutes30 => 2,
            KeepAwakeDuration.Hours1 => 3,
            KeepAwakeDuration.Hours2 => 4,
            KeepAwakeDuration.Hours4 => 5,
            _ => 0
        };
    }

    private void KeepAwakeCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_initializing) return;
        KeepAwakeDuration dur = KeepAwakeCombo.SelectedIndex switch
        {
            1 => KeepAwakeDuration.Indefinite,
            2 => KeepAwakeDuration.Minutes30,
            3 => KeepAwakeDuration.Hours1,
            4 => KeepAwakeDuration.Hours2,
            5 => KeepAwakeDuration.Hours4,
            _ => KeepAwakeDuration.Off
        };
        if (dur == KeepAwakeDuration.Off) App.KeepAwake.Disable();
        else App.KeepAwake.Enable(dur);
    }

    private void OnKeepAwakeStateChanged(object? sender, EventArgs e)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            _initializing = true;
            SyncKeepAwakeCombo();
            _initializing = false;
        });
    }

    private void OnSettingsPresetChanged(object? sender, GlassPresetSpec spec)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            _initializing = true;
            WallpaperToggle.IsOn=App.Settings.WallpaperTint;
            UpdateWallpaperHint();
            GlassPresetCombo.SelectedIndex = (int)App.Settings.ActivePresetId;
            GlassPresetCombo_SelectionChanged(GlassPresetCombo,null!);
            _initializing = false;
        });
    }

    private void OnSettingsDisplayChanged(object? sender, EventArgs e)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            _initializing = true;
            Use24HourClockToggle.IsOn = App.Settings.Use24HourClock;
            UseCelsiusToggle.IsOn = App.Settings.UseCelsius;
            ExcludeNotchFromCaptureToggle.IsOn = App.Settings.ExcludeNotchFromCapture;
            RadialRingToggle.IsOn = App.Settings.RadialRingEnabled;
            BrightnessEdgeSliderToggle.IsOn = App.Settings.BrightnessEdgeSliderEnabled;
            IzzyPetToggle.IsOn = App.Settings.IzzyPetEnabled;
            _initializing = false;
        });
    }

    private void OnNotchVisibilityChanged(object? sender, NotchVisibilityMode mode)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            _initializing = true;
            NotchVisibilityCombo.SelectedIndex = (int)mode;
            _initializing = false;
        });
    }

    private void OnSettingsTabStyleChanged(object? sender, EventArgs e)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            _initializing = true;
            DropTabStyleCombo.SelectedIndex = (int)App.Settings.DropTabStyle;
            PhoneTabStyleCombo.SelectedIndex = (int)App.Settings.PhoneTabStyle;
            _initializing = false;
        });
    }

    private void ApplyBlueBubbles_Click(object sender, RoutedEventArgs e)
    {
        string url = (BlueBubblesUrlBox.Text ?? string.Empty).Trim();
        if (!string.IsNullOrEmpty(url) &&
            (!Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
             (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)))
        {
            BlueBubblesStatusText.Text = "Invalid URL (use http:// or https://)";
            return;
        }
        string pwd = BlueBubblesPasswordBox.Password ?? string.Empty;
        int pollSec = int.TryParse((BlueBubblesPollBox.Text ?? "0").Trim(), out int p) ? p : 0;
        App.BlueBubbles.Configure(url, pwd, pollSec);
        _serverRevision++;
        _reachability = _findMyResult = null;
        FindMyDiagStatusText.Text = "";
        UpdateSetupRows();
        BlueBubblesPollBox.Text = App.BlueBubbles.PollSeconds.ToString();
        App.Settings.SaveToDisk();
        BlueBubblesStatusText.Text = App.BlueBubbles.StatusMessage;
    }

    private void HydrateSignalRgbUdpUi()
    {
        var cfg = App.SignalRgb.UdpConfig;
        SignalRgbUdpEnabledToggle.IsOn = cfg.Enabled;
        SignalRgbUdpHostBox.Text = cfg.Host;
        SignalRgbUdpPortBox.Text = cfg.Port.ToString();
        SignalRgbUdpLedCountBox.Text = cfg.LedCount.ToString();
        SignalRgbIdleHexBox.Text = cfg.IdleColorHex;
        SignalRgbGamingHexBox.Text = cfg.GamingColorHex;
        SignalRgbStreamingHexBox.Text = cfg.StreamingColorHex;
        SignalRgbUdpKeepaliveToggle.IsOn = cfg.KeepaliveEnabled;
        SignalRgbStatusText.Text = App.SignalRgb.StatusMessage;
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

        int port = int.TryParse((SignalRgbUdpPortBox.Text ?? "").Trim(), out int p) ? p : SignalRgbService.DefaultUdpPort;
        int leds = int.TryParse((SignalRgbUdpLedCountBox.Text ?? "").Trim(), out int l) ? l : 60;
        var prev = App.SignalRgb.UdpConfig;
        App.SignalRgb.ConfigureUdp(prev with
        {
            Enabled = SignalRgbUdpEnabledToggle.IsOn,
            Host = (SignalRgbUdpHostBox.Text ?? "127.0.0.1").Trim(),
            Port = port,
            LedCount = leds,
            IdleColorHex = string.IsNullOrWhiteSpace(SignalRgbIdleHexBox.Text) ? "#E5E7EB" : SignalRgbIdleHexBox.Text.Trim(),
            GamingColorHex = string.IsNullOrWhiteSpace(SignalRgbGamingHexBox.Text) ? "#38BDF8" : SignalRgbGamingHexBox.Text.Trim(),
            StreamingColorHex = string.IsNullOrWhiteSpace(SignalRgbStreamingHexBox.Text) ? "#818CF8" : SignalRgbStreamingHexBox.Text.Trim(),
            KeepaliveEnabled = SignalRgbUdpKeepaliveToggle.IsOn
        });
        App.Settings.SaveToDisk();
        LoadAdaptiveSettingsUi();
        UpdateSetupRows();
        SignalRgbStatusText.Text = $"Saved · {App.SignalRgb.StatusMessage} ({App.SignalRgb.Presets.Count} preset(s))";
    }

    private void TestSignalRgbUdp_Click(object sender, RoutedEventArgs e)
    {
        SaveSignalRgb_Click(sender, e);
        var (_, msg) = App.SignalRgb.SendTestUdpPacket();
        SignalRgbStatusText.Text = msg;
    }

    private void OpenFindMy_Click(object sender, RoutedEventArgs e) =>
        (Application.Current as App)?.OpenFindMy();

    private async void TestFindMy_Click(object sender, RoutedEventArgs e)
    {
        if (!App.BlueBubbles.IsConfigured) { ShowBlueBubbles(); return; }
        int revision = _serverRevision;
        FindMyTest.IsEnabled = false;
        FindMyDiagStatusText.Text = "Checking Find My on your Mac…";
        try
        {
            var res = await App.FindMy.FetchDevicesAsync(_setupCancellation.Token);
            if (_setupClosed || revision != _serverRevision) return;
            _findMyResult = res.Ok
                ? res.Capability.State == FindMyResponseState.Empty ? "Connected · no devices returned" : "Connected · open the map to view devices"
                : res.Capability.Headline;
            FindMyDiagStatusText.Text = res.Ok ? _findMyResult : $"{_findMyResult} · {res.Capability.Guidance}";
            UpdateSetupRows();
        }
        finally { if (!_setupClosed) FindMyTest.IsEnabled = true; }
    }

    private void StreamingManualOverrideToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (_initializing) return;
        App.StreamingMode.SetManualOverride(StreamingManualOverrideToggle.IsOn);
        App.Settings.SaveToDisk();
        SunshineStatusText.Text = App.StreamingMode.IsActive
            ? "Streaming Mode active (manual override)"
            : App.StreamingMode.LastEvaluation.Reason;
    }

    private void CheckSunshineSession_Click(object sender, RoutedEventArgs e)
    {
        App.StreamingMode.RefreshNow();
        var eval = App.StreamingMode.LastEvaluation;
        SunshineStatusText.Text = $"{eval.Reason} (RTSP {App.StreamingMode.RtspPort}, Override: {(App.StreamingMode.ManualOverride ? "On" : "Off")})";
    }

    private void CopySunshinePrepSnippet_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var dp = new global::Windows.ApplicationModel.DataTransfer.DataPackage();
            dp.SetText(StreamingModeService.GetOptionalPrepCommandSnippet());
            global::Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(dp);
            SunshineStatusText.Text = "Copied optional global_prep_cmd JSON snippet to clipboard (never auto-modifies sunshine.conf).";
        }
        catch (Exception ex)
        {
            SunshineStatusText.Text = $"Copy failed: {ex.Message}";
        }
    }

    private void ResetUnits_Click(object sender,RoutedEventArgs e){Use24HourClockToggle.IsOn=false;UseCelsiusToggle.IsOn=false;}
    private void ResetGlass_Click(object sender,RoutedEventArgs e)
    {
        WallpaperToggle.IsOn=false;
        GlassPresetCombo.SelectedIndex=(int)GlassPresetId.FrostedGlass;
        ApplyGlass_Click(sender,e);
    }
    private void Wallpaper_Toggled(object sender,RoutedEventArgs e)
    {
        if(!_initializing)App.Settings.SetWallpaperTint(WallpaperToggle.IsOn);
    }
    private void Resample_Click(object sender,RoutedEventArgs e)
    {
        if(WallpaperToggle.IsOn)App.Settings.SetWallpaperTint(true,false);
        else WallpaperHint.Text="Turn on tint first.";
    }
    private void UpdateWallpaperHint()=>WallpaperHint.Text=!App.Settings.WallpaperTint?"Uses a local image only":App.Settings.HasWallpaperSample?"Tint applied":"No local wallpaper available";
    private void Skip_Click(object sender,RoutedEventArgs e)
    {
        WelcomeStrip.Visibility=Visibility.Collapsed;
        try{using var key=Microsoft.Win32.Registry.CurrentUser.CreateSubKey(@"Software\Nectar\Hints");key.SetValue("Tour",1);}catch{}
    }
    private void Tour_Click(object sender,RoutedEventArgs e){Skip_Click(sender,e);DesktopTools.Open("Welcome");}
    private void Gestures_Click(object sender,RoutedEventArgs e)=>DesktopTools.Open("Keys");

    private void Explore_Click(object sender, RoutedEventArgs e) =>
        ((App)Application.Current).ShowSpotlight("? ");

    private void SettingsSearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (SectionPicker is null || SettingsCardsPanel is null) return;
        FilterSettings();
    }

    private void SectionPicker_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (SettingsCardsPanel is null) return;
        if (SectionPicker.SelectedIndex > 0) SettingsSearchBox.Text = "";
        FilterSettings();
    }

    private void FilterSettings()
    {
        var terms = SettingsSearchBox.Text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        // Programmatic searches can run before the deferred TextChanged event.
        if (terms.Length > 0 && SectionPicker.SelectedIndex > 0)
        {
            SectionPicker.SelectedIndex = 0;
            // SelectionChanged may run synchronously or be posted by XAML.
        }
        int index = 0, visible = 0;
        foreach (var card in SettingsCardsPanel.Children.OfType<Border>())
        {
            index++;
            bool match = SectionPicker.SelectedIndex <= 0 || SectionPicker.SelectedIndex == index;
            if (match && terms.Length > 0)
            {
                var labels = card == SetupCard ? "Integration setup checklist connect devices" : string.Join(" ", Labels(card));
                match = terms.All(term => labels.Contains(term, StringComparison.OrdinalIgnoreCase));
            }
            card.Visibility = match ? Visibility.Visible : Visibility.Collapsed;
            if (match) visible++;
        }
        bool hasGestures = false;
        foreach (var link in GestureResults.Children.OfType<Button>())
        {
            bool match = SectionPicker.SelectedIndex <= 0 && link.Tag is int id &&
                         EverydayRules.MatchesGesture(id, terms);
            link.Visibility = match ? Visibility.Visible : Visibility.Collapsed;
            hasGestures |= match;
        }
        GestureResults.Visibility = hasGestures ? Visibility.Visible : Visibility.Collapsed;
        NothingFound.Visibility = visible == 0 && !hasGestures ? Visibility.Visible : Visibility.Collapsed;
        if (SettingsScroll.IsLoaded)
        {
            SettingsScroll.ChangeView(null,0,null,true);
            if(terms.Length==0 && !App.GamingMode.IsActive)
            {
                var visual=Microsoft.UI.Xaml.Hosting.ElementCompositionPreview.GetElementVisual(SettingsCardsPanel);
                visual.StopAnimation("Opacity");
                visual.Opacity=.7f;
                DisplayMotionHelper.AnimateElementOpacity(SettingsCardsPanel,1,TimeSpan.FromMilliseconds(125));
            }
        }
    }

    // Walk declared controls even when their templates haven't loaded. Never search editable values.
    private static IEnumerable<string> Labels(UIElement root)
    {
        object? label = root switch
        {
            TextBlock text => text.Text,
            ToggleSwitch toggle => toggle.Header,
            TextBox box => box.Header,
            PasswordBox secret => secret.Header,
            ComboBox combo => combo.Header,
            ContentControl button => button.Content,
            _ => null
        };
        if (label is string value && !string.IsNullOrWhiteSpace(value)) yield return value;
        if (root is Panel panel)
        {
            foreach (var child in panel.Children)
                foreach (var item in Labels(child)) yield return item;
        }
        else if (root is Border border && border.Child is UIElement inner)
        {
            foreach (var item in Labels(inner)) yield return item;
        }
        else if (root is ScrollViewer scroll && scroll.Content is UIElement content)
        {
            foreach (var item in Labels(content)) yield return item;
        }
    }

    private void SaveIPhoneLink_Click(object sender, RoutedEventArgs e)
    {
        App.IPhoneLink.CustomPath = (IPhoneLinkPathBox.Text ?? string.Empty).Trim();
        App.IPhoneLink.AutoClickStartMirroring = IPhoneLinkAutoMirrorToggle.IsOn;
        App.Settings.SaveToDisk();
        string? exe = App.IPhoneLink.FindExecutable();
        IPhoneLinkStatusText.Text = exe is not null
            ? "Saved (detected)"
            : "Saved (iPhone Link.exe not found)";
    }

    private void OnAdaptiveSettingsStateChanged(object? sender, EventArgs e)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            AdaptiveSampleSummaryText.Text = $"{App.Adaptive.TotalSamples} samples";
        });
    }

    private void LoadAdaptiveSettingsUi()
    {
        AdaptiveEnabledToggle.IsOn = App.Adaptive.Enabled;
        AdaptiveAutoRgbToggle.IsOn = App.Adaptive.AutoApplyEnabled;
        AdaptiveAutoFanToggle.IsOn = App.Adaptive.AutoApplyFanControl;
        AdaptiveCooldownBox.Text = App.Adaptive.CooldownSeconds.ToString();
        AdaptiveSampleSummaryText.Text = $"{App.Adaptive.TotalSamples} samples";

        AdaptiveMappingsPanel.Children.Clear();
        _adaptiveMappingControls.Clear();

        var fanOptions = new List<string> { "(None)" };
        fanOptions.AddRange(App.Telemetry.FanProfiles);

        var rgbOptions = new List<string> { "(None)" };
        rgbOptions.AddRange(App.SignalRgb.Presets.Select(p => p.Name));

        foreach (AdaptiveActivity act in Enum.GetValues<AdaptiveActivity>())
        {
            var mapping = App.Adaptive.GetMapping(act);
            var row = new Grid { ColumnSpacing = 8 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(110) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            var label = new TextBlock
            {
                Text = act.ToString(),
                FontSize = 12,
                Foreground = new SolidColorBrush(Color.FromArgb(255, 220, 227, 238)),
                VerticalAlignment = VerticalAlignment.Center
            };
            Grid.SetColumn(label, 0);

            var fanCombo = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch };
            foreach (var opt in fanOptions) fanCombo.Items.Add(opt);
            if (!string.IsNullOrWhiteSpace(mapping.FanProfile) && !fanOptions.Contains(mapping.FanProfile, StringComparer.OrdinalIgnoreCase))
            {
                fanCombo.Items.Add(mapping.FanProfile);
            }
            fanCombo.SelectedIndex = string.IsNullOrWhiteSpace(mapping.FanProfile)
                ? 0
                : Math.Max(0, fanCombo.Items.IndexOf(fanCombo.Items.Cast<string>().FirstOrDefault(x => string.Equals(x, mapping.FanProfile, StringComparison.OrdinalIgnoreCase)) ?? "(None)"));
            Grid.SetColumn(fanCombo, 1);

            var rgbCombo = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch };
            foreach (var opt in rgbOptions) rgbCombo.Items.Add(opt);
            if (!string.IsNullOrWhiteSpace(mapping.SignalRgbPresetName) && !rgbOptions.Contains(mapping.SignalRgbPresetName, StringComparer.OrdinalIgnoreCase))
            {
                rgbCombo.Items.Add(mapping.SignalRgbPresetName);
            }
            rgbCombo.SelectedIndex = string.IsNullOrWhiteSpace(mapping.SignalRgbPresetName)
                ? 0
                : Math.Max(0, rgbCombo.Items.IndexOf(rgbCombo.Items.Cast<string>().FirstOrDefault(x => string.Equals(x, mapping.SignalRgbPresetName, StringComparison.OrdinalIgnoreCase)) ?? "(None)"));
            Grid.SetColumn(rgbCombo, 2);

            row.Children.Add(label);
            row.Children.Add(fanCombo);
            row.Children.Add(rgbCombo);
            AdaptiveMappingsPanel.Children.Add(row);
            _adaptiveMappingControls[act] = (fanCombo, rgbCombo);
        }
    }

    private void SaveAdaptive_Click(object sender, RoutedEventArgs e)
    {
        App.Adaptive.Enabled = AdaptiveEnabledToggle.IsOn;
        App.Adaptive.AutoApplyEnabled = AdaptiveAutoRgbToggle.IsOn;
        App.Adaptive.AutoApplyFanControl = AdaptiveAutoFanToggle.IsOn;
        if (int.TryParse((AdaptiveCooldownBox.Text ?? "90").Trim(), out int cd))
        {
            App.Adaptive.CooldownSeconds = cd;
        }

        foreach (var kv in _adaptiveMappingControls)
        {
            string fan = kv.Value.FanCombo.SelectedItem as string ?? "(None)";
            string rgb = kv.Value.RgbCombo.SelectedItem as string ?? "(None)";
            App.Adaptive.SetMapping(
                kv.Key,
                fan == "(None)" ? string.Empty : fan,
                rgb == "(None)" ? string.Empty : rgb);
        }

        App.Adaptive.SaveConfiguration();
        App.Settings.SaveToDisk();
        AdaptiveSettingsStatusText.Text = $"Saved ({App.Adaptive.TotalSamples} samples)";
    }

    private void ResetAdaptiveModel_Click(object sender, RoutedEventArgs e)
    {
        App.Adaptive.ResetModel();
        AdaptiveSampleSummaryText.Text = "0 samples";
        AdaptiveSettingsStatusText.Text = "Learned model reset";
    }

    private void OnClipboardSyncStatusChanged(object? sender, EventArgs e)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            ClipSyncStatusText.Text = App.ClipboardSync.StatusMessage;
        });
    }

    private void ExcludeNotchFromCaptureToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (_initializing) return;
        App.Settings.ExcludeNotchFromCapture = ExcludeNotchFromCaptureToggle.IsOn;
    }

    private void RadialRingToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (_initializing) return;
        App.Settings.RadialRingEnabled = RadialRingToggle.IsOn;
        (Application.Current as App)?.SyncRadialRingEnabled();
    }

    private void BrightnessEdgeSliderToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (_initializing) return;
        App.Settings.BrightnessEdgeSliderEnabled = BrightnessEdgeSliderToggle.IsOn;
        (Application.Current as App)?.SyncBrightnessEdgeSliderEnabled();
    }

    private void IzzyPetToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (_initializing) return;
        App.Settings.IzzyPetEnabled = IzzyPetToggle.IsOn;
        (Application.Current as App)?.SyncIzzyPetVisibility();
    }

    private void FocusDimmerIntensitySlider_ValueChanged(object sender, Microsoft.UI.Xaml.Controls.Primitives.RangeBaseValueChangedEventArgs e)
    {
        if (FocusDimmerIntensityLabel is not null)
        {
            FocusDimmerIntensityLabel.Text = $"{(int)Math.Round(e.NewValue)}%";
        }
        if (_initializing) return;
        App.FocusDimmer.SetIntensity(e.NewValue / 100.0);
        App.Settings.SaveToDisk();
    }

    internal void RefreshRingToggle() => RadialRingToggle.IsOn = App.Settings.RadialRingEnabled;

    private void DownloadCatcherToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (_initializing) return;
        App.RecentFileCatcher.IsEnabled = DownloadCatcherToggle.IsOn;
        App.Settings.SaveToDisk();
    }

    private void AutoDeleteScreenshotsToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (_initializing) return;
        App.RecentFileCatcher.AutoDeleteUsedScreenshots = AutoDeleteScreenshotsToggle.IsOn;
        App.Settings.SaveToDisk();
    }

    private void WakeAnchorToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (_initializing) return;
        App.WakeAnchor.IsEnabled = WakeAnchorToggle.IsOn;
        App.Settings.SaveToDisk();
    }

    private void AutoMuteUnplugToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (_initializing) return;
        App.HeadphoneAutoMute.IsEnabled = AutoMuteUnplugToggle.IsOn;
        App.Settings.SaveToDisk();
    }

    private void CleanCopyToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (_initializing) return;
        App.ClipboardHistory.CleanCopyUrlScrubEnabled = CleanCopyToggle.IsOn;
        App.Settings.SaveToDisk();
    }

    private void ApplyDictationEndpoint_Click(object sender, RoutedEventArgs e)
    {
        string raw = DictationEndpointBox.Text?.Trim() ?? string.Empty;
        if (DictationAudioMath.TryNormalizeLocalEndpoint(raw, out string normalized))
        {
            App.Dictation.EndpointUrl = normalized;
            DictationEndpointBox.Text = normalized;
            DictationEndpointStatusText.Text = "Saved loopback Whisper endpoint.";
            App.Settings.SaveToDisk();
        }
        else
        {
            DictationEndpointStatusText.Text = "Blocked: endpoint must be http://127.0.0.1, localhost, or ::1.";
        }
    }

    private void GenerateClipSyncSecret_Click(object sender, RoutedEventArgs e)
    {
        string secret = ClipboardSyncProtocol.GenerateSharedSecret();
        ClipSyncSecretBox.Password = secret;
        try
        {
            var pkg = new global::Windows.ApplicationModel.DataTransfer.DataPackage();
            pkg.SetText(secret);
            // Prevent the generated secret from leaking into Clipboard History or active Clipboard Sync
            pkg.SetData("ExcludeClipboardContentFromMonitorProcessing", 1);
            pkg.SetData("CanIncludeInClipboardHistory", 0);
            global::Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(pkg);
            ClipSyncStatusText.Text = "Secret generated & copied privately (paste into Mac LaunchAgent)";
        }
        catch
        {
            ClipSyncStatusText.Text = "Secret generated";
        }
    }

    private void SaveClipSync_Click(object sender, RoutedEventArgs e)
    {
        if (!int.TryParse(ClipSyncPortBox.Text?.Trim(), out int port) || port is < 1024 or > 65535)
        {
            ClipSyncStatusText.Text = "Port must be between 1024 and 65535";
            return;
        }
        App.ClipboardSync.Configure(
            ClipSyncEnabledToggle.IsOn,
            ClipSyncPeerUrlBox.Text,
            port,
            ClipSyncSecretBox.Password,
            persistSecret: true);
        ClipSyncPortBox.Text = App.ClipboardSync.ListenPort.ToString();
        App.Settings.SaveToDisk();
        ClipSyncStatusText.Text = App.ClipboardSync.StatusMessage;
    }

    private async void TestClipSync_Click(object sender, RoutedEventArgs e)
    {
        ClipSyncStatusText.Text = "Testing connection...";
        var (_, msg) = await App.ClipboardSync.TestConnectionAsync();
        ClipSyncStatusText.Text = msg;
    }

    private void LoadWave13IntegrationsUi()
    {
        MediaBlockedAppsBox.Text = string.Join(", ", App.Media.BlockedApps);
        MediaBlockedStatusText.Text = App.Media.BlockedApps.Count == 0 ? "None ignored" : $"{App.Media.BlockedApps.Count} ignored";
        PlayniteLibraryPathBox.Text = App.Settings.PlayniteLibraryPath;
        PlayniteStatusText.Text = PlayniteService.IsDetected(App.Settings.PlayniteLibraryPath) ? "Library detected" : "Not detected";
        AdGuardUrlBox.Text = App.Settings.AdGuardHomeUrl;
        AdGuardUserBox.Text = App.Settings.AdGuardHomeUsername;
        AdGuardPassBox.Password = SettingsService.LoadAdGuardPassword();
        AdGuardStatusText.Text = string.IsNullOrWhiteSpace(App.Settings.AdGuardHomeUrl) ? "Dormant until URL set" : "Configured (on-demand)";
        SunshineUrlBox.Text = App.Settings.SunshineUrl;
        SunshineRtspPortBox.Text = App.StreamingMode.RtspPort.ToString();
        SunshineDebounceBox.Text = App.StreamingMode.DisconnectDebouncePolls.ToString();
        SunshineLogPathBox.Text = App.StreamingMode.SunshineLogPath;
        SunshineUseFlagToggle.IsOn = App.StreamingMode.UseSessionFlag;
        SunshineStatusText.Text = AppIntegrationService.NormalizeSunshineUrl(App.Settings.SunshineUrl);
        DiscordQuickLinksBox.Text = string.Join(Environment.NewLine, App.Settings.DiscordQuickLinks);
        DiscordLinksStatusText.Text = $"{AppIntegrationService.ParseDiscordQuickLinks(App.Settings.DiscordQuickLinks).Count} channel(s)";
        RenderIntegrationsHealth();
        RenderIntegrationCatalog();
    }

    private void RenderIntegrationsHealth()
    {
        IntegrationsHealthPanel.Children.Clear();
        foreach (var item in AppIntegrationService.DetectInstalledIntegrations(App.Settings.PlayniteLibraryPath, App.Settings.AdGuardHomeUrl, App.Settings.SunshineUrl))
        {
            var row = new Grid { ColumnSpacing = 10 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var nameBlock = new TextBlock
            {
                Text = $"{item.Name}  ({item.Prefix})",
                FontSize = 12.5,
                Foreground = new SolidColorBrush(Color.FromArgb(235, 238, 241, 246)),
                VerticalAlignment = VerticalAlignment.Center
            };
            Grid.SetColumn(nameBlock, 0);

            var detailBlock = new TextBlock
            {
                Text = item.Detail,
                FontSize = 11.5,
                Foreground = new SolidColorBrush(item.Detected
                    ? Color.FromArgb(255, 134, 239, 172)
                    : Color.FromArgb(165, 148, 163, 184)),
                VerticalAlignment = VerticalAlignment.Center
            };
            Grid.SetColumn(detailBlock, 1);

            row.Children.Add(nameBlock);
            row.Children.Add(detailBlock);
            IntegrationsHealthPanel.Children.Add(row);
        }
    }

    private void RefreshIntegrationsHealth_Click(object sender, RoutedEventArgs e)
    {
        RenderIntegrationsHealth();
    }

    private void SaveMediaBlockedApps_Click(object sender, RoutedEventArgs e)
    {
        var items = (MediaBlockedAppsBox.Text ?? string.Empty)
            .Split([',', ';', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
            .Select(x => x.Trim())
            .Where(x => x.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        App.Media.SetBlockedApps(items);
        App.Settings.SaveToDisk();
        MediaBlockedAppsBox.Text = string.Join(", ", App.Media.BlockedApps);
        MediaBlockedStatusText.Text = items.Count == 0 ? "Saved (none ignored)" : $"Saved ({items.Count} ignored)";
    }

    private void ClearMediaBlockedApps_Click(object sender, RoutedEventArgs e)
    {
        App.Media.SetBlockedApps([]);
        App.Settings.SaveToDisk();
        MediaBlockedAppsBox.Text = string.Empty;
        MediaBlockedStatusText.Text = "Cleared all ignored apps";
    }

    private void SavePlaynite_Click(object sender, RoutedEventArgs e)
    {
        App.Settings.PlayniteLibraryPath = (PlayniteLibraryPathBox.Text ?? string.Empty).Trim();
        App.Settings.SaveToDisk();
        PlayniteStatusText.Text = PlayniteService.IsDetected(App.Settings.PlayniteLibraryPath) ? "Saved · Playnite ready" : "Saved · library not found";
        RenderIntegrationsHealth();
    }

    private void SaveAdGuard_Click(object sender, RoutedEventArgs e)
    {
        App.Settings.AdGuardHomeUrl = AdGuardHomeService.NormalizeBaseUrl(AdGuardUrlBox.Text);
        App.Settings.AdGuardHomeUsername = (AdGuardUserBox.Text ?? string.Empty).Trim();
        SettingsService.SaveAdGuardPassword(AdGuardPassBox.Password);
        App.Settings.SaveToDisk();
        AdGuardUrlBox.Text = App.Settings.AdGuardHomeUrl;
        AdGuardStatusText.Text = string.IsNullOrEmpty(App.Settings.AdGuardHomeUrl) ? "Cleared AdGuard config" : "Saved (DPAPI-encrypted)";
        RenderIntegrationsHealth();
    }

    private async void TestAdGuard_Click(object sender, RoutedEventArgs e)
    {
        AdGuardStatusText.Text = "Checking AdGuard Home...";
        var (_, _, msg) = await AdGuardHomeService.GetStatusAsync(AdGuardUrlBox.Text, AdGuardUserBox.Text, AdGuardPassBox.Password);
        AdGuardStatusText.Text = msg;
    }

    private async void PauseAdGuard5m_Click(object sender, RoutedEventArgs e)
    {
        AdGuardStatusText.Text = "Pausing AdGuard for 5 minutes...";
        var (_, msg) = await AdGuardHomeService.SetProtectionAsync(AdGuardUrlBox.Text, AdGuardUserBox.Text, AdGuardPassBox.Password, enabled: false, pauseMinutes: 5);
        AdGuardStatusText.Text = msg;
    }

    private async void ResumeAdGuard_Click(object sender, RoutedEventArgs e)
    {
        AdGuardStatusText.Text = "Re-enabling AdGuard protection...";
        var (_, msg) = await AdGuardHomeService.SetProtectionAsync(AdGuardUrlBox.Text, AdGuardUserBox.Text, AdGuardPassBox.Password, enabled: true);
        AdGuardStatusText.Text = msg;
    }

    private void SaveSunshine_Click(object sender, RoutedEventArgs e)
    {
        App.Settings.SunshineUrl = (SunshineUrlBox.Text ?? string.Empty).Trim();
        if (int.TryParse((SunshineRtspPortBox.Text ?? string.Empty).Trim(), out int port) && port is >= 1 and <= 65535)
        {
            App.StreamingMode.RtspPort = port;
        }
        if (int.TryParse((SunshineDebounceBox.Text ?? string.Empty).Trim(), out int deb) && deb is >= 1 and <= 10)
        {
            App.StreamingMode.DisconnectDebouncePolls = deb;
        }
        App.StreamingMode.SunshineLogPath = (SunshineLogPathBox.Text ?? string.Empty).Trim();
        App.StreamingMode.UseSessionFlag = SunshineUseFlagToggle.IsOn;
        App.Settings.SaveToDisk();
        SunshineStatusText.Text = $"Saved · RTSP {App.StreamingMode.RtspPort}, debounce {App.StreamingMode.DisconnectDebouncePolls}, {AppIntegrationService.NormalizeSunshineUrl(App.Settings.SunshineUrl)}";
        RenderIntegrationsHealth();
    }

    private void SaveDiscordLinks_Click(object sender, RoutedEventArgs e)
    {
        var lines = (DiscordQuickLinksBox.Text ?? string.Empty)
            .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
            .Select(x => x.Trim())
            .Where(x => x.Length > 0)
            .ToList();
        App.Settings.DiscordQuickLinks = lines;
        App.Settings.SaveToDisk();
        int parsed = AppIntegrationService.ParseDiscordQuickLinks(lines).Count;
        DiscordLinksStatusText.Text = $"Saved {parsed} Discord channel link(s)";
    }

    private void OpenScriptsFolder_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Directory.CreateDirectory(ScriptAndSnippetService.ScriptsDirectory);
            using var _ = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(ScriptAndSnippetService.ScriptsDirectory) { UseShellExecute = true });
            PowerToolsStatusText.Text = $"Opened {ScriptAndSnippetService.ScriptsDirectory}";
        }
        catch (Exception ex)
        {
            PowerToolsStatusText.Text = $"Could not open Scripts folder: {ex.Message}";
        }
    }

    private void OpenSnippetsFile_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            _ = App.ScriptsAndSnippets.GetSnippetsAndQuicklinks();
            using var proc = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(ScriptAndSnippetService.SnippetsFilePath) { UseShellExecute = true });
            PowerToolsStatusText.Text = $"Opened {ScriptAndSnippetService.SnippetsFilePath}";
        }
        catch (Exception ex)
        {
            PowerToolsStatusText.Text = $"Could not open Snippets file: {ex.Message}";
        }
    }

    private void CopyAgentHookSnippet_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var pkg = new global::Windows.ApplicationModel.DataTransfer.DataPackage();
            pkg.SetText(AppIntegrationService.BuildAgentHookSnippet());
            global::Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(pkg);
            PowerToolsStatusText.Text = "Copied Claude Code Stop hook JSON to clipboard (paste into ~/.claude/settings.json).";
        }
        catch (Exception ex)
        {
            PowerToolsStatusText.Text = $"Clipboard copy failed: {ex.Message}";
        }
    }

    // === WAVE 18: CONSUMER UPDATER & PERFORMANCE INSPECTOR ===
    private void OnUpdaterStateChanged(object? sender, EventArgs e)
    {
        DispatcherQueue.TryEnqueue(RefreshConsumerUpdaterUi);
    }

    private void RefreshConsumerUpdaterUi()
    {
        ConsumerUpdateStatusText.Text = App.Updater.StatusMessage;
        var avail = App.Updater.AvailableUpdate;
        ConsumerDownloadUpdateBtn.IsEnabled = avail is not null;
        ConsumerInstallUpdateBtn.IsEnabled = !string.IsNullOrWhiteSpace(App.Updater.DownloadedFilePath);
        ConsumerReleaseNotesBox.Text = avail is not null
            ? $"{avail.TagName}{(avail.IsPrerelease ? " (Prerelease)" : "")}\n{avail.ReleaseNotes}"
            : string.Empty;
    }

    private void ReplaceWinKeyToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (_initializing) return;
        App.AltTabHook.ReplaceWinKeyWithSpotlight = ReplaceWinKeyToggle.IsOn;
        App.Settings.SaveToDisk();
    }

    private void UpdateChannelCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_initializing) return;
        App.Updater.Channel = UpdateChannelCombo.SelectedIndex == 1 ? UpdateChannel.Prerelease : UpdateChannel.Stable;
        App.Settings.SaveToDisk();
        RefreshConsumerUpdaterUi();
    }

    private async void ConsumerCheckUpdate_Click(object sender, RoutedEventArgs e)
    {
        ConsumerCheckUpdateBtn.IsEnabled = false;
        try
        {
            await App.Updater.CheckForUpdatesAsync(userInitiated: true);
            RefreshConsumerUpdaterUi();
        }
        finally
        {
            ConsumerCheckUpdateBtn.IsEnabled = true;
        }
    }

    private async void ConsumerDownloadUpdate_Click(object sender, RoutedEventArgs e)
    {
        ConsumerDownloadUpdateBtn.IsEnabled = false;
        try
        {
            var (_, msg) = await App.Updater.DownloadAvailableUpdateAsync();
            ConsumerUpdateStatusText.Text = msg;
            RefreshConsumerUpdaterUi();
        }
        finally
        {
            ConsumerDownloadUpdateBtn.IsEnabled = App.Updater.AvailableUpdate is not null;
        }
    }

    private async void ConsumerInstallUpdate_Click(object sender, RoutedEventArgs e)
    {
        ConsumerInstallUpdateBtn.IsEnabled = ConsumerCheckUpdateBtn.IsEnabled = ConsumerDownloadUpdateBtn.IsEnabled = false;
        ConsumerUpdateStatusText.Text = "Checking the package and recovery helper…";
        var (ok, msg) = await Task.Run(App.Updater.InstallDownloadedUpdateAndRestart);
        ConsumerCheckUpdateBtn.IsEnabled = true;
        RefreshConsumerUpdaterUi();
        ConsumerUpdateStatusText.Text = msg;
        if (ok)
        {
            Application.Current.Exit();
        }
    }

    private void RefreshDiagnosticsUi()
    {
        var s = App.Diagnostics.CaptureSnapshot();
        string cpuDisplay = s.CpuSampleReady ? $"{s.CpuPercent:0.##}%" : "Sampling... (click Refresh)";
        DiagnosticsMetricsText.Text =
            $"CPU: {cpuDisplay}  |  Working Set: {s.WorkingSetMb:0.#} MB (Private: {s.PrivateMemoryMb:0.#} MB, Managed: {s.ManagedHeapMb:0.#} MB)\n" +
            $"Handles: {s.HandleCount}  |  Threads: {s.ThreadCount}  |  Uptime: {s.Uptime:hh\\:mm\\:ss}  |  Gaming Mode: {(s.GamingModeActive ? "Active" : "Off")}\n" +
            $"BlueBubbles: {s.BlueBubblesStatus} (Unread: {s.BlueBubblesUnreadCount})\n" +
            $"Clipboard Sync: {s.ClipboardSyncStatus}  |  NekoDrop: {s.NekoDropStatus}  |  Weather: {s.WeatherStatus}";
    }

    private void RefreshDiagnostics_Click(object sender, RoutedEventArgs e) => RefreshDiagnosticsUi();

    private void ReconnectServices_Click(object sender, RoutedEventArgs e)
    {
        App.Diagnostics.ReconnectServices();
        DiagnosticsExportStatusText.Text = "Reconnected Taskbar guard, BlueBubbles sync, NekoDrop, and Weather.";
        RefreshDiagnosticsUi();
    }

    private void ExportDiagnostics_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            string path = App.Diagnostics.ExportSanitizedReport();
            DiagnosticsExportStatusText.Text = $"Sanitized report saved to: {path}";
        }
        catch (Exception ex)
        {
            DiagnosticsExportStatusText.Text = $"Export failed: {ex.Message}";
        }
    }

    private async void RunQuickSelfTest_Click(object sender, RoutedEventArgs e) => await ExecuteSelfTestAsync(extended: false);

    private async void RunExtendedSelfTest_Click(object sender, RoutedEventArgs e) => await ExecuteSelfTestAsync(extended: true);

    private async Task ExecuteSelfTestAsync(bool extended)
    {
        QuickSelfTestBtn.IsEnabled = false;
        ExtendedSelfTestBtn.IsEnabled = false;
        SelfTestResultsText.Text = extended ? "Running extended non-destructive self-test (3s)..." : "Running quick non-destructive self-test...";
        try
        {
            var report = await App.Diagnostics.RunSelfTestAsync(extended);
            string savedPath = App.Diagnostics.ExportSelfTestReport(report);
            var lines = new List<string> { SelfTestReportBuilder.FormatHumanSummary(report) };
            foreach (var c in report.Checks)
            {
                lines.Add($"[{c.Status.ToString().ToUpperInvariant()}] {c.Name}: {c.Summary}");
            }
            SelfTestResultsText.Text = string.Join("\n", lines);
            DiagnosticsExportStatusText.Text = $"Sanitized self-test report saved to: {savedPath}";
        }
        catch (Exception ex)
        {
            SelfTestResultsText.Text = $"Self-test failed: {ex.Message}";
        }
        finally
        {
            QuickSelfTestBtn.IsEnabled = true;
            ExtendedSelfTestBtn.IsEnabled = true;
        }
    }

    private void CopySelfTestSummary_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var report = App.Diagnostics.LastSelfTestReport;
            if (report is null)
            {
                DiagnosticsExportStatusText.Text = "Run Quick or Extended Self-Test first before copying.";
                return;
            }
            var dp = new global::Windows.ApplicationModel.DataTransfer.DataPackage();
            dp.SetText(SelfTestReportBuilder.FormatClipboardSummary(report));
            global::Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(dp);
            DiagnosticsExportStatusText.Text = "Copied sanitized self-test summary to clipboard.";
        }
        catch (Exception ex)
        {
            DiagnosticsExportStatusText.Text = $"Copy failed: {ex.Message}";
        }
    }

    private string? _selectedIntegrationId;

    private void IntegrationCatalogFilter_Changed(object sender, RoutedEventArgs e)
    {
        if (_initializing) return;
        RenderIntegrationCatalog();
    }

    private void RenderIntegrationCatalog()
    {
        if (IntegrationCatalogListPanel is null) return;
        var configs = App.Integrations.GetConfigsSnapshot();
        int enabledCount = configs.Values.Count(c => c.Enabled);
        if (IntegrationsEnabledCountText is not null)
        {
            IntegrationsEnabledCountText.Text = $"{enabledCount} / {IntegrationCatalog.All.Count} enabled";
        }

        IntegrationCategory? catFilter = null;
        if (IntegrationCategoryCombo?.SelectedItem is ComboBoxItem cbi &&
            cbi.Tag is string tag &&
            !string.IsNullOrEmpty(tag) &&
            Enum.TryParse<IntegrationCategory>(tag, out var parsedCat))
        {
            catFilter = parsedCat;
        }

        bool enabledOnly = IntegrationEnabledOnlyCheck?.IsChecked == true;
        string query = IntegrationCatalogSearchBox?.Text ?? string.Empty;
        var items = IntegrationCatalog.FilterCatalog(catFilter, null, query, configs, enabledOnly);

        IntegrationCatalogListPanel.Children.Clear();
        foreach (var desc in items)
        {
            var captured = desc;
            var cfg = configs.TryGetValue(captured.Id, out var c) ? c : new IntegrationConfigEntry();

            var row = new Grid { ColumnSpacing = 8, Padding = new Thickness(10, 6, 10, 6) };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            string prefixTag = string.IsNullOrEmpty(captured.SpotlightPrefix) ? string.Empty : $" · {captured.SpotlightPrefix}";
            var info = new StackPanel { Spacing = 1, VerticalAlignment = VerticalAlignment.Center };
            info.Children.Add(new TextBlock
            {
                Text = $"{captured.DisplayName}  [{captured.Surface}{prefixTag}]",
                FontSize = 12,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                Foreground = new SolidColorBrush(Color.FromArgb(255, 241, 245, 249))
            });
            info.Children.Add(new TextBlock
            {
                Text = captured.Summary,
                FontSize = 10.5,
                Foreground = new SolidColorBrush(Color.FromArgb(255, 160, 174, 192)),
                TextTrimming = TextTrimming.CharacterEllipsis,
                MaxLines = 1
            });
            Grid.SetColumn(info, 0);
            row.Children.Add(info);

            var cfgBtn = new Button
            {
                Content = "Configure",
                CornerRadius = new CornerRadius(7),
                Padding = new Thickness(9, 3, 9, 3),
                FontSize = 11,
                VerticalAlignment = VerticalAlignment.Center
            };
            cfgBtn.Click += (_, _) => OpenIntegrationEditor(captured.Id);
            Grid.SetColumn(cfgBtn, 1);
            row.Children.Add(cfgBtn);

            var toggle = new ToggleSwitch
            {
                IsOn = cfg.Enabled,
                OnContent = "",
                OffContent = "",
                MinWidth = 0,
                VerticalAlignment = VerticalAlignment.Center
            };
            toggle.Toggled += (_, _) =>
            {
                App.Integrations.SetEnabled(captured.Id, toggle.IsOn);
                App.Settings.SaveToDisk();
                if (IntegrationsEnabledCountText is not null)
                {
                    int nowOn = App.Integrations.GetConfigsSnapshot().Values.Count(x => x.Enabled);
                    IntegrationsEnabledCountText.Text = $"{nowOn} / {IntegrationCatalog.All.Count} enabled";
                }
            };
            Grid.SetColumn(toggle, 2);
            row.Children.Add(toggle);

            IntegrationCatalogListPanel.Children.Add(new Border
            {
                CornerRadius = new CornerRadius(8),
                Background = new SolidColorBrush(Color.FromArgb(18, 255, 255, 255)),
                BorderBrush = new SolidColorBrush(Color.FromArgb(22, 255, 255, 255)),
                BorderThickness = new Thickness(1),
                Child = row
            });
        }
    }

    private void OpenIntegrationEditor(string integrationId)
    {
        var desc = IntegrationCatalog.FindById(integrationId);
        if (desc is null || IntegrationEditorPanel is null) return;
        var cfg = App.Integrations.GetConfig(integrationId);
        _selectedIntegrationId = desc.Id;

        IntegrationEditorPanel.Visibility = Visibility.Visible;
        IntegrationEditorTitleText.Text = $"{desc.DisplayName} ({desc.Surface})";
        IntegrationEditorSummaryText.Text = string.IsNullOrEmpty(desc.SpotlightPrefix)
            ? desc.Summary
            : $"{desc.Summary}  Spotlight prefix: '{desc.SpotlightPrefix} '";

        IntegrationEditorEndpointBox.Visibility = string.IsNullOrEmpty(desc.EndpointLabel) ? Visibility.Collapsed : Visibility.Visible;
        IntegrationEditorEndpointBox.Header = desc.EndpointLabel;
        IntegrationEditorEndpointBox.Text = cfg.EndpointUrl;

        IntegrationEditorTargetBox.Visibility = string.IsNullOrEmpty(desc.TargetLabel) ? Visibility.Collapsed : Visibility.Visible;
        IntegrationEditorTargetBox.Header = desc.TargetLabel;
        IntegrationEditorTargetBox.Text = cfg.TargetPathOrId;

        IntegrationEditorExtraBox.Visibility = string.IsNullOrEmpty(desc.ExtraOptionLabel) ? Visibility.Collapsed : Visibility.Visible;
        IntegrationEditorExtraBox.Header = desc.ExtraOptionLabel;
        IntegrationEditorExtraBox.Text = cfg.ExtraOption;

        IntegrationEditorSecretBox.Visibility = desc.RequiresSecret ? Visibility.Visible : Visibility.Collapsed;
        IntegrationEditorSecretBox.Password = string.Empty;
        IntegrationEditorSecretBox.PlaceholderText = cfg.HasSavedSecret ? "Saved (DPAPI-encrypted) — leave blank to keep" : "Paste token / API key";
        IntegrationEditorClearSecretBtn.Visibility = desc.RequiresSecret && cfg.HasSavedSecret ? Visibility.Visible : Visibility.Collapsed;
        IntegrationEditorStatusText.Text = cfg.Enabled ? "Enabled" : "Disabled (toggle on in list above)";
    }

    private void IntegrationEditorClose_Click(object sender, RoutedEventArgs e)
    {
        _selectedIntegrationId = null;
        if (IntegrationEditorPanel is not null) IntegrationEditorPanel.Visibility = Visibility.Collapsed;
    }

    private void IntegrationEditorSave_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrEmpty(_selectedIntegrationId)) return;
        var cfg = App.Integrations.GetConfig(_selectedIntegrationId);
        App.Integrations.UpdateConfig(
            _selectedIntegrationId,
            cfg.Enabled,
            IntegrationEditorEndpointBox.Text,
            IntegrationEditorTargetBox.Text,
            IntegrationEditorExtraBox.Text,
            newSecret: string.IsNullOrEmpty(IntegrationEditorSecretBox.Password) ? null : IntegrationEditorSecretBox.Password);
        App.Settings.SaveToDisk();
        IntegrationEditorSecretBox.Password = string.Empty;
        IntegrationEditorStatusText.Text = "Saved cleanly.";
        RenderIntegrationCatalog();
    }

    private async void IntegrationEditorPollNow_Click(object sender, RoutedEventArgs e)
    {
        IntegrationEditorStatusText.Text = "Refreshing…";
        await App.Integrations.PollEnabledIntegrationsAsync();
        IntegrationEditorStatusText.Text = $"Refreshed · {App.Integrations.LiveActivities.Count} live, {App.Integrations.ActiveAlerts.Count} alert(s)";
    }

    private void IntegrationEditorClearSecret_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrEmpty(_selectedIntegrationId)) return;
        var cfg = App.Integrations.GetConfig(_selectedIntegrationId);
        App.Integrations.UpdateConfig(_selectedIntegrationId, cfg.Enabled, cfg.EndpointUrl, cfg.TargetPathOrId, cfg.ExtraOption, clearSecret: true);
        IntegrationEditorClearSecretBtn.Visibility = Visibility.Collapsed;
        IntegrationEditorStatusText.Text = "Cleared saved secret.";
    }
}
