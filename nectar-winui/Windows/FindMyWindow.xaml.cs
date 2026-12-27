using System.Diagnostics;
using System.Text.Json;
using Microsoft.UI;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Nectar.WinUI.Interop;
using Nectar.WinUI.Services;
using Windows.Graphics;
using Windows.UI;
using WinRT.Interop;

namespace Nectar.WinUI.Windows;

/// <summary>
/// Standalone native WinUI 3 Find My window with interactive geographic map (Leaflet +
/// optional OpenStreetMap tiles), offline coordinate fallback, non-interruptible 45s manual
/// refresh, and strict selected-device rebinding on every refresh.
/// </summary>
public sealed partial class FindMyWindow : Window
{
    private readonly IntPtr _hwnd;
    private readonly DispatcherQueueTimer _autoRefreshTimer;
    private CancellationTokenSource? _activeCts;
    private bool _manualRefreshInFlight;
    private bool _showingItems;
    private bool _darkMapTheme = true;
    private bool _privacyOfflineMode;
    private bool _mapInitializedOnce;
    private bool _closed;
    private bool _webMapReady;
    private IReadOnlyList<FindMyDevice> _devices = [];
    private IReadOnlyList<FindMyDevice> _items = [];
    private FindMyDevice? _selected;

    public FindMyWindow()
    {
        InitializeComponent();
        SystemBackdrop = new Microsoft.UI.Xaml.Media.MicaBackdrop();
        ExtendsContentIntoTitleBar = true;
        _hwnd = WindowNative.GetWindowHandle(this);

        if (AppWindow.Presenter is OverlappedPresenter presenter)
        {
            presenter.IsResizable = true;
            presenter.IsMaximizable = true;
            presenter.IsMinimizable = true;
        }
        AppWindow.Resize(new SizeInt32(1060, 680));

        _autoRefreshTimer = DispatcherQueue.CreateTimer();
        _autoRefreshTimer.Interval = TimeSpan.FromSeconds(60);
        _autoRefreshTimer.Tick += (_, _) =>
        {
            // Never allow automatic refresh to cancel an ongoing manual 45-second refresh
            if (_manualRefreshInFlight) return;
            _ = LoadSnapshotAsync(liveRefresh: false);
        };

        _privacyOfflineMode = App.Settings.FindMyOfflinePrivacyMode;
        PrivacyMapButton.Content = _privacyOfflineMode ? "Map: Offline" : "Map: Live";

        Closed += OnWindowClosed;
        _ = InitializeGeographicMapAsync();
        _autoRefreshTimer.Start();
        _ = LoadSnapshotAsync(liveRefresh: false);
    }

    public void BringToFront()
    {
        try
        {
            Win32InteropHelper.ShowWindow(_hwnd, Win32InteropHelper.SW_RESTORE);
            Win32InteropHelper.SetForegroundWindow(_hwnd);
        }
        catch { }
    }

