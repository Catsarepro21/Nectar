using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Text;
using Microsoft.UI.Xaml.Media.Imaging;
using Nectar.WinUI.Interop;

namespace Nectar.WinUI.Services;

public sealed record DockItem(
    string Key,
    string Title,
    IntPtr Hwnd,
    string? LaunchTarget,
    string FallbackGlyph,
    bool IsPinned,
    bool IsRunning,
    bool IsFocused,
    string? ExecutablePath);

public enum DockVisibilityMode
{
    SmartAutoHide = 0,
    AlwaysAutoHide = 1,
    AlwaysVisible = 2
}

public sealed record AltTabEntry(IntPtr Hwnd, string Title, string? ExecutablePath, WriteableBitmap? Icon);

public sealed class DockService : IDisposable
{
    private sealed record PinnedAppEntry(string Key, string Title, string ExeName, string LaunchTarget, string? IconPath, string Glyph);

    private readonly List<PinnedAppEntry> _pinnedApps = [];

    private static readonly HashSet<string> ExcludedClasses = new(StringComparer.OrdinalIgnoreCase)
    {
        "Progman", "WorkerW", "Shell_TrayWnd", "Shell_SecondaryTrayWnd",
        "Windows.UI.Core.CoreWindow", "ForegroundStaging",
        "ApplicationManager_DesktopShellWindow", "MultitaskingViewFrame",
    };

    private readonly uint _selfPid = (uint)Environment.ProcessId;
    private readonly Dictionary<string, WriteableBitmap?> _iconCache = new(StringComparer.OrdinalIgnoreCase);

    private Win32InteropHelper.WinEventDelegate? _winEventProc;
    private GCHandle _winEventPin;
    private IntPtr _fgEventHook = IntPtr.Zero;
    private IntPtr _objEventHook = IntPtr.Zero;
    public event EventHandler? WindowsChanged;

    public DockService()
    {
        InitializePinnedApps();
        InstallWinEventHooks();
    }

    private void InstallWinEventHooks()
    {
        try
        {
            _winEventProc = OnWinEvent;
            _winEventPin = GCHandle.Alloc(_winEventProc);
            uint flags = Win32InteropHelper.WINEVENT_OUTOFCONTEXT | Win32InteropHelper.WINEVENT_SKIPOWNPROCESS;
            _fgEventHook = Win32InteropHelper.SetWinEventHook(
                Win32InteropHelper.EVENT_SYSTEM_FOREGROUND,
                Win32InteropHelper.EVENT_SYSTEM_FOREGROUND,
                IntPtr.Zero, _winEventProc, 0, 0, flags);
            _objEventHook = Win32InteropHelper.SetWinEventHook(
                Win32InteropHelper.EVENT_OBJECT_CREATE,
                Win32InteropHelper.EVENT_OBJECT_NAMECHANGE,
                IntPtr.Zero, _winEventProc, 0, 0, flags);
            if (_fgEventHook == IntPtr.Zero && _objEventHook == IntPtr.Zero && _winEventPin.IsAllocated)
            {
                _winEventPin.Free();
                _winEventProc = null;
            }
        }
        catch (Exception ex)
        {
            if (_fgEventHook == IntPtr.Zero && _objEventHook == IntPtr.Zero && _winEventPin.IsAllocated)
            {
                _winEventPin.Free();
                _winEventProc = null;
            }
            Win32InteropHelper.Log($"DockService.InstallWinEventHooks warning: {ex.Message}");
        }
    }

