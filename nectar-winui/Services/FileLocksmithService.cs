using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Nectar.WinUI.Services;

public sealed record LockedByProcessInfo(
    int ProcessId,
    string ProcessName,
    string ServiceShortName,
    string ApplicationType,
    bool IsRestartable,
    bool IsSystemCritical);

/// <summary>
/// Pure classification and formatting helpers for File Locksmith (Unlock Drop).
/// </summary>
public static class FileLocksmithEngine
{
    private static readonly HashSet<string> CriticalSystemProcessNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "system",
        "smss",
        "csrss",
        "wininit",
        "winlogon",
        "services",
        "lsass",
        "dwm",
        "svchost",
        "fontdrvhost",
        "memory compression"
    };

    public static string ClassifyApplicationType(int appType) => appType switch
    {
        1 => "Main Window",
        2 => "Background Window",
        3 => "Service",
        4 => "Explorer",
        5 => "Console",
        1000 => "Critical System",
        _ => "Process"
    };

    public static bool IsCriticalOrSystemProcess(int pid, string? processName, int appType, bool isRestartable)
    {
        if (pid <= 4) return true;
        if (appType == 1000) return true;
        if (!isRestartable) return true;

        string normalized = (processName ?? string.Empty).Trim();
        if (normalized.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            normalized = normalized[..^4];
        }
        return CriticalSystemProcessNames.Contains(normalized);
    }

    public static string FormatLockSummary(string filePath, IReadOnlyList<LockedByProcessInfo> lockers)
    {
        string name = Path.GetFileName(filePath);
        if (string.IsNullOrWhiteSpace(name)) name = filePath;

        if (lockers is null || lockers.Count == 0)
        {
            return $"{name} is not locked by any process";
        }

        if (lockers.Count == 1)
        {
            var p = lockers[0];
            string safety = p.IsSystemCritical ? " (system-protected)" : string.Empty;
            return $"{name} locked by {p.ProcessName} (PID {p.ProcessId}){safety}";
        }

        string topNames = string.Join(", ", lockers.Take(3).Select(p => $"{p.ProcessName} ({p.ProcessId})"));
        string suffix = lockers.Count > 3 ? $" +{lockers.Count - 3} more" : string.Empty;
        return $"{name} locked by {lockers.Count} processes: {topNames}{suffix}";
    }
}

/// <summary>
/// Zero-UAC Windows Restart Manager (rstrtmgr.dll) wrapper that identifies which processes
/// hold an open lock on a file and safely refuses to terminate system-critical processes.
/// </summary>
public sealed class FileLocksmithService
{
    private const int ErrorSuccess = 0;
    private const int ErrorMoreData = 234;
    private const int CchRmMaxAppName = 255;
    private const int CchRmMaxSvcName = 63;

    public IReadOnlyList<LockedByProcessInfo> FindLockingProcesses(string filePath)
    {
        if (!OperatingSystem.IsWindows() || string.IsNullOrWhiteSpace(filePath))
        {
            return Array.Empty<LockedByProcessInfo>();
        }

        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(filePath.Trim().Trim('"'));
        }
        catch
        {
            return Array.Empty<LockedByProcessInfo>();
        }

        if (!File.Exists(fullPath) && !Directory.Exists(fullPath))
        {
            return Array.Empty<LockedByProcessInfo>();
        }

        string sessionKey = Guid.NewGuid().ToString("N");
        int startRes = RmStartSession(out uint sessionHandle, 0, sessionKey);
        if (startRes != ErrorSuccess)
        {
            return Array.Empty<LockedByProcessInfo>();
        }

