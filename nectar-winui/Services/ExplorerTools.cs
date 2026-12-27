using Microsoft.UI.Dispatching;
using Nectar.WinUI.Windows;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using W=Nectar.WinUI.Interop.Win32InteropHelper;

namespace Nectar.WinUI.Services;

internal static class ExplorerTools
{
    internal static volatile bool Space,History,Drag;
    private static DispatcherQueue? queue;
    private static readonly Dictionary<nint,string> folders=[];
    private static readonly Stack<string> recent=new();
    private static DispatcherQueueTimer? delay;
    private static DispatcherQueueTimer? move;
    private static nint pending;
    [StructLayout(LayoutKind.Sequential)]
    private struct Gui {public int size,flags;public nint active,focus,capture,menu,move,caret;public W.RECT rect;}
    [DllImport("user32.dll")]private static extern bool GetGUIThreadInfo(uint thread,ref Gui gui);
    [DllImport("user32.dll")]private static extern nint GetParent(nint hwnd);
    [DllImport("user32.dll")]private static extern nint WindowFromPoint(W.POINT point);
    [DllImport("user32.dll")]private static extern nint GetAncestor(nint hwnd,uint flags);
    private static string Class(nint hwnd){var s=new StringBuilder(128); W.GetClassNameW(hwnd,s,s.Capacity);return s.ToString();}
    internal static void Start(DispatcherQueue dispatcher)
    {
        queue=dispatcher;
        delay=dispatcher.CreateTimer();
        delay.IsRepeating=false;
        delay.Interval=TimeSpan.FromMilliseconds(250);
        delay.Tick+=(_,_)=>{if(History && W.IsWindow(pending))Read(pending,false);};
    }
    internal static void Configure(int id,bool enabled)
    {
        if(id==5)Space=enabled;
        if(id==6){History=enabled;if(!enabled){folders.Clear();recent.Clear();delay?.Stop();}}
        if(id==7){Drag=enabled;if(!enabled)move?.Stop();}
    }
    internal static void Observe(nint hwnd,uint kind)
    {
        if(!History)return;
        if(kind==W.EVENT_OBJECT_DESTROY)
        {
            if(folders.Remove(hwnd,out var path))
            {
                if(recent.Count==12){var keep=recent.Take(11).Reverse().ToArray();recent.Clear();foreach(var item in keep)recent.Push(item);}
                recent.Push(path);
            }
            return;
        }
        if(kind!=W.EVENT_SYSTEM_FOREGROUND && kind!=W.EVENT_OBJECT_NAMECHANGE)return;
        if(hwnd!=W.GetForegroundWindow() || Class(hwnd)!="CabinetWClass")return;
        pending=hwnd;
        delay?.Stop();delay?.Start();
    }
    internal static void Desktop()
    {
        object? shell=null;
        try
        {
            shell=Activator.CreateInstance(Type.GetTypeFromProgID("Shell.Application")!);
            ((dynamic)shell!).ToggleDesktop();
        }
        catch{((App)Microsoft.UI.Xaml.Application.Current).ShowNotchToast("Desktop","Press Win+D to show or restore windows.");}
        finally{Release(shell);}
    }
    internal static void Reopen()
    {
        if(!History){DesktopTools.Open("Keys");return;}
        while(recent.TryPop(out var path))
        {
            if(!Directory.Exists(path))continue;
            try{using var opened=Process.Start(new ProcessStartInfo(path){UseShellExecute=true});return;}catch{}
        }
        ((App)Microsoft.UI.Xaml.Application.Current).ShowNotchToast("Reopen folder","No recently closed Explorer folders in this session.");
    }
    public static bool Peek()
    {
        var hwnd=W.GetForegroundWindow();
        if(Class(hwnd)!="CabinetWClass")return false;
        var gui=new Gui{size=Marshal.SizeOf<Gui>()};
        if(!GetGUIThreadInfo(0,ref gui)||gui.caret!=0||gui.active!=hwnd||Class(gui.focus)!="DirectUIHWND")return false;
        for(nint p=gui.focus;p!=0 && p!=hwnd;p=GetParent(p))
            if(Class(p)=="SHELLDLL_DefView")return queue?.TryEnqueue(()=>{if(Space&&hwnd==W.GetForegroundWindow())Read(hwnd,true);})==true;
        return false;
    }
    private static void Release(object? o){if(o!=null&&Marshal.IsComObject(o))Marshal.ReleaseComObject(o);}
    private static void Read(nint hwnd,bool preview)
    {
        object? shell=null,windows=null;
        string? found=null;
        try
        {
            shell=Activator.CreateInstance(Type.GetTypeFromProgID("Shell.Application")!);
            windows=((dynamic)shell!).Windows();
            for(int i=0;i<(int)((dynamic)windows).Count;i++)
            {
                object? win=null,doc=null,items=null,file=null;
                try{
                    win=((dynamic)windows).Item(i);
                    if((nint)(long)((dynamic)win).HWND!=hwnd)continue;
                    if(found!=null){found=null;break;}
                    if(preview)
                    {
                        doc=((dynamic)win).Document;
                        items=((dynamic)doc).SelectedItems();
                        if((int)((dynamic)items).Count!=1)break;
                        file=((dynamic)items).Item(0);
                        found=(string)((dynamic)file).Path;
                    }
                    else if(Uri.TryCreate((string)((dynamic)win).LocationURL,UriKind.Absolute,out var url)&&url.IsFile&&!url.IsUnc)found=url.LocalPath;
                }
                finally{Release(file);Release(items);Release(doc);Release(win);}
            }
        }
        catch{found=null;}
        finally{Release(windows);Release(shell);}
        if(found!=null && (!Path.IsPathFullyQualified(found)||found.StartsWith(@"\\")))found=null;
        if(!preview){if(found!=null)folders[hwnd]=found;else folders.Remove(hwnd);return;}
        if(found!=null && File.Exists(found))FilePeek.ShowFile(found);
        else ((App)Microsoft.UI.Xaml.Application.Current).ShowNotchToast("Quick Look","Select one local file in a single-tab Explorer window.");
    }

    public static void BeginMove()=>queue?.TryEnqueue(()=>{
        if(!Drag||!W.GetCursorPos(out var p))return;
        nint hwnd=GetAncestor(WindowFromPoint(p),2);
        if(hwnd==0||W.IsZoomed(hwnd)||!W.GetWindowRect(hwnd,out var r)||
            Class(hwnd) is "Progman" or "WorkerW" or "Shell_TrayWnd" or "Shell_SecondaryTrayWnd")return;
        W.GetWindowThreadProcessId(hwnd,out uint pid);
        if(pid==Environment.ProcessId)return;
        move?.Stop();
        var timer=move=queue!.CreateTimer();
        timer.Interval=TimeSpan.FromMilliseconds(16);
        timer.Tick+=(_,_)=>{
            if(!Drag||App.GamingMode.IsActive||(W.GetAsyncKeyState(0x79)&0x8000)==0||!W.GetCursorPos(out var now)||
                W.GetWindowThreadProcessId(hwnd,out uint current)==0||current!=pid){timer.Stop();return;}
            W.SetWindowPos(hwnd,0,r.Left+now.X-p.X,r.Top+now.Y-p.Y,0,0,W.SWP_NOSIZE|W.SWP_NOACTIVATE|W.SWP_NOZORDER|0x4000);
        };
        timer.Start();
    });
    internal static void Stop(){move?.Stop();delay?.Stop();Space=Drag=History=false;}
}
