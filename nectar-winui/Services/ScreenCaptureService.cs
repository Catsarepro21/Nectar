using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;
using Windows.Storage.Streams;
using Windows.UI;

namespace Nectar.WinUI.Services;

public enum ScreenCaptureMode
{
    SnipToDrop = 0,
    Ocr = 1,
    Eyedropper = 2,
    GoogleLens = 3,
    SmartLens = 4,
    SmartLensRedact = 5
}

/// <summary>
/// On-demand GDI screen region capture, WinRT offline OCR, and pixel color eyedropper.
/// Zero background timers and strict GDI handle cleanup in finally blocks.
/// </summary>
public static class ScreenCaptureService
{
    private const int SRCCOPY = 0x00CC0020;
    private const int CAPTUREBLT = 0x40000000;
    private const uint BI_RGB = 0;
    private const uint DIB_RGB_COLORS = 0;

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFOHEADER
    {
        public uint biSize;
        public int biWidth;
        public int biHeight;
        public ushort biPlanes;
        public ushort biBitCount;
        public uint biCompression;
        public uint biSizeImage;
        public int biXPelsPerMeter;
        public int biYPelsPerMeter;
        public uint biClrUsed;
        public uint biClrImportant;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFO
    {
        public BITMAPINFOHEADER bmiHeader;
        public uint bmiColors;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr GetDC(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateCompatibleDC(IntPtr hdc);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteDC(IntPtr hdc);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateCompatibleBitmap(IntPtr hdc, int nWidth, int nHeight);

    [DllImport("gdi32.dll")]
    private static extern IntPtr SelectObject(IntPtr hdc, IntPtr h);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(IntPtr ho);

    [DllImport("gdi32.dll")]
    private static extern bool BitBlt(IntPtr hdcDest, int xDest, int yDest, int width, int height, IntPtr hdcSrc, int xSrc, int ySrc, int rop);

    [DllImport("gdi32.dll")]
    private static extern int GetDIBits(IntPtr hdc, IntPtr hbm, uint start, uint cLines, [Out] byte[] lpvBits, ref BITMAPINFO lpbmi, uint usage);

    [DllImport("gdi32.dll")]
    private static extern uint GetPixel(IntPtr hdc, int x, int y);

    public static Color SampleScreenPixel(int screenX, int screenY)
    {
        IntPtr hdc = GetDC(IntPtr.Zero);
        if (hdc == IntPtr.Zero) return Color.FromArgb(255, 0, 0, 0);
        try
        {
            uint pixel = GetPixel(hdc, screenX, screenY);
            if (pixel == 0xFFFFFFFFu) return Color.FromArgb(255, 0, 0, 0);
            byte r = (byte)(pixel & 0xFF);
            byte g = (byte)((pixel >> 8) & 0xFF);
            byte b = (byte)((pixel >> 16) & 0xFF);
            return Color.FromArgb(255, r, g, b);
        }
        finally
        {
            ReleaseDC(IntPtr.Zero, hdc);
        }
    }

    public static byte[]? CaptureRegionBgra(int screenX, int screenY, int width, int height)
    {
        if (width <= 1 || height <= 1) return null;

        IntPtr hScreenDc = GetDC(IntPtr.Zero);
        if (hScreenDc == IntPtr.Zero) return null;

        IntPtr hMemDc = IntPtr.Zero;
        IntPtr hBmp = IntPtr.Zero;
        IntPtr hOld = IntPtr.Zero;

        try
        {
            hMemDc = CreateCompatibleDC(hScreenDc);
            if (hMemDc == IntPtr.Zero) return null;

            hBmp = CreateCompatibleBitmap(hScreenDc, width, height);
            if (hBmp == IntPtr.Zero) return null;

            hOld = SelectObject(hMemDc, hBmp);
            if (!BitBlt(hMemDc, 0, 0, width, height, hScreenDc, screenX, screenY, SRCCOPY | CAPTUREBLT))
            {
                return null;
            }

            var bmi = new BITMAPINFO
            {
                bmiHeader = new BITMAPINFOHEADER
                {
                    biSize = (uint)Marshal.SizeOf<BITMAPINFOHEADER>(),
                    biWidth = width,
                    biHeight = -height, // top-down DIB
                    biPlanes = 1,
                    biBitCount = 32,
                    biCompression = BI_RGB
                }
            };

            byte[] pixels = new byte[width * height * 4];
            int copied = GetDIBits(hMemDc, hBmp, 0, (uint)height, pixels, ref bmi, DIB_RGB_COLORS);
            if (copied == 0) return null;

            // Ensure opaque alpha channel
            for (int i = 3; i < pixels.Length; i += 4)
            {
                pixels[i] = 255;
            }
            return pixels;
        }
        finally
        {
            if (hOld != IntPtr.Zero && hMemDc != IntPtr.Zero) SelectObject(hMemDc, hOld);
            if (hBmp != IntPtr.Zero) DeleteObject(hBmp);
            if (hMemDc != IntPtr.Zero) DeleteDC(hMemDc);
            ReleaseDC(IntPtr.Zero, hScreenDc);
        }
    }

    public static async Task<string?> SaveRegionPngAsync(int screenX, int screenY, int width, int height)
    {
        byte[]? bgra = CaptureRegionBgra(screenX, screenY, width, height);
        if (bgra is null) return null;
        return await SaveBgraPngAsync(bgra, width, height, "snip");
    }

    public static async Task<string?> SaveBgraPngAsync(byte[] bgra, int width, int height, string prefix = "snip")
    {
        if (bgra is null || width <= 1 || height <= 1 || bgra.Length < (long)width * height * 4) return null;

        string dir = Path.Combine(Path.GetTempPath(), "NectarDrop");
        Directory.CreateDirectory(dir);
        string outPath = Path.Combine(dir, $"{prefix}_{DateTime.Now:yyyyMMdd_HHmmss_fff}.png");

        using var ras = new InMemoryRandomAccessStream();
        var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, ras);
        encoder.SetPixelData(
            BitmapPixelFormat.Bgra8,
            BitmapAlphaMode.Premultiplied,
            (uint)width,
            (uint)height,
            96,
            96,
            bgra);
        await encoder.FlushAsync();

        ras.Seek(0);
        byte[] pngBytes = new byte[ras.Size];
        using (var reader = new DataReader(ras.GetInputStreamAt(0)))
        {
            await reader.LoadAsync((uint)ras.Size);
            reader.ReadBytes(pngBytes);
        }

        await File.WriteAllBytesAsync(outPath, pngBytes);
        return outPath;
    }

    public static async Task<string?> RecognizeRegionTextAsync(int screenX, int screenY, int width, int height)
    {
        byte[]? bgra = CaptureRegionBgra(screenX, screenY, width, height);
        if (bgra is null) return null;
        return await RecognizeBgraTextAsync(bgra, width, height);
    }

    public static async Task<string?> RecognizeBgraTextAsync(byte[] bgra, int width, int height)
    {
        if (bgra is null || width <= 1 || height <= 1 || bgra.Length < (long)width * height * 4) return null;

        var engine = OcrEngine.TryCreateFromUserProfileLanguages();
        if (engine is null)
        {
            var fallbackLang = OcrEngine.AvailableRecognizerLanguages
                .FirstOrDefault(l => l.LanguageTag.StartsWith("en", StringComparison.OrdinalIgnoreCase))
                ?? OcrEngine.AvailableRecognizerLanguages.FirstOrDefault();
            if (fallbackLang is not null)
            {
                engine = OcrEngine.TryCreateFromLanguage(fallbackLang);
            }
        }
        if (engine is null) return null;

        using var sbmp = SoftwareBitmap.CreateCopyFromBuffer(
            bgra.AsBuffer(),
            BitmapPixelFormat.Bgra8,
            width,
            height,
            BitmapAlphaMode.Premultiplied);

        var result = await engine.RecognizeAsync(sbmp);
        string text = (result?.Text ?? string.Empty).Trim();
        return string.IsNullOrWhiteSpace(text) ? null : text;
    }
}
