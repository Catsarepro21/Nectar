using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using WinRT.Interop;
using W=Nectar.WinUI.Interop.Win32InteropHelper;
namespace Nectar.WinUI.Windows;

internal sealed class PointerBeacon:Window
{
    [System.Runtime.InteropServices.DllImport("gdi32.dll")]
    private static extern int CombineRgn(nint dest,nint a,nint b,int mode);
    private static PointerBeacon? current;
    private readonly DispatcherTimer timeout=new(){Interval=TimeSpan.FromMilliseconds(650)};
    internal static void ShowHere()
    {
        if(current!=null||App.GamingMode.IsActive||!W.GetCursorPos(out var p))return;
        var window=current=new PointerBeacon();
        var handle=WindowNative.GetWindowHandle(window);
        window.Content=new Border{Background=new SolidColorBrush(Microsoft.UI.Colors.White)};
        window.AppWindow.IsShownInSwitchers=false;
        if(window.AppWindow.Presenter is Microsoft.UI.Windowing.OverlappedPresenter presenter)
            presenter.SetBorderAndTitleBar(false,false);
        W.ApplyBorderlessOverlayStyles(handle,W.DWMWCP_DONOTROUND,true);
        W.SetWindowLongPtr(handle,W.GWL_EXSTYLE,(nint)(W.GetWindowLongPtr(handle,W.GWL_EXSTYLE).ToInt64()|0x20));
        int d=(int)(96*Math.Max(1,W.GetDpiForWindow(handle)/96d));
        int inset=d/18;
        var ring=W.CreateEllipticRgn(0,0,d,d);
        var hole=W.CreateEllipticRgn(inset,inset,d-inset,d-inset);
        bool ok=ring!=0&&hole!=0&&CombineRgn(ring,ring,hole,4)!=0;
        if(hole!=0)W.DeleteObject(hole);
        window.Closed+=(_,_)=>{window.timeout.Stop();current=null;};
        if(!ok){if(ring!=0)W.DeleteObject(ring);window.Close();return;}
        if(!W.ApplyWindowRegion(handle,ring)){window.Close();return;}
        W.SetWindowPos(handle,W.HWND_TOPMOST,p.X-d/2,p.Y-d/2,d,d,W.SWP_SHOWWINDOW|W.SWP_NOACTIVATE);
        window.timeout.Tick+=(_,_)=>window.Close();
        window.timeout.Start();
    }
}
