using System.Runtime.InteropServices;
using Nectar.WinUI.Interop;

namespace Nectar.WinUI.Services;

public sealed record PhysicalMonitorSnapshot(
    int Index,
    string Name,
    int HardwarePercent,
    bool SupportsDdc,
    bool IsPrimary);

/// <summary>
/// Unified multi-monitor DDC/CI + WMI brightness controller with serialized I2C background writes
/// and Sub-Zero Obsidian Veil coordination.
/// </summary>
public sealed class DisplayBrightnessService : IDisposable
{
    private readonly object _sync = new();
    private readonly DdcWriteThrottler _ddcThrottler = new(minIntervalMs: 65);
    private int _unifiedLevel = 75;
    private byte _currentVeilAlpha;
    private bool _syncAllMonitors = true;
    private volatile bool _disposed;
    private readonly object _hwWorkerSync = new();
    private int? _pendingHwTarget;
    private bool _pendingSyncAll;
    private bool _hwWorkerRunning;

    private void EnqueueCoalescedHardwareWrite(int hwTarget, bool syncAll)
    {
        bool startWorker = false;
        lock (_hwWorkerSync)
        {
            _pendingHwTarget = hwTarget;
            _pendingSyncAll = syncAll;
            if (!_hwWorkerRunning)
            {
                _hwWorkerRunning = true;
                startWorker = true;
            }
        }
        if (!startWorker) return;

        _ = Task.Run(() =>
        {
            while (!_disposed)
            {
                int target;
                bool sync;
                lock (_hwWorkerSync)
                {
                    if (!_pendingHwTarget.HasValue)
                    {
                        _hwWorkerRunning = false;
                        return;
                    }
                    target = _pendingHwTarget.Value;
                    sync = _pendingSyncAll;
                    _pendingHwTarget = null;
                }
                ApplyHardwareBrightnessInternal(target, sync);
            }
            lock (_hwWorkerSync) { _hwWorkerRunning = false; _pendingHwTarget = null; }
        });
    }

    public int UnifiedLevel
    {
        get { lock (_sync) return _unifiedLevel; }
    }

    public byte CurrentVeilAlpha
    {
        get { lock (_sync) return _currentVeilAlpha; }
    }

    public bool SyncAllMonitors
    {
        get { lock (_sync) return _syncAllMonitors; }
        set { lock (_sync) _syncAllMonitors = value; }
    }

    public event EventHandler<UnifiedBrightnessSplit>? BrightnessChanged;

    public void InitializeFromHardware()
    {
        _ = Task.Run(() =>
        {
            int hw = App.SystemControl.GetBrightnessPercent();
            if (hw is >= 0 and <= 100)
            {
                lock (_sync) _unifiedLevel = hw;
                BrightnessChanged?.Invoke(this, DisplayBrightnessEngine.SplitUnifiedLevel(hw));
            }
        });
    }

    /// <summary>
    /// Applies a unified brightness level (-80..100). Veil updates immediately; hardware DDC/CI
    /// I2C writes are coalesced and serialized on a worker thread so scrubbing never stalls the UI.
    /// </summary>
    public UnifiedBrightnessSplit SetUnifiedLevel(int unifiedLevel, bool forceHardwareWrite = false)
    {
        var split = DisplayBrightnessEngine.SplitUnifiedLevel(unifiedLevel);
        bool shouldWriteHw;
        lock (_sync)
        {
            _unifiedLevel = split.UnifiedLevel;
            _currentVeilAlpha = split.VeilAlphaByte;
            shouldWriteHw = _ddcThrottler.ShouldDispatch(split.HardwarePercent, Environment.TickCount64, forceHardwareWrite);
        }

        BrightnessChanged?.Invoke(this, split);

        if (shouldWriteHw && !_disposed)
        {
            EnqueueCoalescedHardwareWrite(split.HardwarePercent, SyncAllMonitors);
        }

        return split;
    }

    public UnifiedBrightnessSplit StepUnifiedLevel(int delta)
        => SetUnifiedLevel(UnifiedLevel + delta, forceHardwareWrite: false);

    public UnifiedBrightnessSplit ResetSubZeroVeil()
        => SetUnifiedLevel(Math.Max(15, UnifiedLevel), forceHardwareWrite: true);