    private async Task InitializeGeographicMapAsync()
    {
        if (_privacyOfflineMode)
        {
            ActivateOfflineCoordinateFallback("Privacy mode active (external map tiles disabled)");
            return;
        }

        try
        {
            string mapDir = System.IO.Path.Combine(AppContext.BaseDirectory, "Assets", "Map");
            if (!File.Exists(System.IO.Path.Combine(mapDir, "map.html")) || !File.Exists(System.IO.Path.Combine(mapDir, "leaflet.js")))
            {
                ActivateOfflineCoordinateFallback("Local map assets unavailable — using coordinate canvas");
                return;
            }

            await MapWebView.EnsureCoreWebView2Async();
            if (_closed || _privacyOfflineMode) return;
            if (!_mapInitializedOnce)
            {
                _mapInitializedOnce = true;
                MapWebView.CoreWebView2.Settings.UserAgent = "Nectar-WinUI/2.0 (+https://github.com/Catsarepro21/Nectar)";
                MapWebView.CoreWebView2.Settings.AreDevToolsEnabled = false;
                MapWebView.CoreWebView2.Settings.AreDefaultContextMenusEnabled = false;
                MapWebView.CoreWebView2.SetVirtualHostNameToFolderMapping(
                    "nectar-map.example",
                    mapDir,
                    Microsoft.Web.WebView2.Core.CoreWebView2HostResourceAccessKind.DenyCors);

                MapWebView.CoreWebView2.WebMessageReceived += async (sender, args) =>
                {
                    try
                    {
                        if (_closed || _privacyOfflineMode || !string.Equals(args.Source, "https://nectar-map.example/map.html", StringComparison.OrdinalIgnoreCase)) return;
                        string raw = args.TryGetWebMessageAsString();
                        if (string.IsNullOrWhiteSpace(raw)) return;
                        using var doc = JsonDocument.Parse(raw);
                        string msgType = doc.RootElement.TryGetProperty("type", out var tp) ? tp.GetString() ?? "" : "";
                        if (msgType == "select")
                        {
                            string selectedId = doc.RootElement.TryGetProperty("id", out var idEl) ? idEl.GetString() ?? "" : "";
                            var activeList = _showingItems ? _items : _devices;
                            var match = activeList.FirstOrDefault(d => string.Equals(d.Id, selectedId, StringComparison.OrdinalIgnoreCase));
                            if (match is not null)
                            {
                                _selected = match;
                                RebuildListAndMap(flyToSelected: false);
                            }
                        }
                        else if (msgType == "initerror" || msgType == "tileerror")
                        {
                            bool hadPrior = doc.RootElement.TryGetProperty("hadPriorTiles", out var hp) && hp.ValueKind == JsonValueKind.True;
                            RetryMapButton.Visibility = _privacyOfflineMode ? Visibility.Collapsed : Visibility.Visible;
                            ActivateOfflineCoordinateFallback(msgType == "tileerror"
                                ? (hadPrior
                                    ? "Map tile connection lost — switched to offline coordinate canvas"
                                    : "Map tiles unreachable — switched to offline coordinate canvas")
                                : "Map renderer unavailable — switched to offline coordinate canvas");
                        }
                        else if (msgType is "tilerecovered" or "ready")
                        {
                            _webMapReady = true;
                            RetryMapButton.Visibility = Visibility.Collapsed;
                            MapWebView.Visibility = Visibility.Visible;
                            MapCanvas.Visibility = Visibility.Collapsed;
                            if (msgType == "tilerecovered") StatusBadgeText.Text = "Map tiles reconnected";
                            await MapWebView.ExecuteScriptAsync($"window.setMapTheme({(_darkMapTheme ? "true" : "false")});");
                            if (!_closed && !_privacyOfflineMode && _webMapReady)
                                await SyncWebMapMarkersAsync(_showingItems ? _items : _devices, flyToSelected: false);
                        }
                    }
                    catch { }
                };
            }

            if (_privacyOfflineMode)
            {
                ActivateOfflineCoordinateFallback("Privacy mode active (external map tiles disabled)");
                return;
            }
            MapWebView.Source = new Uri("https://nectar-map.example/map.html");
        }
        catch
        {
            ActivateOfflineCoordinateFallback("WebView2 unavailable — using offline coordinate canvas");
        }
    }

    private void ActivateOfflineCoordinateFallback(string? statusHint = null)
    {
        _webMapReady = false;
        RetryMapButton.Visibility = _privacyOfflineMode ? Visibility.Collapsed : Visibility.Visible;
        MapWebView.Visibility = Visibility.Collapsed;
        MapCanvas.Visibility = Visibility.Visible;
        RenderMapCanvas(_showingItems ? _items : _devices);
        if (!string.IsNullOrWhiteSpace(statusHint))
        {
            StatusBadgeText.Text = statusHint;
        }
    }

