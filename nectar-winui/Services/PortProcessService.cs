using System.Diagnostics;

namespace Nectar.WinUI.Services;

public sealed record ListeningPortEntry(
    int Port,
    string LocalAddress,
    int Pid,
    string ProcessName);

public sealed record RunningProcessEntry(
    int Pid,
    string ProcessName,
    double WorkingSetMb);

/// <summary>
/// On-demand TCP listening port inspector (`port`) and safe process terminator (`kill`)
/// for Spotlight — strictly invoked on user query, zero idle polling.
/// </summary>
public static class PortProcessService
{
    private static readonly HashSet<string> ProtectedProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "System", "Idle", "Registry", "smss", "csrss", "wininit", "services",
        "lsass", "winlogon", "fontdrvhost", "dwm", "svchost", "explorer",
        "Nectar", "Nectar.WinUI", "Memory Compression"
    };

    public static bool IsProtectedProcess(string? processName) =>
        string.IsNullOrWhiteSpace(processName) || ProtectedProcesses.Contains(processName.Trim());

    public static IReadOnlyList<ListeningPortEntry> ParseNetstatOutput(string output, Func<int, string>? pidNameResolver = null)
    {
        var results = new List<ListeningPortEntry>();
        if (string.IsNullOrWhiteSpace(output)) return results;

        var seen = new HashSet<(int Port, int Pid)>();
        foreach (string rawLine in output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            string line = rawLine.Trim();
            if (!line.StartsWith("TCP", StringComparison.OrdinalIgnoreCase)) continue;

            string[] parts = line.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 5) continue;
            if (!parts[3].Equals("LISTENING", StringComparison.OrdinalIgnoreCase)) continue;

            string local = parts[1];
            int lastColon = local.LastIndexOf(':');
            if (lastColon < 0 || lastColon == local.Length - 1) continue;

            if (!int.TryParse(local[(lastColon + 1)..], out int port)) continue;
            if (!int.TryParse(parts[4], out int pid) || pid <= 0) continue;

            if (!seen.Add((port, pid))) continue;

            string procName = pidNameResolver is not null ? pidNameResolver(pid) : ResolveProcessName(pid);
            results.Add(new ListeningPortEntry(port, local, pid, procName));
        }

        return results.OrderBy(e => e.Port).ToList();
    }

    public static IReadOnlyList<ListeningPortEntry> GetListeningPorts(string? filter = null, int maxResults = 8)
    {
        try
        {
            var psi = new ProcessStartInfo("netstat.exe", "-ano -p TCP")
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            using var proc = Process.Start(psi);
            if (proc is null) return Array.Empty<ListeningPortEntry>();
            string? output = ReliabilityHelpers.ReadProcessOutput(proc, 1500);
            if (output is null) return Array.Empty<ListeningPortEntry>();

            var all = ParseNetstatOutput(output);
            string q = (filter ?? string.Empty).Trim();
            return all
                .Where(e => string.IsNullOrEmpty(q) ||
                            e.Port.ToString().Contains(q, StringComparison.OrdinalIgnoreCase) ||
                            e.ProcessName.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                            e.Pid.ToString().Equals(q, StringComparison.Ordinal))
                .Take(maxResults)
                .ToList();
        }
        catch
        {
            return Array.Empty<ListeningPortEntry>();
        }
    }

    public static IReadOnlyList<RunningProcessEntry> SearchProcesses(string? filter, int maxResults = 8)
    {
        string q = (filter ?? string.Empty).Trim();
        var list = new List<RunningProcessEntry>();
        try
        {
            foreach (var p in Process.GetProcesses())
            {
                try
                {
                    string name = p.ProcessName;
                    if (IsProtectedProcess(name)) continue;
                    if (!string.IsNullOrEmpty(q) &&
                        !name.Contains(q, StringComparison.OrdinalIgnoreCase) &&
                        !p.Id.ToString().Equals(q, StringComparison.Ordinal))
                    {
                        continue;
                    }
                    double mb = Math.Round(p.WorkingSet64 / (1024.0 * 1024.0), 1);
                    list.Add(new RunningProcessEntry(p.Id, name, mb));
                }
                catch { }
                finally
                {
                    p.Dispose();
                }
            }
        }
        catch { }

        return list
            .OrderByDescending(p => p.WorkingSetMb)
            .Take(maxResults)
            .ToList();
    }

    public static (bool Ok, string Message) TerminateProcess(int pid)
    {
        try
        {
            if (pid == Environment.ProcessId) return (false, "Cannot terminate Nectar itself.");
            using var proc = Process.GetProcessById(pid);
            string name = proc.ProcessName;
            if (IsProtectedProcess(name))
            {
                return (false, $"Refused to kill protected process {name}");
            }
            proc.Kill(entireProcessTree: false);
            return (true, $"Terminated {name} (PID {pid})");
        }
        catch (Exception ex)
        {
            return (false, $"Could not terminate PID {pid}: {ex.Message}");
        }
    }

    private static string ResolveProcessName(int pid)
    {
        try
        {
            using var p = Process.GetProcessById(pid);
            return p.ProcessName;
        }
        catch
        {
            return $"PID {pid}";
        }
    }
}
