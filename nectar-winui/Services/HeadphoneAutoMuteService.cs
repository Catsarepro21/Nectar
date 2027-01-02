using System.Runtime.InteropServices;

namespace Nectar.WinUI.Services;

public enum AudioEndpointFormFactor
{
    RemoteNetworkDevice = 0,
    Speakers = 1,
    LineLevel = 2,
    Headphones = 3,
    Microphone = 4,
    Headset = 5,
    Handset = 6,
    UnknownDigitalPassthrough = 7,
    Spdif = 8,
    DigitalAudioDisplayDevice = 9,
    UnknownFormFactor = 10
}

/// <summary>
/// Pure state machine for Auto-Mute on Headphone Unplug.
/// Triggers speaker mute only when transitioning from a personal headphone/headset endpoint
/// to a non-headphone fallback endpoint (speakers, monitor audio, line-out) that isn't already muted.
/// </summary>
public sealed class HeadphoneAutoMuteEngine
{
    public const int ComboJackDebounceMs = 200;

    private string? _activeDeviceId;
    private AudioEndpointFormFactor _activeFormFactor = AudioEndpointFormFactor.UnknownFormFactor;

    public static bool IsPersonalHeadphone(AudioEndpointFormFactor formFactor)
        => formFactor == AudioEndpointFormFactor.Headphones || formFactor == AudioEndpointFormFactor.Headset;

    public static bool IsPersonalHeadphoneByNameHint(string? friendlyName)
    {
        if (string.IsNullOrWhiteSpace(friendlyName)) return false;
        string lower = friendlyName.ToLowerInvariant();
        return lower.Contains("headphone", StringComparison.Ordinal) ||
               lower.Contains("headset", StringComparison.Ordinal) ||
               lower.Contains("airpods", StringComparison.Ordinal) ||
               lower.Contains("earbuds", StringComparison.Ordinal) ||
               lower.Contains("earphone", StringComparison.Ordinal) ||
               lower.Contains("buds", StringComparison.Ordinal);
    }

