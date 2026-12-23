using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Nectar.WinUI.Services;

/// <summary>
/// Detects active Sunshine / Moonlight streaming sessions and virtual displays
/// (IddSampleDriver / SudoVDA / 1080p@60Hz virtual stream display) with minimal overhead.
/// Automatically enters Streaming Mode without overriding Sunshine's display management,
/// and restores Nectar's previous overlay/RGB state on disconnect.
/// </summary>
public sealed class StreamingModeService : IDisposable
{
    private readonly object _sync = new();
    private readonly StreamingModeStateMachine _machine = new(disconnectDebouncePolls: 2);
    private Timer? _pollTimer;
    private StreamingSessionEvaluation _lastEval = new(false, false, false, "Idle");
    private bool _manualOverride;

    public event EventHandler<bool>? StreamingModeChanged;

    public bool IsActive
    {
        get { lock (_sync) return _manualOverride || _machine.IsStreaming; }
    }

    public StreamingSessionEvaluation LastEvaluation
    {
        get { lock (_sync) return _lastEval; }
    }

    public void Initialize()
    {
        lock (_sync)
        {
            _pollTimer?.Dispose();
            // Low-frequency 10s check; lightweight process name + display enum only when Sunshine exists
            _pollTimer = new Timer(_ => RefreshNow(), null, TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(10));
        }
    }

    public void SetManualOverride(bool active)
    {
        bool prev;
        bool next;
        lock (_sync)
        {
            prev = _manualOverride || _machine.IsStreaming;
            _manualOverride = active;
            next = _manualOverride || _machine.IsStreaming;
        }
        if (prev != next)
        {
            StreamingModeChanged?.Invoke(this, next);
        }
    }

    public void RefreshNow()
    {
        try
        {
            bool sunshine = IsAnyProcessRunning("sunshine", "sunshinesvc");
            bool moonlight = IsAnyProcessRunning("Moonlight");
            IReadOnlyList<DisplayModeSnapshot> displays = sunshine ? EnumerateActiveDisplays() : [];
            var eval = StreamingModeEvaluator.Evaluate(sunshine, displays, moonlight);

            bool changed;
            bool isNowActive;
            lock (_sync)
            {
                bool prevCombined = _manualOverride || _machine.IsStreaming;
                _lastEval = eval;
                _ = _machine.Update(eval);
                isNowActive = _manualOverride || _machine.IsStreaming;
                changed = prevCombined != isNowActive;
            }

            if (changed)
            {
                StreamingModeChanged?.Invoke(this, isNowActive);
            }
        }
        catch { }
    }

    private static bool IsAnyProcessRunning(params string[] names)
    {
        foreach (string name in names)
        {
            try
            {
                var procs = Process.GetProcessesByName(name);
                bool any = procs.Length > 0;
                foreach (var p in procs) p.Dispose();
                if (any) return true;
            }
            catch { }
        }
        return false;
    }

    private static List<DisplayModeSnapshot> EnumerateActiveDisplays()
    {
        var result = new List<DisplayModeSnapshot>();
        try
        {
            var dd = new DISPLAY_DEVICEW { cb = Marshal.SizeOf<DISPLAY_DEVICEW>() };
            for (uint i = 0; EnumDisplayDevicesW(null, i, ref dd, 0); i++)
            {
                const uint DISPLAY_DEVICE_ACTIVE = 0x00000001;
                const uint DISPLAY_DEVICE_PRIMARY_DEVICE = 0x00000004;
                if ((dd.StateFlags & DISPLAY_DEVICE_ACTIVE) != 0)
                {
                    var dm = new DEVMODEW { dmSize = (ushort)Marshal.SizeOf<DEVMODEW>() };
                    if (EnumDisplaySettingsW(dd.DeviceName, -1 /* ENUM_CURRENT_SETTINGS */, ref dm))
                    {
                        result.Add(new DisplayModeSnapshot(
                            dd.DeviceName ?? string.Empty,
                            dd.DeviceString ?? string.Empty,
                            (int)dm.dmPelsWidth,
                            (int)dm.dmPelsHeight,
                            (int)dm.dmDisplayFrequency,
                            (dd.StateFlags & DISPLAY_DEVICE_PRIMARY_DEVICE) != 0));
                    }
                }
                dd.cb = Marshal.SizeOf<DISPLAY_DEVICEW>();
            }
        }
        catch { }
        return result;
    }

    public void Dispose()
    {
        lock (_sync)
        {
            _pollTimer?.Dispose();
            _pollTimer = null;
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DISPLAY_DEVICEW
    {
        public int cb;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string DeviceName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string DeviceString;
        public uint StateFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string DeviceID;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string DeviceKey;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DEVMODEW
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string dmDeviceName;
        public ushort dmSpecVersion;
        public ushort dmDriverVersion;
        public ushort dmSize;
        public ushort dmDriverExtra;
        public uint dmFields;
        public int dmPositionX;
        public int dmPositionY;
        public uint dmDisplayOrientation;
        public uint dmDisplayFixedOutput;
        public short dmColor;
        public short dmDuplex;
        public short dmYResolution;
        public short dmTTOption;
        public short dmCollate;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string dmFormName;
        public ushort dmLogPixels;
        public uint dmBitsPerPel;
        public uint dmPelsWidth;
        public uint dmPelsHeight;
        public uint dmDisplayFlags;
        public uint dmDisplayFrequency;
        public uint dmICMMethod;
        public uint dmICMIntent;
        public uint dmMediaType;
        public uint dmDitherType;
        public uint dmReserved1;
        public uint dmReserved2;
        public uint dmPanningWidth;
        public uint dmPanningHeight;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool EnumDisplayDevicesW(string? lpDevice, uint iDevNum, ref DISPLAY_DEVICEW lpDisplayDevice, uint dwFlags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool EnumDisplaySettingsW(string lpszDeviceName, int iModeNum, ref DEVMODEW lpDevMode);
}
