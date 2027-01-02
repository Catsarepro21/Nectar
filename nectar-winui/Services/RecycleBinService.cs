using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI.Xaml.Media.Imaging;
using Nectar.WinUI.Interop;

namespace Nectar.WinUI.Services;

public sealed record RecycleBinSnapshot(long ItemCount, long SizeBytes, WriteableBitmap? Icon);

public sealed class RecycleBinService
{
    private WriteableBitmap? _emptyIcon;
    private WriteableBitmap? _fullIcon;

    public RecycleBinSnapshot Query()
    {
        long count = 0;
        long size = 0;
        try
        {
            var info = new Win32InteropHelper.SHQUERYRBINFO
            {
                cbSize = Marshal.SizeOf<Win32InteropHelper.SHQUERYRBINFO>()
            };
            if (Win32InteropHelper.SHQueryRecycleBinW(null, ref info) == 0)
            {
                count = info.i64NumItems;
                size = info.i64Size;
            }
        }
        catch { }

        bool isFull = count > 0 || size > 0;
        WriteableBitmap? icon = isFull
            ? (_fullIcon ??= ExtractStockIcon(Win32InteropHelper.SIID_RECYCLERFULL))
            : (_emptyIcon ??= ExtractStockIcon(Win32InteropHelper.SIID_RECYCLER));

        return new RecycleBinSnapshot(count, size, icon);
    }

    public void OpenRecycleBin()
    {
        try
        {
            Process.Start(new ProcessStartInfo { FileName = "explorer.exe", Arguments = "shell:RecycleBinFolder", UseShellExecute = true });
        }
        catch { }
    }

    public async Task EmptyAsync()
    {
        await Task.Run(() =>
        {
            try
            {
                uint flags = Win32InteropHelper.SHERB_NOCONFIRMATION
                           | Win32InteropHelper.SHERB_NOPROGRESSUI
                           | Win32InteropHelper.SHERB_NOSOUND;
                _ = Win32InteropHelper.SHEmptyRecycleBinW(IntPtr.Zero, null, flags);
            }
            catch { }
        });
    }

    private static WriteableBitmap? ExtractStockIcon(uint siid)
    {
        try
        {
            var sii = new Win32InteropHelper.SHSTOCKICONINFO
            {
                cbSize = (uint)Marshal.SizeOf<Win32InteropHelper.SHSTOCKICONINFO>()
            };
            if (Win32InteropHelper.SHGetStockIconInfo(siid, Win32InteropHelper.SHGSI_ICON | Win32InteropHelper.SHGSI_LARGEICON, ref sii) != 0
                || sii.hIcon == IntPtr.Zero)
            {
                return null;
            }

            try
            {
                return ConvertIcon(sii.hIcon);
            }
            finally
            {
                _ = Win32InteropHelper.DestroyIcon(sii.hIcon);
            }
        }
        catch
        {
            return null;
        }
    }

    private static WriteableBitmap? ConvertIcon(IntPtr hIcon)
    {
        if (!Win32InteropHelper.GetIconInfo(hIcon, out var iconInfo)) return null;
        try
        {
            IntPtr hbm = iconInfo.hbmColor != IntPtr.Zero ? iconInfo.hbmColor : iconInfo.hbmMask;
            if (hbm == IntPtr.Zero) return null;
            if (Win32InteropHelper.GetObjectW(hbm, Marshal.SizeOf<Win32InteropHelper.BITMAP>(), out var bmp) == 0) return null;

            int width = bmp.bmWidth;
            int height = iconInfo.hbmColor != IntPtr.Zero ? bmp.bmHeight : bmp.bmHeight / 2;
            if (width <= 0 || height <= 0 || width > 256 || height > 256) return null;

            byte[] pixels = new byte[width * height * 4];
            var bmi = new Win32InteropHelper.BITMAPINFOHEADER
            {
                biSize = (uint)Marshal.SizeOf<Win32InteropHelper.BITMAPINFOHEADER>(),
                biWidth = width,
                biHeight = -height,
                biPlanes = 1,
                biBitCount = 32,
                biCompression = 0,
            };

            IntPtr hdc = Win32InteropHelper.CreateCompatibleDC(IntPtr.Zero);
            if (hdc == IntPtr.Zero) return null;
            try
            {
                if (Win32InteropHelper.GetDIBits(hdc, hbm, 0, (uint)height, pixels, ref bmi, 0) == 0) return null;
                bool anyAlpha = false;
                for (int i = 3; i < pixels.Length; i += 4)
                {
                    if (pixels[i] != 0) { anyAlpha = true; break; }
                }
                for (int i = 0; i < pixels.Length; i += 4)
                {
                    byte a = anyAlpha ? pixels[i + 3] : (byte)((pixels[i] | pixels[i + 1] | pixels[i + 2]) != 0 ? 255 : 0);
                    pixels[i + 3] = a;
                    if (a == 0) { pixels[i] = 0; pixels[i + 1] = 0; pixels[i + 2] = 0; }
                    else if (a < 255)
                    {
                        pixels[i] = (byte)((pixels[i] * a) / 255);
                        pixels[i + 1] = (byte)((pixels[i + 1] * a) / 255);
                        pixels[i + 2] = (byte)((pixels[i + 2] * a) / 255);
                    }
                }
            }
            finally { _ = Win32InteropHelper.DeleteDC(hdc); }

            var wb = new WriteableBitmap(width, height);
            using (Stream stream = wb.PixelBuffer.AsStream())
            {
                stream.Write(pixels, 0, pixels.Length);
            }
            wb.Invalidate();
            return wb;
        }
        finally
        {
            if (iconInfo.hbmColor != IntPtr.Zero) _ = Win32InteropHelper.DeleteObject(iconInfo.hbmColor);
            if (iconInfo.hbmMask != IntPtr.Zero) _ = Win32InteropHelper.DeleteObject(iconInfo.hbmMask);
        }
    }
}
