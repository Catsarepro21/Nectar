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
    private static readonly string Pipe = "Nectar.Files." + Environment.UserName + ".v1";
    private static readonly string[] Verbs = [@"*\shell\Nectar.FileTools", @"Directory\shell\Nectar.FileTools", @"Directory\Background\shell\Nectar.FileTools"];
    private static readonly string[] Flags = ["Explorer", "Ink"];
    private const string SettingsKey = @"Software\Nectar\DesktopTools";
    public static bool InkEnabled { get; private set; }
    public static bool ExplorerEnabled => Flag(0);
    private static bool Flag(int id)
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
                key.SetValue("", "Nectar file actions");
                key.SetValue("Icon", exe);
                string arg = verb.Contains("Background") ? "%V" : "%1";
                using var command = key.CreateSubKey("command");
                command.SetValue("", $"\u0022{exe}\u0022 --nectar-files \u0022{arg}\u0022");
            }
        }
        using var settings = Registry.CurrentUser.CreateSubKey(SettingsKey);
        settings.SetValue(Flags[id], enabled ? 1 : 0);
        if (id == 1) InkEnabled = enabled;
    }

    private static string? Request()
    {
        var args = Environment.GetCommandLineArgs();
        return args.Length == 3 && args[1] == "--nectar-files" ? args[2] : null;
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
        InkEnabled = Flag(1);
        App.GamingMode.ForegroundWindowChanged += (_, hwnd) => dispatcher.TryEnqueue(() => panel?.Follow(hwnd));
        App.Notifications.NewToastArrived += (_, toast) => dispatcher.TryEnqueue(() => MatchToast(toast));
        _ = Task.Run(Listen);
        if (Request() is string path) Open("Files", file: path);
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
                string path = reader.ReadString();
                if (Path.IsPathFullyQualified(path) && !path.StartsWith(@"\\") &&
                    (File.Exists(path) || Directory.Exists(path)))
                    queue?.TryEnqueue(() => Open("Files", file: path));
            }
            catch (Exception) { await Task.Delay(500); }
        }
    }

    public static void Open(string tab, nint target = 0, string? file = null)
    {
        if (panel is null)
        {
            panel = new DesktopToolsWindow();
            panel.Closed += (_, _) => panel = null;
        }
        panel.ShowPage(tab, target, file);
        panel.Activate();
    }

    public static volatile bool Holding;
    public static void AddFile(string file)
    {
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

    public static IEnumerable<string> Bindings()
    {
        yield return "Ctrl+Alt+Shift+T";
        var hook = App.AltTabHook;
        if (hook.IsEnabled) { yield return "Alt+Tab"; yield return "Alt+Shift+Tab"; }
        if (hook.ReplaceWinKeyWithSpotlight) yield return "Win";
        if (InkEnabled) yield return "Ctrl+Alt+F8";
        if (App.Settings.EnableWindowSnapHotkeys)
            foreach (var key in new[]{"Left","Right","Up","Down","C"}) yield return "Ctrl+Alt+" + key;
        foreach (var preset in new[]{hook.NotchHotkeyPreset.ToString(),hook.SpotlightHotkeyPreset.ToString()})
            if (preset != "Disabled") yield return Regex.Replace(preset, "(?<!^)(?=[A-Z])", "+");
    }
}
