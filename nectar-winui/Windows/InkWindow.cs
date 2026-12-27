using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Shapes;
using Nectar.WinUI.Interop;
using Nectar.WinUI.Services;
using System.Runtime.InteropServices.WindowsRuntime;
using Windows.Foundation;
using W = Nectar.WinUI.Interop.Win32InteropHelper;

namespace Nectar.WinUI.Windows;

internal sealed class InkWindow : Window
{
    private static InkWindow? current;
    private readonly DispatcherTimer release = new() { Interval = TimeSpan.FromMilliseconds(32) };
    private readonly Canvas ink = new() { Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent) };
    private Point start;
    private Polyline? line;
    private bool fading;

    public static void ShowZoom()
    {
        if (current != null || !DesktopTools.Holding) return;
        try
        {
            var m=W.GetMonitorInfoFromCursor().rcMonitor;
            if (!W.GetCursorPos(out var cursor)) return;
            int width=m.Width/2,height=m.Height/2;
            int x=Math.Clamp(cursor.X-width/2,m.Left,m.Right-width);
            int y=Math.Clamp(cursor.Y-height/2,m.Top,m.Bottom-height);
            var buffer=ScreenCaptureService.CaptureRegionBgra(x,y,width,height);
            if (buffer==null) return;
            var image=new WriteableBitmap(width,height);
            using(var stream=image.PixelBuffer.AsStream()) stream.Write(buffer);
            image.Invalidate();
            current=new InkWindow(image);
            current.AppWindow.MoveAndResize(new global::Windows.Graphics.RectInt32(m.Left,m.Top,m.Width,m.Height));
            current.AppWindow.SetPresenter(AppWindowPresenterKind.FullScreen);
            current.Activate();
            current.release.Start();
        }
        catch(Exception e) { current?.Close();current=null;W.Log("Zoom: "+e.Message); }
    }

    private InkWindow(WriteableBitmap bitmap)
    {
        var root=new Grid();
        root.Children.Add(new Image { Source=bitmap,Stretch=Stretch.Fill });
        root.Children.Add(ink);
        Content=root;
        ink.PointerPressed+=(_,e)=>{
            var point=e.GetCurrentPoint(ink);
            if(!point.Properties.IsLeftButtonPressed) return;
            start=point.Position;
            ink.CapturePointer(e.Pointer);
            line=new Polyline { Stroke=new SolidColorBrush(Microsoft.UI.Colors.OrangeRed),
                StrokeThickness=5,StrokeLineJoin=PenLineJoin.Round };
            ink.Children.Add(line);
        };
        ink.PointerMoved+=(_,e)=>{
            if(line==null) return;
            Point end=e.GetCurrentPoint(ink).Position;
            double a=Math.Atan2(end.Y-start.Y,end.X-start.X);
            Point Tip(double angle)=>new(end.X-21*Math.Cos(angle),end.Y-21*Math.Sin(angle));
            line.Points=new PointCollection { start,end,Tip(a-.5),end,Tip(a+.5) };
        };
        ink.PointerReleased+=(_,e)=>{ line=null;ink.ReleasePointerCapture(e.Pointer); };
        ink.PointerCaptureLost+=(_,_)=>line=null;
        Closed+=(_,_)=>{release.Stop();current=null;};
        release.Tick+=(_,_)=>{
            if(fading || (W.GetAsyncKeyState(0x1B)&0x8000)!=0) { Close();return; }
            if(DesktopTools.Holding && !App.GamingMode.IsActive &&
                (W.GetAsyncKeyState(W.VK_CONTROL)&0x8000)!=0 && (W.GetAsyncKeyState(W.VK_MENU)&0x8000)!=0) return;
            if(DisplayMotionHelper.IsReducedMotionEnabled()) {Close();return;}
            fading=true;
            DisplayMotionHelper.AnimateElementOpacity(ink,0,TimeSpan.FromMilliseconds(160));
            release.Interval=TimeSpan.FromMilliseconds(180);
        };
    }
}
