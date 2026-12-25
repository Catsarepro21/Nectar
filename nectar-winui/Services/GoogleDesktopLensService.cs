using System.Diagnostics;

namespace Nectar.WinUI.Services;

public sealed record GoogleDesktopAppLaunchResult(
    bool LaunchedDesktopApp,
    string Title,
    string Detail);

/// <summary>
/// Discovers and launches the official Google App for Windows (with built-in Google Lens &amp; AI Mode)
/// without colliding with Nectar's Alt+Space Spotlight, and provides clean Snip-to-Lens fallback.
/// </summary>
public static class GoogleDesktopLensService
{
    public const string GoogleLensWebUrl = "https://lens.google.com/";

    public static IReadOnlyList<string> BuildCandidateInstallPaths(string localAppData, string programFiles)
    {
        var list = new List<string>();
        if (!string.IsNullOrWhiteSpace(localAppData))
        {
            list.Add(Path.Combine(localAppData, "Google", "Google App", "GoogleApp.exe"));
            list.Add(Path.Combine(localAppData, "Google", "GoogleDesktopSearch", "GoogleApp.exe"));
            list.Add(Path.Combine(localAppData, "Programs", "Google", "GoogleApp.exe"));
            list.Add(Path.Combine(localAppData, "Programs", "Google App", "GoogleApp.exe"));
            list.Add(Path.Combine(localAppData, "Microsoft", "WindowsApps", "GoogleApp.exe"));
        }
        if (!string.IsNullOrWhiteSpace(programFiles))
        {
            list.Add(Path.Combine(programFiles, "Google", "Google App", "GoogleApp.exe"));
            list.Add(Path.Combine(programFiles, "Google", "App", "GoogleApp.exe"));
        }
        return list;
    }

    public static string? FindInstalledGoogleDesktopApp(string? customExecutablePath = null)
    {
        if (!string.IsNullOrWhiteSpace(customExecutablePath) && File.Exists(customExecutablePath))
        {
            return customExecutablePath;
        }

        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        foreach (string candidate in BuildCandidateInstallPaths(localAppData, programFiles))
        {
            if (File.Exists(candidate)) return candidate;
        }

        return null;
    }

    /// <summary>
    /// Launches the installed Google App for Windows if present so you can use its built-in
    /// floating Google Lens + AI Mode directly; otherwise signals the caller to run Snip-to-Lens fallback.
    /// </summary>
    public static GoogleDesktopAppLaunchResult TryLaunchGoogleDesktopApp(string? customExecutablePath = null)
    {
        string? exe = FindInstalledGoogleDesktopApp(customExecutablePath);
        if (!string.IsNullOrEmpty(exe))
        {
            try
            {
                Process.Start(new ProcessStartInfo(exe) { UseShellExecute = true });
                return new GoogleDesktopAppLaunchResult(
                    true,
                    "Google App (Lens & AI)",
                    "Opened Google App for Windows");
            }
            catch (Exception ex)
            {
                return new GoogleDesktopAppLaunchResult(false, "Google App Launch Failed", ex.Message);
            }
        }

        return new GoogleDesktopAppLaunchResult(
            false,
            "Google App Not Found",
            "Falling back to Nectar Snip-to-Lens");
    }

    public static bool OpenGoogleLensWeb()
    {
        try
        {
            Process.Start(new ProcessStartInfo(GoogleLensWebUrl) { UseShellExecute = true });
            return true;
        }
        catch
        {
            return false;
        }
    }
}
