using System.Diagnostics;
using System.IO.Compression;
using System.Net.Http;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;

namespace Nectar.WinUI.Services;

public enum UpdateChannel
{
    Stable = 0,
    Prerelease = 1
}

public sealed class UpdateService : IDisposable
{
    private const string ReleasesApiUrl = "https://api.github.com/repos/Catsarepro21/Nectar/releases?per_page=15";

    private static readonly HttpClient Http = CreateHttpClient();

    private static HttpClient CreateHttpClient()
    {
        var client = new HttpClient(new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(10)
        })
        { Timeout = TimeSpan.FromSeconds(30) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("Nectar-WinUI-Updater/2.0");
        client.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        return client;
    }

    private readonly object _sync = new();
    private Timer? _checkTimer;
    private int _checkInFlight;
    private int _consecutiveFailures;
    private UpdateChannel _channel = UpdateChannel.Stable;
    private int _checkIntervalHours = 6; // 0 = manual only
    private ReleaseUpdateInfo? _availableUpdate;
    private string? _downloadedFilePath;
    private string _status = "Up to date (WinUI 3 release channel)";
    private double _downloadProgress; // 0..1

    public event EventHandler? StateChanged;
    public event EventHandler<(double Progress, string Label)>? DownloadProgressChanged;
    public event EventHandler<ReleaseUpdateInfo>? UpdateVerifiedReady;

    public string CurrentVersion
    {
        get
        {
            var infoAttr = Assembly.GetExecutingAssembly()
                .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
            if (!string.IsNullOrWhiteSpace(infoAttr))
            {
                int plus = infoAttr.IndexOf('+');
                return plus >= 0 ? infoAttr[..plus] : infoAttr;
            }
            var ver = Assembly.GetExecutingAssembly().GetName().Version;
            return ver is null ? "2.0.0-winui.1" : $"{ver.Major}.{ver.Minor}.{Math.Max(0, ver.Build)}";
        }
    }

    public bool IsPortableInstall =>
        !File.Exists(Path.Combine(AppContext.BaseDirectory, ".install-scope"));