    public static bool ShouldAutoMuteTransition(
        string? previousDeviceId,
        AudioEndpointFormFactor previousFormFactor,
        string? newDeviceId,
        AudioEndpointFormFactor newFormFactor,
        bool newDeviceAlreadyMuted)
    {
        if (string.IsNullOrWhiteSpace(previousDeviceId) || string.IsNullOrWhiteSpace(newDeviceId))
        {
            return false;
        }
        if (string.Equals(previousDeviceId, newDeviceId, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        if (!IsPersonalHeadphone(previousFormFactor))
        {
            return false;
        }
        if (IsPersonalHeadphone(newFormFactor))
        {
            return false;
        }
        return !newDeviceAlreadyMuted;
    }

    public void SeedInitialEndpoint(string? deviceId, AudioEndpointFormFactor formFactor)
    {
        _activeDeviceId = deviceId;
        _activeFormFactor = formFactor;
    }

    public bool OnDefaultRenderEndpointChanged(string? newDeviceId, AudioEndpointFormFactor newFormFactor, bool newDeviceAlreadyMuted)
    {
        bool shouldMute = ShouldAutoMuteTransition(
            _activeDeviceId,
            _activeFormFactor,
            newDeviceId,
            newFormFactor,
            newDeviceAlreadyMuted);

        _activeDeviceId = newDeviceId;
        _activeFormFactor = newFormFactor;
        return shouldMute;
    }
}

/// <summary>
/// Event-driven Core Audio endpoint monitor that automatically mutes fallback speakers
/// when headphones or a headset unplug, preventing accidental loud playback.
/// </summary>
public sealed class HeadphoneAutoMuteService : IDisposable
{
    private static readonly Guid ClsidEnumerator = new("BCDE0395-E52F-467C-8E3D-C4579291692E");
    private static readonly Guid FormFactorFmtId = new("1DA5D803-D492-4EDD-8C23-E0C0FFEE7F0E");

    private readonly object _sync = new();
    private readonly HeadphoneAutoMuteEngine _engine = new();
    private Func<bool>? _getMuted;
    private Action<bool>? _setMuted;
    private INectarDeviceEnumerator? _enumerator;
    private EndpointNotificationSink? _sink;
    private Timer? _debounceTimer;
    private string? _pendingDeviceId;
    private volatile bool _isEnabled = true;
    private bool _disposed;

    public bool IsEnabled
    {
        get => _isEnabled;
        set => _isEnabled = value;
    }

    public event EventHandler<string>? SpeakersAutoMuted;

    public void Start(Func<bool> getMuted, Action<bool> setMuted)
    {
        if (!OperatingSystem.IsWindows()) return;
        lock (_sync)
        {
            if (_disposed || _enumerator is not null) return;
            _getMuted = getMuted;
            _setMuted = setMuted;

            try
            {
                var t = Type.GetTypeFromCLSID(ClsidEnumerator);
                if (t is null) return;
                if (Activator.CreateInstance(t) is not INectarDeviceEnumerator enumerator) return;

                _enumerator = enumerator;
                if (TryReadDefaultRenderEndpoint(enumerator, out string? initId, out var initForm))
                {
                    _engine.SeedInitialEndpoint(initId, initForm);
                }

                _sink = new EndpointNotificationSink(this);
                int hr = _enumerator.RegisterEndpointNotificationCallback(_sink);
                if (hr != 0)
                {
                    SafeRelease(_enumerator);
                    _enumerator = null;
                    _sink = null;
                }
            }
            catch
            {
                SafeRelease(_enumerator);
                _enumerator = null;
                _sink = null;
            }
        }
    }

    internal void ScheduleDefaultRenderChanged(string? deviceId)
    {
        if (_disposed) return;
        lock (_sync)
        {
            if (_disposed) return;
            _pendingDeviceId = deviceId;
            if (_debounceTimer is null)
            {
                _debounceTimer = new Timer(_ => ProcessDebouncedEndpointChange(), null, HeadphoneAutoMuteEngine.ComboJackDebounceMs, Timeout.Infinite);
            }
            else
            {
                _debounceTimer.Change(HeadphoneAutoMuteEngine.ComboJackDebounceMs, Timeout.Infinite);
            }
        }
    }

    private void ProcessDebouncedEndpointChange()
    {
        string? targetId;
        INectarDeviceEnumerator? enumerator;
        Func<bool>? getMuted;
        Action<bool>? setMuted;

        lock (_sync)
        {
            if (_disposed || _enumerator is null) return;
            targetId = _pendingDeviceId;
            enumerator = _enumerator;
            getMuted = _getMuted;
            setMuted = _setMuted;
        }

        try
        {
            AudioEndpointFormFactor formFactor = ReadFormFactorForDevice(enumerator, targetId);
            bool alreadyMuted = getMuted is not null && getMuted();

            bool shouldMute;
            lock (_sync)
            {
                shouldMute = _engine.OnDefaultRenderEndpointChanged(targetId, formFactor, alreadyMuted);
            }

            if (shouldMute && _isEnabled && setMuted is not null)
            {
                setMuted(true);
                SpeakersAutoMuted?.Invoke(this, "Headphones unplugged — speakers muted");
            }
        }
        catch { }
    }

    private static bool TryReadDefaultRenderEndpoint(
        INectarDeviceEnumerator enumerator,
        out string? deviceId,
        out AudioEndpointFormFactor formFactor)
    {
        deviceId = null;
        formFactor = AudioEndpointFormFactor.UnknownFormFactor;
        INectarDevice? dev = null;
        try
        {
            if (enumerator.GetDefaultAudioEndpoint(0, 1, out dev) != 0 || dev is null)
            {
                if (enumerator.GetDefaultAudioEndpoint(0, 0, out dev) != 0 || dev is null)
                    return false;
            }
            if (dev.GetId(out string? id) != 0 || string.IsNullOrWhiteSpace(id)) return false;
            deviceId = id;
            formFactor = ReadDeviceFormFactor(dev);
            return true;
        }
        catch { return false; }
        finally { SafeRelease(dev); }
    }

    private static AudioEndpointFormFactor ReadFormFactorForDevice(INectarDeviceEnumerator enumerator, string? deviceId)
    {
        if (string.IsNullOrWhiteSpace(deviceId)) return AudioEndpointFormFactor.UnknownFormFactor;
        INectarDevice? dev = null;
        try
        {
            if (enumerator.GetDevice(deviceId, out dev) != 0 || dev is null)
            {
                return AudioEndpointFormFactor.UnknownFormFactor;
            }
            return ReadDeviceFormFactor(dev);
        }
        catch { return AudioEndpointFormFactor.UnknownFormFactor; }
        finally { SafeRelease(dev); }
    }

    private static AudioEndpointFormFactor ReadDeviceFormFactor(INectarDevice dev)
    {
        INectarPropertyStore? store = null;
        try
        {
            if (dev.OpenPropertyStore(0 /* STGM_READ */, out store) != 0 || store is null)
            {
                return AudioEndpointFormFactor.UnknownFormFactor;
            }
            var key = new PropKey { FmtId = FormFactorFmtId, Pid = 0 };
            if (store.GetValue(ref key, out PropVariant val) == 0)
            {
                uint raw = val.UIntVal;
                if (raw <= (uint)AudioEndpointFormFactor.UnknownFormFactor)
                {
                    return (AudioEndpointFormFactor)raw;
                }
            }
        }
        catch { }
        finally { SafeRelease(store); }
        return AudioEndpointFormFactor.UnknownFormFactor;
    }

    private static void SafeRelease(object? obj)
    {
        if (obj is null) return;
        try
        {
            if (OperatingSystem.IsWindows() && Marshal.IsComObject(obj)) Marshal.ReleaseComObject(obj);
        }
        catch { }
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed) return;
            _disposed = true;
            _debounceTimer?.Dispose();
            _debounceTimer = null;
            if (_enumerator is not null && _sink is not null)
            {
                try { _ = _enumerator.UnregisterEndpointNotificationCallback(_sink); } catch { }
            }
            SafeRelease(_enumerator);
            _enumerator = null;
            _sink = null;
        }
    }

