using System.Runtime.InteropServices;
using System.Text;
using Windows.Graphics.Imaging;
using Windows.Storage;
using Windows.UI;

namespace Nectar.WinUI.Services;

internal static class WallpaperGlass
{
    [DllImport("user32.dll",CharSet=CharSet.Unicode)]
    private static extern bool SystemParametersInfoW(uint action,uint size,StringBuilder path,uint flags);

    internal static async Task<Color?> Sample()
    {
        try
        {
            var path=new StringBuilder(1024);
            if(!SystemParametersInfoW(0x73,1024,path,0)||path.Length==0||path.ToString().StartsWith(@"\\"))return null;
            var file=await StorageFile.GetFileFromPathAsync(path.ToString());
            using var stream=await file.OpenReadAsync();
            if(stream.Size>64000000)return null;
            var decoder=await BitmapDecoder.CreateAsync(stream);
            var pixels=await decoder.GetPixelDataAsync(BitmapPixelFormat.Rgba8,BitmapAlphaMode.Ignore,
                new BitmapTransform{ScaledWidth=16,ScaledHeight=16},ExifOrientationMode.IgnoreExifOrientation,ColorManagementMode.DoNotColorManage);
            var data=pixels.DetachPixelData();
            if(data.Length!=1024)return null;
            int r=0,g=0,b=0;
            for(int i=0;i<data.Length;i+=4){r+=data[i];g+=data[i+1];b+=data[i+2];}
            return Color.FromArgb(255,(byte)(r/256),(byte)(g/256),(byte)(b/256));
        }
        catch{return null;}
    }

    internal static GlassPresetSpec Apply(GlassPresetSpec spec,Color? sample)
    {
        if(sample is not Color wall)return spec;
        Color Blend(Color c)=>Color.FromArgb(c.A,EverydayRules.Tint(c.R,wall.R),EverydayRules.Tint(c.G,wall.G),EverydayRules.Tint(c.B,wall.B));
        bool bright=(wall.R*3+wall.G*6+wall.B)>1450;
        return spec with {TintColor=Blend(spec.TintColor),NotchSurfaceFill=Blend(spec.NotchSurfaceFill),
            DockSurfaceFill=Blend(spec.DockSurfaceFill),FallbackColor=Blend(spec.FallbackColor),
            DockTintOpacity=bright?Math.Max(.78f,spec.DockTintOpacity):spec.DockTintOpacity,
            NotchTintOpacity=bright?Math.Max(.8f,spec.NotchTintOpacity):spec.NotchTintOpacity,
            AltTabTintOpacity=bright?Math.Max(.55f,spec.AltTabTintOpacity):spec.AltTabTintOpacity};
    }
}
