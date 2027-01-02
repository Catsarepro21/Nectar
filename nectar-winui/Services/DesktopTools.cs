using Microsoft.UI.Dispatching;
using Microsoft.Win32;
using Nectar.WinUI.Windows;
using System.Diagnostics;
using System.IO.Pipes;
using System.Text;
using System.Text.RegularExpressions;
using W = Nectar.WinUI.Interop.Win32InteropHelper;

namespace Nectar.WinUI.Services;

internal static class DesktopTools
{
    private static DispatcherQueue? queue;
    private static DesktopToolsWindow? panel;
    private static readonly string Pipe = PipeName();
    private static string PipeName()
    {
        using var process = Process.GetCurrentProcess();
        return "Nectar.Files." + process.SessionId + ".v1";
    }
    private static readonly string[] Verbs = [@"*\shell\Nectar.FileTools", @"Directory\shell\Nectar.FileTools", @"Directory\Background\shell\Nectar.FileTools", @"Directory\Background\shell\Nectar.PastePng"];
    private static readonly string[] Flags = ["Explorer", "Ink", "Magnet", "Repeat", "SaveDrop", "QuickLook", "FolderHistory", "MoveBehind", "Locator", "MixerMemory", "SpringDock"];
    private const string SettingsKey = @"Software\Nectar\DesktopTools";
    public static bool InkEnabled { get; private set; }
    public static bool ExplorerEnabled => Flag(0);
    internal static bool RepeatEnabled {get;private set;}
    internal static void Repeat()=>queue?.TryEnqueue(()=>SnipCorner.Repeat());
    internal static bool Flag(int id)
    {
        try { using var key = Registry.CurrentUser.OpenSubKey(SettingsKey); return key?.GetValue(Flags[id]) is 1; }
        catch { return false; }
    }

    public static void Configure(int id, bool enabled)
    {
        if (id == 0)
        {
            string exe = Environment.ProcessPath ?? throw new InvalidOperationException();
            foreach (var verb in Verbs)
            {
                string path = @"Software\Classes\" + verb;
                if (!enabled) { Registry.CurrentUser.DeleteSubKeyTree(path, false); continue; }
                using var key = Registry.CurrentUser.CreateSubKey(path);
                bool paste = verb.EndsWith("PastePng", StringComparison.Ordinal);
                key.SetValue("", paste ? "Paste screenshot here with Nectar…" : "Nectar file actions");
                string mode = paste ? "--nectar-png" : "--nectar-files";
                key.SetValue("Icon", exe);
                string arg = verb.Contains("Background") ? "%V" : "%1";
                using var command = key.CreateSubKey("command");
                command.SetValue("", $"\u0022{exe}\u0022 {mode} \u0022{arg}\u0022");
            }
        }
        using var settings = Registry.CurrentUser.CreateSubKey(SettingsKey);
        settings.SetValue(Flags[id], enabled ? 1 : 0);
        if (id == 1) InkEnabled = enabled;
        if (id == 2) MagneticEdges.Enable(enabled);
        if (id == 3) RepeatEnabled=enabled;
        if (id == 4) SaveDrop.Configure(enabled);
        if (id == 0 && enabled) StartListener();
        ApplyExtra(id,enabled);
    }

    internal static bool SpringDock {get;private set;}
    private static void ApplyExtra(int id,bool enabled)
    {
        if(id is >=5 and <=7)ExplorerTools.Configure(id,enabled);
        if(id==8)App.ShakeShelf.Locate=enabled;
        if(id==9)VolumeMemory.Enable(enabled);
        if(id==10)SpringDock=enabled;
    }
    private static string? Request()
    {
        var args = Environment.GetCommandLineArgs();
        if (args.Length != 3 || !Path.IsPathFullyQualified(args[2])) return null;
        return args[1] switch
        {
            "--nectar-files" => "F"+args[2],
            "--nectar-png" => "P"+args[2],
            _ => null
        };
    }

    public static void Forward()
    {
        if (Request() is not string file) return;
        try
        {
            using var client = new NamedPipeClientStream(".", Pipe, PipeDirection.Out, PipeOptions.CurrentUserOnly);
            client.Connect(1500);
            using var writer = new BinaryWriter(client);
            writer.Write(file);
        }
        catch (Exception e) { W.Log("File request: " + e.Message); }
    }

