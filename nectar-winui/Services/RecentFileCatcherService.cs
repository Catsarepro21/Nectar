using System.Runtime.InteropServices;
using System.Threading.Channels;

namespace Nectar.WinUI.Services;

public enum CaughtFileKind
{
    Download,
    Screenshot
}

public sealed record CaughtFileEvent(
    string FullPath,
    string FileName,
    CaughtFileKind Kind,
    DateTimeOffset CaughtAtUtc);

/// <summary>
/// Pure classification, temp-file filtering, and screenshot detection engine for the
/// Instant Download &amp; Screenshot Catcher + Quick-Delete Screenshot workflow.
/// </summary>
public static class RecentFileCatcherEngine
{
    private static readonly HashSet<string> PartialTempExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".crdownload", ".part", ".tmp", ".temp", ".opdownload", ".download",
        ".partial", ".filepart", ".!ut", ".aria2", ".ini"
    };

    private static readonly HashSet<string> ImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".webp", ".bmp", ".gif", ".avif"
    };

    public static bool IsIgnoredTempFile(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return true;
        string name = Path.GetFileName(path);
        if (string.IsNullOrWhiteSpace(name)) return true;
        if (name.StartsWith("~$", StringComparison.Ordinal) || name.StartsWith(".", StringComparison.Ordinal))
            return true;
        if (name.Equals("desktop.ini", StringComparison.OrdinalIgnoreCase)
            || name.Equals("thumbs.db", StringComparison.OrdinalIgnoreCase))
            return true;

        string ext = Path.GetExtension(name);
        return !string.IsNullOrEmpty(ext) && PartialTempExtensions.Contains(ext);
    }

    public static bool IsScreenshotPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        string ext = Path.GetExtension(path);
        if (string.IsNullOrEmpty(ext) || !ImageExtensions.Contains(ext)) return false;

        string normalized = path.Replace('/', '\\');
        string fileName = Path.GetFileName(normalized);
        return normalized.Contains("\\Screenshots\\", StringComparison.OrdinalIgnoreCase)
            || normalized.Contains("\\NectarDrop\\", StringComparison.OrdinalIgnoreCase)
            || fileName.StartsWith("Screenshot", StringComparison.OrdinalIgnoreCase)
            || fileName.StartsWith("snip_", StringComparison.OrdinalIgnoreCase)
            || fileName.StartsWith("redacted_", StringComparison.OrdinalIgnoreCase);
    }
}

/// <summary>
/// Watches Downloads and Pictures\Screenshots using 64 KB FileSystemWatchers + bounded Channel
/// readiness probing (FileShare.None), and supports safe Recycle Bin Quick-Delete for used screenshots.
/// </summary>
public sealed class RecentFileCatcherService : IDisposable
{
    private static readonly Guid FolderIdDownloads = new("374DE290-123F-4565-9164-39C4925E467B");
    private static readonly Guid FolderIdScreenshots = new("B7BEDE81-DF94-4682-A7D8-57A52620B86F");

    [DllImport("shell32.dll")]
    private static extern int SHGetKnownFolderPath(
        [MarshalAs(UnmanagedType.LPStruct)] Guid rfid,
        uint dwFlags,
        IntPtr hToken,
        out IntPtr ppszPath);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct SHFILEOPSTRUCT
    {
        public IntPtr hwnd;
        public uint wFunc;
        public string pFrom;
        public string? pTo;
        public ushort fFlags;
        [MarshalAs(UnmanagedType.Bool)]
        public bool fAnyOperationsAborted;
        public IntPtr hNameMappings;
        public string? lpszProgressTitle;
    }

    private const uint FO_DELETE = 0x0003;
    private const ushort FOF_SILENT = 0x0004;
    private const ushort FOF_NOCONFIRMATION = 0x0010;
    private const ushort FOF_ALLOWUNDO = 0x0040;
    private const ushort FOF_FILESONLY = 0x0080;
    private const ushort FOF_NOERRORUI = 0x0400;
    private const ushort FOF_NORECURSION = 0x1000;

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHFileOperation(ref SHFILEOPSTRUCT FileOp);

