using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Nectar.WinUI.Services;
using Windows.System;
using Windows.Storage;

namespace Nectar.WinUI.Windows;

internal sealed class FilePeek:Window
{
    private readonly ContentControl content=new(){HorizontalContentAlignment=HorizontalAlignment.Stretch,VerticalContentAlignment=VerticalAlignment.Stretch};
    private readonly TextBlock caption=new(){TextTrimming=TextTrimming.CharacterEllipsis,FontSize=17};
    private string[] files;
    private int index,version;
    private bool closed;
    private static FilePeek? current;
    internal static void ShowFile(string file)
    {
        current?.Close();
        current=new FilePeek(file);
        current.Activate();
    }

    private FilePeek(string file)
    {
        Title="Nectar · Quick Look";
        files=[file];
        var grid=new Grid{RequestedTheme=ElementTheme.Dark,Padding=new Thickness(20),RowSpacing=14,
            Background=new SolidColorBrush(Microsoft.UI.Colors.Black)};
        grid.RowDefinitions.Add(new(){Height=GridLength.Auto});
        grid.RowDefinitions.Add(new());
        grid.RowDefinitions.Add(new(){Height=GridLength.Auto});
        grid.Children.Add(caption);
        Grid.SetRow(content,1);
        grid.Children.Add(content);
        var bar=new StackPanel{Orientation=Orientation.Horizontal,Spacing=10};
        void Add(string title,Action action)
        {
            var b=new Button{Content=title};
            b.Click+=(_,_)=>action();
            bar.Children.Add(b);
        }
        Add("← Previous",()=>Move(-1));
        Add("Next →",()=>Move(1));
        Add("Share…",()=>((App)Application.Current).ShareFiles([files[index]],this));
        Add("Close · Space",Close);
        Grid.SetRow(bar,2);
        grid.Children.Add(bar);
        Content=grid;
        ToolGlass.Attach(this,grid);
        AppWindow.Resize(new(740,560));
        grid.PreviewKeyDown+=(_,e)=>{
            if(e.Key is VirtualKey.Space or VirtualKey.Escape){e.Handled=true;Close();}
            else if(e.Key is VirtualKey.Left or VirtualKey.Right){e.Handled=true;Move(e.Key==VirtualKey.Left?-1:1);}
        };
        Closed+=(_,_)=>{closed=true;version++;if(current==this)current=null;};
        grid.Loaded+=async(_,_)=>{
            ((Button)bar.Children[0]).Focus(FocusState.Programmatic);
            Move(0);
            try{
                var paths=await Task.Run(()=>EverydayRules.Neighbors(Directory.EnumerateFiles(Path.GetDirectoryName(file)!),file));
                if(!closed){files=paths;index=Array.FindIndex(files,p=>string.Equals(p,file,StringComparison.OrdinalIgnoreCase));}
            }catch{}
        };
    }

    private async void Move(int delta)
    {
        int token=++version;
        index=(index+delta+files.Length)%files.Length;
        string path=files[index];
        caption.Text=Path.GetFileName(path);
        content.Content=new TextBlock{Text="Loading preview…"};
        try
        {
            var info=new FileInfo(path);
            if(path.StartsWith(@"\\") || (info.Attributes & (System.IO.FileAttributes.Offline | System.IO.FileAttributes.ReparsePoint))!=0)
                throw new IOException();
            UIElement view;
            if(EverydayRules.CanPreviewText(path))
            {
                using var reader=File.OpenText(path);
                var buffer=new char[32768];
                int size=await reader.ReadBlockAsync(buffer,0,buffer.Length);
                view=new ScrollViewer{Content=new TextBlock{Text=new string(buffer,0,size)+(size==buffer.Length?"\n… Preview limited to 32K characters":""),TextWrapping=TextWrapping.Wrap,IsTextSelectionEnabled=true}};
            }
            else if(info.Length<=32000000 && info.Extension.ToLowerInvariant() is ".jpg" or ".jpeg" or ".png" or ".webp" or ".bmp" or ".gif")
            {
                var file=await StorageFile.GetFileFromPathAsync(path);
                using var stream=await file.OpenReadAsync();
                var bitmap=new BitmapImage{DecodePixelWidth=1200,AutoPlay=false};
                await bitmap.SetSourceAsync(stream);
                view=new Image{Source=bitmap,Stretch=Stretch.Uniform};
            }
            else view=new TextBlock{Text=$"{info.Length:N0} bytes · Modified {info.LastWriteTime:g}\nPreview available for text and common images."};
            if(!closed && version==token)content.Content=view;
        }
        catch{if(!closed&&version==token)content.Content=new TextBlock{Text="Preview unavailable. Try a local file or use the arrow keys."};}
    }
}
