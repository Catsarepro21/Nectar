using System.Runtime.InteropServices;
using System.Text;

namespace Nectar.WinUI.Services;

public sealed record BluetoothBatteryDevice(string Name, int BatteryPercent);

/// <summary>
/// On-demand, zero-timer Bluetooth battery reader using Windows PnP DEVPKEY_Bluetooth_Battery.
/// Caches results for 30s and strictly frees all SetupAPI handles.
/// </summary>
public sealed class BluetoothBatteryService
{
    private const uint DIGCF_PRESENT = 0x00000002;
    private const uint DIGCF_ALLCLASSES = 0x00000004;
    private const uint DEVPROP_TYPE_BYTE = 0x00000003;
    private const uint DEVPROP_TYPE_STRING = 0x00000012;

    [StructLayout(LayoutKind.Sequential)]
    private struct SP_DEVINFO_DATA
    {
        public uint cbSize;
        public Guid ClassGuid;
        public uint DevInst;
        public IntPtr Reserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DEVPROPKEY
    {
        public Guid fmtid;
        public uint pid;
    }

    private static readonly DEVPROPKEY DEVPKEY_Bluetooth_Battery = new()
    {
        fmtid = new Guid("104EA319-6EE2-4701-BD47-8DDBF425BBE5"),
        pid = 2
    };

    private static readonly DEVPROPKEY DEVPKEY_NAME = new()
    {
        fmtid = new Guid("B725F130-47EF-101A-A5F1-02608C9EEBAC"),
        pid = 10
    };

    private static readonly DEVPROPKEY DEVPKEY_Device_FriendlyName = new()
    {
        fmtid = new Guid("A45C254E-DF1C-4EFD-8020-67D146A850E0"),
        pid = 14
    };

    [DllImport("setupapi.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr SetupDiGetClassDevsW(
        IntPtr classGuid,
        string? enumerator,
        IntPtr hwndParent,
        uint flags);

    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern bool SetupDiEnumDeviceInfo(
        IntPtr deviceInfoSet,
        uint memberIndex,
        ref SP_DEVINFO_DATA deviceInfoData);

    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern bool SetupDiGetDevicePropertyW(
        IntPtr deviceInfoSet,
        ref SP_DEVINFO_DATA deviceInfoData,
        ref DEVPROPKEY propertyKey,
        out uint propertyType,
        byte[]? propertyBuffer,
        uint propertyBufferSize,
        out uint requiredSize,
        uint flags);

    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern bool SetupDiDestroyDeviceInfoList(IntPtr deviceInfoSet);

    private readonly object _sync = new();
    private IReadOnlyList<BluetoothBatteryDevice> _cached = [];
    private DateTimeOffset _lastQueried = DateTimeOffset.MinValue;

    public IReadOnlyList<BluetoothBatteryDevice> GetDevices(bool forceRefresh = false)
    {
        lock (_sync)
        {
            if (!forceRefresh && (DateTimeOffset.UtcNow - _lastQueried).TotalSeconds < 30)
            {
                return _cached;
            }
        }

        var found = QueryDevicesInternal();
        lock (_sync)
        {
            _cached = found;
            _lastQueried = DateTimeOffset.UtcNow;
            return _cached;
        }
    }

    private static List<BluetoothBatteryDevice> QueryDevicesInternal()
    {
        var byName = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        byte[] batBuf = new byte[4];
        byte[] nameBuf = new byte[512];

        foreach (string enumerator in new[] { "BTHENUM", "BTHLEDEVICE" })
        {
            IntPtr hDevInfo = SetupDiGetClassDevsW(IntPtr.Zero, enumerator, IntPtr.Zero, DIGCF_PRESENT | DIGCF_ALLCLASSES);
            if (hDevInfo == IntPtr.Zero || hDevInfo == new IntPtr(-1))
            {
                continue;
            }

            try
            {
                var devInfo = new SP_DEVINFO_DATA { cbSize = (uint)Marshal.SizeOf<SP_DEVINFO_DATA>() };
                for (uint i = 0; SetupDiEnumDeviceInfo(hDevInfo, i, ref devInfo); i++)
                {
                    var batKey = DEVPKEY_Bluetooth_Battery;
                    if (!SetupDiGetDevicePropertyW(hDevInfo, ref devInfo, ref batKey, out uint propType, batBuf, (uint)batBuf.Length, out uint reqSize, 0))
                    {
                        continue;
                    }
                    if (propType != DEVPROP_TYPE_BYTE || reqSize < 1) continue;

                    int pct = Math.Clamp((int)batBuf[0], 0, 100);
                    string name = ReadStringProperty(hDevInfo, ref devInfo, DEVPKEY_Device_FriendlyName, nameBuf)
                                  ?? ReadStringProperty(hDevInfo, ref devInfo, DEVPKEY_NAME, nameBuf)
                                  ?? "Bluetooth Device";

                    name = CleanDeviceName(name);
                    if (byName.TryGetValue(name, out int existing))
                    {
                        if (pct > existing) byName[name] = pct;
                    }
                    else
                    {
                        byName[name] = pct;
                    }
                }
            }
            catch { }
            finally
            {
                SetupDiDestroyDeviceInfoList(hDevInfo);
            }
        }

        return byName.Select(kv => new BluetoothBatteryDevice(kv.Key, kv.Value)).ToList();
    }

    private static string? ReadStringProperty(IntPtr hDevInfo, ref SP_DEVINFO_DATA devInfo, DEVPROPKEY key, byte[] buf)
    {
        var k = key;
        if (SetupDiGetDevicePropertyW(hDevInfo, ref devInfo, ref k, out uint propType, buf, (uint)buf.Length, out uint reqSize, 0)
            && propType == DEVPROP_TYPE_STRING && reqSize >= 2)
        {
            int byteCount = (int)Math.Min(reqSize, (uint)buf.Length);
            string raw = Encoding.Unicode.GetString(buf, 0, byteCount).TrimEnd('\0', ' ');
            return string.IsNullOrWhiteSpace(raw) ? null : raw;
        }
        return null;
    }

    private static string CleanDeviceName(string name)
    {
        // Strip verbose Windows PnP suffixes like " Hands-Free AG Audio"
        string[] suffixes = [" Hands-Free AG Audio", " Hands-Free", " Avrcp Transport", " Stereo"];
        foreach (var s in suffixes)
        {
            if (name.EndsWith(s, StringComparison.OrdinalIgnoreCase))
            {
                name = name[..^s.Length].Trim();
            }
        }
        return string.IsNullOrWhiteSpace(name) ? "Bluetooth Device" : name;
    }
}
