using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Nectar.WinUI.Services;

public enum IslandTab
{
    Home = 0,
    Control = 1,
    Network = 2,
    Clips = 3,
    Focus = 4,
    Drop = 5,
    Alerts = 6,
    Calendar = 7,
    Phone = 8
}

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

public sealed record WinUiManifestAsset(
    string AssetName,
    string Sha256,
    string? Kind = null);

public sealed record WinUiUpdateManifest(
    string Shell,
    string Arch,
    string Version,
    string? AssetName = null,
    string? Sha256 = null,
    List<WinUiManifestAsset>? Assets = null);

/// <summary>
/// Platform-neutral reliability, credential-safety, notification-tracking,
/// consumer updater, diagnostics redaction, and transactional swap helpers
/// shared by WinUI services and xUnit tests.
/// </summary>
public static partial class ReliabilityHelpers
{
    public const int DefaultBlueBubblesMaxSeen = 4096;

    public static int DockDropIndex(double x, double pitch, int count)
    {
        if (count <= 0 || pitch <= 0 || !double.IsFinite(x) || !double.IsFinite(pitch)) return -1;
        return (int)Math.Clamp(Math.Floor(x / pitch), 0, count - 1);
    }

    public static bool HasBlueBubblesHelper(string metadata)
    {
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(metadata);
            return doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object
                && data.TryGetProperty("private_api", out var api) && api.ValueKind == JsonValueKind.True
                && data.TryGetProperty("helper_connected", out var helper) && helper.ValueKind == JsonValueKind.True;
        }
        catch (System.Text.Json.JsonException) { return false; }
    }

    public static bool IsAllowedSpotlightUrl(string value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Any(char.IsControl) || value.Contains('\\')
            || !Uri.TryCreate(value, UriKind.Absolute, out var uri)
            || uri.Host.Length == 0 || uri.UserInfo.Length != 0) return false;

        if (uri.Scheme is "https" or "http") return uri.IsWellFormedOriginalString();
        if (uri.Query.Length != 0 || uri.Fragment.Length != 0 || !uri.IsDefaultPort) return false;
        if (uri.Scheme == "playnite" && uri.Host == "playnite")
            return uri.AbsolutePath.StartsWith("/start/", StringComparison.Ordinal)
                && Guid.TryParseExact(uri.AbsolutePath[7..], "D", out _);
        return uri.Scheme == "discord" && uri.Host == "-" &&
            Regex.IsMatch(uri.AbsolutePath, @"^/channels/(?:@me|[0-9]+)(?:/[0-9]+){0,2}/?$");
    }

    public static bool ClipboardMarkerAllows(object? marker) => marker switch
    {
        bool value => value,
        int value => value == 1,
        uint value => value == 1,
        byte[] bytes when bytes.Length == 4 => System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(bytes) == 1,
        _ => false
    };

    public static string? ReadProcessOutput(System.Diagnostics.Process process, int timeoutMs)
    {
        // Drain both pipes before waiting. Never wait for EOF from an inherited handle indefinitely.
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StartInfo.RedirectStandardError ? process.StandardError.ReadToEndAsync() : Task.FromResult("");
        var completed = Task.WhenAll(stdout, stderr, process.WaitForExitAsync());
        if (!completed.Wait(timeoutMs))
        {
            try { process.Kill(entireProcessTree: true); } catch { }
            return null;
        }
        return process.ExitCode == 0 ? stdout.Result : null;
    }
    public const string ExpectedShellId = "winui3";
    public const string ExpectedArchId = "x64";
    public const string DefaultExpectedPublisher = "Nectar";

    /// <summary>
    /// Determines whether BlueBubbles should advance its persisted synchronization cursor.
    /// Never advances when pagination was truncated at maxPages or terminated by an intermediate failure.
    /// </summary>
    public static bool ShouldAdvanceSyncCursor(
        bool paginationComplete,
        bool hitKnownGuid,
        bool isColdStart,
        int pagesFetched,
        int maxPages,
        int lastPageCount,
        int pageSize)
    {
        if (isColdStart) return pagesFetched > 0;
        if (!paginationComplete) return false;
        if (hitKnownGuid) return true;
        if (pagesFetched >= maxPages && lastPageCount >= pageSize) return false;
        return true;
    }

    /// <summary>
    /// Formats a clean display text for BlueBubbles messages, preserving attachment-only
    /// messages (photos, videos, audio, files) instead of dropping them when text is empty.
    /// </summary>
    public static (string DisplayText, bool HasAttachments) ResolveBlueBubblesMessageContent(
        string? rawText,
        JsonElement itemElement)
    {
        string text = (rawText ?? string.Empty).Trim();
        int attachmentCount = 0;
        string? firstMime = null;
        string? firstName = null;

        if (itemElement.TryGetProperty("attachments", out var atts) && atts.ValueKind == JsonValueKind.Array)
        {
            foreach (var att in atts.EnumerateArray())
            {
                attachmentCount++;
                if (firstMime is null && att.TryGetProperty("mimeType", out var mt) && mt.ValueKind == JsonValueKind.String)
                {
                    firstMime = mt.GetString();
                }
                if (firstName is null && att.TryGetProperty("transferName", out var tn) && tn.ValueKind == JsonValueKind.String)
                {
                    firstName = tn.GetString();
                }
            }
        }
        else if (itemElement.TryGetProperty("hasAttachments", out var ha) && ha.ValueKind == JsonValueKind.True)
        {
            attachmentCount = 1;
        }

        bool hasAttachments = attachmentCount > 0;
        if (!string.IsNullOrWhiteSpace(text))
        {
            return (text, hasAttachments);
        }

        if (!hasAttachments)
        {
            return (string.Empty, false);
        }

        string label = firstMime?.ToLowerInvariant() switch
        {
            string m when m.StartsWith("image/", StringComparison.Ordinal) => "Photo",
            string m when m.StartsWith("video/", StringComparison.Ordinal) => "Video",
            string m when m.StartsWith("audio/", StringComparison.Ordinal) => "Audio",
            _ => !string.IsNullOrWhiteSpace(firstName) ? firstName.Trim() : "Attachment"
        };

        string summary = attachmentCount > 1 ? $"[{attachmentCount} Attachments]" : $"[{label}]";
        return (summary, true);
    }

    public sealed class PerConversationUnreadTracker
    {
        private readonly Dictionary<string, int> _byChat = new(StringComparer.OrdinalIgnoreCase);

        public int TotalUnread => _byChat.Values.Sum();

        public int GetForChat(string? chatGuid)
        {
            string key = NormalizeChatKey(chatGuid);
            return _byChat.TryGetValue(key, out int count) ? count : 0;
        }

        public IReadOnlyDictionary<string, int> Snapshot() =>
            new Dictionary<string, int>(_byChat, StringComparer.OrdinalIgnoreCase);

        public void Increment(string? chatGuid, int delta = 1)
        {
            if (delta <= 0) return;
            string key = NormalizeChatKey(chatGuid);
            _byChat[key] = _byChat.TryGetValue(key, out int cur) ? cur + delta : delta;
        }

        public bool ClearChat(string? chatGuid)
        {
            string key = NormalizeChatKey(chatGuid);
            return _byChat.Remove(key);
        }

        public bool ClearAll()
        {
            if (_byChat.Count == 0) return false;
            _byChat.Clear();
            return true;
        }

        private static string NormalizeChatKey(string? chatGuid) =>
            string.IsNullOrWhiteSpace(chatGuid) ? "_unknown" : chatGuid.Trim();
    }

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
        string logPath,
        bool removeSourceAfterSwap = false)
    {
        string escapedLog = logPath.Replace("'", "''");
        string escapedSource = sourceDir.Replace("'", "''");
        string escapedTarget = targetDir.TrimEnd('\\').Replace("'", "''");

        return $$"""
            $ErrorActionPreference = 'Continue'
            $log = '{{escapedLog}}'
            function Write-SwapLog($m) { Add-Content -LiteralPath $log -Value ("[" + (Get-Date -Format 'u') + "] " + $m) }
            $src = '{{escapedSource}}'
            $dst = '{{escapedTarget}}'
            $srcNorm = [System.IO.Path]::GetFullPath($src).TrimEnd('\')
            $dstNorm = [System.IO.Path]::GetFullPath($dst).TrimEnd('\')
            function Remove-OwnedStage {
                if ({{(removeSourceAfterSwap ? "$true" : "$false")}} -and -not $srcNorm.Equals($dstNorm, [System.StringComparison]::OrdinalIgnoreCase)) {
                    Remove-Item -LiteralPath $srcNorm -Recurse -Force -ErrorAction SilentlyContinue
                }
            }
            Write-SwapLog "Swap started for PID {{currentPid}}"
            try { Wait-Process -Id {{currentPid}} -Timeout 30 -ErrorAction SilentlyContinue } catch {}
            if (Get-Process -Id {{currentPid}} -ErrorAction SilentlyContinue) {
                Write-SwapLog "Nectar did not exit. Installation unchanged."
                Remove-OwnedStage
                exit 1
            }
            Start-Sleep -Milliseconds 400
            $copied = $false
            $rolledBack = $false
            $backup = $null
            function Install-SwapFile($sourceFile, $destinationFile) {
                $folder = [IO.Path]::GetDirectoryName($destinationFile)
                [void][IO.Directory]::CreateDirectory($folder)
                $pending = Join-Path $folder ('.nectar-' + [guid]::NewGuid().ToString('N') + '.tmp')
                try {
                    [IO.File]::Copy($sourceFile, $pending)
                    if ([IO.File]::Exists($destinationFile)) {
                        [IO.File]::Replace($pending, $destinationFile, [System.Management.Automation.Language.NullString]::Value)
                    } else {
                        [IO.File]::Move($pending, $destinationFile)
                    }
                } finally {
                    if ([IO.File]::Exists($pending)) { Remove-Item -LiteralPath $pending -Force -ErrorAction SilentlyContinue }
                }
            }
            if ($srcNorm.Equals($dstNorm, [System.StringComparison]::OrdinalIgnoreCase)) {
                $copied = $true
                Write-SwapLog "Source and target directories match ($dstNorm); skipping self-copy."
            } else {
                $backup = Join-Path $env:TEMP ('nectar-swap-backup-' + [Guid]::NewGuid().ToString('N'))
                $backupOk = $false
                try {
                    New-Item -ItemType Directory -Path $backup -Force -ErrorAction Stop | Out-Null
                    if (Test-Path -LiteralPath $dst) {
                        Get-ChildItem -LiteralPath $dst -Force -ErrorAction Stop | Copy-Item -Destination $backup -Recurse -Force -ErrorAction Stop
                    }
                    $sources = @(Get-ChildItem -LiteralPath $srcNorm -Recurse -Force -File -ErrorAction Stop | Sort-Object FullName)
                    if (-not [IO.File]::Exists((Join-Path $srcNorm 'Nectar.exe'))) { throw 'Missing staged Nectar.exe' }
                    $backupOk = $true
                    Write-SwapLog "Backed up existing installation to $backup"
                } catch {
                    Write-SwapLog "Backup failed; aborting swap without modifying target: $($_.Exception.Message)"
                }

                if ($backupOk) {
                    $attemptedSet = [System.Collections.Generic.HashSet[string]]::new([System.StringComparer]::OrdinalIgnoreCase)
                    for ($attempt = 1; $attempt -le 15; $attempt++) {
                        try {
                            foreach ($sourceFile in $sources) {
                                $rel = $sourceFile.FullName.Substring($srcNorm.Length).TrimStart('\')
                                if ($attemptedSet.Contains($rel)) { continue }
                                Install-SwapFile $sourceFile.FullName (Join-Path $dstNorm $rel)
                                [void]$attemptedSet.Add($rel)
                            }
                            if (-not (Test-Path -LiteralPath (Join-Path $dst 'Nectar.exe') -PathType Leaf)) { throw 'No executable after copy' }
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
                            Get-ChildItem -LiteralPath $backup -Recurse -Force -File -ErrorAction Stop | ForEach-Object {
                                $rel = $_.FullName.Substring($backup.Length).TrimStart('\')
                                [void]$backupSet.Add($rel)
                            }
                            foreach ($rel in $attemptedSet) {
                                $candidate = Join-Path $dstNorm $rel
                                if (-not $backupSet.Contains($rel)) {
                                    if (Test-Path -LiteralPath $candidate -PathType Leaf) {
                                        Remove-Item -LiteralPath $candidate -Force -ErrorAction Stop
                                    }
                                } else {
                                    $backupFile = Join-Path $backup $rel
                                    Install-SwapFile $backupFile $candidate
                                }
                            }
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
            if ($copied -or $rolledBack) { Remove-OwnedStage }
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
        if (lower.Contains("tauri") || lower.Contains("unsigned") || lower.IndexOfAny(['/', '\\', ':']) >= 0) return false;
        bool hasWinUi = lower.Contains("winui");
        bool hasX64 = lower.Contains("x64") || lower.Contains("win-x64");
        return hasWinUi && hasX64;
    }

    public static FileStream OpenVerifiedUpdate(string path, string expectedDigest)
    {
        // Keep a single read handle from the install-time check through extraction.
        var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        try
        {
            string digest = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(stream));
            if (!string.Equals(digest, expectedDigest, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Update file changed after download. Please download it again.");
            stream.Position = 0;
            return stream;
        }
        catch { stream.Dispose(); throw; }
    }

    public static bool HasDesktopPayload(string directory)
    {
        string[] files = ["Nectar.exe", "Nectar.dll", "Nectar.deps.json", "Nectar.runtimeconfig.json",
            "Restore-Taskbar.exe", "hostfxr.dll", "coreclr.dll", "Microsoft.ui.xaml.dll", "WebView2Loader.dll",
            "Assets/Map/map.html", "Assets/Map/leaflet.js", "Assets/Map/leaflet.css", "scripts/measure-nectar-perf.ps1"];
        return files.All(file => new FileInfo(Path.Combine(directory, file)) is { Exists: true, Length: > 0 });
    }

    public static bool TryValidateWinUiManifest(
        string? manifestJson,
        string expectedAssetName,
        out WinUiUpdateManifest? manifest,
        out string error) =>
        TryValidateWinUiManifest(manifestJson, expectedAssetName, expectedVersion: null, out manifest, out error);

    public static bool TryValidateWinUiManifest(
        string? manifestJson,
        string expectedAssetName,
        string? expectedVersion,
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
            if (!string.IsNullOrWhiteSpace(expectedVersion))
            {
                string normExpected = expectedVersion.Trim().TrimStart('v', 'V');
                string normManifest = (parsed.Version ?? string.Empty).Trim().TrimStart('v', 'V');
                if (!normExpected.Equals(normManifest, StringComparison.OrdinalIgnoreCase))
                {
                    error = $"Manifest version mismatch (expected {normExpected}, got {parsed.Version}).";
                    return false;
                }
            }

            string? matchedAssetName = null;
            string? matchedSha = null;
            if (parsed.Assets is { Count: > 0 })
            {
                var entry = parsed.Assets.FirstOrDefault(a =>
                    expectedAssetName.Equals(a.AssetName?.Trim(), StringComparison.OrdinalIgnoreCase));
                if (entry is not null)
                {
                    matchedAssetName = entry.AssetName.Trim();
                    matchedSha = entry.Sha256?.Trim();
                }
            }
            else if (expectedAssetName.Equals(parsed.AssetName?.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                matchedAssetName = parsed.AssetName!.Trim();
                matchedSha = parsed.Sha256?.Trim();
            }

            if (string.IsNullOrWhiteSpace(matchedAssetName))
            {
                error = $"Manifest does not list asset {expectedAssetName}.";
                return false;
            }
            if (string.IsNullOrWhiteSpace(matchedSha) || matchedSha.Length != 64 || !IsHexString(matchedSha))
            {
                error = "Manifest is missing a valid 64-char SHA-256 digest.";
                return false;
            }
            manifest = parsed with { AssetName = matchedAssetName, Sha256 = matchedSha.ToLowerInvariant() };
            return true;
        }
        catch (Exception ex)
        {
            error = $"Manifest parse error: {ex.Message}";
            return false;
        }
    }

    private static bool IsHexString(string value)
    {
        foreach (char c in value)
        {
            bool isHex = (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F');
            if (!isHex) return false;
        }
        return true;
    }

    public static bool IsTrustedAuthenticodeStatus(string? status) =>
        "Valid".Equals(status?.Trim(), StringComparison.OrdinalIgnoreCase);

    private static readonly HashSet<string> AllowedPublisherRdnValues = new(StringComparer.OrdinalIgnoreCase)
    {
        "Nectar",
        "Nectar Desktop",
        "Catsarepro21"
    };

    /// <summary>
    /// Parses an X.509 Distinguished Name (e.g. "CN=Nectar Desktop, O=Catsarepro21, C=US")
    /// into exact RDN key-value pairs so publisher validation never relies on loose substring matching.
    /// </summary>
    public static Dictionary<string, string> ParseDistinguishedName(string? subject)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(subject)) return map;

        int i = 0;
        int n = subject.Length;
        while (i < n)
        {
            while (i < n && (subject[i] == ' ' || subject[i] == ',')) i++;
            int eq = subject.IndexOf('=', i);
            if (eq <= i) { map.Clear(); return map; }
            string key = subject[i..eq].Trim();
            i = eq + 1;

            var val = new StringBuilder();
            bool inQuotes = false;
            while (i < n)
            {
                char c = subject[i];
                if (c == '"') { inQuotes = !inQuotes; i++; continue; }
                if (c == '\\' && i + 1 < n) { val.Append(subject[i + 1]); i += 2; continue; }
                if (c == ',' && !inQuotes) { i++; break; }
                val.Append(c);
                i++;
            }
            string cleanVal = val.ToString().Trim();
            if (inQuotes || string.IsNullOrEmpty(key) || key.Contains(',') || string.IsNullOrEmpty(cleanVal)
                || (map.ContainsKey(key) && (key.Equals("CN", StringComparison.OrdinalIgnoreCase)
                    || key.Equals("O", StringComparison.OrdinalIgnoreCase))))
            {
                map.Clear();
                return map;
            }
            map[key] = cleanVal;
        }
        return map;
    }

    public static bool IsTrustedAuthenticodeSignature(
        string? status,
        string? signerSubject,
        string? expectedPublisher = null)
    {
        if (!IsTrustedAuthenticodeStatus(status)) return false;
        var rdns = ParseDistinguishedName(signerSubject);
        if (rdns.Count == 0) return false;

        rdns.TryGetValue("CN", out string? cn);
        if (string.IsNullOrWhiteSpace(cn)) return false;

        if (!string.IsNullOrWhiteSpace(expectedPublisher))
        {
            string expected = expectedPublisher.Trim();
            return string.Equals(cn, expected, StringComparison.OrdinalIgnoreCase);
        }

        return AllowedPublisherRdnValues.Contains(cn);
    }

    /// <summary>
    /// Extracts a stable per-profile dock key from Chromium/Brave shortcut arguments
    /// (e.g. --profile-directory="Profile 2" -> "brave:profile2") so multiple browser
    /// profiles remain distinct pins with their own icons.
    /// </summary>
    public static string BuildProfileAwareDockKey(string baseExeKey, string? shortcutArguments, string? shortcutTitle, string? shortcutAumid = null)
    {
        string cleanBase = DockProfileMatcher.NormalizeBrowserExe(baseExeKey);
        if (!DockProfileMatcher.IsChromiumBrowserExe(cleanBase)) return cleanBase;

        var appId = DockProfileMatcher.ExtractWebAppId(shortcutArguments, shortcutAumid);
        if (!string.IsNullOrEmpty(appId))
        {
            var profile = DockProfileMatcher.ExtractProfileDirectory(shortcutArguments)
                ?? DockProfileMatcher.ExtractProfileFromAumid(shortcutAumid) ?? "Default";
            return $"{cleanBase}:{DockProfileMatcher.NormalizeProfileToken(profile)}:app:{appId}";
        }

        string args = shortcutArguments ?? string.Empty;
        var match = Regex.Match(args, @"--profile-directory=(?:""([^""]+)""|(\S+))", RegexOptions.IgnoreCase);
        if (match.Success)
        {
            string rawProf = !string.IsNullOrEmpty(match.Groups[1].Value) ? match.Groups[1].Value : match.Groups[2].Value;
            string slug = new string(rawProf.ToLowerInvariant().Where(char.IsLetterOrDigit).ToArray());
            if (!string.IsNullOrEmpty(slug))
            {
                return $"{cleanBase}:{slug}";
            }
        }

        if (!string.IsNullOrWhiteSpace(shortcutTitle))
        {
            string trimmedTitle = shortcutTitle.Trim();
            if (!trimmedTitle.Equals("Brave", StringComparison.OrdinalIgnoreCase)
                && !trimmedTitle.Equals("Google Chrome", StringComparison.OrdinalIgnoreCase)
                && !trimmedTitle.Equals("Microsoft Edge", StringComparison.OrdinalIgnoreCase))
            {
                string titleSlug = new string(trimmedTitle.ToLowerInvariant().Where(char.IsLetterOrDigit).ToArray());
                if (!string.IsNullOrEmpty(titleSlug))
                {
                    return $"{cleanBase}:{titleSlug}";
                }
            }
        }

        return cleanBase;
    }

    /// <summary>
    /// Tracks resumable BlueBubbles pagination across multiple sync cycles when a backlog
    /// exceeds the per-sync page cap (e.g. >250 messages), ensuring older messages are
    /// recovered on subsequent cycles rather than skipped due to premature seen-GUID hits.
    /// </summary>
    public sealed class ResumableBacklogState
    {
        public long PendingBeforeTimestampMs { get; private set; }
        public long PendingHighWaterTimestampMs { get; private set; }
        public bool HasPendingBacklog => PendingBeforeTimestampMs > 0;

        public void MarkTruncated(long oldestFetchedTimestampMs, long newestFetchedTimestampMs)
        {
            if (oldestFetchedTimestampMs > 0)
            {
                PendingBeforeTimestampMs = oldestFetchedTimestampMs;
            }
            if (newestFetchedTimestampMs > PendingHighWaterTimestampMs)
            {
                PendingHighWaterTimestampMs = newestFetchedTimestampMs;
            }
        }

        public long CompleteAndTakeHighWater(long currentNewestMs)
        {
            long best = Math.Max(currentNewestMs, PendingHighWaterTimestampMs);
            PendingBeforeTimestampMs = 0;
            PendingHighWaterTimestampMs = 0;
            return best;
        }

        public void Reset()
        {
            PendingBeforeTimestampMs = 0;
            PendingHighWaterTimestampMs = 0;
        }
    }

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
