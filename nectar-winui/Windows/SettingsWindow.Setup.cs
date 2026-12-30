using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Nectar.WinUI.Services;

namespace Nectar.WinUI.Windows;

public sealed partial class SettingsWindow
{
    private readonly CancellationTokenSource _setupCancellation = new();
    private bool _setupClosed;
    private int _serverRevision;
    private string? _reachability, _findMyResult;
    private readonly Dictionary<string, TextBlock> _setupDetails = [];
    private Button? _findMyLink;

    private void Setup_Click(object sender, RoutedEventArgs e) => ShowSetup();

    internal void ShowSetup()
    {
        UpdateSetupRows();
        FocusSetting(RefreshSetup);
    }

    private void FocusSetting(Control target)
    {
        // Use the declared card, not a substring match on a status label or password field.
        FrameworkElement? parent = target;
        while (parent is not null && parent.Parent != SettingsCardsPanel)
            parent = parent.Parent as FrameworkElement;
        if (parent is not Border card) return;
        SettingsSearchBox.Text = "";
        SectionPicker.SelectedIndex = 1 + SettingsCardsPanel.Children.OfType<Border>().TakeWhile(c => c != card).Count();
        FilterSettings();
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            if (_setupClosed || card.Visibility != Visibility.Visible) return;
            SettingsScroll.UpdateLayout();
            target.Focus(FocusState.Keyboard);
            target.StartBringIntoView(new BringIntoViewOptions { VerticalAlignmentRatio = .25, AnimationDesired = false });
        });
    }

    private void BuildSetupRows()
    {
        Button Add(string name, string action, Func<Control> destination)
        {
            var row = new Grid { ColumnSpacing = 14 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var group = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
            group.Children.Add(new TextBlock { Text = name, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
            var detail = new TextBlock { TextWrapping = TextWrapping.Wrap, FontSize = 12, Opacity = .78 };
            _setupDetails.Add(name, detail);
            group.Children.Add(detail);
            row.Children.Add(group);
            var link = new Button { Content = action, MinWidth = 116, HorizontalContentAlignment = HorizontalAlignment.Center };
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(link, "Open " + name + " settings");
            link.Click += (_, _) => FocusSetting(destination());
            Grid.SetColumn(link, 1);
            row.Children.Add(link);
            SetupRows.Children.Add(row);
            return link;
        }
        Add("BlueBubbles", "Mac server", () => BlueBubblesUrlBox);
        _findMyLink = Add("Find My", "Device test", () => App.BlueBubbles.IsConfigured ? FindMyTest : BlueBubblesUrlBox);
        Add("NekoDrop", "Transfers", () => NekoLaunch);
        Add("FanControl", "Fan profiles", () => FanControlPathBox);
        Add("SignalRGB", "Lighting", () => SignalRgbUdpEnabledToggle);
        UpdateSetupRows();
    }

    private void UpdateTransferRow(NekoSnapshot snapshot)
    {
        _setupDetails["NekoDrop"].Text = snapshot.Connected && snapshot.SendFilesSupported
            ? $"Ready to send · {snapshot.Devices.Count} nearby. Drop files on the notch."
            : snapshot.Connected ? "Bridge connected. Enable file sending in the companion."
            : snapshot.Installed || snapshot.ServiceInstalled ? "Installed. Start the companion and refresh."
            : "Use the NekoDrop companion for AirDrop. The file ring uses Windows Share.";
    }

    private void UpdateSetupRows()
    {
        bool mac = App.BlueBubbles.IsConfigured;
        SetupSummary.Text = "Choose the connections you want. All five are optional.";
        _setupDetails["BlueBubbles"].Text = mac
            ? $"Saved · {(_reachability ?? "server not checked")} · " + (App.BlueBubbles.PollSeconds == 0 ? "manual refresh" : $"sync every {App.BlueBubbles.PollSeconds}s")
            : "Add the URL and password from your Mac to receive iMessages.";
        _setupDetails["Find My"].Text = !mac ? "Connect BlueBubbles first. It supplies the Mac credentials."
            : _findMyResult ?? "Select Test Find My to check device access on your Mac.";
        if (_findMyLink != null) _findMyLink.Content = mac ? "Device test" : "Set up Mac";
        UpdateTransferRow(App.NekoDrop.Current);
        _setupDetails["FanControl"].Text = App.Telemetry.ResolveFanControlExe() != null
            ? "App detected. Review the available fan profiles."
            : string.IsNullOrWhiteSpace(App.Telemetry.FanControlApiUrl)
                ? "Choose FanControl.exe or enter your local API address."
                : "API address saved. Profile changes haven’t been tested.";
        _setupDetails["SignalRGB"].Text = App.SignalRgb.UdpConfig.Enabled
            ? "UDP enabled. Use Test UDP Packet to confirm the lights respond."
            : App.SignalRgb.Presets.Count > 0 ? "Preset links available. UDP output is off."
            : "Add a preset link or set up a local UDP receiver.";
    }

    private async void RefreshSetup_Click(object sender, RoutedEventArgs e)
    {
        if (!RefreshSetup.IsEnabled) return;
        RefreshSetup.IsEnabled = false;
        RefreshSetup.Content = "Checking…";
        int revision = _serverRevision;
        var token = _setupCancellation.Token;
        try
        {
            var mac = CheckBlueBubbles(token);
            bool failed = false;
            try { await App.NekoDrop.RefreshSnapshotAsync().WaitAsync(TimeSpan.FromSeconds(6), token); }
            catch (Exception) when (!token.IsCancellationRequested) { failed = true; }
            string result = await mac;
            if (_setupClosed) return;
            if (revision == _serverRevision) _reachability = result;
            UpdateSetupRows();
            if (failed) _setupDetails["NekoDrop"].Text = "Check unavailable. Open Transfers and refresh.";
            SetupSummary.Text = $"Checked at {DateTime.Now:t}. Find My and hardware tests run separately.";
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        finally
        {
            if (!_setupClosed) { RefreshSetup.Content = "Check status"; RefreshSetup.IsEnabled = true; }
        }
    }

#if CI_SMOKE || DEBUG
    internal void ExerciseSetup()
    {
        if (SetupRows.Children.Count != 5) throw new InvalidOperationException("Incomplete setup list");
        foreach (var target in new Control[] { BlueBubblesUrlBox, FindMyTest, NekoLaunch, FanControlPathBox, SignalRgbUdpEnabledToggle, RefreshSetup })
        {
            FocusSetting(target);
            SettingsScroll.UpdateLayout();
            if (SectionPicker.SelectedIndex <= 0 || !target.IsLoaded || target.ActualHeight == 0)
                throw new InvalidOperationException("Setup destination unavailable: " + target.Name);
        }
    }
#endif
}