    public IReadOnlyList<PhysicalMonitorSnapshot> EnumerateMonitors()
    {
        var list = new List<PhysicalMonitorSnapshot>();
        try
        {
            int idx = 0;
            bool Callback(IntPtr hMonitor, IntPtr hdc, ref Win32InteropHelper.RECT rect, IntPtr data)
            {
                var info = new Win32InteropHelper.MONITORINFO { cbSize = Marshal.SizeOf<Win32InteropHelper.MONITORINFO>() };
                bool isPrimary = Win32InteropHelper.GetMonitorInfo(hMonitor, ref info) && (info.dwFlags & 1) != 0;

                if (GetNumberOfPhysicalMonitorsFromHMONITOR(hMonitor, out uint count) && count > 0)
                {
                    var physicals = new PHYSICAL_MONITOR[count];
                    if (GetPhysicalMonitorsFromHMONITOR(hMonitor, count, physicals))
                    {
                        try
                        {
                            for (int i = 0; i < physicals.Length; i++)
                            {
                                var pm = physicals[i];
                                string desc = string.IsNullOrWhiteSpace(pm.szPhysicalMonitorDescription)
                                    ? $"Display {idx + 1}"
                                    : pm.szPhysicalMonitorDescription.Trim();
                                int pct = Math.Clamp(UnifiedLevel, 0, 100);
                                bool supports = false;
                                if (pm.hPhysicalMonitor != IntPtr.Zero &&
                                    GetMonitorBrightness(pm.hPhysicalMonitor, out uint min, out uint cur, out uint max) &&
                                    max > min)
                                {
                                    pct = (int)Math.Round((cur - min) * 100.0 / (max - min));
                                    supports = true;
                                }
                                list.Add(new PhysicalMonitorSnapshot(idx++, desc, pct, supports, isPrimary));
                            }
                        }
                        finally
                        {
                            _ = DestroyPhysicalMonitors(count, physicals);
                        }
                    }
                }
                else
                {
                    list.Add(new PhysicalMonitorSnapshot(idx++, $"Display {idx}", Math.Clamp(UnifiedLevel, 0, 100), false, isPrimary));
                }

                return true;
            }

            _ = EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, Callback, IntPtr.Zero);
        }
        catch { }

        if (list.Count == 0)
        {
            list.Add(new PhysicalMonitorSnapshot(0, "Primary Display", Math.Clamp(UnifiedLevel, 0, 100), App.SystemControl.IsBrightnessSupported, true));
        }