    public UpdateChannel Channel
    {
        get { lock (_sync) return _channel; }
        set
        {
            bool changed;
            lock (_sync)
            {
                changed = _channel != value;
                if (changed)
                {
                    _channel = value;
                    // Invalidate any previously discovered or downloaded update from the other channel
                    _availableUpdate = null;
                    _downloadedFilePath = null;
                    _downloadProgress = 0.0;
                    _status = $"Channel set to {value} — click Check for Updates.";
                }
            }
            if (changed) StateChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    public int CheckIntervalHours
    {
        get { lock (_sync) return _checkIntervalHours; }
        set
        {
            int clamped = value <= 0 ? 0 : Math.Clamp(value, 1, 168);
            lock (_sync)
            {
                _checkIntervalHours = clamped;
                ResetTimerLocked();
            }
            StateChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    public ReleaseUpdateInfo? AvailableUpdate
    {
        get { lock (_sync) return _availableUpdate; }
    }

    public string? DownloadedFilePath
    {
        get { lock (_sync) return _downloadedFilePath; }
    }

    public string StatusMessage
    {
        get { lock (_sync) return _status; }
    }

    public double DownloadProgress
    {
        get { lock (_sync) return _downloadProgress; }
    }

    public void StartBackgroundChecks()
    {
        lock (_sync) ResetTimerLocked();
    }

    private void ResetTimerLocked()
    {
        _checkTimer?.Dispose();
        _checkTimer = null;
        if (_checkIntervalHours <= 0) return;

        _checkTimer = new Timer(_ =>
        {
            if (!App.GamingMode.IsActive)
            {
                _ = CheckForUpdatesAsync(userInitiated: false);
            }
        }, null, TimeSpan.FromMinutes(3), TimeSpan.FromHours(_checkIntervalHours));
    }

    public async Task<ReleaseUpdateInfo?> CheckForUpdatesAsync(bool userInitiated = false)
    {
        if (Interlocked.Exchange(ref _checkInFlight, 1) != 0) return AvailableUpdate;

        try
        {
            if (userInitiated) SetStatus("Checking for signed WinUI 3 updates...");
            using var resp = await Http.GetAsync(ReleasesApiUrl);
            if (!resp.IsSuccessStatusCode)
            {
                RecordFailure($"Update check HTTP {(int)resp.StatusCode}");
                return null;
            }

            string json = await resp.Content.ReadAsStringAsync();
            bool includePre = Channel == UpdateChannel.Prerelease;
            var found = ReliabilityHelpers.SelectBestRelease(json, CurrentVersion, includePre, IsPortableInstall);

            lock (_sync)
            {
                _consecutiveFailures = 0;
                _availableUpdate = found;
                _downloadedFilePath = null;
                _downloadProgress = 0.0;
                _status = found is not null
                    ? $"WinUI update available: {found.TagName} ({found.AssetName})"
                    : $"Up to date (v{CurrentVersion})";
            }
            StateChanged?.Invoke(this, EventArgs.Empty);
            return found;
        }
        catch (Exception ex)
        {
            RecordFailure($"Update check failed: {ReliabilityHelpers.RedactDiagnosticsText(ex.Message)}");
            return null;
        }
        finally
        {
            Interlocked.Exchange(ref _checkInFlight, 0);
        }
    }

    private void RecordFailure(string msg)
    {
        lock (_sync)
        {
            _consecutiveFailures = Math.Min(6, _consecutiveFailures + 1);
            _status = msg;
            if (_checkTimer is not null && _checkIntervalHours > 0)
            {
                double backoffHours = Math.Min(24, _checkIntervalHours * Math.Pow(2, _consecutiveFailures - 1));
                _checkTimer.Change(TimeSpan.FromHours(backoffHours), TimeSpan.FromHours(_checkIntervalHours));
            }
        }
        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    public async Task<(bool Ok, string Message)> DownloadAvailableUpdateAsync(CancellationToken ct = default)
    {
        var update = AvailableUpdate;
        if (update is null)
        {
            return (false, "No WinUI update available to download.");
        }

        if (!ReliabilityHelpers.IsEligibleWinUiX64Asset(update.AssetName))
        {
            SetStatus("Update rejected: asset is not a verified WinUI 3 x64 package.");
            return (false, StatusMessage);
        }

        string updateDir = Path.Combine(Path.GetTempPath(), "NectarUpdates");
        Directory.CreateDirectory(updateDir);
        string destPath = Path.Combine(updateDir, update.AssetName);
        string tmpPath = destPath + ".part";

        try
        {
            // 1. Resolve mandatory expected SHA-256 digest from WinUI manifest or SHA256SUMS.txt BEFORE downloading
            string? expectedHash = null;
            if (!string.IsNullOrWhiteSpace(update.ManifestUrl))
            {
                SetStatus("Verifying WinUI release manifest...");
                string manifestJson = await Http.GetStringAsync(update.ManifestUrl, ct);
                if (!ReliabilityHelpers.TryValidateWinUiManifest(manifestJson, update.AssetName, out var manifest, out string err))
                {
                    SetStatus($"Update rejected: {err}");
                    return (false, StatusMessage);
                }
                expectedHash = manifest!.Sha256.Trim().ToLowerInvariant();
            }
            else if (!string.IsNullOrWhiteSpace(update.Sha256SumsUrl))
            {
                SetStatus("Fetching release SHA-256 checksums...");
                string sumsText = await Http.GetStringAsync(update.Sha256SumsUrl, ct);
                expectedHash = ReliabilityHelpers.ParseSha256Sums(sumsText, update.AssetName);
            }

            if (string.IsNullOrWhiteSpace(expectedHash))
            {
                SetStatus("Update rejected: release is missing a verified SHA-256 checksum.");
                return (false, StatusMessage);
            }

            // 2. Stream download to temp .part file
            SetStatus($"Downloading {update.TagName}...");
            using var resp = await Http.GetAsync(update.AssetDownloadUrl, HttpCompletionOption.ResponseHeadersRead, ct);
            resp.EnsureSuccessStatusCode();

            long totalBytes = resp.Content.Headers.ContentLength ?? -1;
            await using (var stream = await resp.Content.ReadAsStreamAsync(ct))
            await using (var fs = new FileStream(tmpPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true))
            {
                byte[] buffer = new byte[81920];
                long downloaded = 0;
                int lastPct = -1;
                int read;
                while ((read = await stream.ReadAsync(buffer, ct)) > 0)
                {
                    await fs.WriteAsync(buffer.AsMemory(0, read), ct);
                    downloaded += read;
                    if (totalBytes > 0)
                    {
                        double prog = Math.Clamp((double)downloaded / totalBytes, 0, 0.99);
                        int pct = (int)(prog * 100);
                        if (pct != lastPct)
                        {
                            lastPct = pct;
                            lock (_sync) _downloadProgress = prog;
                            DownloadProgressChanged?.Invoke(this, (prog, $"Downloading Nectar {update.TagName} ({pct}%)"));
                        }
                    }
                }
            }

            // 3. Mandatory SHA-256 verification
            SetStatus("Verifying SHA-256 checksum...");
            string actualHash = await ComputeSha256Async(tmpPath, ct);
            if (!actualHash.Equals(expectedHash, StringComparison.OrdinalIgnoreCase))
            {
                SafeDeleteFile(tmpPath);
                SetStatus("Update rejected: SHA-256 checksum mismatch.");
                return (false, StatusMessage);
            }

            // 4. Mandatory Authenticode signature verification (both .exe installers and Nectar.exe inside portable .zip)
            SetStatus("Verifying Authenticode digital signature...");
            if (update.AssetName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            {
                string sigStatus = CheckAuthenticodeStatus(tmpPath);
                if (!ReliabilityHelpers.IsTrustedAuthenticodeStatus(sigStatus))
                {
                    SafeDeleteFile(tmpPath);
                    SetStatus($"Update rejected: untrusted installer signature ({sigStatus}).");
                    return (false, StatusMessage);
                }
            }
            else if (update.AssetName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
            {
                string verifyDir = Path.Combine(updateDir, "verify-" + Guid.NewGuid().ToString("N"));
                try
                {
                    ZipFile.ExtractToDirectory(tmpPath, verifyDir, overwriteFiles: true);
                    string extractedExe = Path.Combine(verifyDir, "Nectar.exe");
                    if (!File.Exists(extractedExe))
                    {
                        SafeDeleteFile(tmpPath);
                        SetStatus("Update rejected: portable archive does not contain Nectar.exe.");
                        return (false, StatusMessage);
                    }
                    string sigStatus = CheckAuthenticodeStatus(extractedExe);
                    if (!ReliabilityHelpers.IsTrustedAuthenticodeStatus(sigStatus))
                    {
                        SafeDeleteFile(tmpPath);
                        SetStatus($"Update rejected: untrusted portable binary signature ({sigStatus}).");
                        return (false, StatusMessage);
                    }
                }
                finally
                {
                    try { if (Directory.Exists(verifyDir)) Directory.Delete(verifyDir, recursive: true); } catch { }
                }
            }

            File.Move(tmpPath, destPath, overwrite: true);

            // 5. Only mark ready and notify AFTER all cryptographic & signature checks succeed
            lock (_sync)
            {
                _downloadedFilePath = destPath;
                _downloadProgress = 1.0;
                _status = $"Verified & ready to install {update.TagName} (SHA-256 + Valid signature)";
            }
            DownloadProgressChanged?.Invoke(this, (1.0, $"Verified: Nectar {update.TagName}"));
            UpdateVerifiedReady?.Invoke(this, update);
            StateChanged?.Invoke(this, EventArgs.Empty);
            return (true, _status);
        }
        catch (Exception ex)
        {
            SafeDeleteFile(tmpPath);
            SetStatus($"Download failed: {ReliabilityHelpers.RedactDiagnosticsText(ex.Message)}");
            return (false, StatusMessage);
        }
    }

    public (bool Ok, string Message) InstallDownloadedUpdateAndRestart()
    {
        string? file = DownloadedFilePath;
        if (string.IsNullOrWhiteSpace(file) || !File.Exists(file))
        {
            return (false, "No verified update file ready.");
        }

        try
        {
            if (file.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
            {
                string extractDir = Path.Combine(Path.GetTempPath(), "NectarUpdates", "extracted-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(extractDir);
                ZipFile.ExtractToDirectory(file, extractDir, overwriteFiles: true);

                string extractedExe = Path.Combine(extractDir, "Nectar.exe");
                if (!File.Exists(extractedExe) || !ReliabilityHelpers.IsTrustedAuthenticodeStatus(CheckAuthenticodeStatus(extractedExe)))
                {
                    try { Directory.Delete(extractDir, recursive: true); } catch { }
                    return (false, "Update rejected: extracted portable binary failed signature verification.");
                }

                string logDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Nectar");
                Directory.CreateDirectory(logDir);
                string logPath = Path.Combine(logDir, "update-swap.log");
                string scriptPath = Path.Combine(Path.GetTempPath(), "nectar-portable-update.ps1");
                string script = ReliabilityHelpers.BuildLocalBuilderSwapScript(extractDir, AppContext.BaseDirectory, Environment.ProcessId, logPath);
                File.WriteAllText(scriptPath, script, Encoding.UTF8);

                Process.Start(new ProcessStartInfo
                {
                    FileName = "powershell.exe",
                    Arguments = $"-NoProfile -NonInteractive -ExecutionPolicy Bypass -WindowStyle Hidden -File \"{scriptPath}\"",
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    WindowStyle = ProcessWindowStyle.Hidden
                });
                return (true, "Applying verified portable update with rollback protection...");
            }

            if (!ReliabilityHelpers.IsTrustedAuthenticodeStatus(CheckAuthenticodeStatus(file)))
            {
                return (false, "Update rejected: installer signature is no longer valid.");
            }

            Process.Start(new ProcessStartInfo
            {
                FileName = file,
                UseShellExecute = true
            });
            return (true, "Launched verified Nectar installer. Closing current session...");
        }
        catch (Exception ex)
        {
            SetStatus($"Install launch failed: {ex.Message}");
            return (false, StatusMessage);
        }
    }

    private static void SafeDeleteFile(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }

    private static async Task<string> ComputeSha256Async(string filePath, CancellationToken ct)
    {
        await using var stream = File.OpenRead(filePath);
        byte[] hash = await SHA256.HashDataAsync(stream, ct);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    private static string CheckAuthenticodeStatus(string exePath)
    {
        try
        {
            string escaped = exePath.Replace("'", "''");
            using var p = Process.Start(new ProcessStartInfo
            {
                FileName = "powershell.exe",
                Arguments = $"-NoProfile -NonInteractive -WindowStyle Hidden -Command \"(Get-AuthenticodeSignature -LiteralPath '{escaped}').Status\"",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                WindowStyle = ProcessWindowStyle.Hidden
            });
            if (p is null) return "Unknown";
            string output = p.StandardOutput.ReadToEnd().Trim();
            p.WaitForExit(4000);
            return string.IsNullOrWhiteSpace(output) ? "Unknown" : output;
        }
        catch
        {
            return "Unknown";
        }
    }

    private void SetStatus(string status)
    {
        lock (_sync) _status = status;
        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    public void Dispose()
    {
        lock (_sync)
        {
            _checkTimer?.Dispose();
            _checkTimer = null;
        }
    }
}