    public static void Start(DispatcherQueue dispatcher)
    {
        queue = dispatcher;
        ExplorerTools.Start(dispatcher);
        for(int id=5;id<=10;id++)if(Flag(id))ApplyExtra(id,true);
        App.ShakeShelf.Located+=()=>dispatcher.TryEnqueue(PointerBeacon.ShowHere);
        InkEnabled = Flag(1);
        RepeatEnabled=Flag(3);
        MagneticEdges.Enable(Flag(2));
        SaveDrop.Configure(Flag(4));
        App.GamingMode.ForegroundWindowChanged += (_, hwnd) =>
        {
            VolumeMemory.Foreground(hwnd);
            if(SaveDrop.Enabled)dispatcher.TryEnqueue(()=>SaveDrop.Follow(hwnd));
            if (panel != null) dispatcher.TryEnqueue(() => panel?.Follow(hwnd));
        };
        App.Notifications.NewToastArrived += (_, toast) => dispatcher.TryEnqueue(() => MatchToast(toast));
        if (ExplorerEnabled) StartListener();
        if (ExplorerEnabled && Request() is string request) Handle(request);
    }

    private static void Handle(string request)
    {
        if (request.Length<4 || request[0] is not ('F' or 'P')) return;
        string path=request[1..];
        if (!Path.IsPathFullyQualified(path) || path.StartsWith(@"\\") || path.Contains('"')) return;
        if (request[0]=='P' && !Directory.Exists(path)) return;
        if (File.Exists(path) || Directory.Exists(path)) Open(request[0]=='P'?"Paste":"Files",file:path);
    }

    private static bool listening;
    private static void StartListener()
    {
        if (listening) return;
        listening = true;
        _ = Task.Run(Listen);
    }

