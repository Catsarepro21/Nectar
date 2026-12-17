using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Nectar.WinUI.Interop;

namespace Nectar.WinUI.Services;

public sealed class IPhoneLinkService
{
    private const int SwRestore = 9;
    private string _customPath = string.Empty;
    private bool _autoClickStartMirroring = true;

    public string CustomPath
    {
        get => _customPath;
        set => _customPath = (value ?? string.Empty).Trim();
    }

    public bool AutoClickStartMirroring
    {
        get => _autoClickStartMirroring;
        set => _autoClickStartMirroring = value;
    }

    public string? FindExecutable()
    {
        if (!string.IsNullOrWhiteSpace(_customPath) && File.Exists(_customPath))
        {
            return _customPath;
        }

        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

        string[] candidates =
        [
            Path.Combine(localAppData, "Programs", "iPhone Link", "iPhone Link.exe"),
            Path.Combine(localAppData, "Programs", "iphone-link", "iPhone Link.exe"),
            Path.Combine(localAppData, "iPhone Link", "iPhone Link.exe"),
            Path.Combine(programFiles, "iPhone Link", "iPhone Link.exe"),
            Path.Combine(userProfile, "Desktop", "iPhone Link.exe"),
            Path.Combine(userProfile, "Desktop", "iPhone Link", "iPhone Link.exe"),
            Path.Combine(userProfile, "Downloads", "iPhone Link.exe"),
            Path.Combine(userProfile, "Downloads", "iPhone Link", "iPhone Link.exe"),
        ];

        return candidates.FirstOrDefault(File.Exists);
    }

    public async Task<(bool Ok, string Status)> LaunchOrConnectAsync()
    {
        try
        {
            var running = FindRunningProcess();
            IntPtr hwnd = IntPtr.Zero;

            if (running is not null)
            {
                hwnd = running.MainWindowHandle;
                if (hwnd != IntPtr.Zero)
                {
                    Win32InteropHelper.ShowWindow(hwnd, SwRestore);
                    Win32InteropHelper.SetForegroundWindow(hwnd);
                }
            }
            else
            {
                string? exe = FindExecutable();
                if (exe is null)
                {
                    return (false, "iPhone Link.exe not found (set path in Settings)");
                }

                var psi = new ProcessStartInfo(exe)
                {
                    UseShellExecute = true,
                    WorkingDirectory = Path.GetDirectoryName(exe) ?? string.Empty
                };
                Process.Start(psi);
            }

            if (_autoClickStartMirroring)
            {
                _ = Task.Run(TryAutoClickStartMirroringBoundedAsync);
            }

            return (true, running is not null ? "iPhone Link focused" : "Launching iPhone Link...");
        }
        catch (Exception ex)
        {
            return (false, $"Launch failed: {ex.Message}");
        }
    }

    private static Process? FindRunningProcess()
    {
        foreach (var name in new[] { "iPhone Link", "iphone-link", "iPhoneLink" })
        {
            try
            {
                var procs = Process.GetProcessesByName(name);
                if (procs.Length > 0) return procs[0];
            }
            catch { }
        }
        return null;
    }

    /// <summary>
    /// Bounded (<= 2.5s) best-effort attempt to locate and invoke a button named "Start mirroring"
    /// using Windows UI Automation via a one-shot hidden PowerShell helper. Falls back gracefully
    /// to focus-only if the Slint UI tree doesn't expose the button.
    /// </summary>
    private static async Task TryAutoClickStartMirroringBoundedAsync()
    {
        try
        {
            var deadline = DateTimeOffset.UtcNow.AddMilliseconds(2500);
            while (DateTimeOffset.UtcNow < deadline)
            {
                var proc = FindRunningProcess();
                if (proc is not null && proc.MainWindowHandle != IntPtr.Zero)
                {
                    Win32InteropHelper.ShowWindow(proc.MainWindowHandle, SwRestore);
                    Win32InteropHelper.SetForegroundWindow(proc.MainWindowHandle);

                    const string ps =
                        "Add-Type -AssemblyName UIAutomationClient,UIAutomationTypes;" +
                        "$p = Get-Process | Where-Object { $_.ProcessName -match 'iPhone' -and $_.MainWindowHandle -ne 0 } | Select-Object -First 1;" +
                        "if(-not $p){exit 1};" +
                        "$root = [System.Windows.Automation.AutomationElement]::FromHandle($p.MainWindowHandle);" +
                        "$cond = New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::NameProperty,'Start mirroring');" +
                        "$btn = $root.FindFirst([System.Windows.Automation.TreeScope]::Descendants,$cond);" +
                        "if($btn){$inv=$btn.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern);$inv.Invoke();exit 0};exit 2";

                    var psi = new ProcessStartInfo("powershell.exe", $"-NoProfile -NonInteractive -WindowStyle Hidden -Command \"{ps}\"")
                    {
                        UseShellExecute = false,
                        CreateNoWindow = true,
                        RedirectStandardOutput = true,
                        RedirectStandardError = true
                    };
                    using var uiaProc = Process.Start(psi);
                    if (uiaProc is not null)
                    {
                        await Task.Run(() =>
                        {
                            if (!uiaProc.WaitForExit(1400))
                            {
                                try { uiaProc.Kill(); } catch { }
                            }
                        });
                        if (uiaProc.HasExited && uiaProc.ExitCode == 0)
                        {
                            return;
                        }
                    }
                    return; // gracefully fall back to focus-only
                }
                await Task.Delay(350);
            }
        }
        catch { }
    }
}