    private async void RetryMap_Click(object sender, RoutedEventArgs e)
    {
        if (_closed || _privacyOfflineMode || !RetryMapButton.IsEnabled) return;
        RetryMapButton.IsEnabled = false;
        StatusBadgeText.Text = "Retrying map tiles...";
        try
        {
            if (MapWebView.CoreWebView2 is null)
            {
                await InitializeGeographicMapAsync();
                return;
            }
            string started = await MapWebView.ExecuteScriptAsync(
                "typeof window.retryTiles === 'function' && (window.retryTiles(), true)");
            if (started != "true" && !_closed && !_privacyOfflineMode) MapWebView.Reload();
        }
        catch
        {
            if (!_closed && !_privacyOfflineMode) await InitializeGeographicMapAsync();
        }
        finally
        {
            if (!_closed) RetryMapButton.IsEnabled = true;
        }
    }

    private void TogglePrivacyMap_Click(object sender, RoutedEventArgs e)
    {
        _privacyOfflineMode = !_privacyOfflineMode;
        App.Settings.FindMyOfflinePrivacyMode = _privacyOfflineMode;
        PrivacyMapButton.Content = _privacyOfflineMode ? "Map: Offline" : "Map: Live";
        if (_privacyOfflineMode)
        {
            try
            {
                if (MapWebView.CoreWebView2 is not null)
                {
                    MapWebView.Source = new Uri("about:blank");
                }
            }
            catch { }
            ActivateOfflineCoordinateFallback("Privacy mode active (no external tile requests)");
        }
        else
        {
            StatusBadgeText.Text = "Loading local map...";
            _ = InitializeGeographicMapAsync();
        }
    }

    private void OnWindowClosed(object sender, WindowEventArgs args)
    {
        _closed = true;
        _autoRefreshTimer.Stop();
        try { _activeCts?.Cancel(); } catch { }
        _activeCts?.Dispose();
        _activeCts = null;
        try { MapWebView.Close(); } catch { }
    }

