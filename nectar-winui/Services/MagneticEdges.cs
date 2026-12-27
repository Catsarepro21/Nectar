using System.Runtime.InteropServices;
using W=Nectar.WinUI.Interop.Win32InteropHelper;

namespace Nectar.WinUI.Services;

internal static class MagneticEdges
{
    private static readonly W.WinEventDelegate Handler=OnEvent;
    private static nint lifecycle,location,drag;
    private static Microsoft.UI.Dispatching.DispatcherQueue? ownerQueue;
    private static volatile bool active;
    private static W.RECT initial;
    private static readonly List<W.RECT> others=[];
    [DllImport("dwmapi.dll",EntryPoint="DwmGetWindowAttribute")]
    private static extern int Frame(nint hwnd,int id,out W.RECT bounds,int size);

    private static W.RECT VisibleBounds(nint hwnd,W.RECT rect)
        => Frame(hwnd,9,out var frame,16)==0?frame:rect;

    internal static void Enable(bool enabled)
    {
        active=enabled;
        if(ownerQueue is {HasThreadAccess:false} ui)
        {
            ui.TryEnqueue(()=>Enable(active));
            return;
        }
        ownerQueue??=Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread();
        Stop();
        if(lifecycle!=0)W.UnhookWinEvent(lifecycle);
        lifecycle=enabled?W.SetWinEventHook(10,11,0,Handler,0,0,2):0;
    }
    private static void Stop()
    {
        drag=0;
        if(location!=0)W.UnhookWinEvent(location);
        location=0;
        others.Clear();
    }
    private static void OnEvent(nint hook,uint evt,nint hwnd,int obj,int child,uint thread,uint time)
    {
        try
        {
            if(!active || hook==0 || (hook!=lifecycle && hook!=location))return;
            if(evt==11){Stop();return;}
            if(evt==10)
            {
                Stop();
                if(App.GamingMode.IsActive||hwnd==0||hwnd!=W.GetForegroundWindow()||
                    !W.GetWindowRect(hwnd,out initial))return;
                W.EnumWindows((other,_)=>{
                    if(other!=hwnd && W.IsWindowVisible(other)&&!W.IsIconic(other)&&!W.IsZoomed(other)
                        && W.GetWindowRect(other,out var rect)&&rect.Width>96&&rect.Height>80
                        && W.DwmGetWindowAttribute(other,14,out int cloaked,4)==0&&cloaked==0)
                    {
                        W.GetWindowThreadProcessId(other,out var pid);
                        if(pid!=Environment.ProcessId)others.Add(VisibleBounds(other,rect));
                    }
                    return true;
                },0);
                drag=hwnd;
                location=W.SetWinEventHook(0x800b,0x800b,0,Handler,0,thread,2);
                return;
            }
            if(hwnd!=drag||drag==0||obj!=0||child!=0)return;
            if(App.GamingMode.IsActive||W.IsZoomed(hwnd)||!W.GetWindowRect(hwnd,out var r)
                ||r.Width!=initial.Width||r.Height!=initial.Height){Stop();return;}
            var v=VisibleBounds(hwnd,r);
            int radius=(int)Math.Round(9*Math.Max(1,W.GetDpiForWindow(hwnd)/96d));
            var xs=others.Where(t=>v.Top<t.Bottom&&v.Bottom>t.Top).SelectMany(t=>new[]{t.Right,t.Left-v.Width});
            var ys=others.Where(t=>v.Left<t.Right&&v.Right>t.Left).SelectMany(t=>new[]{t.Bottom,t.Top-v.Height});
            int dx=ConvenienceRules.Align(v.Left,xs,radius)-v.Left,dy=ConvenienceRules.Align(v.Top,ys,radius)-v.Top;
            if(dx!=0||dy!=0)W.SetWindowPos(hwnd,0,r.Left+dx,r.Top+dy,0,0,0x4015);
        }
        catch(Exception ex){Stop();W.Log("Magnet: "+ex.Message);}
    }
}
