using System.Runtime.InteropServices;

namespace Nectar.WinUI.Services;

public sealed record UsbDriveSnapshot(
    string DriveLetter,
    string VolumeLabel,
    long TotalBytes,
    long FreeBytes)
{
    public string DisplayTitle => string.IsNullOrWhiteSpace(VolumeLabel)
        ? $"USB Drive ({DriveLetter})"
        : $"{VolumeLabel} ({DriveLetter})";

    public string CapacitySubtitle
    {
        get
        {
            double totalGb = TotalBytes / (1024.0 * 1024.0 * 1024.0);
            double freeGb = FreeBytes / (1024.0 * 1024.0 * 1024.0);
            return totalGb >= 1.0
                ? $"{freeGb:0.0} GB free of {totalGb:0.0} GB"
                : $"{Math.Max(1, TotalBytes / (1024 * 1024))} MB";
        }
    }
}

public sealed record UsbDriveDiff(
    IReadOnlyList<UsbDriveSnapshot> Arrived,
    IReadOnlyList<UsbDriveSnapshot> Removed);

/// <summary>
/// Removable USB / SD drive hot-plug watcher & native Win32 safe-eject service.
/// Detects drive arrivals/removals cleanly and safely locks, dismounts, and ejects
/// media via FSCTL_LOCK_VOLUME + FSCTL_DISMOUNT_VOLUME + IOCTL_STORAGE_EJECT_MEDIA.
/// </summary>
public sealed class UsbDeviceService : IDisposable
{
    private const uint GENERIC_READ = 0x80000000;
    private const uint GENERIC_WRITE = 0x40000000;
    private const uint FILE_SHARE_READ = 0x00000001;
    private const uint FILE_SHARE_WRITE = 0x00000002;
    private const uint OPEN_EXISTING = 3;
    private const uint FSCTL_LOCK_VOLUME = 0x00090018;
    private const uint FSCTL_DISMOUNT_VOLUME = 0x00090020;
    private const uint IOCTL_STORAGE_MEDIA_REMOVAL = 0x002D4804;
    private const uint IOCTL_STORAGE_EJECT_MEDIA = 0x002D4808;

    private readonly object _sync = new();
    private Dictionary<string, UsbDriveSnapshot> _known = new(StringComparer.OrdinalIgnoreCase);
    private Timer? _pollTimer;
    private volatile bool _disposed;

    public event EventHandler<UsbDriveSnapshot>? DriveArrived;
    public event EventHandler<UsbDriveSnapshot>? DriveRemoved;

    public IReadOnlyList<UsbDriveSnapshot> ConnectedDrives
    {
        get { lock (_sync) return _known.Values.OrderBy(d => d.DriveLetter, StringComparer.OrdinalIgnoreCase).ToList(); }
    }

    public static UsbDriveDiff DiffDrives(
        IReadOnlyDictionary<string, UsbDriveSnapshot> previous,
        IReadOnlyDictionary<string, UsbDriveSnapshot> current)
    {
        var arrived = new List<UsbDriveSnapshot>();
        var removed = new List<UsbDriveSnapshot>();

        foreach (var kv in current)
        {
            if (!previous.ContainsKey(kv.Key)) arrived.Add(kv.Value);
        }
        foreach (var kv in previous)
        {
            if (!current.ContainsKey(kv.Key)) removed.Add(kv.Value);
        }

        return new UsbDriveDiff(arrived, removed);
    }

    public void Start()
    {
        lock (_sync)
        {
            if (_disposed || _pollTimer is not null) return;
            _known = ScanRemovableDrives();
            _pollTimer = new Timer(_ => PollDrives(), null, TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(2));
        }
    }

    private void PollDrives()
    {
        if (_disposed) return;
        var current = ScanRemovableDrives();
        UsbDriveDiff diff;
        lock (_sync)
        {
            diff = DiffDrives(_known, current);
            _known = current;
        }

        foreach (var d in diff.Arrived) DriveArrived?.Invoke(this, d);
        foreach (var d in diff.Removed) DriveRemoved?.Invoke(this, d);
    }

