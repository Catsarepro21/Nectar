using System.Runtime.InteropServices;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Shapes;
using Nectar.WinUI.Interop;
using Windows.Foundation;
using Windows.Storage;
using Windows.Storage.FileProperties;
using Windows.UI;

namespace Nectar.WinUI.Services;

/// <summary>UI-dispatcher-owned bounded image caches. Each row gets its own vector visual.</summary>
internal sealed class FileBadgeService
{
    private readonly Dictionary<string, ImageSource?> _shell = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Task<ImageSource?>> _thumbnails = new(StringComparer.OrdinalIgnoreCase);
    private const int ShellLimit = 64, ThumbnailLimit = 32;

    public Border Create(string path, double size = 36)
    {
        var descriptor = FileBadgeRules.Resolve(path, Directory.Exists(path));
        var frame = new Border
        {
            Width = size, Height = size, CornerRadius = new CornerRadius(8),
            Background = Brush(0xB91B2028), BorderBrush = Brush(0x32FFFFFF),
            BorderThickness = new Thickness(1), VerticalAlignment = VerticalAlignment.Center
        };
        var content = new Grid { IsHitTestVisible = false };
        frame.Child = content;
        if (descriptor.Kind is FileBadgeKind.Generic or FileBadgeKind.Folder)
        {
            var shell = GetShellIcon(descriptor);
            if (shell is not null) content.Children.Add(new Image { Source = shell, Width = size - 6, Height = size - 6, Stretch = Stretch.Uniform });
            else content.Children.Add(Document(descriptor));
        }
        else
        {
            content.Children.Add(Document(descriptor));
            if (descriptor.Kind == FileBadgeKind.Image) _ = ApplyThumbnailAsync(content, path, size);
        }
        return frame;
    }

    private static SolidColorBrush Brush(uint argb) => new(Color.FromArgb((byte)(argb >> 24), (byte)(argb >> 16), (byte)(argb >> 8), (byte)argb));

    // Authored vector, in a 32 DIP coordinate space; the PDF label is high contrast at every DPI.
    private static Viewbox Document(FileBadgeDescriptor d)
    {
        var c = new Canvas { Width = 32, Height = 32 };
        void Polygon(uint fill, params Point[] points)
        {
            var p = new Microsoft.UI.Xaml.Shapes.Polygon { Fill = Brush(fill), Points = new PointCollection() };
            foreach (var point in points) p.Points.Add(point);
            c.Children.Add(p);
        }
        Polygon(0xFFF6F7F9, new(6, 2), new(20, 2), new(27, 9), new(27, 30), new(6, 30));
        Polygon(0xFFB4BBC7, new(20, 2), new(27, 9), new(20, 9));
        var line = new Rectangle { Width = 11, Height = 1.5, RadiusX = .75, RadiusY = .75, Fill = Brush(0xFFB4BBC7) };
        Canvas.SetLeft(line, 9); Canvas.SetTop(line, 11); c.Children.Add(line);
        uint color = d.Kind switch
        {
            FileBadgeKind.Pdf => 0xFFBC1634, FileBadgeKind.Archive => 0xFF84531D,
            FileBadgeKind.Image => 0xFF28654C, FileBadgeKind.Video => 0xFF7344A0,
            FileBadgeKind.Document => 0xFF245C9E, FileBadgeKind.Spreadsheet => 0xFF267347,
            FileBadgeKind.Installer => 0xFF44546A, FileBadgeKind.Audio => 0xFF9A496B,
            _ => 0xFF4F596B
        };
        var badge = new Border
        {
            Width = 28, Height = 13, CornerRadius = new CornerRadius(3), Background = Brush(color),
            Child = new TextBlock
            {
                Text = string.IsNullOrEmpty(d.Label) ? "FILE" : d.Label, FontSize = 9.2,
                FontWeight = Microsoft.UI.Text.FontWeights.Bold, Foreground = Brush(0xFFFFFFFF),
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center
            }
        };
        Canvas.SetLeft(badge, 2); Canvas.SetTop(badge, 15); c.Children.Add(badge);
        return new Viewbox { Child = c, Margin = new Thickness(1), Stretch = Stretch.Uniform };
    }

    private ImageSource? GetShellIcon(FileBadgeDescriptor d)
    {
        if (_shell.TryGetValue(d.CacheKey, out var existing)) return existing;
        ImageSource? icon = null;
        var info = new Win32InteropHelper.SHFILEINFO();
        try
        {
            // USEFILEATTRIBUTES: resolve the extension's registered icon without loading
            // arbitrary downloaded executable resources or touching the target file.
            const uint useAttributes = 0x10, normal = 0x80, directory = 0x10;
            string probe = d.Kind == FileBadgeKind.Folder ? "folder" : "file" + (d.CacheKey.StartsWith('.') ? d.CacheKey : "");
            if (Win32InteropHelper.SHGetFileInfoW(probe, d.Kind == FileBadgeKind.Folder ? directory : normal,
                ref info, (uint)Marshal.SizeOf<Win32InteropHelper.SHFILEINFO>(),
                Win32InteropHelper.SHGFI_ICON | Win32InteropHelper.SHGFI_LARGEICON | useAttributes) != IntPtr.Zero &&
                info.hIcon != IntPtr.Zero)
                icon = DockService.ConvertHIconToPremultipliedBitmap(info.hIcon);
        }
        catch { }
        finally { if (info.hIcon != IntPtr.Zero) Win32InteropHelper.DestroyIcon(info.hIcon); }
        if (_shell.Count >= ShellLimit) _shell.Remove(_shell.Keys.First());
        _shell[d.CacheKey] = icon;
        return icon;
    }

    private async Task ApplyThumbnailAsync(Grid host, string path, double size)
    {
        try
        {
            var file = new FileInfo(path);
            if (!file.Exists) return;
            string key = $"{file.FullName}|{file.Length}|{file.LastWriteTimeUtc.Ticks}";
            if (!_thumbnails.TryGetValue(key, out var task))
            {
                if (_thumbnails.Count >= ThumbnailLimit) _thumbnails.Remove(_thumbnails.Keys.First());
                _thumbnails[key] = task = ReadThumbnailAsync(file.FullName);
            }
            if (await task is { } source)
            {
                host.Children.Clear();
                host.Children.Add(new Border
                {
                    CornerRadius = new CornerRadius(5), Margin = new Thickness(2),
                    Child = new Image { Source = source, Width = size - 6, Height = size - 6, Stretch = Stretch.UniformToFill }
                });
            }
        }
        catch { /* retain the type badge if no thumbnail is available */ }
    }

    private static async Task<ImageSource?> ReadThumbnailAsync(string path)
    {
        try
        {
            var file = await StorageFile.GetFileFromPathAsync(path);
            using var thumbnail = await file.GetThumbnailAsync(ThumbnailMode.PicturesView, 64, ThumbnailOptions.UseCurrentScale);
            if (thumbnail is null || thumbnail.Size == 0 || thumbnail.Type != ThumbnailType.Image) return null;
            var source = new BitmapImage();
            await source.SetSourceAsync(thumbnail);
            return source;
        }
        catch { return null; }
    }
}
