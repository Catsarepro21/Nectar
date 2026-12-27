using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Windowing;
using Nectar.WinUI.Services;
using System.Runtime.InteropServices;
using System.Text;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;
using WinRT.Interop;
using W=Nectar.WinUI.Interop.Win32InteropHelper;

namespace Nectar.WinUI.Windows;

// Separate surface so no Explorer extension or foreign window subclass is required.
internal sealed class SaveDrop : Window
{
    [DllImport("user32.dll")] private static extern nint GetDlgItem(nint parent,int id);
    [DllImport("user32.dll")] private static extern nint GetParent(nint child);
    [DllImport("user32.dll")] private static extern bool EnumChildWindows(nint parent,W.EnumWindowsProc callback,nint state);
    [DllImport("user32.dll")] private static extern int GetDlgCtrlID(nint hwnd);
    [DllImport("user32.dll",CharSet=CharSet.Unicode)]
    private static extern nint SendMessageTimeoutW(nint h,uint msg,nint w,string value,uint flags,uint timeout,out nint result);
    [StructLayout(LayoutKind.Sequential)]
    private struct GuiInfo
    {
        public int Size, Flags;
        public nint Active, Focus, Capture, Menu, MoveSize, Caret;
        public W.RECT CaretBounds;
    }
    [DllImport("user32.dll")] private static extern bool GetGUIThreadInfo(uint thread,ref GuiInfo info);

    private static SaveDrop? instance;
    internal static volatile bool Enabled;
    private readonly nint dialog, panel;
    private readonly uint owner, thread;
    private readonly Button target=new(){Content="Drop here to choose folder",HorizontalAlignment=HorizontalAlignment.Stretch,
        VerticalAlignment=VerticalAlignment.Stretch,AllowDrop=true};
    private readonly DispatcherTimer monitor=new(){Interval=TimeSpan.FromMilliseconds(350)};
    private W.RECT previous;
    private string? pending;
    private bool busy;

