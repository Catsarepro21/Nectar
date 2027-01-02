using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Nectar.WinUI.Services;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;
using WinRT.Interop;
using W=Nectar.WinUI.Interop.Win32InteropHelper;

namespace Nectar.WinUI.Windows;

internal sealed class SnipCorner : Window
{
    private static (int X,int Y,int Width,int Height)? last;
    private static SnipCorner? current;
    private readonly DispatcherTimer timeout=new(){Interval=TimeSpan.FromSeconds(8)};
    private readonly nint handle;
    private readonly string path;
    private bool editing;
    private readonly Canvas canvas=new(){Background=new SolidColorBrush(Microsoft.UI.Colors.Transparent)};
    private readonly List<(List<(double X,double Y)> Raw,bool Neat)> strokes=[];
    private bool drawing;
    private readonly TextBlock status=new(){Text="Draw · Tap Original to undo smoothing",VerticalAlignment=VerticalAlignment.Center};

    internal static void Remember(int x,int y,int width,int height)=>last=(x,y,width,height);
    internal static async void Repeat()
    {
        var app=(App)Application.Current;
        if(last is not {} r){app.ShowNotchToast("Repeat snip","Take a Snip to Drop first.");return;}
        if(App.GamingMode.IsActive)return;
        Dismiss();
        app.MakeRoomForDesktopTools();
        try
        {
            await Task.Delay(140);
            string? file=await ScreenCaptureService.SaveRegionPngAsync(r.X,r.Y,r.Width,r.Height);
            if(file==null)throw new IOException("Area unavailable.");
            app.StageSnip(file);
        }
        catch(Exception ex){app.ShowNotchToast("Repeat snip",ex.Message);}
    }
    internal static void Dismiss(){if(current is {editing:false} old)old.Close();}
    internal static void ShowFile(string file)
    {
        Dismiss();
        if(App.GamingMode.IsActive)return;
        current=new SnipCorner(file);
    }
    private SnipCorner(string file)
    {
        Title="Nectar · Screenshot";
        path=file;
        handle=WindowNative.GetWindowHandle(this);
        var picture=new Image{Source=new BitmapImage(new Uri(path)),Stretch=Stretch.Uniform};
        var card=new Button{Content=picture,CanDrag=true,VerticalAlignment=VerticalAlignment.Stretch,
            HorizontalAlignment=HorizontalAlignment.Stretch,HorizontalContentAlignment=HorizontalAlignment.Stretch,VerticalContentAlignment=VerticalAlignment.Stretch};
        ToolTipService.SetToolTip(card,"Drag to share · Click to edit");
        card.Click+=(_,_)=>Edit();
        bool dragging=false;
        card.DragStarting+=async(_,e)=>{
            dragging=true;
            timeout.Stop();
            var defer=e.GetDeferral();
            try{e.Data.SetStorageItems(new[]{await StorageFile.GetFileFromPathAsync(path)});e.AllowedOperations=DataPackageOperation.Copy;}
            catch{dragging=false;e.Cancel=true;timeout.Start();}
            finally{defer.Complete();}
        };
        card.DropCompleted+=(_,e)=>{dragging=false;if(e.DropResult!=DataPackageOperation.None)Close();else timeout.Start();};
        var bar=new Button{Content="Swipe to dismiss      ×",HorizontalAlignment=HorizontalAlignment.Stretch,
            ManipulationMode=Microsoft.UI.Xaml.Input.ManipulationModes.TranslateX};
        bar.Click+=(_,_)=>Close();
        bar.ManipulationCompleted+=(_,e)=>{if(Math.Abs(e.Cumulative.Translation.X)>40)Close();};
        var root=new Grid{RequestedTheme=ElementTheme.Dark,Background=new SolidColorBrush(Microsoft.UI.Colors.Black)};
        root.RowDefinitions.Add(new RowDefinition());
        root.RowDefinitions.Add(new RowDefinition{Height=GridLength.Auto});
        Grid.SetRow(bar,1);
        root.Children.Add(card);root.Children.Add(bar);
        Content=root;
        root.PointerEntered+=(_,_)=>timeout.Stop();
        root.PointerExited+=(_,_)=>{if(!editing&&!dragging)timeout.Start();};
        timeout.Tick+=(_,_)=>Close();
        Closed+=(_,_)=>{timeout.Stop();if(current==this)current=null;};
        if(AppWindow.Presenter is OverlappedPresenter p){p.SetBorderAndTitleBar(false,false);p.IsResizable=false;}
        AppWindow.IsShownInSwitchers=false;
        var a=W.GetMonitorInfoFromCursor().rcWork;
        double scale=Math.Max(1,W.GetDpiForWindow(handle)/96d);
        int w=(int)(264*scale),h=(int)(182*scale);
        W.SetWindowPos(handle,W.HWND_TOPMOST,a.Right-w-18,a.Bottom-h-(int)(96*scale),w,h,W.SWP_NOACTIVATE|W.SWP_SHOWWINDOW);
        timeout.Start();
    }

