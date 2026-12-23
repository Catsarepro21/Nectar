using System.Text;

namespace Nectar.WinUI.Services;

/// <summary>
/// Platform-neutral reliability, credential-safety, notification-tracking, and
/// transactional swap helpers shared by WinUI services and xUnit tests.
/// </summary>
public static class ReliabilityHelpers
{
    public const int DefaultBlueBubblesMaxSeen = 256;

    /// <summary>
    /// Determines whether an imported settings snapshot may reuse the saved DPAPI
    /// BlueBubbles password. Reuses on startup load or when the normalized server URL
    /// matches the currently configured server; requires fresh credentials if an
    /// imported snapshot changes the server address.
    /// </summary>
    public static bool ShouldReuseSavedBlueBubblesPassword(
        bool isStartupLoad,
        string? currentServerUrl,
        string? importedServerUrl)
    {
        if (isStartupLoad) return true;
        string currentNorm = NormalizeServerUrl(currentServerUrl);
        string importedNorm = NormalizeServerUrl(importedServerUrl);
        if (string.IsNullOrWhiteSpace(currentNorm) || string.IsNullOrWhiteSpace(importedNorm))
        {
            return false;
        }
        return currentNorm.Equals(importedNorm, StringComparison.OrdinalIgnoreCase);
    }

    public static string NormalizeServerUrl(string? url) =>
        (url ?? string.Empty).Trim().TrimEnd('/');

    /// <summary>
    /// Records newly arrived incoming messages in the bounded seen-GUID tracker and
    /// returns all newly seen messages in chronological order (oldest first) when
    /// <paramref name="emitNew"/> is true.
    /// </summary>
    public static List<T> ExtractNewIncomingMessages<T>(
        IEnumerable<T> fetchedDesc,
        Func<T, string> getGuid,
        Func<T, bool> isEligibleIncoming,
        HashSet<string> seenGuids,
        Queue<string> seenOrder,
        bool emitNew,
        int maxSeen = DefaultBlueBubblesMaxSeen)
    {
        int cap = Math.Max(1, maxSeen);
        var newlySeen = new List<T>();

        foreach (var item in fetchedDesc)
        {
            if (!isEligibleIncoming(item)) continue;
            string guid = getGuid(item);
            if (string.IsNullOrWhiteSpace(guid)) continue;

            if (seenGuids.Add(guid))
            {
                seenOrder.Enqueue(guid);
                while (seenOrder.Count > cap)
                {
                    seenGuids.Remove(seenOrder.Dequeue());
                }

                if (emitNew)
                {
                    newlySeen.Add(item);
                }
            }
        }

        // API returns DESC (newest first); reverse so banners display oldest-to-newest.
        newlySeen.Reverse();
        return newlySeen;
    }

    /// <summary>
    /// Builds the hardened transactional PowerShell swap script used by Local Builder:
    /// backs up the existing install directory before copying, retries on locked files,
    /// rolls back automatically if replacement fails, and never relaunches a broken swap.
    /// </summary>
    public static string BuildLocalBuilderSwapScript(
        string sourceDir,
        string targetDir,
        int currentPid,
        string logPath)
    {
        string escapedLog = logPath.Replace("'", "''");
        string escapedSource = sourceDir.Replace("'", "''");
        string escapedTarget = targetDir.TrimEnd('\\').Replace("'", "''");

        return $$"""
            $ErrorActionPreference = 'Continue'
            $log = '{{escapedLog}}'
            function Write-SwapLog($m) { Add-Content -Path $log -Value ("[" + (Get-Date -Format 'u') + "] " + $m) }
            Write-SwapLog "Swap started for PID {{currentPid}}"
            try { Wait-Process -Id {{currentPid}} -Timeout 30 -ErrorAction SilentlyContinue } catch {}
            Start-Sleep -Milliseconds 400
            $src = '{{escapedSource}}'
            $dst = '{{escapedTarget}}'
            $srcNorm = [System.IO.Path]::GetFullPath($src).TrimEnd('\')
            $dstNorm = [System.IO.Path]::GetFullPath($dst).TrimEnd('\')
            $copied = $false
            $rolledBack = $false
            $backup = $null
            if ($srcNorm.Equals($dstNorm, [System.StringComparison]::OrdinalIgnoreCase)) {
                $copied = $true
                Write-SwapLog "Source and target directories match ($dstNorm); skipping self-copy."
            } else {
                $backup = Join-Path $env:TEMP ('nectar-swap-backup-' + [Guid]::NewGuid().ToString('N'))
                $backupOk = $false
                try {
                    New-Item -ItemType Directory -Path $backup -Force -ErrorAction Stop | Out-Null
                    if (Test-Path -LiteralPath $dst) {
                        Copy-Item -Path (Join-Path $dst '*') -Destination $backup -Recurse -Force -ErrorAction Stop
                    }
                    $backupOk = $true
                    Write-SwapLog "Backed up existing installation to $backup"
                } catch {
                    Write-SwapLog "Backup failed; aborting swap without modifying target: $($_.Exception.Message)"
                }

                if ($backupOk) {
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

                    if (-not $copied) {
                        Write-SwapLog "Swap failed after retries; rolling back from $backup"
                        try {
                            Copy-Item -Path (Join-Path $backup '*') -Destination $dst -Recurse -Force -ErrorAction Stop
                            $rolledBack = $true
                            Write-SwapLog "Rollback succeeded."
                        } catch {
                            Write-SwapLog "CRITICAL: Rollback failed: $($_.Exception.Message)"
                        }
                    }
                } else {
                    $rolledBack = $true
                }

                if ($backup -and (Test-Path -LiteralPath $backup)) {
                    Remove-Item -LiteralPath $backup -Recurse -Force -ErrorAction SilentlyContinue
                }
            }
            $exe = Join-Path $dst 'Nectar.exe'
            if (($copied -or $rolledBack) -and (Test-Path -LiteralPath $exe)) {
                Write-SwapLog "Relaunching $exe (copied=$copied, rolledBack=$rolledBack)"
                Start-Process -FilePath $exe -WorkingDirectory $dst
            } else {
                Write-SwapLog "ERROR: Skipping relaunch (copied=$copied, rolledBack=$rolledBack, exeExists=$(Test-Path -LiteralPath $exe))"
            }
            Remove-Item -LiteralPath $MyInvocation.MyCommand.Path -Force -ErrorAction SilentlyContinue
            """;
    }
}