    private sealed class EndpointNotificationSink(HeadphoneAutoMuteService owner) : INectarNotificationClient
    {
        public int OnDeviceStateChanged(string pwstrDeviceId, uint dwNewState) => 0;
        public int OnDeviceAdded(string pwstrDeviceId) => 0;
        public int OnDeviceRemoved(string pwstrDeviceId) => 0;
        public int OnPropertyValueChanged(string pwstrDeviceId, PropKey key) => 0;

        public int OnDefaultDeviceChanged(int flow, int role, string pwstrDefaultDeviceId)
        {
            // flow == 0 (eRender), role == 1 (eMultimedia) or 0 (eConsole)
            if (flow == 0 && (role == 1 || role == 0))
            {
                owner.ScheduleDefaultRenderChanged(pwstrDefaultDeviceId);
            }
            return 0;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PropKey
    {
        public Guid FmtId;
        public uint Pid;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct PropVariant
    {
        [FieldOffset(0)] public ushort Vt;
        [FieldOffset(8)] public uint UIntVal;
        [FieldOffset(8)] public IntPtr PtrVal;
    }

    [ComImport, Guid("7991EEC9-7E89-4D85-8390-6C703CEC60C0"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface INectarNotificationClient
    {
        [PreserveSig] int OnDeviceStateChanged([MarshalAs(UnmanagedType.LPWStr)] string pwstrDeviceId, uint dwNewState);
        [PreserveSig] int OnDeviceAdded([MarshalAs(UnmanagedType.LPWStr)] string pwstrDeviceId);
        [PreserveSig] int OnDeviceRemoved([MarshalAs(UnmanagedType.LPWStr)] string pwstrDeviceId);
        [PreserveSig] int OnDefaultDeviceChanged(int flow, int role, [MarshalAs(UnmanagedType.LPWStr)] string pwstrDefaultDeviceId);
        [PreserveSig] int OnPropertyValueChanged([MarshalAs(UnmanagedType.LPWStr)] string pwstrDeviceId, PropKey key);
    }

    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface INectarDeviceEnumerator
    {
        [PreserveSig] int EnumAudioEndpoints(int dataFlow, int stateMask, out IntPtr devices);
        [PreserveSig] int GetDefaultAudioEndpoint(int dataFlow, int role, out INectarDevice? endpoint);
        [PreserveSig] int GetDevice([MarshalAs(UnmanagedType.LPWStr)] string pwstrId, out INectarDevice? device);
        [PreserveSig] int RegisterEndpointNotificationCallback(INectarNotificationClient client);
        [PreserveSig] int UnregisterEndpointNotificationCallback(INectarNotificationClient client);
    }

    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface INectarDevice
    {
        [PreserveSig] int Activate(ref Guid iid, int dwClsCtx, IntPtr pActivationParams, [MarshalAs(UnmanagedType.IUnknown)] out object? ppInterface);
        [PreserveSig] int OpenPropertyStore(int stgmAccess, out INectarPropertyStore? ppProperties);
        [PreserveSig] int GetId([MarshalAs(UnmanagedType.LPWStr)] out string? ppstrId);
    }

    [ComImport, Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface INectarPropertyStore
    {
        [PreserveSig] int GetCount(out uint count);
        [PreserveSig] int GetAt(uint index, out PropKey key);
        [PreserveSig] int GetValue(ref PropKey key, out PropVariant value);
    }
}