    private readonly object _sync = new();
    private readonly List<FileSystemWatcher> _watchers = [];
    private readonly Dictionary<string, DateTimeOffset> _recentDedup = new(StringComparer.OrdinalIgnoreCase);
    private readonly Channel<(string Path, CaughtFileKind Kind)> _queue =
        Channel.CreateBounded<(string, CaughtFileKind)>(new BoundedChannelOptions(64)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
            SingleWriter = false
        });

    private CancellationTokenSource? _cts;
    private Task? _workerTask;
    private volatile bool _enabled = true;
    private volatile bool _autoDeleteUsedScreenshots;
    private volatile bool _disposed;
    private string? _lastCaughtScreenshotPath;
    private DateTimeOffset? _lastFileScreenshotCaughtUtc;
    private readonly List<CaughtFileEvent> _recentCaughtFiles = [];

    public bool IsEnabled
    {
        get => _enabled;
        set => _enabled = value;
    }
    public bool AutoDeleteUsedScreenshots
    {
        get => _autoDeleteUsedScreenshots;
        set => _autoDeleteUsedScreenshots = value;
    }

    public string? LastCaughtScreenshotPath
    {
        get { lock (_sync) return _lastCaughtScreenshotPath; }
    }

    public DateTimeOffset? LastFileScreenshotCaughtUtc
    {
        get { lock (_sync) return _lastFileScreenshotCaughtUtc; }
    }

    public IReadOnlyList<CaughtFileEvent> RecentCaughtFiles
    {
        get { lock (_sync) return [.. _recentCaughtFiles]; }
    }

    public event Action<CaughtFileEvent>? FileCaught;

    public void Start()
    {
        lock (_sync)
        {
            if (_disposed || _cts is not null) return;
            _cts = new CancellationTokenSource();
            AddWatcher(ResolveDownloadsFolder(), CaughtFileKind.Download);
            foreach (string shotDir in ResolveScreenshotFolders())
            {
                AddWatcher(shotDir, CaughtFileKind.Screenshot);
            }
            _workerTask = Task.Run(() => ProcessQueueAsync(_cts.Token));
        }
    }

    public bool ToggleEnabled()
    {
        _enabled = !_enabled;
        return _enabled;
    }

    public bool ToggleAutoDeleteUsedScreenshots()
    {
        _autoDeleteUsedScreenshots = !_autoDeleteUsedScreenshots;
        return _autoDeleteUsedScreenshots;
    }

    public void TrackScreenshot(string fullPath)
    {
        if (string.IsNullOrWhiteSpace(fullPath)) return;
        lock (_sync)
        {
            _lastCaughtScreenshotPath = fullPath;
        }
    }

    public bool EmitClipboardScreenshot(string fullPath)
    {
        if (_disposed || !_enabled || string.IsNullOrWhiteSpace(fullPath) || !File.Exists(fullPath))
            return false;

        var now = DateTimeOffset.UtcNow;
        lock (_sync)
        {
            if (!ShellIntuitionEngine.ShouldMaterializeClipboardBitmap(_lastFileScreenshotCaughtUtc, now))
                return false;
            _lastCaughtScreenshotPath = fullPath;
        }

        var evt = new CaughtFileEvent(fullPath, Path.GetFileName(fullPath), CaughtFileKind.Screenshot, now);
        RecordRecentCaughtFile(evt);
        FileCaught?.Invoke(evt);
        return true;
    }

    private void RecordRecentCaughtFile(CaughtFileEvent evt)
    {
        lock (_sync)
        {
            _recentCaughtFiles.RemoveAll(x => string.Equals(x.FullPath, evt.FullPath, StringComparison.OrdinalIgnoreCase));
            _recentCaughtFiles.Insert(0, evt);
            if (_recentCaughtFiles.Count > 16)
            {
                _recentCaughtFiles.RemoveRange(16, _recentCaughtFiles.Count - 16);
            }
        }
    }

    public static void PruneOldTempSnips(string dropDir, int maxFiles = 24)
    {
        try
        {
            if (!Directory.Exists(dropDir)) return;
            var snips = new DirectoryInfo(dropDir)
                .EnumerateFiles("snip_*.png")
                .OrderByDescending(f => f.LastWriteTimeUtc)
                .Skip(Math.Max(1, maxFiles))
                .ToList();
            foreach (var old in snips)
            {
                try { old.Delete(); } catch { }
            }
        }
        catch { }
    }

    /// <summary>
    /// Moves a used screenshot safely to the Windows Recycle Bin (with fallback to direct delete
    /// only for temporary NectarDrop snips if Recycle Bin fails).
    /// </summary>
    public bool QuickDeleteScreenshot(string? fullPath, out string message)
    {
        string? rawTarget = string.IsNullOrWhiteSpace(fullPath) ? LastCaughtScreenshotPath : fullPath;
        if (string.IsNullOrWhiteSpace(rawTarget) || rawTarget.Contains('\0'))
        {
            message = "No recent screenshot to delete";
            return false;
        }

        string target;
        try { target = Path.GetFullPath(rawTarget); }
        catch { message = "Invalid screenshot path"; return false; }

        string tempNectarPrefix = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "NectarDrop"))
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
        bool inTempDrop = target.StartsWith(tempNectarPrefix, StringComparison.OrdinalIgnoreCase);
        bool inShots = ResolveScreenshotFolders().Any(dir =>
        {
            try
            {
                string prefix = Path.GetFullPath(dir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
                return target.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
            }
            catch { return false; }
        });
        if ((!inTempDrop && !inShots) || !RecentFileCatcherEngine.IsScreenshotPath(target))
        {
            message = "Refused to delete non-screenshot path";
            return false;
        }

        if (!File.Exists(target))
        {
            ClearLastScreenshotIfMatch(target);
            message = "Screenshot already removed";
            return false;
        }

        try
        {
            var attrs = File.GetAttributes(target);
            if ((attrs & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0)
            {
                message = "Refused to delete symlink or directory";
                return false;
            }
        }
        catch
        {
            message = "Could not inspect screenshot attributes";
            return false;
        }

        try
        {
            var op = new SHFILEOPSTRUCT
            {
                wFunc = FO_DELETE,
                pFrom = target + "\0\0",
                fFlags = (ushort)(FOF_ALLOWUNDO | FOF_NOCONFIRMATION | FOF_SILENT | FOF_NOERRORUI | FOF_FILESONLY | FOF_NORECURSION)
            };
            int result = SHFileOperation(ref op);
            if (result == 0 && !op.fAnyOperationsAborted)
            {
                ClearLastScreenshotIfMatch(target);
                message = $"Moved {Path.GetFileName(target)} to Recycle Bin";
                return true;
            }
        }
        catch { }

        // Safe fallback only for ephemeral temp snips created by Nectar itself
        if (inTempDrop)
        {
            try
            {
                File.Delete(target);
                ClearLastScreenshotIfMatch(target);
                message = $"Deleted temp snip {Path.GetFileName(target)}";
                return true;
            }
            catch (Exception ex)
            {
                message = $"Could not delete snip: {ex.Message}";
                return false;
            }
        }

        message = $"Could not recycle {Path.GetFileName(target)}";
        return false;
    }

    private void ClearLastScreenshotIfMatch(string path)
    {
        lock (_sync)
        {
            if (string.Equals(_lastCaughtScreenshotPath, path, StringComparison.OrdinalIgnoreCase))
            {
                _lastCaughtScreenshotPath = null;
            }
        }
    }

    private void AddWatcher(string? directory, CaughtFileKind kind)
    {
        if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory)) return;
        FileSystemWatcher? watcher = null;
        try
        {
            watcher = new FileSystemWatcher(directory)
            {
                IncludeSubdirectories = false,
                InternalBufferSize = 64 * 1024,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size,
                EnableRaisingEvents = true
            };
            watcher.Created += (_, e) => EnqueueCandidate(e.FullPath, kind);
            watcher.Renamed += (_, e) => EnqueueCandidate(e.FullPath, kind);
            _watchers.Add(watcher);
            watcher = null;
        }
        catch { }
        finally
        {
            watcher?.Dispose();
        }
    }

    private void EnqueueCandidate(string fullPath, CaughtFileKind kind)
    {
        if (_disposed || !_enabled) return;
        if (RecentFileCatcherEngine.IsIgnoredTempFile(fullPath)) return;
        _queue.Writer.TryWrite((fullPath, kind));
    }

    private async Task ProcessQueueAsync(CancellationToken ct)
    {
        try
        {
            await foreach (var (path, kind) in _queue.Reader.ReadAllAsync(ct))
            {
                if (!_enabled || RecentFileCatcherEngine.IsIgnoredTempFile(path)) continue;
                if (!await WaitForFileReadyAsync(path, ct)) continue;

                var now = DateTimeOffset.UtcNow;
                bool duplicate = false;
                lock (_sync)
                {
                    if (_recentDedup.TryGetValue(path, out var last) && (now - last).TotalSeconds < 4.0)
                    {
                        duplicate = true;
                    }
                    else
                    {
                        _recentDedup[path] = now;
                        if (_recentDedup.Count > 64)
                        {
                            var cutoff = now.AddSeconds(-30);
                            foreach (var k in _recentDedup.Where(kv => kv.Value < cutoff).Select(kv => kv.Key).ToList())
                                _recentDedup.Remove(k);
                        }
                    }
                }
                if (duplicate) continue;

                var effectiveKind = RecentFileCatcherEngine.IsScreenshotPath(path) ? CaughtFileKind.Screenshot : kind;
                if (effectiveKind == CaughtFileKind.Screenshot)
                {
                    lock (_sync)
                    {
                        _lastCaughtScreenshotPath = path;
                        _lastFileScreenshotCaughtUtc = now;
                    }
                }

                var evt = new CaughtFileEvent(path, Path.GetFileName(path), effectiveKind, now);
                RecordRecentCaughtFile(evt);
                FileCaught?.Invoke(evt);
            }
        }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) { }
    }

    private static async Task<bool> WaitForFileReadyAsync(string path, CancellationToken ct)
    {
        int[] delaysMs = [120, 220, 380, 600, 900, 1200];
        foreach (int delay in delaysMs)
        {
            ct.ThrowIfCancellationRequested();
            await Task.Delay(delay, ct);
            if (!File.Exists(path)) return false;

            try
            {
                var info = new FileInfo(path);
                if (info.Length <= 0) continue;
                using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None);
                return true;
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { return false; }
        }
        return false;
    }

    private static string? ResolveDownloadsFolder()
    {
        IntPtr ptr = IntPtr.Zero;
        try
        {
            if (SHGetKnownFolderPath(FolderIdDownloads, 0, IntPtr.Zero, out ptr) == 0 && ptr != IntPtr.Zero)
            {
                return Marshal.PtrToStringUni(ptr);
            }
        }
        catch { }
        finally
        {
            if (ptr != IntPtr.Zero) Marshal.FreeCoTaskMem(ptr);
        }

        string fallback = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
        return Directory.Exists(fallback) ? fallback : null;
    }

    public static IReadOnlyList<string> ResolveScreenshotFolders()
    {
        var candidates = new List<string?>();

        // 1. Known Folder: FOLDERID_Screenshots ({B7BEDE81-DF94-4682-A7D8-57A52620B86F})
        IntPtr ptr = IntPtr.Zero;
        try
        {
            if (OperatingSystem.IsWindows()
                && SHGetKnownFolderPath(FolderIdScreenshots, 0, IntPtr.Zero, out ptr) == 0
                && ptr != IntPtr.Zero)
            {
                candidates.Add(Marshal.PtrToStringUni(ptr));
            }
        }
        catch { }
        finally
        {
            if (ptr != IntPtr.Zero) Marshal.FreeCoTaskMem(ptr);
        }

        // 2. MyPictures\Screenshots
        string myPics = Environment.GetFolderPath(Environment.SpecialFolder.MyPictures);
        if (!string.IsNullOrWhiteSpace(myPics))
        {
            candidates.Add(Path.Combine(myPics, "Screenshots"));
        }

        // 3. %USERPROFILE%\Pictures\Screenshots
        string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrWhiteSpace(userProfile))
        {
            candidates.Add(Path.Combine(userProfile, "Pictures", "Screenshots"));
            candidates.Add(Path.Combine(userProfile, "OneDrive", "Pictures", "Screenshots"));
        }

        // 4. OneDrive environment-configured Pictures\Screenshots
        foreach (string envName in new[] { "OneDrive", "OneDriveConsumer", "OneDriveCommercial" })
        {
            string? od = Environment.GetEnvironmentVariable(envName);
            if (!string.IsNullOrWhiteSpace(od))
            {
                candidates.Add(Path.Combine(od, "Pictures", "Screenshots"));
            }
        }

        return ShellIntuitionEngine.DeduplicateFolderPaths(candidates)
            .Where(Directory.Exists)
            .ToList();
    }

    private static string? ResolveScreenshotsFolder() =>
        ResolveScreenshotFolders().FirstOrDefault();

    public void Dispose()
    {
        CancellationTokenSource? ctsToDispose;
        Task? worker;
        lock (_sync)
        {
            if (_disposed) return;
            _disposed = true;
            foreach (var w in _watchers)
            {
                try { w.EnableRaisingEvents = false; w.Dispose(); } catch { }
            }
            _watchers.Clear();
            ctsToDispose = _cts;
            _cts = null;
            worker = _workerTask;
            _workerTask = null;
        }
        _queue.Writer.TryComplete();
        try { ctsToDispose?.Cancel(); } catch { }
        if (worker is not null)
        {
            _ = worker.ContinueWith(_ => { try { ctsToDispose?.Dispose(); } catch { } }, TaskScheduler.Default);
        }
        else
        {
            try { ctsToDispose?.Dispose(); } catch { }
        }
    }
}