        return list;
    }

    public bool SetMonitorHardwareBrightness(int monitorIndex, int percent)
    {
        int clamped = Math.Clamp(percent, 0, 100);
        bool anySet = false;
        int idx = 0;

        bool Callback(IntPtr hMonitor, IntPtr hdc, ref Win32InteropHelper.RECT rect, IntPtr data)
        {
            if (GetNumberOfPhysicalMonitorsFromHMONITOR(hMonitor, out uint count) && count > 0)
            {
                var physicals = new PHYSICAL_MONITOR[count];
                if (GetPhysicalMonitorsFromHMONITOR(hMonitor, count, physicals))
                {
                    try
                    {
                        for (int i = 0; i < physicals.Length; i++)
                        {
                            if (idx == monitorIndex && physicals[i].hPhysicalMonitor != IntPtr.Zero &&
                                GetMonitorBrightness(physicals[i].hPhysicalMonitor, out uint min, out _, out uint max) &&
                                max > min)
                            {
                                uint target = min + (uint)Math.Round((max - min) * (clamped / 100.0));
                                if (SetMonitorBrightness(physicals[i].hPhysicalMonitor, target)) anySet = true;
                            }
                            idx++;
                        }
                    }
                    finally
                    {
                        _ = DestroyPhysicalMonitors(count, physicals);
                    }
                }
            }
            else
            {
                idx++;
            }
            return true;
        }

        try { _ = EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, Callback, IntPtr.Zero); }
        catch { }

        if (!anySet && monitorIndex == 0)
        {
            anySet = App.SystemControl.SetBrightnessPercent(clamped);
        }
        return anySet;
    }

    /// <summary>
    /// Switches DDC/CI VCP 0x60 input source on the target monitor (default primary / index 0).
    /// </summary>
    public (bool Ok, string Message) SwitchMonitorInputSource(byte vcpInputValue, int monitorIndex = 0)
    {
        string label = DisplayBrightnessEngine.GetInputSourceLabel(vcpInputValue);
        bool switched = false;
        int idx = 0;

        bool Callback(IntPtr hMonitor, IntPtr hdc, ref Win32InteropHelper.RECT rect, IntPtr data)
        {
            if (GetNumberOfPhysicalMonitorsFromHMONITOR(hMonitor, out uint count) && count > 0)
            {
                var physicals = new PHYSICAL_MONITOR[count];
                if (GetPhysicalMonitorsFromHMONITOR(hMonitor, count, physicals))
                {
                    try
                    {
                        for (int i = 0; i < physicals.Length; i++)
                        {
                            if (idx == monitorIndex && physicals[i].hPhysicalMonitor != IntPtr.Zero)
                            {
                                if (SetVCPFeature(physicals[i].hPhysicalMonitor, DisplayBrightnessEngine.VcpInputSourceCode, vcpInputValue))
                                {
                                    switched = true;
                                }
                            }
                            idx++;
                        }
                    }
                    finally
                    {
                        _ = DestroyPhysicalMonitors(count, physicals);
                    }
                }
            }
            else
            {
                idx++;
            }
            return true;
        }

        try { _ = EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, Callback, IntPtr.Zero); }
        catch (Exception ex) { return (false, ex.Message); }

        return switched
            ? (true, $"Switched Display {monitorIndex + 1} to {label}")
            : (false, $"Monitor did not accept DDC/CI input {label} (ensure DDC/CI is enabled in OSD)");
    }

    private void ApplyHardwareBrightnessInternal(int percent, bool syncAll)
    {
        int clamped = Math.Clamp(percent, 0, 100);
        bool anyDdc = false;

        if (syncAll)
        {
            bool Callback(IntPtr hMonitor, IntPtr hdc, ref Win32InteropHelper.RECT rect, IntPtr data)
            {
                if (GetNumberOfPhysicalMonitorsFromHMONITOR(hMonitor, out uint count) && count > 0)
                {
                    var physicals = new PHYSICAL_MONITOR[count];
                    if (GetPhysicalMonitorsFromHMONITOR(hMonitor, count, physicals))
                    {
                        try
                        {
                            foreach (var pm in physicals)
                            {
                                if (pm.hPhysicalMonitor != IntPtr.Zero &&
                                    GetMonitorBrightness(pm.hPhysicalMonitor, out uint min, out _, out uint max) &&
                                    max > min)
                                {
                                    uint target = min + (uint)Math.Round((max - min) * (clamped / 100.0));
                                    if (SetMonitorBrightness(pm.hPhysicalMonitor, target)) anyDdc = true;
                                }
                            }
                        }
                        finally
                        {
                            _ = DestroyPhysicalMonitors(count, physicals);
                        }
                    }
                }
                return true;
            }

            try { _ = EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, Callback, IntPtr.Zero); }
            catch { }
        }

        if (!anyDdc)
        {
            _ = App.SystemControl.SetBrightnessPercent(clamped);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        lock (_sync)
        {
            _currentVeilAlpha = 0;
        }
        BrightnessChanged?.Invoke(this, DisplayBrightnessEngine.SplitUnifiedLevel(Math.Max(0, _unifiedLevel)));
    }

    private delegate bool MonitorEnumProc(IntPtr hMonitor, IntPtr hdcMonitor, ref Win32InteropHelper.RECT lprcMonitor, IntPtr dwData);

    [DllImport("user32.dll")]
    private static extern bool EnumDisplayMonitors(IntPtr hdc, IntPtr lprcClip, MonitorEnumProc lpfnEnum, IntPtr dwData);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct PHYSICAL_MONITOR
    {
        public IntPtr hPhysicalMonitor;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string szPhysicalMonitorDescription;
    }

    [DllImport("dxva2.dll", SetLastError = true)]
    private static extern bool GetNumberOfPhysicalMonitorsFromHMONITOR(IntPtr hMonitor, out uint pdwNumberOfPhysicalMonitors);

    [DllImport("dxva2.dll", SetLastError = true)]
    private static extern bool GetPhysicalMonitorsFromHMONITOR(IntPtr hMonitor, uint dwPhysicalMonitorArraySize, [Out] PHYSICAL_MONITOR[] pPhysicalMonitorArray);

    [DllImport("dxva2.dll", SetLastError = true)]
    private static extern bool DestroyPhysicalMonitors(uint dwPhysicalMonitorArraySize, [In] PHYSICAL_MONITOR[] pPhysicalMonitorArray);

    [DllImport("dxva2.dll", SetLastError = true)]
    private static extern bool GetMonitorBrightness(IntPtr hMonitor, out uint pdwMinimumBrightness, out uint pdwCurrentBrightness, out uint pdwMaximumBrightness);

    [DllImport("dxva2.dll", SetLastError = true)]
    private static extern bool SetMonitorBrightness(IntPtr hMonitor, uint dwNewBrightness);

    [DllImport("dxva2.dll", SetLastError = true)]
    private static extern bool SetVCPFeature(IntPtr hMonitor, byte bVCPCode, uint dwNewValue);
}