    private static async Task Listen()
    {
        while (true)
        {
            try
            {
                using var server = new NamedPipeServerStream(Pipe, PipeDirection.In, 1,
                    PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await server.WaitForConnectionAsync();
                using var timeout = new CancellationTokenSource(2000);
                var bytes = new byte[65536];
                int length = 0;
                while (length < bytes.Length)
                {
                    int read = await server.ReadAsync(bytes.AsMemory(length), timeout.Token);
                    if (read == 0) break;
                    length += read;
                }
                if (length == bytes.Length) continue;
                using var reader = new BinaryReader(new MemoryStream(bytes, 0, length));
                string request = reader.ReadString();
                if (ExplorerEnabled) queue?.TryEnqueue(() => Handle(request));
            }
            catch (Exception) { await Task.Delay(500); }
        }
    }

    public static void Open(string tab, nint target = 0, string? file = null,string? gesture=null)
    {
        (Microsoft.UI.Xaml.Application.Current as App)?.MakeRoomForDesktopTools();
        if (panel is null)
        {
            panel = new DesktopToolsWindow();
            panel.Closed += (_, _) => panel = null;
        }
        panel.ShowPage(tab, target, file);
        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(panel);
        if (W.IsIconic(hwnd)) W.ShowWindow(hwnd,W.SW_RESTORE);
        panel.Activate();
        if(gesture!=null)panel.FocusGesture(gesture);
        W.SetForegroundWindow(hwnd);
    }

    internal static void Undo()
    {
        var history=ChangeHistory.Session;
        var label=history.Latest;
        string message=label==null?"No recent changes":history.Undo()?"Restored "+label:"Couldn’t restore "+label+" because it changed.";
        (Microsoft.UI.Xaml.Application.Current as App)?.ShowNotchToast("Undo",message);
        panel?.AfterUndo(message);
    }

    public static volatile bool Holding;
    public static void AddFile(string file)
    {
        if (Directory.Exists(file)) { Open("Files",file:file); return; }
        Open("Basket");
        panel!.AddFromSearch(file);
        panel.ShowPage("Basket");
    }

    public static void Ink() => queue?.TryEnqueue(() => InkWindow.ShowZoom());

    private sealed record Watch(nint Window, uint Pid, string AppName, string Phrase, DateTimeOffset Start);
    private static readonly List<Watch> parked = [];
    private static DispatcherQueueTimer? timer;
    public static int Count => parked.Count;

    public static string Name(nint hwnd)
    {
        W.GetWindowThreadProcessId(hwnd, out uint pid);
        if (pid == 0 || pid == Environment.ProcessId) return "";
        try { using var p = Process.GetProcessById((int)pid); return p.ProcessName; }
        catch { return ""; }
    }

    public static string Caption(nint hwnd)
    {
        var s = new StringBuilder(512);
        W.GetWindowTextW(hwnd, s, s.Capacity);
        return s.ToString();
    }

    public static void Park(nint hwnd, string appName, string phrase)
    {
        if (Name(hwnd) == "" || !W.IsWindowVisible(hwnd) || W.IsIconic(hwnd) ||
            string.IsNullOrWhiteSpace(Caption(hwnd)) || string.IsNullOrWhiteSpace(phrase))
            throw new InvalidOperationException("Choose a visible app and enter its completion phrase.");
        if (DesktopRules.Finished(Caption(hwnd), phrase))
            throw new InvalidOperationException("That phrase is already in the title.");
        W.GetWindowThreadProcessId(hwnd, out uint pid);
        parked.Add(new(hwnd, pid, appName.Trim(), phrase.Trim(), DateTimeOffset.UtcNow));
        W.ShowWindow(hwnd, W.SW_MINIMIZE);
        if (timer is null)
        {
            timer = queue!.CreateTimer();
            timer.Interval = TimeSpan.FromSeconds(2);
            timer.Tick += (_, _) => Check(false);
        }
        timer.Start();
    }

    private static void MatchToast(ToastItem toast)
    {
        foreach (var p in parked.ToArray())
            if (toast.CreationTime >= p.Start && p.AppName.Length > 0 &&
                p.AppName.Equals(toast.AppName, StringComparison.OrdinalIgnoreCase) &&
                DesktopRules.Finished(toast.Title + " " + toast.Body, p.Phrase)) Finish(p,true);
    }

    public static void Check(bool restoreAll)
    {
        foreach (var p in parked.ToArray())
        {
            if (!W.IsWindow(p.Window) || !W.IsIconic(p.Window)) Finish(p,false);
            else if (restoreAll || DesktopRules.Finished(Caption(p.Window),p.Phrase)) Finish(p,true);
        }
    }

    private static void Finish(Watch p, bool restore)
    {
        parked.Remove(p);
        if (parked.Count == 0) timer?.Stop();
        W.GetWindowThreadProcessId(p.Window, out uint pid);
        if (restore && pid == p.Pid && W.IsIconic(p.Window)) W.ShowWindow(p.Window, W.SW_RESTORE);
    }

    internal static string CheckWindowsShortcuts()
    {
        int checkedCount = 0;
        var unavailable = new List<string>();
        foreach (var chord in Bindings().Distinct())
        {
            if (DesktopRules.ProbeChord(chord) is not { } binding) continue;
            const int probeId = 0x4E50;
            checkedCount++;
            if (!W.RegisterHotKey(0, probeId, binding.Modifiers, binding.Key))
                unavailable.Add(chord);
            else if (!W.UnregisterHotKey(0, probeId))
                return "Could not release the test shortcut. Restart Nectar.";
        }
        string result = unavailable.Count == 0 ? $"No Windows registration conflicts in {checkedCount} shortcuts."
            : "Reserved or already registered: " + string.Join(", ", unavailable);
        return result + (App.Taskbar.RecoveryAvailable ? " Recovery shortcut ready." : " Check taskbar recovery in Settings.");
    }

    public static IEnumerable<string> Bindings()
    {
        yield return "Ctrl+Alt+Shift+T";
        var hook = App.AltTabHook;
        if (hook.IsEnabled) { yield return "Alt+Tab"; yield return "Alt+Shift+Tab"; }
        if (hook.ReplaceWinKeyWithSpotlight) yield return "Win";
        if (InkEnabled) yield return "Ctrl+Alt+F8";
        if(ExplorerTools.Drag)yield return "Ctrl+Alt+F10";
        if(RepeatEnabled)yield return "Ctrl+Alt+F9";
        if (App.Settings.EnableWindowSnapHotkeys)
            foreach (var key in new[]{"Left","Right","Up","Down","C"}) yield return "Ctrl+Alt+" + key;
        foreach (var preset in new[]{hook.NotchHotkeyPreset.ToString(),hook.SpotlightHotkeyPreset.ToString()})
            if (preset != "Disabled") yield return Regex.Replace(preset, "(?<!^)(?=[A-Z])", "+");
    }
}
