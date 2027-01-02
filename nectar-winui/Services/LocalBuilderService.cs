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

        // Never build into bin while Nectar may be running from that directory.
        // A fresh output directory also prevents a failed build from selecting an older payload.
        string stageDir = Directory.CreateTempSubdirectory("nectar-local-build-").FullName;
        bool handedOff = false;
        try
        {
            string buildArgs = BuildArguments(stageDir);
            onLog($"$ dotnet {buildArgs}");
            int buildExit = await RunHiddenStreamingAsync("dotnet", buildArgs, repoPath, onLog, ct);
            if (buildExit != 0)
            {
                onLog($"[error] dotnet build failed with exit code {buildExit}.");
                return (false, $"Build failed (exit {buildExit}).");
            }

            if (!ReliabilityHelpers.HasDesktopPayload(stageDir))
            {
                onLog("[error] Staged WinUI desktop payload is incomplete.");
                return (false, "Desktop payload incomplete.");
            }

            onLog($"[ok] Build succeeded: {stageDir}");
            onLog("[swap] Scheduling hardened hidden binary swap (log: %LOCALAPPDATA%\\Nectar\\swap.log)...");
            LaunchSwapScript(stageDir, AppContext.BaseDirectory, Environment.ProcessId);
            handedOff = true;
            return (true, "Build complete. Swapping binaries and relaunching Nectar...");
        }
        finally
        {
            if (!handedOff)
            {
                try { Directory.Delete(stageDir, recursive: true); }
                catch (Exception ex) { onLog($"[warning] Could not remove staging directory: {ex.Message}"); }
            }
        }
    }

    internal static string BuildArguments(string stageDir) =>
        $"build nectar-winui/Nectar.WinUI.csproj -c Release -p:Platform=x64 -r win-x64 --self-contained true --output \"{stageDir}\"";

    private static void LaunchSwapScript(string sourceDir, string targetDir, int currentPid)
    {
        string scriptPath = Path.Combine(Path.GetTempPath(), $"nectar-winui-swap-{Guid.NewGuid():N}.ps1");
        string logDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Nectar");
        Directory.CreateDirectory(logDir);
        string logPath = Path.Combine(logDir, "swap.log");
        string script = ReliabilityHelpers.BuildLocalBuilderSwapScript(sourceDir, targetDir, currentPid, logPath, removeSourceAfterSwap: true);

        File.WriteAllText(scriptPath, script, Encoding.UTF8);

        var psi = new ProcessStartInfo
        {
            FileName = "powershell.exe",
            Arguments = $"-NoProfile -NonInteractive -ExecutionPolicy Bypass -WindowStyle Hidden -File \"{scriptPath}\"",
            UseShellExecute = false,
            CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden,
        };
        using var process = Process.Start(psi) ?? throw new InvalidOperationException("Could not start the update helper.");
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
