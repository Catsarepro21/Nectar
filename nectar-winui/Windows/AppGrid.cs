using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Windowing;
using Nectar.WinUI.Services;
using System.Diagnostics;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;
using WinRT.Interop;
using W=Nectar.WinUI.Interop.Win32InteropHelper;

namespace Nectar.WinUI.Windows;

internal sealed class AppGrid : Window
{
    private readonly List<nint> previews=[];
    private readonly nint handle;
    private bool closed;
    private readonly Grid cells=new(){ColumnSpacing=12,RowSpacing=12,Padding=new Thickness(16),RequestedTheme=ElementTheme.Dark,
        Background=new SolidColorBrush(global::Windows.UI.Color.FromArgb(255,23,23,26))};

    internal AppGrid(List<RunningWindowIdentity> windows)
    {
        handle=WindowNative.GetWindowHandle(this);
        Title="Nectar · App Exposé";
        Content=cells;
        ToolGlass.Attach(this,cells);
        var area=W.GetMonitorInfoFromCursor().rcWork;
        int cols=Math.Min(4,(int)Math.Ceiling(Math.Sqrt(windows.Count)));
        int rows=(windows.Count+cols-1)/cols;
        double scale=Math.Max(1,W.GetDpiForWindow(handle)/96d);
        int width=Math.Min(area.Width,(int)((cols*300+32)*scale));
        int height=Math.Min(area.Height,(int)((rows*196+32)*scale));
        AppWindow.MoveAndResize(new global::Windows.Graphics.RectInt32(area.Left+(area.Width-width)/2,area.Top+(area.Height-height)/2,width,height));
        if(AppWindow.Presenter is OverlappedPresenter p) {p.IsResizable=false;p.IsMaximizable=false;}
        AppWindow.IsShownInSwitchers=false;
        for(int i=0;i<cols;i++)cells.ColumnDefinitions.Add(new ColumnDefinition());
        for(int i=0;i<rows;i++)cells.RowDefinitions.Add(new RowDefinition());
        foreach(var target in windows)
        {
            var button=new Button{Content=new TextBlock{Text=target.Title,TextTrimming=TextTrimming.CharacterEllipsis},
                VerticalAlignment=VerticalAlignment.Stretch,HorizontalAlignment=HorizontalAlignment.Stretch,
                VerticalContentAlignment=VerticalAlignment.Bottom,CornerRadius=new CornerRadius(12)};
            button.Click+=(_,_)=>{Close();if(W.IsWindow(target.Hwnd)) DockService.FocusWindow(target.Hwnd);};
            ToolTipService.SetToolTip(button,target.Title);
            DragThrough(button,()=>{if(!closed && W.IsWindow(target.Hwnd)){Close();DockService.FocusWindow(target.Hwnd);}});
            Grid.SetColumn(button,cells.Children.Count%cols);
            Grid.SetRow(button,cells.Children.Count/cols);
            cells.Children.Add(button);
        }
        cells.SizeChanged+=(_,_)=>{
            Clear();
            if(closed)return;
            for(int i=0;i<windows.Count;i++) Preview((Button)cells.Children[i],windows[i].Hwnd);
        };
        cells.KeyDown+=(_,e)=>{if(e.Key==global::Windows.System.VirtualKey.Escape) Close();};
        Closed+=(_,_)=>{closed=true;Clear();};
        Activated+=(_,e)=>{if(!closed&&e.WindowActivationState==WindowActivationState.Deactivated)DispatcherQueue.TryEnqueue(()=>{if(!closed)Close();});};
    }