    private static Dictionary<string, UsbDriveSnapshot> ScanRemovableDrives()
    {
        var map = new Dictionary<string, UsbDriveSnapshot>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (var drive in DriveInfo.GetDrives())
            {
                if (drive.DriveType != DriveType.Removable || !drive.IsReady) continue;
                string letter = drive.Name.TrimEnd('\\');
                string label = string.Empty;
                try { label = drive.VolumeLabel ?? string.Empty; } catch { }
                long total = 0;
                long free = 0;
                try { total = drive.TotalSize; free = drive.AvailableFreeSpace; } catch { }
                map[letter] = new UsbDriveSnapshot(letter, label, total, free);
            }
        }
        catch { }
        return map;
    }

    /// <summary>
    /// Safely locks, dismounts, and ejects a removable drive (e.g. "E:" or "E:\").
    /// </summary>
    public (bool Ok, string Message) SafeEjectDrive(string driveLetter)
    {
        if (string.IsNullOrWhiteSpace(driveLetter)) return (false, "No drive specified");
        string clean = driveLetter.Trim().TrimEnd('\\');
        if (clean.Length == 1) clean += ":";
        if (clean.Length != 2 || clean[1] != ':') return (false, $"Invalid drive: {driveLetter}");

        string volumePath = $@"\\.\{clean}";
        IntPtr handle = CreateFileW(
            volumePath,
            GENERIC_READ | GENERIC_WRITE,
            FILE_SHARE_READ | FILE_SHARE_WRITE,
            IntPtr.Zero,
            OPEN_EXISTING,
            0,
            IntPtr.Zero);

        if (handle == IntPtr.Zero || handle == new IntPtr(-1))
        {
            return (false, $"Could not open {clean} for safe eject (in use or unavailable)");
        }

        try
        {
            bool locked = DeviceIoControl(handle, FSCTL_LOCK_VOLUME, IntPtr.Zero, 0, IntPtr.Zero, 0, out _, IntPtr.Zero);
            if (!locked)
            {
                return (false, $"{clean} is busy — close open files or Explorer windows first");
            }

            _ = DeviceIoControl(handle, FSCTL_DISMOUNT_VOLUME, IntPtr.Zero, 0, IntPtr.Zero, 0, out _, IntPtr.Zero);

            byte[] preventRemoval = [0]; // FALSE -> allow removal
            _ = DeviceIoControl(handle, IOCTL_STORAGE_MEDIA_REMOVAL, preventRemoval, 1, IntPtr.Zero, 0, out _, IntPtr.Zero);
            bool ejected = DeviceIoControl(handle, IOCTL_STORAGE_EJECT_MEDIA, IntPtr.Zero, 0, IntPtr.Zero, 0, out _, IntPtr.Zero);
            return ejected
                ? (true, $"Safe to remove {clean}")
                : (true, $"{clean} dismounted — safe to unplug");
        }
        finally
        {
            CloseHandle(handle);
        }
    }

    public (bool Ok, string Message) EjectLatestRemovableDrive()
    {
        var drives = ConnectedDrives;
        if (drives.Count == 0) return (false, "No removable USB drives connected");
        return SafeEjectDrive(drives[^1].DriveLetter);
    }

    public void Dispose()
    {
        Timer? timer;
        lock (_sync)
        {
            if (_disposed) return;
            _disposed = true;
            timer = _pollTimer;
            _pollTimer = null;
        }
        timer?.Dispose();
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateFileW(string lpFileName, uint dwDesiredAccess, uint dwShareMode, IntPtr lpSecurityAttributes, uint dwCreationDisposition, uint dwFlagsAndAttributes, IntPtr hTemplateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControl(IntPtr hDevice, uint dwIoControlCode, IntPtr lpInBuffer, uint nInBufferSize, IntPtr lpOutBuffer, uint nOutBufferSize, out uint lpBytesReturned, IntPtr lpOverlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControl(IntPtr hDevice, uint dwIoControlCode, byte[] lpInBuffer, uint nInBufferSize, IntPtr lpOutBuffer, uint nOutBufferSize, out uint lpBytesReturned, IntPtr lpOverlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr hObject);
}
