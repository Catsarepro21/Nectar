using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;

namespace Nectar.WinUI.Services;

/// <summary>
/// Reads Sunshine session events, an optional prep flag and RTSP state.
/// Display configuration remains under Sunshine's control.
/// </summary>
public sealed class StreamingModeService : IDisposable
{
    public const int DefaultRtspPort = 48010;
    public const string DefaultSunshineLogPath = @"C:\Program Files\Sunshine\config\sunshine.log";

    private readonly object _sync = new();
    private StreamingModeStateMachine _machine = new(disconnectDebouncePolls: 2);
    private readonly SunshineLogSessionTracker _logTracker = new();
    private Timer? _pollTimer;
    private int _refreshing;
    private DateTime? _sessionStart;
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
                _machine.SetDisconnectDebouncePolls(clamped);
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
        if (Interlocked.Exchange(ref _refreshing, 1) != 0) return;
        try
        {
            // The service wrapper can outlive the actual Sunshine host.
            bool sunshine = TryGetHostStart(out var started);
            int rtspPort;
            string logPath;
            bool useFlag;
            lock (_sync)
            {
                rtspPort = _rtspPort;
                logPath = _sunshineLogPath;
                useFlag = _useSessionFlag;
            }
            if (!sunshine || _sessionStart != started)
            {
                lock (_sync) _logTracker.Reset();
                _sessionStart = started;
                if (!sunshine) TryCleanStalePrepFlag();
            }
            bool rtspEstablished = sunshine && HasActiveRemoteRtspConnection(rtspPort);
            bool logConnected;
            lock (_sync)
            {
                bool useLog = sunshine && File.Exists(logPath)
                    && (!started.HasValue || File.GetLastWriteTimeUtc(logPath) >= started.Value);
                logConnected = _logTracker.PollFile(useLog ? logPath : null);
            }
            bool prepFlagActive = sunshine && useFlag && IsOptionalPrepFlagActive(started);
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
        finally { Volatile.Write(ref _refreshing, 0); }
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

    private static bool IsOptionalPrepFlagActive(DateTime? started)
    {
        try
        {
            string flagPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Nectar", "sunshine-session.flag");
            return File.Exists(flagPath) && (!started.HasValue || File.GetLastWriteTimeUtc(flagPath) >= started.Value);
        }
        catch { return false; }
    }

    private static bool TryGetHostStart(out DateTime? started)
    {
        started = null;
        var hosts = Process.GetProcessesByName("sunshine");
        foreach (var host in hosts)
        {
            using (host)
            {
                try
                {
                    var start = host.StartTime.ToUniversalTime();
                    if (started is null || start > started.Value) started = start;
                }
                catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
                {
                    // The host may run as a different user.
                }
            }
        }
        return hosts.Length > 0;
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