    private void OnWinEvent(IntPtr hWinEventHook, uint eventType, IntPtr hwnd, int idObject, int idChild, uint dwEventThread, uint dwmsEventTime)
    {
        // Only react to top-level window events (OBJID_WINDOW = 0)
        if (idObject != 0 || idChild != 0 || hwnd == IntPtr.Zero) return;
        if (eventType == Win32InteropHelper.EVENT_SYSTEM_FOREGROUND)
        {
            App.GamingMode.OnForegroundWindowChanged(hwnd);
        }
        if (eventType == Win32InteropHelper.EVENT_SYSTEM_FOREGROUND ||
            eventType == Win32InteropHelper.EVENT_OBJECT_CREATE ||
            eventType == Win32InteropHelper.EVENT_OBJECT_DESTROY ||
            eventType == Win32InteropHelper.EVENT_OBJECT_SHOW ||
            eventType == Win32InteropHelper.EVENT_OBJECT_HIDE ||
            eventType == Win32InteropHelper.EVENT_OBJECT_NAMECHANGE)
        {
            WindowsChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    public void Dispose()
    {
        if (_fgEventHook != IntPtr.Zero)
        {
            _ = Win32InteropHelper.UnhookWinEvent(_fgEventHook);
            _fgEventHook = IntPtr.Zero;
        }
        if (_objEventHook != IntPtr.Zero)
        {
            _ = Win32InteropHelper.UnhookWinEvent(_objEventHook);
            _objEventHook = IntPtr.Zero;
        }
        if (_winEventPin.IsAllocated)
        {
            _winEventPin.Free();
        }
        _winEventProc = null;
    }

    private void InitializePinnedApps()
    {
        // 1. Discover real Windows pinned taskbar shortcuts (.lnk) first
        try
        {
            string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            string taskBarDir = Path.Combine(appData, "Microsoft", "Internet Explorer", "Quick Launch", "User Pinned", "TaskBar");
            if (Directory.Exists(taskBarDir))
            {
                foreach (string lnk in Directory.GetFiles(taskBarDir, "*.lnk").OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
                {
                    string title = Path.GetFileNameWithoutExtension(lnk);
                    var (resolvedTarget, shortcutArgs, customIconPath) = TryResolveShortcutMetadata(lnk);
                    string exeGuess = NormalizeExeKey(resolvedTarget, title);
                    string pinKey = ReliabilityHelpers.BuildProfileAwareDockKey(exeGuess, shortcutArgs, title);
                    string? iconSource = !string.IsNullOrWhiteSpace(customIconPath) && File.Exists(customIconPath)
                        ? customIconPath
                        : (resolvedTarget ?? lnk);

                    if (!_pinnedApps.Any(p => string.Equals(p.Key, pinKey, StringComparison.OrdinalIgnoreCase)))
                    {
                        _pinnedApps.Add(new PinnedAppEntry(pinKey, title, exeGuess, lnk, iconSource, "\uE737"));
                    }
                    if (_pinnedApps.Count >= 12) break;
                }
            }
        }
        catch (Exception ex)
        {
            Win32InteropHelper.Log($"DockService taskbar pin scan warning: {ex.Message}");
        }

        // 2. Ensure core defaults exist with real resolved binary paths for SHGetFileInfoW/ExtractIconExW
        (string Key, string Title, string ExeName, string BinaryName, string Glyph)[] defaults =
        [
            ("explorer", "File Explorer", "explorer", "explorer.exe", "\uE8B7"),
            ("msedge", "Microsoft Edge", "msedge", "msedge.exe", "\uE774"),
            ("windowsterminal", "Terminal", "windowsterminal", "wt.exe", "\uE756"),
            ("notepad", "Notepad", "notepad", "notepad.exe", "\uE70B"),
        ];

        foreach (var d in defaults)
        {
            if (_pinnedApps.Any(p => string.Equals(p.ExeName, d.ExeName, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            string? resolved = ResolveBinaryPath(d.BinaryName);
            _pinnedApps.Add(new PinnedAppEntry(
                d.Key,
                d.Title,
                d.ExeName,
                resolved ?? d.BinaryName,
                resolved,
                d.Glyph));
        }

        ApplyPinnedOrder(App.Settings.LoadPinnedDockOrder());
    }

    private static string NormalizeExeKey(string? targetPath, string title)
    {
        if (!string.IsNullOrWhiteSpace(targetPath))
        {
            string stem = Path.GetFileNameWithoutExtension(targetPath).Trim().ToLowerInvariant();
            if (!string.IsNullOrEmpty(stem) && stem is not ("explorer_proxy" or "update"))
            {
                return stem switch
                {
                    "wt" => "windowsterminal",
                    _ => stem
                };
            }
        }

        if (title.Contains("Brave", StringComparison.OrdinalIgnoreCase)) return "brave";
        if (title.Contains("Chrome", StringComparison.OrdinalIgnoreCase)) return "chrome";
        if (title.Contains("Edge", StringComparison.OrdinalIgnoreCase)) return "msedge";
        if (title.Contains("Firefox", StringComparison.OrdinalIgnoreCase)) return "firefox";
        if (title.Contains("Explorer", StringComparison.OrdinalIgnoreCase)) return "explorer";
        if (title.Contains("Terminal", StringComparison.OrdinalIgnoreCase)) return "windowsterminal";
        if (title.Contains("Visual Studio Code", StringComparison.OrdinalIgnoreCase) || string.Equals(title.Trim(), "Code", StringComparison.OrdinalIgnoreCase)) return "code";
        if (title.Contains("Discord", StringComparison.OrdinalIgnoreCase)) return "discord";
        if (title.Contains("Spotify", StringComparison.OrdinalIgnoreCase)) return "spotify";

        string cleaned = new string(title.ToLowerInvariant().Where(char.IsLetterOrDigit).ToArray());
        return string.IsNullOrEmpty(cleaned) ? title.ToLowerInvariant().Replace(" ", "") : cleaned;
    }

    private static (string? TargetPath, string? Arguments, string? IconPath) TryResolveShortcutMetadata(string lnkPath)
    {
        try
        {
            var shellLinkType = Type.GetTypeFromCLSID(new Guid("00021401-0000-0000-C000-000000000046"));
            if (shellLinkType is null) return (null, null, null);
            object? obj = Activator.CreateInstance(shellLinkType);
            if (obj is null) return (null, null, null);
            try
            {
                if (obj is IPersistFile pf && obj is IShellLinkW sl)
                {
                    if (pf.Load(lnkPath, 0) == 0)
                    {
                        string? target = null;
                        string? args = null;
                        string? icon = null;

                        var sb = new StringBuilder(520);
                        if (sl.GetPath(sb, sb.Capacity, IntPtr.Zero, 0) == 0)
                        {
                            string p = sb.ToString().Trim();
                            if (!string.IsNullOrWhiteSpace(p) && File.Exists(p)) target = p;
                        }

                        var argSb = new StringBuilder(1024);
                        if (sl.GetArguments(argSb, argSb.Capacity) == 0)
                        {
                            string a = argSb.ToString().Trim();
                            if (!string.IsNullOrWhiteSpace(a)) args = a;
                        }

                        var iconSb = new StringBuilder(520);
                        if (sl.GetIconLocation(iconSb, iconSb.Capacity, out _) == 0)
                        {
                            string ic = Environment.ExpandEnvironmentVariables(iconSb.ToString().Trim());
                            if (!string.IsNullOrWhiteSpace(ic) && File.Exists(ic)) icon = ic;
                        }

                        return (target, args, icon);
                    }
                }
            }
            finally
            {
                Marshal.ReleaseComObject(obj);
            }
        }
        catch { }
        return (null, null, null);
    }

    [ComImport, Guid("000214F9-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellLinkW
    {
        [PreserveSig] int GetPath([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszFile, int cchMaxPath, IntPtr pfd, uint fFlags);
        [PreserveSig] int GetIDList(out IntPtr ppidl);
        [PreserveSig] int SetIDList(IntPtr pidl);
        [PreserveSig] int GetDescription([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszName, int cchMaxName);
        [PreserveSig] int SetDescription([MarshalAs(UnmanagedType.LPWStr)] string pszName);
        [PreserveSig] int GetWorkingDirectory([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszDir, int cchMaxPath);
        [PreserveSig] int SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string pszDir);
        [PreserveSig] int GetArguments([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszArgs, int cchMaxPath);
        [PreserveSig] int SetArguments([MarshalAs(UnmanagedType.LPWStr)] string pszArgs);
        [PreserveSig] int GetHotkey(out short pwHotkey);
        [PreserveSig] int SetHotkey(short wHotkey);
        [PreserveSig] int GetShowCmd(out int piShowCmd);
        [PreserveSig] int SetShowCmd(int iShowCmd);
        [PreserveSig] int GetIconLocation([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszIconPath, int cchIconPath, out int piIcon);
    }

    [ComImport, Guid("0000010B-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPersistFile
    {
        [PreserveSig] int GetClassID(out Guid pClassID);
        [PreserveSig] int IsDirty();
        [PreserveSig] int Load([MarshalAs(UnmanagedType.LPWStr)] string pszFileName, uint dwMode);
    }

    private static string? ResolveBinaryPath(string binaryName)
    {
        string winDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        string sysDir = Environment.SystemDirectory;
        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string progFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        string progFilesX86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);

        string[] candidates = binaryName.ToLowerInvariant() switch
        {
            "explorer.exe" => [Path.Combine(winDir, "explorer.exe")],
            "notepad.exe" => [Path.Combine(sysDir, "notepad.exe"), Path.Combine(winDir, "notepad.exe")],
            "msedge.exe" =>
            [
                Path.Combine(progFilesX86, "Microsoft", "Edge", "Application", "msedge.exe"),
                Path.Combine(progFiles, "Microsoft", "Edge", "Application", "msedge.exe")
            ],
            "wt.exe" =>
            [
                Path.Combine(localAppData, "Microsoft", "WindowsApps", "wt.exe"),
                Path.Combine(sysDir, "cmd.exe")
            ],
            _ => [Path.Combine(sysDir, binaryName), Path.Combine(winDir, binaryName)]
        };

        foreach (string c in candidates)
        {
            if (!string.IsNullOrWhiteSpace(c) && File.Exists(c))
            {
                return c;
            }
        }

        string? pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (!string.IsNullOrWhiteSpace(pathEnv))
        {
            foreach (string dir in pathEnv.Split(';', StringSplitOptions.RemoveEmptyEntries))
            {
                try
                {
                    string full = Path.Combine(dir.Trim(), binaryName);
                    if (File.Exists(full)) return full;
                }
                catch { }
            }
        }

        return null;
    }


    private DockVisibilityMode _visibilityMode = DockVisibilityMode.SmartAutoHide;
    public event EventHandler<DockVisibilityMode>? VisibilityModeChanged;

    public DockVisibilityMode VisibilityMode
    {
        get => _visibilityMode;
        set
        {
            if (_visibilityMode == value) return;
            _visibilityMode = value;
            VisibilityModeChanged?.Invoke(this, _visibilityMode);
        }
    }

    public bool ShouldAutoHideDock(IntPtr selfDockHwnd, int dockTopPx, int dockLeftPx, int dockRightPx)
    {
        if (_visibilityMode == DockVisibilityMode.AlwaysVisible) return false;
        if (_visibilityMode == DockVisibilityMode.AlwaysAutoHide) return true;

        IntPtr fg = Win32InteropHelper.GetForegroundWindow();
        if (fg == IntPtr.Zero || fg == selfDockHwnd) return false;

        if (Win32InteropHelper.IsZoomed(fg)) return true;

        if (Win32InteropHelper.GetWindowRect(fg, out var r))
        {
            bool overlapsY = r.Bottom > dockTopPx && r.Top < dockTopPx + 120;
            bool overlapsX = r.Right > dockLeftPx && r.Left < dockRightPx;
            if (overlapsY && overlapsX) return true;
        }
        return false;
    }

    public IReadOnlyList<DockItem> GetPinnedFallbackSnapshot() =>
        _pinnedApps.Select(p => new DockItem(p.Key, p.Title, IntPtr.Zero, p.LaunchTarget, p.Glyph, true, false, false, p.IconPath)).ToList();

    public IReadOnlyList<DockItem> GetSnapshot()
    {
        IntPtr foreground = Win32InteropHelper.GetForegroundWindow();
        var runningWindows = EnumerateRunningWindows();

        var items = new List<DockItem>();
        var consumedHwnds = new HashSet<IntPtr>();

        foreach (var pin in _pinnedApps)
        {
            var matches = runningWindows.Where(w =>
                !consumedHwnds.Contains(w.Hwnd) && MatchesPinnedApp(pin, w.ExeKey, w.ExePath)).ToList();

            if (matches.Count > 0)
            {
                var primary = matches.FirstOrDefault(m => m.Hwnd == foreground);
                if (primary.Hwnd == IntPtr.Zero) primary = matches[0];
                foreach (var m in matches) consumedHwnds.Add(m.Hwnd);

                items.Add(new DockItem(pin.Key, primary.Title, primary.Hwnd, pin.LaunchTarget, pin.Glyph, true, true, primary.Hwnd == foreground, primary.ExePath ?? pin.IconPath));
            }
            else
            {
                items.Add(new DockItem(pin.Key, pin.Title, IntPtr.Zero, pin.LaunchTarget, pin.Glyph, true, false, false, pin.IconPath));
            }
        }

        int extraCount = 0;
        foreach (var win in runningWindows.OrderByDescending(w => w.Hwnd == foreground))
        {
            if (consumedHwnds.Contains(win.Hwnd)) continue;
            if (extraCount >= 8) break;
            extraCount++;
            items.Add(new DockItem($"{win.ExeKey}:{win.Hwnd.ToInt64()}", win.Title, win.Hwnd, win.ExePath, "\uE737", false, true, win.Hwnd == foreground, win.ExePath));
        }

        return items;
    }

    public IReadOnlyList<AltTabEntry> GetAltTabWindows()
    {
        var running = EnumerateRunningWindows();
        var result = new List<AltTabEntry>(running.Count);
        foreach (var w in running)
        {
            var dummy = new DockItem(w.ExeKey, w.Title, w.Hwnd, w.ExePath, "\uE737", false, true, false, w.ExePath);
            result.Add(new AltTabEntry(w.Hwnd, w.Title, w.ExePath, GetOrExtractIcon(dummy)));
        }
        return result;
    }

    public void PinItem(DockItem item)
    {
        if (item.IsPinned || string.IsNullOrWhiteSpace(item.ExecutablePath)) return;
        string exeKey = Path.GetFileNameWithoutExtension(item.ExecutablePath).ToLowerInvariant();
        if (_pinnedApps.Any(p => string.Equals(p.ExeName, exeKey, StringComparison.OrdinalIgnoreCase))) return;
        _pinnedApps.Add(new PinnedAppEntry(exeKey, item.Title, exeKey, item.ExecutablePath, item.ExecutablePath, "\uE737"));
        App.Settings.SavePinnedDockOrder(GetPinnedOrder());
    }

    private static bool MatchesPinnedApp(PinnedAppEntry pin, string winExeKey, string? winExePath)
    {
        if (string.Equals(winExeKey, pin.ExeName, StringComparison.OrdinalIgnoreCase)) return true;
        if (!string.IsNullOrWhiteSpace(winExePath) && !string.IsNullOrWhiteSpace(pin.IconPath))
        {
            try
            {
                if (string.Equals(Path.GetFullPath(winExePath), Path.GetFullPath(pin.IconPath), StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
            catch { }
        }
        return false;
    }

    public IReadOnlyList<string> GetPinnedOrder() => _pinnedApps.Select(p => p.Key).ToList();

    public void ApplyPinnedOrder(IReadOnlyList<string> savedOrder)
    {
        if (savedOrder is null || savedOrder.Count == 0 || _pinnedApps.Count <= 1) return;
        var rank = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < savedOrder.Count; i++)
        {
            rank.TryAdd(savedOrder[i], i);
        }
        var ordered = _pinnedApps
            .Select((p, idx) => (Entry: p, Rank: rank.TryGetValue(p.Key, out int r) ? r : int.MaxValue, Orig: idx))
            .OrderBy(x => x.Rank)
            .ThenBy(x => x.Orig)
            .Select(x => x.Entry)
            .ToList();
        _pinnedApps.Clear();
        _pinnedApps.AddRange(ordered);
    }

    public bool ReorderPinnedItem(string key, int targetIndex)
    {
        int oldIndex = _pinnedApps.FindIndex(p => string.Equals(p.Key, key, StringComparison.OrdinalIgnoreCase));
        if (oldIndex < 0) return false;
        int clamped = Math.Clamp(targetIndex, 0, _pinnedApps.Count - 1);
        if (oldIndex == clamped) return false;

        var entry = _pinnedApps[oldIndex];
        _pinnedApps.RemoveAt(oldIndex);
        _pinnedApps.Insert(clamped, entry);
        return true;
    }

    public void UnpinItem(DockItem item)
    {
        _pinnedApps.RemoveAll(p => string.Equals(p.Key, item.Key, StringComparison.OrdinalIgnoreCase));
        App.Settings.SavePinnedDockOrder(GetPinnedOrder());
    }

    public void LaunchNewWindow(DockItem item)
    {
        string? target = item.LaunchTarget ?? item.ExecutablePath;
        if (string.IsNullOrWhiteSpace(target)) return;
        try
        {
            Process.Start(new ProcessStartInfo { FileName = target, UseShellExecute = true });
        }
        catch { }
    }

    public void CloseWindow(DockItem item)
    {
        if (item.Hwnd != IntPtr.Zero)
        {
            _ = Win32InteropHelper.PostMessageW(item.Hwnd, Win32InteropHelper.WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
        }
    }

    public void ActivateOrLaunch(DockItem item)
    {
        if (item.Hwnd != IntPtr.Zero)
        {
            IntPtr fg = Win32InteropHelper.GetForegroundWindow();
            if (fg == item.Hwnd && !Win32InteropHelper.IsIconic(item.Hwnd))
            {
                _ = Win32InteropHelper.ShowWindow(item.Hwnd, Win32InteropHelper.SW_MINIMIZE);
                return;
            }
            FocusWindow(item.Hwnd);
            return;
        }
        LaunchNewWindow(item);
    }

    public static void FocusWindow(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return;

        if (Win32InteropHelper.IsIconic(hwnd))
        {
            _ = Win32InteropHelper.ShowWindow(hwnd, Win32InteropHelper.SW_RESTORE);
        }

        uint currentTid = Win32InteropHelper.GetCurrentThreadId();
        IntPtr fgHwnd = Win32InteropHelper.GetForegroundWindow();
        uint fgTid = fgHwnd != IntPtr.Zero ? Win32InteropHelper.GetWindowThreadProcessId(fgHwnd, out _) : 0;
        uint targetTid = Win32InteropHelper.GetWindowThreadProcessId(hwnd, out _);

        bool attachedFg = false;
        bool attachedTarget = false;
        try
        {
            if (fgTid != 0 && fgTid != currentTid)
            {
                attachedFg = Win32InteropHelper.AttachThreadInput(currentTid, fgTid, true);
            }
            if (targetTid != 0 && targetTid != currentTid && targetTid != fgTid)
            {
                attachedTarget = Win32InteropHelper.AttachThreadInput(currentTid, targetTid, true);
            }

            _ = Win32InteropHelper.AllowSetForegroundWindow(Win32InteropHelper.ASFW_ANY);
            _ = Win32InteropHelper.BringWindowToTop(hwnd);
            _ = Win32InteropHelper.SetForegroundWindow(hwnd);
        }
        finally
        {
            if (attachedTarget) _ = Win32InteropHelper.AttachThreadInput(currentTid, targetTid, false);
            if (attachedFg) _ = Win32InteropHelper.AttachThreadInput(currentTid, fgTid, false);
        }
    }

    public WriteableBitmap? GetOrExtractIcon(DockItem item)
    {
        string? pathForIcon = !string.IsNullOrWhiteSpace(item.ExecutablePath) ? item.ExecutablePath : item.LaunchTarget;
        string cacheKey = !string.IsNullOrWhiteSpace(pathForIcon) ? pathForIcon : item.Key;
        if (_iconCache.TryGetValue(cacheKey, out WriteableBitmap? cached)) return cached;

        IntPtr hIcon = IntPtr.Zero;
        bool shouldDestroy = false;

        if (item.Hwnd != IntPtr.Zero) hIcon = TryGetWindowIcon(item.Hwnd);
        if (hIcon == IntPtr.Zero && !string.IsNullOrWhiteSpace(pathForIcon))
        {
            hIcon = TryGetShellFileIcon(pathForIcon);
            shouldDestroy = hIcon != IntPtr.Zero;
        }

        WriteableBitmap? bitmap = null;
        if (hIcon != IntPtr.Zero)
        {
            try { bitmap = ConvertHIconToPremultipliedBitmap(hIcon); }
            catch { bitmap = null; }
            finally { if (shouldDestroy) _ = Win32InteropHelper.DestroyIcon(hIcon); }
        }

        if (bitmap is not null) _iconCache[cacheKey] = bitmap;
        return bitmap;
    }

    private List<(IntPtr Hwnd, string Title, string? ExePath, string ExeKey)> EnumerateRunningWindows()
    {
        var list = new List<(IntPtr, string, string?, string)>();
        Win32InteropHelper.EnumWindowsProc cb = (hwnd, _) =>
        {
            if (!IsTaskbarEligibleWindow(hwnd)) return true;
            int len = Win32InteropHelper.GetWindowTextLengthW(hwnd);
            if (len <= 0) return true;
            var titleSb = new StringBuilder(len + 1);
            _ = Win32InteropHelper.GetWindowTextW(hwnd, titleSb, titleSb.Capacity);
            string title = titleSb.ToString().Trim();
            if (string.IsNullOrWhiteSpace(title)) return true;

            Win32InteropHelper.GetWindowThreadProcessId(hwnd, out uint pid);
            string? exePath = Win32InteropHelper.TryGetProcessPath(pid);
            string exeKey = !string.IsNullOrWhiteSpace(exePath)
                ? Path.GetFileNameWithoutExtension(exePath).ToLowerInvariant()
                : $"hwnd:{hwnd.ToInt64()}";

            list.Add((hwnd, title, exePath, exeKey));
            return true;
        };
        Win32InteropHelper.EnumWindows(cb, IntPtr.Zero);
        GC.KeepAlive(cb);
        return list;
    }

    private bool IsTaskbarEligibleWindow(IntPtr hwnd)
    {
        if (!Win32InteropHelper.IsWindowVisible(hwnd)) return false;
        Win32InteropHelper.GetWindowThreadProcessId(hwnd, out uint pid);
        if (pid == _selfPid) return false;

        var classSb = new StringBuilder(128);
        _ = Win32InteropHelper.GetClassNameW(hwnd, classSb, classSb.Capacity);
        if (ExcludedClasses.Contains(classSb.ToString())) return false;

        long exStyle = Win32InteropHelper.GetWindowLongPtr(hwnd, Win32InteropHelper.GWL_EXSTYLE).ToInt64();
        bool isAppWindow = (exStyle & Win32InteropHelper.WS_EX_APPWINDOW) != 0;
        bool isToolWindow = (exStyle & Win32InteropHelper.WS_EX_TOOLWINDOW) != 0;
        if (isToolWindow && !isAppWindow) return false;

        IntPtr owner = Win32InteropHelper.GetWindow(hwnd, Win32InteropHelper.GW_OWNER);
        if (owner != IntPtr.Zero && !isAppWindow) return false;
        if (Win32InteropHelper.IsWindowCloaked(hwnd)) return false;
        return true;
    }

    private static IntPtr TryGetWindowIcon(IntPtr hwnd)
    {
        if (Win32InteropHelper.SendMessageTimeoutW(hwnd, Win32InteropHelper.WM_GETICON, (IntPtr)Win32InteropHelper.ICON_BIG, IntPtr.Zero, Win32InteropHelper.SMTO_ABORTIFHUNG, 100, out IntPtr icon) != IntPtr.Zero && icon != IntPtr.Zero)
            return icon;
        if (Win32InteropHelper.SendMessageTimeoutW(hwnd, Win32InteropHelper.WM_GETICON, (IntPtr)Win32InteropHelper.ICON_SMALL2, IntPtr.Zero, Win32InteropHelper.SMTO_ABORTIFHUNG, 100, out icon) != IntPtr.Zero && icon != IntPtr.Zero)
            return icon;
        icon = Win32InteropHelper.GetClassLongPtr(hwnd, Win32InteropHelper.GCLP_HICON);
        return icon != IntPtr.Zero ? icon : Win32InteropHelper.GetClassLongPtr(hwnd, Win32InteropHelper.GCLP_HICONSM);
    }

    public static bool TryExtractFileIconBgra(string filePath, out byte[]? bgra, out int width, out int height)
    {
        bgra = null;
        width = 0;
        height = 0;
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath)) return false;

        IntPtr hIcon = TryGetShellFileIcon(filePath);
        if (hIcon == IntPtr.Zero) return false;

        try
        {
            if (!Win32InteropHelper.GetIconInfo(hIcon, out var iconInfo)) return false;
            try
            {
                IntPtr hBmp = iconInfo.hbmColor != IntPtr.Zero ? iconInfo.hbmColor : iconInfo.hbmMask;
                if (hBmp == IntPtr.Zero) return false;

                if (Win32InteropHelper.GetObjectW(hBmp, Marshal.SizeOf<Win32InteropHelper.BITMAP>(), out var bmp) == 0)
                    return false;

                int w = Math.Max(1, bmp.bmWidth);
                int h = Math.Max(1, iconInfo.hbmColor != IntPtr.Zero ? bmp.bmHeight : bmp.bmHeight / 2);
                if (w > 256 || h > 256) return false;

                var bmi = new Win32InteropHelper.BITMAPINFOHEADER
                {
                    biSize = (uint)Marshal.SizeOf<Win32InteropHelper.BITMAPINFOHEADER>(),
                    biWidth = w,
                    biHeight = -h,
                    biPlanes = 1,
                    biBitCount = 32,
                    biCompression = 0
                };

                byte[] pixels = new byte[w * h * 4];
                IntPtr hdc = Win32InteropHelper.CreateCompatibleDC(IntPtr.Zero);
                if (hdc == IntPtr.Zero) return false;
                try
                {
                    int lines = Win32InteropHelper.GetDIBits(hdc, hBmp, 0, (uint)h, pixels, ref bmi, 0);
                    if (lines == 0) return false;
                }
                finally
                {
                    _ = Win32InteropHelper.DeleteDC(hdc);
                }

                // Premultiply alpha for WinUI WriteableBitmap
                bool anyAlpha = false;
                for (int i = 3; i < pixels.Length; i += 4)
                {
                    if (pixels[i] != 0) { anyAlpha = true; break; }
                }
                for (int i = 0; i < pixels.Length; i += 4)
                {
                    byte a = anyAlpha ? pixels[i + 3] : (byte)255;
                    pixels[i + 3] = a;
                    if (a < 255)
                    {
                        pixels[i] = (byte)(pixels[i] * a / 255);
                        pixels[i + 1] = (byte)(pixels[i + 1] * a / 255);
                        pixels[i + 2] = (byte)(pixels[i + 2] * a / 255);
                    }
                }

                bgra = pixels;
                width = w;
                height = h;
                return true;
            }
            finally
            {
                if (iconInfo.hbmColor != IntPtr.Zero) _ = Win32InteropHelper.DeleteObject(iconInfo.hbmColor);
                if (iconInfo.hbmMask != IntPtr.Zero) _ = Win32InteropHelper.DeleteObject(iconInfo.hbmMask);
            }
        }
        catch
        {
            return false;
        }
        finally
        {
            _ = Win32InteropHelper.DestroyIcon(hIcon);
        }
    }

    private static IntPtr TryGetShellFileIcon(string path)
    {
        var shfi = new Win32InteropHelper.SHFILEINFO();
        IntPtr res = Win32InteropHelper.SHGetFileInfoW(path, 0, ref shfi, (uint)Marshal.SizeOf<Win32InteropHelper.SHFILEINFO>(), Win32InteropHelper.SHGFI_ICON | Win32InteropHelper.SHGFI_LARGEICON);
        if (res != IntPtr.Zero && shfi.hIcon != IntPtr.Zero)
        {
            return shfi.hIcon;
        }

        IntPtr[] largeIcons = new IntPtr[1];
        if (Win32InteropHelper.ExtractIconExW(path, 0, largeIcons, null, 1) > 0 && largeIcons[0] != IntPtr.Zero)
        {
            return largeIcons[0];
        }

        return IntPtr.Zero;
    }

    private static WriteableBitmap? ConvertHIconToPremultipliedBitmap(IntPtr hIcon)
    {
        if (!Win32InteropHelper.GetIconInfo(hIcon, out var iconInfo)) return null;
        try
        {
            IntPtr hbm = iconInfo.hbmColor != IntPtr.Zero ? iconInfo.hbmColor : iconInfo.hbmMask;
            if (hbm == IntPtr.Zero) return null;
            if (Win32InteropHelper.GetObjectW(hbm, Marshal.SizeOf<Win32InteropHelper.BITMAP>(), out var bmp) == 0) return null;

            int width = bmp.bmWidth;
            int height = iconInfo.hbmColor != IntPtr.Zero ? bmp.bmHeight : bmp.bmHeight / 2;
            if (width <= 0 || height <= 0 || width > 256 || height > 256) return null;

            byte[] pixels = new byte[width * height * 4];
            var bmi = new Win32InteropHelper.BITMAPINFOHEADER
            {
                biSize = (uint)Marshal.SizeOf<Win32InteropHelper.BITMAPINFOHEADER>(),
                biWidth = width,
                biHeight = -height,
                biPlanes = 1,
                biBitCount = 32,
                biCompression = 0,
            };

            IntPtr hdc = Win32InteropHelper.CreateCompatibleDC(IntPtr.Zero);
            if (hdc == IntPtr.Zero) return null;
            try
            {
                if (Win32InteropHelper.GetDIBits(hdc, hbm, 0, (uint)height, pixels, ref bmi, 0) == 0) return null;

                bool hasAlpha = false;
                for (int i = 3; i < pixels.Length; i += 4)
                {
                    if (pixels[i] != 0) { hasAlpha = true; break; }
                }

                if (!hasAlpha)
                {
                    for (int i = 0; i < pixels.Length; i += 4)
                    {
                        bool nonBlack = pixels[i] != 0 || pixels[i + 1] != 0 || pixels[i + 2] != 0;
                        pixels[i + 3] = nonBlack ? (byte)255 : (byte)0;
                    }
                }
                else
                {
                    for (int i = 0; i < pixels.Length; i += 4)
                    {
                        byte a = pixels[i + 3];
                        if (a == 0) { pixels[i] = 0; pixels[i + 1] = 0; pixels[i + 2] = 0; }
                        else if (a < 255)
                        {
                            pixels[i] = (byte)((pixels[i] * a) / 255);
                            pixels[i + 1] = (byte)((pixels[i + 1] * a) / 255);
                            pixels[i + 2] = (byte)((pixels[i + 2] * a) / 255);
                        }
                    }
                }
            }
            finally { _ = Win32InteropHelper.DeleteDC(hdc); }

            var wb = new WriteableBitmap(width, height);
            using (Stream stream = wb.PixelBuffer.AsStream())
            {
                stream.Write(pixels, 0, pixels.Length);
            }
            wb.Invalidate();
            return wb;
        }
        finally
        {
            if (iconInfo.hbmColor != IntPtr.Zero) _ = Win32InteropHelper.DeleteObject(iconInfo.hbmColor);
            if (iconInfo.hbmMask != IntPtr.Zero) _ = Win32InteropHelper.DeleteObject(iconInfo.hbmMask);
        }
    }
}
