using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Nectar.WinUI.Services;

public sealed record ReleaseUpdateInfo(
    string TagName,
    string Version,
    bool IsPrerelease,
    string ReleaseNotes,
    string AssetName,
    string AssetDownloadUrl,
    string? Sha256SumsUrl,
    string? ManifestUrl,
    string HtmlUrl);

public sealed record WinUiUpdateManifest(
    string Shell,
    string Arch,
    string Version,
    string AssetName,
    string Sha256);

/// <summary>
/// Platform-neutral reliability, credential-safety, notification-tracking,
/// consumer updater, diagnostics redaction, and transactional swap helpers
/// shared by WinUI services and xUnit tests.
/// </summary>
public static partial class ReliabilityHelpers
{
    public const int DefaultBlueBubblesMaxSeen = 256;
    public const string ExpectedShellId = "winui3";
    public const string ExpectedArchId = "x64";

    private sealed record ServerBoundSecretEnvelope(string ServerUrl, string ProtectedPassword);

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

    public static string SerializeServerBoundSecret(string serverUrl, string protectedBase64)
    {
        var envelope = new ServerBoundSecretEnvelope(NormalizeServerUrl(serverUrl), protectedBase64);
        return JsonSerializer.Serialize(envelope);
    }

    public static bool TryExtractServerBoundSecret(
        string? rawContent,
        string? expectedServerUrl,
        bool allowLegacyUnbound,
        out string protectedBase64)
    {
        protectedBase64 = string.Empty;
        if (string.IsNullOrWhiteSpace(rawContent)) return false;

        string trimmed = rawContent.Trim();
        string expectedNorm = NormalizeServerUrl(expectedServerUrl);

        if (trimmed.StartsWith('{'))
        {
            try
            {
                var env = JsonSerializer.Deserialize<ServerBoundSecretEnvelope>(trimmed);
                if (env is null || string.IsNullOrWhiteSpace(env.ProtectedPassword)) return false;
                if (string.IsNullOrWhiteSpace(expectedNorm)) return false;
                if (!NormalizeServerUrl(env.ServerUrl).Equals(expectedNorm, StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }
                protectedBase64 = env.ProtectedPassword;
                return true;
            }
            catch
            {
                return false;
            }
        }

        if (!allowLegacyUnbound || string.IsNullOrWhiteSpace(expectedNorm)) return false;
        protectedBase64 = trimmed;
        return true;
    }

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

        newlySeen.Reverse();
        return newlySeen;
    }

