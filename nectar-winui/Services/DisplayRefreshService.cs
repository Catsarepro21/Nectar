using System.Runtime.InteropServices;

namespace Nectar.WinUI.Services;

public sealed record DisplayRefreshSnapshot(int CurrentHz, IReadOnlyList<int> SupportedRatesHz);

/// <summary>
/// Pure Win32 primary-display refresh rate enumerator &amp; one-click switcher
/// (EnumDisplaySettingsW + ChangeDisplaySettingsExW) for the Liquid Glass Displays Flyout.
/// Zero background polling; runs strictly on demand when the user opens or clicks the flyout.
/// </summary>
public static class DisplayRefreshService
{
    private const int EnumCurrentSettings = -1;
    private const uint DmDisplayFrequency = 0x00400000;
    private const uint CdsUpdateRegistry = 0x00000001;
    private const int DispChangeSuccessful = 0;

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
    private static extern bool EnumDisplaySettingsW(string? lpszDeviceName, int iModeNum, ref DEVMODEW lpDevMode);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int ChangeDisplaySettingsExW(string? lpszDeviceName, ref DEVMODEW lpDevMode, IntPtr hwnd, uint dwflags, IntPtr lParam);

    public static IReadOnlyList<int> FilterAndSortRates(IEnumerable<int> rawRates, int currentHz)
    {
        var set = new SortedSet<int>();
        foreach (int r in rawRates)
        {
            if (r >= 30 && r <= 540) set.Add(r);
        }
        if (currentHz >= 30 && currentHz <= 540) set.Add(currentHz);
        if (set.Count <= 5) return [.. set];

        // Keep lowest, highest, current, and evenly spaced notable tiers (e.g. 60, 120, 144, 180)
        var notable = new SortedSet<int> { set.Min, set.Max };
        if (currentHz >= 30) notable.Add(currentHz);
        foreach (int pref in new[] { 60, 120, 144, 165, 180, 240 })
        {
            if (notable.Count >= 5) break;
            if (set.Contains(pref)) notable.Add(pref);
        }
        foreach (int r in set)
        {
            if (notable.Count >= 5) break;
            notable.Add(r);
        }
        return [.. notable];
    }

    public static DisplayRefreshSnapshot QueryPrimaryDisplay()
    {
        try
        {
            var cur = new DEVMODEW { dmSize = (ushort)Marshal.SizeOf<DEVMODEW>() };
            if (!EnumDisplaySettingsW(null, EnumCurrentSettings, ref cur))
            {
                return new DisplayRefreshSnapshot(60, [60]);
            }

            int currentHz = (int)cur.dmDisplayFrequency;
            var matching = new List<int> { currentHz };
            var mode = new DEVMODEW { dmSize = (ushort)Marshal.SizeOf<DEVMODEW>() };
            for (int i = 0; i < 512 && EnumDisplaySettingsW(null, i, ref mode); i++)
            {
                if (mode.dmPelsWidth == cur.dmPelsWidth &&
                    mode.dmPelsHeight == cur.dmPelsHeight &&
                    mode.dmBitsPerPel == cur.dmBitsPerPel &&
                    mode.dmDisplayOrientation == cur.dmDisplayOrientation)
                {
                    matching.Add((int)mode.dmDisplayFrequency);
                }
            }

            return new DisplayRefreshSnapshot(currentHz, FilterAndSortRates(matching, currentHz));
        }
        catch
        {
            return new DisplayRefreshSnapshot(60, [60]);
        }
    }

    public static (bool Ok, string Message) SetPrimaryRefreshRate(int targetHz)
    {
        if (targetHz < 30 || targetHz > 540)
            return (false, $"Unsupported refresh rate {targetHz}Hz");

        try
        {
            var dm = new DEVMODEW { dmSize = (ushort)Marshal.SizeOf<DEVMODEW>() };
            if (!EnumDisplaySettingsW(null, EnumCurrentSettings, ref dm))
                return (false, "Could not query primary display mode");

            if ((int)dm.dmDisplayFrequency == targetHz)
                return (true, $"Already at {targetHz}Hz");

            dm.dmDisplayFrequency = (uint)targetHz;
            dm.dmFields = DmDisplayFrequency;
            int res = ChangeDisplaySettingsExW(null, ref dm, IntPtr.Zero, CdsUpdateRegistry, IntPtr.Zero);
            return res == DispChangeSuccessful
                ? (true, $"Switched display to {targetHz}Hz")
                : (false, $"Windows rejected {targetHz}Hz (code {res})");
        }
        catch (Exception ex)
        {
            return (false, $"Refresh switch failed: {ex.Message}");
        }
    }
}
