using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Management;
using System.Net.Http;

namespace Nectar.WinUI.Services;

public sealed record TelemetrySnapshot(
    int CpuPercent,
    int RamPercent,
    int? CpuTempC,
    int? GpuTempC,
    int? GpuPercent);

public sealed class TelemetryService
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(4) };

    private readonly object _sync = new();
    private TelemetrySnapshot _latest = new(0, 0, null, null, null);
    private DateTimeOffset _lastThermalSample = DateTimeOffset.MinValue;
    private string? _nvidiaSmiPath;
    private bool _nvidiaSmiChecked;
    private DateTimeOffset _lhmRetryAfterUtc = DateTimeOffset.MinValue;
    private DateTimeOffset _acpiRetryAfterUtc = DateTimeOffset.MinValue;
    private string _fanControlPath = string.Empty;
    private string _fanControlApiUrl = string.Empty;
    private string _lastFanStatus = string.Empty;
    private bool _hasCustomFanProfiles;
    private List<string> _fanProfiles = ["Quiet", "Balanced", "Performance"];

    public event EventHandler? FanProfilesChanged;

    public bool HasCustomFanProfiles
    {
        get { lock (_sync) return _hasCustomFanProfiles; }
    }

    public TelemetrySnapshot Current
    {
        get { lock (_sync) return _latest; }
    }

    public string FanControlPath
    {
        get { lock (_sync) return _fanControlPath; }
        set { lock (_sync) _fanControlPath = (value ?? string.Empty).Trim(); }
    }

    public string FanControlApiUrl
    {
        get { lock (_sync) return _fanControlApiUrl; }
        set { lock (_sync) _fanControlApiUrl = (value ?? string.Empty).Trim().TrimEnd('/'); }
    }

    public IReadOnlyList<string> FanProfiles
    {
        get { lock (_sync) return [.. _fanProfiles]; }
    }

    public string LastFanStatus
    {
        get { lock (_sync) return _lastFanStatus; }
    }

    public bool IsFanControlDetected =>
        !string.IsNullOrWhiteSpace(ResolveFanControlExe()) || !string.IsNullOrWhiteSpace(FanControlApiUrl);

    public void SetFanProfiles(IEnumerable<string> profiles)
    {
        var clean = profiles
            .Select(p => p.Trim())
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(6)
            .ToList();

        if (clean.Count > 0)
        {
            lock (_sync)
            {
                _hasCustomFanProfiles = true;
                _fanProfiles = clean;
            }
            FanProfilesChanged?.Invoke(this, EventArgs.Empty);
        }
        else
        {
            lock (_sync)
            {
                _hasCustomFanProfiles = false;
            }
            RefreshDiscoveredFanProfiles(force: true);
        }
    }

    public IReadOnlyList<string> DiscoverFanControlConfigs()
    {
        try
        {
            string? exePath = ResolveFanControlExe();
            string? exeDir = string.IsNullOrWhiteSpace(exePath) ? null : Path.GetDirectoryName(exePath);
            if (string.IsNullOrWhiteSpace(exeDir)) return [];

            string configDir = Path.Combine(exeDir, "Configurations");
            if (!Directory.Exists(configDir)) return [];

            return Directory.EnumerateFiles(configDir, "*.json", SearchOption.TopDirectoryOnly)
                .Select(Path.GetFileNameWithoutExtension)
                .Where(n => !string.IsNullOrWhiteSpace(n))
                .Select(n => n!)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
                .Take(6)
                .ToList();
        }
        catch
        {
            return [];
        }
    }

    public void RefreshDiscoveredFanProfiles(bool force = false)
    {
        lock (_sync)
        {
            if (_hasCustomFanProfiles && !force) return;
        }

        var discovered = DiscoverFanControlConfigs();
        lock (_sync)
        {
            if (_hasCustomFanProfiles && !force) return;
            _fanProfiles = discovered.Count > 0 ? [.. discovered] : ["Quiet", "Balanced", "Performance"];
        }
        FanProfilesChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// Strictly demand-driven telemetry sampling.
    /// Zero background timers: callers invoke this only while Island is expanded and not in Gaming Mode.
    /// Thermal sensors are throttled to at most once every 8 seconds.
    /// </summary>
    public TelemetrySnapshot SampleNow(bool includeThermals = true)
    {
        var sys = App.SystemControl.GetSystemMetrics();
        int? cpuTempC;
        int? gpuTempC;
        int? gpuPct;

        bool runThermals = false;
        lock (_sync)
        {
            cpuTempC = _latest.CpuTempC;
            gpuTempC = _latest.GpuTempC;
            gpuPct = _latest.GpuPercent;
            if (includeThermals && (DateTimeOffset.UtcNow - _lastThermalSample).TotalSeconds >= 8.0)
            {
                _lastThermalSample = DateTimeOffset.UtcNow;
                runThermals = true;
            }
        }

        if (runThermals)
        {
            var (gTemp, gUtil) = TrySampleNvidiaSmi();
            if (gTemp.HasValue) gpuTempC = gTemp;
            if (gUtil.HasValue) gpuPct = gUtil;

            var (wmiCpuTemp, wmiGpuTemp) = TrySampleWmiThermals();
            if (wmiCpuTemp.HasValue) cpuTempC = wmiCpuTemp;
            if (!gpuTempC.HasValue && wmiGpuTemp.HasValue) gpuTempC = wmiGpuTemp;
        }

        var snap = new TelemetrySnapshot(sys.CpuPercent, sys.RamPercent, cpuTempC, gpuTempC, gpuPct);
        lock (_sync) _latest = snap;
        return snap;
    }

    public async Task<(bool Ok, string Message)> ApplyFanProfileAsync(string profileName)
    {
        if (string.IsNullOrWhiteSpace(profileName))
        {
            return SetFanStatus(false, "Profile name is empty.");
        }

        string apiUrl = FanControlApiUrl;
        if (!string.IsNullOrWhiteSpace(apiUrl))
        {
            try
            {
                string endpoint = $"{apiUrl}/config?name={Uri.EscapeDataString(profileName)}";
                using var resp = await Http.PostAsync(endpoint, content: null);
                if (resp.IsSuccessStatusCode)
                {
                    return SetFanStatus(true, $"FanControl: {profileName}");
                }
                return SetFanStatus(false, $"FanControl API HTTP {(int)resp.StatusCode}");
            }
            catch (Exception ex)
            {
                return SetFanStatus(false, $"API failed: {ex.Message}");
            }
        }

        string? exePath = ResolveFanControlExe();
        if (string.IsNullOrWhiteSpace(exePath))
        {
            return SetFanStatus(false, "FanControl not detected.");
        }

        try
        {
            if (profileName.Contains("..") || profileName.IndexOfAny(['/', '\\']) >= 0)
            {
                return SetFanStatus(false, "Invalid FanControl profile name.");
            }

            string fileArg = profileName.EndsWith(".json", StringComparison.OrdinalIgnoreCase)
                ? profileName
                : $"{profileName}.json";

            string exeDir = Path.GetDirectoryName(exePath) ?? string.Empty;
            string configDir = Path.Combine(exeDir, "Configurations");
            if (Directory.Exists(configDir) &&
                !Path.IsPathRooted(fileArg) &&
                !File.Exists(Path.Combine(configDir, fileArg)) &&
                !File.Exists(Path.Combine(exeDir, fileArg)))
            {
                return SetFanStatus(false, $"Config '{fileArg}' not found in FanControl\\Configurations.");
            }

            var psi = new ProcessStartInfo(exePath, $"-c \"{fileArg}\"")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = exeDir
            };
            using var _ = Process.Start(psi);
            return SetFanStatus(true, $"FanControl: {profileName}");
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 740)
        {
            return SetFanStatus(false, "FanControl requires elevation (configure FanControl API URL or run elevated).");
        }
        catch (Exception ex)
        {
            return SetFanStatus(false, $"Launch failed: {ex.Message}");
        }
    }

    private (bool, string) SetFanStatus(bool ok, string msg)
    {
        lock (_sync) _lastFanStatus = msg;
        return (ok, msg);
    }

    public string? ResolveFanControlExe()
    {
        string configured = FanControlPath;
        if (!string.IsNullOrWhiteSpace(configured) && File.Exists(configured))
        {
            return configured;
        }

        string[] candidates =
        [
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "FanControl", "FanControl.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "FanControl", "FanControl.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FanControl", "FanControl.exe"),
            @"C:\FanControl\FanControl.exe"
        ];

        foreach (var c in candidates)
        {
            if (File.Exists(c)) return c;
        }
        return null;
    }

    private (int? GpuTempC, int? GpuPct) TrySampleNvidiaSmi()
    {
        try
        {
            string? smiPath;
            lock (_sync)
            {
                if (!_nvidiaSmiChecked)
                {
                    _nvidiaSmiChecked = true;
                    string pfPath = Path.Combine(
                        Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                        "NVIDIA Corporation", "NVSMI", "nvidia-smi.exe");
                    string sysPath = Path.Combine(
                        Environment.GetFolderPath(Environment.SpecialFolder.System),
                        "nvidia-smi.exe");
                    _nvidiaSmiPath = File.Exists(sysPath) ? sysPath : (File.Exists(pfPath) ? pfPath : null);
                }
                smiPath = _nvidiaSmiPath;
            }

            if (smiPath is null) return (null, null);

            var psi = new ProcessStartInfo(smiPath, "--query-gpu=temperature.gpu,utilization.gpu --format=csv,noheader,nounits")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            using var proc = Process.Start(psi);
            if (proc is null) return (null, null);
            var stdoutTask = proc.StandardOutput.ReadToEndAsync();
            var stderrTask = proc.StandardError.ReadToEndAsync();
            if (!proc.WaitForExit(1500))
            {
                try { proc.Kill(entireProcessTree: true); } catch { }
                return (null, null);
            }
            string output = stdoutTask.Wait(250) ? stdoutTask.Result : string.Empty;
            _ = stderrTask.Wait(100);

            var firstLine = output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
            if (string.IsNullOrWhiteSpace(firstLine)) return (null, null);
            var parts = firstLine.Split(',');
            int? temp = parts.Length > 0 && int.TryParse(parts[0].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int t) ? t : null;
            int? util = parts.Length > 1 && int.TryParse(parts[1].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int u) ? u : null;
            return (temp, util);
        }
        catch
        {
            return (null, null);
        }
    }

    private (int? CpuTempC, int? GpuTempC) TrySampleWmiThermals()
    {
        int? cpu = null;
        int? gpu = null;
        var now = DateTimeOffset.UtcNow;

        // 1. In-process LibreHardwareMonitor WMI (zero powershell.exe spawn; 2m backoff if absent)
        if (now >= _lhmRetryAfterUtc)
        {
            try
            {
                using var searcher = new ManagementObjectSearcher(
                    @"root\LibreHardwareMonitor",
                    "SELECT Name, Value FROM Sensor WHERE SensorType='Temperature'");
                using var results = searcher.Get();
                foreach (ManagementObject obj in results)
                {
                    using (obj)
                    {
                        string name = obj["Name"]?.ToString() ?? string.Empty;
                        if (obj["Value"] is null) continue;
                        int val = (int)Math.Round(Convert.ToDouble(obj["Value"], CultureInfo.InvariantCulture));
                        if (val is <= 5 or >= 125) continue;

                        if (cpu is null &&
                            (name.Contains("CPU Package", StringComparison.OrdinalIgnoreCase) ||
                             name.Contains("Core (Tctl", StringComparison.OrdinalIgnoreCase) ||
                             name.Contains("Tdie", StringComparison.OrdinalIgnoreCase) ||
                             name.Contains("CPU", StringComparison.OrdinalIgnoreCase)))
                        {
                            cpu = val;
                        }
                        else if (gpu is null &&
                                 (name.Contains("GPU Core", StringComparison.OrdinalIgnoreCase) ||
                                  name.Contains("GPU Temp", StringComparison.OrdinalIgnoreCase)))
                        {
                            gpu = val;
                        }
                    }
                }
            }
            catch
            {
                _lhmRetryAfterUtc = now.AddMinutes(2);
            }
        }

        // 2. Fallback to in-process ACPI Thermal Zone (2m backoff if access-denied/unsupported)
        if (cpu is null && now >= _acpiRetryAfterUtc)
        {
            try
            {
                using var searcher = new ManagementObjectSearcher(
                    @"root\WMI",
                    "SELECT CurrentTemperature FROM MSAcpi_ThermalZoneTemperature");
                using var results = searcher.Get();
                foreach (ManagementObject obj in results)
                {
                    using (obj)
                    {
                        if (obj["CurrentTemperature"] is null) continue;
                        double raw = Convert.ToDouble(obj["CurrentTemperature"], CultureInfo.InvariantCulture);
                        if (raw > 2732)
                        {
                            int c = (int)Math.Round((raw / 10.0) - 273.15);
                            if (c is > 5 and < 125)
                            {
                                cpu = c;
                                break;
                            }
                        }
                    }
                }
            }
            catch
            {
                _acpiRetryAfterUtc = now.AddMinutes(2);
            }
        }

        return (cpu, gpu);
    }
}
