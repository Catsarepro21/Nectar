using System.Collections.Concurrent;
using Windows.Devices.Enumeration;
using Windows.UI;

namespace Nectar.WinUI.Services;

public sealed record HudEvent(string Glyph, string Title, string Subtitle, Color AccentColor);

public sealed class HardwareHudService : IDisposable
{
    private const string PropIsConnected = "System.Devices.Aep.IsConnected";
    private const string PropBtBattery = "{104EA319-6EE2-4701-BD47-8DDBF425BBE5} 2";

    // AQS filter for paired Bluetooth / BLE devices (audio, headphones, controllers, mice)
    private const string BluetoothAqsFilter =
        "(System.Devices.Aep.ProtocolId:=\"{e0cbf06c-cd8b-4647-bb8a-263b43f0f974}\" OR " +
        "System.Devices.Aep.ProtocolId:=\"{bb7bb05e-5972-42b5-94fc-76eaa7084d49}\") AND " +
        "System.Devices.Aep.IsPaired:=System.StructuredQueryType.Boolean#True";

    private DeviceWatcher? _watcher;
    private volatile bool _enumerationCompleted;
    private readonly ConcurrentDictionary<string, (string Name, bool Connected, byte? Battery)> _devices = new();

    public event EventHandler<HudEvent>? HudEventRaised;

    public void Initialize()
    {
        App.AltTabHook.LockKeyToggled += OnLockKeyToggled;
        StartBluetoothWatcher();
    }

    private void OnLockKeyToggled(object? sender, (string KeyName, bool IsOn) args)
    {
        if (App.GamingMode.IsActive) return;
        string glyph = args.KeyName == "Caps Lock" ? "\uE752" : "\uE75F";
        Color accent = args.IsOn ? Color.FromArgb(255, 96, 165, 250) : Color.FromArgb(255, 148, 163, 184);
        HudEventRaised?.Invoke(this, new HudEvent(
            glyph,
            args.KeyName,
            args.IsOn ? "ON" : "OFF",
            accent));
    }

    private void StartBluetoothWatcher()
    {
        try
        {
            string[] requestedProps = [PropIsConnected, PropBtBattery];
            _watcher = DeviceInformation.CreateWatcher(
                BluetoothAqsFilter,
                requestedProps,
                DeviceInformationKind.AssociationEndpoint);

            _watcher.Added += OnDeviceAdded;
            _watcher.Updated += OnDeviceUpdated;
            _watcher.Removed += OnDeviceRemoved;
            _watcher.EnumerationCompleted += OnEnumerationCompleted;
            _watcher.Start();
        }
        catch { }
    }

    private void OnDeviceAdded(DeviceWatcher sender, DeviceInformation info)
    {
        try
        {
            bool connected = info.Properties.TryGetValue(PropIsConnected, out object? cObj) && cObj is bool b && b;
            byte? battery = ExtractBattery(info.Properties);
            string name = string.IsNullOrWhiteSpace(info.Name) ? "Bluetooth Device" : info.Name;
            _devices[info.Id] = (name, connected, battery);
        }
        catch { }
    }

    private void OnDeviceUpdated(DeviceWatcher sender, DeviceInformationUpdate update)
    {
        try
        {
            if (!_devices.TryGetValue(update.Id, out var prev)) return;

            bool nextConnected = prev.Connected;
            if (update.Properties.TryGetValue(PropIsConnected, out object? cObj) && cObj is bool b)
            {
                nextConnected = b;
            }

            byte? nextBattery = ExtractBattery(update.Properties) ?? prev.Battery;
            _devices[update.Id] = (prev.Name, nextConnected, nextBattery);

            if (!_enumerationCompleted || nextConnected == prev.Connected || App.GamingMode.IsActive)
            {
                return;
            }

            string subtitle = nextConnected
                ? (nextBattery.HasValue ? $"Connected · {nextBattery.Value}%" : "Connected")
                : "Disconnected";
            Color accent = nextConnected
                ? Color.FromArgb(255, 52, 211, 153)
                : Color.FromArgb(255, 148, 163, 184);

            HudEventRaised?.Invoke(this, new HudEvent("\uE702", prev.Name, subtitle, accent));
        }
        catch { }
    }

    private void OnDeviceRemoved(DeviceWatcher sender, DeviceInformationUpdate update)
    {
        _devices.TryRemove(update.Id, out _);
    }

    private void OnEnumerationCompleted(DeviceWatcher sender, object args)
    {
        _enumerationCompleted = true;
    }

    private static byte? ExtractBattery(IReadOnlyDictionary<string, object> props)
    {
        if (!props.TryGetValue(PropBtBattery, out object? val) || val is null) return null;
        return val switch
        {
            byte b => b,
            int i when i is >= 0 and <= 100 => (byte)i,
            uint u when u <= 100 => (byte)u,
            _ => null
        };
    }

    public void Dispose()
    {
        App.AltTabHook.LockKeyToggled -= OnLockKeyToggled;
        try
        {
            if (_watcher is not null)
            {
                _watcher.Added -= OnDeviceAdded;
                _watcher.Updated -= OnDeviceUpdated;
                _watcher.Removed -= OnDeviceRemoved;
                _watcher.EnumerationCompleted -= OnEnumerationCompleted;
                if (_watcher.Status == DeviceWatcherStatus.Started || _watcher.Status == DeviceWatcherStatus.EnumerationCompleted)
                {
                    _watcher.Stop();
                }
            }
        }
        catch { }
        _watcher = null;
    }
}
