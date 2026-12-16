using Microsoft.UI.Xaml;
using Nectar.WinUI.Services;
using Nectar.WinUI.Windows;

namespace Nectar.WinUI;

public partial class App : Application
{
    public static AccentService Accent { get; } = new();
    public static MediaService Media { get; } = new();
    public static LocalBuilderService LocalBuilder { get; } = new();
    public static TaskbarService Taskbar { get; } = new();
    public static WeatherService Weather { get; } = new();
    public static SystemControlService SystemControl { get; } = new();
    public static DockService Dock { get; } = new();

    private IslandWindow? _islandWindow;
    private DockWindow? _dockWindow;
    private SettingsWindow? _settingsWindow;

    public App()
    {
        InitializeComponent();

        // Always restore the native Windows taskbar on any exit or crash
        AppDomain.CurrentDomain.ProcessExit += (_, _) => Taskbar.Restore();
        AppDomain.CurrentDomain.UnhandledException += (_, _) => Taskbar.Restore();
        Console.CancelKeyPress += (_, _) => Taskbar.Restore();
        UnhandledException += (_, _) => Taskbar.Restore();
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        Accent.RefreshFromWindows();
        Taskbar.Initialize(hideByDefault: true);
        _ = Media.InitializeAsync();
        _ = Weather.RefreshAsync();

        _islandWindow = new IslandWindow();
        _islandWindow.Activate();

        _dockWindow = new DockWindow();
        _dockWindow.Activate();
    }

    public void OpenSettings()
    {
        if (_settingsWindow is not null)
        {
            _settingsWindow.BringToFront();
            return;
        }

        _settingsWindow = new SettingsWindow();
        _settingsWindow.Closed += (_, _) => _settingsWindow = null;
        _settingsWindow.Activate();
        _settingsWindow.BringToFront();
    }
}