        try
        {
            string[] resources = [fullPath];
            int regRes = RmRegisterResources(sessionHandle, (uint)resources.Length, resources, 0, null, 0, null);
            if (regRes != ErrorSuccess)
            {
                return Array.Empty<LockedByProcessInfo>();
            }

            uint needed = 0;
            uint count = 0;
            uint rebootReasons = 0;
            RmProcessInfo[]? buffer = null;

            for (int attempt = 0; attempt < 4; attempt++)
            {
                int listRes = RmGetList(sessionHandle, out needed, ref count, buffer, ref rebootReasons);
                if (listRes == ErrorSuccess)
                {
                    break;
                }
                if (listRes != ErrorMoreData || needed == 0)
                {
                    return Array.Empty<LockedByProcessInfo>();
                }

                count = needed;
                buffer = new RmProcessInfo[count];
            }

            if (buffer is null || count == 0)
            {
                return Array.Empty<LockedByProcessInfo>();
            }

            var results = new List<LockedByProcessInfo>((int)count);
            var seenPids = new HashSet<int>();
            for (int i = 0; i < count && i < buffer.Length; i++)
            {
                var item = buffer[i];
                int pid = item.Process.ProcessId;
                if (pid <= 0 || !seenPids.Add(pid)) continue;

                string appName = (item.AppName ?? string.Empty).Trim();
                if (string.IsNullOrWhiteSpace(appName))
                {
                    try
                    {
                        using var proc = Process.GetProcessById(pid);
                        appName = proc.ProcessName;
                    }
                    catch
                    {
                        appName = $"PID {pid}";
                    }
                }

                bool restartable = item.Restartable != 0;
                bool critical = FileLocksmithEngine.IsCriticalOrSystemProcess(pid, appName, item.ApplicationType, restartable);

                results.Add(new LockedByProcessInfo(
                    pid,
                    appName,
                    (item.ServiceShortName ?? string.Empty).Trim(),
                    FileLocksmithEngine.ClassifyApplicationType(item.ApplicationType),
                    restartable,
                    critical));
            }

            return results;
        }
        catch
        {
            return Array.Empty<LockedByProcessInfo>();
        }
        finally
        {
            try { _ = RmEndSession(sessionHandle); } catch { }
        }
    }

    public bool TryCloseLockingProcess(LockedByProcessInfo info, out string statusMessage)
    {
        if (info.IsSystemCritical || info.ProcessId <= 4 || info.ProcessId == Environment.ProcessId)
        {
            statusMessage = $"Refused to close protected process {info.ProcessName} (PID {info.ProcessId})";
            return false;
        }

        try
        {
            using var proc = Process.GetProcessById(info.ProcessId);
            if (proc.HasExited)
            {
                statusMessage = $"{info.ProcessName} already exited";
                return true;
            }

            if (proc.CloseMainWindow() && proc.WaitForExit(1500))
            {
                statusMessage = $"Closed {info.ProcessName} cleanly";
                return true;
            }

            proc.Kill(entireProcessTree: false);
            proc.WaitForExit(1500);
            statusMessage = $"Ended {info.ProcessName} (PID {info.ProcessId})";
            return true;
        }
        catch (Exception ex)
        {
            statusMessage = $"Could not close {info.ProcessName}: {ex.Message}";
            return false;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RmUniqueProcess
    {
        public int ProcessId;
        public System.Runtime.InteropServices.ComTypes.FILETIME ProcessStartTime;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct RmProcessInfo
    {
        public RmUniqueProcess Process;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = CchRmMaxAppName + 1)]
        public string AppName;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = CchRmMaxSvcName + 1)]
        public string ServiceShortName;

        public int ApplicationType;
        public uint AppStatus;
        public uint TSSessionId;
        public int Restartable;
    }

    [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)]
    private static extern int RmStartSession(out uint pSessionHandle, int dwSessionFlags, string strSessionKey);

    [DllImport("rstrtmgr.dll")]
    private static extern int RmEndSession(uint pSessionHandle);

    [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)]
    private static extern int RmRegisterResources(
        uint pSessionHandle,
        uint nFiles,
        string[]? rgsFileNames,
        uint nApplications,
        RmUniqueProcess[]? rgApplications,
        uint nServices,
        string[]? rgsServiceNames);

    [DllImport("rstrtmgr.dll")]
    private static extern int RmGetList(
        uint dwSessionHandle,
        out uint pnProcInfoNeeded,
        ref uint pnProcInfo,
        [In, Out] RmProcessInfo[]? rgAffectedApps,
        ref uint lpdwRebootReasons);
}
