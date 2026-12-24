using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;

namespace Nectar.WinUI.Services;

/// <summary>
/// Detects active Sunshine remote streaming sessions by checking established non-loopback
/// Sunshine RTSP/control stream connections (ports 47984, 47989, 48010) with virtual display
/// metadata as supporting evidence. Never triggers false Streaming Mode during normal desktop
/// use and never overrides Sunshine's display management.
/// </summary>
public sealed class StreamingModeService : IDisposable
{
    public const int DefaultRtspPort = 48010;
    public const string DefaultSunshineLogPath = @"C:\Program Files\Sunshine\config\sunshine.log";

    private readonly object _sync = new();
    private StreamingModeStateMachine _machine = new(disconnectDebouncePolls: 2);
    private readonly SunshineLogSessionTracker _logTracker = new();
    private Timer? _pollTimer;
    private StreamingSessionEvaluation _lastEval = new(false, false, false, false, "Idle");
    private bool _manualOverride;
    private int _rtspPort = DefaultRtspPort;
    private string _sunshineLogPath = DefaultSunshineLogPath;
    private int _disconnectDebouncePolls = 2;
    private bool _useSessionFlag = true;

    public int RtspPort
    {
        get { lock (_sync) return _rtspPort; }
        set { lock (_sync) _rtspPort = value is >= 1 and <= 65535 ? value : DefaultRtspPort; }
    }

    public string SunshineLogPath
    {
        get { lock (_sync) return _sunshineLogPath; }
        set
        {
            lock (_sync)
            {
                string next = string.IsNullOrWhiteSpace(value) ? DefaultSunshineLogPath : value.Trim();
                if (!string.Equals(_sunshineLogPath, next, StringComparison.OrdinalIgnoreCase))
                {
                    _sunshineLogPath = next;
                    _logTracker.Reset();
                }
            }
        }
    }

    public int DisconnectDebouncePolls
    {
        get { lock (_sync) return _disconnectDebouncePolls; }
        set
        {
            int clamped = Math.Clamp(value, 1, 10);
            lock (_sync)
            {
                if (_disconnectDebouncePolls == clamped) return;
                _disconnectDebouncePolls = clamped;
                _machine = new StreamingModeStateMachine(disconnectDebouncePolls: clamped);
            }
        }
    }

    public bool UseSessionFlag
    {
        get { lock (_sync) return _useSessionFlag; }
        set { lock (_sync) _useSessionFlag = value; }
    }

    public static string GetOptionalPrepCommandSnippet() => StreamingModeEvaluator.GetOptionalPrepCommandSnippet();

    public event EventHandler<bool>? StreamingModeChanged;

    public bool IsActive
    {
        get { lock (_sync) return _manualOverride || _machine.IsStreaming; }
    }

    public bool ManualOverride
    {
        get { lock (_sync) return _manualOverride; }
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
            int rtspPort;
            string logPath;
            bool useFlag;
            lock (_sync)
            {
                rtspPort = _rtspPort;
                logPath = _sunshineLogPath;
                useFlag = _useSessionFlag;
            }
            if (!sunshine)
            {
                lock (_sync) _logTracker.Reset();
                TryCleanStalePrepFlag();
            }
            bool rtspEstablished = sunshine && HasActiveRemoteRtspConnection(rtspPort);
            bool logConnected;
            lock (_sync) logConnected = sunshine && _logTracker.PollFile(logPath);
            bool prepFlagActive = sunshine && useFlag && IsOptionalPrepFlagActive();
            bool activeSession = sunshine && (rtspEstablished || logConnected || prepFlagActive);
            IReadOnlyList<DisplayModeSnapshot> displays = activeSession ? EnumerateActiveDisplays() : [];
            var eval = StreamingModeEvaluator.Evaluate(sunshine, activeSession, displays);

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

    private static bool HasActiveRemoteRtspConnection(int rtspPort)
    {
        try
        {
            var conns = IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpConnections();
            foreach (var c in conns)
            {
                if (c.State != TcpState.Established) continue;
                if (c.LocalEndPoint.Port != rtspPort) continue;
                if (IPAddress.IsLoopback(c.RemoteEndPoint.Address)) continue;
                return true;
            }
        }
        catch { }
        return false;
    }

    private static void TryCleanStalePrepFlag()
    {
        try
        {
            string flagPath = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Nectar",
                "sunshine-session.flag");
            if (File.Exists(flagPath)) File.Delete(flagPath);
        }
        catch { }
    }

    private static bool IsOptionalPrepFlagActive()
    {
        try
        {
            string flagPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Nectar", "sunshine-session.flag");
            return File.Exists(flagPath);
        }
        catch { return false; }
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