    private async void Edit()
    {
        if(editing)return;
        editing=true;
        timeout.Stop();
        try
        {
            using var stream=await (await StorageFile.GetFileFromPathAsync(path)).OpenReadAsync();
            var image=new BitmapImage();
            await image.SetSourceAsync(stream);
            var area=W.GetMonitorInfoFromCursor().rcWork;
            double dpi=Math.Max(1,W.GetDpiForWindow(handle)/96d);
            double zoom=Math.Min((area.Width/dpi*.85)/image.PixelWidth,(area.Height/dpi*.72)/image.PixelHeight);
            zoom=Math.Min(zoom,2);
            var layer=new Grid{Width=image.PixelWidth*zoom,Height=image.PixelHeight*zoom};
            layer.Children.Add(new Image{Source=image,Stretch=Stretch.Fill});
            layer.Children.Add(canvas);
            Microsoft.UI.Xaml.Shapes.Polyline? activeLine=null;
            canvas.PointerPressed+=(_,e)=>{
                if(drawing)return;
                var p=e.GetCurrentPoint(canvas).Position;
                strokes.Add(([(p.X,p.Y)],true));
                activeLine=new Microsoft.UI.Xaml.Shapes.Polyline{StrokeThickness=3,Stroke=new SolidColorBrush(Microsoft.UI.Colors.OrangeRed)};
                activeLine.Points.Add(p);
                canvas.Children.Add(activeLine);
                drawing=true;
                canvas.CapturePointer(e.Pointer);
            };
            canvas.PointerMoved+=(_,e)=>{
                if(!drawing||strokes.Count==0)return;
                var p=e.GetCurrentPoint(canvas).Position;
                strokes[^1].Raw.Add((p.X,p.Y));
                activeLine?.Points.Add(p);
            };
            canvas.PointerReleased+=(_,e)=>{drawing=false;canvas.ReleasePointerCapture(e.Pointer);Draw(true);};
            canvas.PointerCaptureLost+=(_,_)=>drawing=false;
            var tools=new StackPanel{Orientation=Orientation.Horizontal,Spacing=6,HorizontalAlignment=HorizontalAlignment.Center};
            void Add(string title,Action action)
            {
                var b=new Button{Content=title};
                b.Click+=(_,_)=>{if(!drawing)action();};
                tools.Children.Add(b);
            }
            Add("Original / Snap",()=>{if(strokes.Count>0){var s=strokes[^1];strokes[^1]=(s.Raw,!s.Neat);Draw(true);}});
            Add("Undo",()=>{if(strokes.Count>0){strokes.RemoveAt(strokes.Count-1);Draw(true);}});
            Add("Save copy",()=>Save(layer,image.PixelWidth,image.PixelHeight));
            Add("Close",Close);
            Content=new StackPanel{Spacing=10,RequestedTheme=ElementTheme.Dark,Background=new SolidColorBrush(Microsoft.UI.Colors.Black),
                Children={layer,tools,status}};
            int width=Math.Min(area.Width,(int)(Math.Max(layer.Width,485)*dpi)+4);
            int height=Math.Min(area.Height,(int)((layer.Height+92)*dpi));
            W.SetWindowPos(handle,W.HWND_TOPMOST,area.Left+(area.Width-width)/2,area.Top+(area.Height-height)/2,width,height,0x40);
            Activate();
        }
        catch(Exception ex){((App)Application.Current).ShowNotchToast("Cannot edit",ex.Message);Close();}
    }

    private void Draw(bool finish)
    {
        canvas.Children.Clear();
        foreach(var s in strokes)
        {
            var pts=s.Raw;
            string shape=s.Neat && (finish||pts!=strokes[^1].Raw)?ConvenienceRules.Shape(pts):"ink";
            double x=pts.Min(p=>p.X),y=pts.Min(p=>p.Y),w=pts.Max(p=>p.X)-x,h=pts.Max(p=>p.Y)-y;
            var line=new Microsoft.UI.Xaml.Shapes.Polyline{StrokeThickness=3,Stroke=new SolidColorBrush(Microsoft.UI.Colors.OrangeRed),StrokeLineJoin=PenLineJoin.Round};
            void Put(double a,double b)=>line.Points.Add(new(a,b));
            if(shape=="box"){Put(x,y);Put(x+w,y);Put(x+w,y+h);Put(x,y+h);Put(x,y);}
            else if(shape=="ellipse")
            {
                for(int i=0;i<=80;i++){double t=i*Math.PI/40;Put(x+w*(1+Math.Cos(t))/2,y+h*(1+Math.Sin(t))/2);}
            }
            else if(shape=="arrow")
            {
                var a=pts[0];var b=pts.MaxBy(p=>Math.Pow(p.X-a.X,2)+Math.Pow(p.Y-a.Y,2));
                double t=Math.Atan2(a.Y-b.Y,a.X-b.X);
                Put(a.X,a.Y);Put(b.X,b.Y);Put(b.X+16*Math.Cos(t-.48),b.Y+16*Math.Sin(t-.48));
                Put(b.X,b.Y);Put(b.X+16*Math.Cos(t+.48),b.Y+16*Math.Sin(t+.48));
            }
            else foreach(var p in pts)Put(p.X,p.Y);
            canvas.Children.Add(line);
        }
    }

    private async void Save(Grid layer,int width,int height)
    {
        try
        {
            var bitmap=new RenderTargetBitmap();
            await bitmap.RenderAsync(layer,width,height);
            var pixels=await bitmap.GetPixelsAsync();
            var bytes=new byte[pixels.Length];
            using(var reader=global::Windows.Storage.Streams.DataReader.FromBuffer(pixels))reader.ReadBytes(bytes);
            string? file=await ScreenCaptureService.SaveBgraPngAsync(bytes,bitmap.PixelWidth,bitmap.PixelHeight,"markup");
            if(file!=null){((App)Application.Current).StageSnip(file);Close();}
        }
        catch(Exception ex){status.Text=ex.Message;}
    }
}
