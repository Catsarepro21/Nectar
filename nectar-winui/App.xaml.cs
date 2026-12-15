using Microsoft.UI.Xaml;
using Nectar.WinUI.Services;
using Nectar.WinUI.Windows;

namespace Nectar.WinUI;

public partial class App : Application
{
    public static AccentService Accent { get; } = new();
    public static MediaService Media { get; } = new();
    public static LocalBuilderService LocalBuilder { get; } = new();

    private IslandWindow? _islandWindow;
    private DockWindow? _dockWindow;
    private SettingsWindow? _settingsWindow;

    public App()
    {
        InitializeComponent();
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        Accent.RefreshFromWindows();
        _ = Media.InitializeAsync();

        _islandWindow = new IslandWindow();
        _islandWindow.Activate();

        _dockWindow = new DockWindow();
        _dockWindow.Activate();
    }

    public void OpenSettings()
    {
        if (_settingsWindow is not null)
        {
            _settingsWindow.Activate();
            return;
        }

        _settingsWindow = new SettingsWindow();
        _settingsWindow.Closed += (_, _) => _settingsWindow = null;
        _settingsWindow.Activate();
    }
}
