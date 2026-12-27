using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Windowing;
using System.Runtime.InteropServices;
using System.Text;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;
using WinRT.Interop;
using W=Nectar.WinUI.Interop.Win32InteropHelper;

namespace Nectar.WinUI.Windows;

internal sealed class SaveDrop : Window
{
    [DllImport("user32.dll")] private static extern nint GetDlgItem(nint parent,int id);
    [DllImport("user32.dll",CharSet=CharSet.Unicode)]
    private static extern nint SendMessageTimeoutW(nint h,uint msg,nint w,string value,uint flags,uint timeout,out nint result);
    private static SaveDrop? instance;
    internal static volatile bool Enabled;
    private readonly nint dialog;
    private readonly nint panel;
    private readonly TextBlock label=new(){Text="Drop here to choose folder",HorizontalAlignment=HorizontalAlignment.Center,VerticalAlignment=VerticalAlignment.Center};
    private static string Class(nint handle)
    {
        var text=new StringBuilder(80);
        W.GetClassNameW(handle,text,text.Capacity);
        return text.ToString();
    }
    [DllImport("user32.dll")] private static extern bool EnumChildWindows(nint parent,W.EnumWindowsProc callback,nint state);
    [DllImport("user32.dll")] private static extern int GetDlgCtrlID(nint hwnd);
    private static nint FileField(nint dlg)
    {
        if(Class(dlg)!="#32770")return 0;
        var caption=new StringBuilder(160);
        W.GetWindowTextW(dlg,caption,caption.Capacity);
        if(!caption.ToString().Equals("Save As",StringComparison.OrdinalIgnoreCase))return 0;
        var field=GetDlgItem(dlg,1148);
        if(field==0)field=GetDlgItem(dlg,1152);
        if(field!=0 && W.IsWindowVisible(field) && Class(field) is ("ComboBox" or "Edit"))return field;
        nint nested=0;
        EnumChildWindows(dlg,(child,_)=>{
            if(GetDlgCtrlID(child)==1148 && W.IsWindowVisible(child) && Class(child)=="ComboBox")
            {nested=child;return false;}
            return true;
        },0);
        return nested;
    }
    internal static void Configure(bool value)
    {
        Enabled=value;
        if(!value && instance is {} current)current.DispatcherQueue.TryEnqueue(()=>Follow(0));
    }
    internal static void Follow(nint hwnd)
    {
        if(instance!=null)
        {
            if(Enabled && (hwnd==instance.panel||hwnd==instance.dialog))return;
            instance.Close();
            instance=null;
        }
        if(Enabled && hwnd!=0 && hwnd==W.GetForegroundWindow() && !App.GamingMode.IsActive &&
            FileField(hwnd)!=0 && W.GetWindowRect(hwnd,out var rect))instance=new SaveDrop(hwnd,rect);
    }
    private SaveDrop(nint target,W.RECT rect)
    {
        dialog=target;
        panel=WindowNative.GetWindowHandle(this);
        var area=W.GetMonitorInfoFromCursor().rcWork;
        var surface=new Grid{AllowDrop=true,Background=new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.Black)};
        label.Foreground=new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.White);
        surface.Children.Add(label);
        Content=surface;
        surface.DragOver+=(_,e)=>{if(e.DataView.Contains(StandardDataFormats.StorageItems))e.AcceptedOperation=DataPackageOperation.Copy;};
        surface.Drop+=async(_,e)=>{
            var deferral=e.GetDeferral();
            try
            {
                var items=await e.DataView.GetStorageItemsAsync();
                if(items.Count!=1)throw new IOException();
                string? path=items[0] is StorageFolder?items[0].Path:Path.GetDirectoryName(items[0].Path);
                var field=FileField(dialog);
                if(instance!=this || !Enabled || field==0 || !Path.IsPathFullyQualified(path??"") ||
                    !Directory.Exists(path) || SendMessageTimeoutW(field,12,0,path.EndsWith((char)92)?path:path+(char)92,2,300,out var result)==0 || result==0)
                    throw new IOException();
                label.Text="Press Enter in File name";
            }
            catch{label.Text="Choose one local folder or file";}
            finally{deferral.Complete();}
        };
        if(AppWindow.Presenter is OverlappedPresenter p){p.SetBorderAndTitleBar(false,false);p.IsResizable=false;}
        AppWindow.IsShownInSwitchers=false;
        int width=(int)(245*Math.Max(1,W.GetDpiForWindow(target)/96d));
        W.SetWindowPos(panel,W.HWND_TOPMOST,Math.Clamp(rect.Right-width,area.Left,Math.Max(area.Left,area.Right-width)),
            rect.Top>area.Top+width/5?rect.Top-width/5:Math.Min(rect.Bottom,area.Bottom-width/5),width,width/5,W.SWP_NOACTIVATE|W.SWP_SHOWWINDOW);
    }
}
