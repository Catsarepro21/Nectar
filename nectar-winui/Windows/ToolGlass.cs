using Microsoft.UI.Composition;
using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Nectar.WinUI.Interop;
using Nectar.WinUI.Services;
using WinRT;

namespace Nectar.WinUI.Windows;

internal static class ToolGlass
{
    internal static void Attach(Window owner,FrameworkElement root)
    {
        if (!DesktopAcrylicController.IsSupported()) return;
        var config=new SystemBackdropConfiguration{IsInputActive=true};
        var controller=new DesktopAcrylicController();
        bool closed=false;
        void Refresh()
        {
            if(closed)return;
            var preset=App.Settings.CurrentPreset;
            DisplayMotionHelper.ApplyLiquidGlassMaterial(controller,config,preset,GlassSurfaceKind.Flyout,App.GamingMode.IsActive);
            // Keep white tool labels legible over both bright wallpaper and dark desktop backgrounds.
            var color=global::Windows.UI.Color.FromArgb((byte)(DisplayMotionHelper.ResolveEffectiveTheme(preset)==ElementTheme.Light?205:166),17,17,20);
            if(root is Microsoft.UI.Xaml.Controls.Panel panel) panel.Background=new SolidColorBrush(color);
        }
        void Changed(object? sender,GlassPresetSpec spec)=>owner.DispatcherQueue.TryEnqueue(Refresh);
        void Mode(object? sender,bool active)=>owner.DispatcherQueue.TryEnqueue(Refresh);
        try
        {
            controller.AddSystemBackdropTarget(owner.As<ICompositionSupportsSystemBackdrop>());
            controller.SetSystemBackdropConfiguration(config);
            Refresh();
        }
        catch{controller.Dispose();return;}
        App.Settings.PresetChanged+=Changed;
        App.GamingMode.GamingModeChanged+=Mode;
        owner.Closed+=(_,_)=>{
            closed=true;
            App.Settings.PresetChanged-=Changed;
            App.GamingMode.GamingModeChanged-=Mode;
            controller.Dispose();
        };
    }
}
