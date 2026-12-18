using System.Diagnostics;
using System.Reflection;
using System.Text;

namespace Nectar.WinUI.Services;

public sealed record RepoCheckResult(
    bool IsValidRepo,
    bool HasGit,
    bool HasDotnet,
    string Branch,
    string ShortSha,
    int CommitsBehind,
    bool IsDirty,
    string Summary);

public sealed class LocalBuilderService
{
    public string GetBuildWatermark()
    {
        var attrs = Assembly.GetExecutingAssembly().GetCustomAttributes<AssemblyMetadataAttribute>().ToList();
        string sha = attrs.FirstOrDefault(a => a.Key == "GitShortSha")?.Value ?? "dev";
        string utc = attrs.FirstOrDefault(a => a.Key == "BuildTimestampUtc")?.Value ?? "local";
        return $"Build: {sha} \u2022 {utc}";
    }

    public string DetectRepoPath()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (IsValidNectarRepo(dir.FullName)) return dir.FullName;
            dir = dir.Parent;
        }

        string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string[] candidates =
        [
            Path.Combine(userProfile, "Nectar"),
            Path.Combine(userProfile, "Projects", "Nectar"),
            Path.Combine(userProfile, "source", "repos", "Nectar"),
        ];

        foreach (string candidate in candidates)
        {
            if (IsValidNectarRepo(candidate)) return candidate;
        }

        return candidates[0];
    }

    public static bool IsValidNectarRepo(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path)) return false;
        bool hasGit = Directory.Exists(Path.Combine(path, ".git")) || File.Exists(Path.Combine(path, ".git"));
        bool hasProject = File.Exists(Path.Combine(path, "nectar-winui", "Nectar.WinUI.csproj"));
        return hasGit && hasProject;
    }

    public async Task<RepoCheckResult> CheckLatestAsync(string repoPath, CancellationToken ct = default)
    {
        bool hasGit = (await RunHiddenCaptureAsync("git", "--version", Environment.CurrentDirectory, ct)).ExitCode == 0;
        bool hasDotnet = (await RunHiddenCaptureAsync("dotnet", "--version", Environment.CurrentDirectory, ct)).ExitCode == 0;

        if (!IsValidNectarRepo(repoPath))
        {
            return new RepoCheckResult(false, hasGit, hasDotnet, string.Empty, string.Empty, 0, false,
                "Directory does not contain .git and nectar-winui/Nectar.WinUI.csproj.");
        }
        if (!hasGit)
        {
            return new RepoCheckResult(false, false, hasDotnet, string.Empty, string.Empty, 0, false, "git is not available on PATH.");
        }

        _ = await RunHiddenCaptureAsync("git", "fetch --quiet", repoPath, ct);
        var branchRes = await RunHiddenCaptureAsync("git", "rev-parse --abbrev-ref HEAD", repoPath, ct);
        var shaRes = await RunHiddenCaptureAsync("git", "rev-parse --short HEAD", repoPath, ct);
        var statusRes = await RunHiddenCaptureAsync("git", "status --porcelain", repoPath, ct);
        var behindRes = await RunHiddenCaptureAsync("git", "rev-list --count HEAD..@{u}", repoPath, ct);

        string branch = branchRes.StdOut.Trim();
        string shortSha = shaRes.StdOut.Trim();
        bool isDirty = !string.IsNullOrWhiteSpace(statusRes.StdOut);
        int behind = int.TryParse(behindRes.StdOut.Trim(), out int count) ? count : 0;

        string dirtyHint = string.Empty;
        if (isDirty)
        {
            var dirtyItems = statusRes.StdOut
                .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
                .Select(s => s.Trim())
                .Take(3)
                .ToList();
            if (dirtyItems.Count > 0)
            {
                dirtyHint = $" ({string.Join(", ", dirtyItems)})";
            }
        }

        string summary = isDirty
            ? $"Dirty working tree on {branch} ({shortSha}){dirtyHint}. Commit, stash, or delete untracked files before building."
            : behind > 0
                ? $"{behind} commit(s) behind upstream on {branch} ({shortSha})."
                : $"Up to date on {branch} ({shortSha}).";

        return new RepoCheckResult(true, hasGit, hasDotnet, branch, shortSha, behind, isDirty, summary);
    }

    public async Task<(bool Success, string Message)> PullAndBuildAsync(
        string repoPath, Action<string> onLog, CancellationToken ct = default)
    {
        if (!IsValidNectarRepo(repoPath))
        {
            onLog("[error] Invalid Nectar repository path.");
            return (false, "Invalid repository path.");
        }

        var dirtyCheck = await RunHiddenCaptureAsync("git", "status --porcelain", repoPath, ct);
        if (!string.IsNullOrWhiteSpace(dirtyCheck.StdOut))
        {
            onLog("[blocked] Working tree has uncommitted or untracked changes. Refusing to pull:");
            foreach (string entry in dirtyCheck.StdOut.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).Take(10))
            {
                onLog($"  {entry}");
            }
            return (false, "Working tree is dirty. See build log for listed files.");
        }

        onLog("$ git pull --ff-only");
        int pullExit = await RunHiddenStreamingAsync("git", "pull --ff-only", repoPath, onLog, ct);
        if (pullExit != 0)
        {
            onLog($"[error] git pull failed with exit code {pullExit}.");
            return (false, $"git pull failed (exit {pullExit}).");
        }

        const string buildArgs = "build nectar-winui/Nectar.WinUI.csproj -c Release -r win-x64 --no-self-contained";
        onLog($"$ dotnet {buildArgs}");
        int buildExit = await RunHiddenStreamingAsync("dotnet", buildArgs, repoPath, onLog, ct);
        if (buildExit != 0)
        {
            onLog($"[error] dotnet build failed with exit code {buildExit}.");
            return (false, $"Build failed (exit {buildExit}).");
        }

        string? builtDir = LocateBuildOutput(repoPath);
        if (builtDir is null)
        {
            onLog("[error] Could not locate built Nectar.exe output directory.");
            return (false, "Built output directory not found.");
        }

        onLog($"[ok] Build succeeded: {builtDir}");
        onLog("[swap] Scheduling hardened hidden binary swap (log: %LOCALAPPDATA%\\Nectar\\swap.log)...");
        LaunchSwapScript(builtDir, AppContext.BaseDirectory, Environment.ProcessId);
        return (true, "Build complete. Swapping binaries and relaunching Nectar...");
    }

    private static string? LocateBuildOutput(string repoPath)
    {
        string[] candidates =
        [
            Path.Combine(repoPath, "nectar-winui", "bin", "Release", "net8.0-windows10.0.22621.0", "win-x64"),
            Path.Combine(repoPath, "nectar-winui", "bin", "x64", "Release", "net8.0-windows10.0.22621.0", "win-x64"),
        ];
        return candidates
            .Where(c => File.Exists(Path.Combine(c, "Nectar.exe")))
            .OrderByDescending(c => File.GetLastWriteTimeUtc(Path.Combine(c, "Nectar.exe")))
            .FirstOrDefault();
    }

    private static void LaunchSwapScript(string sourceDir, string targetDir, int currentPid)
    {
        string scriptPath = Path.Combine(Path.GetTempPath(), "nectar-winui-swap.ps1");
        string logDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Nectar");
        Directory.CreateDirectory(logDir);
        string logPath = Path.Combine(logDir, "swap.log").Replace("'", "''");
        string escapedSource = sourceDir.Replace("'", "''");
        string escapedTarget = targetDir.TrimEnd('\\').Replace("'", "''");

        string script = $$"""
            $ErrorActionPreference = 'Continue'
            $log = '{{logPath}}'
            function Write-SwapLog($m) { Add-Content -Path $log -Value ("[" + (Get-Date -Format 'u') + "] " + $m) }
            Write-SwapLog "Swap started for PID {{currentPid}}"
            try { Wait-Process -Id {{currentPid}} -Timeout 30 -ErrorAction SilentlyContinue } catch {}
            Start-Sleep -Milliseconds 400
            $src = '{{escapedSource}}'
            $dst = '{{escapedTarget}}'
            $srcNorm = [System.IO.Path]::GetFullPath($src).TrimEnd('\')
            $dstNorm = [System.IO.Path]::GetFullPath($dst).TrimEnd('\')
            $copied = $false
            if ($srcNorm.Equals($dstNorm, [System.StringComparison]::OrdinalIgnoreCase)) {
                $copied = $true
                Write-SwapLog "Source and target directories match ($dstNorm); skipping self-copy."
            } else {
                for ($attempt = 1; $attempt -le 15; $attempt++) {
                    try {
                        Copy-Item -Path (Join-Path $src '*') -Destination $dst -Recurse -Force -ErrorAction Stop
                        $copied = $true
                        Write-SwapLog "Copied binaries on attempt $attempt"
                        break
                    } catch {
                        Write-SwapLog "Attempt $attempt locked: $($_.Exception.Message)"
                        Start-Sleep -Milliseconds 400
                    }
                }
            }
            $exe = Join-Path $dst 'Nectar.exe'
            if (Test-Path $exe) {
                Write-SwapLog "Relaunching $exe (copied=$copied)"
                Start-Process -FilePath $exe -WorkingDirectory $dst
            } else {
                Write-SwapLog "ERROR: $exe not found"
            }
            Remove-Item -LiteralPath $MyInvocation.MyCommand.Path -Force -ErrorAction SilentlyContinue
            """;

        File.WriteAllText(scriptPath, script, Encoding.UTF8);

        var psi = new ProcessStartInfo
        {
            FileName = "powershell.exe",
            Arguments = $"-NoProfile -NonInteractive -ExecutionPolicy Bypass -WindowStyle Hidden -File \"{scriptPath}\"",
            UseShellExecute = false,
            CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden,
        };
        Process.Start(psi);
    }

    private static async Task<(int ExitCode, string StdOut, string StdErr)> RunHiddenCaptureAsync(
        string fileName, string arguments, string workingDirectory, CancellationToken ct)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = fileName, Arguments = arguments, WorkingDirectory = workingDirectory,
                UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden,
                RedirectStandardOutput = true, RedirectStandardError = true,
            };
            using var process = Process.Start(psi);
            if (process is null) return (-1, string.Empty, "Failed to start process.");
            Task<string> stdoutTask = process.StandardOutput.ReadToEndAsync(ct);
            Task<string> stderrTask = process.StandardError.ReadToEndAsync(ct);
            await process.WaitForExitAsync(ct);
            return (process.ExitCode, await stdoutTask, await stderrTask);
        }
        catch (Exception ex) { return (-1, string.Empty, ex.Message); }
    }

    private static async Task<int> RunHiddenStreamingAsync(
        string fileName, string arguments, string workingDirectory, Action<string> onLog, CancellationToken ct)
    {
        var psi = new ProcessStartInfo
        {
            FileName = fileName, Arguments = arguments, WorkingDirectory = workingDirectory,
            UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden,
            RedirectStandardOutput = true, RedirectStandardError = true,
        };
        using var process = new Process { StartInfo = psi, EnableRaisingEvents = true };
        process.OutputDataReceived += (_, e) => { if (e.Data is not null) onLog(e.Data); };
        process.ErrorDataReceived += (_, e) => { if (e.Data is not null) onLog(e.Data); };
        if (!process.Start()) return -1;
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        await process.WaitForExitAsync(ct);
        return process.ExitCode;
    }
}