    private static string Class(nint handle)
    {
        var text=new StringBuilder(80);
        W.GetClassNameW(handle,text,text.Capacity);
        return text.ToString();
    }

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
        if(instance is {} old)
        {
            // Keep the target alive while picking the source in Explorer.
            if(old.Alive() && (hwnd==old.panel || hwnd==old.dialog ||
                ConvenienceRules.KeepFolderTarget(Class(hwnd))))return;
            old.Close();
        }
        if(Enabled && hwnd!=0 && hwnd==W.GetForegroundWindow() && !App.GamingMode.IsActive &&
            FileField(hwnd)!=0 && W.GetWindowRect(hwnd,out var rect))instance=new SaveDrop(hwnd,rect);
    }

    private bool Alive()=>Enabled && instance==this && !App.GamingMode.IsActive &&
        W.GetWindowThreadProcessId(dialog,out uint pid)==thread && pid==owner &&
        W.IsWindowVisible(dialog) && !W.IsIconic(dialog) && !W.IsWindowCloaked(dialog);

    private void Place(W.RECT rect)
    {
        previous=rect;
        var area=W.GetMonitorInfoFromPoint(rect.Left+rect.Width/2,rect.Top+rect.Height/2).rcWork;
        int width=(int)(300*Math.Max(1,W.GetDpiForWindow(dialog)/96d));
        int height=width/6;
        W.SetWindowPos(panel,W.HWND_TOPMOST,Math.Clamp(rect.Right-width,area.Left,Math.Max(area.Left,area.Right-width)),
            rect.Top>area.Top+height?rect.Top-height:Math.Min(rect.Bottom,area.Bottom-height),width,height,W.SWP_NOACTIVATE|W.SWP_SHOWWINDOW);
    }

    private SaveDrop(nint hwnd,W.RECT rect)
    {
        dialog=hwnd;
        thread=W.GetWindowThreadProcessId(dialog,out owner);
        panel=WindowNative.GetWindowHandle(this);
        Content=new Grid{RequestedTheme=ElementTheme.Dark,Background=new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.Black),Children={target}};
        target.DragOver+=(_,e)=>{if(!busy && e.DataView.Contains(StandardDataFormats.StorageItems))e.AcceptedOperation=DataPackageOperation.Copy;};
        target.Drop+=OnDrop;
        target.Click+=(_,_)=>{
            if(busy||pending==null||!Alive())return;
            var field=FileField(dialog);
            if(field!=0 && SetText(field,pending))
            {
                W.SetForegroundWindow(dialog);
                target.Content="Press Enter in File name";
                pending=null;
            }
            else target.Content="Unsupported dialog";
        };
        if(AppWindow.Presenter is OverlappedPresenter p){p.SetBorderAndTitleBar(false,false);p.IsResizable=false;}
        AppWindow.IsShownInSwitchers=false;
        Place(rect);
        monitor.Tick+=(_,_)=>{
            if(!Alive() || !W.GetWindowRect(dialog,out var bounds)){Close();return;}
            if(bounds.Top!=previous.Top||bounds.Right!=previous.Right||bounds.Bottom!=previous.Bottom)Place(bounds);
        };
        Closed+=(_,_)=>{monitor.Stop();if(instance==this)instance=null;};
        monitor.Start();
    }

    private static bool SetText(nint control,string path)=>
        SendMessageTimeoutW(control,12,0,path,2,300,out var result)!=0 && result!=0;

    // Never send Return to a dialog or filename field. Require the focused
    // edit to belong to this dialog's address band immediately before posting.
    private nint FocusedAddress()
    {
        var info=new GuiInfo{Size=Marshal.SizeOf<GuiInfo>()};
        if(!Alive()||W.GetForegroundWindow()!=dialog||!GetGUIThreadInfo(thread,ref info)||
            info.Active!=dialog||info.Focus==0||Class(info.Focus)!="Edit")return 0;
        bool address=false;
        var parent=GetParent(info.Focus);
        for(int i=0;parent!=0 && i<16;i++,parent=GetParent(parent))
        {
            if(parent==dialog)return address?info.Focus:0;
            if(Class(parent)=="Address Band Root")address=true;
        }
        return 0;
    }

    private async Task<bool> Navigate(string path)
    {
        W.SetForegroundWindow(dialog);
        if(!Alive()||W.GetForegroundWindow()!=dialog)return false;
        if(FocusedAddress()==0)
        {
            bool band=false;
            EnumChildWindows(dialog,(h,_)=>{band=Class(h)=="Address Band Root";return !band;},0);
            if(!band || new[]{16,17,18,91,92}.Any(v=>(W.GetAsyncKeyState(v)&0x8000)!=0))return false;
            // Use the dialog's Alt+D accelerator, without accessing the clipboard.
            var input=new W.INPUT[4];
            ushort[] keys=[18,68,68,18];
            for(int i=0;i<4;i++)
            {
                input[i].type=W.INPUT_KEYBOARD;
                input[i].u.ki=new W.KEYBDINPUT{wVk=keys[i],dwFlags=i<2?0:W.KEYEVENTF_KEYUP};
            }
            if(W.GetForegroundWindow()!=dialog||W.SendInput(4,input,Marshal.SizeOf<W.INPUT>())!=4)return false;
        }
        for(int i=0;i<8;i++)
        {
            await Task.Delay(35);
            if(!Alive()||W.GetForegroundWindow()!=dialog)return false;
            var address=FocusedAddress();
            if(address==0)continue;
            return SetText(address,path) && FocusedAddress()==address && W.PostMessageW(address,0x100,13,1);
        }
        return false;
    }

    private async void OnDrop(object sender,DragEventArgs e)
    {
        if(busy)return;
        busy=true;
        pending=null;
        try
        {
            string destination;
            var deferral=e.GetDeferral();
            try
            {
                var items=await e.DataView.GetStorageItemsAsync();
                if(items.Count!=1)throw new IOException();
                string? path=items[0] is StorageFolder?items[0].Path:Path.GetDirectoryName(items[0].Path);
                if(!Alive()||FileField(dialog)==0||!Path.IsPathFullyQualified(path??"")||
                    path![1]!=':'||!Directory.Exists(path))throw new IOException();
                destination=Path.EndsInDirectorySeparator(path)?path:path+Path.DirectorySeparatorChar;
            }
            finally{deferral.Complete();}
            if(!Alive())return;
            await Task.Delay(60);
            if(!Alive())return;
            if(await Navigate(destination))target.Content="Check folder before saving";
            else if(Alive())
            {
                pending=destination;
                target.Content="Click to replace File name with path";
                ToolTipService.SetToolTip(target,destination);
            }
        }
        catch(Exception){if(Alive())target.Content="Choose one local folder or file";}
        finally{busy=false;}
    }
}
