using System.Text;
using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Nectar.WinUI.Interop;
using Nectar.WinUI.Services;
using Windows.Graphics;
using Windows.UI;
using WinRT.Interop;

namespace Nectar.WinUI.Windows;

public sealed partial class SettingsWindow : Window
{
    private readonly IntPtr _hwnd;
    private readonly List<(AccentPreset Preset, Border Ring)> _swatches = [];
    private readonly StringBuilder _logBuffer = new();
    private bool _isInitializing = true;
    private bool _isBusy;

    public SettingsWindow()
    {
        InitializeComponent();

        _hwnd = WindowNative.GetWindowHandle(this);
        var windowId = Win32Interop.GetWindowIdFromWindow(_hwnd);
        var appWindow = AppWindow.GetFromWindowId(windowId);
        appWindow.Resize(new SizeInt32(760, 820));

        BuildSwatches();
        MatchAccentToggle.IsOn = App.Accent.MatchWindowsAccent;
        HideTaskbarToggle.IsOn = App.Taskbar.HideTaskbar;
        RepoPathBox.Text = App.LocalBuilder.DetectRepoPath();

        App.Accent.AccentChanged += OnAccentChanged;
        App.Taskbar.HideTaskbarChanged += OnTaskbarChanged;
        UpdateSwatchSelection();
        _isInitializing = false;

        Closed += (_, _) =>
        {
            App.Accent.AccentChanged -= OnAccentChanged;
            App.Taskbar.HideTaskbarChanged -= OnTaskbarChanged;
        };
    }

    public void BringToFront()
    {
        _ = Win32InteropHelper.ShowWindow(_hwnd, Win32InteropHelper.SW_RESTORE);
        _ = Win32InteropHelper.SetForegroundWindow(_hwnd);
        Activate();
    }

    private void BuildSwatches()
    {
        SwatchPanel.Children.Clear();
        _swatches.Clear();

        foreach (AccentPreset preset in App.Accent.Presets)
        {
            var ring = new Border
            {
                Width = 34,
                Height = 34,
                CornerRadius = new CornerRadius(17),
                Padding = new Thickness(3),
                BorderThickness = new Thickness(2),
                BorderBrush = new SolidColorBrush(Colors.Transparent),
                Child = new Border
                {
                    CornerRadius = new CornerRadius(14),
                    Background = new SolidColorBrush(preset.Color)
                }
            };

            var button = new Button
            {
                Content = ring,
                Padding = new Thickness(0),
                Background = new SolidColorBrush(Colors.Transparent),
                BorderThickness = new Thickness(0),
                CornerRadius = new CornerRadius(17)
            };
            ToolTipService.SetToolTip(button, $"{preset.Name} ({preset.Hex})");

            AccentPreset captured = preset;
            button.Click += (_, _) =>
            {
                App.Accent.SelectPreset(captured);
                _isInitializing = true;
                MatchAccentToggle.IsOn = false;
                _isInitializing = false;
                UpdateSwatchSelection();
            };

            _swatches.Add((preset, ring));
            SwatchPanel.Children.Add(button);
        }
    }

    private void UpdateSwatchSelection()
    {
        Color current = App.Accent.CurrentAccent;
        foreach ((AccentPreset preset, Border ring) in _swatches)
        {
            bool selected = !App.Accent.MatchWindowsAccent && preset.Color == current;
            ring.BorderBrush = selected
                ? new SolidColorBrush(Colors.White)
                : new SolidColorBrush(Color.FromArgb(40, 255, 255, 255));
        }
    }

    private void OnAccentChanged(object? sender, Color e) => DispatcherQueue.TryEnqueue(UpdateSwatchSelection);

    private void OnTaskbarChanged(object? sender, bool hidden)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            _isInitializing = true;
            HideTaskbarToggle.IsOn = hidden;
            _isInitializing = false;
        });
    }

    private void OnMatchAccentToggled(object sender, RoutedEventArgs e)
    {
        if (_isInitializing) return;
        App.Accent.MatchWindowsAccent = MatchAccentToggle.IsOn;
        UpdateSwatchSelection();
    }

    private void OnHideTaskbarToggled(object sender, RoutedEventArgs e)
    {
        if (_isInitializing) return;
        App.Taskbar.HideTaskbar = HideTaskbarToggle.IsOn;
    }

    private async void OnCheckLatestClick(object sender, RoutedEventArgs e)
    {
        if (_isBusy) return;
        SetBusy(true);
        RepoStatusTitle.Text = "Checking repository status...";
        RepoToolchainText.Text = string.Empty;

        try
        {
            RepoCheckResult result = await App.LocalBuilder.CheckLatestAsync(RepoPathBox.Text.Trim());
            RepoStatusTitle.Text = result.Summary;
            string gitState = result.HasGit ? "git: OK" : "git: missing";
            string dotnetState = result.HasDotnet ? "dotnet: OK" : "dotnet: missing";
            string dirtyState = result.IsDirty ? "dirty tree" : "clean tree";
            RepoToolchainText.Text = $"{gitState}  |  {dotnetState}  |  {dirtyState}";
            AppendLog($"[check] {result.Summary} ({gitState}, {dotnetState})");
        }
        finally
        {
            SetBusy(false);
        }
    }

    private async void OnPullAndBuildClick(object sender, RoutedEventArgs e)
    {
        if (_isBusy) return;
        SetBusy(true);
        _logBuffer.Clear();
        ConsoleOutputText.Text = string.Empty;

        try
        {
            (bool success, string message) = await App.LocalBuilder.PullAndBuildAsync(
                RepoPathBox.Text.Trim(),
                AppendLog);

            RepoStatusTitle.Text = message;
            if (success)
            {
                App.Taskbar.Restore();
                await Task.Delay(400);
                Application.Current.Exit();
            }
        }
        finally
        {
            SetBusy(false);
        }
    }

    private void SetBusy(bool busy)
    {
        _isBusy = busy;
        CheckLatestButton.IsEnabled = !busy;
        PullAndBuildButton.IsEnabled = !busy;
    }

    private void AppendLog(string line)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            _logBuffer.AppendLine(line);
            ConsoleOutputText.Text = _logBuffer.ToString();
            ConsoleScrollViewer.UpdateLayout();
            ConsoleScrollViewer.ChangeView(null, ConsoleScrollViewer.ScrollableHeight, null, true);
        });
    }
}