    private void Clear(){foreach(var id in previews)W.DwmUnregisterThumbnail(id);previews.Clear();}
    private void Preview(Button button,nint window)
    {
        if(W.DwmRegisterThumbnail(handle,window,out var id)!=0)return;
        previews.Add(id);
        if(W.DwmQueryThumbnailSourceSize(id,out var size)!=0||size.x<=0||size.y<=0)return;
        var point=button.TransformToVisual(cells).TransformPoint(new(0,0));
        double ratio=Math.Min((button.ActualWidth-20)/size.x,(button.ActualHeight-48)/size.y);
        if(ratio<=0)return;
        double scale=cells.XamlRoot.RasterizationScale;
        int x=(int)((point.X+(button.ActualWidth-size.x*ratio)/2)*scale);
        int y=(int)((point.Y+(button.ActualHeight-36-size.y*ratio)/2)*scale);
        var props=new W.DWM_THUMBNAIL_PROPERTIES{dwFlags=W.DWM_TNP_VISIBLE|W.DWM_TNP_RECTDESTINATION,fVisible=true,
            rcDestination=new W.RECT{Left=x,Top=y,Right=x+(int)(size.x*ratio*scale),Bottom=y+(int)(size.y*ratio*scale)}};
        W.DwmUpdateThumbnailProperties(id,ref props);
    }

    internal static void DragThrough(Button button,Action reveal)
    {
        button.AllowDrop=true;
        var dwell=new DispatcherTimer{Interval=TimeSpan.FromMilliseconds(520)};
        bool fired=false;
        dwell.Tick+=(_,_)=>{
            dwell.Stop();
            if(!DesktopTools.SpringDock || App.GamingMode.IsActive || !button.IsLoaded ||
                (W.GetAsyncKeyState(1)&0x8000)==0)return;
            fired=true;
            reveal();
        };
        button.DragOver+=(_,e)=>{
            if(!DesktopTools.SpringDock||!e.DataView.Contains(StandardDataFormats.StorageItems))return;
            if(!fired&&!dwell.IsEnabled)dwell.Start();
            if(e.AcceptedOperation==DataPackageOperation.None)e.DragUIOverride.Caption="Hold here, then drop in the window";
        };
        button.DragLeave+=(_,_)=>{dwell.Stop();fired=false;};
        button.Drop+=(_,_)=>{dwell.Stop();fired=false;};
        button.Unloaded+=(_,_)=>dwell.Stop();
    }

    internal static void EnableImageDrop(Button button,DockItem item)
    {
        string? exe=item.ExecutablePath;
        if(exe==null||!Path.IsPathFullyQualified(exe)||!File.Exists(exe)||!exe.EndsWith(".exe",StringComparison.OrdinalIgnoreCase))return;
        string name=Path.GetFileNameWithoutExtension(exe).ToLowerInvariant();
        if(name is not ("mspaint" or "paintdotnet" or "photoshop" or "krita" or "imageglass" or "i_view64" or "affinityphoto" or "paint" or "inkscape")&&!name.StartsWith("gimp-"))return;
        button.AllowDrop=true;
        button.DragOver+=(_,e)=>{
            if(!e.DataView.Contains(StandardDataFormats.StorageItems))return;
            e.AcceptedOperation=DataPackageOperation.Copy;
            e.DragUIOverride.Caption="Open image in "+item.Title;
            e.Handled=true;
        };
        button.Drop+=async(_,e)=>{
            e.Handled=true;
            var deferral=e.GetDeferral();
            try
            {
                var files=await e.DataView.GetStorageItemsAsync();
                if(files.Count!=1 || files[0] is not StorageFile file || !Path.IsPathFullyQualified(file.Path) ||
                    file.FileType.ToLowerInvariant() is not (".png" or ".jpg" or ".jpeg" or ".webp" or ".bmp" or ".gif" or ".tiff"))
                    throw new IOException("Drop one local image.");
                var start=new ProcessStartInfo(exe){UseShellExecute=false};
                start.ArgumentList.Add(file.Path);
                using var app=Process.Start(start);
            }
            catch(Exception ex){((App)Application.Current).ShowNotchToast("Image drop",ex.Message);}
            finally{deferral.Complete();}
        };
    }
}