    private async Task LoadSnapshotAsync(bool liveRefresh)
    {
        if (_manualRefreshInFlight) return;

        try { _activeCts?.Cancel(); } catch { }
        _activeCts?.Dispose();
        _activeCts = new CancellationTokenSource();
        var ct = _activeCts.Token;

        if (liveRefresh) _manualRefreshInFlight = true;
        SetBusy(true, liveRefresh ? "Refreshing live locations (up to 45s)..." : "Loading Find My...");
        try
        {
            var result = liveRefresh
                ? await App.FindMy.RefreshDevicesAsync(ct)
                : await App.FindMy.FetchDevicesAsync(ct);

            if (ct.IsCancellationRequested) return;

            _devices = result.Devices;
            _items = result.Items;

            DevicesTabButton.Content = $"Devices ({_devices.Count})";
            ItemsTabButton.Content = $"Items ({_items.Count})";
            StatusBadgeText.Text = result.StatusMessage;

            if (!result.Capability.IsSupported)
            {
                CapabilityTitleText.Text = result.Capability.Headline;
                CapabilityBodyText.Text = result.Capability.Guidance;
                CapabilityOverlay.Visibility = Visibility.Visible;
                DetailHudCard.Visibility = Visibility.Collapsed;
            }
            else
            {
                CapabilityOverlay.Visibility = Visibility.Collapsed;
            }

            RebuildListAndMap(flyToSelected: true);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        finally
        {
            if (!ct.IsCancellationRequested)
            {
                if (liveRefresh) _manualRefreshInFlight = false;
                SetBusy(false, StatusBadgeText.Text);
            }
        }
    }

    private void SetBusy(bool busy, string status)
    {
        RefreshButton.IsEnabled = !busy;
        RefreshSpinner.IsActive = busy;
        RefreshSpinner.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        StatusBadgeText.Text = status;
    }

    private void ToggleMapTheme_Click(object sender, RoutedEventArgs e)
    {
        _darkMapTheme = !_darkMapTheme;
        MapThemeButton.Content = _darkMapTheme ? "Dark Map" : "Light Map";
        if (_webMapReady)
        {
            _ = MapWebView.ExecuteScriptAsync($"setMapTheme({(_darkMapTheme ? "true" : "false")});");
        }
    }

    private void DevicesTab_Click(object sender, RoutedEventArgs e)
    {
        _showingItems = false;
        DevicesTabButton.Background = new SolidColorBrush(Color.FromArgb(255, 35, 42, 56));
        DevicesTabButton.Foreground = new SolidColorBrush(Color.FromArgb(255, 245, 247, 250));
        ItemsTabButton.Background = new SolidColorBrush(Colors.Transparent);
        ItemsTabButton.Foreground = new SolidColorBrush(Color.FromArgb(255, 138, 148, 166));
        RebuildListAndMap(flyToSelected: true);
    }

    private void ItemsTab_Click(object sender, RoutedEventArgs e)
    {
        _showingItems = true;
        ItemsTabButton.Background = new SolidColorBrush(Color.FromArgb(255, 35, 42, 56));
        ItemsTabButton.Foreground = new SolidColorBrush(Color.FromArgb(255, 245, 247, 250));
        DevicesTabButton.Background = new SolidColorBrush(Colors.Transparent);
        DevicesTabButton.Foreground = new SolidColorBrush(Color.FromArgb(255, 138, 148, 166));
        RebuildListAndMap(flyToSelected: true);
    }

    private void RebuildListAndMap(bool flyToSelected)
    {
        var activeList = _showingItems ? _items : _devices;
        DeviceListPanel.Children.Clear();

        // Always rebind _selected to the fresh device record from the latest response
        _selected = FindMyProtocol.RebindSelectedDevice(_selected?.Id, activeList);

        if (activeList.Count == 0)
        {
            DeviceListPanel.Children.Add(new TextBlock
            {
                Text = _showingItems ? "No Find My items reported." : "No Find My devices reported.",
                FontFamily = new FontFamily("Segoe UI Variable"),
                FontSize = 12,
                Foreground = new SolidColorBrush(Color.FromArgb(255, 138, 148, 166)),
                Margin = new Thickness(4, 12, 4, 0)
            });
            DetailHudCard.Visibility = Visibility.Collapsed;
            RenderMapCanvas(activeList);
            if (_webMapReady) _ = SyncWebMapMarkersAsync(activeList, flyToSelected: false);
            return;
        }

        var now = DateTimeOffset.Now;
        foreach (var dev in activeList)
        {
            var captured = dev;
            bool isSel = _selected?.Id == dev.Id;
            string batt = dev.BatteryLevel.HasValue ? $"{(int)Math.Round(dev.BatteryLevel.Value * 100)}%" : "—";
            string seen = FindMyProtocol.FormatRelativeLastSeen(dev.LastSeen, now);
            string acc = dev.AccuracyMeters.HasValue ? $"±{Math.Round(dev.AccuracyMeters.Value)}m" : "No fix";

            Color statusColor = dev.Freshness switch
            {
                FindMyFreshness.Online => Color.FromArgb(255, 134, 239, 172),
                FindMyFreshness.Stale => Color.FromArgb(255, 251, 191, 36),
                _ => Color.FromArgb(255, 100, 116, 139)
            };

            var cardBtn = new Button
            {
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                Background = new SolidColorBrush(isSel ? Color.FromArgb(255, 28, 34, 46) : Color.FromArgb(255, 18, 22, 31)),
                BorderBrush = new SolidColorBrush(isSel ? Color.FromArgb(255, 74, 86, 110) : Color.FromArgb(255, 30, 36, 48)),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(10),
                Padding = new Thickness(12, 10, 12, 10),
                Content = new StackPanel
                {
                    Spacing = 3,
                    Children =
                    {
                        new StackPanel
                        {
                            Orientation = Orientation.Horizontal,
                            Spacing = 7,
                            Children =
                            {
                                new FontIcon
                                {
                                    Glyph = FindMyProtocol.GetDeviceGlyph(dev),
                                    FontSize = 13,
                                    Foreground = new SolidColorBrush(Color.FromArgb(255, 226, 232, 240))
                                },
                                new Ellipse
                                {
                                    Width = 7,
                                    Height = 7,
                                    Fill = new SolidColorBrush(statusColor),
                                    VerticalAlignment = VerticalAlignment.Center
                                },
                                new TextBlock
                                {
                                    Text = dev.Name,
                                    FontFamily = new FontFamily("Segoe UI Variable"),
                                    FontSize = 13,
                                    FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                                    Foreground = new SolidColorBrush(Color.FromArgb(255, 245, 247, 250)),
                                    TextTrimming = TextTrimming.CharacterEllipsis
                                }
                            }
                        },
                        new TextBlock
                        {
                            Text = $"{dev.Freshness} · {seen} · Battery {batt} · {acc}",
                            FontFamily = new FontFamily("Segoe UI Variable"),
                            FontSize = 11,
                            Foreground = new SolidColorBrush(Color.FromArgb(255, 148, 163, 184))
                        },
                        new TextBlock
                        {
                            Text = string.IsNullOrWhiteSpace(dev.LocationLabel) ? dev.Model : dev.LocationLabel,
                            FontFamily = new FontFamily("Segoe UI Variable"),
                            FontSize = 10.5,
                            Foreground = new SolidColorBrush(Color.FromArgb(255, 100, 116, 139)),
                            TextTrimming = TextTrimming.CharacterEllipsis
                        }
                    }
                }
            };
            cardBtn.Click += (_, _) =>
            {
                _selected = captured;
                RebuildListAndMap(flyToSelected: true);
            };
            DeviceListPanel.Children.Add(cardBtn);
        }

        UpdateDetailHud(_selected);
        RenderMapCanvas(activeList);
        if (_webMapReady) _ = SyncWebMapMarkersAsync(activeList, flyToSelected);
    }

    private void UpdateDetailHud(FindMyDevice? dev)
    {
        if (dev is null)
        {
            DetailHudCard.Visibility = Visibility.Collapsed;
            return;
        }

        DetailHudCard.Visibility = Visibility.Visible;
        DetailGlyphIcon.Glyph = FindMyProtocol.GetDeviceGlyph(dev);
        DetailNameText.Text = dev.Name;
        DetailStateText.Text = dev.Freshness.ToString();
        string batt = dev.BatteryLevel.HasValue ? $"{(int)Math.Round(dev.BatteryLevel.Value * 100)}% ({dev.BatteryStatus})" : "Battery N/A";
        string seen = FindMyProtocol.FormatRelativeLastSeen(dev.LastSeen, DateTimeOffset.Now);
        string acc = dev.AccuracyMeters.HasValue ? $"±{Math.Round(dev.AccuracyMeters.Value)}m accuracy" : "Accuracy N/A";
        DetailMetaText.Text = $"{(string.IsNullOrWhiteSpace(dev.Model) ? "Apple Device" : dev.Model)} · {seen}\n{batt} · {acc}";
        DetailCoordsText.Text = dev.Latitude.HasValue && dev.Longitude.HasValue
            ? $"{dev.Latitude.Value:F5}, {dev.Longitude.Value:F5}" + (string.IsNullOrWhiteSpace(dev.LocationLabel) ? string.Empty : $" · {dev.LocationLabel}")
            : "No GPS coordinates reported";
        OpenInMapsButton.IsEnabled = dev.Latitude.HasValue && dev.Longitude.HasValue;
    }

    private async Task SyncWebMapMarkersAsync(IReadOnlyList<FindMyDevice> entries, bool flyToSelected)
    {
        if (!_webMapReady) return;
        try
        {
            var payload = entries
                .Where(d => d.Latitude.HasValue && d.Longitude.HasValue)
                .Select(d => new
                {
                    id = d.Id,
                    name = d.Name,
                    lat = d.Latitude!.Value,
                    lon = d.Longitude!.Value,
                    acc = d.AccuracyMeters ?? 25.0,
                    freshness = d.Freshness.ToString(),
                    selected = _selected?.Id == d.Id
                })
                .ToList();
            string json = JsonSerializer.Serialize(payload);
            string selId = JsonSerializer.Serialize(_selected?.Id ?? string.Empty);
            await MapWebView.ExecuteScriptAsync($"updateDevices({json}, {selId}, {(flyToSelected ? "true" : "false")});");
        }
        catch { }
    }

    private void MapCanvas_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        RenderMapCanvas(_showingItems ? _items : _devices);
    }