    /// <summary>
    /// Builds the hardened transactional PowerShell swap script used by Local Builder
    /// and portable consumer updates: backs up the existing install directory before copying,
    /// retries on locked files, removes ONLY files belonging to the attempted update on rollback
    /// (never deleting unrelated files in the destination), preserves the recovery backup if
    /// rollback fails, and never relaunches a broken swap.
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
                            # Remove ONLY partially installed files that came from the attempted update ($src)
                            # and did not exist in $backup — never touch unrelated files in $dst.
                            $backupSet = [System.Collections.Generic.HashSet[string]]::new([System.StringComparer]::OrdinalIgnoreCase)
                            Get-ChildItem -LiteralPath $backup -Recurse -Force -File -ErrorAction SilentlyContinue | ForEach-Object {
                                $rel = $_.FullName.Substring($backup.Length).TrimStart('\')
                                [void]$backupSet.Add($rel)
                            }
                            $attemptedSet = [System.Collections.Generic.HashSet[string]]::new([System.StringComparer]::OrdinalIgnoreCase)
                            Get-ChildItem -LiteralPath $srcNorm -Recurse -Force -File -ErrorAction SilentlyContinue | ForEach-Object {
                                $rel = $_.FullName.Substring($srcNorm.Length).TrimStart('\')
                                [void]$attemptedSet.Add($rel)
                            }
                            foreach ($rel in $attemptedSet) {
                                if (-not $backupSet.Contains($rel)) {
                                    $candidate = Join-Path $dstNorm $rel
                                    if (Test-Path -LiteralPath $candidate -PathType Leaf) {
                                        Remove-Item -LiteralPath $candidate -Force -ErrorAction SilentlyContinue
                                    }
                                }
                            }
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
                    if ($copied -or $rolledBack) {
                        Remove-Item -LiteralPath $backup -Recurse -Force -ErrorAction SilentlyContinue
                    } else {
                        Write-SwapLog "Preserving recovery backup at $backup because rollback did not complete."
                    }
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

    /// <summary>
    /// Proper SemVer 2.0 comparison including numeric prerelease identifier ordering
    /// (e.g., 2.0.0-beta.10 > 2.0.0-beta.2, 2.0.0 > 2.0.0-rc.1).
    /// </summary>
    public static int CompareSemVer(string? a, string? b)
    {
        var pa = ParseSemVer(a);
        var pb = ParseSemVer(b);
        int c = pa.Major.CompareTo(pb.Major);
        if (c != 0) return c;
        c = pa.Minor.CompareTo(pb.Minor);
        if (c != 0) return c;
        c = pa.Patch.CompareTo(pb.Patch);
        if (c != 0) return c;

        bool aHasPre = !string.IsNullOrEmpty(pa.Pre);
        bool bHasPre = !string.IsNullOrEmpty(pb.Pre);
        if (!aHasPre && !bHasPre) return 0;
        if (!aHasPre && bHasPre) return 1;
        if (aHasPre && !bHasPre) return -1;

        string[] aParts = pa.Pre.Split('.');
        string[] bParts = pb.Pre.Split('.');
        int len = Math.Min(aParts.Length, bParts.Length);
        for (int i = 0; i < len; i++)
        {
            bool aNum = int.TryParse(aParts[i], out int ai);
            bool bNum = int.TryParse(bParts[i], out int bi);
            int cmp = (aNum, bNum) switch
            {
                (true, true) => ai.CompareTo(bi),
                (true, false) => -1, // SemVer 2.0: numeric identifiers always have lower precedence than non-numeric
                (false, true) => 1,
                _ => string.Compare(aParts[i], bParts[i], StringComparison.OrdinalIgnoreCase)
            };
            if (cmp != 0) return cmp;
        }
        return aParts.Length.CompareTo(bParts.Length);
    }

    private static (int Major, int Minor, int Patch, string Pre) ParseSemVer(string? v)
    {
        if (string.IsNullOrWhiteSpace(v)) return (0, 0, 0, string.Empty);
        string clean = v.Trim().TrimStart('v', 'V');
        int plus = clean.IndexOf('+');
        if (plus >= 0) clean = clean[..plus];
        string pre = string.Empty;
        int dash = clean.IndexOf('-');
        if (dash >= 0)
        {
            pre = clean[(dash + 1)..];
            clean = clean[..dash];
        }
        string[] parts = clean.Split('.');
        int major = parts.Length > 0 && int.TryParse(parts[0], out int m) ? m : 0;
        int minor = parts.Length > 1 && int.TryParse(parts[1], out int n) ? n : 0;
        int patch = parts.Length > 2 && int.TryParse(parts[2], out int p) ? p : 0;
        return (major, minor, patch, pre);
    }

    /// <summary>
    /// Strict asset guard preventing cross-framework (Tauri -> WinUI) or wrong-arch installs.
    /// Asset name MUST explicitly identify both WinUI and x64.
    /// </summary>
    public static bool IsEligibleWinUiX64Asset(string? assetName)
    {
        if (string.IsNullOrWhiteSpace(assetName)) return false;
        string lower = assetName.Trim().ToLowerInvariant();
        if (!lower.EndsWith(".exe") && !lower.EndsWith(".zip")) return false;
        if (lower.Contains("tauri")) return false;
        bool hasWinUi = lower.Contains("winui");
        bool hasX64 = lower.Contains("x64") || lower.Contains("win-x64");
        return hasWinUi && hasX64;
    }

    public static bool TryValidateWinUiManifest(
        string? manifestJson,
        string expectedAssetName,
        out WinUiUpdateManifest? manifest,
        out string error)
    {
        manifest = null;
        error = string.Empty;
        if (string.IsNullOrWhiteSpace(manifestJson))
        {
            error = "Missing WinUI update manifest.";
            return false;
        }
        try
        {
            var parsed = JsonSerializer.Deserialize<WinUiUpdateManifest>(
                manifestJson,
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
            if (parsed is null)
            {
                error = "Invalid WinUI update manifest JSON.";
                return false;
            }
            if (!ExpectedShellId.Equals(parsed.Shell?.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                error = $"Manifest shell mismatch (expected {ExpectedShellId}, got {parsed.Shell}).";
                return false;
            }
            if (!ExpectedArchId.Equals(parsed.Arch?.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                error = $"Manifest architecture mismatch (expected {ExpectedArchId}, got {parsed.Arch}).";
                return false;
            }
            if (!expectedAssetName.Equals(parsed.AssetName?.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                error = $"Manifest asset mismatch (expected {expectedAssetName}, got {parsed.AssetName}).";
                return false;
            }
            if (string.IsNullOrWhiteSpace(parsed.Sha256) || parsed.Sha256.Trim().Length != 64)
            {
                error = "Manifest is missing a valid 64-char SHA-256 digest.";
                return false;
            }
            manifest = parsed;
            return true;
        }
        catch (Exception ex)
        {
            error = $"Manifest parse error: {ex.Message}";
            return false;
        }
    }

    public static bool IsTrustedAuthenticodeStatus(string? status) =>
        "Valid".Equals(status?.Trim(), StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Selects the newest eligible WinUI 3 x64 GitHub release newer than <paramref name="currentVersion"/>.
    /// Explicitly rejects legacy Tauri releases and non-WinUI/non-x64 artifacts.
    /// </summary>
    public static ReleaseUpdateInfo? SelectBestRelease(
        string releasesJson,
        string currentVersion,
        bool includePrerelease,
        bool preferPortableZip)
    {
        try
        {
            using var doc = JsonDocument.Parse(releasesJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return null;

            ReleaseUpdateInfo? best = null;
            foreach (var rel in doc.RootElement.EnumerateArray())
            {
                if (rel.TryGetProperty("draft", out var draft) && draft.ValueKind == JsonValueKind.True) continue;
                bool isPre = rel.TryGetProperty("prerelease", out var pre) && pre.ValueKind == JsonValueKind.True;
                if (isPre && !includePrerelease) continue;

                string tag = rel.TryGetProperty("tag_name", out var tn) ? tn.GetString() ?? string.Empty : string.Empty;
                if (string.IsNullOrWhiteSpace(tag)) continue;
                if (CompareSemVer(tag, currentVersion) <= 0) continue;
                if (best is not null && CompareSemVer(tag, best.TagName) <= 0) continue;

                string body = rel.TryGetProperty("body", out var bd) && bd.ValueKind == JsonValueKind.String
                    ? bd.GetString() ?? string.Empty : string.Empty;
                string htmlUrl = rel.TryGetProperty("html_url", out var hu) && hu.ValueKind == JsonValueKind.String
                    ? hu.GetString() ?? string.Empty : string.Empty;

                string assetName = string.Empty;
                string assetUrl = string.Empty;
                string? sumsUrl = null;
                string? manifestUrl = null;

                if (rel.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array)
                {
                    foreach (var a in assets.EnumerateArray())
                    {
                        string name = a.TryGetProperty("name", out var an) ? an.GetString() ?? string.Empty : string.Empty;
                        string url = a.TryGetProperty("browser_download_url", out var du) ? du.GetString() ?? string.Empty : string.Empty;
                        if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(url)) continue;

                        if (name.Equals("nectar-winui-manifest.json", StringComparison.OrdinalIgnoreCase))
                        {
                            manifestUrl = url;
                            continue;
                        }
                        if (name.Contains("SHA256", StringComparison.OrdinalIgnoreCase) && name.EndsWith(".txt", StringComparison.OrdinalIgnoreCase))
                        {
                            sumsUrl = url;
                            continue;
                        }

                        if (!IsEligibleWinUiX64Asset(name)) continue;

                        bool isZip = name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase);
                        bool isExe = name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase);
                        if (preferPortableZip && isZip)
                        {
                            assetName = name;
                            assetUrl = url;
                        }
                        else if (!preferPortableZip && isExe && string.IsNullOrEmpty(assetUrl))
                        {
                            assetName = name;
                            assetUrl = url;
                        }
                        else if (string.IsNullOrEmpty(assetUrl) && (isExe || isZip))
                        {
                            assetName = name;
                            assetUrl = url;
                        }
                    }
                }

                if (string.IsNullOrWhiteSpace(assetUrl)) continue;
                best = new ReleaseUpdateInfo(
                    tag,
                    tag.TrimStart('v', 'V'),
                    isPre,
                    body.Trim(),
                    assetName,
                    assetUrl,
                    sumsUrl,
                    manifestUrl,
                    htmlUrl);
            }

            return best;
        }
        catch
        {
            return null;
        }
    }

    public static string? ParseSha256Sums(string sumsText, string assetName)
    {
        if (string.IsNullOrWhiteSpace(sumsText) || string.IsNullOrWhiteSpace(assetName)) return null;
        foreach (string rawLine in sumsText.Split('\n'))
        {
            string line = rawLine.Trim();
            if (string.IsNullOrWhiteSpace(line)) continue;
            string[] parts = line.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 2) continue;
            string hash = parts[0].Trim();
            string file = parts[^1].Trim().TrimStart('*');
            if (hash.Length == 64 && file.Equals(assetName, StringComparison.OrdinalIgnoreCase))
            {
                return hash.ToLowerInvariant();
            }
        }
        return null;
    }

    [GeneratedRegex(@"password=[^&\s""']+", RegexOptions.IgnoreCase)]
    private static partial Regex PasswordQueryRegex();

    [GeneratedRegex(@"(?i)(Bearer\s+|token=|secret=|api[_-]?key=)[^\s""'&]+")]
    private static partial Regex TokenSecretRegex();

    [GeneratedRegex(@"C:\\Users\\[^\\/\s""']+", RegexOptions.IgnoreCase)]
    private static partial Regex UserProfilePathRegex();

    public static string RedactDiagnosticsText(string? input)
    {
        if (string.IsNullOrEmpty(input)) return string.Empty;
        string s = PasswordQueryRegex().Replace(input, "password=***");
        s = TokenSecretRegex().Replace(s, "$1***");
        s = UserProfilePathRegex().Replace(s, @"C:\Users\<redacted>");
        return s;
    }
}