    private void RenderMapCanvas(IReadOnlyList<FindMyDevice> entries)
    {
        MapCanvas.Children.Clear();
        double w = MapCanvas.ActualWidth;
        double h = MapCanvas.ActualHeight;
        if (w < 40 || h < 40) return;

        var gridBrush = new SolidColorBrush(Color.FromArgb(24, 255, 255, 255));
        for (double x = 48; x < w; x += 64)
        {
            MapCanvas.Children.Add(new Line { X1 = x, Y1 = 0, X2 = x, Y2 = h, Stroke = gridBrush, StrokeThickness = 1 });
        }
        for (double y = 48; y < h; y += 64)
        {
            MapCanvas.Children.Add(new Line { X1 = 0, Y1 = y, X2 = w, Y2 = y, Stroke = gridBrush, StrokeThickness = 1 });
        }

        var located = entries.Where(d => d.Latitude.HasValue && d.Longitude.HasValue).ToList();
        if (located.Count == 0) return;

        double minLat = located.Min(d => d.Latitude!.Value);
        double maxLat = located.Max(d => d.Latitude!.Value);
        double minLon = located.Min(d => d.Longitude!.Value);
        double maxLon = located.Max(d => d.Longitude!.Value);
        double latSpan = Math.Max(0.01, maxLat - minLat);
        double lonSpan = Math.Max(0.01, maxLon - minLon);

        double padX = Math.Min(110, w * 0.16);
        double padY = Math.Min(100, h * 0.18);
        double plotW = Math.Max(40, w - padX * 2);
        double plotH = Math.Max(40, h - padY * 2);

        foreach (var dev in located)
        {
            double nx = located.Count == 1 ? 0.5 : (dev.Longitude!.Value - minLon) / lonSpan;
            double ny = located.Count == 1 ? 0.45 : 1.0 - ((dev.Latitude!.Value - minLat) / latSpan);
            double px = padX + nx * plotW;
            double py = padY + ny * plotH;
            bool isSel = _selected?.Id == dev.Id;

            double ringSize = isSel ? 54 : 34;
            var ring = new Ellipse
            {
                Width = ringSize,
                Height = ringSize,
                Fill = new SolidColorBrush(isSel ? Color.FromArgb(36, 229, 231, 235) : Color.FromArgb(18, 148, 163, 184)),
                Stroke = new SolidColorBrush(isSel ? Color.FromArgb(120, 229, 231, 235) : Color.FromArgb(64, 148, 163, 184)),
                StrokeThickness = 1
            };
            Canvas.SetLeft(ring, px - ringSize / 2);
            Canvas.SetTop(ring, py - ringSize / 2);
            MapCanvas.Children.Add(ring);

            var dot = new Ellipse
            {
                Width = isSel ? 12 : 9,
                Height = isSel ? 12 : 9,
                Fill = new SolidColorBrush(isSel ? Color.FromArgb(255, 245, 247, 250) : Color.FromArgb(255, 148, 163, 184))
            };
            Canvas.SetLeft(dot, px - dot.Width / 2);
            Canvas.SetTop(dot, py - dot.Height / 2);
            MapCanvas.Children.Add(dot);
        }
    }

    private void RefreshButton_Click(object sender, RoutedEventArgs e) =>
        _ = LoadSnapshotAsync(liveRefresh: true);

    private void OpenInMaps_Click(object sender, RoutedEventArgs e)
    {
        if (_selected?.Latitude is { } lat && _selected.Longitude is { } lon)
        {
            OpenUrl(FindMyProtocol.BuildGoogleMapsUrl(lat, lon));
        }
    }

    private void OpenICloudFallback_Click(object sender, RoutedEventArgs e) =>
        OpenUrl(FindMyProtocol.ICloudFindMyUrl);

    private void OpenSettings_Click(object sender, RoutedEventArgs e) =>
        (Application.Current as App)?.OpenBlueBubblesSettings();

    private static void OpenUrl(string url)
    {
        try
        {
            Process.Start(new ProcessStartInfo { FileName = url, UseShellExecute = true });
        }
        catch { }
    }
}
